using System.IO;

namespace HandpickerStudio;

internal static class ArchiveLabels
{
    internal const string Default = "default";
    internal const string MarkerName = ".handpickerstudio-archive-label";
    private const string Marker = "HandpickerStudio Archive Label 1";
    private const int MaxLabelLength = 255;
    private static readonly char[] InvalidLabelCharacters = Path.GetInvalidFileNameChars();

    internal static string Normalize(string? value)
    {
        string label = value?.Trim() ?? "";
        if (label.Length == 0 || label.Equals(Default, StringComparison.OrdinalIgnoreCase))
            return Default;

        if (label.Length > MaxLabelLength || label.EndsWith('.') ||
            label.IndexOfAny(InvalidLabelCharacters) >= 0 || IsReservedLabel(label))
            throw new ArgumentException(UiText.Format("InvalidArchiveLabel", label));

        return label;
    }

    internal static string FromCommentCondition(string condition)
    {
        string label = new(condition.Trim().Take(MaxLabelLength)
            .Select(character => InvalidLabelCharacters.Contains(character) ? '_' : character).ToArray());
        label = TrimFolderEnding(label);
        if (label.Length == 0)
            return "_";
        if (IsReservedLabel(label))
            label = "_" + TrimFolderEnding(label[..Math.Min(label.Length, MaxLabelLength - 1)]);
        return Normalize(label);
    }

    private static string TrimFolderEnding(string label)
    {
        if (label.Length != 0 && char.IsHighSurrogate(label[^1]))
            label = label[..^1];
        return label.TrimEnd(' ', '.');
    }

    private static bool IsReservedLabel(string label) =>
        label.StartsWith('★') ||
            label.Equals(ArchiveDirectory.UnassignedFolderName, StringComparison.OrdinalIgnoreCase) ||
            label.Equals(ArchiveDirectory.CheckpointOwnerFileName, StringComparison.OrdinalIgnoreCase) ||
            label.Equals(MarkerName, StringComparison.OrdinalIgnoreCase) ||
            IsWindowsDeviceName(label);

    internal static bool IsWindowsDeviceName(string name)
    {
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                "123456789¹²³".Contains(stem[3]));
    }

    internal static bool IsLabelFolder(string folder)
    {
        string path = Path.Combine(folder, MarkerName);
        try
        {
            ArchiveDirectory.RequireManagedDirectory(folder);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return false;
            using var file = VerifiedFile.Open(path, folder);
            using var stream = file.OpenStream();
            return IsLabelMarker(stream);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    internal static bool IsLabelMarker(Stream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        char[] buffer = new char[Marker.Length + 1];
        return reader.ReadBlock(buffer, 0, buffer.Length) == Marker.Length && buffer.AsSpan(0, Marker.Length).SequenceEqual(Marker);
    }

    internal static string Prepare(string archive, string label)
    {
        string folder = Path.Combine(archive, Normalize(label));
        if (IsLabelFolder(folder))
            return folder;
        if (Path.Exists(folder))
            throw new IOException(UiText.Format("ArchiveLabelFolderConflict", folder));

        string staging = Path.Combine(archive, $".label-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        string marker = Path.Combine(staging, MarkerName);
        try
        {
            File.WriteAllText(marker, Marker);
            try { Directory.Move(staging, folder); }
            catch (IOException) when (IsLabelFolder(folder)) { }
            catch (IOException error) when (Path.Exists(folder))
            {
                throw new IOException(UiText.Format("ArchiveLabelFolderConflict", folder), error);
            }
            return folder;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                ImageOperations.RemoveTemporary(marker);
                Directory.Delete(staging);
            }
        }
    }
}
