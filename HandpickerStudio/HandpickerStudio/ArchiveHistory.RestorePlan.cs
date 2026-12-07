using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static partial class ArchiveHistory
{
    internal sealed record ArchiveSource(string FullPath, string OutputPath, string ArchiveRoot, string ArchiveLocation,
        string OutputLocation, string Label, string? CheckpointPath, string? UnassignedFolder);

    internal sealed record RestoreCandidate(ArchiveSource Source, ImageRoot Root, FileStamp Stamp);

    internal sealed record ArchiveRestorePlan(Guid ProjectId, RestoreCandidate[] Candidates, string[] Warnings, bool ReturnToDefault = false);

    internal static ArchiveRestorePlan PlanUnassignedRestore(Project project, CancellationToken token,
        Action<ArchiveProgress>? reportProgress = null, Project[]? projects = null) =>
        PlanRestore(project, selection: null, unassignedOnly: true, label: null, token, reportProgress, projects: projects);

    internal static ArchiveRestorePlan PlanLabelRestore(Project project, string label, CancellationToken token,
        Action<ArchiveProgress>? reportProgress = null, bool returnToDefault = false, Project[]? projects = null,
        Guid? rootId = null)
    {
        label = ArchiveLabels.Normalize(label);
        if (returnToDefault && label == ArchiveLabels.Default)
            return new(project.Id, [], [], ReturnToDefault: true);
        return PlanRestore(project, selection: null, unassignedOnly: false, label, token, reportProgress, returnToDefault, projects, rootId);
    }

    private static ArchiveRestorePlan PlanRestore(Project project, HashSet<string>? selection, bool unassignedOnly, string? label,
        CancellationToken token, Action<ArchiveProgress>? reportProgress, bool returnToDefault = false, Project[]? projects = null,
        Guid? rootId = null)
    {
        reportProgress?.Invoke(new(ArchiveProgressStage.ScanningRestoreFolders));
        var referenceRoots = ReferenceRootCheck.Inspect(project, token, projects: projects, validateArchiveLayout: true);
        var paths = new List<(ImageRoot Root, ArchiveSource Source)>();
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in project.Roots.Where(root => root.Enabled && (rootId is null || root.Id == rootId)))
        {
            token.ThrowIfCancellationRequested();
            if (RestoreRootProblem(referenceRoots, root.Id) is { } blocked)
            {
                warnings.Add(blocked);
                continue;
            }

            try
            {
                string archive = root.ArchivePath;
                if (!ArchiveDirectory.HasDirectory(archive))
                    continue;
                var (archiveLocation, outputLocation) = ReadRestoreLocations(root, archive);
                IEnumerable<string> folders = label is null ? Directory.EnumerateDirectories(archive) : [Path.Combine(archive, label)];
                foreach (string folder in folders)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (!ArchiveLabels.IsLabelFolder(folder))
                            continue;
                        foreach (string owner in Directory.EnumerateDirectories(folder))
                        {
                            token.ThrowIfCancellationRequested();
                            string name = Path.GetFileName(owner);
                            if (name.StartsWith('★') || (project.IsIndependent && name != ArchiveDirectory.UnmatchedFolderName) || (unassignedOnly &&
                                !ArchiveDirectory.IsUnassignedFolder(name)))
                                continue;
                            try
                            {
                                string? checkpoint = ReadArchiveOwner(owner);
                                if (((unassignedOnly || project.IsIndependent) && checkpoint is not null) ||
                                    (selection is not null && (checkpoint is null || !selection.Contains(checkpoint))))
                                    continue;
                                foreach (string path in CatalogService.EnumerateFiles(owner, message => warnings.Add(message), token))
                                {
                                    if (CatalogService.IsImage(path))
                                        paths.Add((root, CreateArchiveSource(path, root.OutputPath, owner, archive, archiveLocation,
                                            outputLocation, Path.GetFileName(folder), checkpoint)));
                                }
                            }
                            catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
                        }
                    }
                    catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
                }
            }
            catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
        }

        var candidates = new List<RestoreCandidate>();
        for (int index = 0; index < paths.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            reportProgress?.Invoke(new(ArchiveProgressStage.CheckingRestoreImages, index, paths.Count));
            var (root, source) = paths[index];
            try
            {
                if (!returnToDefault && Exists(source.OutputPath))
                    throw new IOException(UiText.Format("AFileWithTheSameNameExistsIn2", source.OutputPath));
                using var file = VerifiedFile.Open(source.FullPath, source.ArchiveRoot);
                candidates.Add(new(source, root, file.Stamp));
            }
            catch (Exception error) when (IsFileError(error)) { warnings.Add(error.Message); }
        }

        reportProgress?.Invoke(new(ArchiveProgressStage.CheckingRestoreImages, paths.Count, paths.Count));
        return new(project.Id, candidates.ToArray(), warnings.ToArray(), returnToDefault);
    }

    private static ArchiveSource ReadArchiveSource(ImageRoot root, string path)
    {
        string archive = root.ArchivePath;
        RequireFileBelow(path, archive);
        string[] parts = Path.GetRelativePath(archive, path).Split(Path.DirectorySeparatorChar, 3);
        if (parts.Length != 3 || parts[1].StartsWith('★') || !ArchiveLabels.IsLabelFolder(Path.Combine(archive, parts[0])))
            throw new IOException(UiText.Get("ArchiveImageOutsideManagedFolders"));
        string owner = Path.Combine(archive, parts[0], parts[1]);
        string? checkpoint = ReadArchiveOwner(owner);
        var (archiveLocation, outputLocation) = ReadRestoreLocations(root, archive);
        return CreateArchiveSource(path, root.OutputPath, owner, archive, archiveLocation, outputLocation, parts[0], checkpoint);
    }

    private static ArchiveSource CreateArchiveSource(string path, string output, string owner, string archive,
        string archiveLocation, string outputLocation, string label, string? checkpoint)
    {
        string destination = Path.GetFullPath(Path.Combine(output, Path.GetRelativePath(owner, path)));
        RequireFileBelow(destination, output);
        return new(path, destination, archive, archiveLocation, outputLocation, label, checkpoint, checkpoint is null ? Path.GetFileName(owner) : null);
    }

    private static (string ArchiveLocation, string OutputLocation) ReadRestoreLocations(ImageRoot root, string archive)
    {
        string output = CatalogService.ResolveExistingDirectory(root.OutputPath);
        string location = CatalogService.ResolveExistingDirectory(archive);
        if (WorkspacePaths.Overlap(output, location))
            throw new IOException(UiText.Format("TheOutputOrArchiveLocationChanged", root.OutputPath));
        return (location, output);
    }

    internal static string? ReadArchiveOwner(string directory)
    {
        if (!ArchiveDirectory.RequireManagedDirectory(directory))
            throw new DirectoryNotFoundException(directory);

        string path = Path.Combine(directory, ArchiveDirectory.CheckpointOwnerFileName);
        if (ArchiveDirectory.IsUnassignedFolder(Path.GetFileName(directory)) && !Exists(path))
            return null;
        using var file = VerifiedFile.Open(path, directory);
        using var stream = file.OpenStream();
        using var owner = JsonDocument.Parse(stream);
        if (owner.RootElement.ValueKind != JsonValueKind.Object ||
            !owner.RootElement.TryGetProperty("checkpointRelativePath", out var relative) ||
            relative.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(relative.GetString()))
            throw new IOException(UiText.Get("ArchiveImageOutsideManagedFolders"));
        return relative.GetString();
    }
}
