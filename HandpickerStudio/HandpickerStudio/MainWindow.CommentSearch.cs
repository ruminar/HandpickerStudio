using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HandpickerStudio;

public partial class MainWindow
{
    private const int MaximumCommentConditions = 5;
    private readonly ObservableCollection<CommentSearchCondition> commentConditions = [];
    private GridLength commentPaneWidth = new(1, GridUnitType.Star);
    private CancellationTokenSource? commentPreview;
    private CancellationTokenSource? commentArchivePreparation;
    private HashSet<string> filterSelection = new(StringComparer.OrdinalIgnoreCase);

    private void InitializeCommentSearch()
    {
        CommentConditions.ItemsSource = commentConditions;
        commentConditions.Add(new(CommentConditionEdited));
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

    private void ToggleCommentFilter(object sender, RoutedEventArgs e) => SetCommentFilterPaused(viewModel.HasCommentFilter);

    private void SetCommentFilterPaused(bool paused)
    {
        commentArchivePreparation?.Cancel();
        viewModel.SetCommentFilterPaused(paused);
    }

    private void ArrangeGalleryHeader(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            DockPanel.SetDock(GalleryHeaderActions, e.NewSize.Width < 540 ? Dock.Bottom : Dock.Right);
    }

    private void SetCommentPaneVisible(bool visible)
    {
        CommentPaneToggle.IsChecked = visible;
        DisplayRightPane(visible);
        RefreshCommentArchiveButtons();
        _ = ShowSelectedCommentAsync();
    }

    private void DisplayRightPane(bool visible)
    {
        if (visible == (CommentPane.Visibility == Visibility.Visible))
            return;
        if (!visible)
            commentPaneWidth = CommentPaneColumn.Width;
        CommentPaneColumn.Width = visible ? commentPaneWidth : new GridLength(0);
        CommentPaneColumn.MinWidth = visible ? 180 : 0;
        CommentPane.Visibility = CommentPaneSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddCommentCondition(object sender, RoutedEventArgs e)
    {
        if (commentConditions.Count < MaximumCommentConditions)
        {
            commentConditions.Add(new(CommentConditionEdited));
            AddCommentConditionButton.IsEnabled = commentConditions.Count < MaximumCommentConditions;
        }
    }

    private void ArrangeCommentCondition(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && sender is DockPanel row)
            DockPanel.SetDock(row.Children[0], e.NewSize.Width < 265 ? Dock.Bottom : Dock.Right);
    }

    private void RemoveCommentCondition(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CommentSearchCondition condition })
            return;
        if (commentConditions.Count == 1)
            condition.Clear();
        else
            commentConditions.Remove(condition);
        AddCommentConditionButton.IsEnabled = true;
        ApplyCommentConditions();
    }

    private void CommentConditionEdited()
    {
        commentArchivePreparation?.Cancel();
        RefreshCommentArchiveButtons();
    }

    private void ToggleCommentCondition(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CommentSearchCondition condition })
        {
            condition.Toggle();
            ApplyCommentConditions();
        }
    }

    private void CommitCommentCondition(object sender, KeyEventArgs e)
    {
        // IME conversion uses Key.ImeProcessed even when its underlying key is Enter.
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None ||
            sender is not TextBox { DataContext: CommentSearchCondition condition } box)
            return;

        e.Handled = true;
        if (e.IsRepeat)
            return;

        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        condition.Commit();
        ApplyCommentConditions();
    }

    private void PasteCommentCondition(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text)
            return;

        string singleLine = text.ReplaceLineEndings(" ");
        if (singleLine == text)
            return;

        e.DataObject = new DataObject(DataFormats.UnicodeText, singleLine);
        e.FormatToApply = DataFormats.UnicodeText;
    }

    private void ClearCommentSearch(object sender, RoutedEventArgs e)
    {
        foreach (var condition in commentConditions)
            condition.Clear();
        ApplyCommentConditions();
    }

    private void ApplyCommentConditions()
    {
        commentArchivePreparation?.Cancel();
        viewModel.ApplyCommentFilter(commentConditions.Select(condition => condition.AppliedTerm).OfType<string>().ToArray());
        RefreshCommentArchiveButtons();
    }

    private void CancelCommentSearch(object sender, RoutedEventArgs e) => SetCommentFilterPaused(true);

    private void GalleryCommentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        viewModel.SetGallerySelectionCount(Gallery.SelectedItems.Count);
        _ = ShowSelectedCommentAsync();
    }

    private async Task ShowSelectedCommentAsync()
    {
        commentPreview?.Cancel();
        commentPreview = null;
        if (SelectedCommentText is null)
            return;
        SelectedCommentText.Text = "";
        if (!IsCommentPaneAvailable || Gallery.SelectedItems.Count != 1 ||
            Gallery.SelectedItem is not ImageEntry image || viewModel.SelectedProject is not { } project)
            return;

        using var read = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        commentPreview = read;
        try
        {
            var cache = viewModel.GalleryCache;
            string? text = await Task.Run(() => JpegComments.ReadImage(project, image, read.Token, cache), read.Token);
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
            case nameof(MainViewModel.SelectedFolder):
                commentArchivePreparation?.Cancel();
                _ = ShowSelectedCommentAsync();
                break;
            case nameof(MainViewModel.IsLoading) when viewModel.IsLoading:
            case nameof(MainViewModel.GalleryScopeCaption):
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

    private bool CanPrepareCommentArchive() => IsLoaded && IsCommentPaneAvailable &&
        !operationRunning && commentArchivePreparation is null && !viewModel.IsLoading && !viewModel.IsSearchingComments &&
        viewModel.CanSave && (viewModel.SelectedProject?.IsIndependent == true || !viewModel.IsShowingFolder && viewModel.HasVisibleOutput) &&
        !commentConditions.Any(condition => condition.HasPendingEdit);

    private void RefreshCommentArchiveButtons()
    {
        RefreshArchiveRuleRunOptions();
        bool ready = viewModel.SelectedProject is not null && CanPrepareCommentArchive();
        ArchiveCommentMatchesProject.IsEnabled = ready;
        if (viewModel.SelectedProject?.IsIndependent == true)
        {
            ArchiveCommentMatchesCheckpoint.IsEnabled = ready && CurrentRuleFolder is not null;
            return;
        }
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        ArchiveCommentMatchesCheckpoint.IsEnabled = ready && (viewModel.IsShowingUnassigned
            ? viewModel.Images.Any(image => ArchiveHistory.HasUnassignedArchiveDate(image, today) || ArchiveHistory.IsDefaultArchive(image))
            : viewModel.SelectedCheckpoint is not null && viewModel.Images.Any(image =>
                ArchiveHistory.HasArchiveDate(image, today) || ArchiveHistory.IsDefaultArchive(image)));
    }

    private async void ArchiveCommentMatchesForCheckpoint(object sender, RoutedEventArgs e) => await ArchiveCommentMatchesAsync(projectWide: false);

    private async void ArchiveCommentMatchesForProject(object sender, RoutedEventArgs e) => await ArchiveCommentMatchesAsync(projectWide: true);

    private void CancelCommentArchivePreparation(object sender, RoutedEventArgs e) => commentArchivePreparation?.Cancel();

    private void SetCommentArchiveProgress(string? message, bool canCancel = false)
    {
        CommentArchiveProgressText.Text = message ?? "";
        CancelCommentArchiveButton.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
        CommentArchiveProgressBar.IsIndeterminate = message is not null;
        CommentArchiveProgress.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ArchiveCommentMatchesAsync(bool projectWide)
    {
        if (viewModel.SelectedProject is not { } project || !CanPrepareCommentArchive())
            return;
        string? displayed = viewModel.SelectedCheckpoint?.RelativePath;
        var folder = !projectWide && project.IsIndependent ? CurrentRuleFolder : null;
        bool showingUnassigned = viewModel.IsShowingUnassigned;
        bool unassigned = !projectWide && showingUnassigned;
        if (!projectWide && !unassigned && displayed is null && folder is null)
            return;

        string title = projectWide ? viewModel.ArchiveProjectLabel : viewModel.ArchiveCurrentViewLabel;
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var terms = viewModel.CommentTerms;
        bool hasFilter = terms.Length != 0;
        string label = ArchiveLabels.Default;
        bool includeDefault = false;
        var cache = viewModel.GalleryCache;
        var displayedImages = viewModel.Images;
        if (projectWide)
        {
            string scope = UiText.Format(hasFilter ? "CommentArchiveProjectConfirmation" : "ArchiveAllProjectConfirmation", project.Name) +
                Environment.NewLine +
                UiText.Get(project.IsIndependent ? "ArchiveAllEnabledRoots" : "CommentArchiveIncludesOtherCheckpoints");
            string message = WithUnfilteredNotice(scope);
            string withDefault = message + Environment.NewLine + UiText.Get("DefaultArchiveIncluded");
            if (!ConfirmCommentArchive(title, message, withDefault, hasOutput: true, out label, out includeDefault) || !StillApplicable())
                return;
            RecordArchiveRule(project, terms, label);
        }
        bool scanDefault = projectWide ? includeDefault : project.IsIndependent || viewModel.ArchiveLabelsInProject.Any(item =>
            item.Name.Equals(ArchiveLabels.Default, StringComparison.OrdinalIgnoreCase) && item.Count != 0);

        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        bool progressFinished = false;
        bool moveInProgress = false;
        bool waitingForCopyConfirmation = false;
        string moveStatus = UiText.Get("CommentArchiveRescanning");
        var reportProgress = ArchiveProgress.CreateReporter(ShowProgress);
        SetCommentArchiveProgress(UiText.Get("CommentArchiveScanning"), canCancel: true);
        try
        {
            commentArchivePreparation = preparation;
            RefreshCommentArchiveButtons();
            CommentArchivePlan plan;
            try
            {
                plan = await Task.Run(() => unassigned
                    ? ArchiveHistory.PlanUnassignedByComment(projects, project, holds, displayedImages, terms,
                        preparation.Token, cache, reportProgress, scanDefault)
                    : ArchiveHistory.PlanByComment(projects, project, holds, projectWide ? null : displayed, terms,
                        preparation.Token, cache, reportProgress, scanDefault,
                        folder is null ? null : FolderOperations.Capture(folder, preparation.Token)),
                    preparation.Token);
                preparation.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (preparation.IsCancellationRequested) { return; }
            catch (Exception error) when (IsOperationError(error))
            {
                SetCommentArchiveProgress(null);
                if (!preparation.IsCancellationRequested && IsLoaded)
                    ShowReport(title, error.Message);
                return;
            }
            finally
            {
                commentArchivePreparation = null;
                RefreshCommentArchiveButtons();
            }

            if (!StillApplicable() || OwnedWindows.OfType<Window>().Any(window => window.IsVisible))
                return;
            if (plan.Candidates.Length == 0)
            {
                SetCommentArchiveProgress(null);
                ShowReport(title, WithWarnings(UiText.Get(hasFilter ? "NoCommentArchiveMatches" : "NoEligibleArchiveImages"), plan.Warnings));
                return;
            }

            if (!projectWide)
            {
                SetCommentArchiveProgress(null);
                var outputPlan = plan with { Candidates = plan.Candidates.Where(item => item.SourceArchive is null).ToArray() };
                int defaultCount = plan.Candidates.Length - outputPlan.Candidates.Length;
                string message = ConfirmCandidates(outputPlan);
                string withDefault = ConfirmCandidates(plan, defaultCount);
                if (!ConfirmCommentArchive(title, message, withDefault, outputPlan.Candidates.Length != 0,
                    out label, out includeDefault) || !StillApplicable())
                    return;
                if (!unassigned)
                    RecordArchiveRule(project, terms, label);
                if (!includeDefault)
                    plan = outputPlan;

                string ConfirmCandidates(CommentArchivePlan candidates, int? fromDefault = null)
                {
                    string counts = folder is not null ? UiText.Format("ManualArchiveImageCount", candidates.Candidates.Length) : unassigned
                        ? UiText.Format("UnassignedArchiveCandidateCount", project.Name, candidates.Candidates.Length)
                        : UiText.Format("CommentArchiveConfirmation", project.Name, candidates.CheckpointCount, candidates.Candidates.Length);
                    if (fromDefault is { } count)
                        counts += Environment.NewLine + UiText.Format("DefaultArchiveIncludedCount", count);
                    string scope = folder is not null ? UiText.Format("ArchiveFolderAndDescendants", folder.FullPath) : unassigned
                        ? string.Join(Environment.NewLine, candidates.Candidates.Select(candidate => candidate.Image.Root.OutputPath)
                            .Distinct(StringComparer.OrdinalIgnoreCase))
                        : displayed!;
                    return WithWarnings(WithUnfilteredNotice(counts + Environment.NewLine + scope), plan.Warnings);
                }
            }

            moveInProgress = true;
            SetCommentArchiveProgress(moveStatus);
            var cleanup = BeginCacheCleanup();
            await RunOperation(title, CreateArchiveOperation(this, viewModel, project, selection: null, restore: false,
                cleanup, plan: plan, label: label, reportProgress: reportProgress, copyConfirmation: ShowCopyConfirmation),
                cleanup: cleanup, workFinished: FinishProgress, cacheCleanupStarted: ShowCacheCleanup,
                refreshViews: () => RefreshProjectViewsAsync(project.Id));
        }
        finally { FinishProgress(); }

        void ShowProgress(ArchiveProgress update)
        {
            if (progressFinished)
                return;
            if (update.Stage is ArchiveProgressStage.Scanning or ArchiveProgressStage.Checking)
            {
                if (!ReferenceEquals(commentArchivePreparation, preparation))
                    return;
                string message = update.Stage == ArchiveProgressStage.Scanning ? UiText.Get("CommentArchiveScanning") :
                    UiText.Format(hasFilter ? "CommentArchiveCheckingComments" : "CommentArchiveCheckingCandidates", update.Processed, update.Total);
                SetCommentArchiveProgress(message, canCancel: true);
                return;
            }
            if (!moveInProgress)
                return;

            moveStatus = update.Stage switch
            {
                ArchiveProgressStage.Moving => UiText.Format("CommentArchiveMoving", update.Processed, update.Total, update.Moved),
                ArchiveProgressStage.CleaningFolders => UiText.Get("CommentArchiveCleaningFolders"),
                _ => UiText.Get("CommentArchiveRescanning")
            };
            if (!waitingForCopyConfirmation)
                SetCommentArchiveProgress(moveStatus);
        }

        void ShowCopyConfirmation(bool waiting)
        {
            waitingForCopyConfirmation = waiting;
            SetCommentArchiveProgress(waiting ? UiText.Get("CommentArchiveWaitingForCopy") : moveStatus);
        }

        void ShowCacheCleanup()
        {
            moveInProgress = false;
            SetCommentArchiveProgress(UiText.Get("CommentArchiveCleaningCache"));
        }

        void FinishProgress()
        {
            if (progressFinished)
                return;
            progressFinished = true;
            SetCommentArchiveProgress(null);
        }

        bool StillApplicable() => ReferenceEquals(viewModel.SelectedProject, project) &&
            (folder is null || folder == viewModel.SelectedFolder) &&
            displayed == viewModel.SelectedCheckpoint?.RelativePath && showingUnassigned == viewModel.IsShowingUnassigned &&
            ReferenceEquals(viewModel.CommentTerms, terms) &&
            CanPrepareCommentArchive();

        static string WithWarnings(string text, string[] warnings) => warnings.Length == 0 ? text :
            text + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, warnings);

        string WithUnfilteredNotice(string text) => hasFilter ? text :
            UiText.Get("ArchiveWithoutCommentFilter") + Environment.NewLine + Environment.NewLine + text;
    }
}
