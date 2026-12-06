using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace HandpickerStudio;

internal sealed record ImageTarget(ImageEntry Image, string RootPath, FileStamp Stamp);
internal sealed record ImageMoveMatch(ImageEntry Image, Checkpoint? Checkpoint, string? Problem);

internal static class ImageOperations
{
    private static readonly string[] ThumbnailExtensions = [".jpeg", ".jpg", ".png", ".webp"];
    private static readonly string[] ThumbnailSuffixes = [".thumbnail", ".thumb", ".preview"];

    public static ImageTarget Capture(Project project, ImageEntry image)
    {
        string rootPath = GetImageRoot(project, image);
        using var file = VerifiedFile.Open(image.FullPath, rootPath);
        return new(image, rootPath, file.Stamp);
    }

    internal static string GetImageRoot(Project project, ImageEntry image)
    {
        var root = project.Roots.SingleOrDefault(item => item.Id == image.Root.Id && item.Enabled) ??
            throw new IOException(UiText.Get("TheImageReferenceRootIsDisabled"));
        string rootPath = image.FromArchive ? ArchiveDirectory.GetPath(project.Id, root) : root.OutputPath;
        if (!Path.GetFullPath(Path.Combine(rootPath, image.RelativePath)).Equals(image.FullPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Get("TheImageReferenceLocationChanged"));
        return rootPath;
    }

    public static void Recycle(ImageTarget target)
    {
        RecycleBin.Send(target.Image.FullPath, () =>
        {
            using var file = VerifiedFile.Open(target.Image.FullPath, target.RootPath, target.Stamp);
        });
    }

    internal static ImageMoveMatch[] PlanProjectMove(Project destination, ImageEntry[] images, CancellationToken token)
    {
        var labels = CatalogService.IndexLabels(CatalogService.ReadCheckpoints(destination, error =>
            throw new IOException(UiText.Format("CouldNotVerifyTheDestinationCheckpointList", Environment.NewLine, error)), token));

        return images.DistinctBy(image => image.FullPath, StringComparer.OrdinalIgnoreCase).Select(image =>
        {
            token.ThrowIfCancellationRequested();
            var matches = CatalogService.MatchImageFileName(image.Name, labels);
            return matches switch
            {
                [var checkpoint] => new ImageMoveMatch(image, checkpoint, null),
                [] => new(image, null, UiText.Get("NoCheckpointMatchesTheFilename")),
                _ => new(image, null, UiText.Get("MultipleCheckpointsMatchTheFilename") + Environment.NewLine +
                    string.Join(Environment.NewLine, matches.Select(checkpoint => checkpoint.FullPath)))
            };
        }).ToArray();
    }

    internal static ImageMoveMatch[] RecheckProjectMove(Project destination, ImageMoveMatch[] confirmed, CancellationToken token)
    {
        var selected = confirmed.Where(match => match.Checkpoint is not null).Select(match => match.Image).ToArray();
        var latest = PlanProjectMove(destination, selected, token).ToDictionary(match => match.Image.FullPath, StringComparer.OrdinalIgnoreCase);
        return confirmed.Select(match =>
        {
            if (match.Checkpoint is null)
                return match;

            var current = latest[match.Image.FullPath];
            return current.Checkpoint == match.Checkpoint ? current :
                current with { Checkpoint = null, Problem = current.Problem ?? UiText.Get("TheFilenameMatchChangedAfterConfirmation") };
        }).ToArray();
    }

    public static void Move(ImageTarget source, Checkpoint checkpoint, ImageRoot destinationRoot, Func<string, string, bool> confirmCopy)
    {
        string destination = PrepareArchiveDestination(source.Image, checkpoint, destinationRoot);
        using var file = VerifiedFile.Open(source.Image.FullPath, source.RootPath, source.Stamp, forMove: true);
        MoveFile(file, source.Image.FullPath, destination, confirmCopy);
    }

    internal static string PrepareArchiveDestination(ImageEntry image, Checkpoint checkpoint, ImageRoot destinationRoot,
        string label = ArchiveLabels.Default, Dictionary<(Guid RootId, string CheckpointPath), string>? checkpointFolders = null)
    {
        string checkpointFolder = PrepareArchive(checkpoint, destinationRoot, label, checkpointFolders);
        string relativePath = image.RelativePath;
        int slash = relativePath.IndexOf('/');
        if (image.ArchiveLabel is not null && slash >= 0)
            slash = relativePath.IndexOf('/', slash + 1);
        if (image.FromArchive && slash >= 0)
            relativePath = relativePath[(slash + 1)..];

        return PrepareArchiveFilePath(image.FullPath, checkpointFolder, relativePath);
    }

    internal static string PrepareUnassignedArchiveDestination(Project project, ImageEntry image, string label, string ownerFolder)
    {
        var root = image.Root;
        if (!root.Enabled || !project.Roots.Contains(root) || !Directory.Exists(root.OutputPath))
            throw new IOException(UiText.Get("SelectAnEnabledConnectedReferenceRoot"));

        string archive = ArchiveDirectory.GetPath(project.Id, root);
        ArchiveDirectory.EnsureExists(root, archive, CancellationToken.None);
        string folder = PrepareUnassignedArchiveFolder(archive, label, ownerFolder);
        return PrepareArchiveFilePath(image.FullPath, folder, image.RelativePath);
    }

    private static string PrepareUnassignedArchiveFolder(string archive, string label, string ownerFolder)
    {
        if (!ArchiveDirectory.IsUnassignedFolder(ownerFolder))
            throw new IOException(UiText.Get("ArchiveImageOutsideManagedFolders"));

        string folder = Path.Combine(ArchiveLabels.Prepare(archive, label), ownerFolder);
        ArchiveDirectory.RequireManagedDirectory(folder);
        if (Path.Exists(Path.Combine(folder, ArchiveDirectory.CheckpointOwnerFileName)))
            throw new IOException(UiText.Format("CouldNotUseTheManagedArchiveFolder", folder));
        Directory.CreateDirectory(folder);
        return folder;
    }

    internal static string PrepareReturnToDefault(string archive, ImageRoot root, string source, string originalOutput,
        string? checkpointPath, Dictionary<(Guid RootId, string CheckpointPath), string> checkpointFolders)
    {
        string[] parts = Path.GetRelativePath(archive, source).Split(Path.DirectorySeparatorChar, 3);
        string relative = Path.GetRelativePath(root.OutputPath, originalOutput);
        if (parts.Length != 3 || !parts[2].Equals(relative, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Get("ArchiveImageOutsideManagedFolders"));

        var ownerFolder = new DirectoryInfo(Path.Combine(archive, parts[0], parts[1]));
        if (!ArchiveDirectory.RequireManagedDirectory(ownerFolder.FullName) ||
            (checkpointPath is null
                ? Path.Exists(Path.Combine(ownerFolder.FullName, ArchiveDirectory.CheckpointOwnerFileName))
                : !FindCheckpointFolders(checkpointPath, [ownerFolder]).Any()))
            throw new IOException(UiText.Get("ArchiveImageOutsideManagedFolders"));

        string destinationFolder = checkpointPath is null ? PrepareUnassignedArchiveFolder(archive, ArchiveLabels.Default, parts[1]) :
            PrepareCheckpointArchiveFolder(archive, root.Id, ArchiveLabels.Default, checkpointPath,
                CatalogService.SafeName(checkpointPath), checkpointFolders);
        return PrepareArchiveFilePath(source, destinationFolder, relative);
    }

    private static string PrepareArchiveFilePath(string source, string folder, string relativePath)
    {
        string destination = Path.GetFullPath(Path.Combine(folder, relativePath));
        if (!WorkspacePaths.Within(destination, folder) || destination.Equals(folder, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Get("TheArchiveDestinationIsInvalid"));
        if (destination.Equals(source, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Get("TheImageIsAlreadyAtTheDestination"));
        CreateBelow(folder, Path.GetDirectoryName(destination)!);
        return destination;
    }

    internal static void MoveFile(VerifiedFile file, string sourcePath, string destination, Func<string, string, bool> confirmCopy,
        Action<FileStamp>? recordCopy = null, bool preserveLastWrite = false)
    {
        if (file.TryRename(destination))
            return;
        if (!confirmCopy(sourcePath, destination))
            throw new IOException(UiText.Get("CopyCanceledTheOriginalImageIsStillIn"));

        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var input = file.OpenStream();
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
                if (output.Length != file.Stamp.Length)
                    throw new IOException(UiText.Get("TheCopiedImageSizeDiffersFromTheOriginal"));
            }
            if (preserveLastWrite)
                File.SetLastWriteTimeUtc(temporary, DateTime.FromFileTimeUtc(file.Stamp.LastWrite));
            if (recordCopy is not null)
            {
                using var copy = VerifiedFile.Open(temporary, Path.GetDirectoryName(destination)!);
                recordCopy(copy.Stamp);
            }
            File.Move(temporary, destination);
            file.RemoveAfterCopy();
        }
        finally { RemoveTemporary(temporary); }
    }

    public static string SetThumbnail(ImageTarget source, Checkpoint checkpoint)
    {
        checkpoint.RequireUniquePath();
        if (source.Image.CheckpointPath != checkpoint.RelativePath)
            throw new IOException(UiText.Get("VerifyWhichCheckpointOwnsTheSelectedImage"));
        using var model = VerifiedFile.Open(checkpoint.FullPath, checkpoint.RootPath);
        SaveThumbnail(checkpoint, model.Stamp, EncodeThumbnail(source), overwrite: true);
        return Path.ChangeExtension(checkpoint.FullPath, ".jpg");
    }

    public static string RegisterMissingThumbnails(Project project, IEnumerable<Checkpoint> checkpoints, IEnumerable<ImageEntry> images)
    {
        var byCheckpoint = images.Where(image => image.CheckpointPath is not null && image.Problem is null)
            .ToLookup(image => image.CheckpointPath, StringComparer.Ordinal);
        int registered = 0, existing = 0, noImages = 0, ambiguous = 0;
        List<string> errors = [];
        foreach (var checkpoint in checkpoints)
        {
            if (checkpoint.SharedRelativePath)
            {
                ambiguous++;
                continue;
            }

            try
            {
                if (HasThumbnail(checkpoint))
                {
                    existing++;
                    continue;
                }

                var candidates = byCheckpoint[checkpoint.RelativePath];
                if (!candidates.Any())
                {
                    noImages++;
                    continue;
                }

                using var model = VerifiedFile.Open(checkpoint.FullPath, checkpoint.RootPath);
                var encoder = EncodeFirstThumbnail(project, candidates);
                if (SaveThumbnail(checkpoint, model.Stamp, encoder, overwrite: false))
                    registered++;
                else
                    existing++;
            }
            catch (Exception error) when (MainWindow.IsOperationError(error))
            {
                errors.Add($"{checkpoint.RelativePath}{Environment.NewLine}{error.Message}");
            }
        }

        string counts = UiText.Format("AddedAlreadySetNoCandidateImageDuplicateLocations", registered, existing, noImages, ambiguous, errors.Count);
        return errors.Count == 0 ? counts : counts + Environment.NewLine + Environment.NewLine +
            string.Join(Environment.NewLine + Environment.NewLine, errors);
    }

    private static JpegBitmapEncoder EncodeFirstThumbnail(Project project, IEnumerable<ImageEntry> candidates)
    {
        Exception? firstError = null;
        foreach (var image in candidates.OrderByDescending(image => image.FromArchive)
            .ThenBy(image => image.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(image => image.FullPath, StringComparer.Ordinal))
        {
            try { return EncodeThumbnail(Capture(project, image)); }
            catch (Exception error) when (MainWindow.IsOperationError(error)) { firstError ??= error; }
        }
        throw new IOException(UiText.Format("CouldNotLoadTheCandidateImages", Environment.NewLine, firstError?.Message), firstError);
    }

    private static JpegBitmapEncoder EncodeThumbnail(ImageTarget source)
    {
        using var file = VerifiedFile.Open(source.Image.FullPath, source.RootPath, source.Stamp);
        using var input = file.OpenStream();
        var bitmap = ImagePreview.Decode(input, 512);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        return encoder;
    }

    private static bool SaveThumbnail(Checkpoint checkpoint, FileStamp modelStamp, JpegBitmapEncoder encoder, bool overwrite)
    {
        string destination = Path.ChangeExtension(checkpoint.FullPath, ".jpg");
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(output);
                output.Flush(flushToDisk: true);
            }
            using (VerifiedFile.Open(checkpoint.FullPath, checkpoint.RootPath, modelStamp)) { }
            if (!overwrite && HasThumbnail(checkpoint))
                return false;
            if (overwrite && File.Exists(destination) && File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(UiText.Get("CouldNotReplaceTheLinkedThumbnail"));
            try { File.Move(temporary, destination, overwrite); }
            catch (IOException) when (!overwrite && Path.Exists(destination)) { return false; }
            return true;
        }
        finally { RemoveTemporary(temporary); }
    }

    private static bool HasThumbnail(Checkpoint checkpoint)
    {
        foreach (string path in ThumbnailCandidates(checkpoint.FullPath))
        {
            try
            {
                _ = File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { }
        }
        return false;
    }

    public static BitmapSource? ReadThumbnail(Checkpoint checkpoint, CancellationToken token)
    {
        if (checkpoint.SharedRelativePath)
            return null;

        foreach (string candidate in ThumbnailCandidates(checkpoint.FullPath))
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(candidate))
                continue;

            try
            {
                using var file = VerifiedFile.Open(candidate, checkpoint.RootPath);
                using var input = file.OpenStream();
                return ImagePreview.Decode(input, 320);
            }
            catch (Exception error) when (MainWindow.IsOperationError(error)) { }
        }
        return null;
    }

    private static IEnumerable<string> ThumbnailCandidates(string modelPath)
    {
        string stem = Path.ChangeExtension(modelPath, null);
        yield return stem + ".jpg";
        foreach (string extension in ThumbnailExtensions)
        {
            if (extension != ".jpg")
                yield return stem + extension;
            yield return modelPath + extension;
            foreach (string prefix in new[] { stem, modelPath })
            {
                foreach (string suffix in ThumbnailSuffixes)
                    yield return prefix + suffix + extension;
            }
        }
    }

    public static IEnumerable<string> FindArchiveFolders(Checkpoint checkpoint, ImageRoot root)
    {
        string archive = ArchiveDirectory.GetPath(checkpoint.Project.Id, root);
        ArchiveDirectory.RequireManagedDirectory(Path.GetDirectoryName(archive)!);
        ArchiveDirectory.RequireManagedDirectory(archive);
        if (!Directory.Exists(archive))
            yield break;

        foreach (var folder in new DirectoryInfo(archive).EnumerateDirectories())
        {
            if (folder.Name.StartsWith('★') || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            if (ArchiveLabels.IsLabelFolder(folder.FullName))
            {
                foreach (string child in FindCheckpointFolders(checkpoint.RelativePath, folder.EnumerateDirectories()))
                    yield return child;
            }
            else
            {
                foreach (string legacy in FindCheckpointFolders(checkpoint.RelativePath, [folder]))
                    yield return legacy;
            }
        }
    }

    private static IEnumerable<string> FindCheckpointFolders(string checkpointPath, IEnumerable<DirectoryInfo> folders)
    {
        foreach (var folder in folders)
        {
            if (folder.Name.StartsWith('★') || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            string ownerPath = Path.Combine(folder.FullName, ArchiveDirectory.CheckpointOwnerFileName);
            if (!File.Exists(ownerPath) || File.GetAttributes(ownerPath).HasFlag(FileAttributes.ReparsePoint))
                continue;
            using var stream = CatalogService.OpenForReading(ownerPath);
            using var owner = JsonDocument.Parse(stream);
            if (owner.RootElement.ValueKind == JsonValueKind.Object &&
                owner.RootElement.TryGetProperty("checkpointRelativePath", out var relativePath) &&
                relativePath.ValueKind == JsonValueKind.String && relativePath.GetString() == checkpointPath)
                yield return folder.FullName;
        }
    }

    public static void MarkArchive(Checkpoint checkpoint, PreviewCache.RemovalBatch? cleanup)
    {
        foreach (var root in checkpoint.Project.Roots.Where(root => root.Enabled))
        {
            foreach (string folder in FindArchiveFolders(checkpoint, root).ToArray())
            {
                string destination = Path.Combine(Path.GetDirectoryName(folder)!, "★" + Path.GetFileName(folder));
                if (Path.Exists(destination))
                    destination += "-" + Guid.NewGuid().ToString("N")[..8];
                if (cleanup is null)
                    Directory.Move(folder, destination);
                else
                    cleanup.MoveArchiveFolder(folder, destination);
            }
        }
    }

    private static string PrepareArchive(Checkpoint checkpoint, ImageRoot root, string label,
        Dictionary<(Guid RootId, string CheckpointPath), string>? checkpointFolders)
    {
        checkpoint.RequireUniquePath();
        if (!root.Enabled || !checkpoint.Project.Roots.Contains(root) || !Directory.Exists(root.OutputPath))
            throw new IOException(UiText.Get("SelectAnEnabledConnectedReferenceRoot"));
        using (VerifiedFile.Open(checkpoint.FullPath, checkpoint.RootPath)) { }
        string archive = ArchiveDirectory.GetPath(checkpoint.Project.Id, root);
        ArchiveDirectory.EnsureExists(root, archive, CancellationToken.None);
        return PrepareCheckpointArchiveFolder(archive, root.Id, label, checkpoint.RelativePath, checkpoint.SafeName, checkpointFolders);
    }

    private static string PrepareCheckpointArchiveFolder(string archive, Guid rootId, string label, string checkpointPath,
        string safeName, Dictionary<(Guid RootId, string CheckpointPath), string>? checkpointFolders)
    {
        string labelFolder = ArchiveLabels.Prepare(archive, label);
        var key = (rootId, checkpointPath);
        if (checkpointFolders?.TryGetValue(key, out string? cached) == true &&
            string.Equals(Path.GetDirectoryName(cached), labelFolder, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(cached) && FindCheckpointFolders(checkpointPath, [new DirectoryInfo(cached)]).Any())
            return cached;

        var directory = new DirectoryInfo(labelFolder);
        string? existing = FindCheckpointFolders(checkpointPath, directory.EnumerateDirectories()).FirstOrDefault();
        if (existing is not null)
        {
            if (checkpointFolders is not null)
                checkpointFolders[key] = existing;
            return existing;
        }

        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(checkpointPath)))[..16];
        safeName = safeName[..Math.Min(safeName.Length, 100)];
        string folder = Path.Combine(labelFolder, $"{safeName}-{suffix}");
        ArchiveDirectory.RequireManagedDirectory(folder);
        Directory.CreateDirectory(folder);
        string ownerPath = Path.Combine(folder, ArchiveDirectory.CheckpointOwnerFileName);
        string temporary = ownerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, new { checkpointRelativePath = checkpointPath });
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, ownerPath);
        }
        catch (IOException) when (FindCheckpointFolders(checkpointPath, [new DirectoryInfo(folder)]).Any()) { }
        finally { RemoveTemporary(temporary); }

        if (checkpointFolders is not null)
            checkpointFolders[key] = folder;
        return folder;
    }

    internal static void CreateBelow(string root, string directory,
        Dictionary<(string Root, string Directory), string[]>? preparedFolders = null)
    {
        var key = (root, directory);
        if (preparedFolders?.TryGetValue(key, out string[]? prepared) == true)
        {
            foreach (string folder in prepared)
            {
                if (!ArchiveDirectory.RequireManagedDirectory(folder))
                    Directory.CreateDirectory(folder);
            }
            return;
        }

        List<string>? folders = preparedFolders is null ? null : [];
        string current = root;
        foreach (string segment in Path.GetRelativePath(root, directory).Split(Path.DirectorySeparatorChar))
        {
            if (segment == ".")
                continue;
            current = Path.Combine(current, segment);
            ArchiveDirectory.RequireManagedDirectory(current);
            Directory.CreateDirectory(current);
            folders?.Add(current);
        }
        if (preparedFolders is not null)
            preparedFolders[key] = folders!.ToArray();
    }

    internal static void RemoveTemporary(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
