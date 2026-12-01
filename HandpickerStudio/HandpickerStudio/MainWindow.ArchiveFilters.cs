using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace HandpickerStudio;

public partial class MainWindow
{
    private void OpenImageSources(object sender, RoutedEventArgs e)
    {
        if (CommentPaneToggle.IsChecked != true)
            SetCommentPaneVisible(true);
        ImageFilterTabs.SelectedItem = ImageSourcesTab;
    }

    private void ToggleOutputSource(object sender, RoutedEventArgs e) =>
        viewModel.SetOutputSource(((CheckBox)sender).IsChecked == true);

    private void ToggleTodayOutputImages(object sender, RoutedEventArgs e) =>
        viewModel.SetShowTodayOutputImages(((CheckBox)sender).IsChecked == true);

    private void TogglePastOutputImages(object sender, RoutedEventArgs e) =>
        viewModel.SetShowPastOutputImages(((CheckBox)sender).IsChecked == true);

    private void ToggleArchiveSources(object sender, RoutedEventArgs e) => viewModel.ToggleArchiveSources();

    private void ToggleArchiveSource(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: GalleryArchiveLabel label } box)
            viewModel.ToggleArchiveSource(label, box.IsChecked == true);
    }

    private void PrepareLabelRestoreMenu(object sender, ContextMenuEventArgs e)
    {
        if (!CanRunUnassignedArchive || sender is not CheckBox { DataContext: GalleryArchiveLabel { Count: > 0 } })
            e.Handled = true;
    }

    private async void RestoreArchiveLabel(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: GalleryArchiveLabel label })
            await RestoreArchiveScopeAsync(label);
    }

    private async void ReturnArchiveLabelToDefault(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: GalleryArchiveLabel { CanReturnToDefault: true } label })
            await RestoreArchiveScopeAsync(label, returnToDefault: true);
    }

    private async void RestoreLegacyArchive(object sender, RoutedEventArgs e) => await RestoreArchiveScopeAsync(null);

    private async Task RestoreArchiveScopeAsync(GalleryArchiveLabel? label, bool returnToDefault = false)
    {
        if (!CanRunUnassignedArchive || viewModel.SelectedProject is not { } project)
            return;

        string title = UiText.Get(label is null ? "RestoreLegacyArchiveTitle" :
            returnToDefault ? "ReturnLabelToDefault" : "ReturnLabelToOutput");
        var preference = viewModel.GetArchivePreference(project.Id);
        if (label is not null)
        {
            if (label.Count == 0 || !viewModel.ArchiveLabelsInProject.Contains(label))
                return;

            string message = returnToDefault ? UiText.Format("ReturnLabelToDefaultConfirmation", label.Name, label.Count) :
                BuildConfirmation(UiText.Format("LabelArchiveRestoreConfirmation", label.Name, label.Count), label.OutputPaths);
            if (!ShowReport(this, title, message, UiText.Get(returnToDefault ? "ReturnLabelToDefaultAction" : "RestoreArchivedImages")) ||
                !CanRunUnassignedArchive || !ReferenceEquals(viewModel.SelectedProject, project))
                return;
        }

        var legacy = viewModel.LegacyArchiveImages;
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var cleanup = BeginCacheCleanup();
        var progress = BeginRestoreProgress(returnToDefault);
        var confirmCopy = ConfirmCopyOnce(this, progress.ShowCopyConfirmation);
        string history = WorkspacePaths.ArchiveHistoryPath;
        var token = windowLifetime.Token;
        bool executed = false;

        try
        {
            await RunOperation(title, () =>
            {
                var plan = label is null ? ArchiveHistory.PlanLegacyRestore(history, project, legacy, token, progress.Report) :
                    ArchiveHistory.PlanLabelRestore(history, project, label.Name, token, progress.Report, returnToDefault);
                string warnings = plan.Warnings.Length == 0 ? "" : Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, plan.Warnings);
                if (plan.Candidates.Length == 0)
                    return UiText.Get(returnToDefault ? "NoImagesToReturnToDefault" : "NoArchiveScopeRestoreImages") + warnings;

                if (label is null)
                {
                    string message = BuildConfirmation(UiText.Format("LegacyArchiveRestoreConfirmation", plan.Candidates.Length),
                        plan.Candidates.Select(candidate => candidate.Root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase));
                    if (!Dispatcher.Invoke(() => progress.Confirm(() => ShowReport(this, title, message + warnings, UiText.Get("RestoreArchivedImages")))))
                        return null;
                }
                if (!returnToDefault && preference.Automatic)
                    Dispatcher.Invoke(() => SaveArchivePreference(viewModel, preference with { Automatic = false }));
                executed = true;
                return ArchiveHistory.Run(history, projects, project, holds, null, true, confirmCopy, cleanup,
                    restorePlan: plan, reportProgress: progress.Report);
            }, reload: false, cleanup: cleanup, workFinished: progress.Finish, cacheCleanupStarted: () =>
            {
                if (executed)
                    progress.ShowCacheCleanup();
            });
        }
        finally { progress.Finish(); }

        if (executed)
            await viewModel.ReloadAsync(keepGallery: true);

        string BuildConfirmation(string message, IEnumerable<string> outputPaths)
        {
            message += Environment.NewLine + string.Join(Environment.NewLine, outputPaths);
            if (preference.Automatic)
                message += Environment.NewLine + Environment.NewLine + UiText.Get("RestoreTurnsOffAutomaticArchive");
            return message;
        }
    }

    private bool ConfirmCommentArchive(string title, string message, string? withDefaultMessage, bool hasOutput,
        out string label, out bool includeDefault)
    {
        var input = new ArchiveLabelInput(viewModel.ArchiveLabelsInProject.Select(item => item.Name).ToArray(),
            message, withDefaultMessage, hasOutput);
        bool confirmed = ShowReport(this, title, message, UiText.Get("RunArchive"), input);
        label = input.Label;
        includeDefault = input.IncludeDefault;
        return confirmed;
    }

    private sealed class ArchiveLabelInput(string[] choices, string message, string? withDefaultMessage, bool hasOutput) : INotifyPropertyChanged
    {
        private string text = "";
        private bool includeDefault;
        public string Label { get; private set; } = ArchiveLabels.Default;
        public string Error { get; private set; } = "";
        public bool CanIncludeDefault => Error.Length == 0 && Label != ArchiveLabels.Default && withDefaultMessage is not null;
        public bool IsValid => Error.Length == 0 && (hasOutput || IncludeDefault);
        public string ConfirmationText => IncludeDefault ? withDefaultMessage! : message;
        public bool IncludeDefault
        {
            get => CanIncludeDefault && includeDefault;
            set
            {
                includeDefault = value && CanIncludeDefault;
                NotifySelection();
            }
        }
        public string Text
        {
            get => text;
            set
            {
                text = value;
                try
                {
                    Label = ArchiveLabels.Normalize(value);
                    Error = "";
                }
                catch (ArgumentException error) { Error = error.Message; }
                PropertyChanged?.Invoke(this, new(nameof(Error)));
                if (!CanIncludeDefault)
                    includeDefault = false;
                PropertyChanged?.Invoke(this, new(nameof(CanIncludeDefault)));
                NotifySelection();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void NotifySelection()
        {
            PropertyChanged?.Invoke(this, new(nameof(IncludeDefault)));
            PropertyChanged?.Invoke(this, new(nameof(ConfirmationText)));
            PropertyChanged?.Invoke(this, new(nameof(IsValid)));
        }

        internal FrameworkElement CreateField()
        {
            var field = new StackPanel { Margin = new Thickness(0, 0, 0, 10), DataContext = this };
            field.Children.Add(new TextBlock { Text = UiText.Get("ArchiveDestinationLabel") });
            var picker = new ComboBox { IsEditable = true, ItemsSource = choices, MaxDropDownHeight = 200 };
            System.Windows.Automation.AutomationProperties.SetName(picker, UiText.Get("ArchiveDestinationLabel"));
            picker.SetBinding(ComboBox.TextProperty, new Binding(nameof(Text)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            picker.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter || picker.IsDropDownOpen)
                    return;
                picker.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                e.Handled = true;
            };
            field.Children.Add(picker);
            field.Children.Add(new TextBlock { Text = UiText.Get("ArchiveLabelBlankUsesDefault"), TextWrapping = TextWrapping.Wrap });
            var include = new CheckBox { Content = UiText.Get("IncludeDefaultArchiveImages"), Margin = new Thickness(0, 6, 0, 0) };
            include.SetBinding(CheckBox.IsEnabledProperty, new Binding(nameof(CanIncludeDefault)));
            include.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(IncludeDefault)) { Mode = BindingMode.TwoWay });
            field.Children.Add(include);
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            error.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            error.SetBinding(TextBlock.TextProperty, new Binding(nameof(Error)));
            field.Children.Add(error);
            return field;
        }
    }
}
