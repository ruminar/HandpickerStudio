using System.IO;

namespace HandpickerStudio;

internal sealed record ArchiveCandidate(ImageEntry Image, FileStamp Stamp, string? CheckpointFile, OutputFolder Output,
    ArchiveHistory.ArchiveSource? SourceArchive = null, ArchiveRule? Rule = null, string? DestinationRootLocation = null);

internal sealed record CommentArchivePlan(Guid ProjectId, ArchiveCandidate[] Candidates, string[] Warnings, bool UnassignedOnly,
    ArchiveRule[]? Rules = null, int Unmatched = 0, FolderTarget? Folder = null, bool Independent = false)
{
    public int CheckpointCount => Candidates.Select(candidate => candidate.Image.CheckpointPath).OfType<string>()
        .Distinct(StringComparer.Ordinal).Count();
}

internal static partial class ArchiveHistory
{
    internal static CommentArchivePlan PlanByComment(Project[] projects, Project project, HeldLabel[] holds,
        string? checkpointPath, string[] terms, CancellationToken token, PreviewCache? cache = null,
        Action<ArchiveProgress>? reportProgress = null, bool includeDefault = false, FolderTarget? folder = null) =>
        PlanArchive(projects, project, holds, CheckpointSelection(checkpointPath), false, displayedUnassigned: null, terms, token, cache,
            reportProgress, includeDefault, folder: folder);

    internal static CommentArchivePlan PlanUnassignedByComment(Project[] projects, Project project, HeldLabel[] holds,
        ImageEntry[] displayed, string[] terms, CancellationToken token, PreviewCache? cache = null,
        Action<ArchiveProgress>? reportProgress = null, bool includeDefault = false) =>
        PlanArchive(projects, project, holds, selection: null, true,
            displayed.Where(IsUnassignedOutput).Select(image => image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase),
            terms, token, cache, reportProgress, includeDefault);

    internal static CommentArchivePlan PlanUnassigned(Project[] projects, Project project, HeldLabel[] holds, CancellationToken token,
        ArchiveRuleSet? ruleSet = null, PreviewCache? cache = null, Action<ArchiveProgress>? reportProgress = null) =>
        PlanArchive(projects, project, holds, selection: null, true, displayedUnassigned: null, [], token, cache, reportProgress,
            rules: ruleSet is null ? null : ActiveRules(ruleSet.Rules));

    internal static CommentArchivePlan PlanManualArchive(Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, FolderTarget? folder, ArchiveRuleSet? ruleSet, CancellationToken token, PreviewCache? cache = null,
        Action<ArchiveProgress>? reportProgress = null) =>
        PlanArchive(projects, project, holds, selection, false, displayedUnassigned: null, [], token, cache, reportProgress,
            rules: ruleSet is null ? null : ActiveRules(ruleSet.Rules), folder: folder);

    internal static CommentArchivePlan PlanByRules(Project[] projects, Project project, HeldLabel[] holds,
        string? checkpointPath, ArchiveRule[] rules, CancellationToken token, PreviewCache? cache = null,
        Action<ArchiveProgress>? reportProgress = null, bool includeDefault = false, FolderTarget? folder = null)
        => PlanArchive(projects, project, holds, CheckpointSelection(checkpointPath), false, displayedUnassigned: null,
            [], token, cache, reportProgress, includeDefault, ActiveRules(rules), folder);

    private static HashSet<string>? CheckpointSelection(string? path) => path is null ? null : new(StringComparer.Ordinal) { path };

    private static ArchiveRule[] ActiveRules(ArchiveRule[] rules) =>
        rules.Where(rule => rule.Enabled).Select(rule => rule.Normalize()).ToArray();

    private static CommentArchivePlan PlanArchive(Project[] projects, Project project, HeldLabel[] holds,
        HashSet<string>? selection, bool unassignedOnly, HashSet<string>? displayedUnassigned, string[] terms, CancellationToken token,
        PreviewCache? cache, Action<ArchiveProgress>? reportProgress, bool includeDefault = false, ArchiveRule[]? rules = null,
        FolderTarget? folder = null)
    {
        if (displayedUnassigned is { Count: 0 } && !includeDefault)
            return new(project.Id, [], [], unassignedOnly);

        bool readContentVersion = cache is not null && (terms.Length != 0 || rules?.Any(rule => !rule.MatchAll) == true);
        reportProgress?.Invoke(new(ArchiveProgressStage.Scanning));
        ImageEntry[]? folderImages = null;
        string[] folderWarnings = [];
        if (folder is not null)
        {
            if (folder.Folder.FromArchive || folder.Folder.ProjectId != project.Id || !project.Roots.Contains(folder.Folder.Root))
                throw new ArgumentException(UiText.Get("CommentArchivePlanInvalid"));
            FolderOperations.Revalidate(folder, token);
            if (!project.IsIndependent)
                (folderImages, folderWarnings) = FolderBrowser.ReadImages(folder.Folder, includeSubfolders: true, token, readContentVersion);
        }
        var (catalog, scan) = ScanForArchive(projects, project, holds, token, readContentVersion, includeDefault,
            folderImages?.ToLookup(image => image.Root.Id), project.IsIndependent ? folder?.Folder : null);
        var checkpoints = EligibleCheckpoints(catalog, selection);
        if (rules is not null && selection?.Count == 1 && checkpoints.Count == 0)
            throw new IOException(UiText.Get("ArchiveRuleCheckpointUnavailable"));
        var candidates = new List<ArchiveCandidate>();
        var archiveLocations = new Dictionary<Guid, string>();
        var warnings = folderWarnings.Concat(catalog.Warnings).Concat(scan.Warnings).Distinct().ToList();
        if (folderImages is not null)
        {
            int ownerExcluded = folderImages.Length - scan.Images.Count(image =>
                image.HasNoCheckpointMatch || image.CheckpointPath is { } path && image.Problem is null && checkpoints.ContainsKey(path));
            if (ownerExcluded > 0)
                warnings.Insert(0, UiText.Format("FolderArchiveOwnershipExcluded", ownerExcluded));
        }
        bool filterByComment = terms.Length != 0;
        int unreadable = 0;
        int unmatched = 0;
        int excludedByDate = 0;
        var today = DateOnly.FromDateTime(DateTime.Today);
        for (int index = 0; index < scan.Images.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            reportProgress?.Invoke(new(ArchiveProgressStage.Checking, index, scan.Images.Length));
            var image = scan.Images[index];
            Checkpoint? checkpoint = null;
            bool fromDefault = IsDefaultArchive(image);
            bool folderUnmatched = folder is not null && image.HasNoCheckpointMatch;
            bool eligible = project.IsIndependent ? fromDefault || HasIndependentOutputDate(image, today) : unassignedOnly
                ? (fromDefault && image.CheckpointPath is null) ||
                    (displayedUnassigned is null || displayedUnassigned.Contains(image.FullPath)) && HasUnassignedArchiveDate(image, today)
                : folderUnmatched ? HasPastOutputDate(image, today) :
                    image.CheckpointPath is { } owner && checkpoints.TryGetValue(owner, out checkpoint) &&
                        (fromDefault || HasArchiveDate(image, today));
            if (!eligible || (filterByComment && !JpegComments.IsJpeg(image.FullPath)))
            {
                if (!eligible && (project.IsIndependent || folderUnmatched || folder is not null && checkpoint is not null && image.Problem is null))
                    excludedByDate++;
                continue;
            }

            try
            {
                ArchiveSource? sourceArchive = null;
                string output = image.Root.OutputPath;
                string source = output;
                if (fromDefault)
                {
                    sourceArchive = ReadArchiveSource(image.Root, image.FullPath);
                    if (sourceArchive.CheckpointPath != image.CheckpointPath)
                    {
                        unreadable++;
                        continue;
                    }
                    source = sourceArchive.ArchiveRoot;
                }
                using var file = VerifiedFile.Open(image.FullPath, source);
                var stamp = file.Stamp;
                if (!fromDefault && !HasArchiveWriteTime(stamp, today))
                {
                    if (folder is not null || project.IsIndependent)
                        excludedByDate++;
                    continue;
                }
                ArchiveRule? rule = null;
                if (rules is not null)
                {
                    rule = FirstMatchingRule(rules, fromDefault, JpegComments.IsJpeg(image.FullPath),
                        () => ReadArchiveComment(image, file, cache, token));
                    if (rule is null)
                    {
                        unmatched++;
                        continue;
                    }
                }
                else if (filterByComment && !JpegComments.Matches(ReadArchiveComment(image, file, cache, token), terms))
                    continue;
                string? archiveLocation = null;
                if ((project.IsIndependent || rule is not null || folder is not null) && !archiveLocations.TryGetValue(image.Root.Id, out archiveLocation))
                {
                    archiveLocation = ArchiveDirectory.ResolvePhysicalPath(image.Root.ArchivePath, token, allowMissing: true);
                    archiveLocations.Add(image.Root.Id, archiveLocation);
                }
                candidates.Add(new(image, stamp, checkpoint?.FullPath, catalog.OutputFolders[output], sourceArchive, rule, archiveLocation));

            }
            catch (Exception error) when (IsFileError(error) || JpegComments.IsReadError(error)) { unreadable++; }
        }

        reportProgress?.Invoke(new(ArchiveProgressStage.Checking, scan.Images.Length, scan.Images.Length));
        if (unreadable > 0)
            warnings.Add(UiText.Format(filterByComment || rules is not null ? "JpegCommentsUnreadable" : "ArchiveImagesUnreadable", unreadable));
        if (excludedByDate > 0)
            warnings.Add(UiText.Format(project.IsIndependent ? "IndependentArchiveDateExcluded" : "FolderArchiveDateExcluded", excludedByDate));
        return new(project.Id, candidates.ToArray(), warnings.ToArray(), unassignedOnly, rules, unmatched, folder, project.IsIndependent);
    }

    private static string? ReadArchiveComment(ImageEntry image, VerifiedFile file, PreviewCache? cache, CancellationToken token)
    {
        if (cache is not null && image.ContentVersion is { } version && version.Matches(file.Stamp) &&
            cache.TryReadComment(image.FullPath, version, file.Stamp, out string? cached))
            return cached;
        return JpegComments.Read(file, token);
    }

    internal static ArchiveRule? FirstMatchingRule(ArchiveRule[] rules, bool fromDefault, bool isJpeg, Func<string?> readComment)
    {
        bool read = false;
        string? comment = null;
        foreach (var rule in rules)
        {
            if (fromDefault && rule.Label == ArchiveLabels.Default)
                continue;
            if (rule.MatchAll)
                return rule;
            if (!isJpeg)
                continue;
            if (!read)
            {
                comment = readComment();
                read = true;
            }
            if (JpegComments.Matches(comment, rule.Terms))
                return rule;
        }
        return null;
    }

    internal static bool IsDefaultArchive(ImageEntry image) => image.FromArchive &&
        string.Equals(image.ArchiveLabel, ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase);

    private static (Catalog Catalog, ImageScan Scan) ScanForArchive(Project[] projects, Project project, HeldLabel[] holds,
        CancellationToken token, bool readContentVersion, bool includeDefault = false, ILookup<Guid, ImageEntry>? candidates = null,
        FolderLocation? scope = null, Predicate<string>? approvedPath = null)
    {
        var catalog = CatalogService.ReadCatalog(projects, project, token, includeRatings: false);
        return (catalog, CatalogService.ReadImages(project, catalog, project.IsIndependent ? [] : [.. holds, .. catalog.ObservedHolds], token,
            includeArchive: false, archiveLabel: includeDefault ? ArchiveLabels.Default : null, candidates: candidates,
            projects: projects, scanIndependentImages: project.IsIndependent, scope: scope, approvedPath: approvedPath,
            readContentVersion: readContentVersion));
    }

    private static Dictionary<string, Checkpoint> EligibleCheckpoints(Catalog catalog, HashSet<string>? selection) =>
        catalog.Checkpoints.Where(item => !item.SharedRelativePath && (selection?.Contains(item.RelativePath) ?? true))
            .ToDictionary(item => item.RelativePath, StringComparer.Ordinal);

    private static bool IsUnassignedOutput(ImageEntry image) => !image.FromArchive && image.CheckpointPath is null && image.Problem is not null;

    internal static bool HasUnassignedArchiveDate(ImageEntry image, DateOnly today) => IsUnassignedOutput(image) && HasPastOutputDate(image, today);

    internal static bool HasArchiveDate(ImageEntry image, DateOnly today) => image.Problem is null && HasPastOutputDate(image, today);

    private static bool HasPastOutputDate(ImageEntry image, DateOnly today) => !image.FromArchive &&
        LastBucket(image.RelativePath) is { } day && day < today;

    private static bool HasIndependentOutputDate(ImageEntry image, DateOnly today) => !image.FromArchive &&
        (LastBucket(image.RelativePath, ignoreInvalidDates: true) is not { } day || day < today);

    private static bool HasArchiveWriteTime(FileStamp stamp, DateOnly today) => stamp.LastWrite != 0 &&
        DateOnly.FromDateTime(DateTime.FromFileTime(stamp.LastWrite)) < today;
}
