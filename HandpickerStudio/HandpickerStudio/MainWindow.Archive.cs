using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class MainWindow
{
    private async void ArchiveSelectedCheckpoints(object sender, RoutedEventArgs e) => await RunSelectedArchiveAsync(restore: false);

    private async void RestoreSelectedCheckpoints(object sender, RoutedEventArgs e) => await RunSelectedArchiveAsync(restore: true);

    private async void ArchiveUnassigned(object sender, RoutedEventArgs e) => await RunUnassignedArchiveAsync(restore: false);

    private async void RestoreUnassigned(object sender, RoutedEventArgs e) => await RunUnassignedArchiveAsync(restore: true);

    private bool CanRunUnassignedArchive => viewModel.SelectedProject is not null && viewModel.CanSave &&
        !viewModel.IsLoading && !operationRunning && commentArchivePreparation is null;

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

    private async Task RunUnassignedArchiveAsync(bool restore)
    {
        if (!CanRunUnassignedArchive || viewModel.SelectedProject is not { } project)
            return;

        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        ArchivePreference preference;
        try { preference = restore ? viewModel.GetArchivePreference(project.Id) : new(project.Id); }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(UiText.Get("CouldNotSaveArchiveSettings"), error.Message);
            return;
        }
        var cleanup = BeginCacheCleanup();
        var progress = restore ? BeginRestoreProgress() : null;
        var confirmCopy = ConfirmCopyOnce(this, progress is null ? null : progress.ShowCopyConfirmation);
        string history = WorkspacePaths.ArchiveHistoryPath;
        string title = UiText.Get(restore ? "UndoArchive" : "ArchiveImages") + " – " + UiText.Get("Unassigned2");
        var token = windowLifetime.Token;
        bool executed = false;

        try
        {
            await RunOperation(title, () =>
            {
                if (progress is not null)
                {
                    var restorePlan = ArchiveHistory.PlanUnassignedRestore(project, token, progress.Report);
                    if (restorePlan.Candidates.Length == 0)
                        return WithWarnings(UiText.Get("NoUnassignedRestoreImages"), restorePlan.Warnings);
                    if (!Confirm("UnassignedRestoreConfirmation", restorePlan.Candidates.Length,
                        restorePlan.Candidates.Select(candidate => candidate.Root.OutputPath), restorePlan.Warnings))
                        return null;
                    if (preference.Automatic)
                        Dispatcher.Invoke(() => viewModel.SaveArchivePreference(preference, preference with { Automatic = false }));
                    executed = true;
                    return ArchiveHistory.Run(history, projects, project, holds, null, true, confirmCopy, cleanup,
                        restorePlan: restorePlan, reportProgress: progress.Report);
                }

                var plan = ArchiveHistory.PlanUnassigned(projects, project, holds, token);
                if (plan.Candidates.Length == 0)
                    return WithWarnings(UiText.Get("NoEligibleArchiveImages"), plan.Warnings);
                if (!Confirm("CommentArchiveUnassignedConfirmation", plan.Candidates.Length,
                    plan.Candidates.Select(candidate => candidate.Image.Root.OutputPath), plan.Warnings))
                    return null;
                executed = true;
                return ArchiveHistory.Run(history, projects, project, holds, null, false, confirmCopy, cleanup, plan: plan);
            }, cleanup: cleanup, workFinished: () => progress?.Finish(), cacheCleanupStarted: () =>
            {
                if (executed)
                    progress?.ShowCacheCleanup();
            }, refreshViews: async () =>
            {
                if (executed)
                {
                    progress?.ShowReload();
                    await RefreshProjectViewsAsync(project.Id);
                }
            });
        }
        finally { progress?.Finish(); }

        bool Confirm(string messageKey, int count, IEnumerable<string> paths, string[] warnings)
        {
            string text = UiText.Format(messageKey, project.Name, count) + Environment.NewLine +
                string.Join(Environment.NewLine, paths.Distinct(StringComparer.OrdinalIgnoreCase));
            if (restore && preference.Automatic)
                text += Environment.NewLine + Environment.NewLine + UiText.Get("RestoreTurnsOffAutomaticArchive");
            return Dispatcher.Invoke(() => progress is null ? Show() : progress.Confirm(Show));

            bool Show() => ShowReport(this, title, WithWarnings(text, warnings), UiText.Get(restore ? "RestoreArchivedImages" : "RunArchive"));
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
            string action = UiText.Get(restore ? "ImagesPreviouslyArchivedAndStillInArchiveWill" : "EligibleOutputImagesFromBeforeTodayWillBe");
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
