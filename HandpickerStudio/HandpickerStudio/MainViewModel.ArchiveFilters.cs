using System.ComponentModel;
using System.IO;

namespace HandpickerStudio;

internal sealed class GalleryArchiveLabel(string name, int count, bool isShown, string[] outputPaths) : INotifyPropertyChanged
{
    public string Name => name;
    public int Count => count;
    public bool CanReturnToDefault => !name.Equals(ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase);
    internal string[] OutputPaths => outputPaths;
    public string Caption => UiText.Format("ArchiveSourceCount", name, count);
    public bool IsShown { get; private set; } = isShown;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetShown(bool visible)
    {
        if (IsShown == visible)
            return;
        IsShown = visible;
        PropertyChanged?.Invoke(this, new(nameof(IsShown)));
    }
}

internal sealed partial class MainViewModel
{
    private Guid? archiveFilterProject;
    private CancellationTokenSource? independentTotalsLoad;
    private IndependentImageTotals? independentTotals;
    private bool independentTotalsVisible;
    private bool independentTotalsFailed;
    private readonly HashSet<string> shownArchiveLabels = new(StringComparer.OrdinalIgnoreCase) { ArchiveLabels.Default };
    public GalleryArchiveLabel[] ArchiveLabelsInProject { get; private set; } = [new(ArchiveLabels.Default, 0, true, [])];
    public bool ShowTodayOutputImages { get; private set; } = true;
    public bool ShowPastOutputImages { get; private set; } = true;
    public bool? OutputSourcesChecked => ShowTodayOutputImages == ShowPastOutputImages ? ShowTodayOutputImages : null;
    internal bool HasVisibleOutput => OutputSourcesChecked != false;
    public bool CanToggleImageSources => selectedProject?.IsIndependent != true;
    public string OutputSourceCaption => independentTotals is { } totals
        ? UiText.Format("ArchiveSourceCount", "Output", totals.OutputCount)
        : CanToggleImageSources ? UiText.Format("ArchiveSourceCount", "Output", allImages.Count(image => !image.FromArchive)) : "Output";
    public string ArchiveSourceCaption => CanToggleImageSources || independentTotals is not null
        ? UiText.Format("ArchiveSourceCount", "Archive", ArchiveLabelsInProject.Sum(label => label.Count)) : "Archive";
    public string ImageTotalsStatus => CanToggleImageSources ? "" :
        independentTotalsFailed || independentTotals?.IsPartial == true ? UiText.Get("SomeItemsCouldNotBeRead") :
        independentTotals is null ? UiText.Get("Checking") : "";
    public bool? ArchiveSourcesChecked => shownArchiveLabels.Count == 0 ? false :
        shownArchiveLabels.Count == ArchiveLabelsInProject.Length ? true : null;
    public bool ShowArchiveMarks => !IsShowingFolder && HasVisibleOutput && shownArchiveLabels.Count != 0;

    public string GalleryScopeCaption
    {
        get
        {
            if (selectedFolder is not null)
                return UiText.Get(IncludeSubfolders ? "IncludeSubfolders" : "FolderViewDirectOnly");

            string scope = (HasVisibleOutput, ArchiveSourcesChecked) switch
            {
                (true, true) => UiText.Get("AllGalleryImages"),
                (true, false) => "Output",
                (false, true) => "Archive",
                (false, false) => UiText.Get("NoGallerySourcesSelected"),
                (true, null) => UiText.Format("OutputAndArchiveLabels", shownArchiveLabels.Count),
                _ when shownArchiveLabels.Count == 1 => $"Archive / {shownArchiveLabels.Single()}",
                _ => UiText.Format("SelectedArchiveLabels", shownArchiveLabels.Count)
            };
            if (OutputSourcesChecked is not null)
                return scope;
            return UiText.Format(ShowTodayOutputImages ? "GalleryScopeExcludingPast" : "GalleryScopeExcludingToday", scope);
        }
    }

    internal void ToggleOutputSources()
    {
        bool shown = OutputSourcesChecked != true;
        SetOutputDates(shown, shown);
    }

    internal void SetShowTodayOutputImages(bool shown) => SetOutputDates(shown, ShowPastOutputImages);

    internal void SetShowPastOutputImages(bool shown) => SetOutputDates(ShowTodayOutputImages, shown);

    private void SetOutputDates(bool showToday, bool showPast)
    {
        if (ShowTodayOutputImages == showToday && ShowPastOutputImages == showPast)
            return;

        ShowTodayOutputImages = showToday;
        ShowPastOutputImages = showPast;
        Changed(nameof(ShowTodayOutputImages));
        Changed(nameof(ShowPastOutputImages));
        GallerySourcesChanged();
    }

    internal void ToggleArchiveSources()
    {
        bool show = ArchiveSourcesChecked != true;
        foreach (var label in ArchiveLabelsInProject)
            SetArchiveSource(label, show);
        GallerySourcesChanged();
    }

    internal void ToggleArchiveSource(GalleryArchiveLabel label, bool shown)
    {
        if (!ArchiveLabelsInProject.Contains(label))
            return;
        SetArchiveSource(label, shown);
        GallerySourcesChanged();
    }

    private void SetArchiveSource(GalleryArchiveLabel label, bool shown)
    {
        if (shown)
            shownArchiveLabels.Add(label.Name);
        else
            shownArchiveLabels.Remove(label.Name);
        label.SetShown(shown);
    }

    private void GallerySourcesChanged()
    {
        NotifyArchiveSources();
        SetGalleryImages(FilterGallerySources(Images), preserveSelection: true);
        _ = ProjectGalleryAsync(preserveSelection: true);
    }

    private void RefreshArchiveSources()
    {
        bool reset = archiveFilterProject != selectedProject?.Id;
        archiveFilterProject = selectedProject?.Id;
        bool showNew = reset || ArchiveSourcesChecked == true;
        var labels = independentTotals is { } totals ? totals.Labels.ToDictionary(StringComparer.OrdinalIgnoreCase) :
            allImages.Where(image => image.ArchiveLabel is not null)
            .GroupBy(image => image.ArchiveLabel!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), OutputPaths: group
                .Select(image => image.Root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
                StringComparer.OrdinalIgnoreCase);
        if (CanToggleImageSources || independentTotals is not null)
            labels.TryAdd(ArchiveLabels.Default, (0, []));
        var previousLabels = ArchiveLabelsInProject.Select(label => label.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ArchiveLabelsInProject = labels.OrderBy(item => !item.Key.Equals(ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => new GalleryArchiveLabel(item.Key, item.Value.Count,
                reset || shownArchiveLabels.Contains(item.Key) || (showNew && !previousLabels.Contains(item.Key)),
                item.Value.OutputPaths))
            .ToArray();
        shownArchiveLabels.Clear();
        shownArchiveLabels.UnionWith(ArchiveLabelsInProject.Where(label => label.IsShown).Select(label => label.Name));
        Changed(nameof(ArchiveLabelsInProject));
        Changed(nameof(OutputSourceCaption));
        Changed(nameof(ArchiveSourceCaption));
        Changed(nameof(CanToggleImageSources));
        Changed(nameof(ImageTotalsStatus));
        NotifyArchiveSources();
    }

    internal void SetImageSourcesVisible(bool visible)
    {
        independentTotalsVisible = visible;
        if (visible)
            _ = LoadIndependentTotalsAsync();
    }

    private void InvalidateIndependentTotals()
    {
        independentTotalsLoad?.Cancel();
        independentTotalsLoad = null;
        independentTotals = null;
        independentTotalsFailed = false;
    }

    private async Task LoadIndependentTotalsAsync()
    {
        if (!independentTotalsVisible || IsLoading || independentTotals is not null || independentTotalsLoad is not null ||
            selectedProject is not { IsIndependent: true } project)
            return;

        using var load = new CancellationTokenSource();
        independentTotalsLoad = load;
        var token = load.Token;
        var projects = settings.Projects;
        independentTotalsFailed = false;
        Changed(nameof(ImageTotalsStatus));
        try
        {
            var totals = await Task.Run(() => CatalogService.CountIndependentImages(project, projects, token), token);
            token.ThrowIfCancellationRequested();
            independentTotals = totals;
            RefreshArchiveSources();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ReferenceEquals(independentTotalsLoad, load))
            {
                independentTotalsFailed = true;
                Changed(nameof(ImageTotalsStatus));
            }
        }
        finally
        {
            if (ReferenceEquals(independentTotalsLoad, load))
                independentTotalsLoad = null;
        }
    }

    private void NotifyArchiveSources()
    {
        Changed(nameof(OutputSourcesChecked));
        Changed(nameof(ArchiveSourcesChecked));
        Changed(nameof(ShowArchiveMarks));
        Changed(nameof(GalleryScopeCaption));
        Changed(nameof(EmptyGalleryMessage));
    }

    private ImageEntry[] FilterGallerySources(ImageEntry[] images)
    {
        if (IsShowingFolder)
            return images;

        var today = DateOnly.FromDateTime(DateTime.Today);
        bool includeOutput = HasVisibleOutput;
        bool includeAllOutput = OutputSourcesChecked == true;
        return images.Where(image => image.FromArchive
            ? image.ArchiveLabel is { } label && shownArchiveLabels.Contains(label)
            : includeOutput && (includeAllOutput || IsTodayOutput(image, today) == ShowTodayOutputImages)).ToArray();
    }

    private static bool IsTodayOutput(ImageEntry image, DateOnly today) =>
        ArchiveHistory.LastBucket(image.RelativePath) == today ||
        (image.ContentVersion is { } version &&
            DateOnly.FromDateTime(new DateTime(version.Modified, DateTimeKind.Utc).ToLocalTime()) == today);
}
