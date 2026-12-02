using System.Globalization;
using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record Receipt(Guid RootId, string? CheckpointPath, string OutputPath, string ArchivePath,
        string OutputLocation, FileStamp ArchiveStamp, string? ArchiveLabel = null);

    internal static string? Run(string historyBase, Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, bool restore, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup,
        bool quiet = false, CommentArchivePlan? plan = null, ArchiveRestorePlan? restorePlan = null,
        string label = ArchiveLabels.Default, Action<ArchiveProgress>? reportProgress = null)
    {
        if (plan is not null && (restore || plan.ProjectId != project.Id || plan.Candidates.Length == 0 ||
            plan.UnassignedOnly && selection is not null))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));
        if (restorePlan is not null && (!restore || selection is not null || restorePlan.ProjectId != project.Id || restorePlan.Candidates.Length == 0))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));

        ArchiveDirectory.RequireManagedDirectory(historyBase);
        Directory.CreateDirectory(historyBase);
        using var writeLock = LockHistory(historyBase);
        string history = Path.Combine(historyBase, project.Id.ToString("N"));
        ArchiveDirectory.RequireManagedDirectory(history);
        Directory.CreateDirectory(history);

        var result = new Result();
        if (restore)
            Restore(history, projects, project, selection, confirmCopy, cleanup, result, restorePlan, reportProgress);
        else
            Archive(history, projects, project, holds, selection, confirmCopy, cleanup, result, plan, ArchiveLabels.Normalize(label), reportProgress);
        return quiet && !result.HasWarnings ? null : result.Format(
            restorePlan?.ReturnToDefault == true ? "ImagesReturnedToDefault" : restore ? "ImagesRestoredToOutput" : "ImagesArchived",
            plan is not null || restorePlan is not null);
    }

    private static void Archive(string history, Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result,
        CommentArchivePlan? plan, string label, Action<ArchiveProgress>? reportProgress)
    {
        reportProgress?.Invoke(new(ArchiveProgressStage.Rescanning));
        var pending = plan?.Candidates
            .Where(item => item.PreviousMove is null || label != ArchiveLabels.Default)
            .ToDictionary(item => item.Image.FullPath, StringComparer.OrdinalIgnoreCase);
        bool includeDefault = pending?.Values.Any(item => item.PreviousMove is not null) == true;
        var (catalog, scan) = ScanForArchive(projects, project, holds, CancellationToken.None, includeDefault);
        foreach (string warning in (plan?.Warnings ?? []).Concat(catalog.Warnings).Concat(scan.Warnings).Distinct())
            result.Report(warning);

        var checkpoints = EligibleCheckpoints(catalog, selection);
        var checkpointFolders = new Dictionary<(Guid RootId, string CheckpointPath), string>();
        var sources = new HashSet<CleanupSource>();
        int total = pending?.Count ?? scan.Images.Length;
        int processed = 0;
        foreach (var image in scan.Images)
        {
            ArchiveCandidate? approved = null;
            if (pending is not null && !pending.TryGetValue(image.FullPath, out approved))
                continue;
            var previousMove = approved?.PreviousMove;
            bool fromDefault = previousMove is not null && IsDefaultArchive(image);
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
                string sourceRoot = output;
                string sourceLocation = resolvedOutput;
                if (previousMove is not null)
                {
                    if (!fromDefault || ReadReceipt(previousMove.ReceiptPath, history) != previousMove.Receipt)
                        throw new IOException(UiText.Get("TheRecordedPathsDoNotMatchTheCurrent"));
                    (sourceRoot, sourceLocation) = ValidateRestoreLocation(project, image.Root, previousMove.Receipt);
                    if (!sourceLocation.Equals(previousMove.ArchiveLocation, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", image.FullPath));
                }
                using var file = VerifiedFile.Open(image.FullPath, sourceRoot, forMove: true);
                if ((!fromDefault && !HasArchiveWriteTime(file.Stamp, today)) ||
                    (approved is not null && file.Stamp != approved.Stamp))
                    continue;

                pending?.Remove(image.FullPath);
                string originalOutput = previousMove?.Receipt.OutputPath ?? image.FullPath;
                string destination = checkpoint is null ? ImageOperations.PrepareUnassignedArchiveDestination(project,
                    image with { RelativePath = Path.GetRelativePath(output, originalOutput) }, label) :
                    ImageOperations.PrepareArchiveDestination(image, checkpoint, image.Root, label, checkpointFolders);
                if (Exists(destination))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn", destination));

                var receipt = new Receipt(image.Root.Id, image.CheckpointPath, originalOutput, destination, resolvedOutput, file.Stamp, label);
                MoveIntoArchive(history, cleanup, file, image.FullPath, ArchiveDirectory.GetPath(project.Id, image.Root), receipt, confirmCopy);
                result.Moved++;
                sources.Add(new(Path.GetDirectoryName(image.FullPath)!, sourceRoot, sourceLocation,
                    previousMove?.Receipt.CheckpointPath, previousMove?.Receipt.ArchiveLabel));
                if (previousMove is not null)
                {
                    try { File.Delete(previousMove.ReceiptPath); }
                    catch (Exception error) when (IsFileError(error)) { result.Report(error.Message); }
                }
            }
            catch (Exception error) when (IsFileError(error))
            {
                if (pending is not null)
                {
                    pending.Remove(image.FullPath);
                    result.Failed++;
                }
                result.Report($"{image.FullPath}{Environment.NewLine}{error.Message}");
            }
        }
        result.Skipped += pending?.Count ?? 0;
        reportProgress?.Invoke(new(ArchiveProgressStage.Moving, total, total, result.Moved));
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

    private static void Restore(string history, Project[] projects, Project project, HashSet<string>? selection,
        Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result, ArchiveRestorePlan? plan,
        Action<ArchiveProgress>? reportProgress)
    {
        reportProgress?.Invoke(new(ArchiveProgressStage.ReadingRestoreHistory));
        var referenceRoots = ReferenceRootCheck.Inspect(project, CancellationToken.None);
        var roots = project.Roots.Where(root => root.Enabled).ToDictionary(root => root.Id);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<CleanupSource>();
        var preparedOutputFolders = new Dictionary<(string Root, string Directory), string[]>();
        var checkpointFolders = new Dictionary<(Guid RootId, string CheckpointPath), string>();
        bool returnToDefault = plan?.ReturnToDefault == true;
        var approved = plan?.Candidates.ToDictionary(candidate => candidate.ReceiptPath, StringComparer.OrdinalIgnoreCase);
        foreach (string warning in plan?.Warnings ?? [])
            result.Report(warning);
        string[] receiptPaths = approved is null ? Directory.GetFiles(history, "*.json") : [.. approved.Keys];
        for (int index = 0; index < receiptPaths.Length; index++)
        {
            reportProgress?.Invoke(new(ArchiveProgressStage.Restoring, index, receiptPaths.Length, result.Moved));
            string receiptPath = receiptPaths[index];
            try
            {
                var receipt = ReadReceipt(receiptPath, history);
                var candidate = approved?.GetValueOrDefault(receiptPath);
                if (candidate is not null && receipt != candidate.Receipt)
                {
                    result.Skipped++;
                    continue;
                }
                if (selection is not null && (receipt.CheckpointPath is not { } checkpoint || !selection.Contains(checkpoint)))
                    continue;
                if (!roots.TryGetValue(receipt.RootId, out var root))
                    throw new IOException(UiText.Format("TheReferenceRootIsDisabledOrUnregistered", receipt.OutputPath));
                string? blocked = RestoreRootProblem(referenceRoots, root.Id);
                if (blocked is not null)
                {
                    if (candidate is not null)
                        result.Skipped++;
                    if (reported.Add(blocked))
                        result.Report(blocked);
                    continue;
                }

                string output = root.OutputPath;
                var (archive, archiveLocation) = ValidateRestoreLocation(project, root, receipt);
                if (candidate is not null && (root != candidate.Root ||
                    !archiveLocation.Equals(candidate.ArchiveLocation, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", receipt.OutputPath));

                if (!Exists(receipt.ArchivePath))
                {
                    if (candidate is null)
                        File.Delete(receiptPath);
                    result.Missing++;
                    continue;
                }
                using (var file = VerifiedFile.Open(receipt.ArchivePath, archive, receipt.ArchiveStamp, forMove: true))
                {
                    if (returnToDefault)
                    {
                        if (receipt.ArchiveLabel is null || ArchiveLabels.Normalize(receipt.ArchiveLabel) == ArchiveLabels.Default)
                            throw new IOException(UiText.Get("TheRecordedPathsDoNotMatchTheCurrent"));
                        string destination = ImageOperations.PrepareReturnToDefault(archive, root, receipt.ArchivePath,
                            receipt.OutputPath, receipt.CheckpointPath, checkpointFolders);
                        if (Exists(destination))
                            throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn", destination));
                        MoveIntoArchive(history, cleanup, file, receipt.ArchivePath, archive,
                            receipt with { ArchivePath = destination, ArchiveLabel = ArchiveLabels.Default }, confirmCopy);
                    }
                    else
                    {
                        if (Exists(receipt.OutputPath))
                            throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", receipt.OutputPath));
                        ImageOperations.CreateBelow(output, Path.GetDirectoryName(receipt.OutputPath)!, preparedOutputFolders);
                        MoveWithCache(cleanup, file, receipt.ArchivePath, receipt.OutputPath, output, confirmCopy);
                    }
                }
                result.Moved++;
                sources.Add(new(Path.GetDirectoryName(receipt.ArchivePath)!, archive, archiveLocation, receipt.CheckpointPath, receipt.ArchiveLabel));
                File.Delete(receiptPath);
            }
            catch (Exception error) when (IsFileError(error))
            {
                if (approved is not null)
                    result.Failed++;
                result.Report(error.Message);
            }
        }
        reportProgress?.Invoke(new(ArchiveProgressStage.Restoring, receiptPaths.Length, receiptPaths.Length, result.Moved));
        if (sources.Count != 0)
        {
            reportProgress?.Invoke(new(ArchiveProgressStage.CleaningRestoreFolders));
            PruneEmptyDirectories(sources, CatalogService.ReadOutputFolders(projects, CancellationToken.None).Values, result);
        }
    }

    private static Receipt ReadReceipt(string path, string history)
    {
        using var input = VerifiedFile.Open(path, history);
        using var stream = input.OpenStream();
        return JsonSerializer.Deserialize<Receipt>(stream, JsonOptions) ?? throw new IOException(UiText.Get("CouldNotReadTheMoveRecord"));
    }

    private static string? RestoreRootProblem(ReferenceRootCheck roots, Guid rootId) =>
        roots.Conflicts.FirstOrDefault(conflict => conflict.Affects(rootId))?.Message ??
        roots.OutputErrors.GetValueOrDefault(rootId) ?? roots.ArchiveErrors.GetValueOrDefault(rootId);

    private static (string Archive, string Location) ValidateRestoreLocation(Project project, ImageRoot root, Receipt receipt)
    {
        string archive = ArchiveDirectory.GetPath(project.Id, root);
        string output = root.OutputPath;
        RequireFileBelow(receipt.OutputPath, output);
        RequireFileBelow(receipt.ArchivePath, archive);
        if (!Directory.Exists(output) || !Directory.Exists(archive))
            throw new IOException(UiText.Format("CouldNotAccessOutputOrArchive", receipt.OutputPath));
        ArchiveDirectory.RequireManagedDirectory(Path.GetDirectoryName(archive)!);
        ArchiveDirectory.RequireManagedDirectory(archive);
        string relative = Path.GetRelativePath(archive, receipt.ArchivePath);
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        int ownerIndex = receipt.ArchiveLabel is null ? 0 : 1;
        if (parts.Length < ownerIndex + 2 || parts[ownerIndex].StartsWith('★') ||
            (receipt.ArchiveLabel is { } label
                ? !parts[0].Equals(ArchiveLabels.Normalize(label), StringComparison.OrdinalIgnoreCase) ||
                    !ArchiveLabels.IsLabelFolder(Path.Combine(archive, parts[0]))
                : ArchiveLabels.IsLabelFolder(Path.Combine(archive, parts[0]))) ||
            (receipt.CheckpointPath is null &&
                (!parts[ownerIndex].Equals(ArchiveDirectory.UnassignedFolderName, StringComparison.OrdinalIgnoreCase) ||
                    !Path.Combine(parts[(ownerIndex + 1)..]).Equals(Path.GetRelativePath(output, receipt.OutputPath), StringComparison.OrdinalIgnoreCase))))
            throw new IOException(UiText.Get("TheRecordedPathsDoNotMatchTheCurrent"));
        string location = CatalogService.ResolveExistingDirectory(archive);
        if (!CatalogService.ResolveExistingDirectory(output).Equals(receipt.OutputLocation, StringComparison.OrdinalIgnoreCase) ||
            WorkspacePaths.Overlap(receipt.OutputLocation, location))
            throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", receipt.OutputPath));
        return (archive, location);
    }

    private static void RequireFileBelow(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
            path.Equals(root, StringComparison.OrdinalIgnoreCase) || !WorkspacePaths.Within(path, root))
            throw new IOException(UiText.Format("TheRecordedPathsDoNotMatchTheCurrent", path));
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void MoveWithCache(PreviewCache.RemovalBatch? cleanup, VerifiedFile file, string source, string destination,
        string destinationRoot, Func<string, string, bool> confirmCopy, Action<FileStamp>? recordCopy = null)
    {
        if (cleanup is null)
        {
            ImageOperations.MoveFile(file, source, destination, confirmCopy, recordCopy, preserveLastWrite: true);
            return;
        }

        cleanup.AfterMoving(source, file.Stamp, destination, destinationRoot, () =>
        {
            FileStamp stamp = file.Stamp;
            ImageOperations.MoveFile(file, source, destination, confirmCopy, copied =>
            {
                recordCopy?.Invoke(copied);
                stamp = copied;
            }, preserveLastWrite: true);
            return stamp;
        });
    }

    private static void MoveIntoArchive(string history, PreviewCache.RemovalBatch? cleanup, VerifiedFile file,
        string source, string archive, Receipt receipt, Func<string, string, bool> confirmCopy)
    {
        string path = Path.Combine(history, $"{ReceiptPrefix(receipt.ArchiveLabel)}{Guid.NewGuid():N}.json");
        WriteReceipt(path, receipt);
        try
        {
            MoveWithCache(cleanup, file, source, receipt.ArchivePath, archive, confirmCopy,
                stamp => WriteReceipt(path, receipt with { ArchiveStamp = stamp }));
        }
        catch (Exception error) when (IsFileError(error))
        {
            DropUnusedReceipt(path, source, receipt.ArchivePath);
            throw;
        }
    }

    private static FileStream LockHistory(string historyBase) =>
        new(Path.Combine(historyBase, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static void WriteReceipt(string path, Receipt receipt)
    {
        string temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, receipt, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { ImageOperations.RemoveTemporary(temporary); }
    }

    private static void DropUnusedReceipt(string path, string output, string archive)
    {
        try
        {
            if (Exists(output) && !Exists(archive))
                File.Delete(path);
        }
        catch (Exception error) when (IsFileError(error)) { }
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
