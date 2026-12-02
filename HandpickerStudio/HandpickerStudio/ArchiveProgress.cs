using System.Diagnostics;

namespace HandpickerStudio;

internal enum ArchiveProgressStage
{
    Scanning, Checking, Rescanning, Moving, CleaningFolders,
    ReadingRestoreHistory, IndexingRestoreHistory, CheckingRestoreHistory, Restoring, CleaningRestoreFolders
}

internal readonly record struct ArchiveProgress(ArchiveProgressStage Stage, int Processed = 0, int Total = 0, int Moved = 0)
{
    internal static Action<ArchiveProgress> CreateReporter(Action<ArchiveProgress> show)
    {
        IProgress<ArchiveProgress> progress = new Progress<ArchiveProgress>(show);
        ArchiveProgressStage? lastStage = null;
        long lastReport = 0;
        return update =>
        {
            long now = Stopwatch.GetTimestamp();
            if (lastStage == update.Stage && update.Processed != update.Total &&
                Stopwatch.GetElapsedTime(lastReport, now) < TimeSpan.FromMilliseconds(150))
                return;
            lastStage = update.Stage;
            lastReport = now;
            progress.Report(update);
        };
    }
}
