namespace HandpickerStudio;

internal sealed partial class MainViewModel
{
    private ImageEntry[] galleryCandidates = [];
    private string[] commentTerms = [];
    private CancellationTokenSource? commentSearch;
    private bool showOutput = true;
    private bool showArchive = true;

    public bool ShowOutput
    {
        get => showOutput;
        set => SetImageLocations(value, showArchive);
    }

    public bool ShowArchive
    {
        get => showArchive;
        set => SetImageLocations(showOutput, value);
    }

    public bool ShowArchiveMarks => showOutput && showArchive;
    public bool HasCommentFilter => commentTerms.Length > 0;
    public bool IsSearchingComments => commentSearch is not null;
    public bool CanInteractWithGallery => !IsSearchingComments;
    public string CommentSearchWarning { get; private set; } = "";
    public string? CommentSearchStatus
    {
        get
        {
            if (IsSearchingComments)
                return UiText.Get("JpegCommentSearching");
            if (!HasCommentFilter)
                return null;

            string status = UiText.Get("JpegFilterActive");
            return CommentSearchWarning.Length == 0 ? status : $"{status} · {CommentSearchWarning}";
        }
    }

    internal string[] CommentTerms => commentTerms;

    public event Action? BeforeFilteredGalleryChange;
    public event Action? AfterFilteredGalleryChange;

    private void SetImageLocations(bool output, bool archive)
    {
        bool outputChanged = showOutput != output;
        bool archiveChanged = showArchive != archive;
        if ((!output && !archive) || (!outputChanged && !archiveChanged))
            return;

        showOutput = output;
        showArchive = archive;
        if (outputChanged)
            Changed(nameof(ShowOutput));
        if (archiveChanged)
            Changed(nameof(ShowArchive));
        Changed(nameof(ShowArchiveMarks));
        SetGalleryImages(Images.Where(ImageLocationVisible).ToArray(), preserveSelection: true);
        _ = ProjectGalleryAsync(preserveSelection: true);
    }

    internal void ApplyCommentFilter(string[] terms)
    {
        commentTerms = terms;
        Changed(nameof(HasCommentFilter));
        _ = ProjectGalleryAsync(preserveSelection: true);
    }

    private bool ImageLocationVisible(ImageEntry image) => image.FromArchive ? showArchive : showOutput;

    private async Task ProjectGalleryAsync(bool preserveSelection)
    {
        commentSearch?.Cancel();
        commentSearch = null;
        CommentSearchWarning = "";
        Changed(nameof(CommentSearchWarning));
        var candidates = galleryCandidates.Where(ImageLocationVisible).ToArray();
        var terms = commentTerms;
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
            var result = await Task.Run(() => SearchComments(project, candidates, terms, search.Token), search.Token);
            if (ReferenceEquals(commentSearch, search) && !search.IsCancellationRequested)
            {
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

    private static (ImageEntry[] Images, int Unreadable) SearchComments(Project project, ImageEntry[] candidates,
        string[] terms, CancellationToken token)
    {
        var matches = new List<ImageEntry>();
        int unreadable = 0;
        foreach (var image in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (JpegComments.Matches(JpegComments.ReadImage(project, image, token), terms))
                    matches.Add(image);
            }
            catch (Exception error) when (JpegComments.IsReadError(error)) { unreadable++; }
        }
        return (matches.ToArray(), unreadable);
    }

    private void SetGalleryImages(ImageEntry[] images, bool preserveSelection)
    {
        if (preserveSelection)
            BeforeFilteredGalleryChange?.Invoke();
        Images = images;
        Changed(nameof(Images));
        Changed(nameof(IsGalleryEmpty));
        Changed(nameof(EmptyGalleryMessage));
        Changed(nameof(StatusText));
        if (preserveSelection)
            AfterFilteredGalleryChange?.Invoke();
    }

    private void NotifyCommentSearchState()
    {
        Changed(nameof(IsSearchingComments));
        Changed(nameof(CanInteractWithGallery));
        Changed(nameof(CommentSearchStatus));
        Changed(nameof(EmptyGalleryMessage));
        Changed(nameof(StatusText));
    }
}
