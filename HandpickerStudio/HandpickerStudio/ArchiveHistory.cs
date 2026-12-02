using System.Globalization;
using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    internal static string? Run(string historyBase, Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, bool restore, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup,
        bool quiet = false, CommentArchivePlan? plan = null, ArchiveRestorePlan? restorePlan = null,
        string label = ArchiveLabels.Default, Action<ArchiveProgress>? reportProgress = null, CancellationToken token = default)
    {
        if (plan is not null && (restore || plan.ProjectId != project.Id || plan.Candidates.Length == 0 ||
            plan.UnassignedOnly && selection is not null))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));
        if (restorePlan is not null && (!restore || selection is not null || restorePlan.ProjectId != project.Id || restorePlan.Candidates.Length == 0))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));

        ArchiveDirectory.RequireManagedDirectory(historyBase);
        Directory.CreateDirectory(historyBase);
        using var writeLock = LockHistory(historyBase);

        var result = new Result();
        if (restore)
            Restore(projects, project, selection, confirmCopy, cleanup, result, restorePlan, reportProgress);
        else
            Archive(projects, project, holds, selection, confirmCopy, cleanup, result, plan, ArchiveLabels.Normalize(label), reportProgress, token);
        return quiet && !result.HasWarnings ? null : result.Format(
            restorePlan?.ReturnToDefault == true ? "ImagesReturnedToDefault" : restore ? "ImagesRestoredToOutput" : "ImagesArchived",
            plan is not null || restorePlan is not null);
    }

    private static void Archive(Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result,
        CommentArchivePlan? plan, string label, Action<ArchiveProgress>? reportProgress, CancellationToken token)
    {
        reportProgress?.Invoke(new(ArchiveProgressStage.Rescanning));
        var pending = plan?.Candidates
            .Where(item => item.SourceArchive is null || (item.Rule?.Label ?? label) != ArchiveLabels.Default)
            .ToDictionary(item => item.Image.FullPath, StringComparer.OrdinalIgnoreCase);
        bool includeDefault = pending?.Values.Any(item => item.SourceArchive is not null) == true;
        var selected = plan?.Rules is null ? null : pending?.Values.Select(item => item.Image).ToLookup(image => image.Root.Id);
        var (catalog, scan) = ScanForArchive(projects, project, holds, CancellationToken.None, includeDefault, selected);
        var movedByRule = new Dictionary<Guid, int>();
        var failedByRule = new Dictionary<Guid, int>();
        foreach (string warning in (plan?.Warnings ?? []).Concat(catalog.Warnings).Concat(scan.Warnings).Distinct())
            result.Report(warning);

        var checkpoints = EligibleCheckpoints(catalog, selection);
        var checkpointFolders = new Dictionary<(Guid RootId, string CheckpointPath), string>();
        var sources = new HashSet<CleanupSource>();
        int total = pending?.Count ?? scan.Images.Length;
        int processed = 0;
        foreach (var image in scan.Images)
        {
            if (token.IsCancellationRequested)
            {
                result.Report(UiText.Get("Canceled"));
                break;
            }
            ArchiveCandidate? approved = null;
            if (pending is not null && !pending.TryGetValue(image.FullPath, out approved))
                continue;
            var sourceArchive = approved?.SourceArchive;
            bool fromDefault = sourceArchive is not null && IsDefaultArchive(image);
            reportProgress?.Invoke(new(ArchiveProgressStage.Moving, processed, total, result.Moved));
            processed++;
            DateOnly today = DateOnly.FromDateTime(DateTime.Today);
            Checkpoint? checkpoint = null;
            bool eligible = plan?.UnassignedOnly == true
                ? fromDefault && image.CheckpointPath is null || HasUnassignedArchiveDate(image, today)
                : image.CheckpointPath is { } owner && checkpoints.TryGetValue(owner, out checkpoint) &&
                    (fromDefault || HasArchiveDate(image, today));
            if (!eligible)
                continue;

            string output = image.Root.OutputPath;
            if (approved is not null && (image.Root != approved.Image.Root || image.CheckpointPath != approved.Image.CheckpointPath ||
                !string.Equals(checkpoint?.FullPath, approved.CheckpointFile, StringComparison.OrdinalIgnoreCase) ||
                catalog.OutputFolders[output] != approved.Output))
                continue;

            try
            {
                string resolvedOutput = CatalogService.ResolveExistingDirectory(output);
                if (!resolvedOutput.Equals(catalog.OutputFolders[output].Location, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(UiText.Get("TheOutputLocationChangedAfterScanning"));
                if (approved?.DestinationRootLocation is { } archiveLocation &&
                    !archiveLocation.Equals(ArchiveDirectory.ResolvePhysicalPath(image.Root.ArchivePath, token, allowMissing: true),
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", output));
                string sourceRoot = output;
                string sourceLocation = resolvedOutput;
                if (sourceArchive is not null)
                {
                    if (!fromDefault || sourceArchive != ReadArchiveSource(project, image.Root, image.FullPath))
                        throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", image.FullPath));
                    sourceRoot = sourceArchive.ArchiveRoot;
                    sourceLocation = sourceArchive.ArchiveLocation;
                }
                using var file = VerifiedFile.Open(image.FullPath, sourceRoot, forMove: true);
                if ((!fromDefault && !HasArchiveWriteTime(file.Stamp, today)) ||
                    (approved is not null && file.Stamp != approved.Stamp))
                    continue;

                pending?.Remove(image.FullPath);
                string destinationLabel = approved?.Rule?.Label ?? label;
                string originalOutput = sourceArchive?.OutputPath ?? image.FullPath;
                string destination = checkpoint is null ? ImageOperations.PrepareUnassignedArchiveDestination(project,
                    image with { RelativePath = Path.GetRelativePath(output, originalOutput) }, destinationLabel) :
                    ImageOperations.PrepareArchiveDestination(image, checkpoint, image.Root, destinationLabel, checkpointFolders);
                if (Exists(destination))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn", destination));

                MoveWithCache(cleanup, file, image.FullPath, destination, ArchiveDirectory.GetPath(project.Id, image.Root), confirmCopy);
                result.Moved++;
                if (approved?.Rule is { } movedRule)
                    movedByRule[movedRule.Id] = movedByRule.GetValueOrDefault(movedRule.Id) + 1;
                sources.Add(new(Path.GetDirectoryName(image.FullPath)!, sourceRoot, sourceLocation,
                    sourceArchive?.CheckpointPath, sourceArchive?.Label));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                result.Report(UiText.Get("Canceled"));
                break;
            }
            catch (Exception error) when (IsFileError(error))
            {
                if (pending is not null)
                {
                    pending.Remove(image.FullPath);
                    result.Failed++;
                    if (approved?.Rule is { } failedRule)
                        failedByRule[failedRule.Id] = failedByRule.GetValueOrDefault(failedRule.Id) + 1;
                }
                result.Report($"{image.FullPath}{Environment.NewLine}{error.Message}");
            }
        }
        result.Skipped += pending?.Count ?? 0;
        if (!token.IsCancellationRequested)
            reportProgress?.Invoke(new(ArchiveProgressStage.Moving, total, total, result.Moved));
        if (plan?.Rules is { } rules)
        {
            var counts = plan.Candidates.ToLookup(item => item.Rule?.Id);
            foreach (var rule in rules)
            {
                int matched = counts[rule.Id].Count();
                int moved = movedByRule.GetValueOrDefault(rule.Id);
                int failed = failedByRule.GetValueOrDefault(rule.Id);
                result.RuleResults.Add(UiText.Format("ArchiveRuleExecutionResult", rule.Name, matched, moved, matched - moved - failed, failed));
            }
        }
        if (sources.Count > 0)
            reportProgress?.Invoke(new(ArchiveProgressStage.CleaningFolders));
        PruneEmptyDirectories(sources, catalog.OutputFolders.Values, result);
    }

    internal static DateOnly? LastBucket(string relativePath)
    {
        DateOnly? latest = null;
        foreach (string part in Path.GetDirectoryName(relativePath)!.Split('/', '\\'))
        {
            if (part.Length != 8 || !part.All(char.IsAsciiDigit))
                continue;
            if (!DateOnly.TryParseExact(part, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return null;
            if (latest is null || latest < day)
                latest = day;
        }
        return latest;
    }

    private static void Restore(Project[] projects, Project project, HashSet<string>? selection,
        Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result, ArchiveRestorePlan? plan,
        Action<ArchiveProgress>? reportProgress)
    {
        var approved = plan ?? PlanRestore(project, selection, unassignedOnly: false, label: null, CancellationToken.None, reportProgress);
        var referenceRoots = ReferenceRootCheck.Inspect(project, CancellationToken.None);
        var sources = new HashSet<CleanupSource>();
        var preparedOutputFolders = new Dictionary<(string Root, string Directory), string[]>();
        var checkpointFolders = new Dictionary<(Guid RootId, string CheckpointPath), string>();
        foreach (string warning in approved.Warnings)
            result.Report(warning);
        for (int index = 0; index < approved.Candidates.Length; index++)
        {
            reportProgress?.Invoke(new(ArchiveProgressStage.Restoring, index, approved.Candidates.Length, result.Moved));
            var candidate = approved.Candidates[index];
            var root = candidate.Root;
            var source = candidate.Source;
            try
            {
                if (!root.Enabled || !project.Roots.Contains(root))
                    throw new IOException(UiText.Get("SelectAnEnabledConnectedReferenceRoot"));
                if (RestoreRootProblem(referenceRoots, root.Id) is { } blocked)
                    throw new IOException(blocked);
                if (!Exists(source.FullPath))
                {
                    result.Missing++;
                    continue;
                }
                if (source != ReadArchiveSource(project, root, source.FullPath))
                    throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", source.FullPath));

                using var file = VerifiedFile.Open(source.FullPath, source.ArchiveRoot, candidate.Stamp, forMove: true);
                string destination;
                string destinationRoot;
                if (approved.ReturnToDefault)
                {
                    destination = ImageOperations.PrepareReturnToDefault(source.ArchiveRoot, root, source.FullPath,
                        source.OutputPath, source.CheckpointPath, checkpointFolders);
                    destinationRoot = source.ArchiveRoot;
                }
                else
                {
                    destination = source.OutputPath;
                    destinationRoot = root.OutputPath;
                }
                if (Exists(destination))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", destination));
                if (!approved.ReturnToDefault)
                    ImageOperations.CreateBelow(destinationRoot, Path.GetDirectoryName(destination)!, preparedOutputFolders);
                MoveWithCache(cleanup, file, source.FullPath, destination, destinationRoot, confirmCopy);
                result.Moved++;
                sources.Add(new(Path.GetDirectoryName(source.FullPath)!, source.ArchiveRoot, source.ArchiveLocation,
                    source.CheckpointPath, source.Label));
            }
            catch (Exception error) when (IsFileError(error))
            {
                result.Failed++;
                result.Report(error.Message);
            }
        }
        reportProgress?.Invoke(new(ArchiveProgressStage.Restoring, approved.Candidates.Length, approved.Candidates.Length, result.Moved));
        if (sources.Count != 0)
        {
            reportProgress?.Invoke(new(ArchiveProgressStage.CleaningRestoreFolders));
            PruneEmptyDirectories(sources, CatalogService.ReadOutputFolders(projects, CancellationToken.None).Values, result);
        }
    }

    private static string? RestoreRootProblem(ReferenceRootCheck roots, Guid rootId) =>
        roots.Conflicts.FirstOrDefault(conflict => conflict.Affects(rootId))?.Message ??
        roots.OutputErrors.GetValueOrDefault(rootId) ?? roots.ArchiveErrors.GetValueOrDefault(rootId);

    private static void RequireFileBelow(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
            path.Equals(root, StringComparison.OrdinalIgnoreCase) || !WorkspacePaths.Within(path, root))
            throw new IOException(UiText.Get("ArchiveImageOutsideManagedFolders"));
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void MoveWithCache(PreviewCache.RemovalBatch? cleanup, VerifiedFile file, string source, string destination,
        string destinationRoot, Func<string, string, bool> confirmCopy)
    {
        if (cleanup is null)
        {
            ImageOperations.MoveFile(file, source, destination, confirmCopy, preserveLastWrite: true);
            return;
        }

        cleanup.AfterMoving(source, file.Stamp, destination, destinationRoot, () =>
        {
            FileStamp stamp = file.Stamp;
            ImageOperations.MoveFile(file, source, destination, confirmCopy, copied => stamp = copied, preserveLastWrite: true);
            return stamp;
        });
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or JsonException;

    private sealed class Result
    {
        private const int DetailLimit = 40;
        private readonly List<string> details = [];
        private int warnings;
        public int Moved { get; set; }
        public int Missing { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
        public int PrunedDirectories { get; set; }
        public bool HasWarnings => warnings != 0;
        public List<string> RuleResults { get; } = [];

        public void Report(string detail)
        {
            warnings++;
            if (details.Count < DetailLimit)
                details.Add(detail);
        }

        public string Format(string countText, bool selective)
        {
            var lines = new List<string> { UiText.Format(countText, Moved) };
            if (selective)
                lines.Add(UiText.Format("CommentArchiveSkippedAndFailed", Skipped, Failed));
            if (Missing > 0)
                lines.Add(UiText.Format("ImagesMissingFromArchive", Missing));
            if (PrunedDirectories > 0)
                lines.Add(UiText.Format("EmptyFoldersRemoved", PrunedDirectories));
            if (RuleResults.Count > 0)
            {
                lines.Add("");
                lines.AddRange(RuleResults);
            }
            if (warnings > 0)
            {
                lines.Add(UiText.Format("ItemsToReview", warnings));
                lines.AddRange(details);
                if (warnings > details.Count)
                    lines.Add(UiText.Format("More", warnings - details.Count));
            }
            return string.Join(Environment.NewLine, lines);
        }
    }
}
