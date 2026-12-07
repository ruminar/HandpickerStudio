using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class MainWindow
{
    private async void ArchiveSelectedCheckpoints(object sender, RoutedEventArgs e) => await RunSelectedArchiveAsync(restore: false);

    private async void RestoreSelectedCheckpoints(object sender, RoutedEventArgs e) => await RunSelectedArchiveAsync(restore: true);

    private async void ArchiveUnassigned(object sender, RoutedEventArgs e)
    {
        if (viewModel.SelectedProject is { } project)
            await RunManualArchiveAsync(project, unassignedOnly: true);
    }

    private bool CanRunUnassignedArchive => viewModel.SelectedProject is not null && CanStartProjectFileOperation;

    private ArchiveRestoreStatus BeginRestoreProgress(bool returnToDefault = false)
    {
        var progress = new ArchiveRestoreStatus(message => SetCommentArchiveProgress(message), returnToDefault);
        progress.Start();
        return progress;
    }

    private void PrepareUnassignedArchiveMenu(object sender, ContextMenuEventArgs e)
    {
        if (!CanRunUnassignedArchive)
            e.Handled = true;
    }

    private async void RestoreUnassigned(object sender, RoutedEventArgs e)
    {
        if (!CanRunUnassignedArchive || viewModel.SelectedProject is not { } project)
            return;

        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        ArchivePreference preference;
        try { preference = viewModel.GetArchivePreference(project.Id); }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(UiText.Get("CouldNotSaveArchiveSettings"), error.Message);
            return;
        }
        var cleanup = BeginCacheCleanup();
        var progress = BeginRestoreProgress();
        var confirmCopy = ConfirmCopyOnce(this, progress.ShowCopyConfirmation);
        string history = WorkspacePaths.ArchiveHistoryPath;
        string title = UiText.Get("UndoArchive") + " – " + UiText.Get("Unassigned2");
        var token = windowLifetime.Token;
        bool executed = false;

        try
        {
            await RunOperation(title, () =>
            {
                var restorePlan = ArchiveHistory.PlanUnassignedRestore(project, token, progress.Report, projects);
                if (restorePlan.Candidates.Length == 0)
                    return WithWarnings(UiText.Get("NoUnassignedRestoreImages"), restorePlan.Warnings);
                if (!Confirm(restorePlan))
                    return null;
                if (preference.Automatic)
                    Dispatcher.Invoke(() => viewModel.SaveArchivePreference(preference, preference with { Automatic = false }));
                executed = true;
                return ArchiveHistory.Run(history, projects, project, holds, null, true, confirmCopy, cleanup,
                    restorePlan: restorePlan, reportProgress: progress.Report);
            }, cleanup: cleanup, workFinished: progress.Finish, cacheCleanupStarted: () =>
            {
                if (executed)
                    progress.ShowCacheCleanup();
            }, refreshViews: async () =>
            {
                if (executed)
                {
                    progress.ShowReload();
                    await RefreshProjectViewsAsync(project.Id);
                }
            });
        }
        finally { progress.Finish(); }

        bool Confirm(ArchiveHistory.ArchiveRestorePlan plan)
        {
            string text = UiText.Format("UnassignedRestoreConfirmation", project.Name, plan.Candidates.Length) + Environment.NewLine +
                string.Join(Environment.NewLine, plan.Candidates.Select(candidate => candidate.Root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase));
            if (preference.Automatic)
                text += Environment.NewLine + Environment.NewLine + UiText.Get("RestoreTurnsOffAutomaticArchive");
            return Dispatcher.Invoke(() => progress.Confirm(() =>
                ShowReport(this, title, WithWarnings(text, plan.Warnings), UiText.Get("RestoreArchivedImages"))));
        }

        static string WithWarnings(string message, string[] warnings) => warnings.Length == 0 ? message :
            message + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, warnings);
    }

    private Task RunSelectedArchiveAsync(bool restore)
    {
        if (viewModel.SelectedProject is not { } project)
            return Task.CompletedTask;
        var selection = SelectedCheckpoints().Select(item => item.RelativePath).ToHashSet(StringComparer.Ordinal);
        if (selection.Count == 0)
            return Task.CompletedTask;
        return restore ? RestoreSelectedArchiveAsync(project, selection) : RunManualArchiveAsync(project, selection);
    }

    private async Task RestoreSelectedArchiveAsync(Project project, HashSet<string> selection)
    {
        if (operationRunning || viewModel.IsLoading || !viewModel.CanSave)
            return;
        try
        {
            if (!ConfirmArchive(this, viewModel, project, restore: true))
                return;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(UiText.Get("CouldNotSaveArchiveSettings"), error.Message);
            return;
        }
        var cleanup = BeginCacheCleanup();
        var progress = BeginRestoreProgress();
        try
        {
            await RunOperation(UiText.Get("UndoArchive"),
                CreateArchiveOperation(this, viewModel, project, selection, restore: true, cleanup,
                    reportProgress: progress.Report, copyConfirmation: progress.ShowCopyConfirmation),
                cleanup: cleanup, workFinished: progress.Finish, cacheCleanupStarted: progress.ShowCacheCleanup, refreshViews: () =>
                {
                    progress.ShowReload();
                    return RefreshProjectViewsAsync(project.Id);
                });
        }
        finally { progress.Finish(); }
    }

    private async Task RunStartupArchiveAsync(Project project)
    {
        if (operationRunning || commentArchivePreparation is not null || viewModel.IsLoading || !viewModel.CanSave)
            return;

        string title = UiText.Get("ArchiveImagesAutomaticallyAtAppStartup");
        ProjectArchiveRules rules;
        try
        {
            var snapshot = viewModel.LoadArchiveRuleSets();
            var document = snapshot.Document;
            var preference = document.ForProject(project.Id);
            if (snapshot.Bytes is null)
                viewModel.SaveArchiveRuleSets(snapshot, document);
            if (!preference.Automatic)
                return;
            rules = document.AutomaticRules(preference);
            if (!ConfirmArchive(this, viewModel, project, restore: false))
                return;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(title, project.Name + Environment.NewLine + error.Message);
            return;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var cache = viewModel.GalleryCache;
        var cleanup = BeginCacheCleanup();
        bool quiet = !rules.KeepUnmatchedOutput && rules.Rules.All(rule => !rule.Enabled);
        bool showProgress = true;
        bool waitingForCopy = false;
        string status = UiText.Get("CommentArchiveScanning");
        var reportProgress = ArchiveProgress.CreateReporter(update =>
        {
            if (!showProgress || waitingForCopy)
                return;
            status = update.Stage switch
            {
                ArchiveProgressStage.Checking => UiText.Format("CommentArchiveCheckingComments", update.Processed, update.Total),
                ArchiveProgressStage.Moving => UiText.Format("CommentArchiveMoving", update.Processed, update.Total, update.Moved),
                ArchiveProgressStage.CleaningFolders => UiText.Get("CommentArchiveCleaningFolders"),
                _ => UiText.Get("CommentArchiveScanning")
            };
            SetCommentArchiveProgress(status, update.Stage != ArchiveProgressStage.CleaningFolders && !operation.IsCancellationRequested);
        }, interleaved: true);
        var confirmCopy = ConfirmCopyOnce(this, waiting =>
        {
            waitingForCopy = waiting;
            SetCommentArchiveProgress(waiting ? UiText.Get("CommentArchiveWaitingForCopy") : status, !waiting);
        });
        string history = WorkspacePaths.ArchiveHistoryPath;
        commentArchivePreparation = operation;
        try
        {
            RefreshCommentArchiveButtons();
            SetCommentArchiveProgress(status, canCancel: true);
            await RunOperation(title, () =>
            {
                try
                {
                    return ArchiveHistory.Run(history, projects, project, holds, null, false, confirmCopy, cleanup, quiet,
                        reportProgress: reportProgress, token: operation.Token, automaticRules: quiet ? null : rules, cache: cache);
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested) { return UiText.Get("Canceled"); }
            }, cleanup: cleanup, workFinished: FinishProgress,
            cacheCleanupStarted: () =>
            {
                showProgress = false;
                SetCommentArchiveProgress(UiText.Get("CommentArchiveCleaningCache"));
            }, allowProgressCancel: true, refreshViews: () => RefreshProjectViewsAsync(project.Id));
        }
        finally
        {
            commentArchivePreparation = null;
            FinishProgress();
            RefreshCommentArchiveButtons();
        }

        void FinishProgress()
        {
            showProgress = false;
            SetCommentArchiveProgress(null);
        }
    }

    internal static bool ConfirmArchive(Window owner, MainViewModel viewModel, Project project, bool restore)
    {
        var preference = viewModel.GetArchivePreference(project.Id);
        bool turnOff = restore && preference.Automatic;
        if (!preference.Confirmed || turnOff)
        {
            string action = UiText.Get(restore ? "ImagesPreviouslyArchivedAndStillInArchiveWill" :
                project.IsIndependent ? "IndependentArchiveDescription" : "EligibleOutputImagesFromBeforeTodayWillBe");
            string message = preference.Confirmed ? project.Name + Environment.NewLine + action :
                UiText.Format("ProjectThisConfirmationWillBeSkippedNextTime", project.Name, action);
            if (turnOff)
                message += Environment.NewLine + UiText.Get("RestoreTurnsOffAutomaticArchive");
            if (MessageBox.Show(owner, message, UiText.Get(restore ? "RestoreArchivedImages" : "RunArchive"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return false;
        }
        viewModel.SaveArchivePreference(preference, preference with { Confirmed = true, Automatic = !restore && preference.Automatic });
        return true;
    }

    internal static Func<string?> CreateArchiveOperation(Window owner, MainViewModel viewModel, Project project,
        HashSet<string>? selection, bool restore, PreviewCache.RemovalBatch? cleanup, CommentArchivePlan? plan = null,
        string label = ArchiveLabels.Default, Action<ArchiveProgress>? reportProgress = null, Action<bool>? copyConfirmation = null)
    {
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var confirmCopy = ConfirmCopyOnce(owner, copyConfirmation);
        string history = WorkspacePaths.ArchiveHistoryPath;
        return () => ArchiveHistory.Run(history, projects, project, holds, selection, restore, confirmCopy, cleanup, plan: plan,
            label: label, reportProgress: reportProgress);
    }
}
