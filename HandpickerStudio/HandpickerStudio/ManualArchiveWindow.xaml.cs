using System.Runtime.InteropServices;
using System.Windows;

namespace HandpickerStudio;

internal partial class ManualArchiveWindow : Window
{
    private readonly Guid projectId;
    private readonly string scope;
    private readonly CancellationToken lifetime;
    private readonly Func<ArchiveRuleSet?, CancellationToken, Action<ArchiveProgress>, Task<CommentArchivePlan>> prepare;
    private bool initializing = true;
    private bool closed;
    private CancellationTokenSource? checking;
    private ManualArchiveOptions? checkedOptions;

    internal ManualArchiveWindow(string title, string scope, ManualArchiveOptions options, string[] labels,
        ArchiveRuleSet[] ruleSets, CancellationToken lifetime,
        Func<ArchiveRuleSet?, CancellationToken, Action<ArchiveProgress>, Task<CommentArchivePlan>> prepare)
    {
        this.scope = scope;
        this.lifetime = lifetime;
        this.prepare = prepare;
        projectId = options.ProjectId;
        InitializeComponent();
        Title = title;
        LabelPicker.ItemsSource = labels;
        LabelPicker.Text = options.Label;
        RulePicker.ItemsSource = ruleSets;
        RulePicker.SelectedItem = ruleSets.FirstOrDefault(set => set.Id == options.RuleSetId);
        RulesMethod.IsEnabled = ruleSets.Length != 0;
        MethodPicker.SelectedIndex = options.UseRules && RulePicker.SelectedItem is not null ? 1 : 0;
        initializing = false;
        ResetPreview();
    }

    internal ManualArchiveOptions Options => new(projectId, MethodPicker.SelectedIndex == 1, LabelPicker.Text,
        (RulePicker.SelectedItem as ArchiveRuleSet)?.Id);
    internal ArchiveRuleSet? RuleSet => Options.UseRules ? RulePicker.SelectedItem as ArchiveRuleSet : null;
    internal string Label => Options.UseRules ? ArchiveLabels.Default : ArchiveLabels.Normalize(LabelPicker.Text);
    internal CommentArchivePlan? Plan { get; private set; }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        checking?.Cancel();
        base.OnClosed(e);
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (!initializing && checking is null)
            ResetPreview();
    }

    private void ResetPreview()
    {
        Plan = null;
        checkedOptions = null;
        bool useRules = Options.UseRules;
        LabelFields.Visibility = useRules ? Visibility.Collapsed : Visibility.Visible;
        RuleFields.Visibility = useRules ? Visibility.Visible : Visibility.Collapsed;
        RunButton.IsEnabled = false;
        PreviewButton.IsEnabled = !useRules || RuleSet is not null;
        Report.Text = Details(UiText.Get("ManualArchiveCheckPrompt"));
    }

    private async void CheckTargets(object sender, RoutedEventArgs e)
    {
        if (checking is not null)
            return;
        ResetPreview();
        var options = Options;
        var ruleSet = RuleSet;
        if (options.UseRules && ruleSet is null)
            return;

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        try
        {
            string label = Label;
            checking = operation;
            OptionsPanel.IsEnabled = PreviewButton.IsEnabled = false;
            PreviewProgress.IsIndeterminate = true;
            PreviewProgress.Visibility = Visibility.Visible;
            Report.Text = Details(UiText.Get("CommentArchiveScanning"));
            var progress = ArchiveProgress.CreateReporter(update =>
            {
                if (!closed && ReferenceEquals(checking, operation) && update.Stage == ArchiveProgressStage.Checking)
                    Report.Text = Details(UiText.Format("CommentArchiveCheckingCandidates", update.Processed, update.Total));
            });
            var plan = await prepare(ruleSet, operation.Token, progress);
            if (closed || operation.IsCancellationRequested)
                return;
            Plan = plan;
            checkedOptions = options;
            Report.Text = Details(Describe(plan, label, ruleSet));
            RunButton.IsEnabled = plan.Candidates.Length != 0;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (MainWindow.IsOperationError(error))
        {
            if (!closed)
                Report.Text = Details(error.Message);
        }
        finally
        {
            checking = null;
            if (!closed)
            {
                OptionsPanel.IsEnabled = PreviewButton.IsEnabled = true;
                PreviewProgress.IsIndeterminate = false;
                PreviewProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static string Describe(CommentArchivePlan plan, string label, ArchiveRuleSet? ruleSet)
    {
        var lines = new List<string>
        {
            plan.Candidates.Length == 0 ? UiText.Get("NoEligibleArchiveImages") :
                plan.Independent ? UiText.Format("ManualArchiveImageCount", plan.Candidates.Length) :
                plan.UnassignedOnly ? UiText.Format("ManualArchiveUnassignedSummary", plan.Candidates.Length) :
                    UiText.Format("ManualArchivePreviewSummary", plan.Candidates.Length, plan.CheckpointCount)
        };
        if (plan.UnassignedOnly)
            lines.AddRange(plan.Candidates.Select(candidate => candidate.Image.Root.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase));
        if (plan.Folder is not null)
        {
            int noCheckpoint = plan.Candidates.Count(candidate => candidate.Image.HasNoCheckpointMatch);
            if (noCheckpoint > 0)
                lines.Add(UiText.Format("FolderArchiveUnmatched", noCheckpoint));
        }
        if (ruleSet is not null)
            lines.Add(UiText.Format("ArchiveRuleSetPreviewName", ruleSet.Name));
        foreach (var group in plan.Candidates.GroupBy(candidate => candidate.Rule?.Label ?? label, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            lines.Add(UiText.Format("ManualArchiveLabelCount", group.Key, group.Count()));
        if (ruleSet is not null)
            lines.Add(UiText.Format("ManualArchiveUnmatched", plan.Unmatched));
        lines.AddRange(plan.Warnings);
        return string.Join(Environment.NewLine, lines);
    }

    private string Details(string text) => scope + Environment.NewLine + Environment.NewLine + text;

    private void RunArchive(object sender, RoutedEventArgs e)
    {
        if (Plan is { Candidates.Length: > 0 } && checkedOptions == Options && checking is null)
            DialogResult = true;
    }

    private void CopyReport(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Report.Text); }
        catch (ExternalException) { MessageBox.Show(this, UiText.Get("CouldNotAccessTheClipboard"), Title); }
    }
}
