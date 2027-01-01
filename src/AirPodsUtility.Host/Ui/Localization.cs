using System.Text.Json;
using System.Text.Json.Serialization;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

/// <summary>One locales\&lt;iso&gt;.json file.</summary>
internal sealed class LocaleFile
{
    public string OriginalName { get; set; } = "";
    public string EngName { get; set; } = "";
    public Dictionary<string, string> Labels { get; set; } = [];
}

/// <summary>The locale in use: code, labels (en-US underneath for missing keys) and direction.</summary>
internal sealed record ResolvedLocale(string Code, Dictionary<string, string> Labels, bool Rtl)
{
    public string Text(string key) => Labels.GetValueOrDefault(key, key);

    // Keep short banner wording separate from settings labels. Fall back
    // to the current locale before using English for an unknown locale.
    private static readonly JsonElement Banners = LoadBanners();

    private static JsonElement LoadBanners()
    {
        using var stream = typeof(ResolvedLocale).Assembly.GetManifestResourceStream("OverlayLabels.json")!;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.Clone();
    }

    public string Overlay(string key, string? fallback = null)
    {
        if (Banners.TryGetProperty(Code, out var locale) && locale.TryGetProperty(key, out var label))
            return label.GetString()!;
        return fallback != null ? Text(fallback) : Banners.GetProperty("en-US").GetProperty(key).GetString()!;
    }
}

/// <summary>
/// One resource per UI language, with the same regional aliases as tvos-suite.
/// English is required for unsupported languages and missing labels.
/// </summary>
internal sealed class Localization
{
    private const string Fallback = "en-US";

    private readonly SortedDictionary<string, LocaleFile> _files;

    private Localization(SortedDictionary<string, LocaleFile> files)
    {
        _files = files;
    }

    /// <summary>All installed locales by code (sorted).</summary>
    public IReadOnlyDictionary<string, LocaleFile> Files => _files;

    /// <summary>Ignore obsolete regional files left by upgrades.</summary>
    public static Localization? Load(string directory)
    {
        var files = new SortedDictionary<string, LocaleFile>(StringComparer.OrdinalIgnoreCase);
        string[] paths;
        try
        {
            paths = Directory.GetFiles(directory, "*.json");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error("ui", $"locales folder unreadable: {directory}", e);
            return null;
        }
        foreach (string path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (Canonical(name) is not { } code || !code.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using FileStream stream = File.OpenRead(path);
                if (JsonSerializer.Deserialize(stream, LocaleJson.Default.LocaleFile) is { } file)
                {
                    files[code] = file;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // Skip a broken file; the others still work.
                Log.Warn("ui", $"locale file skipped: {path}: {e.Message}");
            }
        }
        return files.ContainsKey(Fallback) ? new Localization(files) : null;
    }

    /// <summary><paramref name="choice"/> = "system" or an ISO code.</summary>
    public ResolvedLocale Resolve(string choice)
    {
        string code = ResolveCode(choice);
        LocaleFile file = _files[code];
        var labels = new Dictionary<string, string>(file.Labels, StringComparer.Ordinal);
        if (!code.Equals(Fallback, StringComparison.OrdinalIgnoreCase) && _files.TryGetValue(Fallback, out LocaleFile? english))
        {
            foreach ((string key, string text) in english.Labels)
            {
                labels.TryAdd(key, text);
            }
        }
        return new ResolvedLocale(code, labels, Rtl: false);
    }

    public string ResolveCode(string choice) =>
        Match(choice == "system" ? NativeUi.UserUiLanguage() : choice) ?? Fallback;

    public IEnumerable<string> PreferredLanguages(string choice = "system")
    {
        var languages = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Control Panel\International\User Profile", "Languages", null) as string[];
        // Keep an explicit selection visible even if its old regional pack was removed.
        var tags = languages ?? [NativeUi.UserUiLanguage()];
        return SupportedLanguages(choice == "system" ? tags : tags.Append(ResolveCode(choice)));
    }

    internal IEnumerable<string> SupportedLanguages(IEnumerable<string> tags)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            var code = Match(tag);
            if (code != null && seen.Add(code)) yield return code;
        }
    }

    private string? Match(string tag) =>
        Canonical(tag) is { } code && _files.ContainsKey(code) ? code : null;

    private static string? Canonical(string tag)
    {
        var parts = tag.ToLowerInvariant().Split('-', '_');
        return parts[0] switch
        {
            "en" => Fallback,
            "de" => "de-DE",
            "es" => "es-ES",
            "fr" => "fr-FR",
            "ja" => "ja-JP",
            "zh" when parts.Contains("hans") => "zh-CN",
            "zh" when parts.Any(p => p is "hant" or "tw" or "hk" or "mo") => "zh-TW",
            "zh" => "zh-CN",
            _ => null
        };
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LocaleFile))]
internal sealed partial class LocaleJson : JsonSerializerContext;
