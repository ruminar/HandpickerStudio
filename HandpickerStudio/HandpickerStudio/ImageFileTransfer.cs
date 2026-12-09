using System.IO;
using System.ComponentModel;

namespace HandpickerStudio;

internal static class ImageFileTransfer
{
    internal sealed record Result(string[] Completed, int Skipped, int Failed, string[] Warnings)
    {
        internal bool AllMoved(int offeredCount) => Completed.Length != 0 && Completed.Length == offeredCount;

        internal string Summary(bool move) =>
            UiText.Format(move ? "FileTransferMoved" : "FileTransferCopied", Completed.Length, Skipped, Failed) +
            (Warnings.Length == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, Warnings));
    }

    internal static string[] ImagesOnly(IEnumerable<string> paths) => paths.Where(path =>
        Path.IsPathFullyQualified(path) && CatalogService.IsImage(path) && !Directory.Exists(path)).ToArray();

    internal static ImageTarget[] CaptureSelection(Project project, IEnumerable<ImageEntry> images) =>
        images.DistinctBy(image => image.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(image => ImageOperations.Capture(project, image)).ToArray();

    internal static bool IsOriginal(ImageTarget target)
    {
        try
        {
            using var original = VerifiedFile.Open(target.Image.FullPath, target.RootPath, target.Stamp);
            return true;
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { return false; }
    }

    internal static bool SameVolume(IEnumerable<string> paths, string destination)
    {
        try
        {
            string? volume = Path.GetPathRoot(ArchiveDirectory.ResolvePhysicalPath(destination, CancellationToken.None));
            return volume is not null && paths.Select(path => Path.GetDirectoryName(path)!)
                .Distinct(StringComparer.OrdinalIgnoreCase).All(path =>
                    string.Equals(volume, Path.GetPathRoot(ArchiveDirectory.ResolvePhysicalPath(path, CancellationToken.None)),
                        StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { return false; }
    }

    internal static FolderTarget CaptureDestination(Project project, Project[] projects, FolderLocation folder, CancellationToken token)
    {
        if (folder.ProjectId != project.Id || !project.Roots.Contains(folder.Root) || !folder.Root.Enabled)
            throw new IOException(UiText.Format("FolderViewUnavailable", folder.FullPath));
        var roots = ReferenceRootCheck.Inspect(project, token, projects: projects, validateArchiveLayout: true);
        if (roots.Conflicts.FirstOrDefault(conflict => conflict.Affects(folder.Root.Id)) is { } conflict)
            throw new IOException(conflict.Message);
        var errors = folder.FromArchive ? roots.ArchiveErrors : roots.OutputErrors;
        if (errors.TryGetValue(folder.Root.Id, out var error))
            throw new IOException(error);
        return FolderOperations.Capture(folder, token);
    }

    internal static Result Execute(FolderTarget folder, string[] paths, bool move, ImageTarget[] known,
        Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup, CancellationToken token)
    {
        var candidates = ImagesOnly(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var knownPaths = known.ToDictionary(source => source.Image.FullPath, StringComparer.OrdinalIgnoreCase);
        List<(string Path, string Root, FileStamp Stamp)> sources = [];
        List<string> completed = [];
        List<string> warnings = [];
        int failed = 0;
        int skipped = 0;
        foreach (string path in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var expected = knownPaths.GetValueOrDefault(path);
                string root = expected?.RootPath ?? Path.GetDirectoryName(Path.GetFullPath(path))!;
                using var file = VerifiedFile.Open(path, root, expected?.Stamp);
                sources.Add((path, root, file.Stamp));
            }
            catch (Exception error) when (MainWindow.IsOperationError(error))
            {
                failed++;
                warnings.Add(ErrorAt(path, error));
            }
        }

        for (int i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            token.ThrowIfCancellationRequested();
            try { FolderOperations.Revalidate(folder, token); }
            catch (Exception error) when (MainWindow.IsOperationError(error))
            {
                failed += sources.Count - i;
                warnings.Add(ErrorAt(folder.Folder.FullPath, error));
                break;
            }

            string name = Path.GetFileName(source.Path);
            string destination = Path.Combine(folder.PhysicalPath, name);
            try
            {
                if (Path.Exists(destination))
                {
                    skipped++;
                    warnings.Add(UiText.Format("AFileWithTheSameNameExistsIn2", destination));
                    continue;
                }
                using var file = VerifiedFile.Open(source.Path, source.Root, source.Stamp, forMove: move);
                using var root = VerifiedFile.OpenDirectory(folder.PhysicalRoot, folder.PhysicalRoot, folder.RootStamp, pin: true);
                using var target = VerifiedFile.OpenDirectory(folder.PhysicalPath, folder.PhysicalRoot, folder.DirectoryStamp, pin: true);
                if (move)
                    MoveWithCache(file, source.Path, destination, folder.Folder, confirmCopy, cleanup);
                else
                    CopyFile(file, destination);
                completed.Add(source.Path);
            }
            catch (Exception error) when (MainWindow.IsOperationError(error))
            {
                if (error is IOException && ((error.HResult & 0xffff) is 80 or 183 ||
                    error.InnerException is Win32Exception { NativeErrorCode: 80 or 183 }))
                    skipped++;
                else
                    failed++;
                warnings.Add(ErrorAt(source.Path, error));
            }
        }
        return new(completed.ToArray(), skipped, failed, warnings.ToArray());
    }

    internal static void Rename(ImageTarget source, FolderTarget folder, string stem, PreviewCache.RemovalBatch? cleanup,
        CancellationToken token)
    {
        string name = stem + Path.GetExtension(source.Image.Name);
        if (string.IsNullOrWhiteSpace(stem) || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            ArchiveLabels.IsWindowsDeviceName(name))
            throw new ArgumentException(UiText.Format("InvalidFolderName", name));
        FolderOperations.Revalidate(folder, token);
        string destination = Path.Combine(folder.PhysicalPath, name);
        if (Path.Exists(destination) && !name.Equals(source.Image.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", destination));
        using var parent = VerifiedFile.OpenDirectory(folder.PhysicalPath, folder.PhysicalRoot, folder.DirectoryStamp, pin: true);
        using var file = VerifiedFile.Open(source.Image.FullPath, source.RootPath, source.Stamp, forMove: true);
        MoveWithCache(file, source.Image.FullPath, destination, folder.Folder, (_, _) => false, cleanup);
    }

    private static void MoveWithCache(VerifiedFile file, string source, string destination, FolderLocation folder,
        Func<string, string, bool> confirmCopy, PreviewCache.RemovalBatch? cleanup)
    {
        if (cleanup is null)
        {
            ImageOperations.MoveFile(file, source, destination, confirmCopy, preserveLastWrite: true);
            return;
        }
        string imagePath = Path.Combine(folder.FullPath, Path.GetFileName(destination));
        cleanup.AfterMoving(source, file.Stamp, imagePath, folder.RootPath, () =>
        {
            FileStamp stamp = file.Stamp;
            ImageOperations.MoveFile(file, source, destination, confirmCopy, copied => stamp = copied, preserveLastWrite: true);
            return stamp;
        });
    }

    private static void CopyFile(VerifiedFile source, string destination)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using var input = source.OpenStream();
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
                if (output.Length != source.Stamp.Length)
                    throw new IOException(UiText.Get("TheCopiedImageSizeDiffersFromTheOriginal"));
            }
            File.SetLastWriteTimeUtc(temporary, DateTime.FromFileTimeUtc(source.Stamp.LastWrite));
            File.Move(temporary, destination);
        }
        finally { ImageOperations.RemoveTemporary(temporary); }
    }

    private static string ErrorAt(string path, Exception error) => $"{path}{Environment.NewLine}{error.Message}";
}
