using SoundRay.Services.Platforms;
using SoundRay.ViewModels;

namespace SoundRay.Services;

/// <summary>Uygulamanın tüm servislerini oluşturan kompozisyon kökü (UI iş parçacığında Initialize edilir).</summary>
public static class AppServices
{
    public static SettingsService Settings { get; private set; } = null!;
    public static ArtworkService Artwork { get; private set; } = null!;
    public static NotificationService Notifications { get; private set; } = null!;
    public static LocalMusicService Local { get; private set; } = null!;
    public static SpotifyService Spotify { get; private set; } = null!;
    public static List<IMusicService> Services { get; private set; } = new();
    public static Dictionary<string, IMusicService> ServiceMap { get; private set; } = new();
    public static LibraryService Library { get; private set; } = null!;
    public static ThemeService Theme { get; private set; } = null!;
    public static LyricsService Lyrics { get; private set; } = null!;
    public static AudioPlayer Audio { get; private set; } = null!;
    public static DownloadManager Downloads { get; private set; } = null!;
    public static PlayerViewModel Player { get; private set; } = null!;
    public static MainViewModel Main { get; private set; } = null!;
    public static bool IsInitialized { get; private set; }

    public static void Initialize()
    {
        if (IsInitialized) return;
        IsInitialized = true;

        AppPaths.EnsureCreated();
        Settings = new SettingsService();
        // Dil, görünüm modelleri oluşturulmadan önce ayarlanmalı; aksi halde kurulum sırasında
        // hesaplanan metinler (başlangıç sayfası, söz boyutu vb.) kaynak dilde (Türkçe) donar.
        Loc.Initialize(Settings.Settings.Language);
        Artwork = new ArtworkService();
        Notifications = new NotificationService();
        Local = new LocalMusicService();
        Spotify = new SpotifyService(Settings);
        YtDlp.CookiesPath = string.IsNullOrWhiteSpace(Settings.Settings.YtMusicCookiesPath)
            ? null
            : Environment.ExpandEnvironmentVariables(Settings.Settings.YtMusicCookiesPath);

        Services = new List<IMusicService>
        {
            Spotify,
            new AppleMusicService(Settings),
            new YouTubeMusicService(Settings),
            new SoundCloudService(),
            new InternetArchiveService(),
            new RadioBrowserService(),
            Local
        };
        ServiceMap = Services.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        Library = new LibraryService(Local, Settings);
        Theme = new ThemeService(Settings);
        Lyrics = new LyricsService();
        Audio = new AudioPlayer();
        Downloads = new DownloadManager(Library, Settings, ServiceMap, Notifications, Local);
        Player = new PlayerViewModel(Audio, Library, ServiceMap, Downloads, Notifications, Settings, Lyrics);
        Main = new MainViewModel(Player, Library, Services, Spotify, Settings, Downloads, Notifications, Theme, Local);

        _ = Library.InitializeAsync();
    }

    public static IMusicService? GetService(string sourceId)
        => ServiceMap.TryGetValue(sourceId, out var s) ? s : null;
}
