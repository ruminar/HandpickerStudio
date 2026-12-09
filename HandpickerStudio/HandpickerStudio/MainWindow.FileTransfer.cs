using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HandpickerStudio;

public partial class MainWindow
{
    private (Point Origin, ImageEntry[] Images)? galleryDrag;
    private ImageTarget[] activeImageDrag = [];
    private ShellImageTransfer.Input? hoveredInput;
    private IDataObject? hoveredData;
    private string[] hoveredImages = [];
    private FolderLocation? hoveredFolder;
    private bool hoveredSameVolume;
    private FrameworkElement? highlightedDropTarget;

    public static readonly DependencyProperty IsFileDropTargetProperty = DependencyProperty.RegisterAttached(
        "IsFileDropTarget", typeof(bool), typeof(MainWindow), new FrameworkPropertyMetadata(false));

    public static bool GetIsFileDropTarget(DependencyObject element) => (bool)element.GetValue(IsFileDropTargetProperty);
    public static void SetIsFileDropTarget(DependencyObject element, bool value) => element.SetValue(IsFileDropTargetProperty, value);

    private ImageEntry[] SelectedGalleryFiles() => Gallery.SelectedItems.OfType<ImageEntry>().ToArray();

    private async void CopyGalleryFiles(object sender, RoutedEventArgs e) => await WriteGalleryClipboardAsync(cut: false);
    private async void CutGalleryFiles(object sender, RoutedEventArgs e) => await WriteGalleryClipboardAsync(cut: true);

    private async Task WriteGalleryClipboardAsync(bool cut)
    {
        if (!CanStartProjectFileOperation || viewModel.SelectedProject is not { } project || SelectedGalleryFiles() is not { Length: > 0 } images)
            return;
        if (await ImageClipboard.WriteAsync(project, images, cut) is { } warning && IsLoaded)
            ShowReport(UiText.Get(cut ? "CutImageFiles" : "Copy"), warning);
    }

    private void CopyGalleryFileNames(object sender, RoutedEventArgs e) =>
        CopyFileText(SelectedGalleryFiles(), image => image.Name);

    private void CopyGalleryFilePaths(object sender, RoutedEventArgs e) =>
        CopyFileText(SelectedGalleryFiles(), image => image.FullPath);

    private void CopyFileText(ImageEntry[] images, Func<ImageEntry, string> select)
    {
        if (images.Length == 0)
            return;
        try { ImageClipboard.CopyText(images.Select(select)); }
        catch (Exception error) when (IsOperationError(error)) { ShowReport(UiText.Get("Copy"), error.Message); }
    }

    private void SelectGalleryFileInExplorer(object sender, RoutedEventArgs e)
    {
        if (SelectedGalleryFiles() is [var image])
            SelectFileInExplorer(this, image);
    }

    internal static void SelectFileInExplorer(Window owner, ImageEntry image)
    {
        try { ShellImageTransfer.SelectInExplorer(image.FullPath); }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(owner, UiText.Get("SelectImageInExplorer"), error.Message);
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None && CanStartProjectFileOperation)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                Reload(this, e);
        }
    }

    private void GalleryFileKeys(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.A:
                    e.Handled = true;
                    Gallery.SelectAll();
                    break;
                case Key.C:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        CopyGalleryFiles(sender, e);
                    break;
                case Key.X:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        CutGalleryFiles(sender, e);
                    break;
                case Key.V when viewModel.SelectedFolder is { } folder:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        _ = PasteImagesAsync(folder);
                    break;
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F2)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                RenameGalleryFile(sender, e);
        }
    }

    private void FolderFileKeys(object sender, KeyEventArgs e)
    {
        if (sender is not TreeView { SelectedItem: FolderTreeNode { Location: { } folder } node })
            return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V)
        {
            e.Handled = true;
            if (!e.IsRepeat && node.Status.Length == 0)
                _ = PasteImagesAsync(folder);
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F2)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                _ = RunFolderMutationAsync(node, rename: true);
        }
    }

    private async void RenameGalleryFile(object sender, RoutedEventArgs e)
    {
        if (!CanStartProjectFileOperation || viewModel.SelectedProject is not { } project ||
            SelectedGalleryFiles() is not [var image])
            return;
        var folder = new FolderLocation(project.Id, image.Root, image.FromArchive, Path.GetDirectoryName(image.FullPath)!);
        var projects = viewModel.Projects;
        var cleanup = BeginCacheCleanup();
        var token = windowLifetime.Token;
        string title = UiText.Get("RenameImageFile");
        string stem = Path.GetFileNameWithoutExtension(image.Name);
        bool renamed = false;
        await RunOperation(title, () =>
        {
            var source = ImageOperations.Capture(project, image);
            var destination = ImageFileTransfer.CaptureDestination(project, projects, folder, token);
            string detail = image.FullPath + Environment.NewLine + Environment.NewLine +
                UiText.Get(image.FromArchive ? "RenameArchiveImageNotice" : "RenameOutputImageNotice");
            string? name = Dispatcher.Invoke(() => PromptName(title, UiText.Get("ImageFileName"), stem, title, detail));
            if (name is null || name == stem)
                return null;
            ImageFileTransfer.Rename(source, destination, name, cleanup, token);
            renamed = true;
            return null;
        }, reload: false, cleanup: cleanup, refreshViews: async () =>
        {
            if (renamed)
                await RefreshProjectViewsAsync(project.Id);
        });
    }

    private void GalleryImageDragPress(object sender, MouseButtonEventArgs e)
    {
        galleryDrag = null;
        if (!CanStartProjectFileOperation || e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is not DependencyObject input ||
            ItemsControl.ContainerFromElement(Gallery, input) is not ListBoxItem { DataContext: ImageEntry image } item)
            return;
        galleryDrag = (e.GetPosition(Gallery), item.IsSelected ? SelectedGalleryFiles() : [image]);
    }

    private async void GalleryImageDragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !CanStartProjectFileOperation ||
            galleryDrag is not { } request || viewModel.SelectedProject is not { } project ||
            !ReachedDragThreshold(request.Origin, e.GetPosition(Gallery)))
            return;
        galleryDrag = null;
        e.Handled = true;
        await DragImageFilesAsync(Gallery, project, request.Images, restoreGallerySelection: true);
    }

    private void GalleryImageDragRelease(object sender, MouseButtonEventArgs e) => galleryDrag = null;

    internal static bool ReachedDragThreshold(Point origin, Point current) =>
        Math.Abs(origin.X - current.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(origin.Y - current.Y) >= SystemParameters.MinimumVerticalDragDistance;

    internal async Task DragImageFilesAsync(DependencyObject sender, Project project, ImageEntry[] images, bool restoreGallerySelection = false)
    {
        Window owner = Window.GetWindow(sender) ?? this;
        try
        {
            var targets = await Task.Run(() => ImageFileTransfer.CaptureSelection(project, images));
            if (!owner.IsLoaded || Mouse.LeftButton != MouseButtonState.Pressed || !CanStartProjectFileOperation ||
                viewModel.SelectedProject?.Id != project.Id)
                return;
            var paths = targets.Select(target => target.Image.FullPath).ToArray();
            var data = ShellImageTransfer.CreateFiles(paths);
            if (restoreGallerySelection && !paths.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(SelectedGalleryFiles().Select(image => image.FullPath)))
            {
                Gallery.UnselectAll();
                foreach (var image in images)
                    if (Gallery.Items.Contains(image))
                        Gallery.SelectedItems.Add(image);
            }

            activeImageDrag = targets;
            try { DragDrop.DoDragDrop(sender, data, DragDropEffects.Copy | DragDropEffects.Move); }
            finally
            {
                activeImageDrag = [];
                ClearFileDrag();
            }
            if (!operationRunning && paths.Any(path => !File.Exists(path)))
            {
                await RefreshProjectViewsAsync(project.Id);
                if (owner is ImageViewerWindow viewer)
                    viewer.RefreshTransferredFiles(paths);
            }
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (owner.IsLoaded)
                ShowReport(owner, UiText.Get("ImageOperation"), error.Message);
        }
    }

    private void FileDragOver(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement surface)
            return;
        e.Effects = GetFileDropEffect(surface, e);
        var highlight = e.Effects == DragDropEffects.None ? null : surface;
        if (highlightedDropTarget != highlight)
        {
            if (highlightedDropTarget is { } previous)
                SetIsFileDropTarget(previous, false);
            if (highlight is not null)
                SetIsFileDropTarget(highlight, true);
            highlightedDropTarget = highlight;
        }
        e.Handled = true;
    }

    private void FileDragLeave(object sender, DragEventArgs e) => ClearFileDrag();

    private void ClearFileDrag()
    {
        if (highlightedDropTarget is { } previous)
            SetIsFileDropTarget(previous, false);
        highlightedDropTarget = null;
        hoveredFolder = null;
        hoveredData = null;
        hoveredInput = null;
        hoveredImages = [];
    }

    private DragDropEffects GetFileDropEffect(FrameworkElement surface, DragEventArgs e)
    {
        var folder = DropFolder(surface);
        if (folder is null || !CanWriteFileDestination(folder))
            return DragDropEffects.None;
        try
        {
            if (!ReferenceEquals(hoveredData, e.Data))
            {
                hoveredData = e.Data;
                hoveredInput = ShellImageTransfer.Read(e.Data);
                hoveredImages = ImageFileTransfer.ImagesOnly(hoveredInput.Paths);
                hoveredFolder = null;
            }
            if (hoveredImages.Length == 0)
                return DragDropEffects.None;
            if (hoveredFolder != folder)
            {
                hoveredFolder = folder;
                hoveredSameVolume = ImageFileTransfer.SameVolume(hoveredImages, folder.FullPath);
            }
            return ShellImageTransfer.ChooseDropEffect(e.AllowedEffects, e.KeyStates, hoveredSameVolume);
        }
        catch (Exception error) when (IsOperationError(error)) { return DragDropEffects.None; }
    }

    private FolderLocation? DropFolder(FrameworkElement surface) => ReferenceEquals(surface, Gallery)
        ? viewModel.SelectedFolder
        : surface.DataContext is FolderTreeNode { Status.Length: 0, Location: { } folder } ? folder : null;

    private bool CanWriteFileDestination(FolderLocation folder) =>
        CanStartProjectFileOperation && viewModel.SelectedProject is { } project && project.Id == folder.ProjectId &&
        folder.Root.Enabled && project.Roots.Contains(folder.Root);

    private async void DropImageFiles(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (sender is not FrameworkElement surface)
            return;
        var effect = GetFileDropEffect(surface, e);
        var input = hoveredInput;
        var folder = DropFolder(surface);
        ClearFileDrag();
        if (effect == DragDropEffects.None || input is null || folder is null)
            return;

        bool move = effect == DragDropEffects.Move;
        var known = activeImageDrag;
        // The receiver moves the files itself. A MOVE return value could make the source delete all items.
        e.Effects = move ? DragDropEffects.None : DragDropEffects.Copy;
        await TransferImageFilesAsync(folder, input, move, paste: false, known);
    }

    private async void PasteFolderFiles(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: FolderTreeNode { Status.Length: 0, Location: { } folder } })
            await PasteImagesAsync(folder);
    }

    private async Task PasteImagesAsync(FolderLocation folder)
    {
        if (!CanWriteFileDestination(folder))
            return;
        try
        {
            var input = ShellImageTransfer.ReadClipboard();
            if (ImageFileTransfer.ImagesOnly(input.Paths).Length != 0)
                await TransferImageFilesAsync(folder, input, input.Preferred == DragDropEffects.Move, paste: true,
                    ImageClipboard.GetCutTargets(input));
        }
        catch (Exception error) when (IsOperationError(error))
        {
            ShowReport(UiText.Get("PasteImageFiles"), error.Message);
        }
    }

    private async Task TransferImageFilesAsync(FolderLocation folder, ShellImageTransfer.Input input,
        bool move, bool paste, ImageTarget[] known)
    {
        if (!CanWriteFileDestination(folder) || viewModel.SelectedProject is not { } project)
            return;
        var projects = viewModel.Projects;
        var cleanup = move ? BeginCacheCleanup() : null;
        var confirm = ConfirmCopyOnce();
        var token = windowLifetime.Token;
        ImageFileTransfer.Result? result = null;
        await RunOperation(UiText.Get(paste ? "PasteImageFiles" : "ImageOperation"), () =>
        {
            var target = ImageFileTransfer.CaptureDestination(project, projects, folder, token);
            result = ImageFileTransfer.Execute(target, input.Paths, move, known, confirm, cleanup, token);
            return result.Summary(move);
        }, reload: false, cleanup: cleanup, refreshViews: async () =>
        {
            if (move && result is { } outcome)
            {
                if (paste && known.Length != 0)
                {
                    try { await ImageClipboard.CompleteCutAsync(input, known, outcome.Completed); }
                    catch (Exception error) when (IsOperationError(error)) { ShowReport(UiText.Get("PasteImageFiles"), error.Message); }
                }
                else
                    ShellImageTransfer.ReportMove(input, outcome.AllMoved(input.Paths.Length), paste);
            }
            if (result is not null)
                await RefreshProjectViewsAsync(project.Id);
        });
    }
}
