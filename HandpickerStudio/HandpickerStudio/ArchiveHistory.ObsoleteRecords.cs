using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    private static FileStream LockHistory(string historyBase) =>
        new(Path.Combine(historyBase, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static string[] RemoveObsoleteMoveRecords(string historyBase, CancellationToken token)
    {
        var warnings = new List<string>();
        try
        {
            if (!ArchiveDirectory.RequireManagedDirectory(historyBase))
                return [];
            using var writeLock = LockHistory(historyBase);
            foreach (var project in new DirectoryInfo(historyBase).EnumerateDirectories())
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(project.Name, "N", out _) || project.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                try
                {
                    foreach (var record in project.EnumerateFiles("*.json"))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsMoveRecordName(Path.GetFileNameWithoutExtension(record.Name)) ||
                            record.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        try
                        {
                            using var file = VerifiedFile.Open(record.FullName, project.FullName, forMove: true);
                            using var stream = file.OpenStream();
                            using var document = JsonDocument.Parse(stream);
                            var item = document.RootElement;
                            if (item.ValueKind == JsonValueKind.Object &&
                                item.TryGetProperty("rootId", out var rootId) && rootId.ValueKind == JsonValueKind.String &&
                                rootId.TryGetGuid(out _) && item.TryGetProperty("archiveStamp", out var stamp) &&
                                stamp.ValueKind == JsonValueKind.Object && HasAbsolutePath(item, "archivePath") &&
                                HasAbsolutePath(item, "outputPath") && HasAbsolutePath(item, "outputLocation"))
                                file.Delete(UiText.Get("CouldNotRemoveObsoleteArchiveRecord") + Environment.NewLine);
                        }
                        catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
                    }
                }
                catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
            }
        }
        catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
        return warnings.Distinct().ToArray();

        static bool HasAbsolutePath(JsonElement item, string key) =>
            item.TryGetProperty(key, out var path) && path.ValueKind == JsonValueKind.String &&
            path.GetString() is { } value && Path.IsPathFullyQualified(value);

        static bool IsMoveRecordName(string name)
        {
            ReadOnlySpan<char> id = name.AsSpan();
            if (name.StartsWith("legacy-", StringComparison.OrdinalIgnoreCase))
                id = id[7..];
            else if (name.Length == 103 && name.StartsWith("label-", StringComparison.OrdinalIgnoreCase) && name[70] == '-' &&
                id.Slice(6, 64).IndexOfAnyExcept("0123456789ABCDEFabcdef") == -1)
                id = id[71..];
            return Guid.TryParseExact(id, "N", out _);
        }
    }
}
