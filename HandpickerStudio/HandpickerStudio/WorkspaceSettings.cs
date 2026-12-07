using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HandpickerStudio;

internal sealed record ImageRoot(Guid Id, string Name, string OutputPath, string ArchivePath, bool Enabled);

internal sealed record CheckpointFolder(string Path, bool AllowMissing = false);

internal enum ProjectKind { Checkpoint, Independent }

internal sealed record Project(Guid Id, string Name, string CheckpointPath, string EvaluationPath, string CachePath, ImageRoot[] Roots,
    string ComfyUiPath = "", CheckpointFolder[]? CheckpointFolders = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ProjectKind Kind = ProjectKind.Checkpoint)
{
    internal bool IsIndependent => Kind == ProjectKind.Independent;

    [JsonIgnore]
    public CheckpointFolder[] ModelFolders => IsIndependent ? [] : CheckpointFolders ?? [new(CheckpointPath)];
}

internal sealed record HeldLabel(string OutputPath, string Label, bool Scoped = false);

internal sealed record ArchivePreference(Guid ProjectId, bool Automatic = false, bool Confirmed = false,
    Guid? RuleSetId = null, bool IncludeDefault = false, bool KeepUnmatchedOutput = false);

internal sealed record ManualArchiveOptions(Guid ProjectId, bool UseRules = false, string Label = "", Guid? RuleSetId = null);

internal enum GalleryLayout { List, Tiles, SimpleTiles }

internal enum AppearanceTheme { Light, Dark, System }

internal sealed record WorkspaceSettings(int Version, Project[] Projects, Guid? SelectedProjectId, HeldLabel[] HeldLabels,
    bool UseTileView = false, GalleryLayout? Layout = null, int TileSize = WorkspaceSettings.DefaultTileSize,
    AppearanceTheme Appearance = AppearanceTheme.Light, bool CreateImageCache = false,
    Guid? PreviewCacheOwner = null, string[]? PreviewCacheRoots = null, MainWindowPlacement? MainWindowPlacement = null,
    ArchivePreference[]? ArchivePreferences = null, bool CheckUpdatesOnStartup = true, string Language = UiText.System,
    double? ArchiveRulesListShare = null, PaneTabsLayout? PaneTabs = null, ManualArchiveOptions[]? ManualArchives = null)
{
    public const int DefaultTileSize = 174;
    public const int MinimumTileSize = 96;
    public const int MaximumTileSize = 420;
    public static WorkspaceSettings Empty { get; } = new(1, [], null, []);
}

internal sealed record PaneTabsLayout(string[] Left, string[] Right);

internal static class WorkspacePaths
{
    internal static string ForNativeFileApi(string path)
    {
        if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    public static string Normalize(string path)
    {
        path = path.Trim();
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException(UiText.Get("EnterAnAbsolutePathWithADriveLetter"));

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool Overlap(string first, string second) => Within(first, second) || Within(second, first);

    public static bool Within(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    public static string DefaultCachePath => App.Installation?.Cache ?? Path.Combine(AppContext.BaseDirectory, "cache");

    internal static string SettingsPath
    {
        get
        {
            if (App.Installation is not { } installation)
                return Path.Combine(AppContext.BaseDirectory, "settings.json");
            string directory = App.IsProbe && !Directory.Exists(installation.Data) ? installation.Root : installation.Data;
            return Path.Combine(directory, "settings.json");
        }
    }

    internal static string ArchiveHistoryPath => Path.Combine(App.Installation?.Data ?? AppContext.BaseDirectory, "archive-history");
    internal static string ArchiveMigrationPath => Path.Combine(Path.GetDirectoryName(SettingsPath)!, "archive-migration.json");

    public static string CacheBase(Project project) => project.CachePath.Length == 0 ? DefaultCachePath : project.CachePath;

    public static Project Normalize(Project project)
    {
        if (!Enum.IsDefined(project.Kind))
            throw new ArgumentException(UiText.Get("InvalidProjectKind"));
        if (project.Id == Guid.Empty || string.IsNullOrWhiteSpace(project.Name) || project.Roots is null)
            throw new ArgumentException(UiText.Get(project.IsIndependent ? "EnterAProjectName" : "EnterAProjectNameAndSelectACheckpoint"));

        var roots = project.Roots.Select(root =>
        {
            if (root is null || root.Id == Guid.Empty || string.IsNullOrWhiteSpace(root.Name))
                throw new ArgumentException(UiText.Get("EnterANameForTheReferenceRoot"));

            return root with
            {
                Name = root.Name.Trim(),
                OutputPath = Normalize(root.OutputPath ?? ""),
                ArchivePath = Normalize(root.ArchivePath ?? "")
            };
        }).ToArray();

        string cachePath = string.IsNullOrWhiteSpace(project.CachePath) ? "" : Normalize(project.CachePath);
        string effectiveCachePath = cachePath.Length == 0 ? DefaultCachePath : cachePath;
        if (roots.Select(root => root.Id).Distinct().Count() != roots.Length)
            throw new ArgumentException(UiText.Get("TheReferenceRootIDsContainADuplicate"));

        foreach (var root in roots)
        {
            if (roots.Any(other => other.Id != root.Id && Overlap(root.OutputPath, other.OutputPath)))
                throw new ArgumentException(UiText.Format("OutputLocationsOverlap", root.Name));
            if (roots.Any(other => Overlap(root.OutputPath, other.ArchivePath)) || Overlap(root.OutputPath, effectiveCachePath))
                throw new ArgumentException(UiText.Format("OutputOverlapsAnArchiveOrCacheLocation", root.Name));
        }

        if (project.IsIndependent)
            return project with
            {
                Name = project.Name.Trim(), CheckpointPath = "", EvaluationPath = "", ComfyUiPath = "", CheckpointFolders = null,
                CachePath = cachePath, Roots = roots
            };

        string installation = string.IsNullOrWhiteSpace(project.ComfyUiPath) ? "" : Normalize(project.ComfyUiPath);
        var modelFolders = project.CheckpointFolders?.Select(folder => folder is not null
            ? folder with { Path = Normalize(folder.Path ?? "") }
            : throw new ArgumentException(UiText.Get("CouldNotVerifyTheCheckpointSearchPath")))
            .DistinctBy(folder => folder.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (modelFolders is { Length: 0 } || (installation.Length != 0 && modelFolders is null))
            throw new ArgumentException(UiText.Get("SelectACheckpointSearchPath"));

        return project with
        {
            Name = project.Name.Trim(),
            CheckpointPath = modelFolders is null ? Normalize(project.CheckpointPath ?? "") : modelFolders[0].Path,
            ComfyUiPath = installation,
            CheckpointFolders = modelFolders,
            EvaluationPath = string.IsNullOrWhiteSpace(project.EvaluationPath) ? "" : Normalize(project.EvaluationPath),
            CachePath = cachePath,
            Roots = roots
        };
    }
}

internal sealed class SettingsStore(string path, bool readOnly = false)
{
    internal ArchiveRuleSetsStore CreateArchiveRuleSetsStore() => new(
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "archive-rule-sets.json"),
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "archive-rules.json"), readOnly);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private byte[]? savedBytes;
    internal bool CanWrite => !readOnly;

    public WorkspaceSettings Load()
    {
        byte[]? bytes = ReadBytes(path);
        if (bytes is null)
        {
            savedBytes = null;
            return WorkspaceSettings.Empty;
        }

        var settings = JsonSerializer.Deserialize<WorkspaceSettings>(bytes, JsonOptions);
        if (settings is not { Version: 1, Projects: not null, HeldLabels: not null } ||
            settings.Projects.Any(project => project is null) ||
            settings.Projects.Select(project => project.Id).Distinct().Count() != settings.Projects.Length ||
            settings.ArchivePreferences?.Any(item => item is null) == true ||
            settings.HeldLabels.Any(hold => hold is null || string.IsNullOrWhiteSpace(hold.Label) ||
                string.IsNullOrWhiteSpace(hold.OutputPath)))
            throw new InvalidDataException(UiText.Get("TheSettingsFileFormatIsNotSupported"));

        var projects = settings.Projects.Select(WorkspacePaths.Normalize).ToArray();
        var holds = settings.HeldLabels.Select(hold => hold with { OutputPath = WorkspacePaths.Normalize(hold.OutputPath) }).ToArray();
        savedBytes = bytes;
        var cacheRoots = settings.PreviewCacheRoots?.Select(WorkspacePaths.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return settings with { Projects = projects, HeldLabels = holds, PreviewCacheRoots = cacheRoots };
    }

    public void Save(WorkspaceSettings settings)
    {
        if (readOnly)
            throw new IOException(UiText.Get("SettingsCannotBeSavedDuringStartupVerification"));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
        SaveAtomic(path, savedBytes, bytes);
        savedBytes = bytes;
    }

    internal static void SaveAtomic(string path, byte[]? expected, byte[] bytes)
    {
        using var writeLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        byte[]? currentBytes = ReadBytes(path);
        if ((expected is null) != (currentBytes is null) ||
            (expected is not null && !expected.AsSpan().SequenceEqual(currentBytes)))
            throw new IOException(UiText.Get("SettingsChangedInAnotherWindowOrAppRestart"));

        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var temporary = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            {
                temporary.Write(bytes);
                temporary.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static byte[]? ReadBytes(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
    }

    public bool CanWritePreviewCache(Guid owner)
    {
        using var input = CatalogService.OpenForReading(path);
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        return root.TryGetProperty("createImageCache", out var enabled) && enabled.ValueKind == JsonValueKind.True &&
            root.TryGetProperty("previewCacheOwner", out var identity) && identity.ValueKind == JsonValueKind.String &&
            identity.TryGetGuid(out var current) && current == owner;
    }
}
