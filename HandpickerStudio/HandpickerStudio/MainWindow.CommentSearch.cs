using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class MainWindow
{
    private const int MaximumCommentConditions = 5;
    private readonly ObservableCollection<CommentCondition> draftCommentConditions = [];
    private GridLength commentPaneWidth = new(1, GridUnitType.Star);
    private CancellationTokenSource? commentPreview;
    private CancellationTokenSource? commentArchivePreparation;
    private HashSet<string> filterSelection = new(StringComparer.OrdinalIgnoreCase);

    private sealed class CommentCondition(Action changed)
    {
        private string text = "";
        public string Text
        {
            get => text;
            set { text = value; changed(); }
        }
    }

    private void InitializeCommentSearch()
    {
        CommentConditions.ItemsSource = draftCommentConditions;
        draftCommentConditions.Add(new(DraftCommentConditionsChanged));
        viewModel.BeforeFilteredGalleryChange += () => filterSelection = Gallery.SelectedItems.OfType<ImageEntry>()
            .Select(image => image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        viewModel.AfterFilteredGalleryChange += () =>
        {
            foreach (var image in viewModel.Images.Where(image => filterSelection.Contains(image.FullPath)))
                Gallery.SelectedItems.Add(image);
            filterSelection.Clear();
        };
    }

    private void ToggleCommentPane(object sender, RoutedEventArgs e) => SetCommentPaneVisible(CommentPaneToggle.IsChecked == true);

    private void OpenCommentFilter(object sender, RoutedEventArgs e)
    {
        if (CommentPaneToggle.IsChecked != true)
            SetCommentPaneVisible(true);
        CommentConditions.BringIntoView();
    }

    private void ArrangeGalleryHeader(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            DockPanel.SetDock(GalleryHeaderActions, e.NewSize.Width < 470 ? Dock.Bottom : Dock.Right);
    }

    private void SetCommentPaneVisible(bool visible)
    {
        CommentPaneToggle.IsChecked = visible;
        if (!visible)
            commentPaneWidth = CommentPaneColumn.Width;
        CommentPaneColumn.Width = visible ? commentPaneWidth : new GridLength(0);
        CommentPaneColumn.MinWidth = visible ? 180 : 0;
        CommentPane.Visibility = CommentPaneSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
            commentArchivePreparation?.Cancel();
        RefreshCommentArchiveButtons();
        _ = ShowSelectedCommentAsync();
    }

    private void AddCommentCondition(object sender, RoutedEventArgs e)
    {
        if (draftCommentConditions.Count < MaximumCommentConditions)
        {
            draftCommentConditions.Add(new(DraftCommentConditionsChanged));
            DraftCommentConditionsChanged();
        }
    }

    private void RemoveCommentCondition(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CommentCondition item } && draftCommentConditions.Remove(item))
            DraftCommentConditionsChanged();
    }

    private void DraftCommentConditionsChanged()
    {
        commentArchivePreparation?.Cancel();
        AddCommentConditionButton.IsEnabled = draftCommentConditions.Count < MaximumCommentConditions;
        RefreshCommentArchiveButtons();
    }

    private string[] DraftCommentTerms() => JpegComments.Terms(draftCommentConditions.Select(item => item.Text));

    private void SearchImageComments(object sender, RoutedEventArgs e)
    {
        commentArchivePreparation?.Cancel();
        viewModel.ApplyCommentFilter(DraftCommentTerms());
    }

    private void ClearCommentSearch(object sender, RoutedEventArgs e)
    {
        draftCommentConditions.Clear();
        draftCommentConditions.Add(new(DraftCommentConditionsChanged));
        DraftCommentConditionsChanged();
        viewModel.ApplyCommentFilter([]);
    }

    private void CancelCommentSearch(object sender, RoutedEventArgs e) => viewModel.ApplyCommentFilter([]);

    private void GalleryCommentSelectionChanged(object sender, SelectionChangedEventArgs e) => _ = ShowSelectedCommentAsync();

    private async Task ShowSelectedCommentAsync()
    {
        commentPreview?.Cancel();
        commentPreview = null;
        if (SelectedCommentText is null)
            return;
        SelectedCommentText.Text = "";
        if (CommentPaneToggle.IsChecked != true || Gallery.SelectedItems.Count != 1 ||
            Gallery.SelectedItem is not ImageEntry image || viewModel.SelectedProject is not { } project)
            return;

        using var read = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        commentPreview = read;
        try
        {
            string? text = await Task.Run(() => JpegComments.ReadImage(project, image, read.Token), read.Token);
            if (ReferenceEquals(commentPreview, read) && !read.IsCancellationRequested)
                SelectedCommentText.Text = text ?? UiText.Get("NoJpegComment");
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (JpegComments.IsReadError(error))
        {
            if (ReferenceEquals(commentPreview, read) && !read.IsCancellationRequested)
                SelectedCommentText.Text = UiText.Get("JpegCommentReadFailed");
        }
        finally
        {
            if (ReferenceEquals(commentPreview, read))
                commentPreview = null;
        }
    }

    private void CommentSearchViewModelChanged(string? property)
    {
        switch (property)
        {
            case nameof(MainViewModel.SelectedProject):
            case nameof(MainViewModel.SelectedCheckpoint):
                commentArchivePreparation?.Cancel();
                _ = ShowSelectedCommentAsync();
                break;
            case nameof(MainViewModel.IsLoading) when viewModel.IsLoading:
            case nameof(MainViewModel.GalleryScope):
                commentArchivePreparation?.Cancel();
                break;
            case nameof(MainViewModel.IsLoading):
            case nameof(MainViewModel.CanSave):
            case nameof(MainViewModel.Images):
            case nameof(MainViewModel.IsSearchingComments):
            case nameof(MainViewModel.HasCommentFilter):
                break;
            default:
                return;
        }
        RefreshCommentArchiveButtons();
    }

    private bool CanPrepareCommentArchive(Project project) => IsLoaded && CommentPaneToggle.IsChecked == true &&
        !operationRunning && commentArchivePreparation is null && !viewModel.IsLoading && !viewModel.IsSearchingComments &&
        viewModel.CanSave && viewModel.ShowOutput && viewModel.HasCommentFilter && !viewModel.GetArchivePreference(project.Id).Automatic &&
        viewModel.CommentTerms.SequenceEqual(DraftCommentTerms(), StringComparer.Ordinal);

    private void RefreshCommentArchiveButtons()
    {
        bool ready = viewModel.SelectedProject is { } project && CanPrepareCommentArchive(project);
        ArchiveCommentMatchesProject.IsEnabled = ready;
        ArchiveCommentMatchesCheckpoint.IsEnabled = ready && viewModel.SelectedCheckpoint is not null &&
            viewModel.Images.Any(image => ArchiveHistory.HasArchiveDate(image, DateOnly.FromDateTime(DateTime.Today)));
    }

    private async void ArchiveCommentMatchesForCheckpoint(object sender, RoutedEventArgs e) => await ArchiveCommentMatchesAsync(projectWide: false);

    private async void ArchiveCommentMatchesForProject(object sender, RoutedEventArgs e) => await ArchiveCommentMatchesAsync(projectWide: true);

    private void CancelCommentArchivePreparation(object sender, RoutedEventArgs e) => commentArchivePreparation?.Cancel();

    private async Task ArchiveCommentMatchesAsync(bool projectWide)
    {
        if (viewModel.SelectedProject is not { } project || !CanPrepareCommentArchive(project))
            return;
        string? displayed = viewModel.SelectedCheckpoint?.RelativePath;
        if (!projectWide && displayed is null)
            return;

        string title = UiText.Get(projectWide ? "ArchiveCommentMatchesProject" : "ArchiveCommentMatchesCheckpoint");
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var terms = viewModel.CommentTerms;
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        commentArchivePreparation = preparation;
        CommentArchiveProgress.Visibility = Visibility.Visible;
        CommentPaneScroll.ScrollToBottom();
        RefreshCommentArchiveButtons();
        CommentArchivePlan plan;
        try
        {
            plan = await Task.Run(() => ArchiveHistory.PlanByComment(projects, project, holds,
                projectWide ? null : displayed, terms, preparation.Token), preparation.Token);
            preparation.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (preparation.IsCancellationRequested) { return; }
        catch (Exception error) when (IsOperationError(error))
        {
            if (!preparation.IsCancellationRequested && IsLoaded)
                ShowReport(title, error.Message);
            return;
        }
        finally
        {
            commentArchivePreparation = null;
            CommentArchiveProgress.Visibility = Visibility.Collapsed;
            RefreshCommentArchiveButtons();
        }

        if (!StillApplicable() || OwnedWindows.OfType<Window>().Any(window => window.IsVisible))
            return;

        if (plan.Candidates.Length == 0)
        {
            ShowReport(title, WithWarnings(UiText.Get("NoCommentArchiveMatches")));
            return;
        }

        string message = UiText.Format("CommentArchiveConfirmation", project.Name, plan.CheckpointCount, plan.Candidates.Length);
        if (projectWide)
            message += Environment.NewLine + UiText.Get("CommentArchiveIncludesOtherCheckpoints");
        else
            message += Environment.NewLine + displayed;
        if (!ShowReport(this, title, WithWarnings(message), UiText.Get("RunArchive")) || !StillApplicable())
            return;

        var cleanup = BeginCacheCleanup();
        await RunOperation(title, CreateArchiveOperation(this, viewModel, project, selection: null, restore: false,
            cleanup, plan: plan), keepGallery: true, cleanup: cleanup);

        bool StillApplicable() => ReferenceEquals(viewModel.SelectedProject, project) &&
            displayed == viewModel.SelectedCheckpoint?.RelativePath && ReferenceEquals(viewModel.CommentTerms, terms) &&
            CanPrepareCommentArchive(project);

        string WithWarnings(string text) => plan.Warnings.Length == 0 ? text :
            text + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, plan.Warnings);
    }
}
