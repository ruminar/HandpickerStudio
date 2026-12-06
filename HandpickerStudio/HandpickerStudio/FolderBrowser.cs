using System.IO;

namespace HandpickerStudio;

internal sealed record FolderLocation(Guid ProjectId, ImageRoot Root, bool FromArchive, string FullPath)
{
    internal string RootPath => FromArchive ? ArchiveDirectory.GetPath(ProjectId, Root) : Root.OutputPath;
    internal string SourceName => FromArchive ? "Archive" : "Output";
    internal bool IsRoot => FullPath.Equals(RootPath, StringComparison.OrdinalIgnoreCase);
    internal string Name => IsRoot ? SourceName : Path.GetFileName(FullPath);
}

internal static class FolderBrowser
{
    private static readonly EnumerationOptions DirectoryOptions = new()
    {
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static FolderLocation[] ReadChildren(FolderLocation folder, CancellationToken token)
    {
        RequireDirectory(folder, token);
        var children = new List<FolderLocation>();
        foreach (var child in new DirectoryInfo(folder.FullPath).EnumerateDirectories("*", DirectoryOptions))
        {
            token.ThrowIfCancellationRequested();
            children.Add(folder with { FullPath = child.FullName });
        }
        return children.OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static (ImageEntry[] Images, string[] Warnings) ReadImages(FolderLocation folder, bool includeSubfolders, CancellationToken token)
    {
        RequireDirectory(folder, token);
        var warnings = new List<string>();
        var images = new List<ImageEntry>();
        string location = $"{folder.Root.Name} / {folder.SourceName}";
        foreach (var file in CatalogService.EnumerateFileInfo(folder.FullPath, warnings.Add, token, includeSubfolders))
        {
            if (!CatalogService.IsImage(file.FullName))
                continue;
            string relative = Path.GetRelativePath(folder.RootPath, file.FullName).Replace('\\', '/');
            images.Add(new(file.FullName, relative, location, null, null, folder.Root, folder.FromArchive, [],
                ContentVersion: CatalogService.ReadImageVersion(file)));
        }
        return (images.ToArray(), warnings.Distinct().ToArray());
    }

    internal static void RequireDirectory(FolderLocation folder, CancellationToken token)
    {
        string root = folder.RootPath;
        if (!folder.Root.Enabled || !WorkspacePaths.Within(folder.FullPath, root) ||
            !folder.FullPath.Equals(Path.GetFullPath(folder.FullPath), StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Format("FolderViewUnavailable", folder.FullPath));

        if (folder.FromArchive && (!ArchiveDirectory.RequireManagedDirectory(Path.GetDirectoryName(root)!) ||
            !ArchiveDirectory.RequireManagedDirectory(root)))
            throw new DirectoryNotFoundException(UiText.Format("FolderViewUnavailable", root));
        token.ThrowIfCancellationRequested();
        if (!File.GetAttributes(root).HasFlag(FileAttributes.Directory))
            throw new IOException(UiText.Format("FolderViewUnavailable", root));

        string relative = Path.GetRelativePath(root, folder.FullPath);
        if (relative == ".")
            return;
        string path = root;
        foreach (string name in relative.Split(Path.DirectorySeparatorChar))
        {
            token.ThrowIfCancellationRequested();
            path = Path.Combine(path, name);
            if (!ArchiveDirectory.RequireManagedDirectory(path))
                throw new DirectoryNotFoundException(UiText.Format("FolderViewUnavailable", path));
        }
    }
}
