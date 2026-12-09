using System.IO;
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
                case "FolderRestoreLabelCommand":
                    item.Visibility = IsArchiveLabelFolder(folder) ? Visibility.Visible : Visibility.Collapsed;
                    item.IsEnabled = ready;
                    break;
                case "FolderPasteFilesCommand":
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

    private bool IsArchiveLabelFolder(FolderLocation folder) => folder.FromArchive && !folder.IsRoot &&
        viewModel.SelectedProject is { } project && project.Id == folder.ProjectId &&
        project.Roots.Contains(folder.Root) &&
        string.Equals(Path.GetDirectoryName(folder.FullPath), folder.RootPath, StringComparison.OrdinalIgnoreCase);

    private async void RestoreFolderArchiveLabel(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: FolderTreeNode { Location: { } folder } } && IsArchiveLabelFolder(folder))
            await RestoreArchiveLabelAsync(folder.Name, folder: folder);
    }

    private async void RenameFolder(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: FolderTreeNode node })
            await RunFolderMutationAsync(node, rename: true);
    }

    private async void RecycleFolder(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: FolderTreeNode node })
            await RunFolderMutationAsync(node, rename: false);
    }

    private async Task RunFolderMutationAsync(FolderTreeNode node, bool rename)
    {
        if (!CanStartProjectFileOperation || viewModel.SelectedProject is not { } project ||
            node is not { Status.Length: 0, Location: { } folder } ||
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
            await RefreshProjectViewsAsync(project.Id, node, renamed);
    }
}
