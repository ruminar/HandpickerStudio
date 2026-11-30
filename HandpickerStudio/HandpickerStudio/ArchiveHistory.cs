using System.Globalization;
using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record Receipt(Guid RootId, string? CheckpointPath, string OutputPath, string ArchivePath,
        string OutputLocation, FileStamp ArchiveStamp);

    internal static string? Run(string historyBase, Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, bool restore, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup,
        bool quiet = false, CommentArchivePlan? plan = null)
    {
        if (plan is not null && (restore || plan.ProjectId != project.Id || plan.Candidates.Length == 0 ||
            plan.UnassignedOnly && selection is not null))
            throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));

        ArchiveDirectory.RequireManagedDirectory(historyBase);
        Directory.CreateDirectory(historyBase);
        using var writeLock = new FileStream(Path.Combine(historyBase, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string history = Path.Combine(historyBase, project.Id.ToString("N"));
        ArchiveDirectory.RequireManagedDirectory(history);
        Directory.CreateDirectory(history);

        var result = new Result();
        if (restore)
            Restore(history, projects, project, selection, confirmCopy, cleanup, result);
        else
            Archive(history, projects, project, holds, selection, confirmCopy, cleanup, result, plan);
        return quiet && !result.HasWarnings ? null : result.Format(restore, plan is not null);
    }

    private static void Archive(string history, Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result,
        CommentArchivePlan? plan)
    {
        var (catalog, scan) = ScanForArchive(projects, project, holds, CancellationToken.None);
        foreach (string warning in (plan?.Warnings ?? []).Concat(catalog.Warnings).Concat(scan.Warnings).Distinct())
            result.Report(warning);

        var checkpoints = EligibleCheckpoints(catalog, selection);
        var pending = plan?.Candidates.ToDictionary(item => item.Image.FullPath, StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<CleanupSource>();
        foreach (var image in scan.Images)
        {
            ArchiveCandidate? approved = null;
            if (pending is not null && !pending.TryGetValue(image.FullPath, out approved))
                continue;
            DateOnly today = DateOnly.FromDateTime(DateTime.Today);
            Checkpoint? checkpoint = null;
            bool eligible = plan?.UnassignedOnly == true
                ? HasUnassignedArchiveDate(image, today)
                : image.CheckpointPath is { } owner && checkpoints.TryGetValue(owner, out checkpoint) && HasArchiveDate(image, today);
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
                using var file = VerifiedFile.Open(image.FullPath, output, forMove: true);
                if (!HasArchiveWriteTime(file.Stamp, today) ||
                    (approved is not null && file.Stamp != approved.Stamp))
                    continue;

                pending?.Remove(image.FullPath);
                string destination = checkpoint is null ? ImageOperations.PrepareUnassignedArchiveDestination(project, image) :
                    ImageOperations.PrepareArchiveDestination(image, checkpoint, image.Root);
                if (Exists(destination))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn", destination));

                string receiptPath = Path.Combine(history, $"{Guid.NewGuid():N}.json");
                var receipt = new Receipt(image.Root.Id, image.CheckpointPath, image.FullPath, destination, resolvedOutput, file.Stamp);
                WriteReceipt(receiptPath, receipt);
                try
                {
                    MoveWithCache(cleanup, file, image.FullPath, destination, ArchiveDirectory.GetPath(project.Id, image.Root),
                        confirmCopy, stamp => WriteReceipt(receiptPath, receipt with { ArchiveStamp = stamp }));
                }
                catch (Exception error) when (IsFileError(error))
                {
                    DropUnusedReceipt(receiptPath, image.FullPath, destination);
                    throw;
                }
                result.Moved++;
                sources.Add(new(Path.GetDirectoryName(image.FullPath)!, output, resolvedOutput));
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
        Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, Result result)
    {
        var referenceRoots = ReferenceRootCheck.Inspect(project, CancellationToken.None);
        var roots = project.Roots.Where(root => root.Enabled).ToDictionary(root => root.Id);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<CleanupSource>();
        foreach (string receiptPath in Directory.EnumerateFiles(history, "*.json"))
        {
            try
            {
                Receipt receipt;
                using (var input = VerifiedFile.Open(receiptPath, history))
                using (var stream = input.OpenStream())
                    receipt = JsonSerializer.Deserialize<Receipt>(stream, JsonOptions) ?? throw new IOException(UiText.Get("CouldNotReadTheMoveRecord"));
                if (selection is not null && (receipt.CheckpointPath is not { } checkpoint || !selection.Contains(checkpoint)))
                    continue;
                if (!roots.TryGetValue(receipt.RootId, out var root))
                    throw new IOException(UiText.Format("TheReferenceRootIsDisabledOrUnregistered", receipt.OutputPath));
                string? blocked = referenceRoots.Conflicts.FirstOrDefault(conflict => conflict.Affects(root.Id))?.Message ??
                    referenceRoots.OutputErrors.GetValueOrDefault(root.Id) ?? referenceRoots.ArchiveErrors.GetValueOrDefault(root.Id);
                if (blocked is not null)
                {
                    if (reported.Add(blocked))
                        result.Report(blocked);
                    continue;
                }

                string archive = ArchiveDirectory.GetPath(project.Id, root);
                string output = root.OutputPath;
                RequireFileBelow(receipt.OutputPath, output);
                RequireFileBelow(receipt.ArchivePath, archive);
                if (receipt.CheckpointPath is null &&
                    !receipt.ArchivePath.Equals(Path.Combine(archive, ArchiveDirectory.UnassignedFolderName,
                        Path.GetRelativePath(output, receipt.OutputPath)), StringComparison.OrdinalIgnoreCase))
                    throw new IOException(UiText.Get("TheRecordedPathsDoNotMatchTheCurrent"));
                if (!Directory.Exists(output) || !Directory.Exists(archive))
                    throw new IOException(UiText.Format("CouldNotAccessOutputOrArchive", receipt.OutputPath));
                ArchiveDirectory.RequireManagedDirectory(Path.GetDirectoryName(archive)!);
                ArchiveDirectory.RequireManagedDirectory(archive);
                string archiveLocation = CatalogService.ResolveExistingDirectory(archive);
                if (!CatalogService.ResolveExistingDirectory(output).Equals(receipt.OutputLocation, StringComparison.OrdinalIgnoreCase) ||
                    WorkspacePaths.Overlap(receipt.OutputLocation, archiveLocation))
                    throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", receipt.OutputPath));

                if (!Exists(receipt.ArchivePath))
                {
                    File.Delete(receiptPath);
                    result.Missing++;
                    continue;
                }
                if (Exists(receipt.OutputPath))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", receipt.OutputPath));

                using (var file = VerifiedFile.Open(receipt.ArchivePath, archive, receipt.ArchiveStamp, forMove: true))
                {
                    ImageOperations.CreateBelow(output, Path.GetDirectoryName(receipt.OutputPath)!);
                    MoveWithCache(cleanup, file, receipt.ArchivePath, receipt.OutputPath, output, confirmCopy);
                }
                result.Moved++;
                sources.Add(new(Path.GetDirectoryName(receipt.ArchivePath)!, archive, archiveLocation, receipt.CheckpointPath));
                File.Delete(receiptPath);
            }
            catch (Exception error) when (IsFileError(error))
            {
                result.Report(error.Message);
            }
        }
        if (sources.Count != 0)
            PruneEmptyDirectories(sources, CatalogService.ReadOutputFolders(projects, CancellationToken.None).Values, result);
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

        public string Format(bool restore, bool selective)
        {
            var lines = new List<string> { restore ? UiText.Format("ImagesRestoredToOutput", Moved) : UiText.Format("ImagesArchived", Moved) };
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
