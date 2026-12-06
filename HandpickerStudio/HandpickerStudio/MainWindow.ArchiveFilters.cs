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
        OpenPaneTab(ImageSourcesTab);
    }

    private void ToggleOutputSources(object sender, RoutedEventArgs e) => viewModel.ToggleOutputSources();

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

    private async Task RestoreArchiveScopeAsync(GalleryArchiveLabel label, bool returnToDefault = false)
    {
        if (!CanRunUnassignedArchive || viewModel.SelectedProject is not { } project)
            return;

        if (label.Count == 0 || !viewModel.ArchiveLabelsInProject.Contains(label))
            return;

        string title = UiText.Get(returnToDefault ? "ReturnLabelToDefault" : "ReturnLabelToOutput");
        ArchivePreference preference;
        try { preference = returnToDefault ? new(project.Id) : viewModel.GetArchivePreference(project.Id); }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(title, error.Message);
            return;
        }
        string message = returnToDefault ? UiText.Format("ReturnLabelToDefaultConfirmation", label.Name, label.Count) :
            UiText.Format("LabelArchiveRestoreConfirmation", label.Name, label.Count) + Environment.NewLine +
            string.Join(Environment.NewLine, label.OutputPaths);
        if (!returnToDefault && preference.Automatic)
            message += Environment.NewLine + Environment.NewLine + UiText.Get("RestoreTurnsOffAutomaticArchive");
        if (!ShowReport(this, title, message, UiText.Get(returnToDefault ? "ReturnLabelToDefaultAction" : "RestoreArchivedImages")) ||
            !CanRunUnassignedArchive || !ReferenceEquals(viewModel.SelectedProject, project))
            return;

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
                var plan = ArchiveHistory.PlanLabelRestore(project, label.Name, token, progress.Report, returnToDefault);
                string warnings = plan.Warnings.Length == 0 ? "" : Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, plan.Warnings);
                if (plan.Candidates.Length == 0)
                    return UiText.Get(returnToDefault ? "NoImagesToReturnToDefault" : "NoArchiveScopeRestoreImages") + warnings;

                if (!returnToDefault && preference.Automatic)
                    Dispatcher.Invoke(() => viewModel.SaveArchivePreference(preference, preference with { Automatic = false }));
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

    }

    private bool ConfirmCommentArchive(string title, string message, string withDefaultMessage, bool hasOutput,
        out string label, out bool includeDefault)
    {
        var input = new ArchiveLabelInput(viewModel.ArchiveLabelsInProject.Select(item => item.Name).ToArray(),
            message, withDefaultMessage, hasOutput);
        bool confirmed = ShowReport(this, title, message, UiText.Get("RunArchive"), input);
        label = input.Label;
        includeDefault = input.IncludeDefault;
        return confirmed;
    }

    private sealed class ArchiveLabelInput(string[] choices, string message, string withDefaultMessage, bool hasOutput,
        bool allowDefaultSource = true) : INotifyPropertyChanged
    {
        private string text = "";
        private bool includeDefault;
        public string Label { get; private set; } = ArchiveLabels.Default;
        public string Error { get; private set; } = "";
        public bool CanIncludeDefault => allowDefaultSource && Error.Length == 0 && Label != ArchiveLabels.Default;
        public bool IsValid => Error.Length == 0 && (hasOutput || IncludeDefault);
        public string ConfirmationText => IncludeDefault ? withDefaultMessage : message;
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
            if (allowDefaultSource)
            {
                var include = new CheckBox { Content = UiText.Get("IncludeDefaultArchiveImages"), Margin = new Thickness(0, 6, 0, 0) };
                include.SetBinding(CheckBox.IsEnabledProperty, new Binding(nameof(CanIncludeDefault)));
                include.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(IncludeDefault)) { Mode = BindingMode.TwoWay });
                field.Children.Add(include);
            }
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            error.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            error.SetBinding(TextBlock.TextProperty, new Binding(nameof(Error)));
            field.Children.Add(error);
            return field;
        }
    }
}
