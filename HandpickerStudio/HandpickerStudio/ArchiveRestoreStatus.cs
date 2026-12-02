namespace HandpickerStudio;

internal sealed class ArchiveRestoreStatus
{
    private readonly Action<string?> display;
    private readonly bool returnToDefault;
    private string message = UiText.Get("RestoreReadingHistory");
    private string? waitingMessage;
    private bool reportsStopped;
    private bool finished;

    internal ArchiveRestoreStatus(Action<string?> display, bool returnToDefault = false)
    {
        this.display = display;
        this.returnToDefault = returnToDefault;
        Report = ArchiveProgress.CreateReporter(Update);
    }

    internal Action<ArchiveProgress> Report { get; }

    internal void Start() => display(message);

    internal bool Confirm(Func<bool> confirm)
    {
        SetWaiting(UiText.Get("RestoreWaitingForConfirmation"));
        try { return confirm(); }
        finally { SetWaiting(null); }
    }

    internal void ShowCopyConfirmation(bool waiting) =>
        SetWaiting(waiting ? UiText.Get("CommentArchiveWaitingForCopy") : null);

    internal void ShowCacheCleanup()
    {
        reportsStopped = true;
        display(UiText.Get("CommentArchiveCleaningCache"));
    }

    internal void ShowReload()
    {
        reportsStopped = true;
        display(UiText.Get("Scanning"));
    }

    internal void Finish()
    {
        if (finished)
            return;
        finished = true;
        reportsStopped = true;
        display(null);
    }

    private void Update(ArchiveProgress progress)
    {
        if (reportsStopped)
            return;
        message = progress.Stage switch
        {
            ArchiveProgressStage.IndexingRestoreHistory => UiText.Format("RestoreIndexingHistory", progress.Processed, progress.Total),
            ArchiveProgressStage.CheckingRestoreHistory => UiText.Format("RestoreCheckingHistory", progress.Processed, progress.Total),
            ArchiveProgressStage.Restoring => UiText.Format(returnToDefault ? "ReturningImagesToDefault" : "RestoreMovingImages",
                progress.Processed, progress.Total, progress.Moved),
            ArchiveProgressStage.CleaningRestoreFolders => UiText.Get("RestoreCleaningArchiveFolders"),
            _ => UiText.Get("RestoreReadingHistory")
        };
        if (waitingMessage is null)
            display(message);
    }

    private void SetWaiting(string? waiting)
    {
        waitingMessage = waiting;
        display(waitingMessage ?? message);
    }
}
