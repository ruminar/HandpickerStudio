using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using HandpickerStudio;
using HandpickerStudio.Update;

const string prefix = "日本語、简体中文、😀\nTiamillis, white dress\n";
const string suffix = "\nEND_OF_COMMENT";
string longComment = prefix + string.Concat(Enumerable.Repeat("美😀", 9250)) + suffix;
byte[] longJpeg = Jpeg(longComment);
Check(Encoding.UTF8.GetByteCount(longComment) is > 64000 and < 65000, "test comment is near the Saver limit");
Check(Read(longJpeg) == longComment, "UTF-8, line breaks and the end of a long comment survive reading");
Check(Read(Jpeg(null)) is null, "images without COM segments return no comment");
try
{
    Read(longJpeg[..^2]);
    throw new InvalidOperationException("Incomplete JPEG was accepted.");
}
catch (InvalidDataException) { Console.WriteLine("PASS incomplete JPEG is rejected"); }

var conditions = new[] { " tiamillis ", " ", "white DRESS", "end_of_comment" }
    .Select(text => new CommentSearchCondition(() => { }) { Text = text }).ToArray();
foreach (var condition in conditions)
    condition.Commit();
string[] terms = conditions.Select(condition => condition.AppliedTerm).OfType<string>().ToArray();
Check(terms.Length == 3 && JpegComments.Matches(Read(longJpeg), terms) &&
    !JpegComments.Matches(Read(Jpeg("Tiamillis, white dress")), terms), "AND matches every nonblank term");

// Optionally read matching fixtures generated with the real GM and Pillow Saver nodes.
foreach (string path in args)
{
    using var source = File.OpenRead(path);
    Check(JpegComments.Matches(JpegComments.Read(source, default), terms), $"real Saver JPEG {Path.GetFileName(path)}");
}

var temporary = Directory.CreateTempSubdirectory("HandpickerStudio-tests-");
try
{
    string models = temporary.CreateSubdirectory("Models").FullName;
    string output = temporary.CreateSubdirectory("Output").FullName;
    string archive = Path.Combine(temporary.FullName, "Archive");
    string history = Path.Combine(temporary.FullName, "History");
    string cachePath = Path.Combine(temporary.FullName, "Cache");
    var searchRow = conditions[0];
    searchRow.Text = "blue\r\ndress";
    Check(searchRow.Text == "blue dress" && searchRow.AppliedTerm == "tiamillis" && searchRow.HasPendingEdit,
        "single-line edits leave the last confirmed term in force until applied");
    searchRow.Commit();
    Check(searchRow.AppliedTerm == "blue dress" && !searchRow.HasPendingEdit, "committing replaces the applied term");
    searchRow.Toggle();
    Check(!searchRow.IsApplied && searchRow.Text == "blue dress", "turning off a row keeps its text");
    searchRow.Clear();
    Check(!searchRow.CanToggle && searchRow.Text.Length == 0, "clearing empties and disables the row");

    var viewModel = new MainViewModel(new SettingsStore(Path.Combine(temporary.FullName, "settings.json")));
    viewModel.ApplyCommentFilter(terms);
    viewModel.SetCommentFilterPaused(true);
    Check(viewModel.HasConfiguredCommentFilter && !viewModel.HasCommentFilter && viewModel.CommentTerms.Length == 0,
        "pausing retains configured terms and leaves no effective filter for Archive");
    viewModel.SetCommentFilterPaused(false);
    Check(viewModel.CommentTerms.SequenceEqual(terms), "resuming restores just the configured terms");
    viewModel.SetCommentFilterPaused(true);
    viewModel.ApplyCommentFilter([]);
    Check(!viewModel.HasConfiguredCommentFilter, "clearing hides the paused filter indicator");
    viewModel.ApplyCommentFilter(terms);
    Check(viewModel.HasCommentFilter, "the first condition after clearing starts filtering again");

    File.WriteAllText(Path.Combine(models, "Cat.safetensors"), "fixture");
    File.WriteAllText(Path.Combine(models, "Dog.safetensors"), "fixture");
    var root = new ImageRoot(Guid.NewGuid(), "Images", output, archive, true);
    var project = new Project(Guid.NewGuid(), "Fixture", models, "", cachePath, [root]);
    string eligible = Save("image_Cat_eligible.jpg", "20200101");
    string replaced = Save("image_Dog_replaced.jpg", "20200101");
    string unresolved = Save("image_Unassigned_0001.jpg", "20200101");
    string today = Save("image_Cat_today.jpg", DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
    var checkpointPlan = ArchiveHistory.PlanByComment([project], project, [], "Cat.safetensors", terms, default);
    var checking = new List<ArchiveProgress>();
    var plan = ArchiveHistory.PlanByComment([project], project, [], null, terms, default, reportProgress: checking.Add);
    Check(checkpointPlan.Candidates.Length == 1 && plan.CheckpointCount == 2 && plan.Candidates.Length == 2,
        "preflight includes only matching, assigned and date-eligible images in scope");
    Check(!Directory.Exists(archive) && !Directory.Exists(history) && File.Exists(eligible), "preflight performs no archive writes");
    Check(checking[0].Stage == ArchiveProgressStage.Scanning &&
        checking.Skip(1).SequenceEqual(Enumerable.Range(0, 5).Select(index => new ArchiveProgress(ArchiveProgressStage.Checking, index, 4))),
        "archive preview reports the output scan and checks all four discovered images");

    var catalog = CatalogService.ReadCatalog([project], project, default);
    var scan = CatalogService.ReadImages(project, catalog, [], default, includeArchive: false);
    var scanned = scan.Images.Single(image => image.FullPath == eligible);
    var scannedToday = scan.Images.Single(image => image.FullPath == today);
    var version = scanned.ContentVersion ?? throw new Exception("JPEG version was not captured by the scan.");
    var settings = new SettingsStore(Path.Combine(temporary.FullName, "settings.json"));
    Guid cacheOwner = Guid.NewGuid();
    var preferences = WorkspaceSettings.Empty with { CreateImageCache = true, PreviewCacheOwner = cacheOwner };
    settings.Save(preferences);
    var cache = new PreviewCache(project, cacheOwner, settings);
    Check(JpegComments.ReadImage(project, scannedToday, default, cache) == longComment && !Directory.Exists(cachePath),
        "today's JPEG goes straight to the source, even with an older write timestamp");
    Check(JpegComments.ReadImage(project, scanned, default) == longComment && !Directory.Exists(cachePath),
        "reading without an enabled cache leaves the cache folder untouched");
    Check(JpegComments.ReadImage(project, scanned, default, cache) == longComment, "the first older read stores the original UTF-8 comment");
    string CacheFile() => Directory.GetFiles(cachePath, "*.comment.txt", SearchOption.AllDirectories).Single();
    using (var lockedOriginal = File.Open(eligible, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(JpegComments.ReadImage(project, scanned, default, cache) == longComment, "a warmed lookup does not open the original JPEG");
    File.AppendAllText(CacheFile(), "corruption");
    Check(JpegComments.ReadImage(project, scanned, default, cache) == longComment, "a corrupt sidecar falls back to the original JPEG");

    FileStamp sourceStamp;
    using (var source = VerifiedFile.Open(eligible, output))
        sourceStamp = source.Stamp;
    cache.StoreComment(eligible, version, sourceStamp, "different test comment", default);
    Check(ArchiveHistory.PlanByComment([project], project, [], "Cat.safetensors", terms, default, cache).Candidates.Length == 0,
        "Archive preflight uses a sidecar only when its source stamp matches");
    cache.StoreComment(eligible, version, sourceStamp with { IdLow = sourceStamp.IdLow ^ 1 }, "stale test comment", default);
    Check(ArchiveHistory.PlanByComment([project], project, [], "Cat.safetensors", terms, default, cache).Candidates.Length == 1,
        "Archive preflight falls back to the original on a file identity mismatch");
    Check(Directory.GetFiles(cachePath, "*.comment.txt", SearchOption.AllDirectories).Length == 1,
        "Archive preflight never writes cache files on hits or misses");
    cache.StoreComment(eligible, version, sourceStamp, longComment, default);

    string added = Save("image_Cat_later.jpg", "20200101");
    string replacement = Path.Combine(temporary.FullName, "replacement.jpg");
    File.Copy(replaced, replacement);
    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(replaced));
    File.Move(replacement, replaced, overwrite: true);
    var archiveCleanup = new PreviewCache.RemovalBatch(cache);
    var moving = new List<ArchiveProgress>();
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, archiveCleanup, plan: plan, reportProgress: moving.Add);
    Check(!File.Exists(eligible) && new[] { replaced, added, today, unresolved }.All(File.Exists),
        "approval does not include newly added files or same-size, same-time replacements");
    Check(moving.Select(update => update.Stage).Distinct().SequenceEqual(
        [ArchiveProgressStage.Rescanning, ArchiveProgressStage.Moving, ArchiveProgressStage.CleaningFolders]) &&
        moving.Where(update => update.Stage == ArchiveProgressStage.Moving).Select(update => update.Processed).SequenceEqual([0, 1, 2]) &&
        moving[^2] == new ArchiveProgress(ArchiveProgressStage.Moving, 2, 2, 1),
        "archive progress distinguishes two processed candidates from one moved image");
    Check(archiveCleanup.Complete() is null, "Archive cache cleanup succeeds");
    var archived = CatalogService.ReadImages(project, catalog, [], default).Images.Single(image => image.FromArchive);
    using (var lockedArchive = File.Open(archived.FullPath, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(JpegComments.ReadImage(project, archived, default, cache) == longComment, "Archive rekeys the comment from cache without rereading the JPEG");

    var restoreCleanup = new PreviewCache.RemovalBatch(cache);
    var restoreProgress = new List<ArchiveProgress>();
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, restoreCleanup,
        reportProgress: restoreProgress.Add);
    Check(File.Exists(eligible), "folder-based restore handles an approved move");
    Check(restoreProgress.SequenceEqual([
        new(ArchiveProgressStage.ScanningRestoreFolders), new(ArchiveProgressStage.CheckingRestoreImages, 0, 1),
        new(ArchiveProgressStage.CheckingRestoreImages, 1, 1), new(ArchiveProgressStage.Restoring, 0, 1),
        new(ArchiveProgressStage.Restoring, 1, 1, 1), new(ArchiveProgressStage.CleaningRestoreFolders)]),
        "restore reports scanning, checked images, restored files and archive cleanup");
    Check(restoreCleanup.Complete() is null, "restore cache cleanup succeeds");
    scanned = scanned with { ContentVersion = ImageVersion.Read(eligible) };
    using (var lockedRestored = File.Open(eligible, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(JpegComments.ReadImage(project, scanned, default, cache) == longComment, "restore rekeys the comment back to Output");

    File.WriteAllBytes(eligible, Jpeg(null));
    File.SetLastWriteTimeUtc(eligible, new DateTime(2021, 1, 1, 12, 0, 0, DateTimeKind.Utc));
    scanned = CatalogService.ReadImages(project, catalog, [], default).Images.Single(image => image.FullPath == eligible);
    Check(JpegComments.ReadImage(project, scanned, default, cache) is null, "a fresh scan bypasses the earlier version of a changed JPEG");
    using (var lockedEmpty = File.Open(eligible, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(JpegComments.ReadImage(project, scanned, default, cache) is null, "a JPEG without a comment can be cached");
    var deleteCleanup = new PreviewCache.RemovalBatch(cache);
    deleteCleanup.AfterRemoving(eligible, () => File.Delete(eligible));
    Check(deleteCleanup.Complete() is null && Directory.GetFiles(cachePath, "*.comment.txt", SearchOption.AllDirectories).Length == 0,
        "deleting the image cleans up both of its cached versions");
    scanned = scan.Images.Single(image => image.FullPath == unresolved);
    Check(JpegComments.ReadImage(project, scanned, default, cache) == longComment && File.Exists(CacheFile()),
        "unassigned images can use the comment cache");
    settings.Save(preferences with { CreateImageCache = false });
    cache.Stop();
    PreviewCache.Clear(cachePath, cacheOwner, settings);
    Check(Directory.GetFiles(cachePath, "*.comment.txt", SearchOption.AllDirectories).Length == 0,
        "disabling the image cache removes comment sidecars");

    TestUnassignedArchive(temporary.CreateSubdirectory("Unassigned").FullName);
    TestUnfilteredArchive(temporary.CreateSubdirectory("Unfiltered").FullName);
    TestArchiveLabels(temporary.CreateSubdirectory("ArchiveLabels").FullName);
    TestArchiveRules(temporary.CreateSubdirectory("ArchiveRules").FullName);
    TestSharedArchiveRuleSets(temporary.CreateSubdirectory("ArchiveRuleSets").FullName);
    TestFolderBrowser(temporary.CreateSubdirectory("FolderBrowser").FullName);
    TestIndependentProject(temporary.CreateSubdirectory("IndependentProject").FullName);
    TestIndependentArchive(temporary.CreateSubdirectory("IndependentArchive").FullName);
    TestFolderOperations(temporary.CreateSubdirectory("FolderOperations").FullName);
    TestImageFileTransfer(temporary.CreateSubdirectory("ImageFileTransfer").FullName);
    TestManualArchive(temporary.CreateSubdirectory("ManualArchive").FullName);
    TestObsoleteArchiveRecords(temporary.CreateSubdirectory("ObsoleteArchiveRecords").FullName);
    TestRelabelDefaultArchive(temporary.CreateSubdirectory("RelabelDefaultArchive").FullName);
    TestArchiveFolderReuse(temporary.CreateSubdirectory("ArchiveFolderReuse").FullName);
    TestDedicatedArchive(temporary.CreateSubdirectory("DedicatedArchive").FullName);
    TestRestoreFolderReuse(temporary.CreateSubdirectory("RestoreFolderReuse").FullName);

    string Save(string name, string date)
    {
        string folder = Directory.CreateDirectory(Path.Combine(output, date)).FullName;
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, longJpeg);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}
finally
{
    temporary.Delete(recursive: true);
}

static string? Read(byte[] jpeg)
{
    using var stream = new MemoryStream(jpeg);
    return JpegComments.Read(stream, default);
}

static void TestUnfilteredArchive(string workspace)
{
    string output = Path.Combine(workspace, "Output");
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    string history = Path.Combine(workspace, "History");
    File.WriteAllText(Path.Combine(models, "Cat.safetensors"), "checkpoint");
    File.WriteAllText(Path.Combine(models, "Dog.safetensors"), "checkpoint");
    var root = new ImageRoot(Guid.NewGuid(), "Images", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Unfiltered fixture", models, "", "", [root]);
    string png = Save("20200101", "image_Cat_0001.png");
    string noComment = Save("20200101", "image_Dog_0001.jpg");
    string unassigned = Save("20200101", "image_Retired_0001.png");
    string today = Save(DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), "image_Cat_0002.png");
    var creationTime = new DateTime(2020, 1, 2, 12, 34, 56, DateTimeKind.Utc);
    File.SetCreationTimeUtc(png, creationTime);
    var catalog = CatalogService.ReadCatalog([project], project, default);
    var listing = CatalogService.ReadImages(project, catalog, [], default, includeArchive: false).Images;
    var scanned = listing.Single(image => image.FullPath == png);
    Check(scanned.CreationTimeUtcTicks == creationTime.Ticks && scanned.LocalCreationTime == creationTime.ToLocalTime(),
        "the image scan keeps the original file creation time even for non-JPEG files");
    var earlier = scanned with
    {
        RelativePath = "z.png",
        ContentVersion = scanned.ContentVersion!.Value with { Created = creationTime.AddDays(-1).Ticks }
    };
    var tied = scanned with { RelativePath = "b.png" };
    var unknown = scanned with { RelativePath = "a.png", ContentVersion = null };
    ImageEntry[] mixed = [earlier, tied, unknown, scanned];
    Check(CatalogService.OrderImages(mixed).SequenceEqual([scanned, unknown, tied, earlier]) &&
        CatalogService.OrderImages(mixed, GalleryImageOrder.NewestFirst).SequenceEqual([scanned, tied, earlier, unknown]) &&
        CatalogService.OrderImages(mixed, GalleryImageOrder.OldestFirst).SequenceEqual([earlier, scanned, tied, unknown]),
        "date orders break ties lexically and place unknown creation times last");
    var currentPlan = ArchiveHistory.PlanByComment([project], project, [], "Cat.safetensors", [], default);
    var projectPlan = ArchiveHistory.PlanByComment([project], project, [], null, [], default);
    var unassignedPlan = ArchiveHistory.PlanUnassignedByComment([project], project, [], listing, [], default);
    Check(currentPlan.Candidates.Select(item => item.Image.FullPath).SequenceEqual([png]) &&
        projectPlan.Candidates.Select(item => item.Image.FullPath).ToHashSet().SetEquals([png, noComment]) &&
        unassignedPlan.Candidates.Select(item => item.Image.FullPath).SequenceEqual([unassigned]),
        "Archive without a comment filter includes PNG and comment-less JPEG while still respecting scope and date");
    Check(currentPlan.Candidates.Concat(projectPlan.Candidates).Concat(unassignedPlan.Candidates)
            .All(candidate => candidate.Image.ContentVersion is null),
        "unfiltered Archive captures file identity without loading gallery or comment-cache attributes");
    Check(ArchiveHistory.PlanByComment([project], project, [], null, ["match"], default).Candidates.Length == 0,
        "with a filter, non-JPEG and comment-less images remain excluded");
    string added = Save("20200101", "image_Cat_0003.png");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: projectPlan);
    Check(!File.Exists(png) && !File.Exists(noComment) && new[] { unassigned, today, added }.All(File.Exists),
        "unfiltered execution moves the fixed eligible set only");

    string blocked = Save("20200101", "image_Cat_0004.png");
    string last = Save("20200101", "image_Cat_0005.png");
    var retryPlan = ArchiveHistory.PlanByComment([project], project, [], null, [], default);
    string late = Save("20200101", "image_Cat_0006.png");
    using var cancel = new CancellationTokenSource();
    using (File.Open(blocked, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => false, null, plan: retryPlan,
            token: cancel.Token, reportProgress: update =>
            {
                if (update is { Stage: ArchiveProgressStage.Moving, Processed: 2 })
                    cancel.Cancel();
            });
    }
    Check(cancel.IsCancellationRequested && !File.Exists(added) && new[] { blocked, last, late }.All(File.Exists),
        "a locked candidate and cancellation preserve the failed, pending and unapproved files");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => false, null, plan: retryPlan);
    Check(!File.Exists(blocked) && !File.Exists(last) && File.Exists(late) &&
        Directory.GetFiles(root.ArchivePath, Path.GetFileName(added), SearchOption.AllDirectories).Length == 1,
        "retry skips an already moved image and never admits later additions");

    string Save(string folder, string name)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, folder)).FullName;
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, name.EndsWith(".jpg", StringComparison.Ordinal) ? Jpeg(null) : [137, 80, 78, 71]);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static void TestRelabelDefaultArchive(string workspace)
{
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    File.WriteAllText(Path.Combine(models, "Known.safetensors"), "checkpoint");
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    string history = Path.Combine(workspace, "History");
    var root = new ImageRoot(Guid.NewGuid(), "Root", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Relabel", models, "", "", [root]);
    string matching = Save("image_Known_0001.jpg", "snow");
    string other = Save("image_Known_0002.jpg", "rain");
    string unassigned = Save("image_Unknown_0001.jpg", "snow");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null);
    var unassignedPlan = ArchiveHistory.PlanUnassigned([project], project, [], default);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: unassignedPlan);
    var initial = Scan();
    string defaultMatch = ArchivedPath(initial, matching);
    string defaultOther = ArchivedPath(initial, other);
    string defaultUnassigned = ArchivedPath(initial, unassigned);
    string unrecorded = Path.Combine(Path.GetDirectoryName(defaultMatch)!, "image_Known_unrecorded.jpg");
    File.Copy(defaultMatch, unrecorded);
    string newOutput = Save("image_Known_0003.jpg", "snow");
    var plan = ArchiveHistory.PlanByComment([project], project, [], null, ["snow"], default, includeDefault: true);
    Check(plan.Candidates.Select(item => item.Image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
        .SetEquals([defaultMatch, unrecorded, newOutput]), "including default finds matching Output and manually placed default images");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: plan, label: " DEFAULT ");
    Check(File.Exists(defaultMatch) && !File.Exists(newOutput), "saving to default ignores candidates already in default");

    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: plan, label: "Snow");
    string relabelled = ArchivedPath(Scan(), matching);
    Check(!File.Exists(defaultMatch) && File.Exists(defaultOther) && File.Exists(defaultUnassigned) && !File.Exists(unrecorded) &&
        CatalogService.ReadImages(project, CatalogService.ReadCatalog([project], project, default), [], default)
            .Images.Single(item => item.FullPath == relabelled).ArchiveLabel == "Snow",
        "relabel moves matching default images and leaves unmatched and unassigned images alone");
    var changedOwnerPlan = ArchiveHistory.PlanLabelRestore(project, "Snow", default, returnToDefault: true);
    var changedOwnerCandidate = changedOwnerPlan.Candidates.Single(item => item.Source.FullPath == relabelled);
    string ownerMarker = Path.Combine(root.ArchivePath, "Snow",
        Path.GetRelativePath(Path.Combine(root.ArchivePath, "Snow"), relabelled).Split(Path.DirectorySeparatorChar)[0],
        ArchiveDirectory.CheckpointOwnerFileName);
    byte[] savedOwner = File.ReadAllBytes(ownerMarker);
    File.WriteAllText(ownerMarker, """{"checkpointRelativePath":"Other.safetensors"}""");
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null,
        restorePlan: changedOwnerPlan with { Candidates = [changedOwnerCandidate] });
    Check(File.Exists(relabelled) && !File.Exists(defaultMatch),
        "returning to default rejects an owner changed after the plan even when the image is unchanged");
    File.WriteAllBytes(ownerMarker, savedOwner);

    File.WriteAllText(defaultMatch, "existing image");
    var revert = ArchiveHistory.PlanLabelRestore(project, "Snow", default, returnToDefault: true);
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: revert);
    Check(File.Exists(relabelled) && File.ReadAllText(defaultMatch) == "existing image", "returning to default protects conflicting files");
    File.Delete(defaultMatch);
    Directory.CreateDirectory(Path.GetDirectoryName(matching)!);
    File.WriteAllText(matching, "existing Output image");
    revert = ArchiveHistory.PlanLabelRestore(project, "Snow", default, returnToDefault: true);
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: revert);
    Check(!File.Exists(relabelled) && File.Exists(defaultMatch) && File.ReadAllText(matching) == "existing Output image" &&
        Scan().Single(item => item.FullPath == defaultMatch).CheckpointPath == "Known.safetensors",
        "returning to default keeps ownership and preserves a conflicting Output file");
    File.Delete(matching);
    var restore = ArchiveHistory.PlanLabelRestore(project, ArchiveLabels.Default, default);
    string manualOutput = Path.Combine(output, "20200101", Path.GetFileName(unrecorded));
    restore = restore with
    {
        Candidates = restore.Candidates.Where(candidate => candidate.Source.OutputPath == matching ||
            candidate.Source.OutputPath == manualOutput).ToArray()
    };
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: restore);
    Check(File.Exists(matching) && !File.Exists(defaultMatch), "an image returned to default still restores to its original Output path");
    Check(File.Exists(manualOutput) && !File.Exists(unrecorded), "manually placed Archive images also return to Output by folder structure");

    var unknown = ArchiveHistory.PlanUnassignedByComment([project], project, [], [], ["snow"], default,
        includeDefault: true);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: unknown, label: "Unassigned");
    revert = ArchiveHistory.PlanLabelRestore(project, "Unassigned", default, returnToDefault: true);
    string unassignedMarker = Path.Combine(root.ArchivePath, "Unassigned", ArchiveDirectory.UnassignedFolderName,
        ArchiveDirectory.CheckpointOwnerFileName);
    File.WriteAllText(unassignedMarker, """{"checkpointRelativePath":"Known.safetensors"}""");
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: revert);
    Check(File.Exists(revert.Candidates.Single().Source.FullPath) && !File.Exists(defaultUnassigned),
        "returning to default rejects a new owner marker in an unassigned source folder");
    File.Delete(unassignedMarker);
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: revert);
    Check(File.Exists(defaultUnassigned) && Scan().Single(item => item.FullPath == defaultUnassigned).CheckpointPath is null &&
        ArchiveHistory.PlanLabelRestore(project, "DEFAULT", default, returnToDefault: true).Candidates.Length == 0,
        "returning to default preserves unassigned status and cannot move the default label into itself");
    restore = ArchiveHistory.PlanLabelRestore(project, ArchiveLabels.Default, default);
    restore = restore with { Candidates = restore.Candidates.Where(candidate => candidate.Source.OutputPath == unassigned).ToArray() };
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: restore);
    Check(File.Exists(unassigned) && !File.Exists(defaultUnassigned), "relabelled unassigned image also restores to its original Output path");

    ImageEntry[] Scan() => CatalogService.ReadImages(project, CatalogService.ReadCatalog([project], project, default), [], default).Images;
    static string ArchivedPath(ImageEntry[] images, string original) =>
        images.Single(item => item.FromArchive && item.Name == Path.GetFileName(original)).FullPath;
    string Save(string file, string comment)
    {
        string folder = Directory.CreateDirectory(Path.Combine(output, "20200101")).FullName;
        string path = Path.Combine(folder, file);
        File.WriteAllBytes(path, Jpeg(comment));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static void TestObsoleteArchiveRecords(string workspace)
{
    string history = Directory.CreateDirectory(Path.Combine(workspace, "archive-history")).FullName;
    string project = Directory.CreateDirectory(Path.Combine(history, Guid.NewGuid().ToString("N"))).FullName;
    string plain = Path.Combine(project, $"{Guid.NewGuid():N}.json");
    string labelled = Path.Combine(project, $"label-{new string('A', 64)}-{Guid.NewGuid():N}.json");
    string unrelated = Path.Combine(project, $"{Guid.NewGuid():N}.json");
    string output = Path.Combine(workspace, "output", "image.jpg");
    string archive = Path.Combine(workspace, "archive", "default", "image.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
    File.WriteAllText(archive, "image remains");
    string record = System.Text.Json.JsonSerializer.Serialize(new
    {
        rootId = Guid.NewGuid(), archivePath = archive, outputPath = output,
        outputLocation = Path.GetDirectoryName(output), archiveStamp = new { length = 13 }
    });
    File.WriteAllText(plain, record);
    File.WriteAllText(labelled, record);
    File.WriteAllText(unrelated, """{"keep":true}""");
    Check(ArchiveHistory.RemoveObsoleteMoveRecords(history, default).Length == 0 &&
        !File.Exists(plain) && !File.Exists(labelled) && File.Exists(unrelated) && File.ReadAllText(archive) == "image remains" &&
        ArchiveHistory.RemoveObsoleteMoveRecords(history, default).Length == 0,
        "obsolete move record cleanup preserves unrelated JSON and Archive files and can run again");
}

static void TestArchiveRules(string workspace)
{
    var snow = new ArchiveRule(Guid.NewGuid(), true, ["snow"], false, "Snow");
    var portrait = new ArchiveRule(Guid.NewGuid(), true, ["portrait"], false, "Portrait");
    var toDefault = new ArchiveRule(Guid.NewGuid(), true, ["seed"], false, ArchiveLabels.Default);
    int reads = 0;
    Check(ArchiveHistory.FirstMatchingRule([portrait, snow], false, true, () =>
    {
        reads++;
        return "snow";
    }) == snow && reads == 1, "multiple rules use a single JPEG comment read for an image");
    Check(ArchiveHistory.FirstMatchingRule([snow, portrait], false, true, () => "portrait, snow") == snow,
        "the first matching rule takes priority");

    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    File.WriteAllText(Path.Combine(models, "Known.safetensors"), "checkpoint");
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    var root = new ImageRoot(Guid.NewGuid(), "Output", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Rules", models, "", "", [root]);
    var store = new ArchiveRulesStore(Path.Combine(workspace, "archive-rules.json"));
    var first = store.Load();
    var stale = store.Load();
    store.Save(first, new(project.Id, [snow, portrait]));
    var saved = store.Load().Document.ForProject(project.Id);
    Check(saved.Rules.Select(rule => rule.Id).SequenceEqual([snow.Id, portrait.Id]),
        "rules can be registered and ordered when no matching images exist");
    bool conflictDetected = false;
    try { store.Save(stale, new(project.Id, [portrait])); }
    catch (IOException) { conflictDetected = true; }
    Check(conflictDetected && store.Load().Document.ForProject(project.Id).Rules.Length == 2,
        "concurrent rule changes preserve the saved settings");
    string legacyPath = Path.Combine(workspace, "legacy-archive-rules.json");
    string legacyJson = $$"""
        {"version":1,"projects":[{"projectId":"{{project.Id}}","rules":[
          {"id":"{{snow.Id}}","name":"Legacy display name","enabled":true,"terms":["snow"],"matchAll":false,"label":"Snow","includeDefault":true}
        ]}]}
        """;
    File.WriteAllText(legacyPath, legacyJson);
    var legacyStore = new ArchiveRulesStore(legacyPath);
    var legacy = legacyStore.Load();
    Check(legacy.Document.ForProject(project.Id).Rules[0].Label == "Snow",
        "legacy rules use the saved destination");
    var sameLabel = portrait with { Label = snow.Label };
    legacyStore.Save(legacy, new(project.Id, [snow, sameLabel]));
    Check(legacyStore.Load().Document.ForProject(project.Id).Rules is [var firstSaved, var secondSaved] &&
        firstSaved.Label == secondSaved.Label && firstSaved.Id != secondSaved.Id &&
        !File.ReadAllText(legacyPath).Contains("\"name\"") && !File.ReadAllText(legacyPath).Contains("\"includeDefault\""),
        "duplicate labels retain distinct rule IDs without saving former rule fields");

    string both = Save("image_Known_0001.jpg", "snow, portrait");
    string replaced = Save("image_Known_0002.jpg", "portrait");
    string untouched = Save("image_Known_0003.jpg", "rain");
    var plan = ArchiveHistory.PlanByRules([project], project, [], "Known.safetensors", saved.Rules, default);
    Check(plan.Candidates.Length == 2 && plan.Unmatched == 1 && plan.Candidates.Any(item => item.Rule?.Id == portrait.Id) &&
        !Directory.Exists(root.ArchivePath), "rule preview fixes each destination and performs no Archive writes");
    string added = Save("image_Known_0004.jpg", "snow");
    string replacement = Save("replacement.jpg", "portrait");
    File.Move(replacement, replaced, overwrite: true);
    string history = Path.Combine(workspace, "History");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: plan);
    string snowFolder = Path.Combine(root.ArchivePath, "Snow");
    Check(!File.Exists(both) && Directory.GetFiles(snowFolder, Path.GetFileName(both), SearchOption.AllDirectories).Length == 1 &&
        new[] { replaced, untouched, added }.All(File.Exists),
        "confirmed rule execution moves to the planned label and skips replaced or newly added images");

    string seed = Save("image_Known_0005.jpg", "seed, snow");
    File.WriteAllText(Path.Combine(models, "Second.safetensors"), "checkpoint");
    string secondSeed = Save("image_Second_0005.jpg", "seed, snow");
    var runRules = new[] { toDefault, snow, portrait };
    var firstRun = ArchiveHistory.PlanByRules([project], project, [], null, runRules, default);
    Check(firstRun.Candidates.Single(candidate => candidate.Image.FullPath == seed).Rule?.Id == toDefault.Id,
        "a sorting rule can send Output to default");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: firstRun);
    string defaultPath = Directory.GetFiles(Path.Combine(root.ArchivePath, ArchiveLabels.Default),
        Path.GetFileName(seed), SearchOption.AllDirectories).Single();
    string secondDefaultPath = Directory.GetFiles(Path.Combine(root.ArchivePath, ArchiveLabels.Default),
        Path.GetFileName(secondSeed), SearchOption.AllDirectories).Single();
    var withoutDefault = ArchiveHistory.PlanByRules([project], project, [], "Known.safetensors", runRules, default);
    Check(withoutDefault.Candidates.All(candidate => candidate.SourceArchive is null) && File.Exists(defaultPath),
        "current checkpoint execution excludes default unless it opts in");
    var allOutput = ArchiveHistory.PlanByRules([project], project, [], null, runRules, default);
    Check(allOutput.Candidates.All(candidate => candidate.SourceArchive is null),
        "all-checkpoint execution excludes default unless it opts in");
    var allWithDefault = ArchiveHistory.PlanByRules([project], project, [], null, runRules, default, includeDefault: true);
    Check(allWithDefault.Candidates.Where(candidate => candidate.SourceArchive is not null)
        .Select(candidate => candidate.Image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
        .SetEquals([defaultPath, secondDefaultPath]),
        "all-checkpoint execution includes default images from both checkpoints when it opts in");
    var withDefault = ArchiveHistory.PlanByRules([project], project, [], "Known.safetensors", runRules, default, includeDefault: true);
    var fromDefault = withDefault.Candidates.Single(candidate => candidate.Image.FullPath == defaultPath);
    Check(fromDefault.SourceArchive is not null && fromDefault.Rule?.Id == snow.Id &&
        withDefault.Candidates.All(candidate => candidate.Image.FullPath != secondDefaultPath),
        "selected-checkpoint execution includes only its own default images and skips the default destination");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: withDefault);
    Check(!File.Exists(defaultPath) && Directory.GetFiles(snowFolder, Path.GetFileName(seed), SearchOption.AllDirectories).Length == 1,
        "an approved run can move a default image directly to its new label");

    string archived = Save("image_Known_0006.jpg", "seed, snow");
    var seedPlan = ArchiveHistory.PlanByComment([project], project, [], null, ["seed"], default);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: seedPlan);
    string archivedPath = Directory.GetFiles(Path.Combine(root.ArchivePath, ArchiveLabels.Default),
        Path.GetFileName(archived), SearchOption.AllDirectories).Single();
    string autoSnow = Save("image_Known_0010.jpg", "snow, portrait");
    string autoPortrait = Save("image_Known_0011.jpg", "portrait");
    string autoUnmatched = Save("image_Known_0012.jpg", "rain");
    string unreadable = Save("image_Known_0013.jpg", "snow");
    File.WriteAllBytes(unreadable, [1, 2, 3]);
    File.SetLastWriteTimeUtc(unreadable, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
    string today = Save("image_Known_0014.jpg", "snow");
    File.SetLastWriteTime(today, DateTime.Now);
    string unassigned = Save("image_Unknown_0015.jpg", "snow");
    bool movedBeforeNextCheck = false;
    var enabled = new ProjectArchiveRules(project.Id, [snow, portrait], KeepUnmatchedOutput: true);
    var response = ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null,
        automaticRules: enabled, reportProgress: progress =>
        {
            if (progress.Stage == ArchiveProgressStage.Checking && !File.Exists(autoSnow) && File.Exists(autoPortrait))
                movedBeforeNextCheck = true;
        });
    string portraitFolder = Path.Combine(root.ArchivePath, "Portrait");
    Check(movedBeforeNextCheck && !File.Exists(autoSnow) && !File.Exists(autoPortrait) &&
        Directory.GetFiles(snowFolder, Path.GetFileName(autoSnow), SearchOption.AllDirectories).Length == 1 &&
        Directory.GetFiles(portraitFolder, Path.GetFileName(autoPortrait), SearchOption.AllDirectories).Length == 1,
        "automatic rules move each image before evaluating the next and honor per-image priority");
    Check(response is not null && response.Contains(unreadable) &&
        new[] { archivedPath, autoUnmatched, unreadable, today, unassigned }.All(File.Exists),
        "automatic sorting preserves default Archive, unmatched, unreadable, today's and unassigned images");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null,
        automaticRules: enabled with { KeepUnmatchedOutput = false });
    Check(!File.Exists(autoUnmatched) && Directory.GetFiles(Path.Combine(root.ArchivePath, ArchiveLabels.Default),
        Path.GetFileName(autoUnmatched), SearchOption.AllDirectories).Length == 1 && File.Exists(unreadable),
        "automatic sorting can archive unmatched Output to default without moving unreadable comments");

    string nextStartup = Save("image_Known_0016.jpg", "seed, snow");
    var defaultAuto = enabled with { Rules = runRules, IncludeDefault = true, KeepUnmatchedOutput = false };
    string defaultFolder = Path.Combine(root.ArchivePath, ArchiveLabels.Default);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, automaticRules: defaultAuto);
    Check(!File.Exists(archivedPath) && !File.Exists(secondDefaultPath) &&
        Directory.GetFiles(snowFolder, Path.GetFileName(archived), SearchOption.AllDirectories).Length == 1 &&
        Directory.GetFiles(defaultFolder, Path.GetFileName(autoUnmatched), SearchOption.AllDirectories).Length == 1 &&
        Directory.GetFiles(defaultFolder, Path.GetFileName(nextStartup), SearchOption.AllDirectories).Length == 1 &&
        new[] { unreadable, today, unassigned }.All(File.Exists),
        "automatic opt-in relabels existing default images, retains unmatched default and protects today's and unassigned Output");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, automaticRules: defaultAuto);
    Check(Directory.GetFiles(snowFolder, Path.GetFileName(nextStartup), SearchOption.AllDirectories).Length == 1 &&
        Directory.GetFiles(defaultFolder, Path.GetFileName(nextStartup), SearchOption.AllDirectories).Length == 0,
        "an image newly archived to default can be relabeled only on the next automatic pass");

    string Save(string name, string comment)
    {
        string folder = Directory.CreateDirectory(Path.Combine(output, "20200101")).FullName;
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, Jpeg(comment));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static void TestSharedArchiveRuleSets(string workspace)
{
    var first = new Project(Guid.NewGuid(), "Same name", workspace, "", "", []);
    var second = first with { Id = Guid.NewGuid() };
    var rule = new ArchiveRule(Guid.NewGuid(), true, ["snow"], false, "Snow");
    string path = Path.Combine(workspace, "archive-rule-sets.json");
    string legacyPath = Path.Combine(workspace, "archive-rules.json");
    var legacy = new ArchiveRulesStore(legacyPath);
    legacy.Save(legacy.Save(legacy.Load(), new(first.Id, [rule], KeepUnmatchedOutput: true)), new(second.Id, [rule]));
    var originalBytes = File.ReadAllBytes(legacyPath);
    var legacyPreference = new ArchivePreference(first.Id, Automatic: true, Confirmed: true);
    var settings = WorkspaceSettings.Empty with { Projects = [first, second], ArchivePreferences = [legacyPreference] };
    var store = new ArchiveRuleSetsStore(path, legacyPath, readOnly: false);
    var initial = store.Load(settings);
    var reordered = store.Load(settings with { Projects = [second, first] });
    Check(initial.Document.Sets.Select(set => (set.Id, set.Name)).SequenceEqual(reordered.Document.Sets.Select(set => (set.Id, set.Name))) &&
        initial.Document.Sets.Select(set => set.Name).Distinct().Count() == 2 &&
        initial.Document.Find(first.Id)?.Rules.Single().Id == rule.Id &&
        initial.Document.ForProject(first.Id) == legacyPreference with { RuleSetId = first.Id, KeepUnmatchedOutput = true } &&
        !File.Exists(path), "legacy migration is deterministic, uniquely named and preserves rules and preferences before saving");
    var probeStore = new ArchiveRuleSetsStore(path, legacyPath, readOnly: true);
    bool probeBlocked = false;
    try { probeStore.Save(probeStore.Load(settings), initial.Document); }
    catch (IOException) { probeBlocked = true; }
    Check(probeBlocked && !File.Exists(path), "read-only startup verification cannot commit migrated preferences");

    var shared = initial.Document.Find(first.Id)! with { Name = "Shared", Rules = [rule with { Label = "Updated" }] };
    var otherPreference = new ArchivePreference(second.Id, Automatic: true, RuleSetId: shared.Id, IncludeDefault: true);
    var saved = store.Save(initial, initial.Document.WithSet(shared).WithPreference(otherPreference));
    var document = store.Load(settings with { ArchivePreferences = [] }).Document;
    Check(document.AutomaticRules(document.ForProject(first.Id)).Rules.Single().Label == "Updated" &&
        document.AutomaticRules(document.ForProject(second.Id)) is { IncludeDefault: true, Rules: [{ Label: "Updated" }] } &&
        File.ReadAllBytes(legacyPath).SequenceEqual(originalBytes),
        "both projects follow shared rule edits and the new document supersedes legacy preferences");

    var sameFile = store.Save(saved, document);
    var changed = store.Save(sameFile, document.WithPreference(document.ForProject(first.Id) with { IncludeDefault = true }));
    bool conflict = false;
    try { store.Save(sameFile, document.WithoutSet(shared.Id)); }
    catch (IOException) { conflict = true; }
    Check(conflict && store.Load(settings).Document.Find(shared.Id) is not null &&
        store.Load(settings).Document.ForProject(second.Id).Automatic,
        "failed deletion keeps the rule set and every automatic assignment");
    var afterDelete = store.Save(changed, changed.Document.WithoutSet(shared.Id)).Document;
    Check(afterDelete.Find(shared.Id) is null && afterDelete.Find(second.Id) is not null &&
        afterDelete.ForProject(first.Id) is { Automatic: false, RuleSetId: null, IncludeDefault: true, KeepUnmatchedOutput: true } &&
        afterDelete.ForProject(second.Id) == otherPreference with { Automatic = false, RuleSetId = null },
        "deleting a set disables all referencing projects atomically while retaining their other preferences");
    bool missingRejected = false;
    try { afterDelete.AutomaticRules(otherPreference); }
    catch (InvalidDataException) { missingRejected = true; }
    Check(missingRejected, "automatic archiving refuses a missing assignment without falling back to default");
}

static void TestFolderBrowser(string workspace)
{
    var output = Directory.CreateDirectory(Path.Combine(workspace, "Output"));
    var subfolder = output.CreateSubdirectory("Day");
    output.CreateSubdirectory("Empty");
    var archive = Path.Combine(workspace, "Archive");
    var root = new ImageRoot(Guid.NewGuid(), "Root", output.FullName, archive, true);
    var projectId = Guid.NewGuid();
    var outputFolder = new FolderLocation(projectId, root, false, output.FullName);
    File.WriteAllBytes(Path.Combine(output.FullName, "Direct.jpg"), Jpeg("direct"));
    File.WriteAllBytes(Path.Combine(subfolder.FullName, "Nested.jpg"), Jpeg("nested"));
    File.WriteAllText(Path.Combine(output.FullName, "Note.txt"), "not an image");
    Check(FolderBrowser.ReadChildren(outputFolder, default).Select(child => child.Name).SequenceEqual(["Day", "Empty"]),
        "folder browsing lists only actual child folders, including empty folders");
    Check(FolderBrowser.ReadImages(outputFolder, false, default).Images.Select(image => image.RelativePath).SequenceEqual(["Direct.jpg"]) &&
        FolderBrowser.ReadImages(outputFolder, true, default).Images.Select(image => image.RelativePath)
            .ToHashSet(StringComparer.Ordinal).SetEquals(["Direct.jpg", "Day/Nested.jpg"]),
        "the folder gallery supports both direct and recursive images rooted at the registered Output");

    string archiveRoot = root.ArchivePath;
    var archiveFolder = new FolderLocation(projectId, root, true, archiveRoot);
    bool unavailable = false;
    try { FolderBrowser.ReadChildren(archiveFolder, default); }
    catch (DirectoryNotFoundException) { unavailable = true; }
    Check(unavailable && !Directory.Exists(archive), "reading an absent Archive leaves it absent");
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    var project = new Project(projectId, "Folders", models, "", "", [root]);
    var catalog = CatalogService.ReadCatalog([project], project, default);
    var refreshed = CatalogService.ReadImages(project, catalog, [], default, prepareArchive: false);
    Check(refreshed.Images.Length == 2 && !Directory.Exists(archive),
        "a read-only project refresh reloads Output without recreating the absent Archive");

    string retired = Directory.CreateDirectory(Path.Combine(archiveRoot, "Snow", "★Retired")).FullName;
    File.WriteAllBytes(Path.Combine(retired, "Archived.jpg"), Jpeg("archived"));
    Directory.CreateDirectory(Path.Combine(workspace, "OtherArchive"));
    Check(FolderBrowser.ReadChildren(archiveFolder, default).Select(child => child.Name).SequenceEqual(["Snow"]) &&
        FolderBrowser.ReadImages(archiveFolder, true, default).Images is [{ RelativePath: "Snow/★Retired/Archived.jpg", FromArchive: true }],
        "physical Archive browsing stays within the selected project and includes retired folders");
}

static void TestIndependentProject(string workspace)
{
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    string checkpoint = Path.Combine(models, "Cat.safetensors");
    File.WriteAllText(checkpoint, "checkpoint fixture");
    string image = Path.Combine(output, "image_Cat_0001.jpg");
    File.WriteAllBytes(image, Jpeg("independent image"));
    var root = new ImageRoot(Guid.NewGuid(), "Photos", output, Path.Combine(workspace, "IndependentArchive"), true);
    var existing = new Project(Guid.NewGuid(), "Existing", models, "", "",
        [root with { Id = Guid.NewGuid(), ArchivePath = Path.Combine(workspace, "CheckpointArchive") }]);
    var independent = WorkspacePaths.Normalize(new Project(Guid.NewGuid(), " Independent ", "", "", "", [root],
        Kind: ProjectKind.Independent));
    string path = Path.Combine(workspace, "settings.json");
    var settings = new SettingsStore(path);
    settings.Save(WorkspaceSettings.Empty with { Projects = [existing] });
    using (var json = JsonDocument.Parse(File.ReadAllBytes(path)))
        Check(!json.RootElement.GetProperty("projects")[0].TryGetProperty("kind", out _) &&
            settings.Load().Projects.Single().Kind == ProjectKind.Checkpoint,
            "old settings without a project type still load as checkpoint projects");
    settings.Save(settings.Load() with { Projects = [existing, independent], SelectedProjectId = independent.Id });
    var loaded = new SettingsStore(path, readOnly: true).Load();
    independent = loaded.Projects.Single(item => item.Id == loaded.SelectedProjectId);
    Check(independent is { IsIndependent: true, Name: "Independent", CheckpointPath.Length: 0, EvaluationPath.Length: 0,
        ComfyUiPath.Length: 0, ModelFolders.Length: 0 }, "independent project settings round-trip without Checkpoint, ComfyUI or Suite paths");

    var catalog = CatalogService.ReadCatalog(loaded.Projects, independent, default);
    var scan = CatalogService.ReadImages(independent, catalog, [], default, projects: loaded.Projects);
    var folders = FolderBrowser.ReadImages(new(independent.Id, root, false, output), false, default);
    Check(catalog.Checkpoints.Length == 0 && catalog.Groups.Length == 0 && scan.Images.Length == 0 && scan.Warnings.Length == 0 &&
        folders.Images is [{ FullPath: var visible, Problem: null, CheckpointPath: null }] && visible == image &&
        !Directory.Exists(root.ArchivePath), "independent projects inspect their roots and load images on folder selection without classifying them");

    var checkpointCatalog = CatalogService.ReadCatalog(loaded.Projects, existing, default);
    var checkpointScan = CatalogService.ReadImages(existing, checkpointCatalog, [], default, includeArchive: false, projects: loaded.Projects);
    Check(checkpointScan.Images is [{ CheckpointPath: "Cat.safetensors" }] && checkpointScan.Warnings.Length == 0,
        "an independent project sharing Output does not change checkpoint image ownership");
}

static void TestImageFileTransfer(string workspace)
{
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    string archive = Directory.CreateDirectory(Path.Combine(workspace, "Archive")).FullName;
    string external = Directory.CreateDirectory(Path.Combine(workspace, "External")).FullName;
    var root = new ImageRoot(Guid.NewGuid(), "Images", output, archive, true);
    var project = new Project(Guid.NewGuid(), "Transfer", "", "", "", [root], Kind: ProjectKind.Independent);
    var outputFolder = new FolderLocation(project.Id, root, false, output);
    var archiveFolder = new FolderLocation(project.Id, root, true, archive);
    var archiveTarget = ImageFileTransfer.CaptureDestination(project, [project], archiveFolder, default);
    string source = MakeFile(output, "today.jpg");
    string existing = MakeFile(output, "collision.jpg");
    string existingDestination = MakeFile(archive, "collision.jpg");
    string other = MakeFile(external, "notes.txt");
    string directory = Directory.CreateDirectory(Path.Combine(external, "directory.png")).FullName;
    string child = MakeFile(directory, "child.jpg");
    string old = MakeFile(external, "same-path.jpg");
    var oldImage = new ImageEntry(old, Path.GetFileName(old), "", null, null,
        root with { OutputPath = external }, false, []);
    var externalProject = project with { Roots = [oldImage.Root] };
    var cut = ImageOperations.Capture(externalProject, oldImage);
    File.Move(old, old + ".bak");
    MakeFile(external, Path.GetFileName(old));
    string[] offered = [source, existing, other, directory, old];

    var result = ImageFileTransfer.Execute(archiveTarget, offered, move: true, [cut], (_, _) => false, null, default);
    Check(result.Completed.SequenceEqual([source]) && result.Skipped == 1 && result.Failed == 1 && !result.AllMoved(offered.Length),
        "mixed and partially failed move is never reported as a whole-list move");
    Check(!File.Exists(source) && File.Exists(Path.Combine(archive, "today.jpg")) &&
        new[] { existing, existingDestination, other, child, old }.All(File.Exists),
        "today's image moves to raw Archive while nonimages, folders, conflicts, and replacement files remain");
    var view = FolderBrowser.ReadImages(archiveFolder, false, default);
    Check(view.Images.Any(image => image.Name == "today.jpg") && File.Exists(existingDestination),
        "an image placed directly in an Archive root remains visible in folder view");

    string copy = MakeFile(external, "copy.jpg");
    var outputTarget = ImageFileTransfer.CaptureDestination(project, [project], outputFolder, default);
    result = ImageFileTransfer.Execute(outputTarget, [copy], move: false, [], (_, _) => false, null, default);
    string copied = Path.Combine(output, "copy.jpg");
    Check(result.Completed.SequenceEqual([copy]) && File.Exists(copy) && File.ReadAllBytes(copied).SequenceEqual(File.ReadAllBytes(copy)) &&
        File.GetLastWriteTimeUtc(copied) == File.GetLastWriteTimeUtc(copy), "copy preserves the original bytes and last-write timestamp");

    var image = view.Images.Single(item => item.Name == "today.jpg");
    ImageFileTransfer.Rename(ImageOperations.Capture(project, image), archiveTarget, "renamed", null, default);
    Check(File.Exists(Path.Combine(archive, "renamed.jpg")) && !File.Exists(image.FullPath),
        "rename supports a regular image in the Archive root");
    Directory.Move(output, Path.Combine(workspace, "previous-output"));
    Directory.CreateDirectory(output);
    result = ImageFileTransfer.Execute(outputTarget, [copy], move: true, [], (_, _) => false, null, default);
    Check(result.Failed == 1 && File.Exists(copy) && !File.Exists(copied),
        "replacement destination aborts the batch before moving sources");

    var olderCopy = ImageClipboard.BeginRequest(42);
    var newerCopy = ImageClipboard.BeginRequest(42);
    Check(!ImageClipboard.IsCurrent(olderCopy, 42) && ImageClipboard.IsCurrent(newerCopy, 42) &&
        !ImageClipboard.IsCurrent(newerCopy, 43), "a late clipboard preparation cannot overwrite a newer request or an external write");

    var effects = System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Move;
    Check(ShellImageTransfer.ChooseDropEffect(effects, System.Windows.DragDropKeyStates.None, sameVolume: false) ==
          System.Windows.DragDropEffects.Copy &&
        ShellImageTransfer.ChooseDropEffect(effects, System.Windows.DragDropKeyStates.None, sameVolume: true) ==
          System.Windows.DragDropEffects.Move &&
        ShellImageTransfer.ChooseDropEffect(effects, System.Windows.DragDropKeyStates.ShiftKey, sameVolume: false) ==
          System.Windows.DragDropEffects.Move, "multiple or uncertain volumes default to copy and Shift explicitly selects move");
    Check(ImageFileTransfer.SameVolume([copy], archive), "same-volume detection uses the real backing volume");

    static string MakeFile(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, Jpeg("transfer fixture"));
        return path;
    }
}

static void TestIndependentArchive(string workspace)
{
    var first = Root("First");
    var second = Root("Second");
    var project = new Project(Guid.NewGuid(), "Independent sorting", "", "", "", [first, second], Kind: ProjectKind.Independent);
    Project[] projects = [project];
    string history = Path.Combine(workspace, "Runtime");
    string old = Save(first.OutputPath, "A/nested/old.jpg", "snow");
    string unmatched = Save(first.OutputPath, "A/other.jpg", "sun");
    string today = DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
    string recent = Save(first.OutputPath, "A/recent.jpg", "snow", recent: true);
    string recentFolder = Save(first.OutputPath, $"A/{today}/20261332/old.jpg", "snow");
    string otherFolder = Save(first.OutputPath, "AB/old.jpg", "snow");
    string otherRoot = Save(second.OutputPath, "A/old.jpg", "snow");
    string archiveDefault = Path.Combine(ArchiveLabels.Prepare(first.ArchivePath, "default"), "$$$");
    string defaultInScope = Save(archiveDefault, "A/before.jpg", "snow");
    string defaultOutside = Save(archiveDefault, "AB/before.jpg", "snow");
    var folder = FolderOperations.Capture(new(project.Id, first, false, Path.Combine(first.OutputPath, "A")), default);
    var snow = new ArchiveRule(Guid.NewGuid(), true, ["snow"], false, "Snow");
    var plan = ArchiveHistory.PlanByRules(projects, project, [], null, [snow], default, includeDefault: true, folder: folder);
    Check(plan.Independent && plan.Unmatched == 1 && plan.Candidates.Select(item => item.Image.FullPath).ToHashSet()
        .SetEquals([old, defaultInScope]) && plan.Warnings.Contains(UiText.Format("IndependentArchiveDateExcluded", 2)),
        "independent folder sorting includes nested Output and corresponding default images, and excludes today's images and other scopes");
    Check(plan.Candidates.All(candidate => candidate.Image.ContentVersion is null),
        "independent sorting without a comment cache skips image versions for Output and default");
    string late = Save(first.OutputPath, "A/late.jpg", "snow");
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => false, null, plan: plan);
    string labelPath = Path.Combine(first.ArchivePath, "Snow", "$$$");
    Check(!File.Exists(old) && !File.Exists(defaultInScope) && File.Exists(Path.Combine(labelPath, "A", "nested", "old.jpg")) &&
        File.Exists(Path.Combine(labelPath, "A", "before.jpg")) && new[] { recent, recentFolder, late, otherFolder, otherRoot, defaultOutside }.All(File.Exists),
        "independent sorting moves only approved files into the reserved owner folder with Output-relative paths");

    var byComment = ArchiveHistory.PlanByComment(projects, project, [], null, ["sun"], default, folder: folder);
    Check(byComment.Candidates is [{ Image.FullPath: var match }] && match == unmatched,
        "independent JPEG comment archiving can target an Output folder");
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => false, null, plan: byComment, label: "Sun");
    var all = ArchiveHistory.PlanByRules(projects, project, [], null, [snow], default);
    Check(all.Candidates.Select(item => item.Image.FullPath).ToHashSet().SetEquals([late, otherFolder, otherRoot]),
        "independent project-wide sorting covers every enabled root and defaults stay out unless included");
    var preference = new ProjectArchiveRules(project.Id, [snow], IncludeDefault: false, KeepUnmatchedOutput: true);
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => false, null, automaticRules: preference);
    Check(new[] { late, otherFolder, otherRoot }.All(path => !File.Exists(path)) &&
        File.Exists(Path.Combine(second.ArchivePath, "Snow", "$$$", "A", "old.jpg")),
        "independent automatic sorting uses the same dedicated Archive layouts");

    Save(Path.Combine(first.ArchivePath, "Unmanaged", "$$$"), "ignored.jpg", "snow");
    var totals = CatalogService.CountIndependentImages(project, projects, default);
    Check(!totals.IsPartial && totals.OutputCount == 2 && totals.Labels["Snow"].Count == 5 &&
        totals.Labels["Snow"].OutputPaths.SequenceEqual([first.OutputPath, second.OutputPath]) &&
        totals.Labels["Sun"].Count == 1 && totals.Labels["default"].Count == 1 && !totals.Labels.ContainsKey("Unmanaged"),
        "independent counts cover both enabled roots and ignore unmanaged Archive folders");

    var scopedRestore = ArchiveHistory.PlanLabelRestore(project, "Snow", default, projects: projects, rootId: second.Id);
    Check(scopedRestore.Candidates is [{ Source.OutputPath: var restored }] && restored == otherRoot,
        "a right-clicked Archive label plans a restore for only its own reference root");
    ArchiveHistory.Run(history, projects, project, [], null, true, (_, _) => false, null, restorePlan: scopedRestore);
    totals = CatalogService.CountIndependentImages(project, projects, default);
    Check(File.Exists(otherRoot) && totals.OutputCount == 3 && totals.Labels["Snow"].Count == 4 &&
        totals.Labels["Snow"].OutputPaths.SequenceEqual([first.OutputPath]),
        "independent counts follow scoped restores and the other root's same label stays in Archive");

    var relabel = ArchiveHistory.PlanLabelRestore(project, "Snow", default, returnToDefault: true, projects: projects);
    ArchiveHistory.Run(history, projects, project, [], null, true, (_, _) => false, null, restorePlan: relabel);
    Check(File.Exists(Path.Combine(first.ArchivePath, "default", "$$$", "A", "nested", "old.jpg")),
        "independent archives return to default without changing their original Output path");
    File.WriteAllText(late, "keep this conflicting Output file");
    ArchiveHistory.Run(history, projects, project, [], null, true, (_, _) => false, null);
    Check(new[] { old, unmatched, otherFolder, otherRoot }.All(File.Exists) &&
        File.ReadAllText(late) == "keep this conflicting Output file" && File.Exists(Path.Combine(archiveDefault, "A", "late.jpg")),
        "independent project restore returns images to their original roots and leaves conflicts untouched");

    ImageRoot Root(string name) => new(Guid.NewGuid(), name, Directory.CreateDirectory(Path.Combine(workspace, name)).FullName,
        Path.Combine(workspace, name + "Archive"), true);

    static string Save(string root, string relative, string comment, bool recent = false)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Jpeg(comment));
        File.SetLastWriteTimeUtc(path, recent ? DateTime.UtcNow : new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static void TestFolderOperations(string workspace)
{
    var models = Directory.CreateDirectory(Path.Combine(workspace, "Models"));
    File.WriteAllText(Path.Combine(models.FullName, "Cat.safetensors"), "current project");
    var otherModels = Directory.CreateDirectory(Path.Combine(workspace, "OtherModels"));
    File.WriteAllText(Path.Combine(otherModels.FullName, "Dog.safetensors"), "other project");
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    string archive = Path.Combine(workspace, "Archive");
    var root = new ImageRoot(Guid.NewGuid(), "Images", output, archive, true);
    var project = new Project(Guid.NewGuid(), "Current", models.FullName, "", "", [root]);
    var other = new Project(Guid.NewGuid(), "Other", otherModels.FullName, "", "",
        [root with { Id = Guid.NewGuid(), ArchivePath = Path.Combine(workspace, "OtherArchive") }]);
    string selected = Path.Combine(output, "Selected");
    Directory.CreateDirectory(selected);
    var folder = new FolderLocation(project.Id, root, false, selected);
    string eligible = Save("Selected/20200101/extra/image_Cat_0001.jpg");
    string removed = Save("Selected/20200101/extra/image_Cat_0002.jpg");
    string foreign = Save("Selected/20200101/image_Dog_0001.jpg");
    string unknown = Save("Selected/20200101/image_Missing_0001.jpg");
    string held = Save("Selected/20200101/image_Held_0001.jpg");
    string today = Save($"Selected/{DateTime.Today:yyyyMMdd}/image_Cat_0002.jpg");
    string unmatchedToday = Save($"Selected/{DateTime.Today:yyyyMMdd}/image_Missing_0002.jpg");
    string currentWrite = Save("Selected/20200101/image_Cat_today.jpg");
    File.SetLastWriteTime(currentWrite, DateTime.Now);
    string outside = Save("Outside/20200101/image_Cat_0003.jpg");
    HeldLabel[] holds = [new(output, "Held")];
    var plan = ArchiveHistory.PlanManualArchive([project, other], project, holds, selection: null,
        FolderOperations.Capture(folder, default), ruleSet: null, default);
    Check(plan.Candidates.Select(candidate => candidate.Image.FullPath).ToHashSet().SetEquals([eligible, removed, unknown]) &&
        plan.Warnings.Contains(UiText.Format("FolderArchiveOwnershipExcluded", 2)) &&
        plan.Warnings.Contains(UiText.Format("FolderArchiveDateExcluded", 3)) && !Directory.Exists(archive),
        "folder archive includes unmatched older images and excludes held, foreign, and date-ineligible images without writing");
    string late = Save("Selected/20200101/extra/image_Cat_0004.jpg");
    File.Delete(removed);
    string history = Path.Combine(workspace, "Runtime");
    ArchiveHistory.Run(history, [project, other], project, holds, null, false, (_, _) => false, null, plan: plan, label: "Folder test");
    string managed = root.ArchivePath;
    string moved = Directory.EnumerateFiles(managed, "image_Cat_0001.jpg", SearchOption.AllDirectories).Single();
    string expectedSuffix = Path.Combine("Selected", "20200101", "extra", "image_Cat_0001.jpg");
    Check(moved.EndsWith(expectedSuffix, StringComparison.Ordinal) && !File.Exists(eligible) &&
        new[] { foreign, held, today, unmatchedToday, currentWrite, outside, late }.All(File.Exists),
        "folder archive moves approved files to the chosen label with Output-relative paths and leaves later additions alone");

    string unknownRelative = Path.GetRelativePath(output, unknown);
    string archivedUnknown = Path.Combine(managed, "Folder test", "$$$", unknownRelative);
    var catalog = CatalogService.ReadCatalog([project, other], project, default);
    var scan = CatalogService.ReadImages(project, catalog, holds, default);
    Check(!File.Exists(unknown) && File.Exists(archivedUnknown) && scan.Images.Any(image => image.FullPath == archivedUnknown &&
        image.CheckpointPath is null && image.Problem == UiText.Get("ArchivedAsUnassigned")),
        "folder archive stores unmatched images under the reserved owner and keeps them visible as unassigned");
    var toDefault = ArchiveHistory.PlanLabelRestore(project, "Folder test", default, returnToDefault: true);
    ArchiveHistory.Run(history, [project, other], project, holds, null, true, (_, _) => false, null, restorePlan: toDefault);
    string defaultUnknown = Path.Combine(managed, "default", "$$$", unknownRelative);
    Check(File.Exists(defaultUnknown) && !File.Exists(archivedUnknown),
        "returning the label to default preserves the reserved owner and original relative path");
    var restore = ArchiveHistory.PlanUnassignedRestore(project, default);
    Check(restore.Candidates.Length == 1 && restore.Candidates[0].Source.OutputPath == unknown,
        "unassigned restore recognizes the reserved owner and recovers the registered Output path");
    ArchiveHistory.Run(history, [project, other], project, holds, null, true, (_, _) => false, null, restorePlan: restore);
    Check(File.Exists(unknown) && !File.Exists(defaultUnknown), "the reserved owner round-trips to the original Output file");

    var mutable = folder with { FullPath = Directory.CreateDirectory(Path.Combine(output, "Mutable")).FullName };
    File.WriteAllText(Path.Combine(mutable.FullPath, "note.txt"), "keep this");
    var verified = FolderOperations.Capture(mutable, default);
    Reject(() => FolderOperations.Rename(verified, "New", [project, other], null, default));
    Check(File.Exists(Path.Combine(mutable.FullPath, "note.txt")), "folder rename preserves a shared reference root");
    Reject(() => FolderOperations.Rename(verified, "Outside", [project], null, default));
    Reject(() => FolderOperations.Rename(verified, "CON.json", [project], null, default));
    var renamed = FolderOperations.Rename(verified, "Renamed", [project], null, default);
    Check(!Directory.Exists(mutable.FullPath) && File.ReadAllText(Path.Combine(renamed.FullPath, "note.txt")) == "keep this",
        "folder rename rejects collisions and reserved names and preserves non-image files");
    var preview = FolderOperations.Capture(renamed, default);
    Directory.Move(renamed.FullPath, Path.Combine(output, "Moved externally"));
    Directory.CreateDirectory(renamed.FullPath);
    Reject(() => FolderOperations.Rename(preview, "Was replaced", [project], null, default));
    Check(Directory.Exists(renamed.FullPath) && !Directory.Exists(Path.Combine(output, "Was replaced")),
        "folder rename rejects a different directory substituted after confirmation");

    string label = Path.Combine(managed, "Folder test");
    string retired = Directory.CreateDirectory(Path.Combine(label, "★Retired")).FullName;
    var labelFolder = new FolderLocation(project.Id, root, true, label);
    Reject(() => FolderOperations.Rename(FolderOperations.Capture(labelFolder, default), "New Label", [project], null, default));
    Reject(() => FolderOperations.Rename(FolderOperations.Capture(folder with { FullPath = output }, default), "New Output", [project], null, default));
    Check(Directory.Exists(retired) && Directory.Exists(output),
        "folder mutations protect the registered root and parent folders containing retired checkpoints");

    string Save(string relative)
    {
        string path = Path.Combine(output, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Jpeg(null));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }

    static void Reject(Action attempt)
    {
        try { attempt(); }
        catch (Exception error) when (error is IOException or ArgumentException) { return; }
        throw new InvalidOperationException("Unsafe folder modification succeeded.");
    }
}

static void TestManualArchive(string workspace)
{
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    foreach (string name in new[] { "Cat", "Dog", "Fox" })
        File.WriteAllText(Path.Combine(models, name + ".safetensors"), name);
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    var root = new ImageRoot(Guid.NewGuid(), "Images", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Current", models, "", "", [root]);
    string cat = Save("image_Cat_0001.jpg", "snow portrait");
    string dog = Save("image_Dog_0002.jpg", "portrait");
    string fox = Save("image_Fox_0003.jpg", "snow");
    string none = Save("image_None_0004.jpg", "snow");
    string noRule = Save("image_Dog_0005.jpg", "night");
    var rules = new ArchiveRuleSet(Guid.NewGuid(), "Season", [
        new(Guid.NewGuid(), true, ["snow"], false, "Snow"),
        new(Guid.NewGuid(), true, ["portrait"], false, "Portrait")]);
    var selection = new HashSet<string>(StringComparer.Ordinal) { "Cat.safetensors", "Dog.safetensors" };
    var plan = ArchiveHistory.PlanManualArchive([project], project, [], selection, null, rules, default);
    Check(plan.Candidates.Length == 2 && plan.CheckpointCount == 2 && plan.Unmatched == 1 &&
        plan.Candidates.Single(item => item.Image.FullPath == cat).Rule?.Label == "Snow" &&
        plan.Candidates.Single(item => item.Image.FullPath == dog).Rule?.Label == "Portrait",
        "manual rules preview honors multiple selected checkpoints and first-match order");
    string late = Save("image_Cat_0006.jpg", "snow");
    string history = Path.Combine(workspace, "Runtime");
    ArchiveHistory.Run(history, [project], project, [], selection, false, (_, _) => false, null, plan: plan);
    Check(!File.Exists(cat) && !File.Exists(dog) && new[] { fox, none, noRule, late }.All(File.Exists),
        "manual rules execute the approved checkpoint plan and leave late additions and unmatched files in Output");

    var scope = new FolderLocation(project.Id, root, false, output);
    var folder = FolderOperations.Capture(scope, default);
    var folderPlan = ArchiveHistory.PlanManualArchive([project], project, [], null, folder, rules, default);
    Check(folderPlan.Candidates.Length == 3 && folderPlan.Unmatched == 1 &&
        folderPlan.Candidates.Single(item => item.Image.FullPath == none).Rule?.Label == "Snow",
        "manual folder rules can match a saved label for images with no checkpoint");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => false, null, plan: folderPlan);
    Check(File.Exists(Path.Combine(root.ArchivePath, "Snow", "$$$", "20200101", Path.GetFileName(none))) &&
        File.Exists(noRule),
        "manual folder rules route no-checkpoint images to the matching label's reserved folder");

    var settings = new SettingsStore(Path.Combine(workspace, "settings.json"));
    var options = new ManualArchiveOptions(project.Id, UseRules: true, Label: "Previous", RuleSetId: rules.Id);
    var automatic = new ArchivePreference(project.Id, Automatic: true, Confirmed: true, RuleSetId: Guid.NewGuid());
    settings.Save(WorkspaceSettings.Empty with { Projects = [project], ArchivePreferences = [automatic], ManualArchives = [options] });
    var reloaded = new SettingsStore(Path.Combine(workspace, "settings.json")).Load();
    Check(reloaded.ManualArchives is [var remembered] && remembered == options &&
        reloaded.ArchivePreferences is [var otherPreference] && otherPreference == automatic,
        "manual archive options round-trip with a stable set id independently of automatic archive");

    string Save(string name, string comment)
    {
        string date = Directory.CreateDirectory(Path.Combine(output, "20200101")).FullName;
        string path = Path.Combine(date, name);
        File.WriteAllBytes(path, Jpeg(comment));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static void TestArchiveLabels(string workspace)
{
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    File.WriteAllText(Path.Combine(models, "Known.safetensors"), "checkpoint");
    string history = Path.Combine(workspace, "History");
    var primary = Root("Primary");
    var secondary = Root("Secondary");
    var project = new Project(Guid.NewGuid(), "Archive labels", models, "", "", [primary, secondary]);
    string primaryArchive = primary.ArchivePath;
    string oldAssigned = OldImage(primary, "Known-legacy", "image_Known_0001.jpg", "Known.safetensors");
    string oldUnassigned = OldImage(secondary, ArchiveDirectory.UnassignedFolderName, "image_Unknown_0001.jpg", null);
    string unrecorded = OldImage(primary, "Loose", "without-receipt.jpg", null);
    string retired = OldImage(primary, "★Retired", "retired.jpg", null);
    var catalog = CatalogService.ReadCatalog([project], project, default);
    var scan = CatalogService.ReadImages(project, catalog, [], default);
    Check(scan.Images.Length == 0, "legacy folders are omitted from the label catalog");

    string fantasy = Save(primary, "image_Known_0002.jpg", "fantasy");
    string secondFantasy = Save(secondary, "image_Known_0002.jpg", "fantasy");
    string portrait = Save(primary, "image_Known_0003.jpg", "portrait");
    string unknown = Save(primary, "image_Unknown_0002.jpg", "fantasy");
    var plan = ArchiveHistory.PlanByComment([project], project, [], null, ["fantasy"], default);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: plan, label: "Fantasy");
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null);
    var unassigned = ArchiveHistory.PlanUnassigned([project], project, [], default);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: unassigned, label: "fantasy");
    Check(Directory.GetFiles(history, "*.json", SearchOption.AllDirectories).Length == 0,
        "archiving no longer creates move records");

    scan = CatalogService.ReadImages(project, catalog, [], default);
    Check(scan.Images.Count(image => image.ArchiveLabel?.Equals("Fantasy", StringComparison.OrdinalIgnoreCase) == true &&
        JpegComments.ReadImage(project, image, default) == "fantasy") == 3 &&
        scan.Images.Single(image => image.Name == Path.GetFileName(portrait)).ArchiveLabel == ArchiveLabels.Default &&
        scan.Images.Single(image => image.Name == Path.GetFileName(unknown)).CheckpointPath is null,
        "labelled checkpoint and unassigned images are readable across roots while ordinary Archive uses default");
    var defaultImage = scan.Images.Single(image => image.ArchiveLabel == ArchiveLabels.Default);
    Check(defaultImage.ArchiveBadgeText == "" &&
        (defaultImage with { ArchiveLabel = "Fantasy" }).ArchiveBadgeText == "F" &&
        (defaultImage with { ArchiveLabel = "風景" }).ArchiveBadgeText == "風" &&
        (defaultImage with { ArchiveLabel = "𠮷野" }).ArchiveBadgeText == "𠮷" &&
        (defaultImage with { ArchiveLabel = "e\u0301clair" }).ArchiveBadgeText == "e\u0301",
        "default has an empty badge and other labels use a full first text element");

    string unrelatedPath = defaultImage.FullPath;
    var checkingRestore = new List<ArchiveProgress>();
    ArchiveHistory.ArchiveRestorePlan labelRestore;
    using (File.Open(unrelatedPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        labelRestore = ArchiveHistory.PlanLabelRestore(project, "FANTASY", default, checkingRestore.Add);
        Check(labelRestore.Candidates.Length == 3 && labelRestore.Warnings.Length == 0 &&
            checkingRestore[^1] == new ArchiveProgress(ArchiveProgressStage.CheckingRestoreImages, 3, 3),
            "label restore checks only files under the selected label");
    }
    string late = Save(primary, "image_Known_0004.jpg", "fantasy");
    plan = ArchiveHistory.PlanByComment([project], project, [], null, ["fantasy"], default);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: plan, label: "Fantasy");
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null, restorePlan: labelRestore);
    Check(File.Exists(fantasy) && File.Exists(secondFantasy) && File.Exists(unknown) && !File.Exists(portrait) && !File.Exists(late) &&
        !Directory.Exists(Path.Combine(secondary.ArchivePath, "Fantasy")) &&
        new[] { oldAssigned, oldUnassigned, retired, unrecorded }.All(File.Exists),
        "confirmed label restore keeps other labels and late moves out of scope and prunes empty label folders");

    bool refused = false;
    try { ArchiveLabels.Prepare(primaryArchive, "Loose"); }
    catch (IOException) { refused = true; }
    Check(refused && File.Exists(unrecorded), "a label name collision leaves an existing legacy folder untouched");
    foreach (string bad in new[] { "..", @"folder\child", "CON.jpg", "build.", "LPT²", "_Unclassified", "★copy" })
    {
        refused = false;
        try { ArchiveLabels.Normalize(bad); }
        catch (ArgumentException) { refused = true; }
        Check(refused, $"invalid archive label rejected: {bad}");
    }
    Check(ArchiveLabels.FromCommentCondition(" 白い ドレス 😀 ") == "白い ドレス 😀" &&
        ArchiveLabels.FromCommentCondition(@"dress:blue/white\lace.") == "dress_blue_white_lace",
        "suggested archive labels keep Unicode and replace invalid folder characters");
    Check(ArchiveLabels.FromCommentCondition("CON.jpg") == "_CON.jpg" &&
        ArchiveLabels.FromCommentCondition("_Unclassified") == "__Unclassified" &&
        ArchiveLabels.FromCommentCondition("★copy") == "_★copy" &&
        ArchiveLabels.FromCommentCondition("...") == "_",
        "suggested archive labels avoid Windows devices and Archive reserved names");
    string almostFull = new('a', 254);
    Check(ArchiveLabels.FromCommentCondition(almostFull + "😀") == almostFull &&
        ArchiveLabels.FromCommentCondition("★" + new string('a', 300)).Length == 255,
        "suggested archive labels fit the folder limit without splitting surrogate pairs");

    var owner = catalog.Checkpoints.Single();
    Check(ImageOperations.FindArchiveFolders(owner, primary).Count(folder =>
        ArchiveLabels.IsLabelFolder(Path.GetDirectoryName(folder)!)) == 2, "retirement finds the checkpoint in every label");
    ImageOperations.MarkArchive(owner, null);
    Check(!ImageOperations.FindArchiveFolders(owner, primary).Any() &&
        ArchiveHistory.PlanLabelRestore(project, "Fantasy", default).Candidates.Length == 0 &&
        Directory.GetDirectories(Path.Combine(primaryArchive, "Fantasy"), "★*").Length == 1,
        "retirement preserves the label and excludes starred images from restoration");

    ImageRoot Root(string name) => new(Guid.NewGuid(), name, Directory.CreateDirectory(Path.Combine(workspace, name)).FullName,
        Path.Combine(workspace, "Archive", name), true);

    string Save(ImageRoot root, string name, string comment)
    {
        string path = Path.Combine(root.OutputPath, "20200101", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Jpeg(comment));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }

    string OldImage(ImageRoot root, string folder, string name, string? checkpoint)
    {
        string archive = root.ArchivePath;
        string dest = Path.Combine(archive, folder, "20200101", name);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string output = Save(root, name, "legacy");
        File.Move(output, dest);
        if (checkpoint is not null)
            File.WriteAllText(Path.Combine(archive, folder, ArchiveDirectory.CheckpointOwnerFileName),
                System.Text.Json.JsonSerializer.Serialize(new { checkpointRelativePath = checkpoint }));
        return dest;
    }
}

static void TestDedicatedArchive(string workspace)
{
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    File.WriteAllText(Path.Combine(models, "Cat.safetensors"), "checkpoint");
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    var root = new ImageRoot(Guid.NewGuid(), "Images", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Current", models, "", "", [root]);
    string journal = Path.Combine(Directory.CreateDirectory(Path.Combine(workspace, "Data")).FullName, "archive-migration.json");
    string relative = Path.Combine("nested", "20200101", "image_Cat_0001.jpg");
    string labelRelative = Path.Combine("Snow", "Cat", relative);
    string legacy = ArchiveMigration.LegacyPath(root.ArchivePath, project.Id, root.Id);
    string backup = ArchiveMigration.BackupPath(root.ArchivePath);
    string previousImage = CreateLegacy(project, root);
    string otherScope = ArchiveMigration.LegacyPath(root.ArchivePath, Guid.NewGuid(), Guid.NewGuid());
    string otherFile = Path.Combine(Directory.CreateDirectory(otherScope).FullName, "keep.txt");
    File.WriteAllText(otherFile, "unregistered data");

    var other = new Project(Guid.NewGuid(), "Other", models, "", "", [root with { Id = Guid.NewGuid(), ArchivePath = Path.Combine(workspace, "OtherArchive") }]);
    Check(ReferenceRootCheck.Inspect(project, default, projects: [project, other]).Conflicts.Count == 0,
        "projects can share an Output when their Archive folders are dedicated");
    foreach (string conflict in new[] { root.ArchivePath, Path.Combine(root.ArchivePath, "nested"), workspace, output })
    {
        var overlap = other with { Roots = [other.Roots[0] with { ArchivePath = conflict, Enabled = false }] };
        Check(ReferenceRootCheck.Inspect(project, default, projects: [project, overlap]).Conflicts.Any(item => item.Affects(root.Id)) &&
            ReferenceRootCheck.Inspect(overlap, default, projects: [project, overlap]).Conflicts.Count > 0,
            $"archive overlap is detected across projects in both directions ({Path.GetFileName(conflict)})");
    }
    var shared = other with { Roots = [other.Roots[0] with { ArchivePath = root.ArchivePath }] };
    Check(ArchiveMigration.Run([project, shared], project, journal, default).Length > 0 && File.Exists(previousImage) && !Directory.Exists(backup),
        "migration leaves a registered shared Archive untouched");
    var aliased = other with { Roots = [other.Roots[0] with { ArchivePath = @"\\?\" + root.ArchivePath }] };
    Check(!WorkspacePaths.Overlap(root.ArchivePath, aliased.Roots[0].ArchivePath) &&
        ReferenceRootCheck.Inspect(project, default, projects: [project, aliased]).Conflicts.Any(item => item.Affects(root.Id)),
        "a different Windows path spelling of the same Archive is rejected after physical resolution");
    File.WriteAllText(backup, "existing backup");
    Check(ArchiveMigration.Run([project], project, journal, default).Length > 0 && File.Exists(previousImage) && File.ReadAllText(backup) == "existing backup",
        "migration leaves an existing backup location untouched");
    File.Delete(backup);

    var oldCatalog = CatalogService.ReadCatalog([project], project, default);
    Check(!CatalogService.ReadImages(project, oldCatalog, [], default, prepareArchive: false).Images.Any(image => image.FromArchive) &&
        File.Exists(previousImage) && !Path.Exists(backup), "read-only Archive scan leaves the legacy directory untouched");

    SaveInterrupted(project, root);
    Directory.Move(root.ArchivePath, backup);
    Directory.CreateDirectory(root.ArchivePath);
    string replacement = Path.Combine(root.ArchivePath, "foreign.txt");
    File.WriteAllText(replacement, "replacement data");
    string savedUnderBackup = Path.Combine(ArchiveMigration.LegacyPath(backup, project.Id, root.Id), labelRelative);
    Check(ArchiveMigration.Run([project], project, journal, default).Length > 0 && File.Exists(journal) &&
        File.Exists(savedUnderBackup) && File.ReadAllText(replacement) == "replacement data",
        "recovery refuses to overwrite a replacement Archive after the first rename");
    File.Delete(replacement);
    Directory.Delete(root.ArchivePath);

    string[] warnings = ArchiveMigration.Run([project], project, journal, default);
    if (warnings.Length != 0)
        throw new InvalidOperationException(string.Join(Environment.NewLine, warnings));
    string archived = Path.Combine(root.ArchivePath, labelRelative);
    Check(File.ReadAllBytes(archived).SequenceEqual(Jpeg("preserve this")) &&
        File.Exists(Path.Combine(backup, Path.GetRelativePath(root.ArchivePath, otherFile))) &&
        ArchiveLabels.IsLabelFolder(Path.Combine(root.ArchivePath, "Snow")) &&
        !Directory.Exists(legacy) && !File.Exists(savedUnderBackup) && !File.Exists(journal) &&
        !Directory.EnumerateFiles(root.ArchivePath).Any() && !Directory.EnumerateFileSystemEntries(output).Any(),
        "migration preserves labels, relative paths and bytes, and leaves unrelated data exclusively in the backup");
    Check(ArchiveMigration.Run([project], project, journal, default).Length == 0 && File.Exists(archived),
        "reopening an already migrated archive leaves both directories in place");

    var restore = ArchiveHistory.PlanLabelRestore(project, "Snow", default, projects: [project, other]);
    Check(restore.Candidates is [{ Source.OutputPath: var restored }] && restored == Path.Combine(output, relative),
        "normal Archive restore can resolve the original Output after migration");

    var secondRoot = root with { Id = Guid.NewGuid(), ArchivePath = Path.Combine(workspace, "SecondArchive") };
    var second = project with { Id = Guid.NewGuid(), Roots = [secondRoot] };
    CreateLegacy(second, secondRoot);
    SaveInterrupted(second, secondRoot);
    string secondBackup = ArchiveMigration.BackupPath(secondRoot.ArchivePath);
    Directory.Move(secondRoot.ArchivePath, secondBackup);
    Directory.Move(ArchiveMigration.LegacyPath(secondBackup, second.Id, secondRoot.Id), secondRoot.ArchivePath);
    Check(ArchiveMigration.Run([project, second], project, journal, default).Length == 0 && !File.Exists(journal) &&
        File.Exists(Path.Combine(secondRoot.ArchivePath, labelRelative)),
        "recovery recognizes both completed renames even when another project opens first");

    string CreateLegacy(Project owner, ImageRoot source)
    {
        string location = ArchiveMigration.LegacyPath(source.ArchivePath, owner.Id, source.Id);
        string label = ArchiveLabels.Prepare(location, "Snow");
        const string ownerPath = "Cat.safetensors";
        string folder = Directory.CreateDirectory(Path.Combine(label, "Cat")).FullName;
        File.WriteAllText(Path.Combine(folder, ArchiveDirectory.CheckpointOwnerFileName),
            JsonSerializer.Serialize(new { checkpointRelativePath = ownerPath }));
        string image = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        File.WriteAllBytes(image, Jpeg("preserve this"));
        return image;
    }

    void SaveInterrupted(Project owner, ImageRoot source)
    {
        string physicalParent = ArchiveDirectory.ResolveExistingPath(workspace);
        string archive = ArchiveDirectory.ResolveExistingPath(source.ArchivePath);
        using var original = VerifiedFile.OpenDirectory(archive, physicalParent);
        using var contents = VerifiedFile.OpenDirectory(ArchiveMigration.LegacyPath(archive, owner.Id, source.Id), physicalParent);
        var state = new ArchiveMigration.State(owner.Id, source.Id, source.ArchivePath, original.Stamp, contents.Stamp);
        SettingsStore.SaveAtomic(journal, expected: null, JsonSerializer.SerializeToUtf8Bytes(state));
    }
}

static void TestArchiveFolderReuse(string workspace)
{
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    string model = Path.Combine(models, "Known.safetensors");
    File.WriteAllText(model, "checkpoint");
    string output = Directory.CreateDirectory(Path.Combine(workspace, "Output")).FullName;
    var root = new ImageRoot(Guid.NewGuid(), "Root", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Folder reuse", models, "", "", [root]);
    var checkpoint = new Checkpoint(project, "Known.safetensors", model, "Known");
    var folders = new Dictionary<ArchiveFolderKey, string>();
    const string label = "Fantasy";
    const string ownerFile = ArchiveDirectory.CheckpointOwnerFileName;

    var first = Image("image_Known_0001.jpg");
    string destination = ImageOperations.PrepareArchiveDestination(first, checkpoint, root, label, folders);
    string original = Path.GetDirectoryName(destination)!;
    string labelFolder = Path.GetDirectoryName(original)!;
    string earlier = Directory.CreateDirectory(Path.Combine(labelFolder, "00-earlier")).FullName;
    File.Copy(Path.Combine(original, ownerFile), Path.Combine(earlier, ownerFile));

    string winter = ImageOperations.PrepareArchiveDestination(first, checkpoint, root, "Winter", folders);
    Check(folders.Count == 2 && winter != destination &&
        ImageOperations.PrepareArchiveDestination(first, checkpoint, root, " fantasy ", folders) == destination,
        "alternating labels reuse their own verified checkpoint folders independent of label casing");

    var second = Image(Path.Combine("20200101", "image_Known_0002.jpg"));
    string reused = ImageOperations.PrepareArchiveDestination(second, checkpoint, root, label, folders);
    Check(ImageOperations.PrepareArchiveDestination(first, checkpoint, root, label)
            .StartsWith(earlier + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
        reused == Path.Combine(original, second.RelativePath) && Directory.Exists(Path.GetDirectoryName(reused)),
        "an archive run reuses its checkpoint folder while creating missing child folders");

    File.Delete(Path.Combine(earlier, ownerFile));
    Directory.Delete(earlier);
    string renamed = Path.Combine(labelFolder, "Renamed");
    Directory.Move(original, renamed);
    Directory.CreateDirectory(original);
    File.WriteAllText(Path.Combine(original, ownerFile), """{"checkpointRelativePath":"Different.safetensors"}""");
    string rebound = ImageOperations.PrepareArchiveDestination(second, checkpoint, root, label, folders);
    Check(rebound == Path.Combine(renamed, second.RelativePath) &&
        folders[new(root.Id, checkpoint.RelativePath, label.ToUpperInvariant())] == renamed,
        "a cached archive folder with a changed owner is discovered again before use");

    ImageEntry Image(string relative)
    {
        string path = Path.Combine(output, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Jpeg(null));
        return new(path, relative, root.Name, checkpoint.RelativePath, null, root, false, []);
    }
}

static void TestRestoreFolderReuse(string output)
{
    string directory = Path.Combine(output, "anima", "20200101");
    var prepared = new Dictionary<(string Root, string Directory), string[]>();
    ImageOperations.CreateBelow(output, directory, prepared);
    var first = prepared[(output, directory)];
    ImageOperations.CreateBelow(output, directory, prepared);
    Check(ReferenceEquals(first, prepared[(output, directory)]) &&
        first.SequenceEqual([Path.Combine(output, "anima"), directory]) && Directory.Exists(directory),
        "repeated restore destinations reuse their prepared Output folders");
    Directory.Delete(directory);
    ImageOperations.CreateBelow(output, directory, prepared);
    Check(Directory.Exists(directory), "a removed prepared Output folder is created again");

    Directory.Delete(directory);
    File.WriteAllText(directory, "keep this file");
    bool refused = false;
    try { ImageOperations.CreateBelow(output, directory, prepared); }
    catch (IOException) { refused = true; }
    Check(refused && File.ReadAllText(directory) == "keep this file", "a file replacing a prepared Output folder is protected");
}

static void TestUnassignedArchive(string workspace)
{
    string output = Path.Combine(workspace, "Output");
    string models = Directory.CreateDirectory(Path.Combine(workspace, "Models")).FullName;
    string otherModels = Directory.CreateDirectory(Path.Combine(workspace, "OtherModels")).FullName;
    string history = Path.Combine(workspace, "History");
    File.WriteAllText(Path.Combine(models, "Known.safetensors"), "checkpoint");
    File.WriteAllText(Path.Combine(otherModels, "Other.safetensors"), "checkpoint");
    var root = new ImageRoot(Guid.NewGuid(), "Shared output", output, Path.Combine(workspace, "Archive"), true);
    var project = new Project(Guid.NewGuid(), "Unassigned fixture", models, "", "", [root]);
    var otherProject = new Project(Guid.NewGuid(), "Other project", otherModels, "", "",
        [root with { Id = Guid.NewGuid(), ArchivePath = Path.Combine(workspace, "OtherArchive") }]);
    Project[] projects = [project, otherProject];
    string today = DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
    const string old = "20200101";
    string retired = Save(Path.Combine(old, "nested", "image_Retired_0001.jpg"));
    string hidden = Save(Path.Combine(old, "image_Hidden_0001.jpg"));
    string current = Save(Path.Combine(today, "image_Retired_0002.jpg"));
    string updated = Save(Path.Combine(old, "image_Retired_0003.jpg"), modified: DateTime.UtcNow);
    string undated = Save("image_Retired_0004.jpg");
    string miss = Save(Path.Combine(old, "image_Retired_0005.jpg"), comment: "different");
    string reclassified = Save(Path.Combine(old, "image_BecomesKnown_0001.jpg"));
    string replaced = Save(Path.Combine(old, "image_Replaced_0001.jpg"));
    string collision = Save(Path.Combine(old, "image_Collision_0001.jpg"));
    string known = Save(Path.Combine(old, "image_Known_0001.jpg"));
    string elsewhere = Save(Path.Combine(old, "image_Other_0001.jpg"));

    var catalog = CatalogService.ReadCatalog(projects, project, default);
    var listing = CatalogService.ReadImages(project, catalog, catalog.ObservedHolds, default, includeArchive: false).Images;
    Check(listing.All(image => image.FullPath != elsewhere), "the shared Output excludes images assigned to another project");
    var fullPlan = ArchiveHistory.PlanByComment(projects, project, [], null, ["match"], default);
    Check(fullPlan.Candidates.Select(candidate => candidate.Image.FullPath).SequenceEqual([known]),
        "the project-wide comment operation excludes unassigned images");
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => true, null, quiet: true);
    Check(!File.Exists(known) && File.Exists(retired) && File.Exists(elsewhere),
        "ordinary and automatic Archive do not move unassigned or other-project images");
    var plan = ArchiveHistory.PlanUnassignedByComment(projects, project, [],
        listing.Where(image => image.FullPath != hidden).ToArray(), ["match"], default);
    var planned = plan.Candidates.Select(candidate => candidate.Image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Check(plan.UnassignedOnly && plan.CheckpointCount == 0 && planned.SetEquals([retired, reclassified, replaced, collision]),
        "the unassigned plan fixes just visible, matching, eligible Output files");
    var menuPlan = ArchiveHistory.PlanUnassigned(projects, project, [], default);
    Check(menuPlan.Candidates.Select(candidate => candidate.Image.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
        .SetEquals([.. planned, hidden, miss]), "right-click Archive includes unassigned images outside the comment filter");

    string unclassified = Path.Combine(root.ArchivePath, ArchiveLabels.Default, ArchiveDirectory.UnassignedFolderName);
    string destination = Path.Combine(unclassified, old, "nested", Path.GetFileName(retired));
    string occupied = Path.Combine(unclassified, old, Path.GetFileName(collision));
    Directory.CreateDirectory(Path.GetDirectoryName(occupied)!);
    File.WriteAllBytes(occupied, Jpeg("keep this archive file"));
    File.WriteAllText(Path.Combine(models, "BecomesKnown.safetensors"), "checkpoint");
    string newer = Save(Path.Combine(old, "image_Added_0001.jpg"));
    string replacement = Save(Path.Combine(old, "replacement.jpg"));
    File.Move(replacement, replaced, overwrite: true);
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => true, null, plan: plan);
    Check(!File.Exists(retired) && File.Exists(destination) && new[] { hidden, current, updated, undated, miss, reclassified, replaced, collision, newer, elsewhere }.All(File.Exists),
        "unassigned Archive rechecks the fixed set and preserves files that gained an owner, changed, or collided");
    using (var untouched = File.OpenRead(occupied))
        Check(JpegComments.Read(untouched, default) == "keep this archive file", "the unassigned Archive does not overwrite its destination");
    Check(!File.Exists(Path.Combine(unclassified, ArchiveDirectory.CheckpointOwnerFileName)),
        "unassigned images are stored without a Checkpoint owner file");
    catalog = CatalogService.ReadCatalog(projects, project, default);
    var archived = CatalogService.ReadImages(project, catalog, catalog.ObservedHolds, default).Images.Single(image => image.FullPath == destination);
    Check(archived.FromArchive && archived.CheckpointPath is null && archived.Problem is not null &&
        JpegComments.ReadImage(project, archived, default) == "match", "the archived image remains visible and searchable in the unassigned list");
    ArchiveHistory.Run(history, projects, project, [], new(StringComparer.Ordinal) { "Known.safetensors" },
        true, (_, _) => true, null);
    Check(File.Exists(known) && File.Exists(destination) && !File.Exists(retired), "Checkpoint-only restore leaves unassigned images alone");

    var restorePlan = ArchiveHistory.PlanUnassignedRestore(project, default);
    Check(restorePlan.Candidates.Select(candidate => candidate.Source.FullPath).SequenceEqual([destination]) &&
        restorePlan.Candidates.Single().Root.OutputPath == output, "right-click restore leaves conflicting Output files out of the plan");
    ArchiveHistory.Run(history, projects, project, [], new(StringComparer.Ordinal) { "Known.safetensors" }, false, (_, _) => true, null);
    var latePlan = ArchiveHistory.PlanUnassignedByComment(projects, project, [],
        listing.Where(image => image.FullPath == hidden).ToArray(), ["match"], default);
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => true, null, plan: latePlan);
    ArchiveHistory.Run(history, projects, project, [], null, true, (_, _) => true, null, restorePlan: restorePlan);
    Check(File.Exists(retired) && !File.Exists(known) && !File.Exists(hidden) && File.Exists(occupied),
        "right-click restore leaves Checkpoint archives, late files and conflicts untouched");

    var fixedRestore = ArchiveHistory.PlanUnassignedRestore(project, default);
    string lateDestination = fixedRestore.Candidates.Single().Source.FullPath;
    string differentFile = Path.Combine(workspace, "different.jpg");
    File.Copy(lateDestination, differentFile);
    File.SetLastWriteTimeUtc(differentFile, File.GetLastWriteTimeUtc(lateDestination));
    File.Move(differentFile, lateDestination, overwrite: true);
    ArchiveHistory.Run(history, projects, project, [], null, true, (_, _) => true, null, restorePlan: fixedRestore);
    Check(File.Exists(lateDestination) && !File.Exists(hidden), "right-click restore does not move a replaced Archive file after confirmation");

    ArchiveHistory.Run(history, projects, project, [], null, true, (_, _) => true, null);
    Check(File.Exists(retired) && File.Exists(known) && !File.Exists(destination) && File.Exists(occupied) &&
        !Directory.Exists(Path.GetDirectoryName(destination)!),
        "project restore uses the original relative path and prunes empty folders while keeping other files");

    string ruleMatch = Save(Path.Combine(old, "nested", "image_Sorted_0001.jpg"), "new sorter term");
    string todaysMatch = Save(Path.Combine(today, "image_Sorted_0002.jpg"), "new sorter term");
    var rules = new ArchiveRuleSet(Guid.NewGuid(), "Unassigned sorting", [
        new(Guid.NewGuid(), true, ["new sorter term"], false, "First label"),
        new(Guid.NewGuid(), true, ["new sorter term"], false, "Second label")]);
    var sortedMenuPlan = ArchiveHistory.PlanUnassigned(projects, project, [], default, rules);
    Check(sortedMenuPlan.UnassignedOnly && sortedMenuPlan.Unmatched > 0 &&
        sortedMenuPlan.Candidates is [{ Image.FullPath: var sortedFile, Rule.Label: "First label" }] && sortedFile == ruleMatch &&
        File.Exists(ruleMatch), "right-click Archive checks the rule set in order on eligible unassigned images before moving them");
    string afterConfirmation = Save(Path.Combine(old, "image_Added_0002.jpg"), "new sorter term");
    ArchiveHistory.Run(history, projects, project, [], null, false, (_, _) => true, null, plan: sortedMenuPlan);
    Check(!File.Exists(ruleMatch) && File.Exists(Path.Combine(root.ArchivePath, "First label", ArchiveDirectory.UnassignedFolderName,
        Path.GetRelativePath(output, ruleMatch))) && new[] { todaysMatch, afterConfirmation, retired, known, elsewhere }.All(File.Exists),
        "right-click rule execution preserves unassigned ownership and leaves unapproved images in Output");

    string Save(string relative, string comment = "match", DateTime? modified = null)
    {
        string path = Path.Combine(output, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Jpeg(comment));
        File.SetLastWriteTimeUtc(path, modified ?? new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static byte[] Jpeg(string? comment)
{
    using var stream = new MemoryStream();
    stream.Write([0xff, 0xd8]);
    if (comment is not null)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(comment);
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)(bytes.Length + 2)));
        stream.Write([0xff, 0xfe]);
        stream.Write(length);
        stream.Write(bytes);
    }
    // A minimal marker stream is sufficient for the metadata parser. Real JPEGs can be passed above.
    stream.Write([0xff, 0xda, 0x00, 0x02, 0xff, 0xd9]);
    return stream.ToArray();
}

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}
