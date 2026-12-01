using System.IO;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    internal sealed record UnassignedRestoreCandidate(string ReceiptPath, Receipt Receipt, ImageRoot Root, string ArchiveLocation);

    internal sealed record UnassignedRestorePlan(Guid ProjectId, UnassignedRestoreCandidate[] Candidates, string[] Warnings);

    internal static UnassignedRestorePlan PlanUnassignedRestore(string historyBase, Project project, CancellationToken token)
    {
        string history = Path.Combine(historyBase, project.Id.ToString("N"));
        ArchiveDirectory.RequireManagedDirectory(historyBase);
        ArchiveDirectory.RequireManagedDirectory(history);
        if (!Directory.Exists(history))
            return new(project.Id, [], []);

        var referenceRoots = ReferenceRootCheck.Inspect(project, token);
        var roots = project.Roots.Where(root => root.Enabled).ToDictionary(root => root.Id);
        var selected = new Dictionary<string, UnassignedRestoreCandidate>(StringComparer.OrdinalIgnoreCase);
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(history, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var receipt = ReadReceipt(path, history);
                if (receipt.CheckpointPath is not null)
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
                if (Exists(receipt.OutputPath))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", receipt.OutputPath));
                using var file = VerifiedFile.Open(receipt.ArchivePath, archive, receipt.ArchiveStamp);
                selected.TryAdd(receipt.ArchivePath, new(path, receipt, root, location));
            }
            catch (Exception error) when (IsFileError(error))
            {
                warnings.Add(error.Message);
            }
        }

        return new(project.Id, selected.Values.ToArray(), warnings.ToArray());
    }
}
