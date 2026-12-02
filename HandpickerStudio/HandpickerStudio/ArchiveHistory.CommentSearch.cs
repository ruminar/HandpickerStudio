using System.IO;

namespace HandpickerStudio;

internal sealed record ArchiveCandidate(ImageEntry Image, FileStamp Stamp, string? CheckpointFile, OutputFolder Output,
    ArchiveHistory.RestoreCandidate? PreviousMove = null);

internal sealed record CommentArchivePlan(Guid ProjectId, ArchiveCandidate[] Candidates, string[] Warnings, bool UnassignedOnly)
{
    public int CheckpointCount => Candidates.Select(candidate => candidate.Image.CheckpointPath).OfType<string>()
        .Distinct(StringComparer.Ordinal).Count();
}

internal static partial class ArchiveHistory
{
    internal static CommentArchivePlan PlanByComment(Project[] projects, Project project, HeldLabel[] holds,
        string? checkpointPath, string[] terms, CancellationToken token, PreviewCache? cache = null,
        Action<ArchiveProgress>? reportProgress = null, string? includeDefaultFromHistory = null) =>
        PlanArchive(projects, project, holds, checkpointPath, false, displayedUnassigned: null, terms, token, cache,
            reportProgress, includeDefaultFromHistory);

    internal static CommentArchivePlan PlanUnassignedByComment(Project[] projects, Project project, HeldLabel[] holds,
        ImageEntry[] displayed, string[] terms, CancellationToken token, PreviewCache? cache = null,
        Action<ArchiveProgress>? reportProgress = null, string? includeDefaultFromHistory = null) =>
        PlanArchive(projects, project, holds, checkpointPath: null, true,
            displayed.Where(IsUnassignedOutput).Select(image => image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase),
            terms, token, cache, reportProgress, includeDefaultFromHistory);

    internal static CommentArchivePlan PlanUnassigned(Project[] projects, Project project, HeldLabel[] holds, CancellationToken token) =>
        PlanArchive(projects, project, holds, checkpointPath: null, true, displayedUnassigned: null, [], token, cache: null, reportProgress: null);

    private static CommentArchivePlan PlanArchive(Project[] projects, Project project, HeldLabel[] holds,
        string? checkpointPath, bool unassignedOnly, HashSet<string>? displayedUnassigned, string[] terms, CancellationToken token,
        PreviewCache? cache, Action<ArchiveProgress>? reportProgress, string? includeDefaultFromHistory = null)
    {
        if (displayedUnassigned is { Count: 0 } && includeDefaultFromHistory is null)
            return new(project.Id, [], [], unassignedOnly);

        reportProgress?.Invoke(new(ArchiveProgressStage.Scanning));
        var (catalog, scan) = ScanForArchive(projects, project, holds, token, includeDefaultFromHistory is not null);
        var checkpoints = EligibleCheckpoints(catalog, checkpointPath is null ? null : new(StringComparer.Ordinal) { checkpointPath });
        var candidates = new List<ArchiveCandidate>();
        var warnings = catalog.Warnings.Concat(scan.Warnings).Distinct().ToList();
        var defaultMoves = includeDefaultFromHistory is not null && scan.Images.Any(image => image.FromArchive)
            ? ReadDefaultMoves(includeDefaultFromHistory, project.Id, warnings, token) : null;
        bool filterByComment = terms.Length != 0;
        int unreadable = 0;
        var today = DateOnly.FromDateTime(DateTime.Today);
        for (int index = 0; index < scan.Images.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            reportProgress?.Invoke(new(ArchiveProgressStage.Checking, index, scan.Images.Length));
            var image = scan.Images[index];
            Checkpoint? checkpoint = null;
            bool fromDefault = IsDefaultArchive(image);
            bool eligible = unassignedOnly
                ? (fromDefault && image.CheckpointPath is null) ||
                    (displayedUnassigned is null || displayedUnassigned.Contains(image.FullPath)) && HasUnassignedArchiveDate(image, today)
                : image.CheckpointPath is { } owner && checkpoints.TryGetValue(owner, out checkpoint) &&
                    (fromDefault || HasArchiveDate(image, today));
            if (!eligible || (filterByComment && !JpegComments.IsJpeg(image.FullPath)))
                continue;

            try
            {
                RestoreCandidate? previousMove = null;
                string output = image.Root.OutputPath;
                string source = output;
                if (fromDefault)
                {
                    if (defaultMoves?.GetValueOrDefault(image.FullPath) is not { } move ||
                        move.Receipt.RootId != image.Root.Id || move.Receipt.CheckpointPath != image.CheckpointPath)
                    {
                        unreadable++;
                        continue;
                    }
                    var (archive, location) = ValidateRestoreLocation(project, image.Root, move.Receipt);
                    string archiveRelative = image.RelativePath.Split('/', 3)[2].Replace('/', Path.DirectorySeparatorChar);
                    if (!Path.GetRelativePath(output, move.Receipt.OutputPath).Equals(archiveRelative, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(UiText.Get("TheRecordedPathsDoNotMatchTheCurrent"));
                    previousMove = new(move.Path, move.Receipt, image.Root, location);
                    source = archive;
                }
                using var file = VerifiedFile.Open(image.FullPath, source, previousMove?.Receipt.ArchiveStamp);
                var stamp = file.Stamp;
                if (!fromDefault && !HasArchiveWriteTime(stamp, today))
                    continue;
                if (filterByComment)
                {
                    if (cache is null || image.ContentVersion is not { } version || !version.Matches(stamp) ||
                        !cache.TryReadComment(image.FullPath, version, stamp, out string? comment))
                        comment = JpegComments.Read(file, token);
                    if (!JpegComments.Matches(comment, terms))
                        continue;
                }
                candidates.Add(new(image, stamp, checkpoint?.FullPath, catalog.OutputFolders[output], previousMove));
            }
            catch (Exception error) when (JpegComments.IsReadError(error)) { unreadable++; }
        }

        reportProgress?.Invoke(new(ArchiveProgressStage.Checking, scan.Images.Length, scan.Images.Length));
        if (unreadable > 0)
            warnings.Add(UiText.Format(filterByComment ? "JpegCommentsUnreadable" : "ArchiveImagesUnreadable", unreadable));
        return new(project.Id, candidates.ToArray(), warnings.ToArray(), unassignedOnly);
    }

    private static Dictionary<string, (string Path, Receipt Receipt)?> ReadDefaultMoves(string historyBase, Guid projectId,
        List<string> warnings, CancellationToken token)
    {
        var moves = new Dictionary<string, (string Path, Receipt Receipt)?>(StringComparer.OrdinalIgnoreCase);
        string history = Path.Combine(historyBase, projectId.ToString("N"));
        if (!ArchiveDirectory.RequireManagedDirectory(historyBase) || !ArchiveDirectory.RequireManagedDirectory(history))
            return moves;
        string prefix = ReceiptPrefix(ArchiveLabels.Default);
        foreach (string path in Directory.EnumerateFiles(history, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (HasReceiptPrefix(path) && !Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var receipt = ReadReceipt(path, history);
                if (string.Equals(receipt.ArchiveLabel, ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(receipt.ArchivePath) && !moves.TryAdd(receipt.ArchivePath, (path, receipt)))
                    moves[receipt.ArchivePath] = null;
            }
            catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
        }
        return moves;
    }

    internal static bool IsDefaultArchive(ImageEntry image) => image.FromArchive &&
        string.Equals(image.ArchiveLabel, ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase);

    private static (Catalog Catalog, ImageScan Scan) ScanForArchive(Project[] projects, Project project, HeldLabel[] holds,
        CancellationToken token, bool includeDefault = false)
    {
        var catalog = CatalogService.ReadCatalog(projects, project, token, includeRatings: false);
        return (catalog, CatalogService.ReadImages(project, catalog, [.. holds, .. catalog.ObservedHolds], token,
            includeArchive: false, archiveLabel: includeDefault ? ArchiveLabels.Default : null));
    }

    private static Dictionary<string, Checkpoint> EligibleCheckpoints(Catalog catalog, HashSet<string>? selection) =>
        catalog.Checkpoints.Where(item => !item.SharedRelativePath && (selection?.Contains(item.RelativePath) ?? true))
            .ToDictionary(item => item.RelativePath, StringComparer.Ordinal);

    private static bool IsUnassignedOutput(ImageEntry image) => !image.FromArchive && image.CheckpointPath is null && image.Problem is not null;

    internal static bool HasUnassignedArchiveDate(ImageEntry image, DateOnly today) => IsUnassignedOutput(image) && HasPastOutputDate(image, today);

    internal static bool HasArchiveDate(ImageEntry image, DateOnly today) => image.Problem is null && HasPastOutputDate(image, today);

    private static bool HasPastOutputDate(ImageEntry image, DateOnly today) => !image.FromArchive &&
        LastBucket(image.RelativePath) is { } day && day < today;

    private static bool HasArchiveWriteTime(FileStamp stamp, DateOnly today) => stamp.LastWrite != 0 &&
        DateOnly.FromDateTime(DateTime.FromFileTime(stamp.LastWrite)) < today;
}
