using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HandpickerStudio;

internal static class ArchiveDirectory
{
    internal const string CheckpointOwnerFileName = "_checkpoint.json";
    internal const string UnassignedFolderName = "_Unclassified";
    internal const string UnmatchedFolderName = "$$$";

    internal static bool IsUnassignedFolder(string name) =>
        name.Equals(UnassignedFolderName, StringComparison.OrdinalIgnoreCase) || name == UnmatchedFolderName;

    public static string GetPath(Guid projectId, ImageRoot root) =>
        Path.Combine(root.ArchivePath, projectId.ToString("N"), root.Id.ToString("N"));

    public static void EnsureExists(ImageRoot root, string archivePath, CancellationToken token)
    {
        // An archive base can be a mapped drive or a link. Compare the resolved locations
        // before creating anything, and keep links out of Studio's own namespace.
        if (WorkspacePaths.Overlap(ResolvePhysicalPath(root.OutputPath, token), ResolvePhysicalPath(root.ArchivePath, token, allowMissing: true)))
            throw new IOException(UiText.Get("OutputAndArchivePointToOverlappingLocations"));

        RequireManagedDirectory(Path.GetDirectoryName(archivePath)!);
        RequireManagedDirectory(archivePath);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(archivePath);
    }

    public static bool RequireManagedDirectory(string path)
    {
        if (GetAttributes(path) is not { } attributes)
            return false;
        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(UiText.Format("CouldNotUseTheManagedArchiveFolder", path));
        return true;
    }

    public static string ResolvePath(string path, CancellationToken token = default) => ResolvePath(path, token, ResolveExistingPath);

    internal static string ResolvePhysicalPath(string path, CancellationToken token, bool allowMissing = false)
    {
        if (allowMissing)
            return ResolvePath(path, token, directory => ResolvePhysicalDirectory(directory).PhysicalPath);

        return ResolvePhysicalLocation(path, token).PhysicalPath;
    }

    internal static (string PhysicalPath, string? LocalSharePath) ResolvePhysicalLocation(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.GetAttributes(path).HasFlag(FileAttributes.Directory))
            throw new IOException(UiText.Format("ThisPathIsNotAFolder", path));

        return ResolvePhysicalDirectory(path);
    }

    internal static bool MayRequireCopy(string source, string destination)
    {
        try
        {
            string sourcePath = ResolvePath(source, CancellationToken.None, ResolveStoragePath);
            string destinationPath = ResolvePath(destination, CancellationToken.None, ResolveStoragePath);
            return !SameStorageRoot(sourcePath, destinationPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // When a share is offline, the configured drive/share names are only a hint.
            return !SameStorageRoot(source, destination);
        }
    }

    private static bool SameStorageRoot(string source, string destination) =>
        string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase);

    private static string ResolvePath(string path, CancellationToken token, Func<string, string> resolveExisting)
    {
        var missing = new Stack<string>();
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            token.ThrowIfCancellationRequested();
            if (GetAttributes(directory.FullName) is { } attributes)
            {
                if (!attributes.HasFlag(FileAttributes.Directory))
                    throw new IOException(UiText.Format("ThisPathIsNotAFolder", directory.FullName));

                return Path.TrimEndingDirectorySeparator(Path.Combine([resolveExisting(directory.FullName), .. missing]));
            }
            missing.Push(directory.Name);
        }

        throw new DirectoryNotFoundException(UiText.Format("CouldNotResolveTheFolderLocation", path));
    }

    private static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException) { return null; }
    }

    public static string ResolveExistingPath(string path) => ResolveExistingPath(path, identifyVolume: false);

    private static string ResolveStoragePath(string path) => ResolveExistingPath(path, identifyVolume: true);

    private static (string PhysicalPath, string? LocalSharePath) ResolvePhysicalDirectory(string path)
    {
        string resolved = Path.TrimEndingDirectorySeparator(ResolveStoragePath(path));
        if (LocalSmbShare.GetLocalPath(resolved) is not { } local)
            return (resolved, null);

        try { return (Path.TrimEndingDirectorySeparator(ResolveStoragePath(local)), local); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (resolved, null); }
    }

    private static string ResolveExistingPath(string path, bool identifyVolume)
    {
        const uint OpenDirectory = 0x02000000;
        using var handle = CreateFile(WorkspacePaths.ForNativeFileApi(path), 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, OpenDirectory, IntPtr.Zero);
        if (handle.IsInvalid)
            throw ResolutionError(path);

        const uint volumeNameGuid = 1;
        if (!identifyVolume)
            return ResolveHandlePath(handle, path);

        return ReadHandlePath(handle, volumeNameGuid) ?? ResolveMappedDrive(ResolveHandlePath(handle, path));
    }

    private static string ResolveMappedDrive(string path)
    {
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.Length < 7 || path[5] != ':')
            return path;

        var remote = new StringBuilder(512);
        int length = remote.Capacity;
        int status = WNetGetConnection(path[4..6], remote, ref length);
        const int MoreData = 234;
        if (status == MoreData)
        {
            remote.EnsureCapacity(length);
            status = WNetGetConnection(path[4..6], remote, ref length);
        }

        string share = remote.ToString();
        return status == 0 && share.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + share[2..].TrimEnd('\\') + path[6..]
            : path;
    }

    public static string ResolveHandlePath(SafeFileHandle handle, string path) =>
        ReadHandlePath(handle, 0) ?? throw ResolutionError(path);

    private static string? ReadHandlePath(SafeFileHandle handle, uint flags)
    {
        var buffer = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, flags);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, flags);
        }
        return length == 0 || length >= buffer.Capacity ? null : buffer.ToString();
    }

    private static IOException ResolutionError(string path) =>
        new(UiText.Format("CouldNotResolveTheActualFolder", path), new Win32Exception(Marshal.GetLastWin32Error()));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint attributes, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
}
