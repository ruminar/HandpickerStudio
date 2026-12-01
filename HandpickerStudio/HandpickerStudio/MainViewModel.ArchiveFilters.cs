using System.ComponentModel;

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
    private readonly HashSet<string> shownArchiveLabels = new(StringComparer.OrdinalIgnoreCase) { ArchiveLabels.Default };
    public GalleryArchiveLabel[] ArchiveLabelsInProject { get; private set; } = [new(ArchiveLabels.Default, 0, true, [])];
    public bool ShowTodayOutputImages { get; private set; } = true;
    public bool ShowPastOutputImages { get; private set; } = true;
    public bool? OutputSourcesChecked => ShowTodayOutputImages == ShowPastOutputImages ? ShowTodayOutputImages : null;
    internal bool HasVisibleOutput => OutputSourcesChecked != false;
    public string OutputSourceCaption => UiText.Format("ArchiveSourceCount", "Output", allImages.Count(image => !image.FromArchive));
    public string ArchiveSourceCaption => UiText.Format("ArchiveSourceCount", "Archive", ArchiveLabelsInProject.Sum(label => label.Count));
    public bool? ArchiveSourcesChecked => shownArchiveLabels.Count == 0 ? false :
        shownArchiveLabels.Count == ArchiveLabelsInProject.Length ? true : null;
    public bool ShowArchiveMarks => HasVisibleOutput && shownArchiveLabels.Count != 0;
    internal string[] LegacyArchiveImages { get; private set; } = [];
    public bool HasLegacyArchiveImages => LegacyArchiveImages.Length != 0;
    public string LegacyArchiveNotice => UiText.Format("LegacyArchiveNotice", LegacyArchiveImages.Length);

    public string GalleryScopeCaption
    {
        get
        {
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

    private void RefreshArchiveSources(string[] legacy)
    {
        bool reset = archiveFilterProject != selectedProject?.Id;
        archiveFilterProject = selectedProject?.Id;
        bool showNew = reset || ArchiveSourcesChecked == true;
        var labels = allImages.Where(image => image.ArchiveLabel is not null)
            .GroupBy(image => image.ArchiveLabel!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), OutputPaths: group
                .Select(image => image.Root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
                StringComparer.OrdinalIgnoreCase);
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
        LegacyArchiveImages = legacy;
        Changed(nameof(ArchiveLabelsInProject));
        Changed(nameof(OutputSourceCaption));
        Changed(nameof(ArchiveSourceCaption));
        Changed(nameof(HasLegacyArchiveImages));
        Changed(nameof(LegacyArchiveNotice));
        NotifyArchiveSources();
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
