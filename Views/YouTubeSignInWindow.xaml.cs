using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.Views;

/// <summary>
/// YouTube Music hesabı için uygulama içi Google giriş penceresi. Giriş tamamlandığında
/// WebView2 çerezleri Netscape biçiminde (ytmusic-cookies.txt) dışa aktarılır; kullanıcı
/// cookies.txt dosyasıyla uğraşmak zorunda kalmaz. Elle dosya seçme yedeği Ayarlar'da durur.
/// </summary>
public partial class YouTubeSignInWindow : Window
{
    private const string StartUrl = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fmusic.youtube.com%2F&hl=tr";
    private static readonly string[] CookieScopes =
    {
        "https://music.youtube.com/",
        "https://www.youtube.com/",
        "https://accounts.google.com/"
    };

    private DispatcherTimer? _poll;
    private bool _coreReady;
    private bool _captured;
    private bool _checking;
    private bool _firstNavigationDone;

    /// <summary>Girişten sonra dışa aktarılan cookies.txt dosyasının yolu.</summary>
    public string? CapturedCookiesPath { get; private set; }

    public YouTubeSignInWindow()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await InitializeBrowserAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _poll?.Stop();
        _poll = null;
        try { Browser.Dispose(); } catch { }
    }

    private async Task InitializeBrowserAsync()
    {
        try
        {
            var dataDir = Path.Combine(AppPaths.DataDir, "WebView2");
            Directory.CreateDirectory(dataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await Browser.EnsureCoreWebView2Async(env);

            var core = Browser.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsZoomControlEnabled = true;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationCompleted += OnNavigationCompleted;

            _coreReady = true;
            ErrorPanel.Visibility = Visibility.Collapsed;
            LoadingPanel.Visibility = Visibility.Visible;
            Browser.Visibility = Visibility.Visible;
            core.Navigate(StartUrl);

            _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            _poll.Tick += async (_, _) => await CheckForLoginAsync();
            _poll.Start();
        }
        catch (Exception ex)
        {
            _coreReady = false;
            ShowError(
                Loc.Tr("Giriş penceresi açılamadı"),
                Loc.Tr("Microsoft Edge WebView2 çalışma zamanı başlatılamadı. Edge WebView2 Runtime'ı kurduktan sonra tekrar dene ya da aşağıdaki “Tarayıcıda Aç” düğmesini kullanıp çerezleri cookies.txt olarak Ayarlar > Servisler bölümünden seç.") + "\n\n" + ex.Message);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) &&
                (uri.Host.EndsWith("google.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Host.EndsWith("googleusercontent.com", StringComparison.OrdinalIgnoreCase)))
            {
                Browser.CoreWebView2?.Navigate(e.Uri);
            }
            else if (uri != null && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                MusicServiceBase.OpenUrl(e.Uri);
            }
        }
        catch { }
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_captured) return;
        if (!e.IsSuccess && !_firstNavigationDone)
        {
            ShowError(
                Loc.Tr("Google giriş sayfası yüklenemedi"),
                Loc.Tr("İnternet bağlantını kontrol edip tekrar dene. Sayfa açılmazsa tarayıcıdan YouTube Music'e giriş yapıp çerezlerini cookies.txt olarak dışa aktarabilir ve Ayarlar > Servisler bölümünden seçebilirsin."));
            return;
        }
        _firstNavigationDone = true;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Visible;

        var host = Browser.Source?.Host ?? string.Empty;
        if (host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
            SetStatus(Loc.Tr("Giriş bekleniyor… Google hesabınla giriş yaptığında pencere kendiliğinden kapanır."), false);
        else
            SetStatus(Loc.Tr("Google hesabıyla giriş yapılıyor…"), false);

        await CheckForLoginAsync();
    }

    private async Task CheckForLoginAsync()
    {
        if (_captured || _checking || !_coreReady) return;
        _checking = true;
        try
        {
            var core = Browser.CoreWebView2;
            if (core == null) return;

            var all = new List<CoreWebView2Cookie>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var scope in CookieScopes)
            {
                IReadOnlyList<CoreWebView2Cookie> cookies;
                try { cookies = await core.CookieManager.GetCookiesAsync(scope); }
                catch { continue; }
                foreach (var c in cookies)
                {
                    var key = $"{c.Domain}|{c.Path}|{c.Name}";
                    if (seen.Add(key)) all.Add(c);
                }
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in all)
            {
                if (string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrEmpty(c.Value)) continue;
                values[c.Name] = c.Value;
            }

            var hasSapisid = values.TryGetValue("SAPISID", out var sap) && sap.Length > 8
                             || values.TryGetValue("__Secure-3PAPISID", out var sap3) && sap3.Length > 8;
            var hasSession = values.ContainsKey("SID") || values.ContainsKey("__Secure-3PSID") || values.ContainsKey("LOGIN_INFO");
            var host = Browser.Source?.Host ?? string.Empty;
            var onYouTube = host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            host.EndsWith("youtube.com.tr", StringComparison.OrdinalIgnoreCase);

            if (hasSapisid && hasSession && (onYouTube || values.ContainsKey("LOGIN_INFO")))
            {
                var path = WriteNetscapeCookies(all);
                if (!string.IsNullOrWhiteSpace(path)) Capture(path);
            }
        }
        finally
        {
            _checking = false;
        }
    }

    private static string? WriteNetscapeCookies(IReadOnlyList<CoreWebView2Cookie> cookies)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var path = Path.Combine(AppPaths.DataDir, "ytmusic-cookies.txt");
            var sb = new StringBuilder();
            sb.Append("# Netscape HTTP Cookie File\n");
            sb.Append("# SoundRay tarafından YouTube Music girişinden otomatik oluşturuldu.\n");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in cookies)
            {
                var domain = (c.Domain ?? string.Empty).Trim();
                var bare = domain.TrimStart('.').ToLowerInvariant();
                if (!(bare == "youtube.com" || bare.EndsWith(".youtube.com") || bare == "google.com" || bare.EndsWith(".google.com") ||
                      bare == "googleusercontent.com" || bare.EndsWith(".googleusercontent.com")))
                    continue;
                var name = c.Name ?? string.Empty;
                var value = c.Value ?? string.Empty;
                if (name.Length == 0 || value.Length == 0) continue;
                if (name.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0 || value.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0) continue;
                var cookiePath = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path;
                var key = $"{domain}\t{cookiePath}\t{name}";
                if (!seen.Add(key)) continue;
                var includeSub = domain.StartsWith('.') ? "TRUE" : "FALSE";
                var secure = c.IsSecure ? "TRUE" : "FALSE";
                long expiry = 0;
                if (!c.IsSession)
                    expiry = Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(c.Expires, DateTimeKind.Utc)).ToUnixTimeSeconds());
                if (c.IsHttpOnly) sb.Append("#HttpOnly_");
                sb.Append(domain).Append('\t').Append(includeSub).Append('\t').Append(cookiePath).Append('\t')
                  .Append(secure).Append('\t').Append(expiry).Append('\t').Append(name).Append('\t').Append(value).Append('\n');
            }
            if (sb.Length < 120) return null;
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return path;
        }
        catch
        {
            return null;
        }
    }

    private void Capture(string cookiesPath)
    {
        if (_captured) return;
        _captured = true;
        _poll?.Stop();
        CapturedCookiesPath = cookiesPath;
        SetStatus(Loc.Tr("Giriş algılandı · YouTube Music hesabın bağlanıyor…"), true);

        var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        closeTimer.Tick += (_, _) =>
        {
            closeTimer.Stop();
            try { DialogResult = true; }
            catch { Close(); }
        };
        closeTimer.Start();
    }

    private void SetStatus(string text, bool success)
    {
        StatusText.Text = text;
        if (success)
        {
            if (TryFindResource("SuccessBrush") is Brush brush)
            {
                StatusGlyph.Foreground = brush;
                StatusText.Foreground = brush;
            }
            StatusGlyph.Text = "\uE73E";
            StatusGlyph.FontFamily = (FontFamily)FindResource("IconFont");
        }
        else
        {
            if (TryFindResource("TextSecondaryBrush") is Brush brush)
            {
                StatusGlyph.Foreground = brush;
                StatusText.Foreground = brush;
            }
        }
    }

    private void ShowError(string title, string message)
    {
        _poll?.Stop();
        LoadingPanel.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Hidden;
        ErrorTitle.Text = title;
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        SetStatus(Loc.Tr("Bağlantı kurulamadı"), false);
    }

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (!_coreReady)
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            LoadingPanel.Visibility = Visibility.Visible;
            _ = InitializeBrowserAsync();
            return;
        }
        ErrorPanel.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Visible;
        try
        {
            if (Browser.Source == null) Browser.CoreWebView2?.Navigate(StartUrl);
            else Browser.CoreWebView2?.Reload();
            _poll?.Start();
            SetStatus("Sayfa yenileniyor…", false);
        }
        catch { }
    }

    private void OnOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        try { MusicServiceBase.OpenUrl("https://music.youtube.com/"); } catch { }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
