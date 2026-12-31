using System.IO;
using System.Text.Json;

namespace SoundRay.Services;

public class AppSettings
{
    // Spotify
    public string SpotifyClientId { get; set; } = string.Empty;
    public string SpotifyClientSecret { get; set; } = string.Empty;
    public string SpotifyAccessToken { get; set; } = string.Empty;
    public string SpotifyRefreshToken { get; set; } = string.Empty;
    public DateTimeOffset SpotifyTokenExpiry { get; set; } = DateTimeOffset.MinValue;
    public string SpotifyUserName { get; set; } = string.Empty;
    public string SpotifyScopes { get; set; } = string.Empty;

    // Apple Music (medya kullanıcı belirteci, web oynatıcıdan alınır)
    public string AppleMediaUserToken { get; set; } = string.Empty;
    public string AppleUserName { get; set; } = string.Empty;

    // YouTube Music (Netscape cookies.txt — Premium hesaplarda yüksek kalite ve kitaplık)
    public string YtMusicCookiesPath { get; set; } = string.Empty;
    public string YtMusicAccountName { get; set; } = string.Empty;
    public bool YtMusicPremium { get; set; }

    // Kullanıcının yapıştırdığı çalma listesi bağlantıları (Listeler ekranı)
    public List<SavedPlaylistLink> SavedPlaylists { get; set; } = new();

    // Görünen / kullanılan kaynaklar (varsayılan: Spotify, Apple Music, YouTube Music açık; diğerleri kapalı)
    public Dictionary<string, bool> EnabledServices { get; set; } = new();

    // İndirme / oynatma
    public string DownloadFolder { get; set; } = string.Empty;
    public bool ConvertYouTubeToMp3 { get; set; }
    public string FfmpegPath { get; set; } = string.Empty;
    public double Volume { get; set; } = 75;
    public bool Shuffle { get; set; }
    public int RepeatMode { get; set; }
    /// <summary>Yalnızca indirilen parçaları çal; ağ isteklerini atla.</summary>
    public bool OfflineMode { get; set; }

    // Görünüm
    public string Accent { get; set; } = "mono";
    /// <summary>Arayüz dili: "auto" (sistem dili; Türkçe değilse İngilizce), "tr", "en", "de", "fr", "es".</summary>
    public string Language { get; set; } = "auto";

    // Kişiselleştirme
    /// <summary>Uygulama açılış sayfası: "home", "search", "library", "playlists".</summary>
    public string StartPage { get; set; } = "home";
    /// <summary>Sayfa geçişleri ve arka plan gibi hareketleri azaltır.</summary>
    public bool ReduceMotion { get; set; }
    /// <summary>Şimdi Çalıyor ekranındaki yumuşak arka plan hareketi.</summary>
    public bool BackdropMotion { get; set; } = true;
    /// <summary>Şimdi Çalıyor söz yazı boyutu: 0 küçük, 1 orta, 2 büyük.</summary>
    public int LyricsSize { get; set; } = 1;
}

public class SavedPlaylistLink
{
    public string SourceId { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public string? Extra { get; set; }
    public int TrackCount { get; set; }
}

/// <summary>Kullanıcı ayarlarını %LocalAppData%\SoundRay\settings.json içinde tutar.</summary>
public class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _file;
    private readonly object _lock = new();

    /// <summary>Bir kaynağın açık olup olmadığı. Hiç seçim yapılmamışsa üç ana servis açık, diğerleri kapalıdır.</summary>
    public static bool DefaultServiceEnabled(string id) => id is "spotify" or "apple" or "ytmusic" or "local";

    public bool IsServiceEnabled(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var key = id.Trim().ToLowerInvariant();
        if (Settings.EnabledServices != null && Settings.EnabledServices.TryGetValue(key, out var value)) return value;
        return DefaultServiceEnabled(key);
    }

    public void SetServiceEnabled(string id, bool enabled)
    {
        var key = (id ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0) return;
        Settings.EnabledServices ??= new Dictionary<string, bool>();
        if (Settings.EnabledServices.TryGetValue(key, out var old) && old == enabled) return;
        Settings.EnabledServices[key] = enabled;
        Save();
        ServiceEnabledChanged?.Invoke(key, enabled);
    }

    public event Action<string, bool>? ServiceEnabledChanged;

    public AppSettings Settings { get; private set; } = new();

    private int _saveScheduled;

    public SettingsService()
    {
        AppPaths.EnsureCreated();
        _file = Path.Combine(AppPaths.DataDir, "settings.json");
        Load();
        Settings.EnabledServices ??= new Dictionary<string, bool>();
        if (string.IsNullOrWhiteSpace(Settings.DownloadFolder))
            Settings.DownloadFolder = AppPaths.DefaultDownloadDir;
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_file))
                Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file)) ?? new AppSettings();
        }
        catch { Settings = new AppSettings(); }
    }

    /// <summary>Arayüzü bloklamamak için ayarları kısa bir gecikmeyle arka planda yazar.</summary>
    public void Save()
    {
        if (Interlocked.Exchange(ref _saveScheduled, 1) == 0)
            _ = SaveSoonAsync();
    }

    private async Task SaveSoonAsync()
    {
        try { await Task.Delay(300).ConfigureAwait(false); }
        finally { Interlocked.Exchange(ref _saveScheduled, 0); }
        SaveNow();
    }

    /// <summary>Ayarları hemen diske yazar (uygulama kapanırken ve kritik değişikliklerde).</summary>
    public void SaveNow()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                var tmp = _file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, JsonOptions));
                File.Move(tmp, _file, overwrite: true);
            }
            catch { /* ayar kaydı başarısız olsa da uygulama çalışmaya devam eder */ }
        }
    }
}
