using System.IO;

namespace HandpickerStudio;

internal sealed record ArchiveCandidate(ImageEntry Image, FileStamp Stamp, string CheckpointFile, OutputFolder Output);

internal sealed record CommentArchivePlan(Guid ProjectId, ArchiveCandidate[] Candidates, string[] Warnings)
{
    public int CheckpointCount => Candidates.Select(candidate => candidate.Image.CheckpointPath).Distinct(StringComparer.Ordinal).Count();
}

internal static partial class ArchiveHistory
{
    internal static CommentArchivePlan PlanByComment(Project[] projects, Project project, HeldLabel[] holds,
        string? checkpointPath, string[] terms, CancellationToken token, PreviewCache? cache = null)
    {
        if (terms.Length == 0)
            return new(project.Id, [], []);

        var (catalog, scan) = ScanForArchive(projects, project, holds, token);
        var checkpoints = EligibleCheckpoints(catalog, checkpointPath is null ? null : new(StringComparer.Ordinal) { checkpointPath });
        var candidates = new List<ArchiveCandidate>();
        int unreadable = 0;
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var image in scan.Images)
        {
            token.ThrowIfCancellationRequested();
            if (image.CheckpointPath is not { } owner || !checkpoints.TryGetValue(owner, out var checkpoint) ||
                !HasArchiveDate(image, today) || !JpegComments.IsJpeg(image.FullPath))
                continue;

            try
            {
                string output = ImageOperations.GetImageRoot(project, image);
                using var file = VerifiedFile.Open(image.FullPath, output);
                var stamp = file.Stamp;
                if (!HasArchiveWriteTime(stamp, today))
                    continue;
                if (cache is null || image.ContentVersion is not { } version || !version.Matches(stamp) ||
                    !cache.TryReadComment(image.FullPath, version, stamp, out string? comment))
                    comment = JpegComments.Read(file, token);
                if (JpegComments.Matches(comment, terms))
                    candidates.Add(new(image, stamp, checkpoint.FullPath, catalog.OutputFolders[output]));
            }
            catch (Exception error) when (JpegComments.IsReadError(error)) { unreadable++; }
        }

        var warnings = catalog.Warnings.Concat(scan.Warnings).Distinct().ToList();
        if (unreadable > 0)
            warnings.Add(UiText.Format("JpegCommentsUnreadable", unreadable));
        return new(project.Id, candidates.ToArray(), warnings.ToArray());
    }

    private static (Catalog Catalog, ImageScan Scan) ScanForArchive(Project[] projects, Project project, HeldLabel[] holds, CancellationToken token)
    {
        var catalog = CatalogService.ReadCatalog(projects, project, token, includeRatings: false);
        return (catalog, CatalogService.ReadImages(project, catalog, [.. holds, .. catalog.ObservedHolds], token, includeArchive: false));
    }

    private static Dictionary<string, Checkpoint> EligibleCheckpoints(Catalog catalog, HashSet<string>? selection) =>
        catalog.Checkpoints.Where(item => !item.SharedRelativePath && (selection?.Contains(item.RelativePath) ?? true))
            .ToDictionary(item => item.RelativePath, StringComparer.Ordinal);

    internal static bool HasArchiveDate(ImageEntry image, DateOnly today) => !image.FromArchive && image.Problem is null &&
        LastBucket(image.RelativePath) is { } day && day < today;

    private static bool HasArchiveWriteTime(FileStamp stamp, DateOnly today) => stamp.LastWrite != 0 &&
        DateOnly.FromDateTime(DateTime.FromFileTime(stamp.LastWrite)) < today;
}
