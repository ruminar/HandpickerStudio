namespace HandpickerStudio;

internal sealed partial class MainViewModel
{
    private ImageEntry[] galleryCandidates = [];
    private string[] configuredCommentTerms = [];
    private bool commentFilterPaused;
    private CancellationTokenSource? commentSearch;
    private GalleryImageOrder galleryOrder;
    private int gallerySelectionCount;

    public bool HasGalleryActivity => IsLoading || IsLoadingFolder || IsSearchingComments;
    public string GalleryActivityText => IsLoading || IsLoadingFolder ? UiText.Get("Scanning") : UiText.Get("JpegCommentSearching");
    public string GallerySelectionText => UiText.Format("GallerySelectedImageCount", gallerySelectionCount);
    public string GalleryTotalText => UiText.Format("GalleryTotalImageCount", Images.Length);
    public string GallerySourceBreakdown { get; private set; } = FormatGallerySources([]);

    public GalleryImageOrder GalleryOrder
    {
        get => galleryOrder;
        set
        {
            if (galleryOrder == value)
                return;

            galleryOrder = value;
            Changed(nameof(GalleryOrder));
            SetGalleryImages(Images, preserveSelection: true);
        }
    }

    public bool HasConfiguredCommentFilter => configuredCommentTerms.Length > 0;
    public bool HasCommentFilter => HasConfiguredCommentFilter && !commentFilterPaused;
    public string ArchiveCurrentViewLabel => UiText.Get((SelectedProject?.IsIndependent == true, IsShowingUnassigned, HasCommentFilter) switch
    {
        (true, _, true) => "ArchiveCommentMatchesFolder",
        (true, _, false) => "ArchiveAllInFolder",
        (false, true, true) => "ArchiveCommentMatchesUnassigned",
        (false, true, false) => "ArchiveAllUnassigned",
        (false, false, true) => "ArchiveCommentMatchesCheckpoint",
        _ => "ArchiveAllInCheckpoint"
    });
    public string ArchiveProjectLabel => UiText.Get(HasCommentFilter ? "ArchiveCommentMatchesProject" : "ArchiveAllInProject");
    public string CommentFilterAction => UiText.Get(HasCommentFilter ? "PauseJpegFilter" : "ResumeJpegFilter");
    public bool IsSearchingComments => commentSearch is not null;
    public bool CanInteractWithGallery => !IsSearchingComments && !IsLoadingFolder;
    public string CommentSearchWarning { get; private set; } = "";
    public string? CommentSearchStatus
    {
        get
        {
            if (!HasConfiguredCommentFilter)
                return null;

            string status = UiText.Get(HasCommentFilter ? "JpegFilterActive" : "JpegFilterPaused");
            string tooltip = status + Environment.NewLine + CommentFilterAction;
            return CommentSearchWarning.Length == 0 ? tooltip : tooltip + Environment.NewLine + CommentSearchWarning;
        }
    }

    internal string[] CommentTerms => commentFilterPaused ? [] : configuredCommentTerms;

    public event Action? BeforeFilteredGalleryChange;
    public event Action? AfterFilteredGalleryChange;

    internal void ApplyCommentFilter(string[] terms)
    {
        if (terms.SequenceEqual(configuredCommentTerms, StringComparer.Ordinal))
            return;

        var previousTerms = CommentTerms;
        configuredCommentTerms = terms;
        if (terms.Length == 0)
            commentFilterPaused = false;
        CommentFilterChanged(previousTerms);
    }

    internal void SetCommentFilterPaused(bool paused)
    {
        if (!HasConfiguredCommentFilter || commentFilterPaused == paused)
            return;

        var previousTerms = CommentTerms;
        commentFilterPaused = paused;
        CommentFilterChanged(previousTerms);
    }

    private void CommentFilterChanged(string[] previousTerms)
    {
        Changed(nameof(HasConfiguredCommentFilter));
        Changed(nameof(HasCommentFilter));
        Changed(nameof(ArchiveCurrentViewLabel));
        Changed(nameof(ArchiveProjectLabel));
        Changed(nameof(CommentFilterAction));
        if (!ReferenceEquals(previousTerms, CommentTerms))
            _ = ProjectGalleryAsync(preserveSelection: true);
        else
            Changed(nameof(CommentSearchStatus));
    }

    private async Task ProjectGalleryAsync(bool preserveSelection)
    {
        commentSearch?.Cancel();
        commentSearch = null;
        CommentSearchWarning = "";
        Changed(nameof(CommentSearchWarning));
        var candidates = FilterGallerySources(galleryCandidates);
        var terms = CommentTerms;
        if (selectedProject is not { } project || candidates.Length == 0 || terms.Length == 0)
        {
            NotifyCommentSearchState();
            SetGalleryImages(candidates, preserveSelection);
            return;
        }

        if (!preserveSelection)
            SetGalleryImages([], preserveSelection: false);
        using var search = new CancellationTokenSource();
        commentSearch = search;
        NotifyCommentSearchState();
        try
        {
            var cache = GalleryCache;
            var order = galleryOrder;
            var result = await Task.Run(() => SearchComments(project, candidates, terms, cache, order, search.Token), search.Token);
            if (ReferenceEquals(commentSearch, search) && !search.IsCancellationRequested)
            {
                if (galleryOrder == order)
                    PublishGalleryImages(result.Images, result.Breakdown, preserveSelection);
                else
                    SetGalleryImages(result.Images, preserveSelection);
                if (result.Unreadable > 0)
                    CommentSearchWarning = UiText.Format("JpegCommentsUnreadable", result.Unreadable);
                Changed(nameof(CommentSearchWarning));
            }
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(commentSearch, search))
            {
                commentSearch = null;
                NotifyCommentSearchState();
            }
        }
    }

    private static (ImageEntry[] Images, string Breakdown, int Unreadable) SearchComments(Project project, ImageEntry[] candidates,
        string[] terms, PreviewCache? cache, GalleryImageOrder order, CancellationToken token)
    {
        var matches = new List<ImageEntry>();
        int unreadable = 0;
        foreach (var image in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (JpegComments.Matches(JpegComments.ReadImage(project, image, token, cache), terms))
                    matches.Add(image);
            }
            catch (Exception error) when (JpegComments.IsReadError(error)) { unreadable++; }
        }
        token.ThrowIfCancellationRequested();
        return (CatalogService.OrderImages(matches, order), FormatGallerySources(matches), unreadable);
    }

    private void SetGalleryImages(ImageEntry[] images, bool preserveSelection) =>
        PublishGalleryImages(CatalogService.OrderImages(images, galleryOrder), FormatGallerySources(images), preserveSelection);

    private void PublishGalleryImages(ImageEntry[] images, string breakdown, bool preserveSelection)
    {
        if (preserveSelection)
            BeforeFilteredGalleryChange?.Invoke();
        Images = images;
        GallerySourceBreakdown = breakdown;
        Changed(nameof(Images));
        Changed(nameof(IsGalleryEmpty));
        Changed(nameof(EmptyGalleryMessage));
        Changed(nameof(GallerySourceBreakdown));
        Changed(nameof(GalleryTotalText));
        if (preserveSelection)
            AfterFilteredGalleryChange?.Invoke();
    }

    private void NotifyCommentSearchState()
    {
        Changed(nameof(IsSearchingComments));
        Changed(nameof(CanInteractWithGallery));
        Changed(nameof(CommentSearchStatus));
        Changed(nameof(EmptyGalleryMessage));
        NotifyGalleryActivity();
    }

    private void NotifyGalleryActivity()
    {
        Changed(nameof(HasGalleryActivity));
        Changed(nameof(GalleryActivityText));
    }

    internal void SetGallerySelectionCount(int count)
    {
        if (gallerySelectionCount == count)
            return;
        gallerySelectionCount = count;
        Changed(nameof(GallerySelectionText));
    }

    private static string FormatGallerySources(IEnumerable<ImageEntry> images)
    {
        int outputCount = 0;
        var archiveCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [ArchiveLabels.Default] = 0 };
        foreach (var image in images)
        {
            if (image.FromArchive)
            {
                string label = image.ArchiveLabel ?? "Archive";
                archiveCounts[label] = archiveCounts.GetValueOrDefault(label) + 1;
            }
            else
                outputCount++;
        }

        var counts = new List<string>
        {
            UiText.Format("GallerySourceImageCount", "Output", outputCount),
            UiText.Format("GallerySourceImageCount", ArchiveLabels.Default, archiveCounts[ArchiveLabels.Default])
        };
        archiveCounts.Remove(ArchiveLabels.Default);
        foreach (var label in archiveCounts.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            string name = label.Key.Equals("Output", StringComparison.OrdinalIgnoreCase) ? $"Archive / {label.Key}" : label.Key;
            counts.Add(UiText.Format("GallerySourceImageCount", name, label.Value));
        }
        return string.Join("  ·  ", counts);
    }
}
