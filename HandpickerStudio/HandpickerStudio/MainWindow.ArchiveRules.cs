using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HandpickerStudio;

public partial class MainWindow
{
    private static readonly char[] RuleLineBreaks = ['\r', '\n'];
    private readonly ArchiveRulesStore archiveRulesStore = new(WorkspacePaths.ArchiveRulesPath, readOnly: App.IsProbe);
    private readonly Dictionary<Guid, RuleDraft> archiveRuleDrafts = [];
    private RuleDraft? archiveRuleDraft;
    private Guid? editingArchiveRule;
    private bool editingNewArchiveRule;
    private Point ruleDragStart;
    private RuleRecording? archiveRuleRecording;

    private sealed record RuleRecording(Guid ProjectId, string ProjectName)
    {
        internal List<ArchiveRule> Rules { get; } = [];
    }

    private sealed class RuleDraft(ProjectArchiveRules saved)
    {
        internal ProjectArchiveRules Saved { get; set; } = saved;
        internal ObservableCollection<ArchiveRule> Rules { get; } = new(saved.Rules);
        internal bool Dirty { get; set; }
    }

    private void InitializeArchiveRules()
    {
        ImageFilterTabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, ImageFilterTabs) && ArchiveRulesTab.IsSelected)
                RefreshArchiveRulesTab();
        };
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedProject))
            {
                if (archiveRuleRecording is { } recording && viewModel.Projects.All(project => project.Id != recording.ProjectId))
                    archiveRuleRecording = null;
                ArchiveRuleIncludeDefault.IsChecked = false;
                HideArchiveRuleEditor();
                if (ArchiveRulesTab.IsSelected)
                    RefreshArchiveRulesTab();
            }
        };
    }

    private void LoadArchiveRulesTab(object sender, RoutedEventArgs e)
    {
        if (ArchiveRulesTab.IsSelected)
            RefreshArchiveRulesTab();
    }

    private void RefreshArchiveRulesTab()
    {
        archiveRuleDraft = null;
        try
        {
            if (viewModel.SelectedProject is { } project)
            {
                if (!archiveRuleDrafts.TryGetValue(project.Id, out var draft) || !draft.Dirty && editingArchiveRule is null)
                    archiveRuleDrafts[project.Id] = draft = new(archiveRulesStore.Load().Document.ForProject(project.Id));
                archiveRuleDraft = draft;
            }
            ArchiveRulesNotice.Text = archiveRuleDraft?.Dirty == true ? UiText.Get("ArchiveRulesUnsaved") : "";
        }
        catch (Exception error) when (IsOperationError(error)) { ArchiveRulesNotice.Text = error.Message; }

        ArchiveRulesList.ItemsSource = archiveRuleDraft?.Rules;
        SaveArchiveRulesButton.IsEnabled = archiveRuleDraft?.Dirty == true;
        RefreshArchiveRuleRunOptions();
    }

    private void ToggleArchiveRuleRecording(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || viewModel.SelectedProject is not { } project ||
            project.Id != draft.Saved.ProjectId || !ArchiveRuleRecordButton.IsEnabled)
            return;

        if (archiveRuleRecording is not { } recording)
            archiveRuleRecording = new(project.Id, project.Name);
        else if (recording.ProjectId == project.Id)
        {
            archiveRuleRecording = null;
            foreach (var rule in recording.Rules)
                draft.Rules.Add(rule);
            if (recording.Rules.Count > 0)
            {
                ArchiveRulesList.SelectedItem = recording.Rules[0];
                MarkArchiveRulesDirty(draft);
            }
        }
        RefreshArchiveRuleRecording();
    }

    private void DiscardArchiveRuleRecording(object sender, RoutedEventArgs e)
    {
        archiveRuleRecording = null;
        RefreshArchiveRuleRecording();
    }

    private void RecordArchiveRule(Project project, string[] terms, string label)
    {
        if (archiveRuleRecording is not { } recording || recording.ProjectId != project.Id)
            return;
        recording.Rules.Add(new ArchiveRule(Guid.NewGuid(), label, terms.Length != 0, terms, false, label).Normalize());
        RefreshArchiveRuleRecording();
    }

    private void RefreshArchiveRuleRecording()
    {
        var recording = archiveRuleRecording;
        bool matchesProject = recording is null || recording.ProjectId == viewModel.SelectedProject?.Id;
        string status = recording is null ? "" : UiText.Format(matchesProject ? "ArchiveRuleRecordingStatus" :
            "ArchiveRuleRecordingOtherProject", recording.ProjectName, recording.Rules.Count);
        ArchiveRuleRecordingStatus.Text = status;
        ArchiveRuleRecordingStatus.Visibility = ArchiveRuleRecordingDot.Visibility =
            recording is null ? Visibility.Collapsed : Visibility.Visible;
        CommentPaneToggle.ToolTip = recording is null ? null : status;
        AutomationProperties.SetHelpText(CommentPaneToggle, status);
        ArchiveRuleRecordButton.Content = UiText.Get(recording is null ? "StartArchiveRuleRecording" : "StopArchiveRuleRecording");
        ArchiveRuleRecordButton.IsEnabled = archiveRuleDraft is not null && matchesProject &&
            editingArchiveRule is null && commentArchivePreparation is null;
        DiscardArchiveRuleRecordingButton.Visibility = ArchiveRuleRecordingStatus.Visibility;
    }

    private void AddArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is null)
            return;
        BeginArchiveRuleEdit(new(Guid.NewGuid(), "", true, [], false, ""), adding: true);
    }

    private void EditArchiveRule(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ArchiveRule rule })
            BeginArchiveRuleEdit(rule, adding: false);
    }

    private void BeginArchiveRuleEdit(ArchiveRule rule, bool adding)
    {
        if (ArchiveRuleEditor.Visibility == Visibility.Visible)
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRuleFinishEditing");
            return;
        }
        editingArchiveRule = rule.Id;
        editingNewArchiveRule = adding;
        ArchiveRuleNameInput.Text = rule.Name;
        ArchiveRuleTermsInput.Text = string.Join(Environment.NewLine, rule.Terms);
        ArchiveRuleMatchAll.IsChecked = rule.MatchAll;
        ArchiveRuleLabelInput.Text = adding ? "" : rule.Label;
        ArchiveRuleEditor.Visibility = Visibility.Visible;
        RefreshArchiveRuleRunOptions();
        ArchiveRuleNameInput.Focus();
    }

    private void ArchiveRuleMatchAllChanged(object sender, RoutedEventArgs e)
    {
        if (ArchiveRuleTermsInput is not null)
            ArchiveRuleTermsInput.IsEnabled = ((CheckBox)sender).IsChecked != true;
    }

    private void ApplyArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || editingArchiveRule is not { } id)
            return;
        var existing = draft.Rules.FirstOrDefault(item => item.Id == id);
        if (existing is null && !editingNewArchiveRule)
        {
            HideArchiveRuleEditor();
            return;
        }

        try
        {
            var rule = new ArchiveRule(id, ArchiveRuleNameInput.Text, existing?.Enabled ?? true,
                ArchiveRuleTermsInput.Text.Split(RuleLineBreaks, StringSplitOptions.RemoveEmptyEntries),
                ArchiveRuleMatchAll.IsChecked == true, ArchiveRuleLabelInput.Text).Normalize();
            if (existing is null)
                draft.Rules.Add(rule);
            else
                draft.Rules[draft.Rules.IndexOf(existing)] = rule;
            ArchiveRulesList.SelectedItem = rule;
            HideArchiveRuleEditor();
            MarkArchiveRulesDirty(draft);
        }
        catch (ArgumentException error) { ArchiveRulesNotice.Text = error.Message; }
    }

    private void CancelArchiveRuleEdit(object sender, RoutedEventArgs e)
    {
        HideArchiveRuleEditor();
        ArchiveRulesNotice.Text = archiveRuleDraft?.Dirty == true ? UiText.Get("ArchiveRulesUnsaved") : "";
    }

    private void HideArchiveRuleEditor()
    {
        editingArchiveRule = null;
        editingNewArchiveRule = false;
        ArchiveRuleEditor.Visibility = Visibility.Collapsed;
        RefreshArchiveRuleRunOptions();
    }

    private void RefreshArchiveRuleRunOptions()
    {
        ArchiveRuleRunOptions.IsEnabled = editingArchiveRule is null && commentArchivePreparation is null;
        RefreshArchiveRuleRecording();
    }

    private void ToggleArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || sender is not CheckBox { DataContext: ArchiveRule rule } toggle)
            return;
        int index = draft.Rules.IndexOf(rule);
        if (index < 0)
            return;
        try
        {
            draft.Rules[index] = (rule with { Enabled = toggle.IsChecked == true }).Normalize();
            MarkArchiveRulesDirty(draft);
        }
        catch (ArgumentException error)
        {
            toggle.IsChecked = rule.Enabled;
            ArchiveRulesNotice.Text = error.Message;
        }
    }

    private void RemoveArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || sender is not MenuItem { Tag: ArchiveRule rule } || !draft.Rules.Remove(rule))
            return;
        if (editingArchiveRule == rule.Id)
            HideArchiveRuleEditor();
        MarkArchiveRulesDirty(draft);
    }

    private void BeginArchiveRuleDrag(object sender, MouseButtonEventArgs e) => ruleDragStart = e.GetPosition(ArchiveRulesList);

    private void DragArchiveRule(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ArchiveRule rule } handle || e.LeftButton != MouseButtonState.Pressed)
            return;
        var movement = e.GetPosition(ArchiveRulesList) - ruleDragStart;
        if (Math.Abs(movement.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(movement.Y) >= SystemParameters.MinimumVerticalDragDistance)
            DragDrop.DoDragDrop(handle, new DataObject(typeof(ArchiveRule), rule), DragDropEffects.Move);
    }

    private void DropArchiveRule(object sender, DragEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || e.Data.GetData(typeof(ArchiveRule)) is not ArchiveRule rule)
            return;
        int source = draft.Rules.IndexOf(rule);
        if (source < 0)
            return;
        int insertion = draft.Rules.Count;
        if (e.OriginalSource is Visual visual && ItemsControl.ContainerFromElement(ArchiveRulesList, visual) is ListBoxItem row)
        {
            insertion = ArchiveRulesList.ItemContainerGenerator.IndexFromContainer(row);
            if (e.GetPosition(row).Y > row.ActualHeight / 2)
                insertion++;
        }
        int destination = insertion > source ? insertion - 1 : insertion;
        if (destination != source)
        {
            draft.Rules.Move(source, destination);
            ArchiveRulesList.SelectedItem = rule;
            MarkArchiveRulesDirty(draft);
        }
        e.Handled = true;
    }

    private void MarkArchiveRulesDirty(RuleDraft draft)
    {
        draft.Dirty = true;
        SaveArchiveRulesButton.IsEnabled = true;
        ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesUnsaved");
    }

    private void SaveArchiveRules(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || !draft.Dirty || !viewModel.CanSave)
            return;
        if (editingArchiveRule is not null)
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRuleFinishEditing");
            return;
        }

        try
        {
            var snapshot = archiveRulesStore.Load();
            var current = snapshot.Document.ForProject(draft.Saved.ProjectId);
            if (!SameRuleSet(draft.Saved.Rules, current.Rules))
                throw new InvalidOperationException(UiText.Get("ArchiveRulesChangedBeforeSave"));
            var saved = archiveRulesStore.Save(snapshot, current with { Rules = draft.Rules.ToArray() });
            draft.Saved = saved.Document.ForProject(draft.Saved.ProjectId);
            draft.Dirty = false;
            SaveArchiveRulesButton.IsEnabled = false;
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesSaved");
        }
        catch (Exception error) when (IsOperationError(error)) { ArchiveRulesNotice.Text = error.Message; }
    }

    private async void PreviewAllCheckpointRules(object sender, RoutedEventArgs e) => await PreviewArchiveRulesAsync(null);

    private async void PreviewCurrentCheckpointRules(object sender, RoutedEventArgs e)
    {
        if (viewModel.SelectedCheckpoint is { } checkpoint)
            await PreviewArchiveRulesAsync(checkpoint);
        else
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRuleCheckpointUnavailable");
    }

    private async Task PreviewArchiveRulesAsync(Checkpoint? checkpoint)
    {
        if (operationRunning || commentArchivePreparation is not null || viewModel.IsLoading || !viewModel.CanSave ||
            archiveRuleDraft is not { } draft || viewModel.SelectedProject is not { } project || project.Id != draft.Saved.ProjectId)
            return;
        if (draft.Dirty || editingArchiveRule is not null)
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesSaveBeforePreview");
            return;
        }
        if (!draft.Saved.Rules.Any(rule => rule.Enabled))
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesNoneEnabled");
            return;
        }
        if (checkpoint is not null && (checkpoint.Project.Id != project.Id || checkpoint.SharedRelativePath))
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRuleCheckpointUnavailable");
            return;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var cache = viewModel.GalleryCache;
        var rules = draft.Saved.Rules;
        bool includeDefault = ArchiveRuleIncludeDefault.IsChecked == true;
        bool progressActive = true;
        bool showingCopy = false;
        string progressText = UiText.Get("CommentArchiveScanning");
        var reportProgress = ArchiveProgress.CreateReporter(ShowProgress);
        string title = UiText.Get("ArchiveRulesPreview");
        commentArchivePreparation = operation;
        try
        {
            RefreshCommentArchiveButtons();
            SetCommentArchiveProgress(progressText, canCancel: true);

            var plan = await Task.Run(() => ArchiveHistory.PlanByRules(projects, project, holds, checkpoint?.RelativePath,
                rules, operation.Token, cache, reportProgress, includeDefault), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            progressActive = false;
            SetCommentArchiveProgress(null);
            if (!ReferenceEquals(project, viewModel.SelectedProject) || draft.Dirty || editingArchiveRule is not null ||
                !ReferenceEquals(rules, draft.Saved.Rules) || OwnedWindows.OfType<Window>().Any(window => window.IsVisible))
                return;
            string scope = checkpoint?.RelativePath ?? UiText.Get("ArchiveRulesAllCheckpoints");
            var lines = new List<string> { UiText.Format("ArchiveRulesPreviewSummary", project.Name, scope, plan.Candidates.Length, plan.Unmatched) };
            lines.Add(UiText.Get(includeDefault ? "ArchiveRulesSourceOutputAndDefault" : "ArchiveRulesSourceOutput"));
            var byRule = plan.Candidates.ToLookup(candidate => candidate.Rule?.Id);
            foreach (var rule in plan.Rules ?? [])
            {
                var matches = byRule[rule.Id];
                int outputCount = matches.Count(candidate => candidate.SourceArchive is null);
                lines.Add(UiText.Format("ArchiveRulePreviewRow", rule.Name, rule.Label, outputCount, matches.Count() - outputCount));
            }
            lines.AddRange(plan.Warnings);
            bool hasCandidates = plan.Candidates.Length != 0;
            if (!ShowReport(this, title, string.Join(Environment.NewLine, lines), hasCandidates ? UiText.Get("RunArchive") : null) ||
                !hasCandidates || operation.IsCancellationRequested || !ReferenceEquals(project, viewModel.SelectedProject))
                return;
            var onDisk = archiveRulesStore.Load().Document.ForProject(project.Id).Rules;
            if (!SameRuleSet(rules, onDisk))
            {
                ShowReport(title, UiText.Get("ArchiveRulesChangedBeforeRun"));
                return;
            }

            var cleanup = BeginCacheCleanup();
            var confirmCopy = ConfirmCopyOnce(this, waiting =>
            {
                showingCopy = waiting;
                SetCommentArchiveProgress(waiting ? UiText.Get("CommentArchiveWaitingForCopy") : progressText, !waiting);
            });
            string history = WorkspacePaths.ArchiveHistoryPath;
            progressActive = true;
            SetCommentArchiveProgress(UiText.Get("CommentArchiveRescanning"), canCancel: true);
            await RunOperation(UiText.Get("ArchiveRulesTab"), () =>
                ArchiveHistory.Run(history, projects, project, holds, null, false, confirmCopy, cleanup, plan: plan,
                    reportProgress: reportProgress, token: operation.Token),
                keepGallery: true, cleanup: cleanup, workFinished: FinishProgress,
                cacheCleanupStarted: () =>
                {
                    progressActive = false;
                    SetCommentArchiveProgress(UiText.Get("CommentArchiveCleaningCache"));
                }, allowProgressCancel: true);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (IsOperationError(error))
        {
            FinishProgress();
            if (IsLoaded)
                ShowReport(title, error.Message);
        }
        finally
        {
            commentArchivePreparation = null;
            FinishProgress();
            RefreshCommentArchiveButtons();
        }

        void ShowProgress(ArchiveProgress update)
        {
            if (!progressActive || showingCopy)
                return;
            progressText = update.Stage switch
            {
                ArchiveProgressStage.Checking => UiText.Format("CommentArchiveCheckingCandidates", update.Processed, update.Total),
                ArchiveProgressStage.Rescanning => UiText.Get("CommentArchiveRescanning"),
                ArchiveProgressStage.Moving => UiText.Format("CommentArchiveMoving", update.Processed, update.Total, update.Moved),
                ArchiveProgressStage.CleaningFolders => UiText.Get("CommentArchiveCleaningFolders"),
                _ => UiText.Get("CommentArchiveScanning")
            };
            SetCommentArchiveProgress(progressText, update.Stage != ArchiveProgressStage.CleaningFolders && !operation.IsCancellationRequested);
        }

        void FinishProgress()
        {
            progressActive = false;
            SetCommentArchiveProgress(null);
        }
    }

    private static bool SameRuleSet(ArchiveRule[] first, ArchiveRule[] second) => first.Length == second.Length &&
        first.Zip(second).All(pair => pair.First with { Terms = pair.Second.Terms } == pair.Second &&
            pair.First.Terms.SequenceEqual(pair.Second.Terms, StringComparer.Ordinal));
}
