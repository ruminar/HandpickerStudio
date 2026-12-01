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
        var preference = viewModel.GetArchivePreference(project.Id);
        var cleanup = BeginCacheCleanup();
        var confirmCopy = ConfirmCopyOnce();
        string history = WorkspacePaths.ArchiveHistoryPath;
        string title = UiText.Get(restore ? "UndoArchive" : "ArchiveImages") + " – " + UiText.Get("Unassigned2");
        var token = windowLifetime.Token;
        bool executed = false;

        await RunOperation(title, () =>
        {
            if (restore)
            {
                var plan = ArchiveHistory.PlanUnassignedRestore(history, project, token);
                if (plan.Candidates.Length == 0)
                    return WithWarnings(UiText.Get("NoUnassignedRestoreImages"), plan.Warnings);
                if (!Confirm("UnassignedRestoreConfirmation", plan.Candidates.Length,
                    plan.Candidates.Select(candidate => candidate.Root.OutputPath), plan.Warnings))
                    return null;
                if (preference.Automatic)
                    Dispatcher.Invoke(() => SaveArchivePreference(viewModel, preference with { Automatic = false }));
                executed = true;
                return ArchiveHistory.Run(history, projects, project, holds, null, true, confirmCopy, cleanup, restorePlan: plan);
            }
            else
            {
                var plan = ArchiveHistory.PlanUnassigned(projects, project, holds, token);
                if (plan.Candidates.Length == 0)
                    return WithWarnings(UiText.Get("NoEligibleArchiveImages"), plan.Warnings);
                if (!Confirm("CommentArchiveUnassignedConfirmation", plan.Candidates.Length,
                    plan.Candidates.Select(candidate => candidate.Image.Root.OutputPath), plan.Warnings))
                    return null;
                executed = true;
                return ArchiveHistory.Run(history, projects, project, holds, null, false, confirmCopy, cleanup, plan: plan);
            }
        }, reload: false, cleanup: cleanup);

        if (executed)
            await viewModel.ReloadAsync(keepGallery: true);

        bool Confirm(string messageKey, int count, IEnumerable<string> paths, string[] warnings)
        {
            string text = UiText.Format(messageKey, project.Name, count) + Environment.NewLine +
                string.Join(Environment.NewLine, paths.Distinct(StringComparer.OrdinalIgnoreCase));
            if (restore && preference.Automatic)
                text += Environment.NewLine + Environment.NewLine + UiText.Get("RestoreTurnsOffAutomaticArchive");
            return Dispatcher.Invoke(() => ShowReport(this, title, WithWarnings(text, warnings),
                UiText.Get(restore ? "RestoreArchivedImages" : "RunArchive")));
        }

        static string WithWarnings(string message, string[] warnings) => warnings.Length == 0 ? message :
            message + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, warnings);
    }

    private Task RunSelectedArchiveAsync(bool restore)
    {
        if (viewModel.SelectedProject is not { } project)
            return Task.CompletedTask;
        var selection = SelectedCheckpoints().Select(item => item.RelativePath).ToHashSet(StringComparer.Ordinal);
        return selection.Count == 0 ? Task.CompletedTask : RunArchiveAsync(project, selection, restore);
    }

    private async Task RunArchiveAsync(Project project, HashSet<string>? selection, bool restore, bool automatic = false)
    {
        if (operationRunning || viewModel.IsLoading || !viewModel.CanSave)
            return;
        try
        {
            if (!ConfirmArchive(this, viewModel, project, restore))
                return;
        }
        catch (IOException error)
        {
            ShowReport(UiText.Get("CouldNotSaveArchiveSettings"), error.Message);
            return;
        }
        var cleanup = BeginCacheCleanup();
        await RunOperation(restore ? UiText.Get("UndoArchive") : UiText.Get("ArchiveImages"),
            CreateArchiveOperation(this, viewModel, project, selection, restore, cleanup, quiet: automatic),
            keepGallery: true, cleanup: cleanup);
    }

    internal static bool ConfirmArchive(Window owner, MainViewModel viewModel, Project project, bool restore)
    {
        var preference = viewModel.GetArchivePreference(project.Id);
        if (restore && preference.Automatic)
        {
            preference = preference with { Automatic = false };
            SaveArchivePreference(viewModel, preference);
        }
        if (preference.Confirmed)
            return true;

        string action = restore
            ? UiText.Get("ImagesPreviouslyArchivedAndStillInArchiveWill")
            : UiText.Get("EligibleOutputImagesFromBeforeTodayWillBe");
        if (MessageBox.Show(owner, UiText.Format("ProjectThisConfirmationWillBeSkippedNextTime", project.Name, action),
            restore ? UiText.Get("RestoreArchivedImages") : UiText.Get("RunArchive"), MessageBoxButton.OKCancel, MessageBoxImage.Question,
            MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return false;

        SaveArchivePreference(viewModel, preference with { Confirmed = true });
        return true;
    }

    private static void SaveArchivePreference(MainViewModel viewModel, ArchivePreference preference)
    {
        if (!viewModel.SaveArchivePreference(preference))
            throw new IOException(UiText.Get("CouldNotSaveArchiveSettingsReviewTheWarnings"));
    }

    internal static Func<string?> CreateArchiveOperation(Window owner, MainViewModel viewModel, Project project,
        HashSet<string>? selection, bool restore, PreviewCache.RemovalBatch? cleanup, bool quiet = false, CommentArchivePlan? plan = null,
        string label = ArchiveLabels.Default, Action<ArchiveProgress>? reportProgress = null, Action<bool>? copyConfirmation = null)
    {
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var confirmCopy = ConfirmCopyOnce(owner, copyConfirmation);
        string history = WorkspacePaths.ArchiveHistoryPath;
        return () => ArchiveHistory.Run(history, projects, project, holds, selection, restore, confirmCopy, cleanup, quiet, plan,
            label: label, reportProgress: reportProgress);
    }
}
