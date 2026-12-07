using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace HandpickerStudio;

public partial class ProjectEditorWindow : Window
{
    private readonly Guid projectId;
    private readonly ObservableCollection<RootDraft> roots;
    private readonly Project? originalProject;
    private readonly MainViewModel viewModel;
    private readonly Func<Guid, Task> refreshProjectViews;
    private CancellationTokenSource? pendingDetection;
    private ComfyUiInstallation? installation;
    private string preferredSuite = "";
    private bool initialized;
    private bool projectOperationRunning;

    internal ProjectEditorWindow(Project? project, bool showRoots, MainViewModel viewModel, Func<Guid, Task> refreshProjectViews)
    {
        InitializeComponent();
        originalProject = project;
        this.viewModel = viewModel;
        this.refreshProjectViews = refreshProjectViews;
        projectId = project?.Id ?? Guid.NewGuid();
        Title = project is null ? UiText.Get("AddProject") : UiText.Get("ProjectSettings");
        NameInput.Text = project?.Name ?? "";
        ProjectKindPicker.SelectedIndex = project?.IsIndependent == true ? 1 : 0;
        ProjectKindPicker.IsEnabled = project is null;
        CheckpointInput.Text = project?.CheckpointPath ?? "";
        EvaluationInput.Text = project?.EvaluationPath ?? "";
        ComfyUiInput.Text = project?.ComfyUiPath ?? "";
        CacheInput.Text = project?.CachePath ?? "";
        roots = new((project?.Roots ?? []).Select(root => new RootDraft(root)));
        RootsGrid.ItemsSource = roots;
        RegisterThumbnailsButton.DataContext = viewModel;
        ThumbnailTab.Visibility = RatingTransferTab.Visibility =
            project is { IsIndependent: false } ? Visibility.Visible : Visibility.Collapsed;
        ArchiveTab.Visibility = project is null ? Visibility.Collapsed : Visibility.Visible;
        if (project?.IsIndependent == true)
            ArchiveDescription.Text = UiText.Get("IndependentArchiveDescription");
        if (project is not null)
            LoadArchivePreference();
        ArchiveRootPicker.ItemsSource = project?.Roots.Where(root => root.Enabled).ToArray();
        ArchiveRootPicker.SelectedIndex = 0;
        RemoveProjectTab.Visibility = project is null ? Visibility.Collapsed : Visibility.Visible;
        if (project is not null)
            RemoveProjectDescription.Text = UiText.Format("ProjectRemovalDescription", project.Name);
        RatingTransferActions.IsEnabled = project is { EvaluationPath.Length: > 0 };
        if (!RatingTransferActions.IsEnabled)
            RatingTransferDescription.Text = UiText.Get("SelectARatingsJSONInGeneralAndSave");
        if (showRoots)
            EditorTabs.SelectedItem = RootsTab;
        AdvancedSettings.IsExpanded = project is { IsIndependent: false } && ComfyUiInput.Text.Length == 0;
        RefreshProjectKindFields();
        initialized = true;
        Loaded += async (_, _) =>
        {
            if (!showRoots)
                NameInput.Focus();
            await DetectInstallationAsync();
        };
        Closed += (_, _) =>
        {
            initialized = false;
            pendingDetection?.Cancel();
        };
        Closing += (_, args) => args.Cancel |= projectOperationRunning;
    }

    internal Project? Result { get; private set; }
    internal bool RemoveRequested { get; private set; }

    private bool IsIndependent => ProjectKindPicker.SelectedIndex == 1;

    private async void ProjectKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized)
            return;
        RefreshProjectKindFields();
        await DetectInstallationAsync();
    }

    private void RefreshProjectKindFields()
    {
        CheckpointSettings.Visibility = ManualPaths.Visibility = IsIndependent ? Visibility.Collapsed : Visibility.Visible;
        AdvancedSettings.Header = UiText.Get(IsIndependent ? "ImageCacheLocation" : "ManualSetupAndCacheLocation");
        ErrorText.Text = "";
    }

    private void RequestProjectRemoval(object sender, RoutedEventArgs e)
    {
        if (projectOperationRunning || !SaveButton.IsEnabled || originalProject is not { } project)
            return;
        if (MessageBox.Show(this, UiText.Format("RemoveFromTheProjectListItsImagesAnd", project.Name),
            UiText.Get("RemoveProject"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        RemoveRequested = true;
        DialogResult = true;
    }

    private async void RegisterMissingThumbnails(object sender, RoutedEventArgs e)
    {
        if (projectOperationRunning || !SaveButton.IsEnabled || !viewModel.CanRegisterMissingThumbnails ||
            originalProject is not { } project || viewModel.SelectedProject?.Id != project.Id)
            return;

        await RunProjectOperationAsync(ThumbnailReport, UiText.Get("AddingProject"), () => viewModel.RegisterMissingThumbnailsAsync(project));
    }

    private async Task RunProjectOperationAsync(TextBox report, string progress, Func<Task<string>> operation)
    {
        projectOperationRunning = true;
        IsEnabled = false;
        report.Visibility = Visibility.Visible;
        report.Text = progress;
        try { report.Text = await operation(); }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { report.Text = error.Message; }
        finally
        {
            projectOperationRunning = false;
            IsEnabled = true;
        }
    }

    private async void Save(object sender, RoutedEventArgs e)
    {
        CommitRootEdits();
        SaveButton.IsEnabled = false;
        try
        {
            var imageRoots = roots.Select(root => root.ToSettings()).ToArray();
            Project edited;
            if (IsIndependent)
                edited = WorkspacePaths.Normalize(new Project(projectId, NameInput.Text, "", "", CacheInput.Text, imageRoots,
                    Kind: ProjectKind.Independent));
            else if (string.IsNullOrWhiteSpace(ComfyUiInput.Text))
                edited = WorkspacePaths.Normalize(new Project(projectId, NameInput.Text, CheckpointInput.Text,
                    EvaluationInput.Text, CacheInput.Text, imageRoots));
            else
            {
                string input = WorkspacePaths.Normalize(ComfyUiInput.Text);
                if (installation?.SelectedPath != input && !await DetectInstallationAsync() &&
                    initialized && EditorTabs.SelectedItem == RootsTab &&
                    originalProject is { } existing && existing.ComfyUiPath.Equals(input, StringComparison.OrdinalIgnoreCase) &&
                    ComfyUiInput.Text.Trim().Equals(input, StringComparison.OrdinalIgnoreCase))
                {
                    edited = WorkspacePaths.Normalize(existing with
                    {
                        Name = NameInput.Text, CachePath = CacheInput.Text, Roots = imageRoots
                    });
                }
                else
                {
                    if (!initialized || installation is not { } detected || detected.SelectedPath != WorkspacePaths.Normalize(ComfyUiInput.Text))
                        return;

                    var suite = SuitePicker.SelectedItem as DetectedSuite;
                    if (suite is null && detected.Suites.Count(candidate => candidate.HasEvaluation) > 1)
                        throw new ArgumentException(UiText.Get("SelectTheHandpickerSuiteDataFolderToUse"));
                    var modelFolders = detected.Checkpoints;
                    edited = WorkspacePaths.Normalize(new Project(projectId, NameInput.Text, modelFolders[0].Path,
                        suite?.EvaluationPath ?? "", CacheInput.Text, imageRoots,
                        detected.SelectedPath, modelFolders));
                }
            }
            if (!await ValidateReferenceRootsAsync(edited))
                return;
            if (!TrySaveArchivePreference())
                return;
            Result = edited;
            DialogResult = true;
        }
        catch (Exception exception) when (MainWindow.IsOperationError(exception))
        {
            ErrorText.Text = exception.Message;
        }
        finally { SaveButton.IsEnabled = true; }
    }

    private async Task<bool> ValidateReferenceRootsAsync(Project edited)
    {
        var projects = viewModel.Projects;
        var previous = (originalProject?.Roots ?? []).ToDictionary(root => root.Id);
        var changed = edited.Roots.Where(root => root.Enabled &&
            (!previous.TryGetValue(root.Id, out var before) || !before.Enabled ||
             !string.Equals(root.OutputPath, before.OutputPath, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(root.ArchivePath, before.ArchivePath, StringComparison.OrdinalIgnoreCase))).ToArray();
        IsEnabled = false;
        ImageRoot[] warnings;
        try
        {
            warnings = await Task.Run(() =>
            {
                var check = ReferenceRootCheck.Inspect(edited, CancellationToken.None, includeDisabledOutputs: true, projects: projects);
                if (check.Conflicts.FirstOrDefault() is { } conflict)
                    throw new ArgumentException(conflict.Message);

                return changed.Where(root => ArchiveDirectory.MayRequireCopy(root.OutputPath, root.ArchivePath)).ToArray();
            });
        }
        finally { IsEnabled = true; }
        if (!initialized)
            return false;
        if (warnings.Length == 0)
            return true;

        string paths = string.Join(Environment.NewLine + Environment.NewLine, warnings.Select(root =>
            $"{root.Name}{Environment.NewLine}{root.OutputPath}{Environment.NewLine}→ {root.ArchivePath}"));
        return MessageBox.Show(this, UiText.Get("MovingAcrossDrivesOrNetworkSharesCopiesThe") +
            UiText.Format("SaveTheseReferenceRootSettings", Environment.NewLine, Environment.NewLine, Environment.NewLine, paths),
            UiText.Get("ConfirmTheArchiveLocation"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    private async void Detect(object sender, RoutedEventArgs e) => await DetectInstallationAsync();

    private async void ComfyUiPathChanged(object sender, TextChangedEventArgs e)
    {
        if (initialized)
            await DetectInstallationAsync(debounce: true);
    }

    private async Task<bool> DetectInstallationAsync(bool debounce = false)
    {
        pendingDetection?.Cancel();
        if (IsIndependent)
            return false;
        string input = ComfyUiInput.Text.Trim();
        installation = null;
        bool automatic = input.Length > 0;
        ManualPaths.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
        DetectButton.IsEnabled = automatic;
        DetectionResults.Visibility = Visibility.Collapsed;
        ErrorText.Text = "";
        if (!automatic)
        {
            DetectionStatus.Text = UiText.Get("SelectComfyUIWindowsPortableOrTheComfyUIApplication");
            return false;
        }

        using var request = new CancellationTokenSource();
        pendingDetection = request;
        DetectionStatus.Text = UiText.Get("CheckingComfyUIPaths");
        try
        {
            if (debounce)
                await Task.Delay(250, request.Token);
            var detected = await Task.Run(() => ComfyUiDiscovery.Read(input, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!initialized)
                return false;

            installation = detected;
            DetectionStatus.Text = $"{detected.RootPath}{Environment.NewLine}{detected.ConfigStatus}";
            DetectionResults.Visibility = Visibility.Visible;
            DetectedFolders.Text = string.Join(Environment.NewLine, detected.CheckpointLines);
            DetectedFolders.Visibility = detected.CheckpointLines.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (detected.CheckpointLines.Length == 0)
                DetectionStatus.Text += UiText.Format("NoExistingCheckpointFoldersWereFound", Environment.NewLine);
            if (string.IsNullOrWhiteSpace(NameInput.Text))
                NameInput.Text = SuggestedName(detected.SelectedPath);
            string lastSuite = preferredSuite.Length == 0 ? originalProject?.EvaluationPath ?? "" : preferredSuite;
            var selected = detected.Suites.FirstOrDefault(suite => suite.EvaluationPath.Equals(lastSuite, StringComparison.OrdinalIgnoreCase));
            var available = detected.Suites.Where(suite => suite.HasEvaluation).ToArray();
            SuitePicker.ItemsSource = detected.Suites;
            SuitePicker.IsEnabled = detected.Suites.Length > 0;
            SuitePicker.SelectedItem = selected ?? (available.Length == 1 ? available[0] : detected.Suites.Length == 1 ? detected.Suites[0] : null);
            UpdateSuiteStatus();
            return true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
        catch (Exception exception) when (MainWindow.IsOperationError(exception))
        {
            if (!request.IsCancellationRequested && initialized)
            {
                DetectionStatus.Text = UiText.Get("CouldNotDetectTheComfyUIPaths");
                ErrorText.Text = exception.Message;
            }
            return false;
        }
        finally
        {
            if (ReferenceEquals(pendingDetection, request))
                pendingDetection = null;
        }
    }

    private void SuiteChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SuitePicker.SelectedItem is DetectedSuite suite)
            preferredSuite = suite.EvaluationPath;
        UpdateSuiteStatus();
    }

    private static string SuggestedName(string selectedPath)
    {
        var folder = new DirectoryInfo(selectedPath);
        if (folder.Name.Equals("ComfyUI", StringComparison.OrdinalIgnoreCase) && folder.Parent is { Parent: not null } parent)
            folder = parent;
        if (folder.Name.Equals("ComfyUI_windows_portable", StringComparison.OrdinalIgnoreCase) && folder.Parent is { Parent: not null } workspace)
            folder = workspace;
        return folder.Name;
    }

    private void UpdateSuiteStatus()
    {
        if (installation is not { } detected)
            return;

        SuiteStatus.Text = SuitePicker.SelectedItem is DetectedSuite suite ? suite.Details :
            detected.Suites.Length == 0 ? UiText.Get("HandpickerSuiteWasNotFound") : UiText.Get("SelectADataFolderToSeeTheCheck");
    }

    private void AddRoot(object sender, RoutedEventArgs e)
    {
        CommitRootEdits();
        var root = new RootDraft(new(Guid.NewGuid(), UiText.Get("ReferenceRoots"), "", "", true));
        roots.Add(root);
        RootsGrid.SelectedItem = root;
        RootsGrid.ScrollIntoView(root);
    }

    private void RemoveRoot(object sender, RoutedEventArgs e)
    {
        CommitRootEdits();
        if (RootsGrid.SelectedItem is RootDraft root)
            roots.Remove(root);
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TextBox input } && PickFolder(input.Text) is { } selected)
            input.Text = selected;
    }

    private void BrowseEvaluation(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = UiText.Get("SelectTheHandpickerSuiteRatingsJSON"), Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) == true)
            EvaluationInput.Text = dialog.FileName;
    }

    private void BrowseOutput(object sender, RoutedEventArgs e) => BrowseRootPath(selectArchive: false);

    private void BrowseArchive(object sender, RoutedEventArgs e) => BrowseRootPath(selectArchive: true);

    private void BrowseRootPath(bool selectArchive)
    {
        CommitRootEdits();
        if (RootsGrid.SelectedItem is not RootDraft root)
        {
            ErrorText.Text = UiText.Get("SelectAReferenceRootToEdit");
            return;
        }

        string? selected = PickFolder(selectArchive ? root.ArchivePath : root.OutputPath);
        if (selected is null)
            return;

        if (selectArchive)
            root.ArchivePath = selected;
        else
            root.OutputPath = selected;
        ErrorText.Text = "";
    }

    private string? PickFolder(string currentPath)
    {
        var dialog = new OpenFolderDialog { Title = UiText.Get("SelectFolder") };
        if (Path.IsPathFullyQualified(currentPath.Trim()))
            dialog.InitialDirectory = currentPath.Trim();
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private void CommitRootEdits()
    {
        RootsGrid.CommitEdit(DataGridEditingUnit.Cell, exitEditingMode: true);
        RootsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
    }

    public sealed class RootDraft : INotifyPropertyChanged
    {
        private readonly Guid id;
        private string outputPath;
        private string archivePath;

        internal RootDraft(ImageRoot root) => (id, Name, outputPath, archivePath, Enabled) =
            (root.Id, root.Name, root.OutputPath, root.ArchivePath, root.Enabled);

        public string Name { get; set; }
        public string OutputPath
        {
            get => outputPath;
            set
            {
                outputPath = value;
                PropertyChanged?.Invoke(this, new(nameof(OutputPath)));
                if (string.IsNullOrWhiteSpace(ArchivePath))
                    ArchivePath = SuggestArchivePath(value);
            }
        }

        public string ArchivePath
        {
            get => archivePath;
            set
            {
                if (archivePath == value)
                    return;
                archivePath = value;
                PropertyChanged?.Invoke(this, new(nameof(ArchivePath)));
            }
        }

        public bool Enabled { get; set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal ImageRoot ToSettings() => new(id, Name, OutputPath,
            string.IsNullOrWhiteSpace(ArchivePath) ? SuggestArchivePath(OutputPath) : ArchivePath, Enabled);

        private static string SuggestArchivePath(string outputPath)
        {
            if (!Path.IsPathFullyQualified(outputPath.Trim()))
                return "";

            try
            {
                string output = WorkspacePaths.Normalize(outputPath);
                return Path.GetDirectoryName(output) is null ? "" : output + "_archive";
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return "";
            }
        }
    }
}
