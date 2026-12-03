using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HandpickerStudio;

internal sealed record ArchiveRule(Guid Id, bool Enabled, string[] Terms, bool MatchAll, string Label, bool IncludeDefault = false)
{
    [JsonIgnore]
    internal string Conditions => MatchAll ? UiText.Get("ArchiveRuleAllImages") :
        string.Join(" & ", Terms.Select(term => term.Trim()).Where(term => term.Length != 0));

    [JsonIgnore]
    internal bool CanIncludeDefault => IncludeDefault && Label != ArchiveLabels.Default;

    internal ArchiveRule Normalize()
    {
        if (Id == Guid.Empty || Terms is null || Terms.Any(term => term is null))
            throw new ArgumentException(UiText.Get("ArchiveRulesInvalid"));
        var terms = Terms.Select(term => term.Trim()).Where(term => term.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (Enabled && !MatchAll && terms.Length == 0)
            throw new ArgumentException(UiText.Get("ArchiveRuleNeedsConditions"));
        string label = ArchiveLabels.Normalize(Label);
        return this with { Terms = terms, Label = label };
    }
}

internal sealed record ProjectArchiveRules(Guid ProjectId, ArchiveRule[] Rules, bool KeepUnmatchedOutput = false);

internal sealed record ArchiveRulesDocument(int Version, ProjectArchiveRules[] Projects)
{
    internal ProjectArchiveRules ForProject(Guid id) => Projects.FirstOrDefault(project => project.ProjectId == id) ?? new(id, []);
}

internal sealed class ArchiveRulesStore(string path, bool readOnly = false)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal sealed record Snapshot(ArchiveRulesDocument Document, byte[]? Bytes);

    internal Snapshot Load()
    {
        byte[]? bytes = SettingsStore.ReadBytes(path);
        if (bytes is null)
            return new(new(1, []), null);

        var document = JsonSerializer.Deserialize<ArchiveRulesDocument>(bytes, JsonOptions);
        if (document is not { Version: 1, Projects: not null } ||
            document.Projects.Any(project => project is null || project.ProjectId == Guid.Empty || !ValidRules(project.Rules)) ||
            document.Projects.Select(project => project.ProjectId).Distinct().Count() != document.Projects.Length)
            throw new InvalidDataException(UiText.Get("ArchiveRulesInvalid"));

        return new(document with
        {
            Projects = document.Projects.Select(project => project with
                { Rules = project.Rules.Select(rule => rule.Normalize()).ToArray() }).ToArray()
        }, bytes);
    }

    internal Snapshot Save(Snapshot expected, ProjectArchiveRules project)
    {
        if (readOnly)
            throw new IOException(UiText.Get("SettingsCannotBeSavedDuringStartupVerification"));
        if (project.ProjectId == Guid.Empty || !ValidRules(project.Rules))
            throw new ArgumentException(UiText.Get("ArchiveRulesInvalid"));
        var normalized = project with { Rules = project.Rules.Select(rule => rule.Normalize()).ToArray() };
        var document = expected.Document with
        {
            Projects = [.. expected.Document.Projects.Where(item => item.ProjectId != project.ProjectId), normalized]
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        SettingsStore.SaveAtomic(path, expected.Bytes, bytes);
        return new(document, bytes);
    }

    private static bool ValidRules(ArchiveRule[]? rules) => rules is not null &&
        rules.All(rule => rule is not null) && rules.Select(rule => rule.Id).Distinct().Count() == rules.Length;
}
