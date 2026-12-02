using System.Diagnostics;

namespace HandpickerStudio;

internal enum ArchiveProgressStage
{
    Scanning, Checking, Rescanning, Moving, CleaningFolders,
    ScanningRestoreFolders, CheckingRestoreImages, Restoring, CleaningRestoreFolders
}

internal readonly record struct ArchiveProgress(ArchiveProgressStage Stage, int Processed = 0, int Total = 0, int Moved = 0)
{
    internal static Action<ArchiveProgress> CreateReporter(Action<ArchiveProgress> show, bool interleaved = false)
    {
        IProgress<ArchiveProgress> progress = new Progress<ArchiveProgress>(show);
        ArchiveProgressStage? lastStage = null;
        long lastReport = 0;
        return update =>
        {
            long now = Stopwatch.GetTimestamp();
            bool samePhase = lastStage == update.Stage || interleaved &&
                lastStage is ArchiveProgressStage.Checking or ArchiveProgressStage.Moving &&
                update.Stage is ArchiveProgressStage.Checking or ArchiveProgressStage.Moving;
            if (samePhase && update.Processed != update.Total &&
                Stopwatch.GetElapsedTime(lastReport, now) < TimeSpan.FromMilliseconds(150))
                return;
            lastStage = update.Stage;
            lastReport = now;
            progress.Report(update);
        };
    }
}
