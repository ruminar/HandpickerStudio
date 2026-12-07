using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HandpickerStudio;

public partial class MainWindow
{
    public static RoutedCommand SaveArchiveRulesCommand { get; } = new();
    public static RoutedCommand CancelArchiveRulesCommand { get; } = new();

    private static readonly string[] RuleLineBreaks = ["\r\n", "\r", "\n"];
    private RuleDraft? archiveRuleDraft;
    private bool loadingArchiveRuleEditor;
    private bool loadingArchiveRuleSet;
    private bool savingArchiveRules;
    private bool confirmingArchiveRuleChanges;
    private RuleRow? pressedArchiveRule;
    private Point ruleDragStart;
    private RuleRecording? archiveRuleRecording;

    private sealed record RuleRecording(Guid ProjectId, string ProjectName)
    {
        internal HashSet<Guid> RuleIds { get; } = [];
    }

    private sealed class RuleDraft(ArchiveRuleSet saved)
    {
        internal ArchiveRuleSet Saved { get; set; } = saved;
        internal string Name { get; set; } = saved.Name;
        internal ObservableCollection<RuleRow> Rules { get; } = new(saved.Rules.Select(rule => new RuleRow(rule)));
        internal bool Dirty { get; set; }
    }

    private sealed class RuleRow(ArchiveRule rule) : INotifyPropertyChanged
    {
        internal ArchiveRule Rule { get; private set; } = rule;
        public bool Enabled => Rule.Enabled;
        public string Label => Rule.Label.Trim();
        public string Conditions => Rule.Conditions;

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(ArchiveRule value)
        {
            Rule = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    private void InitializeArchiveRules()
    {
        viewModel.ConfirmProjectChange = ConfirmArchiveRuleChanges;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedProject))
            {
                if (archiveRuleRecording is { } recording && viewModel.Projects.All(project => project.Id != recording.ProjectId))
                    archiveRuleRecording = null;
                RefreshArchiveRuleRunOptions();
                RefreshRuleSetUsage();
            }
        };
        foreach (var tabs in new[] { LeftPaneTabs, ImageFilterTabs })
        {
            tabs.SelectionChanged += (_, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, tabs) && tabs.SelectedItem == ArchiveRulesTab)
                    LoadArchiveRules();
                if (ReferenceEquals(e.OriginalSource, tabs) && tabs.SelectedItem == RuleSetsTab)
                    RefreshRuleSets();
            };
        }
    }

    private void LoadArchiveRulesTab(object sender, RoutedEventArgs e)
    {
        if (ArchiveRulesTab.IsSelected)
            LoadArchiveRules();
    }

    private void ArrangeArchiveRuleSetHeader(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && sender is DockPanel row)
            DockPanel.SetDock(row.Children[0], e.NewSize.Width < 285 ? Dock.Bottom : Dock.Right);
    }

    private void EditArchiveRuleSet(ArchiveRuleSet set)
    {
        archiveRuleDraft = new(set);
        ArchiveRulesList.ItemsSource = archiveRuleDraft.Rules;
        ArchiveRuleSetNameInput.Text = set.Name;
        ArchiveRulesNotice.Text = "";
        RefreshRuleSetUsage();
        RefreshArchiveRuleRunOptions();
    }

    private void LoadArchiveRules()
    {
        try
        {
            if (archiveRuleDraft is null && !App.IsProbe)
            {
                var document = viewModel.LoadArchiveRuleSets().Document;
                var assigned = viewModel.SelectedProject is { } project ? document.ForProject(project.Id).RuleSetId : null;
                EditArchiveRuleSet(document.Find(assigned) ?? OrderedRuleSets(document).FirstOrDefault() ?? NewRuleSet());
                RefreshRuleSets(document);
            }
        }
        catch (Exception error) when (IsOperationError(error)) { ArchiveRulesNotice.Text = error.Message; }
        RefreshArchiveRuleRunOptions();
    }

    private void ToggleArchiveRuleRecording(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is null || viewModel.SelectedProject is not { } project || !ArchiveRuleRecordButton.IsEnabled)
            return;

        if (archiveRuleRecording is not { } recording)
            archiveRuleRecording = new(project.Id, project.Name);
        else if (recording.ProjectId == project.Id)
            archiveRuleRecording = null;
        RefreshArchiveRuleRecording();
    }

    private void DiscardArchiveRuleRecording(object sender, RoutedEventArgs e)
    {
        if (archiveRuleRecording is { } recording && archiveRuleDraft is { } draft)
        {
            var savedIds = draft.Saved.Rules.Select(rule => rule.Id).ToHashSet();
            foreach (var row in draft.Rules.Where(row => recording.RuleIds.Contains(row.Rule.Id) && !savedIds.Contains(row.Rule.Id)).ToArray())
                draft.Rules.Remove(row);
            archiveRuleRecording = null;
            UpdateArchiveRuleChanges();
        }
    }

    private void RecordArchiveRule(Project project, string[] terms, string label)
    {
        if (archiveRuleRecording is not { } recording || recording.ProjectId != project.Id || archiveRuleDraft is not { } draft)
            return;
        var rule = new ArchiveRule(Guid.NewGuid(), terms.Length != 0, terms, false, label).Normalize();
        recording.RuleIds.Add(rule.Id);
        draft.Rules.Add(new(rule));
        UpdateArchiveRuleChanges();
    }

    private void RefreshArchiveRuleRecording()
    {
        var recording = archiveRuleRecording;
        bool matchesProject = recording is null || recording.ProjectId == viewModel.SelectedProject?.Id;
        string status = recording is null ? "" : UiText.Format(matchesProject ? "ArchiveRuleRecordingStatus" :
            "ArchiveRuleRecordingOtherProject", recording.ProjectName, recording.RuleIds.Count);
        ArchiveRuleRecordingStatus.Text = status;
        ArchiveRuleRecordingStatus.Visibility = ArchiveRuleRecordingDot.Visibility =
            recording is null ? Visibility.Collapsed : Visibility.Visible;
        string filterName = UiText.Get("ImageFilterPane");
        CommentPaneToggle.ToolTip = recording is null ? filterName : filterName + Environment.NewLine + status;
        AutomationProperties.SetHelpText(CommentPaneToggle, status);
        ArchiveRuleRecordButton.Content = UiText.Get(recording is null ? "StartArchiveRuleRecording" : "StopArchiveRuleRecording");
        ArchiveRuleRecordButton.IsEnabled = archiveRuleDraft is not null && viewModel.SelectedProject is not null && matchesProject &&
            commentArchivePreparation is null && !savingArchiveRules;
        DiscardArchiveRuleRecordingButton.Visibility = ArchiveRuleRecordingStatus.Visibility;
    }

    private void AddArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft)
            return;
        int index = draft.Rules.Count;
        if (sender is MenuItem { Tag: RuleRow target })
        {
            index = draft.Rules.IndexOf(target) + 1;
            if (index == 0)
                return;
        }
        InsertArchiveRule(draft, index, new(Guid.NewGuid(), true, [], false, ""));
    }

    private void DuplicateArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || sender is not MenuItem { Tag: RuleRow target })
            return;
        int index = draft.Rules.IndexOf(target);
        if (index >= 0)
            InsertArchiveRule(draft, index + 1, target.Rule with { Id = Guid.NewGuid(), Terms = target.Rule.Terms.ToArray() });
    }

    private void InsertArchiveRule(RuleDraft draft, int index, ArchiveRule rule)
    {
        var row = new RuleRow(rule);
        draft.Rules.Insert(index, row);
        ArchiveRulesList.SelectedItem = row;
        ArchiveRulesList.ScrollIntoView(row);
        ArchiveRuleLabelInput.Focus();
        UpdateArchiveRuleChanges();
    }

    private void ArchiveRuleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = ArchiveRulesList.SelectedItem as RuleRow;
        loadingArchiveRuleEditor = true;
        try
        {
            ArchiveRuleEditor.IsEnabled = row is not null;
            ArchiveRuleLabelInput.Text = row?.Rule.Label ?? "";
            ArchiveRuleTermsInput.Text = row is null ? "" : string.Join(Environment.NewLine, row.Rule.Terms);
            ArchiveRuleMatchAll.IsChecked = row?.Rule.MatchAll == true;
            ArchiveRuleTermsInput.IsEnabled = row?.Rule.MatchAll != true;
        }
        finally { loadingArchiveRuleEditor = false; }
    }

    private void ArchiveRuleOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (loadingArchiveRuleEditor || ArchiveRulesList?.SelectedItem is not RuleRow row)
            return;

        bool matchAll = ArchiveRuleMatchAll.IsChecked == true;
        ArchiveRuleTermsInput.IsEnabled = !matchAll;
        if (ReferenceEquals(sender, ArchiveRuleMatchAll) && matchAll && string.IsNullOrWhiteSpace(ArchiveRuleLabelInput.Text))
        {
            loadingArchiveRuleEditor = true;
            try { ArchiveRuleLabelInput.Text = ArchiveLabels.Default; }
            finally { loadingArchiveRuleEditor = false; }
        }
        row.Update(row.Rule with
        {
            Label = ArchiveRuleLabelInput.Text,
            Terms = ArchiveRuleTermsInput.Text.Split(RuleLineBreaks, StringSplitOptions.None),
            MatchAll = matchAll
        });
        UpdateArchiveRuleChanges();
    }

    private void CompleteArchiveRuleLabel(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyboardDevice.Modifiers != ModifierKeys.None ||
            !string.IsNullOrWhiteSpace(ArchiveRuleLabelInput.Text))
            return;

        string text = ArchiveRuleTermsInput.Text;
        int lineEnd = text.AsSpan().IndexOfAny('\r', '\n');
        int firstLineLength = lineEnd < 0 ? text.Length : lineEnd;
        if (ArchiveRuleTermsInput.CaretIndex > firstLineLength)
            return;
        string condition = text[..firstLineLength];
        if (!string.IsNullOrWhiteSpace(condition))
            ArchiveRuleLabelInput.Text = ArchiveLabels.FromCommentCondition(condition);
    }

    private void RefreshArchiveRuleRunOptions()
    {
        bool busy = savingArchiveRules || commentArchivePreparation is not null;
        ArchiveRuleSetPicker.IsEnabled = AddArchiveRuleSetButton.IsEnabled = CanManageRuleSets;
        ArchiveRuleSetNameInput.IsEnabled = CanManageRuleSets && archiveRuleDraft is not null;
        CommandManager.InvalidateRequerySuggested();
        ArchiveRuleRunOptions.IsEnabled = !busy && viewModel.SelectedProject is not null &&
            archiveRuleDraft is { Dirty: false, Saved.Name.Length: > 0 };
        ArchiveRuleIncludeDefault.IsEnabled = !busy && viewModel.SelectedProject is not null && archiveRuleDraft?.Dirty != true;
        bool independent = viewModel.SelectedProject?.IsIndependent == true;
        CurrentArchiveRuleCaption.Text = UiText.Get(independent ? "RunCurrentFolderRules" : "RunCurrentCheckpointRules");
        AllArchiveRuleCaption.Text = UiText.Get(independent ? "RunProjectArchiveRules" : "RunAllCheckpointRules");
        CurrentArchiveRuleButton.IsEnabled = independent ? CurrentRuleFolder is not null : viewModel.CanChooseGallerySources;
        RefreshArchiveRuleRecording();
    }

    private void ToggleArchiveRule(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: RuleRow row } toggle)
        {
            row.Update(row.Rule with { Enabled = toggle.IsChecked == true });
            UpdateArchiveRuleChanges();
        }
    }

    private void RemoveArchiveRule(object sender, RoutedEventArgs e)
    {
        if (archiveRuleDraft is { } draft && sender is MenuItem { Tag: RuleRow row } && draft.Rules.Remove(row))
            UpdateArchiveRuleChanges();
    }

    private void BeginArchiveRuleDrag(object sender, MouseButtonEventArgs e)
    {
        pressedArchiveRule = null;
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(ArchiveRulesList, source) is not ListBoxItem { DataContext: RuleRow rule } row)
            return;

        for (DependencyObject? element = source; element is not null && element != row;
             element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is CheckBox)
                return;
        }

        pressedArchiveRule = rule;
        ruleDragStart = e.GetPosition(ArchiveRulesList);
    }

    private void CancelArchiveRuleDrag(object sender, MouseEventArgs e) => pressedArchiveRule = null;

    private void DragArchiveRule(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            pressedArchiveRule = null;
        if (pressedArchiveRule is not { } rule || archiveRuleDraft?.Rules.Contains(rule) != true)
            return;

        var movement = e.GetPosition(ArchiveRulesList) - ruleDragStart;
        if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        pressedArchiveRule = null;
        e.Handled = true;
        DragDrop.DoDragDrop(ArchiveRulesList, new DataObject(typeof(RuleRow), rule), DragDropEffects.Move);
    }

    private void DropArchiveRule(object sender, DragEventArgs e)
    {
        if (archiveRuleDraft is not { } draft || e.Data.GetData(typeof(RuleRow)) is not RuleRow rule)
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
            UpdateArchiveRuleChanges();
        }
        e.Handled = true;
    }

    private static ArchiveRule[] ValidatedRules(RuleDraft draft) =>
        draft.Rules.Select(row =>
        {
            var rule = row.Rule.Normalize();
            if (string.IsNullOrWhiteSpace(row.Rule.Label))
                throw new ArgumentException(UiText.Get("ArchiveRuleLabelRequired"));
            return rule;
        }).ToArray();

    private void ArchiveRuleSetNameChanged(object sender, TextChangedEventArgs e)
    {
        if (loadingArchiveRuleSet || archiveRuleDraft is not { } draft)
            return;
        draft.Name = ArchiveRuleSetNameInput.Text;
        UpdateArchiveRuleChanges();
    }

    private void UpdateArchiveRuleChanges()
    {
        if (archiveRuleDraft is not { } draft)
            return;
        string? validationError = null;
        try
        {
            var rules = ValidatedRules(draft);
            draft.Dirty = draft.Name != draft.Saved.Name || !SameRuleSet(draft.Saved.Rules, rules);
        }
        catch (ArgumentException error)
        {
            draft.Dirty = true;
            validationError = error.Message;
        }
        ArchiveRulesNotice.Text = draft.Dirty ? UiText.Get("ArchiveRulesUnsaved") : "";
        if (validationError is not null)
            ArchiveRulesNotice.Text += Environment.NewLine + validationError;
        RefreshArchiveRuleRunOptions();
    }

    private void CanCommitArchiveRuleChanges(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = CanManageRuleSets && archiveRuleDraft?.Dirty == true;
        e.Handled = true;
    }

    private void SaveArchiveRules(object sender, ExecutedRoutedEventArgs e) => TrySaveArchiveRules();

    private bool TrySaveArchiveRules(Window? confirmation = null)
    {
        if (archiveRuleDraft is not { Dirty: true } draft || !CanManageRuleSets)
            return false;

        savingArchiveRules = true;
        RefreshArchiveRuleRunOptions();
        try
        {
            string name = draft.Name.Trim();
            if (name.Length == 0)
                throw new ArgumentException(UiText.Get("ArchiveRuleSetNameRequired"));
            var rules = ValidatedRules(draft);
            var snapshot = viewModel.LoadArchiveRuleSets();
            var current = snapshot.Document.Find(draft.Saved.Id);
            if (draft.Saved.Name.Length == 0 ? current is not null :
                current is null || draft.Saved.Name != current.Name || !SameRuleSet(draft.Saved.Rules, current.Rules))
                throw new InvalidOperationException(UiText.Get("ArchiveRulesChangedBeforeSave"));
            RequireAvailableRuleSetName(snapshot.Document, draft.Saved.Id, name);
            var next = draft.Saved with { Name = name, Rules = rules };
            var saved = viewModel.SaveArchiveRuleSets(snapshot, snapshot.Document.WithSet(next));
            draft.Saved = saved.Document.Find(next.Id)!;
            RestoreSavedArchiveRules(draft);
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesSaved");
            RefreshRuleSets(saved.Document, selectDraft: true);
            return true;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesUnsaved") + Environment.NewLine + error.Message;
            if (confirmation is not null)
                MessageBox.Show(confirmation, error.Message, confirmation.Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            savingArchiveRules = false;
            RefreshArchiveRuleRunOptions();
        }
    }

    private void CancelArchiveRules(object sender, ExecutedRoutedEventArgs e)
    {
        if (archiveRuleDraft is { Dirty: true } draft)
            RestoreSavedArchiveRules(draft);
    }

    private void RestoreSavedArchiveRules(RuleDraft draft)
    {
        Guid? selected = (ArchiveRulesList.SelectedItem as RuleRow)?.Rule.Id;
        draft.Name = draft.Saved.Name;
        loadingArchiveRuleSet = true;
        try { ArchiveRuleSetNameInput.Text = draft.Name; }
        finally { loadingArchiveRuleSet = false; }
        archiveRuleRecording?.RuleIds.IntersectWith(draft.Saved.Rules.Select(rule => rule.Id));
        draft.Rules.Clear();
        foreach (var rule in draft.Saved.Rules)
            draft.Rules.Add(new RuleRow(rule));
        ArchiveRulesList.SelectedItem = draft.Rules.FirstOrDefault(row => row.Rule.Id == selected);
        UpdateArchiveRuleChanges();
    }

    private bool ConfirmArchiveRuleChanges()
    {
        if (archiveRuleDraft is not { Dirty: true } draft)
            return true;
        if (confirmingArchiveRuleChanges || savingArchiveRules)
            return false;

        confirmingArchiveRuleChanges = true;
        try
        {
            var dialog = new Window
            {
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = UiText.Get("ArchiveRulesTab"),
                Width = 435, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
            };
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = UiText.Get("ArchiveRulesConfirmLeaving"), TextWrapping = TextWrapping.Wrap });
            var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            var save = new Button { Content = UiText.Get("Save"), Margin = new Thickness(0, 0, 6, 0), IsEnabled = CanManageRuleSets };
            var discard = new Button { Content = UiText.Get("ArchiveRulesDiscardChanges"), Margin = new Thickness(0, 0, 6, 0) };
            var cancel = new Button { Content = UiText.Get("Cancel"), IsCancel = true };
            save.Click += (_, _) =>
            {
                if (TrySaveArchiveRules(dialog))
                    dialog.DialogResult = true;
            };
            discard.Click += (_, _) =>
            {
                RestoreSavedArchiveRules(draft);
                dialog.DialogResult = true;
            };
            buttons.Children.Add(save);
            buttons.Children.Add(discard);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            return dialog.ShowDialog() == true;
        }
        finally { confirmingArchiveRuleChanges = false; }
    }

    private async void PreviewAllCheckpointRules(object sender, RoutedEventArgs e) => await PreviewArchiveRulesAsync(null);

    private async void PreviewCurrentCheckpointRules(object sender, RoutedEventArgs e) => await PreviewCurrentScopeRulesAsync();

    private FolderLocation? CurrentRuleFolder => viewModel.SelectedFolder is { FromArchive: false, Root.Enabled: true } folder ? folder : null;

    private async Task PreviewCurrentScopeRulesAsync(ArchiveRuleSet? requested = null)
    {
        if (viewModel.SelectedProject?.IsIndependent == true)
        {
            if (CurrentRuleFolder is { } folder)
                await PreviewArchiveRulesAsync(null, requested, folder);
        }
        else if (viewModel.SelectedCheckpoint is { } checkpoint)
            await PreviewArchiveRulesAsync(checkpoint, requested);
        else
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRuleCheckpointUnavailable");
    }

    private async Task PreviewArchiveRulesAsync(Checkpoint? checkpoint, ArchiveRuleSet? requested = null, FolderLocation? folder = null)
    {
        if (operationRunning || commentArchivePreparation is not null || viewModel.IsLoading || !viewModel.CanSave ||
            viewModel.SelectedProject is not { } project)
            return;
        var set = requested ?? archiveRuleDraft?.Saved;
        if (set is null || set.Name.Length == 0)
            return;
        if (RuleSetHasUnsavedChanges(set.Id))
        {
            ArchiveRulesNotice.Text = UiText.Get("ArchiveRulesSaveBeforePreview");
            return;
        }
        if (!set.Rules.Any(rule => rule.Enabled))
        {
            ShowReport(UiText.Get("ArchiveRulesPreview"), UiText.Get("ArchiveRulesNoneEnabled"));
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
        var rules = set.Rules;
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
                rules, operation.Token, cache, reportProgress, includeDefault,
                folder is null ? null : FolderOperations.Capture(folder, operation.Token)), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            progressActive = false;
            SetCommentArchiveProgress(null);
            if (!ReferenceEquals(project, viewModel.SelectedProject) || RuleSetHasUnsavedChanges(set.Id) ||
                OwnedWindows.OfType<Window>().Any(window => window.IsVisible))
                return;
            string scope = folder is not null ? UiText.Format("ArchiveFolderAndDescendants", folder.FullPath) :
                checkpoint?.RelativePath ?? UiText.Get(project.IsIndependent ? "ArchiveAllEnabledRoots" : "ArchiveRulesAllCheckpoints");
            var lines = new List<string> { UiText.Format("ArchiveRuleSetPreviewName", set.Name),
                UiText.Format("ArchiveRulesPreviewSummary", project.Name, scope, plan.Candidates.Length, plan.Unmatched) };
            lines.Add(UiText.Get(includeDefault ? "ArchiveRulesSourceOutputAndDefault" : "ArchiveRulesSourceOutput"));
            var byRule = plan.Candidates.ToLookup(candidate => candidate.Rule?.Id);
            foreach (var rule in plan.Rules ?? [])
            {
                var matches = byRule[rule.Id];
                int outputCount = matches.Count(candidate => candidate.SourceArchive is null);
                lines.Add(UiText.Format("ArchiveRulePreviewRow", rule.Label, rule.Conditions, outputCount, matches.Count() - outputCount));
            }
            lines.AddRange(plan.Warnings);
            bool hasCandidates = plan.Candidates.Length != 0;
            if (!ShowReport(this, title, string.Join(Environment.NewLine, lines), hasCandidates ? UiText.Get("RunArchive") : null) ||
                !hasCandidates || operation.IsCancellationRequested || !ReferenceEquals(project, viewModel.SelectedProject))
                return;
            var onDisk = viewModel.LoadArchiveRuleSets().Document.Find(set.Id);
            if (onDisk is null || !SameRuleSet(rules, onDisk.Rules))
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
                cleanup: cleanup, workFinished: FinishProgress,
                cacheCleanupStarted: () =>
                {
                    progressActive = false;
                    SetCommentArchiveProgress(UiText.Get("CommentArchiveCleaningCache"));
                }, allowProgressCancel: true, refreshViews: () => RefreshProjectViewsAsync(project.Id));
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

    private bool RuleSetHasUnsavedChanges(Guid id) =>
        archiveRuleDraft is { Dirty: true } draft && draft.Saved.Id == id;
}
