using System.IO;
using System.Text.Json;

namespace HandpickerStudio;

internal static class ArchiveMigration
{
    private static readonly object Sync = new();

    internal sealed record State(Guid ProjectId, Guid RootId, string ArchivePath, FileStamp Original, FileStamp Contents);

    internal static string LegacyPath(string archive, Guid projectId, Guid rootId) =>
        Path.Combine(archive, projectId.ToString("N"), rootId.ToString("N"));

    internal static string BackupPath(string archive) => Path.GetDirectoryName(archive) is { } parent
        ? Path.Combine(parent, "$" + Path.GetFileName(archive))
        : throw new IOException(UiText.Format("ArchiveMigrationCannotRenameRoot", archive));

    internal static string[] Run(Project[] projects, Project active, string journal, CancellationToken token)
    {
        lock (Sync)
        {
            List<string> warnings = [];
            try
            {
                if (ReadState(journal) is { } state)
                    Recover(projects, journal, state, token);
            }
            catch (Exception error) when (IsMigrationError(error))
            {
                return [error.Message];
            }

            ReferenceRootCheck? check = null;
            foreach (var root in active.Roots.Where(root => root.Enabled))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!HasLegacyFolder(active.Id, root))
                        continue;
                    check ??= ReferenceRootCheck.Inspect(active, token, projects: projects);
                    check.RequireArchive(root.Id);
                    Migrate(projects, active, root, journal, token);
                }
                catch (Exception error) when (IsMigrationError(error))
                {
                    warnings.Add(UiText.Format("ArchiveMigrationFailed", root.ArchivePath, error.Message));
                    if (Path.Exists(journal))
                        break;
                }
            }
            return warnings.ToArray();
        }
    }

    internal static void RequireReady(Guid projectId, ImageRoot root, string? journal = null)
    {
        if (ReadState(journal ?? WorkspacePaths.ArchiveMigrationPath) is { } state &&
            ((state.ProjectId == projectId && state.RootId == root.Id) ||
             WorkspacePaths.Overlap(state.ArchivePath, root.ArchivePath) || WorkspacePaths.Overlap(BackupPath(state.ArchivePath), root.ArchivePath)))
            throw new IOException(UiText.Format("ArchiveMigrationRequired", root.ArchivePath));
        if (HasLegacyFolder(projectId, root))
            throw new IOException(UiText.Format("ArchiveMigrationRequired", root.ArchivePath));
    }

    private static bool HasLegacyFolder(Guid projectId, ImageRoot root)
    {
        string legacy = LegacyPath(root.ArchivePath, projectId, root.Id);
        string project = Path.GetDirectoryName(legacy)!;
        return ArchiveDirectory.HasDirectory(root.ArchivePath) && ArchiveDirectory.RequireManagedDirectory(project) &&
            !ArchiveLabels.IsLabelFolder(project) && ArchiveDirectory.RequireManagedDirectory(legacy);
    }

    private static void Migrate(Project[] projects, Project project, ImageRoot root, string journal, CancellationToken token)
    {
        string archive = root.ArchivePath;
        string backup = BackupPath(archive);
        if (Path.Exists(backup))
            throw new IOException(UiText.Format("ArchiveMigrationBackupExists", backup));

        var backupRoot = root with { ArchivePath = backup };
        var backupProject = project with { Roots = project.Roots.Select(item => item.Id == root.Id ? backupRoot : item).ToArray() };
        var referenceCheck = ReferenceRootCheck.Inspect(backupProject, token, projects: projects);
        referenceCheck.RequireArchive(root.Id);

        string journalFolder = Path.GetDirectoryName(journal)!;
        string storage = ArchiveDirectory.ResolvePhysicalPath(journalFolder, token, allowMissing: true);
        if (WorkspacePaths.Overlap(ArchiveDirectory.ResolvePhysicalPath(archive, token), storage) ||
            WorkspacePaths.Overlap(ArchiveDirectory.ResolvePhysicalPath(backup, token, allowMissing: true), storage))
            throw new IOException(UiText.Format("ArchiveMigrationOverlapsApplicationData", archive));

        ArchiveDirectory.RequireManagedDirectory(archive);
        string parent = ArchiveDirectory.ResolveExistingPath(Path.GetDirectoryName(archive)!);
        string source = Path.Combine(parent, Path.GetFileName(archive));
        string target = Path.Combine(parent, Path.GetFileName(backup));
        using var pinnedParent = VerifiedFile.OpenDirectory(parent, parent, pin: true);
        using var directory = VerifiedFile.OpenDirectory(source, parent, forMove: true);
        var contentsStamp = DirectoryStamp(LegacyPath(source, project.Id, root.Id), parent);
        if (directory.Stamp.Volume != contentsStamp.Volume)
            throw new IOException(UiText.Format("ArchiveMigrationCannotRenameRoot", archive));
        var state = new State(project.Id, root.Id, archive, directory.Stamp, contentsStamp);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(journalFolder);
        SettingsStore.SaveAtomic(journal, expected: null, JsonSerializer.SerializeToUtf8Bytes(state));
        try
        {
            Rename(directory, target);
            using var contents = VerifiedFile.OpenDirectory(LegacyPath(target, project.Id, root.Id), parent, state.Contents, forMove: true);
            // Moving the complete legacy root publishes the new directory and all its contents in one rename.
            Rename(contents, source);
        }
        catch (Exception error) when (IsMigrationError(error))
        {
            if (!Path.Exists(source) && Path.Exists(target))
            {
                try { Rename(directory, source); }
                catch (Exception recovery) when (IsMigrationError(recovery))
                {
                    throw new IOException(UiText.Format("ArchiveMigrationRecoveryFailed", archive, backup, recovery.Message), error);
                }
            }
            if (Path.Exists(source) && !Path.Exists(target))
                File.Delete(journal);
            throw;
        }
        File.Delete(journal);
    }

    private static void Recover(Project[] projects, string journal, State state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!projects.Any(project => project.Id == state.ProjectId && project.Roots.Any(root => root.Id == state.RootId &&
            root.ArchivePath.Equals(state.ArchivePath, StringComparison.OrdinalIgnoreCase))))
            throw new IOException(UiText.Format("ArchiveMigrationRequired", state.ArchivePath));

        string parent = ArchiveDirectory.ResolveExistingPath(Path.GetDirectoryName(state.ArchivePath)!);
        string archive = Path.Combine(parent, Path.GetFileName(state.ArchivePath));
        string backup = Path.Combine(parent, Path.GetFileName(BackupPath(state.ArchivePath)));
        try
        {
            using var pinnedParent = VerifiedFile.OpenDirectory(parent, parent, pin: true);
            if (Path.Exists(backup))
            {
                if (Path.Exists(archive))
                {
                    using var original = VerifiedFile.OpenDirectory(backup, parent, state.Original);
                    using var current = VerifiedFile.OpenDirectory(archive, parent, state.Contents);
                }
                else
                {
                    using var original = VerifiedFile.OpenDirectory(backup, parent, state.Original, forMove: true);
                    using (VerifiedFile.OpenDirectory(LegacyPath(backup, state.ProjectId, state.RootId), parent, state.Contents)) { }
                    Rename(original, archive);
                }
            }
            else
            {
                using var original = VerifiedFile.OpenDirectory(archive, parent, state.Original);
                using var contents = VerifiedFile.OpenDirectory(LegacyPath(archive, state.ProjectId, state.RootId), parent, state.Contents);
            }
            File.Delete(journal);
        }
        catch (Exception error) when (IsMigrationError(error))
        {
            throw new IOException(UiText.Format("ArchiveMigrationRecoveryFailed", state.ArchivePath, BackupPath(state.ArchivePath), error.Message), error);
        }
    }

    private static FileStamp DirectoryStamp(string path, string parent)
    {
        using var directory = VerifiedFile.OpenDirectory(path, parent);
        return directory.Stamp;
    }

    private static void Rename(VerifiedFile source, string destination)
    {
        if (!source.TryRename(destination))
            throw new IOException(UiText.Format("ArchiveMigrationCannotRenameRoot", destination));
    }

    private static State? ReadState(string journal)
    {
        byte[]? bytes = SettingsStore.ReadBytes(journal);
        if (bytes is null)
            return null;
        try
        {
            if (JsonSerializer.Deserialize<State>(bytes) is { ProjectId: var project, RootId: var root, ArchivePath: { Length: > 0 } path } state &&
                project != Guid.Empty && root != Guid.Empty && WorkspacePaths.Normalize(path) == path)
                return state;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { }
        throw new IOException(UiText.Format("ArchiveMigrationInvalidJournal", journal));
    }

    private static bool IsMigrationError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
