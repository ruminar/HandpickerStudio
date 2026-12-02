using System.IO;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    internal sealed record RestoreCandidate(string ReceiptPath, Receipt Receipt, ImageRoot Root, string ArchiveLocation);

    internal sealed record ArchiveRestorePlan(Guid ProjectId, RestoreCandidate[] Candidates, string[] Warnings, bool ReturnToDefault = false);

    internal static ArchiveRestorePlan PlanUnassignedRestore(string historyBase, Project project, CancellationToken token,
        Action<ArchiveProgress>? reportProgress = null) =>
        PlanRestore(historyBase, project, receipt => receipt.CheckpointPath is null, token, reportProgress);

    internal static ArchiveRestorePlan PlanLabelRestore(string historyBase, Project project, string label, CancellationToken token,
        Action<ArchiveProgress>? reportProgress = null, bool returnToDefault = false)
    {
        if (returnToDefault && ArchiveLabels.Normalize(label) == ArchiveLabels.Default)
            return new(project.Id, [], [], ReturnToDefault: true);
        return PlanRestore(historyBase, project, receipt => string.Equals(receipt.ArchiveLabel, label, StringComparison.OrdinalIgnoreCase),
            token, reportProgress, returnToDefault, label);
    }

    internal static ArchiveRestorePlan PlanLegacyRestore(string historyBase, Project project, string[] images, CancellationToken token,
        Action<ArchiveProgress>? reportProgress = null)
    {
        var plan = PlanRestore(historyBase, project, receipt => receipt.ArchiveLabel is null, token, reportProgress);
        var covered = plan.Candidates.Select(candidate => candidate.Receipt.ArchivePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int remaining = images.Count(path => !covered.Contains(path));
        return remaining == 0 ? plan : plan with { Warnings = [.. plan.Warnings, UiText.Format("LegacyArchiveNeedsReview", remaining)] };
    }

    private static ArchiveRestorePlan PlanRestore(string historyBase, Project project, Func<Receipt, bool> matches, CancellationToken token,
        Action<ArchiveProgress>? reportProgress, bool returnToDefault = false, string? label = null)
    {
        reportProgress?.Invoke(new(ArchiveProgressStage.ReadingRestoreHistory));
        string history = Path.Combine(historyBase, project.Id.ToString("N"));
        ArchiveDirectory.RequireManagedDirectory(historyBase);
        ArchiveDirectory.RequireManagedDirectory(history);
        if (!Directory.Exists(history))
            return new(project.Id, [], [], returnToDefault);

        var referenceRoots = ReferenceRootCheck.Inspect(project, token);
        var roots = project.Roots.Where(root => root.Enabled).ToDictionary(root => root.Id);
        var selected = new Dictionary<string, RestoreCandidate>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        string[] paths = label is null ? Directory.GetFiles(history, "*.json") :
            FindLabelReceipts(historyBase, history, label, warnings, token, reportProgress);
        for (int index = 0; index < paths.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            reportProgress?.Invoke(new(ArchiveProgressStage.CheckingRestoreHistory, index, paths.Length));
            string path = paths[index];
            try
            {
                var receipt = ReadReceipt(path, history);
                if (!matches(receipt))
                    continue;
                if (!roots.TryGetValue(receipt.RootId, out var root))
                    throw new IOException(UiText.Format("TheReferenceRootIsDisabledOrUnregistered", receipt.OutputPath));
                if (RestoreRootProblem(referenceRoots, root.Id) is { } blocked)
                {
                    warnings.Add(blocked);
                    continue;
                }

                var (archive, location) = ValidateRestoreLocation(project, root, receipt);
                if (!Exists(receipt.ArchivePath))
                    continue;
                if (!returnToDefault && Exists(receipt.OutputPath))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", receipt.OutputPath));
                using var file = VerifiedFile.Open(receipt.ArchivePath, archive, receipt.ArchiveStamp);
                if (!selected.TryAdd(receipt.ArchivePath, new(path, receipt, root, location)) && returnToDefault)
                {
                    ambiguous.Add(receipt.ArchivePath);
                    warnings.Add(UiText.Format("AmbiguousArchiveMoveRecord", receipt.ArchivePath));
                }
            }
            catch (Exception error) when (IsFileError(error))
            {
                warnings.Add(error.Message);
            }
        }

        reportProgress?.Invoke(new(ArchiveProgressStage.CheckingRestoreHistory, paths.Length, paths.Length));
        return new(project.Id, selected.Values.Where(item => !ambiguous.Contains(item.Receipt.ArchivePath)).ToArray(),
            warnings.ToArray(), returnToDefault);
    }
}
