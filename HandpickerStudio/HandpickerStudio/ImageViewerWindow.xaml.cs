using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HandpickerStudio;

public partial class ImageViewerWindow : Window
{
    private readonly List<ImageEntry> images;
    private readonly Project project;
    private readonly Checkpoint? checkpoint;
    private readonly PreviewCache? galleryCache;
    private readonly bool readOnly;
    private int currentIndex;
    private int wheelRemainder;
    private bool operationRunning;
    private (Point Origin, ImageEntry Image)? imageDrag;

    internal ImageViewerWindow(ImageEntry[] images, int startIndex, Project project, Checkpoint? checkpoint, PreviewCache? galleryCache,
        bool readOnly = false)
    {
        InitializeComponent();
        this.images = [.. images];
        this.project = project;
        this.checkpoint = checkpoint;
        this.galleryCache = galleryCache;
        this.readOnly = readOnly;
        Preview.PreviewLoaded += (_, _) =>
        {
            if (previousPlacement.HasValue && WindowState == WindowState.Normal)
                FitExpandedView();
        };
        ShowAt(startIndex);
    }

    internal bool ImagesChanged { get; private set; }

    private void ShowAt(int index)
    {
        if (index < 0 || index >= images.Count)
            return;

        currentIndex = index;
        var image = images[index];
        Title = $"{image.Name} · HandpickerStudio";
        ImageName.Text = $"{image.Name} ({index + 1}/{images.Count})";
        ImagePath.Text = image.FullPath;
        ImagePath.ToolTip = image.FullPath;
        Preview.FilePath = image.FullPath;
        UpdateNavigationButtons();
    }

    private void UpdateNavigationButtons()
    {
        PreviousButton.IsEnabled = !operationRunning && currentIndex > 0;
        NextButton.IsEnabled = !operationRunning && currentIndex < images.Count - 1;
    }

    private void MoveTo(int index)
    {
        if (!operationRunning)
            ShowAt(index);
    }

    private void Previous(object sender, RoutedEventArgs e) => MoveTo(currentIndex - 1);

    private void Next(object sender, RoutedEventArgs e) => MoveTo(currentIndex + 1);

    private void NavigateWithKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.C or Key.X)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                if (e.Key == Key.C)
                    CopyCurrentFile(sender, e);
                else
                    CutCurrentFile(sender, e);
            }
            return;
        }
        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                RecycleCurrent(sender, e);
            return;
        }
        if (e.Key is not (Key.Left or Key.Right))
            return;
        e.Handled = true;
        MoveTo(currentIndex + (e.Key == Key.Left ? -1 : 1));
    }

    private void NavigateWithWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (operationRunning || images.Count == 0)
            return;

        const int WheelDelta = 120;
        wheelRemainder += e.Delta;
        int steps = wheelRemainder / WheelDelta;
        wheelRemainder %= WheelDelta;
        int index = Math.Clamp(currentIndex - steps, 0, images.Count - 1);
        if (index != currentIndex)
            ShowAt(index);
    }

    private void PrepareMenu(object sender, ContextMenuEventArgs e)
    {
        ViewerRecycle.IsEnabled = !readOnly && !operationRunning && images.Count > 0;
        ViewerThumbnail.IsEnabled = ViewerRecycle.IsEnabled && checkpoint is not null && images[currentIndex].CheckpointPath is not null;
    }

    private void ConfirmClose(object? sender, CancelEventArgs e) => e.Cancel = operationRunning;

    private async void CopyCurrentFile(object sender, RoutedEventArgs e) => await WriteCurrentClipboardAsync(cut: false);
    private async void CutCurrentFile(object sender, RoutedEventArgs e) => await WriteCurrentClipboardAsync(cut: true);

    private async Task WriteCurrentClipboardAsync(bool cut)
    {
        if (!operationRunning && images.Count != 0 &&
            await ImageClipboard.WriteAsync(project, [images[currentIndex]], cut) is { } warning && IsLoaded)
            MessageBox.Show(this, warning, UiText.Get(cut ? "CutImageFiles" : "Copy"));
    }

    private void CopyCurrentFileName(object sender, RoutedEventArgs e) => CopyCurrentFileText(image => image.Name);
    private void CopyCurrentFilePath(object sender, RoutedEventArgs e) => CopyCurrentFileText(image => image.FullPath);

    private void CopyCurrentFileText(Func<ImageEntry, string> select)
    {
        if (images.Count == 0)
            return;
        try { ImageClipboard.CopyText([select(images[currentIndex])]); }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { MessageBox.Show(this, error.Message, UiText.Get("Copy")); }
    }

    private void SelectCurrentFileInExplorer(object sender, RoutedEventArgs e)
    {
        if (images.Count != 0)
            MainWindow.SelectFileInExplorer(this, images[currentIndex]);
    }

    private void ImageDragPress(object sender, MouseButtonEventArgs e) =>
        imageDrag = !operationRunning && images.Count != 0 && e.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None
            ? (e.GetPosition(ImageViewport), images[currentIndex])
            : null;

    private async void ImageDragMove(object sender, MouseEventArgs e)
    {
        if (operationRunning || e.LeftButton != MouseButtonState.Pressed || imageDrag is not { } drag ||
            Owner is not MainWindow main || !MainWindow.ReachedDragThreshold(drag.Origin, e.GetPosition(ImageViewport)))
            return;
        imageDrag = null;
        e.Handled = true;
        await main.DragImageFilesAsync(ImageViewport, project, [drag.Image]);
    }

    internal void RefreshTransferredFiles(string[] paths)
    {
        if (images.Count == 0)
            return;
        var removed = paths.Where(path => !File.Exists(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (images.RemoveAll(image => removed.Contains(image.FullPath)) == 0)
            return;
        if (images.Count == 0)
            Close();
        else
            ShowAt(Math.Min(currentIndex, images.Count - 1));
    }

    private async void RecycleCurrent(object sender, RoutedEventArgs e)
    {
        if (readOnly || operationRunning || images.Count == 0)
            return;

        int removing = currentIndex;
        ImageEntry image = images[removing];
        if (!MainWindow.ConfirmImageRecycle(this, [image]))
            return;
        await RunAsync(async () =>
        {
            string? warning = await RecycleBin.RunOnSta(() =>
            {
                var target = ImageOperations.Capture(project, image);
                if (galleryCache is null)
                {
                    ImageOperations.Recycle(target);
                    return null;
                }
                var cleanup = new PreviewCache.RemovalBatch(galleryCache);
                cleanup.AfterRemoving(image.FullPath, () => ImageOperations.Recycle(target));
                return cleanup.Complete();
            });

            ImagesChanged = true;
            images.RemoveAt(removing);
            if (images.Count > 0)
                ShowAt(Math.Min(removing, images.Count - 1));
            if (warning is not null)
                MessageBox.Show(this, warning, UiText.Get("ImageCache"));
        });
        if (images.Count == 0)
            Close();
    }

    private async void SetCurrentThumbnail(object sender, RoutedEventArgs e)
    {
        if (operationRunning || checkpoint is null || images.Count == 0 || images[currentIndex].CheckpointPath is null)
            return;
        ImageEntry image = images[currentIndex];
        await RunAsync(async () =>
        {
            string path = await Task.Run(() => ImageOperations.SetThumbnail(ImageOperations.Capture(project, image), checkpoint));
            MessageBox.Show(this, UiText.Format("Saved", Environment.NewLine, path), UiText.Get("Thumbnail"));
        });
    }

    private async Task RunAsync(Func<Task> operation)
    {
        operationRunning = true;
        Preview.Focus();
        UpdateNavigationButtons();
        try { await operation(); }
        catch (Exception error) when (MainWindow.IsOperationError(error))
        {
            MessageBox.Show(this, error.Message, UiText.Get("ImageOperation"));
        }
        finally
        {
            operationRunning = false;
            UpdateNavigationButtons();
            if (IsActive)
                Preview.Focus();
        }
    }
}
