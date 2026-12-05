using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HandpickerStudio;

internal sealed record ArchiveRuleSet(Guid Id, string Name, ArchiveRule[] Rules)
{
    [JsonIgnore]
    public string DestinationLabels => string.Join(", ", Rules.Select(rule => rule.Label));
}

internal sealed record ArchiveRuleSetsDocument(int Version, ArchiveRuleSet[] Sets, ArchivePreference[] Projects)
{
    internal ArchiveRuleSet? Find(Guid? id) => Sets.FirstOrDefault(set => set.Id == id);

    internal ArchivePreference ForProject(Guid id) =>
        Projects.FirstOrDefault(project => project.ProjectId == id) ?? new(id);

    internal ArchiveRuleSetsDocument WithPreference(ArchivePreference preference) =>
        this with { Projects = [.. Projects.Where(project => project.ProjectId != preference.ProjectId), preference] };

    internal ArchiveRuleSetsDocument WithSet(ArchiveRuleSet set) =>
        this with { Sets = [.. Sets.Where(item => item.Id != set.Id), set] };

    internal ArchiveRuleSetsDocument WithoutSet(Guid id) => this with
    {
        Sets = Sets.Where(set => set.Id != id).ToArray(),
        Projects = Projects.Select(project => project.RuleSetId == id
            ? project with { RuleSetId = null, Automatic = false }
            : project).ToArray()
    };

    internal ProjectArchiveRules AutomaticRules(ArchivePreference preference)
    {
        var set = Find(preference.RuleSetId);
        if (preference.RuleSetId is not null && set is null)
            throw new InvalidDataException(UiText.Get("ArchiveRuleSetUnavailable"));
        return new(preference.ProjectId, set?.Rules ?? [], preference.KeepUnmatchedOutput, preference.IncludeDefault);
    }
}

internal sealed class ArchiveRuleSetsStore(string path, string legacyPath, bool readOnly)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal static StringComparer NameComparer { get; } = StringComparer.OrdinalIgnoreCase;

    internal sealed record Snapshot(ArchiveRuleSetsDocument Document, byte[]? Bytes);

    internal Snapshot Load(WorkspaceSettings settings)
    {
        var bytes = SettingsStore.ReadBytes(path);
        if (bytes is null)
            return new(Migrate(settings, new ArchiveRulesStore(legacyPath, readOnly: true).Load().Document), null);

        var document = JsonSerializer.Deserialize<ArchiveRuleSetsDocument>(bytes, JsonOptions);
        return new(Normalize(document), bytes);
    }

    internal Snapshot Save(Snapshot expected, ArchiveRuleSetsDocument document)
    {
        if (readOnly)
            throw new IOException(UiText.Get("SettingsCannotBeSavedDuringStartupVerification"));
        document = Normalize(document);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        SettingsStore.SaveAtomic(path, expected.Bytes, bytes);
        return new(document, bytes);
    }

    private static ArchiveRuleSetsDocument Normalize(ArchiveRuleSetsDocument? document)
    {
        if (document is not { Version: 1, Sets: not null, Projects: not null } ||
            document.Sets.Any(set => set is null || set.Id == Guid.Empty || string.IsNullOrWhiteSpace(set.Name) ||
                set.Rules is null || set.Rules.Any(rule => rule is null) ||
                set.Rules.Select(rule => rule.Id).Distinct().Count() != set.Rules.Length) ||
            document.Sets.Select(set => set.Id).Distinct().Count() != document.Sets.Length ||
            document.Sets.Select(set => set.Name.Trim()).Distinct(NameComparer).Count() != document.Sets.Length ||
            document.Projects.Any(project => project is null || project.ProjectId == Guid.Empty) ||
            document.Projects.Select(project => project.ProjectId).Distinct().Count() != document.Projects.Length)
            throw new InvalidDataException(UiText.Get("ArchiveRulesInvalid"));

        return document with
        {
            Sets = document.Sets.Select(set => set with
                { Name = set.Name.Trim(), Rules = set.Rules.Select(rule => rule.Normalize()).ToArray() }).ToArray()
        };
    }

    private static ArchiveRuleSetsDocument Migrate(WorkspaceSettings settings, ArchiveRulesDocument legacy)
    {
        var sets = new List<ArchiveRuleSet>();
        var preferences = new List<ArchivePreference>();
        var names = new HashSet<string>(NameComparer);
        foreach (var project in settings.Projects.OrderBy(project => project.Id))
        {
            var old = legacy.ForProject(project.Id);
            var preference = settings.ArchivePreferences?.FirstOrDefault(item => item.ProjectId == project.Id) ?? new(project.Id);
            if (old.Rules.Length != 0)
            {
                string baseName = UiText.Format("MigratedArchiveRuleSetName", project.Name);
                string name = baseName;
                for (int i = 2; !names.Add(name); i++)
                    name = $"{baseName} ({i})";
                sets.Add(new(project.Id, name, old.Rules));
                preference = preference with { RuleSetId = project.Id };
            }
            preferences.Add(preference with { KeepUnmatchedOutput = old.KeepUnmatchedOutput });
        }
        return new(1, sets.ToArray(), preferences.ToArray());
    }
}
