using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using OTPSoftware.App.Interfaces;

namespace OTPSoftware.App.Services;

/// <summary>
/// Manages runtime XAML ResourceDictionary swapping and C# localized string lookups for en / zh / vi.
/// Operates both inside the WPF UI process and in headless unit test environments.
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    private static readonly string[] SupportedCodes = ["en", "zh", "vi"];
    private static readonly ConcurrentDictionary<string, Lazy<FrozenDictionary<string, string>>> SharedStringMaps =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _sync = new();
    private readonly FrozenDictionary<string, string> _enMap;
    private readonly Dictionary<string, ResourceDictionary> _uiDictionaries = new(StringComparer.OrdinalIgnoreCase);
    private FrozenDictionary<string, string> _activeMap;
    private ResourceDictionary? _uiEnDict;
    private ResourceDictionary? _attachedOverlayDict;
    private bool _enAttachedToApp;
    private string _currentLanguage = "en";

    public static LocalizationService Default { get; set; } = new();

    public string CurrentLanguage
    {
        get
        {
            lock (_sync)
            {
                return _currentLanguage;
            }
        }
    }

    public IReadOnlyList<string> SupportedLanguages => SupportedCodes;

    public event EventHandler<string>? LanguageChanged;

    public LocalizationService(string initialLanguage = "en")
    {
        lock (_sync)
        {
            _enMap = GetOrLoadStringMap("en");
            _activeMap = _enMap;
        }
        if (!SetLanguage(initialLanguage))
        {
            SetLanguage("en");
        }
    }

    public static string NormalizeLanguageCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        string trimmed = code.Trim();
        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(trimmed, "en", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("en_", StringComparison.OrdinalIgnoreCase)
                ? "en"
                : string.Empty;
        }

        if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(trimmed, "zh", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("zh_", StringComparison.OrdinalIgnoreCase)
                ? "zh"
                : string.Empty;
        }

        if (trimmed.StartsWith("vi", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(trimmed, "vi", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("vi-", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("vi_", StringComparison.OrdinalIgnoreCase)
                ? "vi"
                : string.Empty;
        }

        return string.Empty;
    }

    public static string GetIetfLanguageTag(string? code) => NormalizeLanguageCode(code) switch
    {
        "zh" => "zh-CN",
        "vi" => "vi-VN",
        _ => "en-US"
    };

    public bool SetLanguage(string? languageCode)
    {
        string normalized = NormalizeLanguageCode(languageCode);
        if (string.IsNullOrEmpty(normalized))
            return false;

        bool changed;
        lock (_sync)
        {
            changed = !string.Equals(_currentLanguage, normalized, StringComparison.OrdinalIgnoreCase);
            _currentLanguage = normalized;
            _activeMap = string.Equals(normalized, "en", StringComparison.OrdinalIgnoreCase)
                ? _enMap
                : GetOrLoadStringMap(normalized);
        }

        SyncWithApplicationResources(normalized);

        if (changed)
        {
            LanguageChanged?.Invoke(this, normalized);
        }

        return true;
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        FrozenDictionary<string, string> activeMap;
        lock (_sync)
        {
            activeMap = _activeMap;
        }

        if (activeMap.TryGetValue(key, out string? activeVal))
            return activeVal;

        if (!ReferenceEquals(activeMap, _enMap) && _enMap.TryGetValue(key, out string? enVal))
            return enVal;

        return key;
    }

    public string Format(string key, params object?[] args)
    {
        string template = Get(key);
        if (args is null || args.Length == 0)
            return template;

        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private void SyncWithApplicationResources(string normalizedCode)
    {
        var app = Application.Current;
        if (app is null)
            return;

        var dispatcher = app.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                _ = dispatcher.BeginInvoke(
                    DispatcherPriority.DataBind,
                    new Action(() => ApplyToApplicationOnUiThread(app, normalizedCode)));
            }
            return;
        }

        ApplyToApplicationOnUiThread(app, normalizedCode);
    }

    private void ApplyToApplicationOnUiThread(Application app, string normalizedCode)
    {
        var merged = app.Resources.MergedDictionaries;

        if (!_enAttachedToApp)
        {
            var existingEn = merged.FirstOrDefault(d =>
                d.Source?.OriginalString is { } src &&
                src.EndsWith("Strings.en.xaml", StringComparison.OrdinalIgnoreCase));

            if (existingEn is not null)
            {
                _uiEnDict = existingEn;
                _enAttachedToApp = true;
            }
            else
            {
                _uiEnDict ??= LoadUiDictionary("en");
                if (!merged.Contains(_uiEnDict))
                {
                    merged.Add(_uiEnDict);
                }
                _enAttachedToApp = true;
            }
        }

        if (string.Equals(normalizedCode, "en", StringComparison.OrdinalIgnoreCase))
        {
            if (_attachedOverlayDict is not null)
            {
                merged.Remove(_attachedOverlayDict);
                _attachedOverlayDict = null;
            }
        }
        else
        {
            if (!_uiDictionaries.TryGetValue(normalizedCode, out var targetUiDict))
            {
                targetUiDict = LoadUiDictionary(normalizedCode);
                _uiDictionaries[normalizedCode] = targetUiDict;
            }

            if (!ReferenceEquals(_attachedOverlayDict, targetUiDict))
            {
                if (_attachedOverlayDict is not null)
                {
                    merged.Remove(_attachedOverlayDict);
                }
                if (!merged.Contains(targetUiDict))
                {
                    merged.Add(targetUiDict);
                }
                _attachedOverlayDict = targetUiDict;
            }
        }

        if (app.MainWindow is not null)
        {
            try
            {
                app.MainWindow.Language = XmlLanguage.GetLanguage(GetIetfLanguageTag(normalizedCode));
            }
            catch
            {
                // Ignore if XmlLanguage cannot be set in non-standard window states
            }
        }
    }

    private static FrozenDictionary<string, string> GetOrLoadStringMap(string code) =>
        SharedStringMaps.GetOrAdd(
            code,
            static c => new Lazy<FrozenDictionary<string, string>>(
                () => LoadStringMapCore(c),
                LazyThreadSafetyMode.ExecutionAndPublication))
        .Value;

    private static FrozenDictionary<string, string> LoadStringMapCore(string code)
    {
        try
        {
            var dict = LoadUiDictionary(code);
            if (dict.Count > 0)
            {
                var builder = new Dictionary<string, string>(dict.Count, StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key is string key && entry.Value is string value)
                    {
                        builder[key] = value;
                    }
                }
                if (builder.Count > 0)
                {
                    return builder.ToFrozenDictionary(StringComparer.Ordinal);
                }
            }
        }
        catch
        {
            // Fall through to XML file parsing below.
        }

        return ParseXamlFileToMap(code);
    }

    private static ResourceDictionary LoadUiDictionary(string code)
    {
        try
        {
            var uri = new Uri($"/OTPSoftware.App;component/Resources/Languages/Strings.{code}.xaml", UriKind.Relative);
            if (Application.LoadComponent(uri) is ResourceDictionary componentDict)
            {
                return componentDict;
            }
        }
        catch
        {
            // Fallback to XML file parsing when running in environments without pack URI registration
        }

        string? path = ResolveDictionaryFilePath(code);
        return path is not null
            ? ParseXamlFileToDictionary(path)
            : new ResourceDictionary();
    }

    private static FrozenDictionary<string, string> ParseXamlFileToMap(string code)
    {
        string? path = ResolveDictionaryFilePath(code);
        if (path is null)
            return FrozenDictionary<string, string>.Empty;

        var builder = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in ParseXamlFileToDictionary(path))
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                builder[key] = value;
            }
        }
        return builder.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string? ResolveDictionaryFilePath(string code)
    {
        string fileName = $"Strings.{code}.xaml";
        string[] candidatePaths =
        [
            Path.Combine(AppContext.BaseDirectory, "Resources", "Languages", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName)
        ];

        foreach (string path in candidatePaths)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private static ResourceDictionary ParseXamlFileToDictionary(string filePath)
    {
        var dict = new ResourceDictionary();
        var doc = XDocument.Load(filePath, LoadOptions.PreserveWhitespace);
        if (doc.Root is null)
            return dict;

        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var el in doc.Root.Elements())
        {
            string? key = el.Attribute(xNs + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
            {
                dict[key] = el.Value;
            }
        }

        return dict;
    }
}
