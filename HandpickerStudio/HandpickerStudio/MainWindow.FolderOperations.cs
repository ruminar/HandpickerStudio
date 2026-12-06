using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class MainWindow
{
    private bool CanStartFolderOperation => viewModel.CanSave && !viewModel.IsLoading && !operationRunning &&
        commentArchivePreparation is null;

    private async void PrepareFolderMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FolderTreeNode { Location: { } folder } node, ContextMenu: { } menu })
        {
            e.Handled = true;
            return;
        }

        bool ready = CanStartFolderOperation && node.Status.Length == 0;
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
        if (!CanStartFolderOperation || viewModel.SelectedProject is not { } project ||
            sender is not MenuItem { DataContext: FolderTreeNode { Location: { FromArchive: false } folder } } ||
            project.Id != folder.ProjectId || !project.Roots.Contains(folder.Root))
            return;

        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var cleanup = BeginCacheCleanup();
        var token = windowLifetime.Token;
        string title = UiText.Get("FolderArchiveTitle");
        string status = UiText.Get("CommentArchiveScanning");
        bool executed = false;
        bool running = true;
        bool confirmingCopy = false;
        var progress = ArchiveProgress.CreateReporter(update =>
        {
            if (!running || confirmingCopy)
                return;
            status = update.Stage switch
            {
                ArchiveProgressStage.Rescanning => UiText.Get("CommentArchiveRescanning"),
                ArchiveProgressStage.Moving => UiText.Format("CommentArchiveMoving", update.Processed, update.Total, update.Moved),
                ArchiveProgressStage.CleaningFolders => UiText.Get("CommentArchiveCleaningFolders"),
                _ => status
            };
            SetCommentArchiveProgress(status);
        });
        var confirmCopy = ConfirmCopyOnce(this, waiting =>
        {
            confirmingCopy = waiting;
            SetCommentArchiveProgress(waiting ? UiText.Get("CommentArchiveWaitingForCopy") : status);
        });
        var labels = viewModel.ArchiveLabelsInProject.Select(item => item.Name).ToArray();

        SetCommentArchiveProgress(status);
        try
        {
            await RunOperation(title, () =>
            {
                var plan = ArchiveHistory.PlanByFolder(projects, project, holds, FolderOperations.Capture(folder, token), token);
                if (plan.Candidates.Length == 0)
                    return AddWarnings(UiText.Get("NoEligibleArchiveImages"), plan.Warnings);

                string summary = UiText.Format("FolderArchiveConfirmation", plan.Candidates.Length, plan.CheckpointCount);
                int unmatched = plan.Candidates.Count(candidate => candidate.Image.HasNoCheckpointMatch);
                if (unmatched > 0)
                    summary += Environment.NewLine + UiText.Format("FolderArchiveUnmatched", unmatched);
                string message = AddWarnings(folder.FullPath + Environment.NewLine + Environment.NewLine + summary, plan.Warnings);
                var input = new ArchiveLabelInput(labels, message, message, hasOutput: true, allowDefaultSource: false);
                if (!Dispatcher.Invoke(() => ShowReport(this, title, message, UiText.Get("RunArchive"), input)))
                    return null;

                executed = true;
                return ArchiveHistory.Run(WorkspacePaths.ArchiveHistoryPath, projects, project, holds, null, false,
                    confirmCopy, cleanup, plan: plan, label: input.Label, reportProgress: progress, token: token);
            }, reload: false, cleanup: cleanup, workFinished: FinishProgress, cacheCleanupStarted: () =>
            {
                if (executed)
                {
                    running = false;
                    SetCommentArchiveProgress(UiText.Get("CommentArchiveCleaningCache"));
                }
            });
        }
        finally { FinishProgress(); }

        if (executed)
            await RefreshAfterFolderOperationAsync(project.Id);

        void FinishProgress()
        {
            running = false;
            SetCommentArchiveProgress(null);
        }

        static string AddWarnings(string message, string[] warnings) => warnings.Length == 0 ? message :
            message + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, warnings);
    }

    private async void RenameFolder(object sender, RoutedEventArgs e) => await RunFolderMutationAsync(sender, rename: true);
    private async void RecycleFolder(object sender, RoutedEventArgs e) => await RunFolderMutationAsync(sender, rename: false);

    private async Task RunFolderMutationAsync(object sender, bool rename)
    {
        if (!CanStartFolderOperation || viewModel.SelectedProject is not { } project ||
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
