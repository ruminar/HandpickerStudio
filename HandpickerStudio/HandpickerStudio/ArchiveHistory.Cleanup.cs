using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    private const int DirectoryNotEmpty = unchecked((int)0x80070091);

    private sealed record CleanupSource(string Directory, string Root, string PhysicalRoot, string? CheckpointPath = null,
        string? ArchiveLabel = null);

    private static void PruneEmptyDirectories(HashSet<CleanupSource> sources, IEnumerable<OutputFolder> outputRoots, Result result)
    {
        var protectedRoots = outputRoots.SelectMany(root => new[] { root.Location, root.PhysicalPath })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            string directory = source.Directory;
            try
            {
                while (!directory.Equals(source.Root, StringComparison.OrdinalIgnoreCase) && WorkspacePaths.Within(directory, source.Root))
                {
                    var attributes = File.GetAttributes(directory);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        break;
                    string expected = Path.Combine(source.PhysicalRoot, Path.GetRelativePath(source.Root, directory));
                    if (protectedRoots.Contains(directory) || protectedRoots.Contains(expected) ||
                        !CatalogService.ResolveExistingDirectory(directory).Equals(expected, StringComparison.OrdinalIgnoreCase) ||
                        protectedRoots.Contains(ArchiveDirectory.ResolvePhysicalPath(directory, CancellationToken.None)))
                        break;

                    string parent = Path.GetDirectoryName(directory)!;
                    string[] entries = Directory.EnumerateFileSystemEntries(directory).Take(2).ToArray();
                    bool removed = entries.Length == 0 ? DeleteEmptyDirectory(directory) :
                        entries.Length == 1 && DeleteEmptyArchiveDirectory(directory, parent, source, entries[0]);
                    if (!removed)
                        break;
                    result.PrunedDirectories++;
                    directory = parent;
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (IsFileError(error))
            {
                result.Report(UiText.Format("CouldNotRemoveTheEmptyFolder", directory, Environment.NewLine, error.Message));
            }
        }
    }

    private static bool DeleteEmptyDirectory(string directory)
    {
        try { Directory.Delete(directory, recursive: false); return true; }
        catch (IOException error) when (error.HResult == DirectoryNotEmpty) { return false; }
    }

    private static bool DeleteEmptyArchiveDirectory(string directory, string parent, CleanupSource source, string metadata)
    {
        if (source.ArchiveLabel is { } label && parent.Equals(source.Root, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(directory).Equals(label, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(metadata).Equals(ArchiveLabels.MarkerName, StringComparison.OrdinalIgnoreCase))
        {
            using var marker = VerifiedFile.Open(metadata, directory, forMove: true);
            using var markerStream = marker.OpenStream();
            return ArchiveLabels.IsLabelMarker(markerStream) && DeleteEmptyWithMetadata(directory, source.Root, metadata, marker);
        }

        string ownerParent = source.ArchiveLabel is { } group ? Path.Combine(source.Root, group) : source.Root;
        if (source.CheckpointPath is not { } checkpoint || !parent.Equals(ownerParent, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(directory).StartsWith('★') ||
            !Path.GetFileName(metadata).Equals(ArchiveDirectory.CheckpointOwnerFileName, StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(metadata).HasFlag(FileAttributes.ReparsePoint))
            return false;
        using var ownerFile = VerifiedFile.Open(metadata, directory, forMove: true);
        using var stream = ownerFile.OpenStream();
        using var owner = JsonDocument.Parse(stream);
        return owner.RootElement.ValueKind == JsonValueKind.Object && owner.RootElement.EnumerateObject().Count() == 1 &&
            owner.RootElement.TryGetProperty("checkpointRelativePath", out var key) &&
            key.ValueKind == JsonValueKind.String && key.GetString() == checkpoint &&
            DeleteEmptyWithMetadata(directory, source.Root, metadata, ownerFile);
    }

    private static bool DeleteEmptyWithMetadata(string directory, string root, string ownerPath, VerifiedFile ownerFile)
    {
        // Keep the owner document available if another writer adds a file to the folder during cleanup.
        string backup = Path.Combine(root, $".archive-{Guid.NewGuid():N}.tmp");
        if (!ownerFile.TryRename(backup))
            throw new IOException(UiText.Format("CouldNotMoveTheArchiveMetadataFileAside", ownerPath));
        bool removed = false;
        try
        {
            removed = DeleteEmptyDirectory(directory);
            if (removed)
                ownerFile.Delete(UiText.Format("CouldNotDeleteTheArchiveMetadataFile", backup, Environment.NewLine));
            return removed;
        }
        finally
        {
            if (!removed)
            {
                try
                {
                    if (!ownerFile.TryRename(ownerPath))
                        throw new IOException(ownerPath);
                }
                catch (IOException error)
                {
                    throw new IOException(UiText.Format("CouldNotRestoreTheArchiveMetadataFileTemporary", backup), error);
                }
            }
        }
    }
}
