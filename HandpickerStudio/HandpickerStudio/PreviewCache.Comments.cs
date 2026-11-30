using System.IO;
using System.Text;

namespace HandpickerStudio;

public sealed partial class PreviewCache
{
    private const string CommentExtension = ".comment.txt";
    private const int MaximumCommentCacheBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding CommentEncoding = new(false, true);

    internal bool TryReadComment(string path, ImageVersion version, FileStamp? stamp, out string? comment)
    {
        comment = null;
        try
        {
            if (stopped || ProjectDirectory(create: false) is not { } directory)
                return false;
            string file = Path.Combine(directory, CommentKey(path, version) + CommentExtension);
            return TryReadCommentFile(file, directory, stamp, out comment);
        }
        catch (Exception error) when (IsCacheError(error)) { return false; }
    }

    internal void StoreComment(string path, ImageVersion version, FileStamp stamp, string? comment, CancellationToken token) =>
        TryStore(path, version, CommentKey(path, version), CommentExtension, stream => WriteComment(stream, stamp, comment), token);

    private static string CommentKey(string path, ImageVersion version) =>
        CacheKey(path, Hash(FormattableString.Invariant($"comment-v1\n{version.Length}\n{version.Created}\n{version.Modified}")));

    private static string CommentStampKey(FileStamp stamp) =>
        Hash(FormattableString.Invariant($"{stamp.Volume}\n{stamp.IdLow}\n{stamp.IdHigh}\n{stamp.Length}\n{stamp.LastWrite}"));

    private static bool TryReadCommentFile(string path, string directory, FileStamp? stamp, out string? comment)
    {
        comment = null;
        if (!IsRegular(path, directory: false))
            return false;

        using var entry = VerifiedFile.Open(path, directory);
        // The first two lines contain the source identity and a checksum. The remaining text is the original comment.
        const int headerLength = 130;
        if (entry.Stamp.Length < headerLength || entry.Stamp.Length > MaximumCommentCacheBytes)
            return false;
        using var stream = entry.OpenStream();
        var bytes = new byte[(int)entry.Stamp.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            return false;
        string text = CommentEncoding.GetString(bytes);
        if (text.Length < headerLength || text[64] != '\n' || text[129] != '\n')
            return false;

        string sourceKey = text[..64];
        if (stamp is { } expected && sourceKey != CommentStampKey(expected))
            return false;
        string payload = text[headerLength..];
        if (!text.AsSpan(65, 64).SequenceEqual(Hash(sourceKey + "\n" + payload)))
            return false;
        comment = payload.Length == 0 ? null : payload;
        return true;
    }

    private static void WriteComment(Stream stream, FileStamp stamp, string? comment)
    {
        string sourceKey = CommentStampKey(stamp);
        string checksum = Hash(sourceKey + "\n" + comment);
        using var writer = new StreamWriter(stream, CommentEncoding, leaveOpen: true);
        writer.Write(sourceKey);
        writer.Write('\n');
        writer.Write(checksum);
        writer.Write('\n');
        writer.Write(comment);
    }

    private void TransferComment(string file, string directory, MovedImage destination)
    {
        if (!TryReadCommentFile(file, directory, destination.SourceStamp, out var comment))
            return;
        using var image = VerifiedFile.Open(destination.Path, destination.Root, destination.Stamp, forMove: true);
        var version = ImageVersion.Read(destination.Path);
        string key = CommentKey(destination.Path, version);
        if (!IsRegular(Path.Combine(directory, key + CommentExtension), directory: false))
            WriteCacheFile(directory, key, CommentExtension, stream => WriteComment(stream, image.Stamp, comment), () => !stopped);
    }
}
