using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Markup;

namespace SoundRay.Services;

/// <summary>
/// Çok dilli arayüz desteği. Çeviriler gömülü Assets/lang.json dosyasındadır; eksik anahtarlar
/// sırasıyla seçili dil → İngilizce → Türkçe (kaynak metin) zinciriyle çözülür.
/// Sistem dili Türkçe değilse otomatik seçim İngilizceye (veya desteklenen sistem diline) düşer.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();
    private static Dictionary<string, Dictionary<string, string>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _tr = new(StringComparer.Ordinal);
    private static bool _loaded;
    public static string CurrentCode { get; private set; } = "tr";
    public static IReadOnlyList<string> SupportedCodes { get; } = new[] { "tr", "en", "de", "fr", "es" };
    public static event Action? LanguageChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => T(key);

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var s = asm.GetManifestResourceStream("SoundRay.Assets.lang.json");
            if (s == null) return;
            using var doc = JsonDocument.Parse(s);
            foreach (var lang in doc.RootElement.EnumerateObject())
            {
                var d = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in lang.Value.EnumerateObject()) d[kv.Name] = kv.Value.GetString() ?? string.Empty;
                _tables[lang.Name] = d;
            }
            if (_tables.TryGetValue("tr", out var tr)) _tr = tr;
        }
        catch { }
    }

    public static string Resolve(string? setting)
    {
        var s = (setting ?? "auto").Trim().ToLowerInvariant();
        if (s is "tr" or "en" or "de" or "fr" or "es") return s;
        var ui = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        return ui switch { "tr" => "tr", "de" => "de", "fr" => "fr", "es" => "es", _ => "en" };
    }

    public static void Initialize(string? setting)
    {
        EnsureLoaded();
        SetLanguage(setting, notify: false);
    }

    public static void SetLanguage(string? setting, bool notify = true)
    {
        var code = Resolve(setting);
        if (code == CurrentCode && notify) return;
        CurrentCode = code;
        if (!notify) return;
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs("Item[]"));
        LanguageChanged?.Invoke();
    }

    private static readonly Dictionary<string, string> _trToKey = new(StringComparer.Ordinal);
    private static readonly object _revLock = new();

    public static string T(string? key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        EnsureLoaded();
        if (_tables.TryGetValue(CurrentCode, out var cur) && cur.TryGetValue(key!, out var v) && !string.IsNullOrEmpty(v)) return v;
        if (CurrentCode != "en" && _tables.TryGetValue("en", out var en) && en.TryGetValue(key!, out var e) && !string.IsNullOrEmpty(e)) return e;
        if (_tr.TryGetValue(key!, out var t) && !string.IsNullOrEmpty(t)) return t;
        return key!;
    }

    /// <summary>Koddan gelen Türkçe bir metni (çeviri sözlüğünde karşılığı varsa) seçili dile çevirir; yoksa aynen döndürür.</summary>
    public static string Tr(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (string.Equals(CurrentCode, "tr", StringComparison.OrdinalIgnoreCase)) return text!;
        EnsureLoaded();
        string? key;
        lock (_revLock)
        {
            if (_trToKey.Count == 0 && _tables.TryGetValue("tr", out var trTable))
            {
                foreach (var kv in trTable)
                    if (!string.IsNullOrEmpty(kv.Value)) _trToKey[kv.Value] = kv.Key;
            }
            _trToKey.TryGetValue(text!, out key);
        }
        return key != null ? T(key) : text!;
    }

    public static string F(string key, params object?[] args)
    {
        try { return string.Format(CultureInfo.InvariantCulture, T(key), args); }
        catch { return T(key); }
    }
}

/// <summary>XAML'de {loc:Tr K001} biçiminde kullanılan, dile göre canlı güncellenen çeviri uzantısı.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string key) => Key = key;
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (string.IsNullOrEmpty(Key)) return string.Empty;
        var binding = new Binding($"[{Key}]") { Source = Loc.Instance, Mode = BindingMode.OneWay };
        return binding.ProvideValue(serviceProvider);
    }
}
