using System.Globalization;
using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    internal static string? Run(string historyBase, Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, bool restore, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup,
        bool quiet = false, CommentArchivePlan? plan = null, ArchiveRestorePlan? restorePlan = null,
        string label = ArchiveLabels.Default, Action<ArchiveProgress>? reportProgress = null, CancellationToken token = default,
        ProjectArchiveRules? automaticRules = null, PreviewCache? cache = null)
    {
        if (plan is not null && (restore || plan.ProjectId != project.Id || plan.Candidates.Length == 0 ||
            plan.UnassignedOnly && selection is not null))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));
        if (restorePlan is not null && (!restore || selection is not null || restorePlan.ProjectId != project.Id || restorePlan.Candidates.Length == 0))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));
        if (automaticRules is not null && (restore || selection is not null || plan is not null || automaticRules.ProjectId != project.Id))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));

        ArchiveDirectory.RequireManagedDirectory(historyBase);
        Directory.CreateDirectory(historyBase);
        using var writeLock = LockHistory(historyBase);

        var result = new Result();
        if (restore)
            Restore(projects, project, selection, confirmCopy, cleanup, result, restorePlan, reportProgress);
        else
            Archive(projects, project, holds, selection, confirmCopy, cleanup, result, plan, ArchiveLabels.Normalize(label), reportProgress, token,
                automaticRules, cache);
        return quiet && !result.HasWarnings ? null : result.Format(
            restorePlan?.ReturnToDefault == true ? "ImagesReturnedToDefault" : restore ? "ImagesRestoredToOutput" : "ImagesArchived",
            plan is not null || restorePlan is not null || automaticRules is not null);
    }

    private static void Archive(Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result,
        CommentArchivePlan? plan, string label, Action<ArchiveProgress>? reportProgress, CancellationToken token,
        ProjectArchiveRules? automaticRules, PreviewCache? cache)
    {
        var activeRules = automaticRules is null ? null : ActiveRules(automaticRules.Rules);
        reportProgress?.Invoke(new(automaticRules is null ? ArchiveProgressStage.Rescanning : ArchiveProgressStage.Scanning));
        var pending = plan?.Candidates
            .Where(item => item.SourceArchive is null || (item.Rule?.Label ?? label) != ArchiveLabels.Default)
            .ToDictionary(item => item.Image.FullPath, StringComparer.OrdinalIgnoreCase);
        bool automaticDefault = automaticRules?.IncludeDefault == true &&
            activeRules!.Any(rule => rule.Label != ArchiveLabels.Default);
        bool includeDefault = automaticDefault || pending?.Values.Any(item => item.SourceArchive is not null) == true;
        var selected = !project.IsIndependent && plan?.Rules is null && plan?.Folder is null && selection is null
            ? null : pending?.Values.Select(item => item.Image).ToLookup(image => image.Root.Id);
        bool readContentVersion = cache is not null && activeRules?.Any(rule => !rule.MatchAll) == true;
        // Keep directory enumeration (including reparse-point exclusions and access warnings) on
        // paths that previously required it. Only approved files need ownership and ordering.
        var (catalog, scan) = ScanForArchive(projects, project, holds, automaticRules is null ? CancellationToken.None : token,
            readContentVersion, includeDefault, selected, approvedPath: selected is null && pending is not null ? pending.ContainsKey : null);
        if (plan?.Folder is { } folder)
            FolderOperations.Revalidate(folder, token);
        var matchedByRule = new Dictionary<Guid, int>();
        var movedByRule = new Dictionary<Guid, int>();
        var failedByRule = new Dictionary<Guid, int>();
        foreach (string warning in (plan?.Warnings ?? []).Concat(catalog.Warnings).Concat(scan.Warnings).Distinct())
            result.Report(warning);

        var checkpoints = EligibleCheckpoints(catalog, selection);
        var checkpointFolders = new Dictionary<ArchiveFolderKey, string>();
        var sources = new HashSet<CleanupSource>();
        var archiveLocations = new Dictionary<Guid, string>();
        if (automaticRules is not null)
        {
            foreach (var root in scan.Images.Select(image => image.Root).DistinctBy(root => root.Id))
            {
                try { archiveLocations.Add(root.Id, ArchiveDirectory.ResolvePhysicalPath(root.ArchivePath, token, allowMissing: true)); }
                catch (Exception error) when (IsFileError(error)) { result.Report($"{root.ArchivePath}{Environment.NewLine}{error.Message}"); }
            }
        }
        int unmatched = 0;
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
            bool fromDefault = (automaticDefault || sourceArchive is not null) && IsDefaultArchive(image);
            if (automaticRules is null)
                reportProgress?.Invoke(new(ArchiveProgressStage.Moving, processed, total, result.Moved));
            processed++;
            DateOnly today = DateOnly.FromDateTime(DateTime.Today);
            Checkpoint? checkpoint = null;
            bool folderUnmatched = plan?.Folder is not null && image.HasNoCheckpointMatch;
            bool eligible = project.IsIndependent ? fromDefault || HasIndependentOutputDate(image, today) : plan?.UnassignedOnly == true
                ? fromDefault && image.CheckpointPath is null || HasUnassignedArchiveDate(image, today)
                : folderUnmatched ? HasPastOutputDate(image, today) :
                    image.CheckpointPath is { } owner && checkpoints.TryGetValue(owner, out checkpoint) &&
                        (fromDefault || HasArchiveDate(image, today));
            if (!eligible)
                continue;

            string output = image.Root.OutputPath;
            if (approved is not null && (image.Root != approved.Image.Root || image.CheckpointPath != approved.Image.CheckpointPath ||
                !string.Equals(checkpoint?.FullPath, approved.CheckpointFile, StringComparison.OrdinalIgnoreCase) ||
                catalog.OutputFolders[output] != approved.Output))
                continue;

            ArchiveRule? rule = approved?.Rule;
            try
            {
                string resolvedOutput = CatalogService.ResolveExistingDirectory(output);
                if (!resolvedOutput.Equals(catalog.OutputFolders[output].Location, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(UiText.Get("TheOutputLocationChangedAfterScanning"));
                string? archiveLocation = approved?.DestinationRootLocation;
                if (automaticRules is not null && !archiveLocations.TryGetValue(image.Root.Id, out archiveLocation))
                {
                    result.Skipped++;
                    continue;
                }
                string sourceRoot = output;
                string sourceLocation = resolvedOutput;
                if (automaticDefault && fromDefault)
                    sourceArchive = ReadArchiveSource(image.Root, image.FullPath);
                if (sourceArchive is not null)
                {
                    if (!fromDefault || sourceArchive.CheckpointPath != image.CheckpointPath ||
                        approved is not null && sourceArchive != ReadArchiveSource(image.Root, image.FullPath))
                        throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", image.FullPath));
                    sourceRoot = sourceArchive.ArchiveRoot;
                    sourceLocation = sourceArchive.ArchiveLocation;
                }
                FileStamp? expected = null;
                if (automaticRules is not null)
                {
                    reportProgress?.Invoke(new(ArchiveProgressStage.Checking, processed - 1, total, result.Moved));
                    using var candidate = VerifiedFile.Open(image.FullPath, sourceRoot);
                    expected = candidate.Stamp;
                    if (!fromDefault && !HasArchiveWriteTime(expected.Value, today))
                        continue;
                    rule = FirstMatchingRule(activeRules!, fromDefault, JpegComments.IsJpeg(image.FullPath),
                        () => ReadArchiveComment(image, candidate, cache, token));
                    if (rule is not null)
                        matchedByRule[rule.Id] = matchedByRule.GetValueOrDefault(rule.Id) + 1;
                    else
                    {
                        if (fromDefault)
                            continue;
                        unmatched++;
                        if (automaticRules.KeepUnmatchedOutput)
                            continue;
                    }
                }
                token.ThrowIfCancellationRequested();
                if (archiveLocation is not null &&
                    !archiveLocation.Equals(ArchiveDirectory.ResolvePhysicalPath(image.Root.ArchivePath, token, allowMissing: true),
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", output));
                if (sourceArchive is not null && automaticDefault &&
                    sourceArchive != ReadArchiveSource(image.Root, image.FullPath))
                    throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", image.FullPath));
                using var file = VerifiedFile.Open(image.FullPath, sourceRoot, expected, forMove: true);
                if ((!fromDefault && !HasArchiveWriteTime(file.Stamp, today)) ||
                    (approved is not null && file.Stamp != approved.Stamp))
                    continue;

                pending?.Remove(image.FullPath);
                string destinationLabel = rule?.Label ?? label;
                string originalOutput = sourceArchive?.OutputPath ?? image.FullPath;
                string destination = checkpoint is null ? ImageOperations.PrepareUnassignedArchiveDestination(project,
                    image with { RelativePath = Path.GetRelativePath(output, originalOutput) }, destinationLabel,
                    project.IsIndependent || folderUnmatched ? ArchiveDirectory.UnmatchedFolderName :
                        sourceArchive?.UnassignedFolder ?? ArchiveDirectory.UnassignedFolderName) :
                    ImageOperations.PrepareArchiveDestination(image, checkpoint, image.Root, destinationLabel, checkpointFolders);
                if (Exists(destination))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn", destination));

                token.ThrowIfCancellationRequested();
                if (automaticRules is not null)
                    reportProgress?.Invoke(new(ArchiveProgressStage.Moving, processed - 1, total, result.Moved));
                MoveWithCache(cleanup, file, image.FullPath, destination, image.Root.ArchivePath, confirmCopy);
                result.Moved++;
                if (rule is not null)
                    movedByRule[rule.Id] = movedByRule.GetValueOrDefault(rule.Id) + 1;
                sources.Add(new(Path.GetDirectoryName(image.FullPath)!, sourceRoot, sourceLocation,
                    sourceArchive?.CheckpointPath, sourceArchive?.Label));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                result.Report(UiText.Get("Canceled"));
                break;
            }
            catch (Exception error) when (IsFileError(error) || automaticRules is not null && JpegComments.IsReadError(error))
            {
                if (pending is not null || automaticRules is not null)
                {
                    pending?.Remove(image.FullPath);
                    result.Failed++;
                    if (rule is not null)
                        failedByRule[rule.Id] = failedByRule.GetValueOrDefault(rule.Id) + 1;
                }
                result.Report($"{image.FullPath}{Environment.NewLine}{error.Message}");
            }
        }
        result.Skipped += pending?.Count ?? 0;
        if (automaticRules is not null && token.IsCancellationRequested)
            result.Skipped += Math.Max(0, total - processed);
        if (!token.IsCancellationRequested)
            reportProgress?.Invoke(new(ArchiveProgressStage.Moving, total, total, result.Moved));
        if ((plan?.Rules ?? activeRules) is { } rules)
        {
            if (plan is not null)
                foreach (var group in plan.Candidates.Where(item => item.Rule is not null).GroupBy(item => item.Rule!.Id))
                    matchedByRule[group.Key] = group.Count();
            foreach (var rule in rules)
            {
                int matched = matchedByRule.GetValueOrDefault(rule.Id);
                int moved = movedByRule.GetValueOrDefault(rule.Id);
                int failed = failedByRule.GetValueOrDefault(rule.Id);
                result.RuleResults.Add(UiText.Format("ArchiveRuleExecutionResult", $"{rule.Label} · {rule.Conditions}",
                    matched, moved, matched - moved - failed, failed));
            }
        }
        if (automaticRules is not null && unmatched > 0)
            result.RuleResults.Add(UiText.Format(automaticRules.KeepUnmatchedOutput ? "ArchiveRulesUnmatchedKept" : "ArchiveRulesUnmatchedDefault", unmatched));
        if (sources.Count > 0)
            reportProgress?.Invoke(new(ArchiveProgressStage.CleaningFolders));
        PruneEmptyDirectories(sources, catalog.OutputFolders.Values, result);
    }

    internal static DateOnly? LastBucket(string relativePath, bool ignoreInvalidDates = false)
    {
        DateOnly? latest = null;
        foreach (string part in Path.GetDirectoryName(relativePath)!.Split('/', '\\'))
        {
            if (part.Length != 8 || !part.All(char.IsAsciiDigit))
                continue;
            if (!DateOnly.TryParseExact(part, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                if (!ignoreInvalidDates)
                    return null;
                continue;
            }
            if (latest is null || latest < day)
                latest = day;
        }
        return latest;
    }

    private static void Restore(Project[] projects, Project project, HashSet<string>? selection,
        Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result, ArchiveRestorePlan? plan,
        Action<ArchiveProgress>? reportProgress)
    {
        var approved = plan ?? PlanRestore(project, selection, unassignedOnly: false, label: null, CancellationToken.None, reportProgress,
            projects: projects);
        var referenceRoots = ReferenceRootCheck.Inspect(project, CancellationToken.None, projects: projects, validateArchiveLayout: true);
        var sources = new HashSet<CleanupSource>();
        var preparedOutputFolders = new Dictionary<(string Root, string Directory), string[]>();
        var checkpointFolders = new Dictionary<ArchiveFolderKey, string>();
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
                if (!approved.ReturnToDefault)
                    RevalidateRestoreSource(root, source);

                using var file = VerifiedFile.Open(source.FullPath, source.ArchiveRoot, candidate.Stamp, forMove: true);
                string destination;
                string destinationRoot;
                if (approved.ReturnToDefault)
                {
                    // Check the current owner after opening the image, just before preparing the destination.
                    RevalidateRestoreSource(root, source);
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

    private static void RevalidateRestoreSource(ImageRoot root, ArchiveSource source)
    {
        if (source != ReadArchiveSource(root, source.FullPath))
            throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", source.FullPath));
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
