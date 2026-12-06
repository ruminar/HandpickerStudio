using System.IO;

namespace HandpickerStudio;

internal sealed record FolderTarget(FolderLocation Folder, string PhysicalRoot, string PhysicalPath,
    FileStamp RootStamp, FileStamp DirectoryStamp, FileStamp? ParentStamp);

internal static class FolderOperations
{
    internal static FolderTarget Capture(FolderLocation folder, CancellationToken token)
    {
        FolderBrowser.RequireDirectory(folder, token);
        string root = ArchiveDirectory.ResolveExistingPath(folder.RootPath);
        string path = folder.IsRoot ? root : Path.Combine(root, Path.GetRelativePath(folder.RootPath, folder.FullPath));
        using var rootDirectory = VerifiedFile.OpenDirectory(root, root);
        using var directory = VerifiedFile.OpenDirectory(path, root);
        using var parent = folder.IsRoot ? null : VerifiedFile.OpenDirectory(Path.GetDirectoryName(path)!, root);
        return new(folder, root, path, rootDirectory.Stamp, directory.Stamp, parent?.Stamp);
    }

    internal static void Revalidate(FolderTarget target, CancellationToken token)
    {
        FolderBrowser.RequireDirectory(target.Folder, token);
        if (!ArchiveDirectory.ResolveExistingPath(target.Folder.RootPath).Equals(target.PhysicalRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Format("FolderChangedAfterConfirmation", target.Folder.FullPath));
        using var root = VerifiedFile.OpenDirectory(target.PhysicalRoot, target.PhysicalRoot, target.RootStamp);
        using var directory = VerifiedFile.OpenDirectory(target.PhysicalPath, target.PhysicalRoot, target.DirectoryStamp);
        using var parent = target.ParentStamp is { } stamp
            ? VerifiedFile.OpenDirectory(Path.GetDirectoryName(target.PhysicalPath)!, target.PhysicalRoot, stamp) : null;
    }

    internal static bool IsProtected(FolderLocation folder) => folder.IsRoot || folder.FromArchive &&
        Path.GetRelativePath(folder.RootPath, folder.FullPath).Split(Path.DirectorySeparatorChar).Any(name => name.StartsWith('★'));

    internal static string? FindProtectedReference(FolderLocation target, Project[] projects, CancellationToken token, bool physical)
    {
        const bool allowMissing = true;
        string path = physical ? ArchiveDirectory.ResolvePhysicalPath(target.FullPath, token, allowMissing) : target.FullPath;
        foreach (var project in projects)
        {
            foreach (var root in project.Roots)
            {
                token.ThrowIfCancellationRequested();
                bool ownRoot = target.ProjectId == project.Id && target.Root.Id == root.Id;
                if ((!ownRoot || target.FromArchive) && Overlaps(root.OutputPath) ||
                    (!ownRoot || !target.FromArchive) && Overlaps(ArchiveDirectory.GetPath(project.Id, root)) ||
                    Overlaps(root.ArchivePath, containsOnly: true))
                    return $"{project.Name} / {root.Name}";
            }
        }
        return null;

        bool Overlaps(string registered, bool containsOnly = false)
        {
            if (Touches(target.FullPath, registered, containsOnly))
                return true;
            if (!physical)
                return false;
            try { return Touches(path, ArchiveDirectory.ResolvePhysicalPath(registered, token, allowMissing), containsOnly); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }

        static bool Touches(string candidate, string registered, bool containsOnly) =>
            containsOnly ? WorkspacePaths.Within(registered, candidate) : WorkspacePaths.Overlap(candidate, registered);
    }

    internal static string ValidateName(FolderLocation folder, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith(' ') || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || ArchiveLabels.IsWindowsDeviceName(name) ||
            folder.FromArchive && name.StartsWith('★'))
            throw new ArgumentException(UiText.Format("InvalidFolderName", name));
        return name;
    }

    internal static FolderLocation Rename(FolderTarget target, string name, Project[] projects, PreviewCache.RemovalBatch? cleanup, CancellationToken token)
    {
        ValidateName(target.Folder, name);
        RequireEditable(target.Folder, projects, token);
        var destination = target.Folder with { FullPath = Path.Combine(Path.GetDirectoryName(target.Folder.FullPath)!, name) };
        RequireEditable(destination, projects, token);
        var images = InspectTree(target, cleanup is not null, token);
        RemoveOriginals(cleanup, images, () =>
        {
            Revalidate(target, token);
            string physicalParent = Path.GetDirectoryName(target.PhysicalPath)!;
            using var parent = VerifiedFile.OpenDirectory(physicalParent, target.PhysicalRoot, target.ParentStamp, pin: true);
            using var source = VerifiedFile.OpenDirectory(target.PhysicalPath, target.PhysicalRoot, target.DirectoryStamp, forMove: true);
            if (!source.TryRename(Path.Combine(physicalParent, name)))
                throw new IOException(UiText.Format("TheDestinationIsUnavailable", destination.FullPath));
        });
        return destination;
    }

    internal static void Recycle(FolderTarget target, Project[] projects, PreviewCache.RemovalBatch? cleanup, CancellationToken token)
    {
        RequireEditable(target.Folder, projects, token);
        var images = InspectTree(target, cleanup is not null, token);
        RemoveOriginals(cleanup, images, () => RecycleBin.Send(target.PhysicalPath, () => Revalidate(target, token)));
    }

    private static void RequireEditable(FolderLocation folder, Project[] projects, CancellationToken token)
    {
        if (IsProtected(folder))
            throw new IOException(UiText.Format("FolderOperationProtected", folder.FullPath));
        if (FindProtectedReference(folder, projects, token, physical: true) is { } reference)
            throw new IOException(UiText.Format("FolderOperationShared", reference, folder.FullPath));
    }

    private static List<string> InspectTree(FolderTarget target, bool collectImages, CancellationToken token)
    {
        Revalidate(target, token);
        var images = new List<string>();
        var pending = new Stack<string>();
        pending.Push(target.Folder.FullPath);
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
        while (pending.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            FolderBrowser.RequireDirectory(target.Folder with { FullPath = directory }, token);
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
            {
                token.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException(UiText.Format("FolderOperationLink", entry.FullName));
                if (entry is DirectoryInfo)
                {
                    if (target.Folder.FromArchive && entry.Name.StartsWith('★'))
                        throw new IOException(UiText.Format("FolderOperationProtected", entry.FullName));
                    pending.Push(entry.FullName);
                }
                else if (collectImages && CatalogService.IsImage(entry.FullName))
                    images.Add(entry.FullName);
            }
        }
        return images;
    }

    private static void RemoveOriginals(PreviewCache.RemovalBatch? cleanup, List<string> images, Action action)
    {
        if (cleanup is null)
            action();
        else
            cleanup.AfterRemovingMany(images, action);
    }
}
