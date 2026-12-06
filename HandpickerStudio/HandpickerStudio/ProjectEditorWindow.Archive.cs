using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandpickerStudio;

public partial class ProjectEditorWindow
{
    private ArchivePreference? savedArchivePreference;
    private sealed record RuleSetChoice(Guid? Id, string Name);

    private void LoadArchivePreference()
    {
        try
        {
            var document = viewModel.LoadArchiveRuleSets().Document;
            var saved = document.ForProject(projectId);
            var choices = new List<RuleSetChoice> { new(null, UiText.Get("NoArchiveRuleSet")) };
            choices.AddRange(document.Sets.OrderBy(set => set.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(set => new RuleSetChoice(set.Id, set.Name)));
            if (saved.RuleSetId is { } id && document.Find(id) is null)
                choices.Add(new(id, UiText.Get("ArchiveRuleSetUnavailable")));
            AutomaticRuleSetPicker.ItemsSource = choices;
            AutomaticRuleSetPicker.SelectedItem = choices.First(choice => choice.Id == saved.RuleSetId);
            AutoArchiveCheckBox.IsChecked = saved.Automatic;
            AutomaticIncludeDefault.IsChecked = saved.IncludeDefault;
            UnmatchedOutputPicker.SelectedIndex = saved.KeepUnmatchedOutput ? 1 : 0;
            savedArchivePreference = saved;
            AutomaticArchiveOptions.IsEnabled = viewModel.CanSave;
            ArchivePreferenceChanged(this, new RoutedEventArgs());
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { UnmatchedOutputNotice.Text = error.Message; }
    }

    private ArchivePreference ReadArchivePreference(ArchivePreference saved) => saved with
    {
        Automatic = AutoArchiveCheckBox.IsChecked == true,
        RuleSetId = (AutomaticRuleSetPicker.SelectedItem as RuleSetChoice)?.Id,
        IncludeDefault = AutomaticIncludeDefault.IsChecked == true,
        KeepUnmatchedOutput = UnmatchedOutputPicker.SelectedIndex == 1
    };

    private void ArchivePreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (savedArchivePreference is { } saved)
            ApplyArchivePreferenceButton.IsEnabled = ReadArchivePreference(saved) != saved;
    }

    private void ApplyArchivePreference(object sender, RoutedEventArgs e) => TrySaveArchivePreference();

    private bool TrySaveArchivePreference()
    {
        if (savedArchivePreference is not { } previous || ReadArchivePreference(previous) == previous)
            return true;
        try
        {
            var next = ReadArchivePreference(previous);
            var snapshot = viewModel.LoadArchiveRuleSets();
            if (snapshot.Document.ForProject(projectId) != previous)
                throw new IOException(UiText.Get("ArchiveRulesChangedBeforeSave"));
            if (next.RuleSetId is not null && snapshot.Document.Find(next.RuleSetId) is null)
                throw new IOException(UiText.Get("ArchiveRuleSetUnavailable"));
            viewModel.SaveArchiveRuleSets(snapshot, snapshot.Document.WithPreference(next));
            savedArchivePreference = next;
            ApplyArchivePreferenceButton.IsEnabled = false;
            UnmatchedOutputNotice.Text = UiText.Get("ArchiveRulesPreferenceApplied");
            return true;
        }
        catch (Exception error) when (MainWindow.IsOperationError(error))
        {
            EditorTabs.SelectedItem = ArchiveTab;
            UnmatchedOutputNotice.Text = error.Message;
            return false;
        }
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
            bool confirmed = MainWindow.ConfirmArchive(this, viewModel, project, restore);
            if (savedArchivePreference is { } preference)
            {
                var current = viewModel.GetArchivePreference(projectId);
                if (restore && current.Automatic != preference.Automatic)
                    AutoArchiveCheckBox.IsChecked = current.Automatic;
                savedArchivePreference = preference with { Automatic = current.Automatic, Confirmed = current.Confirmed };
                ArchivePreferenceChanged(this, new RoutedEventArgs());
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
                    await refreshProjectViews(project.Id);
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
        string archive = root.ArchivePath;
        var projects = viewModel.Projects;
        await RunProjectOperationAsync(ArchiveReport, UiText.Get("CheckingArchive"), async () =>
        {
            try
            {
                await Task.Run(() =>
                {
                    ReferenceRootCheck.Inspect(project, CancellationToken.None, projects: projects, validateArchiveLayout: true).RequireArchive(root.Id);
                    if (!ArchiveDirectory.HasDirectory(archive))
                        throw new DirectoryNotFoundException(UiText.Format("CouldNotAccessArchive", archive));
                });
                using var explorer = Process.Start(new ProcessStartInfo(archive) { UseShellExecute = true });
            }
            catch (Win32Exception error) { throw new IOException(UiText.Format("CouldNotOpenArchive", error.Message), error); }
            return archive;
        });
    }
}
