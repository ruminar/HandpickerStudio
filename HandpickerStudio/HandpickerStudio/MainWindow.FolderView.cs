using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class MainWindow
{
    private FolderRootPair[] folderPairs = [];
    private Guid? folderTreesProjectId;
    private FolderTreeNode? selectedFolderNode;
    private CancellationTokenSource? folderTreesLoad;
    private bool refreshingFolderTree;

    private sealed class FolderRootPair(Guid projectId, ImageRoot root)
    {
        internal ImageRoot Root => root;
        public string Name => root.Name;
        public FolderTreeNode[] Output { get; } = [new(new(projectId, root, false, root.OutputPath))];
        public FolderTreeNode[] Archive { get; } = [new(new(projectId, root, true, ArchiveDirectory.GetPath(projectId, root)))];
    }

    private sealed class FolderTreeNode : INotifyPropertyChanged
    {
        private bool selected;
        private string status;

        internal FolderTreeNode(FolderLocation? location)
        {
            Location = location;
            status = location is { Root.Enabled: false } ? UiText.Get("DisabledConnectionUnchecked") : "";
            if (location is { Root.Enabled: true })
                Children.Add(new(null));
        }

        internal FolderLocation? Location { get; }
        internal int ReadVersion { get; set; }
        public string Name => Location?.Name ?? UiText.Get("Checking");
        public string FullPath => Location?.FullPath ?? "";
        public bool IsAvailable => Location?.Root.Enabled == true;
        public ObservableCollection<FolderTreeNode> Children { get; } = [];
        public bool IsExpanded { get; set; }
        public string Status
        {
            get => status;
            set { status = value; Changed(); }
        }
        public bool IsSelected
        {
            get => selected;
            set
            {
                if (selected == value)
                    return;
                selected = value;
                Changed();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    }

    private void RefreshFolderRoots()
    {
        var project = viewModel.SelectedProject;
        if (folderTreesProjectId == project?.Id &&
            folderPairs.Select(pair => pair.Root).SequenceEqual(project?.Roots ?? []))
            return;

        folderTreesLoad?.Cancel();
        folderTreesLoad?.Dispose();
        folderTreesLoad = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var existing = folderTreesProjectId == project?.Id ? folderPairs : [];
        folderTreesProjectId = project?.Id;
        folderPairs = project?.Roots.Select(root => existing.FirstOrDefault(pair => pair.Root == root) ?? new(project.Id, root)).ToArray() ?? [];
        SynchronizeFolderSelection();
        FolderRootPairs.ItemsSource = folderPairs;
    }

    private async void ExpandFolderNode(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: FolderTreeNode node })
            await LoadFolderChildrenAsync(node);
    }

    private async Task LoadFolderChildrenAsync(FolderTreeNode node)
    {
        if (node.Location is not { Root.Enabled: true } folder || folderTreesProjectId != folder.ProjectId ||
            viewModel.SelectedProject?.Roots.Contains(folder.Root) != true || folderTreesLoad is null)
            return;

        var token = folderTreesLoad.Token;
        int version = ++node.ReadVersion;
        FolderLocation[] children = [];
        string status = "";
        try
        {
            children = await Task.Run(() => FolderBrowser.ReadChildren(folder, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) when (IsOperationError(error)) { status = error.Message; }
        if (token.IsCancellationRequested || node.ReadVersion != version)
            return;

        node.Status = status;
        var previous = node.Children.Where(child => child.Location is not null)
            .ToDictionary(child => child.FullPath, StringComparer.OrdinalIgnoreCase);
        var current = children.Select(child => previous.GetValueOrDefault(child.FullPath) ?? new(child)).ToArray();
        refreshingFolderTree = true;
        try
        {
            for (int index = node.Children.Count - 1; index >= 0; index--)
                if (!current.Contains(node.Children[index]))
                    node.Children.RemoveAt(index);
            for (int index = 0; index < current.Length; index++)
            {
                var child = current[index];
                int existing = node.Children.IndexOf(child);
                if (existing < 0)
                    node.Children.Insert(index, child);
                else if (existing != index)
                    node.Children.Move(existing, index);
            }
        }
        finally { refreshingFolderTree = false; }
    }

    private async void SelectFolderNode(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (refreshingFolderTree || operationRunning || e.NewValue is not FolderTreeNode { Location: { Root.Enabled: true } folder } node)
            return;
        if (selectedFolderNode != node && selectedFolderNode is { } previous)
            previous.IsSelected = false;
        selectedFolderNode = node;
        await viewModel.SelectFolderAsync(folder);
    }

    private void SynchronizeFolderSelection()
    {
        if (selectedFolderNode is not { } node || node.Location == viewModel.SelectedFolder)
            return;
        node.IsSelected = false;
        selectedFolderNode = null;
    }

    private async void ToggleFolderSubfolders(object sender, RoutedEventArgs e) =>
        await viewModel.ChangeIncludeSubfoldersAsync(((CheckBox)sender).IsChecked == true);

    private async void ReloadFolderNode(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: FolderTreeNode { Location: { Root.Enabled: true } folder } node })
        {
            await RefreshExpandedFoldersAsync(node);
            if (viewModel.SelectedFolder is { } selected && selected.ProjectId == folder.ProjectId &&
                selected.Root.Id == folder.Root.Id && selected.FromArchive == folder.FromArchive &&
                WorkspacePaths.Within(selected.FullPath, folder.FullPath))
                await viewModel.ReloadFolderAsync();
        }
    }

    private async Task RefreshExpandedFoldersAsync(FolderTreeNode node)
    {
        await LoadFolderChildrenAsync(node);
        foreach (var child in node.Children.Where(child => child.IsExpanded || child == selectedFolderNode).ToArray())
            await RefreshExpandedFoldersAsync(child);
    }

    private async Task ReloadFolderViewAsync()
    {
        var pairs = folderPairs;
        foreach (var node in pairs.SelectMany(pair => pair.Output.Concat(pair.Archive)))
            await RefreshExpandedFoldersAsync(node);
        if (ReferenceEquals(pairs, folderPairs))
            await viewModel.ReloadFolderAsync();
    }

    private async void OpenFolderInExplorer(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: FolderTreeNode { Location: { Root.Enabled: true } folder } })
            return;
        try
        {
            await Task.Run(() => FolderBrowser.RequireDirectory(folder, windowLifetime.Token), windowLifetime.Token);
            if (viewModel.SelectedProject?.Id == folder.ProjectId && viewModel.SelectedProject.Roots.Contains(folder.Root))
            {
                using var explorer = Process.Start(new ProcessStartInfo(folder.FullPath) { UseShellExecute = true });
            }
        }
        catch (OperationCanceledException) when (windowLifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsOperationError(error) || error is Win32Exception)
        {
            ShowReport(UiText.Get("FolderViewOpenFolder"), error.Message);
        }
    }
}
