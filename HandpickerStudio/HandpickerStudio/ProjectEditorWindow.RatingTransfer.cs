using System.Windows;
using Microsoft.Win32;

namespace HandpickerStudio;

public partial class ProjectEditorWindow
{
    private static string RatingFileFilter => UiText.Get("CheckpointRatingsJsonJson");

    private async void ExportRatings(object sender, RoutedEventArgs e)
    {
        if (projectOperationRunning || !SaveButton.IsEnabled || originalProject is not { EvaluationPath.Length: > 0 } project)
            return;

        var dialog = new SaveFileDialog
        {
            Title = UiText.Get("ExportRatings"),
            Filter = RatingFileFilter,
            FileName = RatingTransfer.SuggestedName(project, DateTime.Now),
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        string path = dialog.FileName;
        bool includeDeleted = IncludeDeletedHistory.IsChecked == true;
        await RunProjectOperationAsync(RatingTransferReport, UiText.Get("Exporting"),
            () => Task.Run(() => RatingTransfer.Export(project, path, includeDeleted)));
    }

    private async void ImportRatings(object sender, RoutedEventArgs e)
    {
        if (projectOperationRunning || !SaveButton.IsEnabled || originalProject is not { EvaluationPath.Length: > 0 } project)
            return;

        var dialog = new OpenFileDialog { Title = UiText.Get("ImportRatings"), Filter = RatingFileFilter };
        if (dialog.ShowDialog(this) != true)
            return;

        string path = dialog.FileName;
        await RunProjectOperationAsync(RatingTransferReport, UiText.Get("ReviewingTheImport"), async () =>
        {
            var plan = await Task.Run(() => RatingTransfer.Preview(project, path));
            if (plan.Overwrites > 0 && MessageBox.Show(this,
                UiText.Format("OverwriteExistingRatingsAndAddRatingsToThe", project.Name, plan.Overwrites, plan.Changes.Length - plan.Overwrites),
                dialog.Title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return UiText.Get("ImportCanceled");

            RatingTransferReport.Text = UiText.Get("Importing");
            string result = await Task.Run(() => RatingTransfer.Import(project, plan));
            await viewModel.ReloadAsync(keepGallery: true);
            return result;
        });
    }
}
