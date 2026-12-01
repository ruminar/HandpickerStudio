using System.ComponentModel;

namespace HandpickerStudio;

internal sealed class GalleryArchiveLabel(string name, int count, bool isShown) : INotifyPropertyChanged
{
    public string Name => name;
    public int Count => count;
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
    public GalleryArchiveLabel[] ArchiveLabelsInProject { get; private set; } = [new(ArchiveLabels.Default, 0, true)];
    public bool ShowOutput { get; private set; } = true;
    public string OutputSourceCaption => UiText.Format("ArchiveSourceCount", "Output", allImages.Count(image => !image.FromArchive));
    public string ArchiveSourceCaption => UiText.Format("ArchiveSourceCount", "Archive", ArchiveLabelsInProject.Sum(label => label.Count));
    public bool? ArchiveSourcesChecked => shownArchiveLabels.Count == 0 ? false :
        shownArchiveLabels.Count == ArchiveLabelsInProject.Length ? true : null;
    public bool ShowArchiveMarks => ShowOutput && shownArchiveLabels.Count != 0;
    internal string[] LegacyArchiveImages { get; private set; } = [];
    public bool HasLegacyArchiveImages => LegacyArchiveImages.Length != 0;
    public string LegacyArchiveNotice => UiText.Format("LegacyArchiveNotice", LegacyArchiveImages.Length);

    public string GalleryScopeCaption => (ShowOutput, ArchiveSourcesChecked) switch
    {
        (true, true) => UiText.Get("AllGalleryImages"),
        (true, false) => "Output",
        (false, true) => "Archive",
        (false, false) => UiText.Get("NoGallerySourcesSelected"),
        (true, null) => UiText.Format("OutputAndArchiveLabels", shownArchiveLabels.Count),
        _ when shownArchiveLabels.Count == 1 => $"Archive / {shownArchiveLabels.Single()}",
        _ => UiText.Format("SelectedArchiveLabels", shownArchiveLabels.Count)
    };

    internal void SetOutputSource(bool shown)
    {
        ShowOutput = shown;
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
        SetGalleryImages(Images.Where(ImageLocationVisible).ToArray(), preserveSelection: true);
        _ = ProjectGalleryAsync(preserveSelection: true);
    }

    private void RefreshArchiveSources(string[] legacy)
    {
        bool reset = archiveFilterProject != selectedProject?.Id;
        archiveFilterProject = selectedProject?.Id;
        bool showNew = reset || ArchiveSourcesChecked == true;
        if (reset)
            ShowOutput = true;

        var counts = allImages.Select(image => image.ArchiveLabel).OfType<string>()
            .GroupBy(label => label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        counts.TryAdd(ArchiveLabels.Default, 0);
        var previousLabels = ArchiveLabelsInProject.Select(label => label.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ArchiveLabelsInProject = counts.OrderBy(item => !item.Key.Equals(ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => new GalleryArchiveLabel(item.Key, item.Value,
                reset || shownArchiveLabels.Contains(item.Key) || (showNew && !previousLabels.Contains(item.Key))))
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
        Changed(nameof(ShowOutput));
        Changed(nameof(ArchiveSourcesChecked));
        Changed(nameof(ShowArchiveMarks));
        Changed(nameof(GalleryScopeCaption));
        Changed(nameof(EmptyGalleryMessage));
    }

    private bool ImageLocationVisible(ImageEntry image) =>
        image.FromArchive ? image.ArchiveLabel is { } label && shownArchiveLabels.Contains(label) : ShowOutput;
}
