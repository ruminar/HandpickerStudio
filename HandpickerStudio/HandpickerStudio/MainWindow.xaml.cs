using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace HandpickerStudio;

public partial class MainWindow : Window
{
    private readonly MainViewModel viewModel = new(new SettingsStore(WorkspacePaths.SettingsPath, readOnly: App.IsProbe));
    private bool wasMaximized;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = viewModel;
        InitializePaneTabs();
        InitializeCommentSearch();
        InitializeArchiveRules();
        viewModel.PropertyChanged += ViewModelChanged;
    }

    private void RestorePlacement(object? sender, EventArgs e)
    {
        if (viewModel.LoadSettings() is { } saved)
            NativeWindowPlacement.Restore(new WindowInteropHelper(this).Handle, saved);
        RestorePaneTabs();
        double share = viewModel.ArchiveRulesListShare;
        ArchiveRulesListRow.Height = new GridLength(share, GridUnitType.Star);
        ArchiveRulesEditorRow.Height = new GridLength(1 - share, GridUnitType.Star);
    }

    private void ProjectPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ProjectPicker) || ProjectPicker.SelectedItem is not Project project)
            return;
        viewModel.SelectedProject = project;
        if (!ReferenceEquals(viewModel.SelectedProject, project))
            ProjectPicker.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, viewModel.SelectedProject);
    }

    private void RememberWindowState(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
            wasMaximized = WindowState == WindowState.Maximized;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (App.IsProbe)
            return;
        startupRunning = true;
        try
        {
            var initialize = viewModel.InitializeAsync();
            Guid? startupProject = viewModel.SelectedProject?.Id;
            await initialize;
            var token = windowLifetime.Token;
            var obsoleteRecords = await Task.Run(() => ArchiveHistory.RemoveObsoleteMoveRecords(WorkspacePaths.ArchiveHistoryPath, token), token);
            if (IsLoaded && obsoleteRecords.Length != 0)
                ShowReport(UiText.Get("CouldNotRemoveObsoleteArchiveRecord"), string.Join(Environment.NewLine, obsoleteRecords));
            if (IsLoaded && viewModel.SelectedProject is { } project && project.Id == startupProject &&
                viewModel.CanSave)
                await RunStartupArchiveAsync(project);
        }
        catch (OperationCanceledException) when (windowLifetime.IsCancellationRequested) { return; }
        finally { startupRunning = false; }
        if (IsLoaded && viewModel.CheckUpdatesOnStartup && App.ReleaseProfile is not null)
            await CheckForAppUpdateAsync(automatic: true);
    }

    internal bool ProbeSucceeded => viewModel.SettingsLoaded;

    private void OnClosed(object? sender, EventArgs e)
    {
        windowLifetime.Cancel();
        folderTreesLoad?.Dispose();
        folderTreesLoad = null;
        viewModel.Cancel();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        e.Cancel = operationRunning;
        if (App.IsProbe || e.Cancel)
            return;
        if (App.ExitForUpdate && !CanExitForUpdate())
        {
            e.Cancel = true;
            return;
        }
        if (!ConfirmArchiveRuleChanges())
        {
            e.Cancel = true;
            return;
        }
        double list = ArchiveRulesListRow.Height.Value;
        double editor = ArchiveRulesEditorRow.Height.Value;
        double share = Math.Clamp(list / (list + editor), .05, .95);
        if (NativeWindowPlacement.TryRead(new WindowInteropHelper(this).Handle, out var placement) &&
            !viewModel.SavePlacement(placement.Capture(wasMaximized), share) && App.ExitForUpdate)
            e.Cancel = true;
    }

    private async void AddProject(object sender, RoutedEventArgs e) => await EditProjectAsync(null);

    private async void EditProject(object sender, RoutedEventArgs e) => await EditProjectAsync(viewModel.SelectedProject);

    private async void EditAppearance(object sender, RoutedEventArgs e)
    {
        string previousLanguage = viewModel.DisplayLanguage;
        var editor = new AppearanceSettingsWindow(viewModel.Appearance, viewModel.CreateImageCache,
            viewModel.CheckUpdatesOnStartup, previousLanguage,
            owner => CheckForAppUpdateAsync(automatic: false, owner)) { Owner = this };
        appearanceSettingsWindow = editor;
        editor.SetUpdateStatus(appUpdateStatus);
        bool apply;
        try { apply = editor.ShowDialog() == true; }
        finally { appearanceSettingsWindow = null; }
        if (apply)
        {
            displaySettingsRunning = true;
            try
            {
                await viewModel.ChangeDisplaySettingsAsync(editor.Appearance, editor.CreateImageCache, editor.CheckUpdatesOnStartup, editor.DisplayLanguage);
                if (viewModel.DisplayLanguage != previousLanguage)
                    MessageBox.Show(this, UiText.Get("RestartToChangeLanguage"), UiText.Get("AppSettings"));
            }
            finally { displaySettingsRunning = false; }
        }
    }

    private async void EditRoots(object sender, RoutedEventArgs e) => await EditProjectAsync(viewModel.SelectedProject, showRoots: true);

    private async Task EditProjectAsync(Project? project, bool showRoots = false)
    {
        var editor = new ProjectEditorWindow(project, showRoots, viewModel) { Owner = this };
        if (editor.ShowDialog() != true)
            return;
        if (editor.RemoveRequested && project is not null)
            await viewModel.RemoveProjectAsync(project);
        else if (editor.Result is { } edited)
            await viewModel.SetProjectAsync(edited);
    }

    private async void ToggleRoot(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ImageRoot root })
            await viewModel.ToggleRootAsync(root);
    }

    private async void Reload(object sender, RoutedEventArgs e)
    {
        if (viewModel.IsShowingFolder)
            await ReloadFolderViewAsync();
        else
            await viewModel.ReloadAsync();
    }

    private void SetGalleryPickerCursor(object sender, QueryCursorEventArgs e)
    {
        e.Cursor = ((ComboBox)sender).IsEnabled ? Cursors.Hand : Cursors.Arrow;
        e.Handled = true;
    }

    private void ChangeGalleryView(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedIndex: >= 0 } picker)
            return;

        var layout = (GalleryLayout)picker.SelectedIndex;
        if (layout == viewModel.GalleryView)
            return;

        galleryWheelRemainder = 0;
        var selection = Gallery.SelectedItems.Cast<ImageEntry>().ToArray();
        viewModel.ChangeGalleryView(layout);
        if (selection.Length == 0)
            return;

        // Apply the new panel before restoring any selection lost when its containers were replaced.
        Gallery.UpdateLayout();
        if (!selection.SequenceEqual(Gallery.SelectedItems.Cast<ImageEntry>()))
        {
            Gallery.SelectedItems.Clear();
            foreach (var image in selection)
                Gallery.SelectedItems.Add(image);
        }
        Gallery.ScrollIntoView(selection[0]);
    }

    private void ShowUnresolved(object sender, RoutedEventArgs e) => viewModel.ShowUnresolved();

    private void OpenImage(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is not DependencyObject source)
            return;
        if (ItemsControl.ContainerFromElement(Gallery, source) is ListBoxItem { DataContext: ImageEntry image })
        {
            e.Handled = true;
            ShowImage(image);
        }
    }

    private void OpenImageWithKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            RecycleSelectedImages(sender, e);
            return;
        }
        if (e.Key == Key.Enter && Gallery.SelectedItem is ImageEntry image)
        {
            e.Handled = true;
            ShowImage(image);
        }
    }

    private void OpenSelectedImage(object sender, RoutedEventArgs e)
    {
        if (viewModel.CanInteractWithGallery && Gallery.SelectedItem is ImageEntry image)
            ShowImage(image);
    }

    private async void ShowImage(ImageEntry image)
    {
        ImageEntry[] images = viewModel.Images;
        int index = Array.IndexOf(images, image);
        if (index >= 0 && viewModel.SelectedProject is { } project)
        {
            var viewer = new ImageViewerWindow(images, index, project, viewModel.SelectedCheckpoint, viewModel.GalleryCache,
                readOnly: viewModel.IsShowingFolder) { Owner = this };
            viewer.ShowDialog();
            if (viewer.ImagesChanged)
                await ReloadGalleryAfterRecycleAsync();
        }
    }

    private void ShowWarnings(object sender, RoutedEventArgs e) => ShowReport(UiText.Get("Warnings"), viewModel.Warnings);

    private void ShowCollisions(object sender, RoutedEventArgs e) => ShowReport(UiText.Get("CheckpointNameConflicts"), viewModel.CollisionReport);

    private void ShowReport(string title, string text) => ShowReport(this, title, text);

    private static bool ShowReport(Window owner, string title, string text, string? action = null, ArchiveLabelInput? archiveLabel = null,
        string? cancelLabel = null)
    {
        var report = new Window
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = title,
            Width = 720, Height = 410, MinWidth = 380, MinHeight = 250
        };
        var panel = new DockPanel { Margin = new Thickness(14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        var copy = new Button { Content = UiText.Get("Copy"), Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(archiveLabel?.ConfirmationText ?? text); }
            catch (ExternalException) { MessageBox.Show(report, UiText.Get("CouldNotAccessTheClipboard"), title); }
        };
        actions.Children.Add(copy);
        if (action is not null)
        {
            var confirm = new Button { Content = action, Margin = new Thickness(0, 0, 8, 0) };
            if (archiveLabel is not null)
                confirm.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(ArchiveLabelInput.IsValid)) { Source = archiveLabel });
            confirm.Click += (_, _) => report.DialogResult = true;
            actions.Children.Add(confirm);
        }
        var close = new Button { Content = cancelLabel ?? UiText.Get(action is null ? "Close" : "Cancel"),
            IsCancel = true, IsDefault = action is not null && archiveLabel is null };
        actions.Children.Add(close);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        if (archiveLabel is not null)
        {
            var field = archiveLabel.CreateField();
            DockPanel.SetDock(field, Dock.Top);
            panel.Children.Add(field);
        }
        var reportText = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top
        };
        if (archiveLabel is not null)
            reportText.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding(nameof(ArchiveLabelInput.ConfirmationText))
                { Source = archiveLabel, Mode = System.Windows.Data.BindingMode.OneWay });
        panel.Children.Add(reportText);
        report.Content = panel;
        return report.ShowDialog() == true;
    }
}
