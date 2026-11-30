using System.Buffers.Binary;
using System.Text;
using HandpickerStudio;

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
    var project = new Project(Guid.NewGuid(), "Fixture", models, "", "", [root]);
    string eligible = Save("image_Cat_eligible.jpg", "20200101");
    string replaced = Save("image_Dog_replaced.jpg", "20200101");
    string unresolved = Save("image_Unassigned_0001.jpg", "20200101");
    string today = Save("image_Cat_today.jpg", DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
    var checkpointPlan = ArchiveHistory.PlanByComment([project], project, [], "Cat.safetensors", terms, default);
    var plan = ArchiveHistory.PlanByComment([project], project, [], null, terms, default);
    Check(checkpointPlan.Candidates.Length == 1 && plan.CheckpointCount == 2 && plan.Candidates.Length == 2,
        "preflight includes only matching, assigned and date-eligible images in scope");
    Check(!Directory.Exists(archive) && !Directory.Exists(history) && File.Exists(eligible), "preflight performs no archive writes");

    string added = Save("image_Cat_later.jpg", "20200101");
    string replacement = Path.Combine(temporary.FullName, "replacement.jpg");
    File.Copy(replaced, replacement);
    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(replaced));
    File.Move(replacement, replaced, overwrite: true);
    ArchiveHistory.Run(history, [project], project, [], null, false, (_, _) => true, null, plan: plan);
    Check(!File.Exists(eligible) && new[] { replaced, added, today, unresolved }.All(File.Exists),
        "approval does not include newly added files or same-size, same-time replacements");
    ArchiveHistory.Run(history, [project], project, [], null, true, (_, _) => true, null);
    Check(File.Exists(eligible), "existing receipt-based restore handles an approved move");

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
