using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace HandpickerStudio;

internal static class ImageClipboard
{
    private static long latestRequest;
    private static (uint Sequence, ImageTarget[] Targets)? ownCut;

    internal readonly record struct Request(long Id, uint ClipboardSequence);

    internal static Request BeginRequest(uint clipboardSequence) => new(++latestRequest, clipboardSequence);

    internal static bool IsCurrent(Request request, uint clipboardSequence) =>
        request.Id == latestRequest && request.ClipboardSequence == clipboardSequence;

    internal static async Task<string?> WriteAsync(Project project, ImageEntry[] images, bool cut)
    {
        var request = BeginRequest(ShellImageTransfer.GetClipboardSequenceNumber());
        try
        {
            var data = await Task.Run(() => Prepare(project, images, cut));
            if (!IsCurrent(request, ShellImageTransfer.GetClipboardSequenceNumber()))
                return null;
            var paths = data.Targets.Select(target => target.Image.FullPath).ToArray();
            if (cut)
            {
                ShellImageTransfer.WriteCut(paths);
                ownCut = (ShellImageTransfer.GetClipboardSequenceNumber(), data.Targets);
            }
            else
            {
                ShellImageTransfer.WriteCopy(paths, data.Bitmap, data.Png);
                ownCut = null;
            }
            return data.Warning;
        }
        catch (Exception error) when (MainWindow.IsOperationError(error))
        {
            return IsCurrent(request, ShellImageTransfer.GetClipboardSequenceNumber()) ? error.Message : null;
        }
    }

    internal static ImageTarget[] GetCutTargets(ShellImageTransfer.Input input) =>
        ownCut is { } cut && cut.Sequence == input.ClipboardSequence && input.ClipboardSequence != 0 ? cut.Targets : [];

    internal static async Task CompleteCutAsync(ShellImageTransfer.Input input, ImageTarget[] targets, string[] completed)
    {
        if (!StillOwnsCut())
            return;

        var moved = completed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remaining = await Task.Run(() => targets.Where(target =>
            !moved.Contains(target.Image.FullPath) && ImageFileTransfer.IsOriginal(target)).ToArray());
        if (remaining.Length == targets.Length || !StillOwnsCut())
            return;
        ownCut = null;
        if (remaining.Length == 0)
            Clipboard.Clear();
        else
        {
            ShellImageTransfer.WriteCut(remaining.Select(target => target.Image.FullPath).ToArray());
            ownCut = (ShellImageTransfer.GetClipboardSequenceNumber(), remaining);
        }

        bool StillOwnsCut() => ownCut is { } cut && ReferenceEquals(cut.Targets, targets) &&
            input.ClipboardSequence == ShellImageTransfer.GetClipboardSequenceNumber();
    }

    internal static void CopyText(IEnumerable<string> values)
    {
        BeginRequest(ShellImageTransfer.GetClipboardSequenceNumber());
        Clipboard.SetText(string.Join(Environment.NewLine, values));
        ownCut = null;
    }

    private static (ImageTarget[] Targets, BitmapSource? Bitmap, byte[]? Png, string? Warning) Prepare(
        Project project, ImageEntry[] images, bool cut)
    {
        var targets = ImageFileTransfer.CaptureSelection(project, images);
        if (cut || targets is not [var target])
            return (targets, null, null, null);

        using var file = VerifiedFile.Open(target.Image.FullPath, target.RootPath, target.Stamp);
        using var input = file.OpenStream();
        try
        {
            var bitmap = ImagePreview.Decode(input, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var png = new MemoryStream();
            encoder.Save(png);
            return (targets, bitmap, png.ToArray(), null);
        }
        catch (Exception error) when (MainWindow.IsOperationError(error))
        {
            return (targets, null, null, UiText.Format("OnlyImageFileCopied", error.Message));
        }
    }
}
