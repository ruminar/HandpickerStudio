using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HandpickerStudio;

public partial class MainWindow
{
    private static ArchiveRuleSet NewRuleSet() => new(Guid.NewGuid(), "", []);

    private static IOrderedEnumerable<ArchiveRuleSet> OrderedRuleSets(ArchiveRuleSetsDocument document) =>
        document.Sets.OrderBy(set => set.Name, StringComparer.CurrentCultureIgnoreCase);

    private bool CanManageRuleSets => viewModel.CanSave && !operationRunning && !savingArchiveRules &&
        commentArchivePreparation is null;

    private void LoadRuleSetsTab(object sender, RoutedEventArgs e) => RefreshRuleSets();

    private void RefreshRuleSets(ArchiveRuleSetsDocument? document = null, bool selectDraft = false)
    {
        if (App.IsProbe)
            return;
        try
        {
            document ??= viewModel.LoadArchiveRuleSets().Document;
            var selectedId = selectDraft ? archiveRuleDraft?.Saved.Id :
                (RuleSetsList.SelectedItem as ArchiveRuleSet)?.Id ?? archiveRuleDraft?.Saved.Id;
            RuleSetsList.ItemsSource = OrderedRuleSets(document).ToArray();
            RuleSetsList.SelectedItem = document.Find(selectedId);
            RefreshArchiveRuleSetPicker();
            RuleSetsNotice.Text = "";
            RefreshRuleSetUsage(document);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            RuleSetsNotice.Text = error.Message;
        }
    }

    private void RefreshRuleSetUsage(ArchiveRuleSetsDocument? document = null)
    {
        ArchiveRuleSetUsage.Text = "";
        if (archiveRuleDraft is not { Saved.Name.Length: > 0 } draft)
            return;
        try
        {
            document ??= viewModel.LoadArchiveRuleSets().Document;
            var names = UsingProjects(document, draft.Saved.Id);
            if (names.Length != 0)
                ArchiveRuleSetUsage.Text = UiText.Format("ArchiveRuleSetUsedBy", string.Join(", ", names));
        }
        catch (Exception error) when (IsOperationError(error))
        {
            ArchiveRuleSetUsage.Text = error.Message;
        }
    }

    private string[] UsingProjects(ArchiveRuleSetsDocument document, Guid setId) =>
        viewModel.Projects.Where(project => document.ForProject(project.Id).RuleSetId == setId)
            .Select(project => project.Name).ToArray();

    private void CreateArchiveRuleSet(object sender, RoutedEventArgs e)
    {
        if (CanManageRuleSets)
            SwitchArchiveRuleSet(NewRuleSet(), focusName: true);
    }

    private void EditSelectedArchiveRuleSet(object sender, RoutedEventArgs e)
    {
        if (CanManageRuleSets && RuleSetsList.SelectedItem is ArchiveRuleSet set)
            UseSelectedRuleSet(set);
    }

    private void OpenArchiveRuleSetOnClick(object sender, MouseButtonEventArgs e)
    {
        if (CanManageRuleSets && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(RuleSetsList, source) is ListBoxItem { DataContext: ArchiveRuleSet set })
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (CanManageRuleSets)
                {
                    bool openEditor = LeftPaneTabs.Items.Contains(RuleSetsTab) != LeftPaneTabs.Items.Contains(ArchiveRulesTab);
                    UseSelectedRuleSet(set, openEditor: openEditor);
                }
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void UseSelectedRuleSet(ArchiveRuleSet set, bool focusName = false, bool fromPicker = false, bool openEditor = true)
    {
        try
        {
            var saved = viewModel.LoadArchiveRuleSets().Document.Find(set.Id) ??
                throw new InvalidOperationException(UiText.Get("ArchiveRuleSetUnavailable"));
            SwitchArchiveRuleSet(saved, focusName, openEditor);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (fromPicker)
            {
                RefreshArchiveRuleSetPicker();
                ArchiveRulesNotice.Text = error.Message;
            }
            else
                RuleSetsNotice.Text = error.Message;
        }
    }

    private void ArchiveRuleSetPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loadingArchiveRuleSet && CanManageRuleSets && ArchiveRuleSetPicker.SelectedItem is ArchiveRuleSet set &&
            set.Id != archiveRuleDraft?.Saved.Id)
            UseSelectedRuleSet(set, fromPicker: true);
    }

    private void RefreshArchiveRuleSetPicker()
    {
        var items = RuleSetsList.Items.OfType<ArchiveRuleSet>().ToList();
        var active = archiveRuleDraft?.Saved;
        if (active is { Name.Length: 0 })
            items.Add(active);
        loadingArchiveRuleSet = true;
        try
        {
            ArchiveRuleSetPicker.ItemsSource = items;
            ArchiveRuleSetPicker.SelectedItem = items.FirstOrDefault(set => set.Id == active?.Id);
        }
        finally { loadingArchiveRuleSet = false; }
    }

    private void SwitchArchiveRuleSet(ArchiveRuleSet set, bool focusName = false, bool openEditor = true)
    {
        if (archiveRuleDraft?.Saved.Id != set.Id)
        {
            if (archiveRuleRecording is not null &&
                !ShowReport(this, UiText.Get("ArchiveRuleSetsTab"), UiText.Get("StopRecordingToSwitchRuleSet"),
                    UiText.Get("StopRecordingAndSwitchRuleSet"), cancelLabel: UiText.Get("ContinueRecordingRuleSet")))
            {
                RestoreRuleSetListSelection();
                return;
            }
            if (!ConfirmArchiveRuleChanges())
            {
                RestoreRuleSetListSelection();
                return;
            }
            archiveRuleRecording = null;
            EditArchiveRuleSet(set);
        }
        RestoreRuleSetListSelection();
        if (openEditor)
            OpenPaneTab(ArchiveRulesTab);
        if (focusName)
            Dispatcher.InvokeAsync(() => { ArchiveRuleSetNameInput.Focus(); ArchiveRuleSetNameInput.SelectAll(); },
                System.Windows.Threading.DispatcherPriority.Input);
    }

    private void RestoreRuleSetListSelection()
    {
        RuleSetsList.SelectedItem = RuleSetsList.Items.OfType<ArchiveRuleSet>().FirstOrDefault(set => set.Id == archiveRuleDraft?.Saved.Id);
        RefreshArchiveRuleSetPicker();
    }

    private void PrepareRuleSetMenu(object sender, ContextMenuEventArgs e)
    {
        if (!CanManageRuleSets || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(RuleSetsList, source) is not ListBoxItem { DataContext: ArchiveRuleSet set })
        {
            e.Handled = true;
            return;
        }
        RuleSetsList.SelectedItem = set;
        bool independent = viewModel.SelectedProject?.IsIndependent == true;
        bool canRun = viewModel.SelectedProject is not null && !viewModel.IsLoading &&
            !RuleSetHasUnsavedChanges(set.Id);
        RuleSetRunCurrent.Header = UiText.Get(independent ? "RunCurrentFolderRules" : "RunCurrentCheckpointRules");
        RuleSetRunAll.Header = UiText.Get(independent ? "RunProjectArchiveRules" : "RunAllCheckpointRules");
        RuleSetRunCurrent.IsEnabled = canRun && (independent ? CurrentRuleFolder is not null :
            viewModel.SelectedCheckpoint is { SharedRelativePath: false });
        RuleSetRunAll.IsEnabled = canRun;
        RuleSetUseAutomatically.IsEnabled = viewModel.SelectedProject is not null && !viewModel.IsLoading;
    }

    private async void RunRuleSetForCurrentCheckpoint(object sender, RoutedEventArgs e)
    {
        if (RuleSetsList.SelectedItem is ArchiveRuleSet set)
            await PreviewCurrentScopeRulesAsync(set);
    }

    private async void RunRuleSetForAllCheckpoints(object sender, RoutedEventArgs e)
    {
        if (RuleSetsList.SelectedItem is ArchiveRuleSet set)
            await PreviewArchiveRulesAsync(null, set);
    }

    private void AssignAutomaticRuleSet(object sender, RoutedEventArgs e)
    {
        if (!CanManageRuleSets || viewModel.SelectedProject is not { } project || RuleSetsList.SelectedItem is not ArchiveRuleSet set)
            return;
        try
        {
            var snapshot = viewModel.LoadArchiveRuleSets();
            if (snapshot.Document.Find(set.Id) is null)
                throw new InvalidOperationException(UiText.Get("ArchiveRuleSetUnavailable"));
            var preference = snapshot.Document.ForProject(project.Id);
            var saved = viewModel.SaveArchiveRuleSets(snapshot,
                snapshot.Document.WithPreference(preference with { RuleSetId = set.Id }));
            RefreshRuleSets(saved.Document);
            RuleSetsNotice.Text = UiText.Format("ArchiveRuleSetAssigned", project.Name, set.Name);
        }
        catch (Exception error) when (IsOperationError(error)) { RuleSetsNotice.Text = error.Message; }
    }

    private void RenameRuleSet(object sender, RoutedEventArgs e)
    {
        if (CanManageRuleSets && RuleSetsList.SelectedItem is ArchiveRuleSet set)
            UseSelectedRuleSet(set, focusName: true);
    }

    private void DuplicateRuleSet(object sender, RoutedEventArgs e)
    {
        if (!CanManageRuleSets || RuleSetsList.SelectedItem is not ArchiveRuleSet selected)
            return;
        string? name = PromptRuleSetName(UiText.Get("DuplicateArchiveRuleSet"), UiText.Format("CopyArchiveRuleSetName", selected.Name));
        if (name is null)
            return;
        try
        {
            var snapshot = viewModel.LoadArchiveRuleSets();
            var original = snapshot.Document.Find(selected.Id) ??
                throw new InvalidOperationException(UiText.Get("ArchiveRuleSetUnavailable"));
            Guid id = Guid.NewGuid();
            RequireAvailableRuleSetName(snapshot.Document, id, name);
            var rules = original.Rules.Select(rule => rule with { Id = Guid.NewGuid(), Terms = rule.Terms.ToArray() }).ToArray();
            var saved = viewModel.SaveArchiveRuleSets(snapshot, snapshot.Document.WithSet(new(id, name, rules)));
            RefreshRuleSets(saved.Document);
            RuleSetsList.SelectedItem = saved.Document.Find(id);
        }
        catch (Exception error) when (IsOperationError(error)) { RuleSetsNotice.Text = error.Message; }
    }

    private void DeleteRuleSet(object sender, RoutedEventArgs e)
    {
        if (!CanManageRuleSets || RuleSetsList.SelectedItem is not ArchiveRuleSet selected)
            return;
        try
        {
            var snapshot = viewModel.LoadArchiveRuleSets();
            var current = snapshot.Document.Find(selected.Id) ??
                throw new InvalidOperationException(UiText.Get("ArchiveRuleSetUnavailable"));
            bool editing = archiveRuleDraft?.Saved.Id == selected.Id;
            string title = UiText.Get("DeleteArchiveRuleSet");
            string message = UiText.Format("DeleteArchiveRuleSetConfirmation", current.Name);
            if (editing && (archiveRuleDraft!.Dirty || archiveRuleRecording is not null))
                message += Environment.NewLine + UiText.Get("DeleteArchiveRuleSetDraft");
            var projects = UsingProjects(snapshot.Document, selected.Id);
            if (projects.Length != 0)
                message += Environment.NewLine + Environment.NewLine + UiText.Get("DeleteArchiveRuleSetProjects") +
                    Environment.NewLine + string.Join(Environment.NewLine, projects);
            if (!ShowReport(this, title, message, title))
                return;
            var saved = viewModel.SaveArchiveRuleSets(snapshot, snapshot.Document.WithoutSet(selected.Id));
            if (editing)
            {
                archiveRuleRecording = null;
                EditArchiveRuleSet(NewRuleSet());
            }
            RefreshRuleSets(saved.Document);
        }
        catch (Exception error) when (IsOperationError(error)) { RuleSetsNotice.Text = error.Message; }
    }

    private static void RequireAvailableRuleSetName(ArchiveRuleSetsDocument document, Guid id, string name)
    {
        if (document.Sets.Any(set => set.Id != id && ArchiveRuleSetsStore.NameComparer.Equals(set.Name, name)))
            throw new ArgumentException(UiText.Get("ArchiveRuleSetNameAlreadyUsed"));
    }

    private string? PromptRuleSetName(string title, string initial) =>
        PromptName(title, UiText.Get("ArchiveRuleSetName"), initial, UiText.Get("Save"))?.Trim();

    private string? PromptName(string title, string label, string initial, string action, string? detail = null)
    {
        var owner = OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this;
        var dialog = new Window
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = title, Width = 385,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var input = new TextBox { Text = initial, Margin = new Thickness(0, 4, 0, 12) };
        if (detail is not null)
            panel.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new Label { Content = label, Target = input });
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button
        {
            Content = action, IsDefault = true, IsEnabled = !string.IsNullOrWhiteSpace(initial),
            Margin = new Thickness(0, 0, 6, 0)
        };
        input.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        save.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = UiText.Get("Cancel"), IsCancel = true });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text : null;
    }
}
