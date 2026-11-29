using System.Globalization;
using System.Text.Json;

namespace HandpickerStudio.Update;

public static class UiText
{
    public const string System = "system";
    public const string Japanese = "ja";
    public const string English = "en";
    public const string SimplifiedChinese = "zh-Hans";

    private static readonly string SystemLanguage = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
    {
        "ja" => Japanese,
        "zh" => SimplifiedChinese,
        _ => English
    };

    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> Strings = new(() =>
    {
        using var input = typeof(UiText).Assembly.GetManifestResourceStream("HandpickerStudio.Strings.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(input)!;
    });

    private static string language = SystemLanguage;

    public static string NormalizePreference(string? value) => value is Japanese or English or SimplifiedChinese ? value : System;

    public static void LoadPreference(string path, string? legacyPath = null)
    {
        string? preference = null;
        try
        {
            if (legacyPath is not null && !File.Exists(path))
                path = legacyPath;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var settings = JsonDocument.Parse(stream);
            if (settings.RootElement.ValueKind == JsonValueKind.Object &&
                settings.RootElement.TryGetProperty("language", out var property) && property.ValueKind == JsonValueKind.String)
                preference = property.GetString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }

        string selected = NormalizePreference(preference);
        language = selected == System ? SystemLanguage : selected;
        var culture = CultureInfo.GetCultureInfo(language switch
        {
            Japanese => "ja-JP",
            SimplifiedChinese => "zh-CN",
            _ => "en-US"
        });
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    public static string Get(string key) => Strings.Value.TryGetValue(key, out var translations)
        ? translations.GetValueOrDefault(language) ?? translations[English]
        : key;

    public static string Format(string key, params object?[] arguments) => string.Format(CultureInfo.CurrentCulture, Get(key), arguments);
}
