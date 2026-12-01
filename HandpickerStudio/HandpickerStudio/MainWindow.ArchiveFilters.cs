using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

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

    private async void RestoreLegacyArchive(object sender, RoutedEventArgs e) => await RestoreArchiveScopeAsync(null);

    private async Task RestoreArchiveScopeAsync(GalleryArchiveLabel? label)
    {
        if (!CanRunUnassignedArchive || viewModel.SelectedProject is not { } project)
            return;

        string title = label is null ? UiText.Get("RestoreLegacyArchiveTitle") : UiText.Get("UndoLabelArchive");
        var preference = viewModel.GetArchivePreference(project.Id);
        if (label is not null)
        {
            if (label.Count == 0 || !viewModel.ArchiveLabelsInProject.Contains(label))
                return;

            string message = BuildConfirmation(UiText.Format("LabelArchiveRestoreConfirmation", label.Name, label.Count),
                label.OutputPaths);
            if (!ShowReport(this, title, message, UiText.Get("RestoreArchivedImages")) ||
                !CanRunUnassignedArchive || !ReferenceEquals(viewModel.SelectedProject, project))
                return;
        }

        var legacy = viewModel.LegacyArchiveImages;
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var cleanup = BeginCacheCleanup();
        var progress = BeginRestoreProgress();
        var confirmCopy = ConfirmCopyOnce(this, progress.ShowCopyConfirmation);
        string history = WorkspacePaths.ArchiveHistoryPath;
        var token = windowLifetime.Token;
        bool executed = false;

        try
        {
            await RunOperation(title, () =>
            {
                var plan = label is null ? ArchiveHistory.PlanLegacyRestore(history, project, legacy, token, progress.Report) :
                    ArchiveHistory.PlanLabelRestore(history, project, label.Name, token, progress.Report);
                string warnings = plan.Warnings.Length == 0 ? "" : Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, plan.Warnings);
                if (plan.Candidates.Length == 0)
                    return UiText.Get("NoArchiveScopeRestoreImages") + warnings;

                if (label is null)
                {
                    string message = BuildConfirmation(UiText.Format("LegacyArchiveRestoreConfirmation", plan.Candidates.Length),
                        plan.Candidates.Select(candidate => candidate.Root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase));
                    if (!Dispatcher.Invoke(() => progress.Confirm(() => ShowReport(this, title, message + warnings, UiText.Get("RestoreArchivedImages")))))
                        return null;
                }
                if (preference.Automatic)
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

    private bool ConfirmCommentArchive(string title, string message, bool hasFilter, out string label)
    {
        var input = hasFilter ? new ArchiveLabelInput(viewModel.ArchiveLabelsInProject.Select(item => item.Name).ToArray()) : null;
        bool confirmed = ShowReport(this, title, message, UiText.Get("RunArchive"), input);
        label = input?.Label ?? ArchiveLabels.Default;
        return confirmed;
    }

    private sealed class ArchiveLabelInput(string[] choices) : INotifyPropertyChanged
    {
        private string text = "";
        public string Label { get; private set; } = ArchiveLabels.Default;
        public string Error { get; private set; } = "";
        public bool IsValid => Error.Length == 0;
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
                PropertyChanged?.Invoke(this, new(nameof(IsValid)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        internal FrameworkElement CreateField()
        {
            var field = new StackPanel { Margin = new Thickness(0, 0, 0, 10), DataContext = this };
            field.Children.Add(new TextBlock { Text = UiText.Get("ArchiveDestinationLabel") });
            var picker = new ComboBox { IsEditable = true, ItemsSource = choices, MaxDropDownHeight = 200 };
            System.Windows.Automation.AutomationProperties.SetName(picker, UiText.Get("ArchiveDestinationLabel"));
            picker.SetBinding(ComboBox.TextProperty, new Binding(nameof(Text)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            field.Children.Add(picker);
            field.Children.Add(new TextBlock { Text = UiText.Get("ArchiveLabelBlankUsesDefault"), TextWrapping = TextWrapping.Wrap });
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            error.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            error.SetBinding(TextBlock.TextProperty, new Binding(nameof(Error)));
            field.Children.Add(error);
            return field;
        }
    }
}
