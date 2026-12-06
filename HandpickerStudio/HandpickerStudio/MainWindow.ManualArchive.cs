using System.IO;

namespace HandpickerStudio;

public partial class MainWindow
{
    private bool manualArchiveRunning;

    private bool CanStartProjectFileOperation => viewModel.CanSave && !viewModel.IsLoading && !operationRunning &&
        !manualArchiveRunning && commentArchivePreparation is null;

    private async Task RunManualArchiveAsync(Project project, HashSet<string>? selection = null, FolderLocation? folder = null)
    {
        if (!CanStartProjectFileOperation)
            return;

        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var cache = viewModel.GalleryCache;
        string title = UiText.Get(folder is null ? "ArchiveImages" : "FolderArchiveTitle");
        string scope = folder?.FullPath ?? UiText.Format("ManualArchiveCheckpointScope", project.Name, selection!.Count);
        if (selection is { Count: 1 })
            scope += Environment.NewLine + selection.Single();

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        manualArchiveRunning = true;
        bool progressActive = false;
        try
        {
            var ruleSets = viewModel.LoadArchiveRuleSets().Document.Sets.Where(set => set.Rules.Any(rule => rule.Enabled))
                .OrderBy(set => set.Name, ArchiveRuleSetsStore.NameComparer).ToArray();
            var labels = viewModel.ArchiveLabelsInProject.Select(item => item.Name).ToArray();
            var dialog = new ManualArchiveWindow(title, scope, viewModel.GetManualArchiveOptions(project.Id), labels,
                ruleSets, operation.Token, Prepare) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Plan is not { } plan || !ReferenceEquals(viewModel.SelectedProject, project))
                return;
            operation.Token.ThrowIfCancellationRequested();
            if (dialog.RuleSet is { } rules &&
                (viewModel.LoadArchiveRuleSets().Document.Find(rules.Id) is not { } current || !SameRuleSet(rules.Rules, current.Rules)))
                throw new IOException(UiText.Get("ArchiveRulesChangedBeforeRun"));

            viewModel.RememberManualArchiveOptions(dialog.Options);
            var cleanup = BeginCacheCleanup();
            string label = dialog.Label;
            string status = UiText.Get("CommentArchiveRescanning");
            bool confirmingCopy = false;
            progressActive = true;
            SetCommentArchiveProgress(status);
            var report = ArchiveProgress.CreateReporter(update =>
            {
                if (!progressActive || confirmingCopy)
                    return;
                status = update.Stage switch
                {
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
            await RunOperation(title, () => ArchiveHistory.Run(WorkspacePaths.ArchiveHistoryPath, projects, project, holds,
                selection, false, confirmCopy, cleanup, plan: plan, label: label, reportProgress: report, token: operation.Token),
                reload: false, cleanup: cleanup, workFinished: FinishProgress, cacheCleanupStarted: () =>
                {
                    progressActive = false;
                    SetCommentArchiveProgress(UiText.Get("CommentArchiveCleaningCache"));
                });
            await RefreshAfterFolderOperationAsync(project.Id);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (IsOperationError(error))
        {
            if (IsLoaded)
                ShowReport(title, error.Message);
        }
        finally
        {
            manualArchiveRunning = false;
            FinishProgress();
            RefreshCommentArchiveButtons();
        }

        Task<CommentArchivePlan> Prepare(ArchiveRuleSet? rules, CancellationToken token, Action<ArchiveProgress> report) =>
            Task.Run(() => ArchiveHistory.PlanManualArchive(projects, project, holds, selection,
                folder is null ? null : FolderOperations.Capture(folder, token), rules, token, cache, report), token);

        void FinishProgress()
        {
            progressActive = false;
            SetCommentArchiveProgress(null);
        }
    }
}
