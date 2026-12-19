using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace HandpickerStudio;

public partial class MainWindow
{
    private FolderRootPair[] folderPairs = [];
    private Guid? folderTreesProjectId;
    private FolderTreeNode? selectedFolderNode;
    private CancellationTokenSource? folderTreesLoad;
    private bool refreshingFolderTree;

    private sealed class FolderRootPair(Guid projectId, ImageRoot root) : INotifyPropertyChanged
    {
        internal const double DividerHeight = 7;
        internal const double ExpandedTreeMinimum = 44;
        private const double CollapsedTreeHeight = 24;

        internal ImageRoot Root => root;
        internal double HeightWeight { get; set; } = 1;
        internal double OutputWeight { get; set; } = 0.5;
        public string Name => root.Name;
        public FolderTreeNode[] Output { get; } = [new(new(projectId, root, false, root.OutputPath))];
        public FolderTreeNode[] Archive { get; } = [new(new(projectId, root, true, root.ArchivePath))];
        private bool OutputOpen => IsOpen(Output[0]);
        private bool ArchiveOpen => IsOpen(Archive[0]);
        internal bool HasOpenTree => OutputOpen || ArchiveOpen;
        public bool HasInnerDivider => OutputOpen && ArchiveOpen;
        public double HeadingHeight => 26;
        public double ResizeGripHeight => DividerHeight;
        public double OutputHeight { get; private set; } = CollapsedTreeHeight;
        public double ArchiveHeight { get; private set; } = CollapsedTreeHeight;
        internal double MinimumHeight => HeadingHeight + TreeMinimum(Output[0]) + TreeMinimum(Archive[0]) +
            (HasInnerDivider ? DividerHeight : 0);
        internal double ExtraHeight { get; private set; }
        public bool HasNext => Next is not null;
        internal FolderRootPair? Next { get; private set; }

        internal void Arrange(double extra, FolderRootPair? next)
        {
            Next = next;
            ExtraHeight = extra;
            double outputExtra = OutputOpen ? (ArchiveOpen ? extra * OutputWeight : extra) : 0;
            OutputHeight = TreeMinimum(Output[0]) + outputExtra;
            ArchiveHeight = TreeMinimum(Archive[0]) + (ArchiveOpen ? extra - outputExtra : 0);
            PropertyChanged?.Invoke(this, new(null));
        }

        private static bool IsOpen(FolderTreeNode node) => node.IsExpanded && node.Children.Count != 0;
        private static double TreeMinimum(FolderTreeNode node) =>
            IsOpen(node) || node.Status.Length != 0 ? ExpandedTreeMinimum : CollapsedTreeHeight;
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class FolderTreeNode : INotifyPropertyChanged
    {
        private bool selected;
        private string status = "";

        internal FolderTreeNode(FolderLocation? location, FolderTreeNode? parent = null)
        {
            Location = location;
            Parent = parent;
            if (location is not null)
                Children.Add(new(null));
        }

        internal FolderLocation? Location { get; }
        internal FolderTreeNode? Parent { get; }
        internal bool IsTreeRoot => Parent is null && Location is not null;
        internal int ReadVersion { get; set; }
        public string Name => Location?.Name ?? UiText.Get("Checking");
        public string FullPath => Location?.FullPath ?? "";
        public string ToolTipText => status.Length == 0 ? FullPath : FullPath + Environment.NewLine + status;
        public bool IsAvailable => Location is not null;
        public ObservableCollection<FolderTreeNode> Children { get; } = [];
        public bool IsExpanded { get; set; }
        public string Status
        {
            get => status;
            set { status = value; Changed(); Changed(nameof(ToolTipText)); }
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

        internal bool IsDescendantOf(FolderTreeNode node)
        {
            for (var parent = Parent; parent is not null; parent = parent.Parent)
                if (parent == node)
                    return true;
            return false;
        }

        internal bool HasExpandedAncestors()
        {
            for (var parent = Parent; parent is not null; parent = parent.Parent)
                if (!parent.IsExpanded)
                    return false;
            return true;
        }
    }

    private void RefreshFolderRoots()
    {
        var project = viewModel.SelectedProject;
        var enabledRoots = project?.Roots.Where(root => root.Enabled).ToArray() ?? [];
        if (folderTreesProjectId == project?.Id &&
            folderPairs.Select(pair => pair.Root).SequenceEqual(enabledRoots))
            return;

        folderTreesLoad?.Cancel();
        folderTreesLoad?.Dispose();
        folderTreesLoad = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var existing = folderTreesProjectId == project?.Id ? folderPairs : [];
        folderTreesProjectId = project?.Id;
        folderPairs = project is null ? [] :
            enabledRoots.Select(root => existing.FirstOrDefault(pair => pair.Root == root) ?? new(project.Id, root)).ToArray();
        SynchronizeFolderSelection();
        FolderRootPairs.ItemsSource = folderPairs;
        ArrangeFolderRootPairs();
    }

    private void FolderPairsViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && e.ViewportHeightChange != 0)
            ArrangeFolderRootPairs();
    }

    private void ArrangeFolderRootPairs()
    {
        if (folderPairs.Length == 0)
            return;

        var open = folderPairs.Where(pair => pair.HasOpenTree).ToArray();
        double dividers = Math.Max(0, open.Length - 1) * FolderRootPair.DividerHeight;
        double extra = Math.Max(0, FolderPairsScroll.ViewportHeight - dividers - folderPairs.Sum(pair => pair.MinimumHeight));
        double totalWeight = open.Sum(pair => pair.HeightWeight);
        FolderRootPair? next = null;
        for (int index = folderPairs.Length - 1; index >= 0; index--)
        {
            var pair = folderPairs[index];
            if (pair.HasOpenTree)
            {
                pair.Arrange(totalWeight > 0 ? extra * (pair.HeightWeight / totalWeight) : extra / open.Length, next);
                next = pair;
            }
            else
                pair.Arrange(0, null);
        }
    }

    private void ResizeFolderRootPairs(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { DataContext: FolderRootPair { Next: { } next } pair } || !folderPairs.Contains(pair))
            return;

        double change = Math.Clamp(e.VerticalChange, -pair.ExtraHeight, next.ExtraHeight);
        if (change == 0)
            return;

        var open = folderPairs.Where(item => item.HasOpenTree).ToArray();
        if (open.All(item => item.HeightWeight == 0))
            foreach (var item in open)
                item.HeightWeight = 1;

        double weight = pair.HeightWeight + next.HeightWeight;
        double extra = pair.ExtraHeight + next.ExtraHeight;
        pair.HeightWeight = weight * Math.Clamp((pair.ExtraHeight + change) / extra, 0, 1);
        next.HeightWeight = weight - pair.HeightWeight;
        ArrangeFolderRootPairs();
    }

    private void ResizeFolderTrees(object sender, DragDeltaEventArgs e) =>
        ResizeFolderTrees((Thumb)sender, e.VerticalChange);

    private void ResizeFolderTreesWithKeyboard(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down))
            return;

        ResizeFolderTrees((Thumb)sender, e.Key == Key.Up ? -10 : 10);
        e.Handled = true;
    }

    private void ResizeFolderTrees(Thumb grip, double change)
    {
        if (grip.DataContext is not FolderRootPair { HasInnerDivider: true, ExtraHeight: > 0 } pair)
            return;

        pair.OutputWeight = Math.Clamp(pair.OutputWeight + change / pair.ExtraHeight, 0, 1);
        ArrangeFolderRootPairs();
    }

    private async void ExpandFolderNode(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { DataContext: FolderTreeNode node })
            return;

        UpdateTreeExpansion(node, true);
        if (selectedFolderNode is { } selected && selected.IsDescendantOf(node) && selected.HasExpandedAncestors())
            selected.IsSelected = true;
        await LoadFolderChildrenAsync(node);
    }

    private void CollapseFolderNode(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { DataContext: FolderTreeNode node } item)
            return;

        UpdateTreeExpansion(node, false);
        if (item.IsSelected && selectedFolderNode?.IsDescendantOf(node) == true)
            item.SetCurrentValue(TreeViewItem.IsSelectedProperty, false);
    }

    private void UpdateTreeExpansion(FolderTreeNode node, bool expanded)
    {
        node.IsExpanded = expanded;
        if (node.IsTreeRoot)
            ArrangeFolderRootPairs();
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
        if (node.Children.Count == children.Length &&
            node.Children.Select(child => child.Location).SequenceEqual(children))
        {
            if (node.IsTreeRoot)
                ArrangeFolderRootPairs();
            return;
        }

        var previous = node.Children.Where(child => child.Location is not null)
            .ToDictionary(child => child.FullPath, StringComparer.OrdinalIgnoreCase);
        var current = children.Select(child => previous.GetValueOrDefault(child.FullPath) is { } existing &&
            existing.FullPath == child.FullPath ? existing : new(child, node)).ToArray();
        var retained = current.ToHashSet();
        refreshingFolderTree = true;
        try
        {
            for (int index = node.Children.Count - 1; index >= 0; index--)
                if (!retained.Contains(node.Children[index]))
                    node.Children.RemoveAt(index);
            for (int index = 0; index < current.Length; index++)
            {
                var child = current[index];
                if (index < node.Children.Count && node.Children[index] == child)
                    continue;
                int existing = previous.GetValueOrDefault(child.FullPath) == child ? node.Children.IndexOf(child) : -1;
                if (existing < 0)
                    node.Children.Insert(index, child);
                else if (existing != index)
                    node.Children.Move(existing, index);
            }
        }
        finally { refreshingFolderTree = false; }
        if (node.IsTreeRoot)
            ArrangeFolderRootPairs();
    }

    private async void SelectFolderNode(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (refreshingFolderTree || operationRunning || e.NewValue is not FolderTreeNode { Location: { Root.Enabled: true } folder } node)
            return;

        // WPF selects the collapsed ancestor before raising Collapsed. Keep the explicitly chosen folder.
        if (sender is TreeView tree && e.OldValue is FolderTreeNode old && old == selectedFolderNode &&
            old.IsDescendantOf(node) && FindFolderTreeItem(tree, node) is { IsExpanded: false })
            return;
        if (selectedFolderNode == node && viewModel.SelectedFolder == folder)
            return;
        await ShowFolderNodeAsync(node, folder);
    }

    private Task ShowFolderNodeAsync(FolderTreeNode node, FolderLocation folder)
    {
        if (selectedFolderNode != node && selectedFolderNode is { } previous)
            previous.IsSelected = false;
        selectedFolderNode = node;
        var show = viewModel.SelectFolderAsync(folder);
        node.IsSelected = true;
        return show;
    }

    private static TreeViewItem? FindFolderTreeItem(ItemsControl tree, FolderTreeNode node)
    {
        var parent = node.Parent is { } folder ? FindFolderTreeItem(tree, folder) : tree;
        return parent?.ItemContainerGenerator.ContainerFromItem(node) as TreeViewItem;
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
                await ReloadVisibleFolderAsync();
        }
    }

    private async Task RefreshExpandedFoldersAsync(FolderTreeNode node)
    {
        await LoadFolderChildrenAsync(node);
        foreach (var child in node.Children.Where(child => child.IsExpanded || child == selectedFolderNode).ToArray())
            await RefreshExpandedFoldersAsync(child);
    }

    private async Task RefreshProjectViewsAsync(Guid? projectId, FolderTreeNode? original = null, FolderLocation? renamed = null)
    {
        if (viewModel.SelectedProject?.Id != projectId)
            return;
        var pairs = folderPairs;
        await viewModel.ReloadAsync(keepGallery: true, prepareArchive: !viewModel.IsShowingFolder, refreshFolderSeparately: true);
        if (viewModel.SelectedProject?.Id != projectId || !ReferenceEquals(pairs, folderPairs))
            return;

        foreach (var node in pairs.SelectMany(pair => pair.Output.Concat(pair.Archive)))
            await RefreshExpandedFoldersAsync(node);
        if (!ReferenceEquals(pairs, folderPairs))
            return;

        if (renamed is not null && selectedFolderNode == original && original?.Parent is { } parent &&
            parent.Children.FirstOrDefault(child => child.Location == renamed) is { } replacement)
            await ShowFolderNodeAsync(replacement, renamed);
        else
            await ReloadVisibleFolderAsync();
    }

    private Task ReloadVisibleFolderAsync()
    {
        if (selectedFolderNode is { } selected && !IsAttachedFolderNode(selected) &&
            FindAttachedAncestor(selected) is { Location: { } parent } survivor)
            return ShowFolderNodeAsync(survivor, parent);
        return viewModel.ReloadFolderAsync();
    }

    private bool IsAttachedFolderNode(FolderTreeNode node) => node.Parent is { } parent
        ? parent.Children.Contains(node) && IsAttachedFolderNode(parent)
        : folderPairs.Any(pair => pair.Output[0] == node || pair.Archive[0] == node);

    private FolderTreeNode? FindAttachedAncestor(FolderTreeNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            if (IsAttachedFolderNode(parent))
                return parent;
        return null;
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
