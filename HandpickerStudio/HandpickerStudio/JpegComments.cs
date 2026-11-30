using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace HandpickerStudio;

internal static class JpegComments
{
    private const int MaximumCommentBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool IsJpeg(string path) => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";

    public static bool Matches(string? comment, string[] terms) => comment is not null &&
        terms.All(term => comment.Contains(term, StringComparison.OrdinalIgnoreCase));

    public static string? ReadImage(Project project, ImageEntry image, CancellationToken token, PreviewCache? cache = null)
    {
        if (!IsJpeg(image.FullPath))
            return null;
        token.ThrowIfCancellationRequested();
        var today = DateOnly.FromDateTime(DateTime.Today);
        ImageVersion? cacheVersion = cache is not null && image.ContentVersion is { } version &&
            version.Modified < DateTime.Today.ToUniversalTime().Ticks &&
            (image.FromArchive || ArchiveHistory.LastBucket(image.RelativePath) is not { } day || day < today)
            ? version : null;
        if (cacheVersion is { } scanned && cache!.TryReadComment(image.FullPath, scanned, stamp: null, out var cachedComment))
            return cachedComment;

        using var file = VerifiedFile.Open(image.FullPath, ImageOperations.GetImageRoot(project, image));
        string? comment = Read(file, token);
        if (cacheVersion is { } current && current.Matches(file.Stamp))
            cache!.StoreComment(image.FullPath, current, file.Stamp, comment, token);
        return comment;
    }

    public static string? Read(VerifiedFile file, CancellationToken token)
    {
        using var stream = file.OpenStream();
        return Read(stream, token);
    }

    internal static string? Read(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long length = stream.Length;
        if (length < 6 || stream.ReadByte() != 0xff || stream.ReadByte() != 0xd8)
            throw InvalidJpeg();

        // Both supported savers finish the file with EOI. A header alone can belong to an in-progress write.
        stream.Position = length - 2;
        if (stream.ReadByte() != 0xff || stream.ReadByte() != 0xd9)
            throw InvalidJpeg();
        stream.Position = 2;

        var comments = new StringBuilder();
        int commentBytes = 0;
        Span<byte> segmentLength = stackalloc byte[2];
        while (stream.Position < length - 2)
        {
            token.ThrowIfCancellationRequested();
            if (stream.ReadByte() != 0xff)
                throw InvalidJpeg();
            int marker;
            do { marker = stream.ReadByte(); } while (marker == 0xff && stream.Position < length - 2);
            if (marker is <= 0 or 0xd8 or 0xd9 or >= 0xd0 and <= 0xd7 or 0xff)
                throw InvalidJpeg();
            if (marker == 0x01)
                continue;

            stream.ReadExactly(segmentLength);
            int size = BinaryPrimitives.ReadUInt16BigEndian(segmentLength) - 2;
            if (size < 0 || size > length - 2 - stream.Position)
                throw InvalidJpeg();
            if (marker == 0xda)
                return comments.Length == 0 ? null : comments.ToString();
            if (marker != 0xfe)
            {
                stream.Seek(size, SeekOrigin.Current);
                continue;
            }

            commentBytes += size;
            if (commentBytes > MaximumCommentBytes)
                throw InvalidJpeg();
            byte[] bytes = new byte[size];
            stream.ReadExactly(bytes);
            string comment = Utf8.GetString(bytes).TrimStart('\ufeff').TrimEnd('\0');
            if (comment.Length == 0)
                continue;
            if (comments.Length > 0)
                comments.AppendLine();
            comments.Append(comment);
        }
        throw InvalidJpeg();
    }

    internal static bool IsReadError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException;

    private static InvalidDataException InvalidJpeg() => new(UiText.Get("JpegCommentInvalid"));
}
