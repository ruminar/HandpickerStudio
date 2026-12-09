using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using HandpickerStudio.Update;

namespace HandpickerStudio;

public partial class MainWindow
{
    private readonly CancellationTokenSource windowLifetime = new();
    private bool startupRunning;
    private bool displaySettingsRunning;
    private bool checkingUpdate;
    private AppearanceSettingsWindow? appearanceSettingsWindow;
    private string? appUpdateStatus;

    private async Task CheckForAppUpdateAsync(bool automatic, AppearanceSettingsWindow? settingsWindow = null)
    {
        if (checkingUpdate || App.IsProbe)
            return;
        if (App.Installation is not { } installation || App.ReleaseProfile is not { } profile)
        {
            if (!automatic)
                ShowReport(UpdateDialogOwner(settingsWindow), UiText.Get("AppUpdate"),
                    UiText.Format("CurrentVersionUpdatesAreAvailableInSignedPortable", App.Version, Environment.NewLine));
            return;
        }
        if (!viewModel.CanSave)
        {
            if (!automatic)
                ShowReport(UpdateDialogOwner(settingsWindow), UiText.Get("AppUpdate"), UiText.Get("MakeSureSettingsCanBeReadBeforeChecking"));
            return;
        }

        checkingUpdate = true;
        SetAppUpdateStatus("CheckingForAppUpdates");
        bool approved = false;
        var token = windowLifetime.Token;
        try
        {
            using var updates = new GitHubUpdates(profile);
            var candidate = await updates.CheckAsync(Version.Parse(App.Version), token);
            if (candidate is null)
            {
                if (!automatic)
                {
                    await WaitForIdleAsync(token, settingsWindow);
                    ShowReport(UpdateDialogOwner(settingsWindow), UiText.Get("AppUpdate"), UiText.Format("YouHaveTheLatestVersion", App.Version));
                }
                return;
            }

            await WaitForIdleAsync(token, settingsWindow);
            approved = MessageBox.Show(UpdateDialogOwner(settingsWindow),
                UiText.Format("UpdateHandpickerStudioTo", App.Version, candidate.Version, candidate.Notes),
                UiText.Get("AppUpdate"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
            if (!approved)
                return;

            SetAppUpdateStatus("PreparingTheUpdate");
            await ValidateUpdateLocationAsync(installation, token);
            await Task.Run(() => updates.StageAsync(candidate, installation, token), token);
            SetAppUpdateStatus("WaitingForTheOperationToFinish");
            if (settingsWindow is { IsVisible: true })
            {
                if (settingsWindow.Appearance != viewModel.Appearance ||
                    settingsWindow.CreateImageCache != viewModel.CreateImageCache ||
                    settingsWindow.CheckUpdatesOnStartup != viewModel.CheckUpdatesOnStartup ||
                    settingsWindow.DisplayLanguage != viewModel.DisplayLanguage)
                    SetAppUpdateStatus("FinishAppSettingsBeforeUpdateRestart");
                else
                    settingsWindow.Close();
            }
            await WaitForIdleAsync(token);
            IsEnabled = false;
            try { await ValidateUpdateLocationAsync(installation, token); }
            finally { IsEnabled = true; }
            token.ThrowIfCancellationRequested();
            App.ExitForUpdate = true;
            Close();
            if (!windowLifetime.IsCancellationRequested)
            {
                App.ExitForUpdate = false;
                ShowReport(UiText.Get("AppUpdate"), UiText.Get("CouldNotSaveSettingsAndExitCheckThe"));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsOperationError(error) || error is HttpRequestException or OperationCanceledException or KeyNotFoundException)
        {
            if (IsLoaded && (!automatic || approved))
            {
                try
                {
                    await WaitForIdleAsync(token, settingsWindow);
                    ShowReport(UpdateDialogOwner(settingsWindow), UiText.Get("CouldNotCompleteTheAppUpdate"),
                        error is OperationCanceledException ? UiText.Get("TheConnectionTimedOut") : error.Message);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        finally
        {
            checkingUpdate = false;
            SetAppUpdateStatus(null);
        }
    }

    private Window UpdateDialogOwner(AppearanceSettingsWindow? settingsWindow) =>
        settingsWindow is { IsVisible: true } ? settingsWindow : this;

    private void SetAppUpdateStatus(string? key)
    {
        appUpdateStatus = key is null ? null : UiText.Get(key);
        appearanceSettingsWindow?.SetUpdateStatus(appUpdateStatus);
    }

    private bool CanExitForUpdate() => CanPresentUpdate();

    private bool CanPresentUpdate(AppearanceSettingsWindow? settingsWindow = null)
    {
        var owner = UpdateDialogOwner(settingsWindow);
        return IsLoaded && IsEnabled && owner.IsEnabled && !startupRunning && !displaySettingsRunning &&
            !operationRunning && activeImageDrag.Length == 0 && !manualArchiveRunning && commentArchivePreparation is null && !viewModel.IsLoading && viewModel.CanSave &&
            !OwnedWindows.OfType<Window>().Any(window => window.IsVisible && window != owner) &&
            IsWindowEnabled(new WindowInteropHelper(owner).Handle);
    }

    private async Task WaitForIdleAsync(CancellationToken token, AppearanceSettingsWindow? settingsWindow = null)
    {
        token.ThrowIfCancellationRequested();
        while (!CanPresentUpdate(settingsWindow))
            await Task.Delay(300, token);
    }

    private Task ValidateUpdateLocationAsync(UpdateLayout installation, CancellationToken token)
    {
        var projects = viewModel.Projects;
        var cacheRoots = viewModel.CacheLocations;
        return Task.Run(() =>
        {
            string application = ArchiveDirectory.ResolvePath(installation.AppDirectory, token);
            foreach (var project in projects)
            {
                var locations = project.Roots.SelectMany(root => new[] { root.OutputPath, root.ArchivePath })
                    .Concat(project.ModelFolders.Select(folder => folder.Path))
                    .Append(WorkspacePaths.CacheBase(project));
                if (project.EvaluationPath.Length > 0)
                    locations = locations.Append(Path.GetDirectoryName(project.EvaluationPath)!);
                VerifyLocations(locations);
            }
            VerifyLocations(cacheRoots);

            void VerifyLocations(IEnumerable<string> locations)
            {
                foreach (string path in locations)
                    if (WorkspacePaths.Overlap(ArchiveDirectory.ResolvePath(path, token), application))
                        throw new IOException(UiText.Format("TheUpdateFolderOverlapsADataLocation", path));
            }
        }, token);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);
}
