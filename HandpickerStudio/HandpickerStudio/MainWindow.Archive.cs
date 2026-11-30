using System.IO;
using System.Windows;

namespace HandpickerStudio;

public partial class MainWindow
{
    private async void ArchiveSelectedCheckpoints(object sender, RoutedEventArgs e) => await RunSelectedArchiveAsync(restore: false);

    private async void RestoreSelectedCheckpoints(object sender, RoutedEventArgs e) => await RunSelectedArchiveAsync(restore: true);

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
        HashSet<string>? selection, bool restore, PreviewCache.RemovalBatch? cleanup, bool quiet = false, CommentArchivePlan? plan = null)
    {
        var projects = viewModel.Projects;
        var holds = viewModel.HeldLabels;
        var confirmCopy = ConfirmCopyOnce(owner);
        string history = WorkspacePaths.ArchiveHistoryPath;
        return () => ArchiveHistory.Run(history, projects, project, holds, selection, restore, confirmCopy, cleanup, quiet, plan);
    }
}
