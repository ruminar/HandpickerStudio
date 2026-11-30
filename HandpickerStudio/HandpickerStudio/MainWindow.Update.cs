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

    private async void CheckForAppUpdate(object sender, RoutedEventArgs e) => await CheckForAppUpdateAsync(automatic: false);

    private async Task CheckForAppUpdateAsync(bool automatic)
    {
        if (checkingUpdate || App.IsProbe)
            return;
        if (App.Installation is not { } installation || App.ReleaseProfile is not { } profile)
        {
            if (!automatic)
                ShowReport(UiText.Get("AppUpdate"),
                    UiText.Format("CurrentVersionUpdatesAreAvailableInSignedPortable", App.Version, Environment.NewLine));
            return;
        }
        if (!viewModel.CanSave)
        {
            if (!automatic)
                ShowReport(UiText.Get("AppUpdate"), UiText.Get("MakeSureSettingsCanBeReadBeforeChecking"));
            return;
        }

        checkingUpdate = true;
        AppUpdateButton.IsEnabled = false;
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
                    await WaitForIdleAsync(token);
                    ShowReport(UiText.Get("AppUpdate"), UiText.Format("YouHaveTheLatestVersion", App.Version));
                }
                return;
            }

            await WaitForIdleAsync(token);
            approved = MessageBox.Show(this,
                UiText.Format("UpdateHandpickerStudioTo", App.Version, candidate.Version, candidate.Notes),
                UiText.Get("AppUpdate"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
            if (!approved)
                return;

            AppUpdateButton.Content = UiText.Get("PreparingTheUpdate");
            await ValidateUpdateLocationAsync(installation, token);
            await Task.Run(() => updates.StageAsync(candidate, installation, token), token);
            AppUpdateButton.Content = UiText.Get("WaitingForTheOperationToFinish");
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
                    await WaitForIdleAsync(token);
                    ShowReport(UiText.Get("CouldNotCompleteTheAppUpdate"), error is OperationCanceledException ? UiText.Get("TheConnectionTimedOut") : error.Message);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        finally
        {
            checkingUpdate = false;
            AppUpdateButton.Content = UiText.Get("CheckForUpdates");
            AppUpdateButton.IsEnabled = true;
        }
    }

    private bool CanExitForUpdate() => IsLoaded && IsEnabled && !startupRunning && !displaySettingsRunning &&
        !operationRunning && commentArchivePreparation is null && !viewModel.IsLoading && viewModel.CanSave &&
        !OwnedWindows.OfType<Window>().Any(window => window.IsVisible) &&
        IsWindowEnabled(new WindowInteropHelper(this).Handle);

    private async Task WaitForIdleAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (!CanExitForUpdate())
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
