using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HandpickerStudio;

internal sealed record DisposalRecord(Guid Id, Guid ProjectId, string Key, string OriginalPath, string StagedPath, string Phase,
    FileStamp Stamp, string Machine, int ProcessId, long ProcessStarted, bool RememberForTransfer = false);

internal sealed class SuiteEvaluation : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly FileStream writerLock;
    private readonly string databasePath;
    private readonly string queuePath;
    private readonly string? outputCheckpointPath;
    private readonly string recordDirectory;
    private readonly string[] roots;
    private readonly JsonObject database;
    private readonly JsonObject statuses;
    private readonly Guid projectId;

    public static string ManifestPath(Project project) => Path.Combine(Path.GetDirectoryName(project.EvaluationPath)!, "checkpoint_studio.json");

    public static bool IsConfigured(Project project) => project.EvaluationPath.Length > 0 && File.Exists(ManifestPath(project));

    public SuiteEvaluation(Project project)
    {
        if (!IsConfigured(project))
            throw new IOException(UiText.Get("StartACompatibleVersionOfHandpickerSuiteBeforeChanging"));
        projectId = project.Id;
        databasePath = project.EvaluationPath;
        string dataPath = Path.GetDirectoryName(databasePath)!;
        recordDirectory = Path.Combine(dataPath, "checkpoint_studio_disposals");
        writerLock = Lock(Path.Combine(dataPath, "checkpoint_statuses.lock"));
        try
        {
            var manifest = ReadObject(ManifestPath(project));
            if (manifest["protocolVersion"]?.GetValue<int>() != 1 ||
                manifest["checkpointRoots"] is not JsonArray checkpointRoots || checkpointRoots.Count == 0 ||
                manifest["deleteQueuePath"]?.GetValue<string>() is not { } queue || !Path.IsPathFullyQualified(queue))
                throw new InvalidDataException(UiText.Get("CouldNotVerifyTheHandpickerSuiteIntegrationInformation"));
            roots = checkpointRoots.Select(item => WorkspacePaths.Normalize(item!.GetValue<string>())).ToArray();
            queuePath = queue;
            outputCheckpointPath = GetOutputCheckpointPath(queuePath);
            database = ReadObject(databasePath);
            if (database["version"]?.GetValue<int>() != 1 || database["statuses"] is not JsonObject entries)
                throw new InvalidDataException(UiText.Get("TheRatingsJSONFormatIsNotSupported"));
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, entry) in entries)
            {
                if (!keys.Add(key) || entry is not JsonObject || !ParseRating(entry["status"]?.GetValue<string>(), out _))
                    throw new InvalidDataException(UiText.Get("TheRatingsJSONContainsDuplicateOrInvalidRatings"));
            }
            statuses = entries;
        }
        catch
        {
            writerLock.Dispose();
            throw;
        }
    }

    public FileStamp VerifyCheckpoint(Checkpoint checkpoint)
    {
        checkpoint.RequireUniquePath();
        if (statuses.Any(item => item.Key.Equals(checkpoint.RelativePath, StringComparison.OrdinalIgnoreCase) &&
            item.Key != checkpoint.RelativePath))
            throw new IOException(UiText.Get("TheRatingKeyDiffersFromTheFilenameIn"));

        using var file = VerifiedFile.Open(checkpoint.FullPath, checkpoint.RootPath);
        int matches = 0;
        foreach (string root in AvailableCheckpointRoots())
        {
            string candidate = Path.Combine(root, checkpoint.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            FileAttributes attributes;
            try { attributes = File.GetAttributes(candidate); }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if (attributes.HasFlag(FileAttributes.Directory))
                continue;
            using var verified = VerifiedFile.Open(candidate, root);
            if (verified.Stamp != file.Stamp || ++matches > 1)
                throw new IOException(UiText.Get("TheSuiteRatingKeyPointsToMultipleCheckpoints"));
        }

        if (matches != 1)
            throw new IOException(UiText.Get("TheLocationDoesNotMatchTheSuiteCheckpoint"));
        return file.Stamp;
    }

    public Rating GetRating(string relativePath) =>
        ParseRating(statuses[relativePath]?["status"]?.GetValue<string>(), out Rating current) ? current : Rating.None;

    public string? ChangeRatings(Checkpoint[] checkpoints, Rating rating)
    {
        int updated = 0;
        List<string> failures = [];
        List<string> cancellations = [];
        foreach (var item in checkpoints)
        {
            try
            {
                if (UpdateCheckpointRating(item, rating))
                    updated++;
                if (rating != Rating.Delete)
                    cancellations.Add(item.RelativePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                failures.Add($"{item.RelativePath} {error.Message}");
            }
        }

        string? notice = SaveAndCancelReservations(updated > 0, cancellations, $"studio_status_changed_to_{RatingValue(rating)}");
        if (failures.Count == 0)
            return notice;
        if (notice is not null)
            failures.Add(notice);
        return UiText.Format("ChangedRatingsSomeRatingsCouldNotBeChanged", updated, Environment.NewLine, string.Join(Environment.NewLine, failures));
    }

    private bool UpdateCheckpointRating(Checkpoint checkpoint, Rating rating)
    {
        if (rating == Rating.Unavailable)
            throw new ArgumentException(UiText.Get("ThisRatingCannotBeAssigned"), nameof(rating));
        VerifyCheckpoint(checkpoint);
        RequireIdle(checkpoint.RelativePath);
        if (GetRating(checkpoint.RelativePath) == rating)
            return false;

        RequireSafeRating(checkpoint.RelativePath, rating);
        UpdateRating(checkpoint, rating);
        return true;
    }

    internal string? SaveImportedRatings(IReadOnlyCollection<RatingImportChange> matches, IReadOnlyCollection<DeletedCheckpoint> deleted,
        out int historyAdded)
    {
        historyAdded = DeletedCheckpointHistory.Remember(database, projectId, deleted);
        foreach (var match in matches)
            UpdateRating(match.Checkpoint, match.After);
        return SaveAndCancelReservations(matches.Count > 0 || historyAdded > 0,
            matches.Where(match => match.After != Rating.Delete).Select(match => match.Checkpoint.RelativePath),
            "studio_rating_imported");
    }

    internal void RequireSafeRating(string key, Rating rating)
    {
        if (rating == Rating.Delete && FindActiveReservation(key) is not null)
            throw new IOException(UiText.Get("AnEarlierDeletionReservationStillExistsReapplyThe"));
    }

    private void UpdateRating(Checkpoint checkpoint, Rating rating)
    {
        if (rating == Rating.None)
        {
            statuses.Remove(checkpoint.RelativePath);
            return;
        }

        var entry = statuses[checkpoint.RelativePath] as JsonObject ?? new JsonObject();
        entry["status"] = RatingValue(rating);
        entry["updated_at"] = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
        entry["ckpt_name_safe"] = checkpoint.SafeName;
        if (entry.Parent is null)
            statuses[checkpoint.RelativePath] = entry;
    }

    public void RequireIdle(string relativePath)
    {
        if (Pending().Any(record => record.Key.Equals(relativePath, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(UiText.Get("ThisCheckpointSRetirementIsIncompleteReviewThe"));
    }

    public bool IsOutsideCheckpointRoots(string path)
    {
        string resolved = ArchiveDirectory.ResolvePath(path);
        return AvailableCheckpointRoots().All(root => !WorkspacePaths.Overlap(ArchiveDirectory.ResolveExistingPath(root), resolved));
    }

    private IEnumerable<string> AvailableCheckpointRoots()
    {
        foreach (string root in roots)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // ComfyUI registers this CheckpointSave location even before a model has been saved there.
                if (error is FileNotFoundException or DirectoryNotFoundException &&
                    root.Equals(outputCheckpointPath, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(Path.GetDirectoryName(root)))
                    continue;
                throw new IOException(UiText.Format("CouldNotVerifyTheSuiteCheckpointSearchPath", root), error);
            }

            if (!attributes.HasFlag(FileAttributes.Directory))
                throw new IOException(UiText.Format("TheSuiteCheckpointSearchPathIsNotA", root));
            yield return root;
        }
    }

    private static string? GetOutputCheckpointPath(string queue)
    {
        // The existing Suite manifest locates the queue below ComfyUI's configured output directory.
        var scripts = Directory.GetParent(queue);
        if (scripts?.Parent?.Parent is not { } output ||
            !scripts.Name.Equals("delete_scripts", StringComparison.OrdinalIgnoreCase) ||
            !scripts.Parent!.Name.Equals("CheckpointHandpickerSuite", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(queue).Equals("checkpoint_delete_queue.jsonl", StringComparison.OrdinalIgnoreCase))
            return null;

        return Path.Combine(output.FullName, "checkpoints");
    }

    public DisposalRecord[] Pending()
    {
        ArchiveDirectory.RequireManagedDirectory(recordDirectory);
        if (!Directory.Exists(recordDirectory))
            return [];
        return Directory.EnumerateFiles(recordDirectory, "*.json").Select(path =>
        {
            var record = ReadObject(path).Deserialize<DisposalRecord>(JsonOptions);
            if (record is null || record.Id == Guid.Empty || record.Key is null || record.OriginalPath is null ||
                record.StagedPath is null || string.IsNullOrWhiteSpace(record.Machine) || record.Phase is not ("prepared" or "recycled") ||
                !Path.GetFileName(path).Equals(record.Id.ToString("N") + ".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(UiText.Get("CouldNotVerifyTheCheckpointRetirementRecord"));
            return record;
        }).ToArray();
    }

    public void WriteRecord(DisposalRecord record)
    {
        ArchiveDirectory.RequireManagedDirectory(recordDirectory);
        Directory.CreateDirectory(recordDirectory);
        WriteJson(RecordPath(record), JsonSerializer.SerializeToNode(record, JsonOptions)!);
    }

    public void RemoveRecord(DisposalRecord record) => File.Delete(RecordPath(record));

    public void VerifyRecord(DisposalRecord record)
    {
        if (!Pending().Contains(record))
            throw new IOException(UiText.Get("TheCheckpointRetirementRecordChanged"));
    }

    private string RecordPath(DisposalRecord record) => Path.Combine(recordDirectory, record.Id.ToString("N") + ".json");

    public void ValidateDisposalHistory() => DeletedCheckpointHistory.ValidateProject(database, projectId);

    public string? FinishDisposal(DisposalRecord record, out bool reservationCleared)
    {
        if (record.Phase != "recycled")
            throw new IOException(UiText.Get("TheMoveToTheRecycleBinHasNot"));
        VerifyRecord(record);
        if (record.RememberForTransfer)
            DeletedCheckpointHistory.Remember(database, record.ProjectId, [new(Path.GetFileName(record.OriginalPath), record.Stamp.Length)]);
        if (GetRating(record.Key) == Rating.Delete)
            statuses.Remove(record.Key);
        string? notice = Save();
        string? cancellationError = TryCancelReservation(record.Key, "studio_checkpoint_recycled");
        reservationCleared = cancellationError is null;
        return JoinNotices(notice, cancellationError is null ? null :
            UiText.Format("TheRatingWasSavedAfterRetirementUseResume", Environment.NewLine, cancellationError));
    }

    private string? FindActiveReservation(string key)
    {
        string[] lines;
        try { lines = File.ReadAllLines(queuePath, new UTF8Encoding(false, true)); }
        catch (FileNotFoundException) { return null; }
        string? reservationId = null;
        foreach (string line in lines.Where(line => !string.IsNullOrWhiteSpace(line)))
        {
            var entry = JsonNode.Parse(line) as JsonObject ?? throw new InvalidDataException(UiText.Get("TheDeletionReservationDataIsCorrupt"));
            string? type = entry["type"]?.GetValue<string>();
            string? relpath = entry["ckpt_name_str"]?.GetValue<string>();
            string? id = entry["id"]?.GetValue<string>();
            if (type is not ("reserve" or "cancel") || string.IsNullOrWhiteSpace(id) ||
                (type == "reserve" && string.IsNullOrWhiteSpace(relpath)))
                throw new InvalidDataException(UiText.Get("TheDeletionReservationDataIsCorrupt"));
            if (type == "reserve" && string.Equals(relpath, key, StringComparison.OrdinalIgnoreCase))
                reservationId = id;
            if (type == "cancel" && id == reservationId &&
                (string.IsNullOrWhiteSpace(relpath) || string.Equals(relpath, key, StringComparison.OrdinalIgnoreCase)))
                reservationId = null;
        }
        return reservationId;
    }

    private string? TryCancelReservation(string key, string reason)
    {
        try
        {
            if (FindActiveReservation(key) is not { } reservationId)
                return null;
            var cancel = new { version = 1, type = "cancel", id = reservationId, ckpt_name_str = key,
                cancelled_at = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz"), reason };
            using var stream = new FileStream(queuePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(Encoding.UTF8.GetBytes("\n" + JsonSerializer.Serialize(cancel) + "\n"));
            stream.Flush(flushToDisk: true);
            return null;
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { return $"{key} {error.Message}"; }
    }

    private string? SaveAndCancelReservations(bool save, IEnumerable<string> keys, string reason)
    {
        string? notice = save ? Save() : null;
        var errors = keys.Select(key => TryCancelReservation(key, reason)).OfType<string>().ToArray();
        if (errors.Length == 0)
            return notice;

        string heading = save ? UiText.Get("TheRatingsWereSavedButTheDeletionReservation") : UiText.Get("CouldNotCancelTheDeletionReservation");
        return JoinNotices(notice, heading + Environment.NewLine + string.Join(Environment.NewLine, errors));
    }

    private static string? JoinNotices(string? first, string? second) => first is null ? second :
        second is null ? first : first + Environment.NewLine + second;

    private string? Save()
    {
        WriteJson(databasePath, database);
        try
        {
            var favorite = new JsonObject();
            foreach (var (key, entry) in statuses)
            {
                if (entry?["status"]?.GetValue<string>() != "favorite")
                    continue;
                string updated = entry["updated_at"]?.GetValue<string>() ?? DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
                favorite[key] = new JsonObject { ["ckpt_name_str"] = key, ["ckpt_name_safe"] = CatalogService.SafeName(key),
                    ["favorited_at"] = updated, ["last_seen_at"] = updated };
            }
            WriteJson(Path.Combine(Path.GetDirectoryName(databasePath)!, "checkpoint_favorites.json"),
                new JsonObject { ["version"] = 1, ["favorites"] = favorite });
            return null;
        }
        catch (Exception exception) when (MainWindow.IsOperationError(exception))
        {
            return UiText.Format("TheRatingsJSONWasSavedTheFavoriteCompatibility", exception.Message);
        }
    }

    private static FileStream Lock(string path)
    {
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var elapsed = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                try { stream.Lock(0, 1); return stream; }
                catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(2)) { Thread.Sleep(25); }
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static JsonObject ReadObject(string path)
    {
        using var stream = CatalogService.OpenForReading(path);
        using var document = JsonDocument.Parse(stream);
        ValidateUniqueKeys(document.RootElement);
        return JsonNode.Parse(document.RootElement.GetRawText()) as JsonObject ?? throw new InvalidDataException(UiText.Format("TheJSONIsInvalid", path));
    }

    private static void ValidateUniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                    throw new InvalidDataException(UiText.Get("TheJSONContainsDuplicateKeys"));
                ValidateUniqueKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                ValidateUniqueKeys(item);
        }
    }

    private static void WriteJson(string path, JsonNode value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { ImageOperations.RemoveTemporary(temporary); }
    }

    internal static bool ParseRating(string? value, out Rating rating)
    {
        rating = value switch
        {
            "god" => Rating.God, "favorite" => Rating.Favorite, "nice" => Rating.Nice, "keep" => Rating.Keep,
            "delete" => Rating.Delete, "none" => Rating.None, _ => Rating.Unavailable
        };
        return rating != Rating.Unavailable;
    }

    internal static string RatingValue(Rating rating) => rating.ToString().ToLowerInvariant();

    public void Dispose() => writerLock.Dispose();
}
