using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HandpickerStudio;

internal enum Rating { God, Favorite, Nice, Keep, Delete, None, Unavailable }

internal sealed record Checkpoint(Project Project, string RelativePath, string FullPath, string SafeName,
    string? SourceFolder = null, bool SharedRelativePath = false)
{
    public string Name => Path.GetFileNameWithoutExtension(RelativePath);
    public string RootPath => SourceFolder ?? Project.CheckpointPath;

    public void RequireUniquePath()
    {
        if (SharedRelativePath)
            throw new IOException(UiText.Format("MultipleLocationsContainACheckpointWithTheSame", RelativePath));
    }
}

internal sealed record CheckpointGroup(string Name, Checkpoint[] Items, Rating Rating);

internal sealed record RootStatus(ImageRoot Root, string Status)
{
    public string Action => Root.Enabled ? UiText.Get("Disable") : UiText.Get("Enable");
}

internal sealed record ImageEntry(string FullPath, string RelativePath, string Location, string? CheckpointPath, string? Problem,
    ImageRoot Root, bool FromArchive, string[] PossibleOwners, HeldLabel[]? LegacyHolds = null, ImageVersion? ContentVersion = null,
    string? ArchiveLabel = null, bool HasNoCheckpointMatch = false)
{
    private static readonly long UnknownCreationTime = DateTime.FromFileTimeUtc(0).Ticks;
    public string Name => Path.GetFileName(FullPath);
    public string ArchiveBadgeText =>
        string.IsNullOrEmpty(ArchiveLabel) || ArchiveLabel.Equals(ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase)
            ? ""
            : StringInfo.GetNextTextElement(ArchiveLabel);
    internal long? CreationTimeUtcTicks => ContentVersion is { Created: var ticks } && ticks > UnknownCreationTime ? ticks : null;
    public DateTime? LocalCreationTime => CreationTimeUtcTicks is { } ticks
        ? new DateTime(ticks, DateTimeKind.Utc).ToLocalTime()
        : null;
}

internal enum GalleryImageOrder { Lexical, NewestFirst, OldestFirst }

internal sealed record Catalog(Checkpoint[] Checkpoints, CheckpointGroup[] Groups,
    ILookup<string, Checkpoint> Labels, HeldLabel[] ObservedHolds, string CollisionReport, string[] Warnings, bool IsComplete,
    IReadOnlyDictionary<string, OutputFolder> OutputFolders, string[] UnconfirmedOutputs);

internal sealed record OutputFolder(string Location, string PhysicalPath, string HoldPath);

internal sealed record ImageScan(ImageEntry[] Images, RootStatus[] Roots, string[] Warnings);
internal sealed record IndependentImageTotals(int OutputCount, Dictionary<string, (int Count, string[] OutputPaths)> Labels, bool IsPartial);

internal static partial class CatalogService
{
    private static readonly (Rating Rating, string Label)[] RatingGroups =
    [
        (Rating.God, "👑 god!"), (Rating.Favorite, "💛 favorite"), (Rating.Nice, "👍 nice"),
        (Rating.Keep, "✔ keep"), (Rating.Delete, "🗑 delete"), (Rating.None, "— none"),
        (Rating.Unavailable, UiText.Get("RatingsUnavailable"))
    ];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    private static readonly Comparer<string> CheckpointOrder = Comparer<string>.Create(CompareCheckpointPaths);

    internal static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    [GeneratedRegex("[^0-9A-Za-z_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeLabelCharacters();

    [GeneratedRegex("_{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedUnderscores();

    [GeneratedRegex("^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedWindowsName();

    public static Catalog ReadCatalog(Project[] projects, Project active, CancellationToken token, bool includeRatings = true)
    {
        if (active.IsIndependent)
            return new([], [], IndexLabels([]), [], "", [], true, ReadOutputFolders([active], token), []);

        projects = projects.Where(project => !project.IsIndependent).ToArray();
        List<Checkpoint> checkpoints = [];
        List<string> warnings = [];
        HashSet<Guid> incomplete = [];
        foreach (Project project in projects)
            checkpoints.AddRange(ReadCheckpoints(project, error =>
            {
                incomplete.Add(project.Id);
                warnings.Add(UiText.Format("CheckpointList", project.Name, error));
            }, token));

        var outputFolders = ReadOutputFolders(projects, token);
        var unconfirmedOutputs = projects.Where(project => incomplete.Contains(project.Id)).SelectMany(project => project.Roots)
            .Select(root => outputFolders[root.OutputPath].PhysicalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var labels = IndexLabels(checkpoints);
        var (heldLabels, report) = FindLabelCollisions(labels, outputFolders, token);

        var activeModels = checkpoints.Where(item => item.Project.Id == active.Id).ToArray();
        var duplicates = activeModels.GroupBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeCheckpoints = activeModels.DistinctBy(item => item.RelativePath, StringComparer.Ordinal)
            .Select(item => duplicates.Contains(item.RelativePath) ? item with { SharedRelativePath = true } : item)
            .OrderBy(item => item.RelativePath, CheckpointOrder).ToArray();
        bool isComplete = warnings.Count == 0;
        var ratings = includeRatings ? ReadRatings(active.EvaluationPath, warnings) : null;
        var byRating = activeCheckpoints.ToLookup(item => ratings?.GetValueOrDefault(item.RelativePath, Rating.None) ?? Rating.Unavailable);
        var groups = RatingGroups.Where(group => group.Rating != Rating.Unavailable || byRating.Contains(Rating.Unavailable))
            .Select(group => new CheckpointGroup(group.Label, byRating[group.Rating].ToArray(), group.Rating)).ToArray();
        return new(activeCheckpoints, groups, labels, heldLabels, report, warnings.Distinct().ToArray(), isComplete,
            outputFolders, unconfirmedOutputs);
    }

    private static (HeldLabel[] Holds, string Report) FindLabelCollisions(ILookup<string, Checkpoint> labels,
        IReadOnlyDictionary<string, OutputFolder> outputFolders, CancellationToken token)
    {
        List<HeldLabel> holds = [];
        List<string> reports = [];
        foreach (var group in labels.Where(group => group.Skip(1).Any()).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var candidates = group.Distinct().ToArray();
            var conflicting = new HashSet<Checkpoint>();
            for (int first = 0; first < candidates.Length; first++)
            {
                var left = candidates[first];
                for (int second = first + 1; second < candidates.Length; second++)
                {
                    var right = candidates[second];
                    var shared = SharedOutputs(left.Project, right.Project, outputFolders).ToArray();
                    if (shared.Length == 0 && left.Project.Id != right.Project.Id)
                        continue;
                    conflicting.Add(left);
                    conflicting.Add(right);
                    foreach (string path in shared)
                    {
                        holds.Add(new(path, group.Key, Scoped: true));
                        holds.Add(new(path, left.SafeName, Scoped: true));
                        holds.Add(new(path, right.SafeName, Scoped: true));
                    }
                }
            }
            if (conflicting.Count > 0)
                reports.Add(UiText.Format("SavedLabel", group.Key, Environment.NewLine) + string.Join(Environment.NewLine,
                    conflicting.OrderBy(item => item.Project.Name).ThenBy(item => item.RelativePath)
                        .Select(item => $"{item.Project.Name} | {item.SafeName} | {item.FullPath}")));
        }
        return (holds.DistinctBy(HoldKey).ToArray(), string.Join(Environment.NewLine + Environment.NewLine, reports));
    }

    private static IEnumerable<string> SharedOutputs(Project left, Project right, IReadOnlyDictionary<string, OutputFolder> outputFolders)
    {
        foreach (var first in left.Roots)
        {
            var firstFolder = outputFolders[first.OutputPath];
            foreach (var second in right.Roots)
            {
                var secondFolder = outputFolders[second.OutputPath];
                if (WorkspacePaths.Within(firstFolder.PhysicalPath, secondFolder.PhysicalPath))
                    yield return firstFolder.HoldPath;
                else if (WorkspacePaths.Within(secondFolder.PhysicalPath, firstFolder.PhysicalPath))
                    yield return secondFolder.HoldPath;
            }
        }
    }

    internal static Dictionary<string, OutputFolder> ReadOutputFolders(Project[] projects, CancellationToken token) =>
        projects.SelectMany(project => project.Roots).Select(root => root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path, path => ResolveOutputFolder(path, token), StringComparer.OrdinalIgnoreCase);

    private static OutputFolder ResolveOutputFolder(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string location = path;
        try
        {
            location = ResolveExistingDirectory(path);
            var (physicalPath, localSharePath) = ArchiveDirectory.ResolvePhysicalLocation(path, token);
            string holdPath = localSharePath ?? (physicalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                ? @"\\" + physicalPath[8..]
                : location);
            return new(location, physicalPath, holdPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(location, location, location);
        }
    }

    internal static string ResolveExistingDirectory(string path)
    {
        string resolved = ArchiveDirectory.ResolveExistingPath(path);
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            resolved = @"\\" + resolved[8..];
        else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal) && resolved.Length > 5 && resolved[5] == ':')
            resolved = resolved[4..];
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static int CompareCheckpointPaths(string left, string right)
    {
        // ComfyUI sorts Windows relative paths in Python before Suite replaces path separators.
        var first = left.EnumerateRunes();
        var second = right.EnumerateRunes();
        while (first.MoveNext())
        {
            if (!second.MoveNext())
                return 1;
            int firstValue = first.Current.Value == '/' ? '\\' : first.Current.Value;
            int secondValue = second.Current.Value == '/' ? '\\' : second.Current.Value;
            if (firstValue != secondValue)
                return firstValue.CompareTo(secondValue);
        }
        return second.MoveNext() ? -1 : 0;
    }

    internal static IEnumerable<Checkpoint> ReadCheckpoints(Project project, Action<string> warn, CancellationToken token)
    {
        foreach (var folder in project.ModelFolders)
        {
            token.ThrowIfCancellationRequested();
            if (folder.AllowMissing && !DirectoryAvailable(folder.Path, warn,
                allowMissing: Directory.Exists(Directory.GetParent(folder.Path)?.Parent?.FullName)))
                continue;

            foreach (string path in EnumerateCheckpoints(folder.Path, warn, token))
            {
                string relative = RelativePath(folder.Path, path);
                yield return new(project, relative, path, SafeName(relative), folder.Path);
            }
        }
    }

    internal static Dictionary<string, Rating>? ReadRatings(string path, List<string> warnings)
    {
        if (path.Length == 0)
        {
            warnings.Add(UiText.Get("NoRatingsJSONIsConfiguredSelectOneIn"));
            return null;
        }

        try
        {
            using var stream = OpenForReading(path);
            using var document = JsonDocument.Parse(stream);
            return ParseRatings(document.RootElement);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            warnings.Add(UiText.Format("CouldNotReadTheRatingsJSON", exception.Message));
            return null;
        }
    }

    internal static Dictionary<string, Rating> ParseRatings(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number != 1 ||
            !root.TryGetProperty("statuses", out var statuses) || statuses.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(UiText.Get("SelectAVersionRatingsDatabase"));

        var ratings = new Dictionary<string, Rating>(StringComparer.Ordinal);
        foreach (var property in statuses.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object || !property.Value.TryGetProperty("status", out var status) ||
                status.ValueKind != JsonValueKind.String)
                throw new InvalidDataException(UiText.Get("TheRatingRecordFormatIsInvalid"));

            if (!SuiteEvaluation.ParseRating(status.GetString(), out Rating rating))
                throw new InvalidDataException(UiText.Get("TheFileContainsAnUnsupportedRatingValue"));
            if (!ratings.TryAdd(property.Name, rating))
                throw new InvalidDataException(UiText.Get("TheRatingsJSONContainsDuplicateKeys"));
        }

        return ratings;
    }

    public static ImageScan ReadImages(Project active, Catalog catalog, HeldLabel[] holds, CancellationToken token,
        bool includeArchive = true, string? archiveLabel = null, ILookup<Guid, ImageEntry>? candidates = null,
        bool prepareArchive = true, Project[]? projects = null, bool scanIndependentImages = false, FolderLocation? scope = null,
        Predicate<string>? approvedPath = null, bool readContentVersion = true)
    {
        List<ImageEntry> images = [];
        List<RootStatus> roots = [];
        HashSet<string>? archiveOwners = null;
        var referenceRoots = ReferenceRootCheck.Inspect(active, token, projects: projects, validateArchiveLayout: true);
        var warnings = referenceRoots.Conflicts.Select(conflict => conflict.Message).ToList();
        var holdPaths = holds.Select(hold => hold.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(path => path,
            path => (catalog.OutputFolders.GetValueOrDefault(path) ?? ResolveOutputFolder(path, token)).PhysicalPath,
            StringComparer.OrdinalIgnoreCase);
        foreach (ImageRoot root in active.Roots)
        {
            token.ThrowIfCancellationRequested();
            if (scope is not null && scope.Root.Id != root.Id)
                continue;
            var selected = candidates?[root.Id];
            if (selected is not null && !selected.Any())
                continue;
            if (!root.Enabled)
            {
                roots.Add(new(root, UiText.Get("DisabledConnectionUnchecked")));
                continue;
            }
            if (referenceRoots.Conflicts.Any(conflict => conflict.Affects(root.Id)))
            {
                roots.Add(new(root, UiText.Get("ReferenceLocationsOverlap")));
                continue;
            }

            int previousWarnings = warnings.Count;
            bool outputAvailable = !referenceRoots.OutputErrors.TryGetValue(root.Id, out var outputError);
            if (outputError is not null)
                warnings.Add(outputError);
            if (referenceRoots.ArchiveErrors.TryGetValue(root.Id, out var archiveError))
                warnings.Add(archiveError);
            else if (!active.IsIndependent && (includeArchive || outputAvailable && archiveLabel is not null))
            {
                archiveOwners ??= catalog.Checkpoints.Where(item => !item.SharedRelativePath)
                    .Select(item => item.RelativePath).ToHashSet(StringComparer.Ordinal);
                ReadArchive(root, archiveOwners, images, warnings,
                    prepareArchive && candidates is null && includeArchive && outputAvailable, token, archiveLabel, selected, approvedPath,
                    readContentVersion);
            }
            if (!outputAvailable || (!includeArchive && archiveError is not null))
            {
                roots.Add(new(root, !outputAvailable ? UiText.Get("CouldNotVerifyOutput") : UiText.Get("CouldNotVerifyArchive")));
                continue;
            }
            if (active.IsIndependent)
            {
                if (scanIndependentImages && archiveError is null)
                    ReadIndependentArchiveImages(active.Id, root, selected, scope, archiveLabel, images, warnings, token, readContentVersion);
                roots.Add(new(root, UiText.Get(previousWarnings == warnings.Count ? "Connected" : "SomeItemsCouldNotBeRead")));
                continue;
            }

            string outputPath = catalog.OutputFolders[root.OutputPath].PhysicalPath;
            var held = holds.Where(item => WorkspacePaths.Overlap(holdPaths[item.OutputPath], outputPath))
                .ToLookup(item => item.Label, StringComparer.OrdinalIgnoreCase);
            var unconfirmed = catalog.UnconfirmedOutputs.Where(path => WorkspacePaths.Overlap(path, outputPath)).ToArray();
            var outputFiles = ScanImageFiles(root.OutputPath, selected, fromArchive: false,
                error => warnings.Add(UiText.Format("OutputFor", root.Name, error)), token, approvedPath, readContentVersion);
            foreach (var (path, version) in outputFiles)
            {
                token.ThrowIfCancellationRequested();

                string relativePath = RelativePath(root.OutputPath, path);
                string physicalPath = Path.Combine(outputPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
                var labels = MatchingLabels(relativePath, catalog.Labels, held);
                var matches = labels.SelectMany(label => catalog.Labels[label]).Distinct().Where(checkpoint => checkpoint.Project.Roots
                    .Any(source => WorkspacePaths.Within(physicalPath, catalog.OutputFolders[source.OutputPath].PhysicalPath))).ToArray();
                var imageHolds = labels.SelectMany(label => held[label])
                    .Where(item => WorkspacePaths.Within(physicalPath, holdPaths[item.OutputPath])).ToArray();
                bool isHeld = imageHolds.Length != 0;
                bool isComplete = !unconfirmed.Any(folder => WorkspacePaths.Within(physicalPath, folder));
                bool hasUniqueOwner = !isHeld && isComplete && matches.Length == 1;
                if (hasUniqueOwner && matches[0].Project.Id != active.Id)
                    continue;

                string? owner = hasUniqueOwner ? matches[0].RelativePath : null;
                bool onlyLegacy = isHeld && imageHolds.All(item => !item.Scoped);
                string? reason = (owner, isHeld, onlyLegacy, matches.Length, isComplete) switch
                {
                    (not null, _, _, _, _) => null,
                    (_, true, true, _, _) => UiText.Get("HeldBecauseOfALegacyLabelConflict"),
                    (_, true, _, _, _) => UiText.Get("HeldBecauseOfALabelConflict"),
                    (_, _, _, > 1, _) => UiText.Get("MatchesMultipleCheckpoints"),
                    (_, _, _, _, false) => UiText.Get("ACheckpointListCouldNotBeVerified"),
                    _ => UiText.Get("NoMatchingCheckpoint")
                };
                if (reason is not null && matches.Length > 0)
                    reason += " · " + string.Join("、", matches.Select(item => $"{item.Project.Name}/{item.RelativePath}"));
                var legacyHolds = onlyLegacy && isComplete && matches is [var current] && current.Project.Id == active.Id ? imageHolds : null;
                images.Add(new(path, relativePath, $"{root.Name} / Output", owner, reason, root, false,
                    matches.Where(item => item.Project.Id == active.Id).Select(item => item.RelativePath).ToArray(), legacyHolds, version,
                    HasNoCheckpointMatch: matches.Length == 0 && !isHeld && isComplete));
            }
            roots.Add(new(root, previousWarnings == warnings.Count ? UiText.Get("Connected") : UiText.Get("SomeItemsCouldNotBeRead")));
        }

        return new(OrderImages(images), roots.ToArray(), warnings.Distinct().ToArray());
    }

    internal static ImageEntry[] OrderImages(IEnumerable<ImageEntry> images, GalleryImageOrder order = GalleryImageOrder.Lexical)
    {
        IOrderedEnumerable<ImageEntry>? byDate = order switch
        {
            GalleryImageOrder.NewestFirst => images.OrderByDescending(image => image.CreationTimeUtcTicks),
            GalleryImageOrder.OldestFirst => images.OrderBy(image => image.CreationTimeUtcTicks ?? long.MaxValue),
            _ => null
        };
        return (byDate?.ThenBy(image => image.RelativePath, StringComparer.OrdinalIgnoreCase) ??
                images.OrderBy(image => image.RelativePath, StringComparer.OrdinalIgnoreCase))
            .ThenBy(image => image.Location, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void ReadArchive(ImageRoot root, HashSet<string> archiveOwners,
        List<ImageEntry> images, List<string> warnings, bool prepare, CancellationToken token,
        string? archiveLabel, IEnumerable<ImageEntry>? candidates, Predicate<string>? approvedPath, bool readContentVersion)
    {
        string archive = root.ArchivePath;
        try
        {
            if (prepare && !Directory.Exists(archive))
                ArchiveDirectory.EnsureExists(root, token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            warnings.Add(UiText.Format("ArchiveFor", root.Name, exception.Message));
            return;
        }

        string? ReadOwner(string directory)
        {
            try
            {
                using var stream = OpenForReading(Path.Combine(directory, ArchiveDirectory.CheckpointOwnerFileName));
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("checkpointRelativePath", out var key) || key.ValueKind != JsonValueKind.String)
                    return null;
                return archiveOwners.TryGetValue(key.GetString()!, out var owner) ? owner : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        if (!DirectoryAvailable(archive, error => warnings.Add(UiText.Format("ArchiveFor", root.Name, error)), allowMissing: !prepare))
            return;

        var owners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        string scanRoot = archiveLabel is null ? archive : Path.Combine(archive, archiveLabel);
        if (archiveLabel is not null && !DirectoryAvailable(scanRoot,
            error => warnings.Add(UiText.Format("ArchiveFor", root.Name, error)), allowMissing: true, rejectLink: true))
            return;
        var archiveFiles = ScanImageFiles(scanRoot, candidates, fromArchive: true,
            error => warnings.Add(UiText.Format("ArchiveFor", root.Name, error)), token, approvedPath, readContentVersion);
        foreach (var (path, version) in archiveFiles)
        {
            token.ThrowIfCancellationRequested();

            string relativePath = RelativePath(archive, path);
            string[] parts = relativePath.Split('/', 3);
            if (parts[0].StartsWith('★'))
                continue;
            if (parts.Length < 3 || parts[1].StartsWith('★'))
                continue;
            string label = parts[0];
            if (!labels.TryGetValue(label, out bool labelled))
            {
                try { labelled = ArchiveLabels.IsLabelFolder(Path.Combine(archive, label)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { warnings.Add(UiText.Format("ArchiveFor", root.Name, error.Message)); }
                labels.Add(label, labelled);
            }
            if (!labelled)
                continue;
            string directory = Path.Combine(archive, label, parts[1]);
            if (!owners.TryGetValue(directory, out string? owner))
                owners.Add(directory, owner = ReadOwner(directory));
            bool unclassified = owner is null && ArchiveDirectory.IsUnassignedFolder(parts[1]);
            images.Add(new(path, relativePath, $"{root.Name} / Archive / {label}", owner,
                owner is null ? UiText.Get(unclassified ? "ArchivedAsUnassigned" : "CouldNotDetermineWhichCheckpointOwnsTheArchived") : null,
                root, true, owner is null ? [] : [owner],
                ContentVersion: version, ArchiveLabel: label));
        }
    }

    private static IEnumerable<(string Path, ImageVersion? Version)> ScanImageFiles(string directory,
        IEnumerable<ImageEntry>? candidates, bool fromArchive, Action<string> warn, CancellationToken token,
        Predicate<string>? approvedPath, bool readContentVersion)
    {
        if (candidates is not null)
        {
            // ContentVersion is a cache hint. ArchiveHistory verifies the live handle and stamp before moving.
            foreach (var image in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (image.FromArchive == fromArchive && IsImage(image.FullPath))
                    yield return (image.FullPath, image.ContentVersion);
            }
            yield break;
        }

        foreach (var file in EnumerateFileInfo(directory, warn, token))
            if (IsImage(file.FullName) && (approvedPath is null || approvedPath(file.FullName)))
                yield return (file.FullName, readContentVersion ? ReadImageVersion(file) : null);
    }

    internal static ImageVersion? ReadImageVersion(FileInfo file)
    {
        try { return ImageVersion.Read(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static IndependentImageTotals CountIndependentImages(Project project, Project[] projects, CancellationToken token)
    {
        var check = ReferenceRootCheck.Inspect(project, token, projects: projects, validateArchiveLayout: true);
        var labels = new Dictionary<string, (int Count, string[] OutputPaths)>(StringComparer.OrdinalIgnoreCase);
        bool partial = check.Conflicts.Count != 0 || check.OutputErrors.Count != 0 || check.ArchiveErrors.Count != 0;
        int outputCount = 0;

        foreach (var root in project.Roots.Where(root => root.Enabled))
        {
            token.ThrowIfCancellationRequested();
            if (check.Conflicts.Any(conflict => conflict.Affects(root.Id)))
                continue;
            if (!check.OutputErrors.ContainsKey(root.Id))
                outputCount += CountImages(root.OutputPath);
            if (check.ArchiveErrors.ContainsKey(root.Id))
                continue;

            try
            {
                if (!ArchiveDirectory.HasDirectory(root.ArchivePath))
                    continue;
                var archive = new FolderLocation(project.Id, root, true, root.ArchivePath);
                foreach (var folder in FolderBrowser.ReadChildren(archive, token))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (!ArchiveLabels.IsLabelFolder(folder.FullPath))
                            continue;
                        string owner = Path.Combine(folder.FullPath, ArchiveDirectory.UnmatchedFolderName);
                        if (!ArchiveDirectory.RequireManagedDirectory(owner))
                            continue;
                        if (ArchiveHistory.ReadArchiveOwner(owner) is not null)
                            continue;
                        int count = CountImages(owner);
                        if (count == 0)
                            continue;
                        var previous = labels.GetValueOrDefault(folder.Name, (Count: 0, OutputPaths: Array.Empty<string>()));
                        labels[folder.Name] = (previous.Count + count, [.. previous.OutputPaths, root.OutputPath]);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { partial = true; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { partial = true; }
        }

        return new(outputCount, labels, partial);

        int CountImages(string folder) => EnumerateFiles(folder, _ => partial = true, token).Count(IsImage);
    }

    private static void ReadIndependentArchiveImages(Guid projectId, ImageRoot root, IEnumerable<ImageEntry>? selected,
        FolderLocation? scope, string? label, List<ImageEntry> images, List<string> warnings, CancellationToken token,
        bool readContentVersion)
    {
        if (selected is not null)
        {
            images.AddRange(selected);
            return;
        }

        AddImages(scope?.FullPath ?? root.OutputPath, root.OutputPath, fromArchive: false);
        if (label is null)
            return;

        string labelFolder = Path.Combine(root.ArchivePath, label);
        string owner = Path.Combine(labelFolder, ArchiveDirectory.UnmatchedFolderName);
        string start = scope is null ? owner : Path.GetFullPath(Path.Combine(owner, Path.GetRelativePath(root.OutputPath, scope.FullPath)));
        try
        {
            if (!ArchiveLabels.IsLabelFolder(labelFolder) || !DirectoryAvailable(start, warnings.Add, allowMissing: true, rejectLink: true))
                return;
            FolderBrowser.RequireDirectory(new(projectId, root, true, start), token);
            AddImages(start, root.ArchivePath, fromArchive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { warnings.Add(error.Message); }

        void AddImages(string start, string basePath, bool fromArchive)
        {
            string location = fromArchive ? $"{root.Name} / Archive / {label}" : $"{root.Name} / Output";
            foreach (var file in EnumerateFileInfo(start, warnings.Add, token))
                if (IsImage(file.FullName))
                    images.Add(new(file.FullName, RelativePath(basePath, file.FullName), location, null, null, root,
                        fromArchive, [], ContentVersion: readContentVersion ? ReadImageVersion(file) : null,
                        ArchiveLabel: fromArchive ? label : null));
        }
    }

    internal static ILookup<string, Checkpoint> IndexLabels(IEnumerable<Checkpoint> checkpoints) =>
        checkpoints.SelectMany(checkpoint => SaverLabels(checkpoint.SafeName).Select(label => (Label: label, Checkpoint: checkpoint)))
            .ToLookup(item => item.Label, item => item.Checkpoint, StringComparer.OrdinalIgnoreCase);

    internal static Checkpoint[] MatchImageFileName(string fileName, ILookup<string, Checkpoint> labels) =>
        MatchingLabels(fileName, labels).SelectMany(label => labels[label]).Distinct().ToArray();

    private static HashSet<string> MatchingLabels(string relativePath, ILookup<string, Checkpoint> labels, ILookup<string, HeldLabel>? held = null)
    {
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] parts = relativePath.Split('/');
        parts[^1] = Path.GetFileNameWithoutExtension(parts[^1]);
        foreach (string part in parts)
        {
            // Save nodes delimit the label with underscores. Inspect whole segments so a label such as
            // "cat" does not match "cats", and retain all claims when an underscore is ambiguous.
            for (int start = 0; start < part.Length;)
            {
                int end = part.IndexOf('_', start);
                while (end >= 0)
                {
                    if (end > start)
                        Add(part[start..end]);
                    end = part.IndexOf('_', end + 1);
                }
                Add(part[start..]);

                int next = part.IndexOf('_', start);
                if (next < 0)
                    break;
                start = next + 1;
            }
        }
        return matches;

        void Add(string label)
        {
            if (labels.Contains(label) || held?.Contains(label) == true)
                matches.Add(label);
        }
    }

    private static IEnumerable<string> SaverLabels(string safeName)
    {
        yield return safeName;
        string label = RepeatedUnderscores().Replace(safeName, "_");
        if (ReservedWindowsName().IsMatch(label))
            label = "_" + label;
        if (label.Length > 120)
            label = label[..120].TrimEnd('_');
        if (!label.Equals(safeName, StringComparison.OrdinalIgnoreCase))
            yield return label;
    }

    public static (string OutputPath, string Label) HoldKey(HeldLabel hold) =>
        (hold.OutputPath.ToUpperInvariant(), hold.Label.ToUpperInvariant());

    public static string SafeName(string relativePath)
    {
        var withoutSuffix = relativePath.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            ? relativePath[..^".safetensors".Length] : relativePath;
        string safe = UnsafeLabelCharacters().Replace(withoutSuffix, "_").Trim('_');
        return safe.Length == 0 ? "checkpoint" : safe;
    }

    private static string RelativePath(string directory, string path) => Path.GetRelativePath(directory, path).Replace('\\', '/');

    public static FileStream OpenForReading(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    private static bool DirectoryAvailable(string path, Action<string> warn, bool allowMissing = false, bool rejectLink = false)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (!attributes.HasFlag(FileAttributes.Directory) || (rejectLink && attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException(UiText.Format("ThisFolderIsNotAccessible", path));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!allowMissing || exception is not (DirectoryNotFoundException or FileNotFoundException))
                warn(exception.Message);
            return false;
        }
    }

    internal static IEnumerable<string> EnumerateCheckpoints(string path, Action<string> warn, CancellationToken token) =>
        EnumerateFiles(path, warn, token).Where(file => Path.GetExtension(file).Equals(".safetensors", StringComparison.OrdinalIgnoreCase));

    internal static IEnumerable<string> EnumerateFiles(string path, Action<string> warn, CancellationToken token) =>
        EnumerateFileInfo(path, warn, token).Select(file => file.FullName);

    internal static IEnumerable<FileInfo> EnumerateFileInfo(string path, Action<string> warn, CancellationToken token, bool recursive = true)
    {
        var folders = new Stack<string>();
        folders.Push(path);
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        while (folders.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                warn(exception.Message);
                continue;
            }

            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (recursive && entry is DirectoryInfo)
                    folders.Push(entry.FullName);
                else if (entry is FileInfo file)
                    yield return file;
            }
        }
    }
}
