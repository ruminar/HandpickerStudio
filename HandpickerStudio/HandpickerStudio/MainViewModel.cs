using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HandpickerStudio;

internal sealed partial class MainViewModel : INotifyPropertyChanged
{
    private readonly SettingsStore store;
    private readonly ArchiveRuleSetsStore archiveRuleSets;
    private WorkspaceSettings settings = WorkspaceSettings.Empty;
    private CancellationTokenSource? currentLoad;
    private Project? selectedProject;
    private Checkpoint? selectedCheckpoint;
    private ImageEntry[] allImages = [];
    private bool hasScannedImages;
    private HeldLabel[] observedHolds = [];
    private bool showingUnresolved;
    private bool updatingProjects;
    private string settingsNotice = "";
    private string cacheNotice = "";
    private string[] scanWarnings = [];

    public MainViewModel(SettingsStore store)
    {
        this.store = store;
        archiveRuleSets = store.CreateArchiveRuleSetsStore();
        CanSave = store.CanWrite;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Project[] Projects => settings.Projects;
    public Checkpoint? SelectedCheckpoint => selectedCheckpoint;
    public HeldLabel[] HeldLabels => observedHolds.Concat(settings.HeldLabels).DistinctBy(CatalogService.HoldKey).ToArray();
    public bool CanSave { get; private set; }
    internal bool SettingsLoaded { get; private set; }
    internal bool CheckUpdatesOnStartup => settings.CheckUpdatesOnStartup;
    internal string DisplayLanguage => UiText.NormalizePreference(settings.Language);
    internal string[] CacheLocations => settings.PreviewCacheRoots ?? [];
    public bool CanEditProject => CanSave && SelectedProject is not null;
    public AppearanceTheme Appearance => Enum.IsDefined(settings.Appearance) ? settings.Appearance : AppearanceTheme.Light;
    public bool CreateImageCache => settings.CreateImageCache;
    public PreviewCache? GalleryCache { get; private set; }
    public GalleryLayout GalleryView { get; private set; }
    public int GalleryViewIndex => (int)GalleryView;
    public int TileSize { get; private set; } = WorkspaceSettings.DefaultTileSize;
    public bool IsLoading { get; private set; }
    public bool CanRegisterMissingThumbnails => !IsLoading && hasScannedImages && Groups.Any(group => group.Items.Length > 0);
    public CheckpointGroup[] Groups { get; private set; } = [];
    public RootStatus[] Roots { get; private set; } = [];
    public ImageEntry[] Images { get; private set; } = [];
    public string CollisionReport { get; private set; } = "";
    public bool HasCollisions => CollisionReport.Length > 0;
    public int UnresolvedCount => allImages.Count(image => image.Problem is not null);
    public string UnresolvedLabel => UiText.Format("Unassigned", UnresolvedCount);
    public bool IsShowingUnassigned => showingUnresolved;
    public string GalleryTitle => selectedFolder is { } folder ? UiText.Format("FolderViewGalleryTitle", folder.Name) :
        showingUnresolved ? UiText.Get("Unassigned2") : selectedCheckpoint?.Name ?? UiText.Get("Images");
    public string GalleryContext => selectedFolder?.FullPath ?? selectedCheckpoint?.RelativePath ?? "";
    public string Warnings => string.Join(Environment.NewLine,
        new[] { settingsNotice, cacheNotice, folderWarning }.Concat(scanWarnings).Where(value => value.Length != 0));
    public bool HasWarnings => Warnings.Length > 0;
    public bool IsGalleryEmpty => Images.Length == 0;
    public string EmptyGalleryMessage => SelectedProject is null ? UiText.Get("AddAProjectToGetStarted") :
        IsShowingFolder && folderWarning.Length != 0 ? folderWarning : IsLoadingFolder || IsLoading ? UiText.Get("Scanning") :
        IsSearchingComments ? UiText.Get("JpegCommentSearching") :
        IsShowingFolder ? UiText.Get("NoImagesToDisplay") :
        SelectedProject.IsIndependent ? UiText.Get("SelectAFolderInFolderView") :
        !HasVisibleOutput && ArchiveSourcesChecked == false ? UiText.Get("NoGallerySourcesSelected") :
        selectedCheckpoint is null && !showingUnresolved ? UiText.Get("SelectACheckpointFromTheListOnThe") : UiText.Get("NoImagesToDisplay");

    internal Func<bool>? ConfirmProjectChange { get; set; }

    public Project? SelectedProject
    {
        get => selectedProject;
        set
        {
            if (updatingProjects || ReferenceEquals(value, selectedProject))
                return;
            if (value?.Id != selectedProject?.Id && ConfirmProjectChange?.Invoke() == false)
                return;

            selectedProject = value;
            ClearFolderSelection();
            selectedCheckpoint = null;
            showingUnresolved = false;
            if (CanSave && settings.SelectedProjectId != value?.Id)
                TrySave(settings with { SelectedProjectId = value?.Id });

            UpdateGalleryCache();
            Changed();
            Changed(nameof(CanEditProject));
            Changed(nameof(CanChooseGallerySources));
            _ = ReloadAsync();
        }
    }

    internal MainWindowPlacement? LoadSettings()
    {
        try
        {
            settings = store.Load();
            SettingsLoaded = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        {
            CanSave = false;
            settingsNotice = UiText.Format("CouldNotLoadSettingsTheOriginalSettingsAre", exception.Message);
            Changed(nameof(CanSave));
        }

        return settings.MainWindowPlacement;
    }

    internal double ArchiveRulesListShare => settings.ArchiveRulesListShare is double share && double.IsFinite(share)
        ? Math.Clamp(share, .05, .95) : .55;

    internal bool SavePlacement(MainWindowPlacement placement, double archiveRulesListShare) =>
        settings.MainWindowPlacement == placement && settings.ArchiveRulesListShare == archiveRulesListShare ||
        TrySave(settings with { MainWindowPlacement = placement, ArchiveRulesListShare = archiveRulesListShare });

    public async Task InitializeAsync()
    {
        GalleryView = settings.Layout is { } layout && Enum.IsDefined(layout) ? layout :
            settings.UseTileView ? GalleryLayout.Tiles : GalleryLayout.List;
        TileSize = Math.Clamp(settings.TileSize, WorkspaceSettings.MinimumTileSize, WorkspaceSettings.MaximumTileSize);
        if (settings.CreateImageCache && settings.PreviewCacheOwner.GetValueOrDefault() == Guid.Empty)
            TrySave(settings);
        Changed(nameof(Appearance));
        Changed(nameof(GalleryView));
        Changed(nameof(GalleryViewIndex));
        Changed(nameof(TileSize));
        UpdateProjects(settings.Projects.FirstOrDefault(project => project.Id == settings.SelectedProjectId) ??
            settings.Projects.FirstOrDefault());
        await Task.WhenAll(ReloadAsync(), ClearDisabledCacheAsync());
    }

    public async Task<bool> SetProjectAsync(Project project)
    {
        if (project.Id != selectedProject?.Id && ConfirmProjectChange?.Invoke() == false)
            return false;
        Project[] projects = settings.Projects.Any(item => item.Id == project.Id)
            ? settings.Projects.Select(item => item.Id == project.Id ? project : item).ToArray()
            : [.. settings.Projects, project];
        var next = settings with { Projects = projects, SelectedProjectId = project.Id };
        if (!TrySave(next))
            return false;

        if (selectedProject?.Id != project.Id)
        {
            selectedCheckpoint = null;
            showingUnresolved = false;
        }

        UpdateProjects(project);
        await ReloadAsync();
        return true;
    }

    public async Task RemoveProjectAsync(Project project)
    {
        if (project.Id == selectedProject?.Id && ConfirmProjectChange?.Invoke() == false)
            return;
        Project[] projects = settings.Projects.Where(item => item.Id != project.Id).ToArray();
        Project? next = projects.FirstOrDefault();
        if (!TrySave(settings with { Projects = projects, SelectedProjectId = next?.Id,
            ManualArchives = settings.ManualArchives?.Where(item => item?.ProjectId != project.Id).ToArray() }))
            return;

        selectedCheckpoint = null;
        showingUnresolved = false;
        UpdateProjects(next);
        await ReloadAsync();
    }

    public Task ToggleRootAsync(ImageRoot root)
    {
        if (selectedProject is not { } project)
            return Task.CompletedTask;

        return SetProjectAsync(project with
        {
            Roots = project.Roots.Select(item => item.Id == root.Id ? item with { Enabled = !item.Enabled } : item).ToArray()
        });
    }

    public void SelectCheckpoint(Checkpoint checkpoint)
    {
        if (checkpoint.Project.Id != selectedProject?.Id)
            return;

        selectedCheckpoint = checkpoint;
        showingUnresolved = false;
        ClearFolderSelection();
        _ = UpdateGalleryAsync();
    }

    public void ShowUnresolved()
    {
        selectedCheckpoint = null;
        showingUnresolved = true;
        ClearFolderSelection();
        _ = UpdateGalleryAsync();
    }

    internal async Task ReleaseLegacyHoldsAsync(HeldLabel[] holds)
    {
        if (IsLoading || !CanSave)
            return;

        var requested = holds.Select(CatalogService.HoldKey).ToHashSet();
        var remaining = settings.HeldLabels.Where(hold => hold.Scoped || !requested.Contains(CatalogService.HoldKey(hold))).ToArray();
        if (remaining.Length != settings.HeldLabels.Length && TrySave(settings with { HeldLabels = remaining }))
            await ReloadAsync();
    }

    public void ClearCheckpointSelection()
    {
        selectedCheckpoint = null;
        showingUnresolved = false;
        _ = UpdateGalleryAsync();
    }

    public void ChangeGalleryView(GalleryLayout layout)
    {
        if (GalleryView == layout)
            return;

        GalleryView = layout;
        Changed(nameof(GalleryView));
        Changed(nameof(GalleryViewIndex));
        if (CanSave)
            TrySave(settings with { Layout = layout, UseTileView = layout != GalleryLayout.List });
    }

    public void ChangeTileSize(int size)
    {
        size = Math.Clamp(size, WorkspaceSettings.MinimumTileSize, WorkspaceSettings.MaximumTileSize);
        if (TileSize == size)
            return;

        TileSize = size;
        Changed(nameof(TileSize));
        if (CanSave)
            TrySave(settings with { TileSize = size });
    }

    public async Task ChangeDisplaySettingsAsync(AppearanceTheme appearance, bool createCache, bool checkUpdatesOnStartup, string language)
    {
        bool cacheChanged = CreateImageCache != createCache;
        if ((Appearance != appearance || cacheChanged || CheckUpdatesOnStartup != checkUpdatesOnStartup || DisplayLanguage != language) &&
            TrySave(settings with { Appearance = appearance, CreateImageCache = createCache, CheckUpdatesOnStartup = checkUpdatesOnStartup,
                Language = language }))
        {
            Changed(nameof(Appearance));
            if (cacheChanged)
                UpdateGalleryCache();
        }

        if (!CreateImageCache)
            await ClearDisabledCacheAsync();
        else if (cacheNotice.Length > 0)
        {
            cacheNotice = "";
            NotifyWarnings();
        }
    }

    internal Task<string> RegisterMissingThumbnailsAsync(Project project)
    {
        var checkpoints = Groups.SelectMany(group => group.Items).ToArray();
        var images = allImages;
        return Task.Run(() => ImageOperations.RegisterMissingThumbnails(project, checkpoints, images));
    }

    internal ArchiveRuleSetsStore.Snapshot LoadArchiveRuleSets() => archiveRuleSets.Load(settings);

    internal ArchiveRuleSetsStore.Snapshot SaveArchiveRuleSets(ArchiveRuleSetsStore.Snapshot expected, ArchiveRuleSetsDocument next)
    {
        if (!CanSave)
            throw new IOException(UiText.Get("CouldNotSaveArchiveSettingsReviewTheWarnings"));
        return archiveRuleSets.Save(expected, next);
    }

    internal ArchivePreference GetArchivePreference(Guid projectId) => LoadArchiveRuleSets().Document.ForProject(projectId);

    internal void SaveArchivePreference(ArchivePreference expected, ArchivePreference preference)
    {
        var snapshot = LoadArchiveRuleSets();
        if (snapshot.Document.ForProject(preference.ProjectId) != expected)
            throw new IOException(UiText.Get("ArchiveRulesChangedBeforeSave"));
        if (expected != preference)
            SaveArchiveRuleSets(snapshot, snapshot.Document.WithPreference(preference));
    }

    internal PaneTabsLayout? PaneTabs => settings.PaneTabs;

    internal ManualArchiveOptions GetManualArchiveOptions(Guid projectId) =>
        settings.ManualArchives?.FirstOrDefault(item => item?.ProjectId == projectId) ?? new(projectId);

    internal void RememberManualArchiveOptions(ManualArchiveOptions options)
    {
        if (GetManualArchiveOptions(options.ProjectId) != options)
            TrySave(settings with
            {
                ManualArchives = [.. (settings.ManualArchives ?? []).Where(item => item?.ProjectId != options.ProjectId), options]
            });
    }

    internal bool SavePaneTabs(PaneTabsLayout layout) => TrySave(settings with { PaneTabs = layout });

    public async Task ReloadAsync(bool keepGallery = false, Action? beforeGalleryUpdate = null, bool prepareArchive = true,
        bool refreshFolderSeparately = false)
    {
        currentLoad?.Cancel();
        if (refreshFolderSeparately && IsShowingFolder)
            commentSearch?.Cancel();
        using var load = new CancellationTokenSource();
        currentLoad = load;
        var token = load.Token;
        Project? project = selectedProject;
        Project[] projects = settings.Projects;
        InvalidateIndependentTotals();

        Groups = [];
        hasScannedImages = false;
        if (!keepGallery)
            allImages = [];
        if (archiveFilterProject != project?.Id || project?.IsIndependent == true)
            RefreshArchiveSources();
        Roots = project?.Roots.Select(root => new RootStatus(root, root.Enabled ? UiText.Get("Checking") : UiText.Get("DisabledConnectionUnchecked"))).ToArray() ?? [];
        CollisionReport = "";
        scanWarnings = [];
        IsLoading = project is not null;
        NotifyGalleryActivity();
        NotifyScan();
        if (!keepGallery)
            _ = UpdateGalleryAsync();

        try
        {
            if (project is null)
                return;

            string[] migrationWarnings = !project.IsIndependent && prepareArchive && CanSave
                ? await Task.Run(() => ArchiveMigration.Run(projects, project, WorkspacePaths.ArchiveMigrationPath, token), token)
                : [];
            var catalog = await Task.Run(() => CatalogService.ReadCatalog(projects, project, token), token);
            token.ThrowIfCancellationRequested();
            Groups = catalog.Groups;
            string? selectedPath = selectedCheckpoint?.RelativePath;
            selectedCheckpoint = catalog.Checkpoints.FirstOrDefault(item => item.RelativePath == selectedPath);
            CollisionReport = catalog.CollisionReport;
            scanWarnings = [.. migrationWarnings, .. catalog.Warnings];

            HeldLabel[] heldLabels = [];
            if (!project.IsIndependent)
            {
                observedHolds = observedHolds.Concat(catalog.ObservedHolds).DistinctBy(CatalogService.HoldKey).ToArray();
                heldLabels = HeldLabels;
                if (!heldLabels.SequenceEqual(settings.HeldLabels))
                    TrySave(settings with { HeldLabels = heldLabels });
            }

            NotifyScan();
            if (!keepGallery)
                _ = UpdateGalleryAsync();

            var scan = await Task.Run(() => CatalogService.ReadImages(project, catalog, heldLabels, token,
                prepareArchive: prepareArchive, projects: projects), token);
            token.ThrowIfCancellationRequested();
            allImages = scan.Images;
            RefreshArchiveSources();
            hasScannedImages = true;
            Roots = scan.Roots;
            scanWarnings = [.. migrationWarnings, .. catalog.Warnings, .. scan.Warnings];
            NotifyScan();
            beforeGalleryUpdate?.Invoke();
            // A tree refresh resolves the surviving folder and reads its live contents after this scan.
            if (!refreshFolderSeparately || !IsShowingFolder)
                await UpdateGalleryAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ReferenceEquals(currentLoad, load))
            {
                scanWarnings = [.. scanWarnings, UiText.Format("CouldNotCompleteTheScan", exception.Message)];
                NotifyScan();
            }
        }
        finally
        {
            if (ReferenceEquals(currentLoad, load))
            {
                currentLoad = null;
                IsLoading = false;
                Changed(nameof(IsLoading));
                Changed(nameof(CanRegisterMissingThumbnails));
                NotifyGalleryActivity();
                Changed(nameof(EmptyGalleryMessage));
                _ = LoadIndependentTotalsAsync();
            }
        }
    }

    public void Cancel()
    {
        currentLoad?.Cancel();
        commentSearch?.Cancel();
        folderLoad?.Cancel();
        InvalidateIndependentTotals();
        GalleryCache?.Stop();
    }

    private void UpdateGalleryCache()
    {
        GalleryCache?.Stop();
        GalleryCache = CreateImageCache && selectedProject is { } project &&
            settings.PreviewCacheOwner is { } owner && owner != Guid.Empty
            ? new PreviewCache(project, owner, store) : null;
        Changed(nameof(GalleryCache));
    }

    private async Task ClearDisabledCacheAsync()
    {
        if (CreateImageCache || settings.PreviewCacheOwner is not { } owner || owner == Guid.Empty ||
            settings.PreviewCacheRoots is not { Length: > 0 } roots)
            return;

        var failures = await Task.Run(() =>
        {
            var messages = new List<string>();
            foreach (var root in roots)
            {
                try { PreviewCache.Clear(root, owner, store); }
                catch (Exception error) when (PreviewCache.IsCacheError(error)) { messages.Add($"{root} {error.Message}"); }
            }
            return messages;
        });

        if (!CreateImageCache)
        {
            cacheNotice = failures.Count == 0 ? "" :
                UiText.Format("CouldNotFinishRemovingTheImageCache", Environment.NewLine, string.Join(Environment.NewLine, failures));
            NotifyWarnings();
        }
    }

    private bool TrySave(WorkspaceSettings next)
    {
        if (!CanSave)
            return false;

        try
        {
            if (next.CreateImageCache)
            {
                var owner = next.PreviewCacheOwner.GetValueOrDefault();
                next = next with
                {
                    PreviewCacheOwner = owner == Guid.Empty ? Guid.NewGuid() : owner,
                    PreviewCacheRoots = (next.PreviewCacheRoots ?? []).Concat(next.Projects.Select(WorkspacePaths.CacheBase))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                };
            }
            store.Save(next);
            settings = next;
            settingsNotice = "";
            NotifyWarnings();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            settingsNotice = UiText.Format("CouldNotSaveSettings", exception.Message);
            NotifyWarnings();
            return false;
        }
    }

    private void UpdateProjects(Project? project)
    {
        updatingProjects = true;
        try
        {
            selectedProject = project;
            if (selectedFolder is { } folder && (project?.Id != folder.ProjectId || !project.Roots.Contains(folder.Root)))
                ClearFolderSelection();
            UpdateGalleryCache();
            Changed(nameof(Projects));
            Changed(nameof(SelectedProject));
            Changed(nameof(CanEditProject));
            Changed(nameof(CanChooseGallerySources));
        }
        finally { updatingProjects = false; }
    }

    private Task UpdateGalleryAsync()
    {
        galleryCandidates = IsShowingFolder ? folderImages : showingUnresolved ? allImages.Where(item => item.Problem is not null).ToArray() :
            selectedCheckpoint is { } checkpoint ? allImages.Where(item => item.CheckpointPath == checkpoint.RelativePath).ToArray() : [];
        Changed(nameof(SelectedCheckpoint));
        Changed(nameof(IsShowingUnassigned));
        Changed(nameof(ArchiveCurrentViewLabel));
        Changed(nameof(GalleryTitle));
        Changed(nameof(GalleryContext));
        return ProjectGalleryAsync(preserveSelection: false);
    }

    private void NotifyWarnings()
    {
        Changed(nameof(Warnings));
        Changed(nameof(HasWarnings));
    }

    private void NotifyScan()
    {
        Changed(nameof(Groups));
        Changed(nameof(Roots));
        Changed(nameof(IsLoading));
        Changed(nameof(CanRegisterMissingThumbnails));
        Changed(nameof(HasCollisions));
        Changed(nameof(UnresolvedLabel));
        NotifyWarnings();
    }

    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
