using System.IO;

namespace HandpickerStudio;

internal sealed partial class MainViewModel
{
    private FolderLocation? selectedFolder;
    private ImageEntry[] folderImages = [];
    private string folderWarning = "";
    private CancellationTokenSource? folderLoad;

    internal FolderLocation? SelectedFolder => selectedFolder;
    public bool IsShowingFolder => selectedFolder is not null;
    public bool CanChooseGallerySources => !IsShowingFolder && selectedProject?.IsIndependent != true;
    public bool IncludeSubfolders { get; private set; }
    public bool IsLoadingFolder => folderLoad is not null;

    internal async Task SelectFolderAsync(FolderLocation folder)
    {
        if (selectedProject is not { } project || project.Id != folder.ProjectId || !project.Roots.Contains(folder.Root) || !folder.Root.Enabled)
            return;

        selectedCheckpoint = null;
        showingUnresolved = false;
        if (selectedFolder != folder)
        {
            selectedFolder = folder;
            NotifyFolderScope();
        }
        await ReloadFolderAsync();
    }

    internal async Task ChangeIncludeSubfoldersAsync(bool include)
    {
        if (IncludeSubfolders == include)
            return;
        IncludeSubfolders = include;
        Changed(nameof(IncludeSubfolders));
        Changed(nameof(GalleryScopeCaption));
        await ReloadFolderAsync();
    }

    internal async Task ReloadFolderAsync()
    {
        if (selectedFolder is not { } folder || selectedProject is not { } project || project.Id != folder.ProjectId)
            return;

        folderLoad?.Cancel();
        using var load = new CancellationTokenSource();
        folderLoad = load;
        folderImages = [];
        folderWarning = "";
        bool include = IncludeSubfolders;
        var projects = Projects;
        NotifyFolderActivity();
        await UpdateGalleryAsync();

        try
        {
            var result = await Task.Run(() =>
            {
                if (folder.FromArchive)
                    ReferenceRootCheck.Inspect(project, load.Token, projects: projects).RequireArchive(folder.Root.Id);
                return FolderBrowser.ReadImages(folder, include, load.Token);
            }, load.Token);
            if (ReferenceEquals(folderLoad, load) && !load.IsCancellationRequested)
            {
                folderImages = result.Images;
                folderWarning = string.Join(Environment.NewLine, result.Warnings);
                await UpdateGalleryAsync();
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ReferenceEquals(folderLoad, load))
                folderWarning = UiText.Format("FolderViewCannotRead", folder.FullPath, error.Message);
        }
        finally
        {
            if (ReferenceEquals(folderLoad, load))
            {
                folderLoad = null;
                NotifyFolderActivity();
            }
        }
    }

    private void ClearFolderSelection()
    {
        if (selectedFolder is null)
            return;
        folderLoad?.Cancel();
        folderLoad = null;
        selectedFolder = null;
        folderImages = [];
        folderWarning = "";
        NotifyFolderScope();
        NotifyFolderActivity();
    }

    private void NotifyFolderScope()
    {
        Changed(nameof(SelectedFolder));
        Changed(nameof(IsShowingFolder));
        Changed(nameof(CanChooseGallerySources));
        Changed(nameof(ShowArchiveMarks));
        Changed(nameof(GalleryScopeCaption));
    }

    private void NotifyFolderActivity()
    {
        Changed(nameof(IsLoadingFolder));
        Changed(nameof(CanInteractWithGallery));
        Changed(nameof(EmptyGalleryMessage));
        NotifyGalleryActivity();
        NotifyWarnings();
    }
}
