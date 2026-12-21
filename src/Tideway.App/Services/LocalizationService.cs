using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tideway.App.Services;

public sealed class LocalizationService
{
    private Dictionary<string, string> _strings = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _fallback = new(StringComparer.OrdinalIgnoreCase);

    public string CurrentLanguage { get; private set; } = "zh-CN";
    public event EventHandler? LanguageChanged;

    public LocalizationService()
    {
        _fallback = LoadFile("zh-CN");
        var sys = CultureInfo.CurrentUICulture.Name;
        var initial = sys.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                      sys.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)
            ? "zh-TW"
            : sys.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "zh-CN"
                : "en-US";
        SetLanguage(initial, notify: false);
    }

    public void SetLanguage(string languageCode, bool notify = true)
    {
        var normalized = languageCode switch
        {
            "zh-TW" => "zh-TW",
            "en-US" => "en-US",
            _ => "zh-CN"
        };

        CurrentLanguage = normalized;
        _strings = LoadFile(normalized);
        if (notify)
        {
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string T(string key)
    {
        if (_strings.TryGetValue(key, out var val)) return val;
        if (_fallback.TryGetValue(key, out var fb)) return fb;
        return key;
    }

    public string ResolveDict(IReadOnlyDictionary<string, string>? dict, string fallback = "")
    {
        if (dict is null || dict.Count == 0) return fallback;
        if (dict.TryGetValue(CurrentLanguage, out var v)) return v;
        if (dict.TryGetValue("zh-CN", out var zh)) return zh;
        if (dict.TryGetValue("en-US", out var en)) return en;
        return dict.Values.FirstOrDefault() ?? fallback;
    }

    private static Dictionary<string, string> LoadFile(string lang)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Localization", $"{lang}.json");
            if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return parsed is not null
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }
}
