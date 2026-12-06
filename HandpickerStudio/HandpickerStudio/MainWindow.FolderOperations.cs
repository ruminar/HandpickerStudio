using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class MainWindow
{
    private async void PrepareFolderMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FolderTreeNode { Location: { } folder } node, ContextMenu: { } menu })
        {
            e.Handled = true;
            return;
        }

        bool ready = CanStartProjectFileOperation && node.Status.Length == 0;
        bool editable = ready && !FolderOperations.IsProtected(folder) &&
            FolderOperations.FindProtectedReference(folder, viewModel.Projects, CancellationToken.None, physical: false) is null;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Name)
            {
                case "FolderArchiveCommand":
                    item.Visibility = folder.FromArchive ? Visibility.Collapsed : Visibility.Visible;
                    item.IsEnabled = ready;
                    break;
                case "FolderRenameCommand":
                case "FolderRecycleCommand":
                    item.IsEnabled = editable;
                    break;
            }
        }
        if (!operationRunning && viewModel.SelectedFolder != folder)
            await ShowFolderNodeAsync(node, folder);
    }

    private async void ArchiveFolder(object sender, RoutedEventArgs e)
    {
        if (!CanStartProjectFileOperation || viewModel.SelectedProject is not { } project ||
            sender is not MenuItem { DataContext: FolderTreeNode { Location: { FromArchive: false } folder } } ||
            project.Id != folder.ProjectId || !project.Roots.Contains(folder.Root))
            return;

        await RunManualArchiveAsync(project, folder: folder);
    }

    private async void RenameFolder(object sender, RoutedEventArgs e) => await RunFolderMutationAsync(sender, rename: true);
    private async void RecycleFolder(object sender, RoutedEventArgs e) => await RunFolderMutationAsync(sender, rename: false);

    private async Task RunFolderMutationAsync(object sender, bool rename)
    {
        if (!CanStartProjectFileOperation || viewModel.SelectedProject is not { } project ||
            sender is not MenuItem { DataContext: FolderTreeNode { Location: { } folder } node } ||
            project.Id != folder.ProjectId || !project.Roots.Contains(folder.Root) || FolderOperations.IsProtected(folder))
            return;

        var projects = viewModel.Projects;
        var token = windowLifetime.Token;
        var cleanup = BeginCacheCleanup();
        string title = UiText.Get(rename ? "FolderRename" : "FolderRecycle");
        bool executed = false;
        FolderLocation? renamed = null;
        await RunOperation(title, () =>
        {
            var target = FolderOperations.Capture(folder, token);
            if (FolderOperations.FindProtectedReference(folder, projects, token, physical: true) is { } shared)
                throw new System.IO.IOException(UiText.Format("FolderOperationShared", shared, folder.FullPath));

            if (rename)
            {
                string detail = folder.FullPath + Environment.NewLine + Environment.NewLine +
                    UiText.Get(folder.FromArchive ? "FolderRenameArchiveNotice" : "FolderRenameOutputNotice");
                string? name = Dispatcher.Invoke(() => PromptName(title, UiText.Get("FolderNewName"), folder.Name, title, detail));
                if (name is null || name == folder.Name)
                    return null;
                executed = true;
                renamed = FolderOperations.Rename(target, name, projects, cleanup, token);
            }
            else
            {
                string message = folder.FullPath + Environment.NewLine + Environment.NewLine + UiText.Get("FolderRecycleConfirmation");
                if (!Dispatcher.Invoke(() => ShowReport(this, title, message, UiText.Get("MoveToRecycleBin"))))
                    return null;
                executed = true;
                FolderOperations.Recycle(target, projects, cleanup, token);
            }
            return null;
        }, shell: !rename, reload: false, cleanup: cleanup);

        if (executed)
            await RefreshAfterFolderOperationAsync(project.Id, node, renamed);
    }

    private async Task RefreshAfterFolderOperationAsync(Guid projectId, FolderTreeNode? original = null, FolderLocation? renamed = null)
    {
        if (viewModel.SelectedProject?.Id != projectId)
            return;
        await viewModel.ReloadAsync(keepGallery: true);
        if (viewModel.SelectedProject?.Id != projectId)
            return;

        var pairs = folderPairs;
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
}
