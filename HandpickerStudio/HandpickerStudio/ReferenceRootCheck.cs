using System.IO;

namespace HandpickerStudio;

internal sealed record ReferenceRootConflict(Guid OutputId, Guid? OtherId, string Message)
{
    public bool Affects(Guid rootId) => rootId == OutputId || rootId == OtherId;
}

internal sealed class ReferenceRootCheck
{
    public List<ReferenceRootConflict> Conflicts { get; } = [];
    public Dictionary<Guid, string> OutputErrors { get; } = [];
    public Dictionary<Guid, string> ArchiveErrors { get; } = [];

    internal void RequireArchive(Guid rootId)
    {
        if (Conflicts.FirstOrDefault(item => item.Affects(rootId)) is { } conflict)
            throw new IOException(conflict.Message);
        if (ArchiveErrors.TryGetValue(rootId, out var error))
            throw new IOException(error);
    }

    public static ReferenceRootCheck Inspect(Project project, CancellationToken token, bool includeDisabledOutputs = false,
        Project[]? projects = null, bool validateArchiveLayout = false)
    {
        var check = new ReferenceRootCheck();
        var storage = new Dictionary<string, (string? PhysicalPath, string? Error)>(StringComparer.OrdinalIgnoreCase);
        var current = Locations(project).ToArray();
        var others = (projects ?? []).Where(other => other.Id != project.Id).SelectMany(Locations).ToArray();
        for (int index = 0; index < current.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var left = current[index];
            if (left.Root.Enabled && left.Archive)
            {
                string? error = Resolve(left.Path).Error;
                if (error is null && validateArchiveLayout)
                {
                    try { ArchiveMigration.RequireReady(project.Id, left.Root); }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                    { error = failure.Message; }
                }
                if (error is not null)
                    check.ArchiveErrors[left.Root.Id] = UiText.Format("CouldNotVerifyArchiveFor", left.Root.Name, left.Path, error);
            }
            if (!left.Archive && (left.Root.Enabled || includeDisabledOutputs))
            {
                try { ArchiveDirectory.ResolvePhysicalPath(left.Path, token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    check.OutputErrors[left.Root.Id] = UiText.Format("CouldNotVerifyOutputFor", left.Root.Name, left.Path, error.Message);
                }
                string cache = WorkspacePaths.CacheBase(project);
                if (Overlaps(left.Path, cache))
                    Add(left, null, $"cache {cache}");
            }
            for (int next = index + 1; next < current.Length; next++)
            {
                var right = current[next];
                if (!left.Archive && !right.Archive && !includeDisabledOutputs && (!left.Root.Enabled || !right.Root.Enabled))
                    continue;
                if (Overlaps(left.Path, right.Path))
                    Add(left, right.Root.Id, right.Description);
            }
            foreach (var right in others)
                if ((left.Archive || right.Archive) && Overlaps(left.Path, right.Path))
                    Add(left, null, right.Description);
        }
        return check;

        void Add(Location left, Guid? otherId, string right) => check.Conflicts.Add(new(left.Root.Id, otherId,
            UiText.Format("ReferenceLocationsOverlap2", left.Description, right)));

        bool Overlaps(string left, string right) => WorkspacePaths.Overlap(left, right) ||
            Resolve(left).PhysicalPath is { } first &&
            Resolve(right).PhysicalPath is { } second && WorkspacePaths.Overlap(first, second);

        (string? PhysicalPath, string? Error) Resolve(string path)
        {
            if (!storage.TryGetValue(path, out var result))
            {
                try { result = (ArchiveDirectory.ResolvePhysicalPath(path, token, allowMissing: true), null); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    result = (null, error.Message);
                }
                storage.Add(path, result);
            }
            return result;
        }
    }

    private static IEnumerable<Location> Locations(Project project)
    {
        foreach (var root in project.Roots)
        {
            yield return new(project.Name, root, false);
            yield return new(project.Name, root, true);
        }
    }

    private sealed record Location(string ProjectName, ImageRoot Root, bool Archive)
    {
        internal string Path => Archive ? Root.ArchivePath : Root.OutputPath;
        internal string Description => $"{ProjectName} / {Root.Name} · {(Archive ? "Archive" : "Output")} {Path}";
    }
}
