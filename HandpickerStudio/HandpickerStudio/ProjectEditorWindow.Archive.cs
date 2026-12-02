using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class ProjectEditorWindow
{
    private readonly ArchiveRulesStore archiveRulesStore = new(WorkspacePaths.ArchiveRulesPath, readOnly: App.IsProbe);
    private bool? savedKeepUnmatchedOutput;

    private void LoadUnmatchedOutput()
    {
        try
        {
            var saved = archiveRulesStore.Load().Document.ForProject(projectId);
            savedKeepUnmatchedOutput = saved.KeepUnmatchedOutput;
            UnmatchedOutputPicker.SelectedIndex = saved.KeepUnmatchedOutput ? 1 : 0;
            UnmatchedOutputPicker.IsEnabled = viewModel.CanSave;
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { UnmatchedOutputNotice.Text = error.Message; }
    }

    private void UnmatchedOutputSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (savedKeepUnmatchedOutput is { } saved)
            SaveUnmatchedOutputButton.IsEnabled = (UnmatchedOutputPicker.SelectedIndex == 1) != saved;
    }

    private void SaveUnmatchedOutput(object sender, RoutedEventArgs e)
    {
        if (savedKeepUnmatchedOutput is not { } previous || !viewModel.CanSave)
            return;
        try
        {
            var snapshot = archiveRulesStore.Load();
            var saved = snapshot.Document.ForProject(projectId);
            if (saved.KeepUnmatchedOutput != previous)
                throw new IOException(UiText.Get("ArchiveRulesChangedBeforeSave"));
            bool keep = UnmatchedOutputPicker.SelectedIndex == 1;
            archiveRulesStore.Save(snapshot, saved with { KeepUnmatchedOutput = keep });
            savedKeepUnmatchedOutput = keep;
            SaveUnmatchedOutputButton.IsEnabled = false;
            UnmatchedOutputNotice.Text = UiText.Get("ArchiveRulesPreferenceApplied");
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { UnmatchedOutputNotice.Text = error.Message; }
    }

    private async void ArchiveProject(object sender, RoutedEventArgs e) => await RunProjectArchiveAsync(restore: false);

    private async void RestoreProjectArchive(object sender, RoutedEventArgs e) => await RunProjectArchiveAsync(restore: true);

    private async Task RunProjectArchiveAsync(bool restore)
    {
        if (projectOperationRunning || !SaveButton.IsEnabled || viewModel.IsLoading || originalProject is not { } project ||
            viewModel.SelectedProject?.Id != project.Id)
            return;

        await RunProjectOperationAsync(ArchiveReport, restore ? UiText.Get("RestoringToOutput") : UiText.Get("ArchivingImages"), async () =>
        {
            bool confirmed;
            try { confirmed = MainWindow.ConfirmArchive(this, viewModel, project, restore); }
            finally
            {
                if (restore)
                    AutoArchiveCheckBox.IsChecked = viewModel.GetArchivePreference(project.Id).Automatic;
            }
            if (!confirmed)
                return UiText.Get("Canceled");

            var cleanup = viewModel.GalleryCache is { } cache ? new PreviewCache.RemovalBatch(cache) : null;
            var progress = restore ? new ArchiveRestoreStatus(ShowRestoreProgress) : null;
            var action = MainWindow.CreateArchiveOperation(this, viewModel, project, selection: null, restore, cleanup,
                reportProgress: progress?.Report, copyConfirmation: progress is null ? null : progress.ShowCopyConfirmation);
            string? report = null;
            progress?.Start();
            try
            {
                try { report = await Task.Run(action); }
                finally
                {
                    if (cleanup is not null)
                    {
                        progress?.ShowCacheCleanup();
                        if (await Task.Run(cleanup.Complete) is { } warning)
                            report += Environment.NewLine + warning;
                    }
                    progress?.ShowReload();
                    await viewModel.ReloadAsync(keepGallery: true);
                }
                return report ?? "";
            }
            finally { progress?.Finish(); }
        });
    }

    private void ShowRestoreProgress(string? message)
    {
        ArchiveRestoreProgressBar.IsIndeterminate = message is not null;
        ArchiveRestoreProgressBar.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (message is not null)
            ArchiveReport.Text = message;
    }

    private async void OpenProjectArchive(object sender, RoutedEventArgs e)
    {
        if (projectOperationRunning || originalProject is not { } project || ArchiveRootPicker.SelectedItem is not ImageRoot root)
            return;
        string archive = ArchiveDirectory.GetPath(project.Id, root);
        await RunProjectOperationAsync(ArchiveReport, UiText.Get("CheckingArchive"), async () =>
        {
            try
            {
                await Task.Run(() =>
                {
                    ArchiveDirectory.RequireManagedDirectory(Path.GetDirectoryName(archive)!);
                    ArchiveDirectory.RequireManagedDirectory(archive);
                    if (!Directory.Exists(archive))
                        throw new DirectoryNotFoundException(UiText.Format("CouldNotAccessArchive", archive));
                });
                using var explorer = Process.Start(new ProcessStartInfo(archive) { UseShellExecute = true });
            }
            catch (Win32Exception error) { throw new IOException(UiText.Format("CouldNotOpenArchive", error.Message), error); }
            return archive;
        });
    }
}
