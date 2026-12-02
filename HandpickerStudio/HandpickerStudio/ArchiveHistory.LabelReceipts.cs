using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    private const string LegacyReceiptPrefix = "legacy-";
    private const string LabelReceiptPrefix = "label-";

    private static string ReceiptPrefix(string? label) => label is null ? LegacyReceiptPrefix :
        LabelReceiptPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label.ToUpperInvariant()))) + "-";

    private static bool HasReceiptPrefix(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path.AsSpan());
        if (name.StartsWith(LegacyReceiptPrefix, StringComparison.OrdinalIgnoreCase))
            return Guid.TryParseExact(name[LegacyReceiptPrefix.Length..], "N", out _);
        const int hashLength = 64;
        int separator = LabelReceiptPrefix.Length + hashLength;
        return name.Length == separator + 33 && name.StartsWith(LabelReceiptPrefix, StringComparison.OrdinalIgnoreCase) &&
            name[separator] == '-' && name.Slice(LabelReceiptPrefix.Length, hashLength).IndexOfAnyExcept("0123456789ABCDEFabcdef") == -1 &&
            Guid.TryParseExact(name[(separator + 1)..], "N", out _);
    }

    private static string[] FindLabelReceipts(string historyBase, string history, string label, HashSet<string> warnings,
        CancellationToken token, Action<ArchiveProgress>? reportProgress)
    {
        using var writeLock = LockHistory(historyBase);
        string prefix = ReceiptPrefix(label);
        var paths = Directory.GetFiles(history, "*.json");
        var matched = new List<string>();
        var oldPaths = new List<string>();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!HasReceiptPrefix(path))
                oldPaths.Add(path);
            else if (Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                matched.Add(path);
        }

        for (int index = 0; index < oldPaths.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            reportProgress?.Invoke(new(ArchiveProgressStage.IndexingRestoreHistory, index, oldPaths.Count));
            string path = oldPaths[index];
            try
            {
                using var file = VerifiedFile.Open(path, history, forMove: true);
                using var stream = file.OpenStream();
                var receipt = JsonSerializer.Deserialize<Receipt>(stream, JsonOptions) ??
                    throw new IOException(UiText.Get("CouldNotReadTheMoveRecord"));
                string receiptPrefix = ReceiptPrefix(receipt.ArchiveLabel);
                string renamed = Path.Combine(history, $"{receiptPrefix}{Guid.NewGuid():N}.json");
                try
                {
                    if (file.TryRename(renamed))
                        path = renamed;
                }
                catch (IOException error) { warnings.Add(error.Message); }
                if (receiptPrefix == prefix)
                    matched.Add(path);
            }
            catch (Exception error) when (IsFileError(error))
            {
                warnings.Add(error.Message);
                // A record opened read-only by another process can still belong to this label.
                matched.Add(path);
            }
        }
        if (oldPaths.Count > 0)
            reportProgress?.Invoke(new(ArchiveProgressStage.IndexingRestoreHistory, oldPaths.Count, oldPaths.Count));
        return matched.ToArray();
    }
}
