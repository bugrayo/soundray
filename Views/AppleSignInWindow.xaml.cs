using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.Views;

/// <summary>
/// Apple Music hesabı için uygulama içi giriş penceresi. Kullanıcı Apple ID'siyle giriş yaptığında
/// music.apple.com'un yazdığı <c>media-user-token</c> çerezini otomatik yakalar; belirteç için
/// geliştirici araçlarıyla uğraşmak gerekmez. Elle belirteç yapıştırma yedeği Ayarlar'da durur.
/// </summary>
public partial class AppleSignInWindow : Window
{
    private const string StartUrl = "https://music.apple.com/tr/login";
    private static readonly string[] CookieScopes =
    {
        "https://music.apple.com/",
        "https://beta.music.apple.com/"
    };

    private DispatcherTimer? _poll;
    private bool _coreReady;
    private bool _captured;
    private bool _checking;
    private bool _firstNavigationDone;

    /// <summary>Girişten sonra yakalanan medya kullanıcı belirteci.</summary>
    public string? CapturedToken { get; private set; }

    public AppleSignInWindow()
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
            _poll.Tick += async (_, _) => await CheckForTokenAsync();
            _poll.Start();
        }
        catch (Exception ex)
        {
            _coreReady = false;
            ShowError(
                Loc.Tr("Giriş penceresi açılamadı"),
                Loc.Tr("Microsoft Edge WebView2 çalışma zamanı başlatılamadı. Edge WebView2 Runtime'ı kurduktan sonra tekrar dene ya da aşağıdaki “Tarayıcıda Aç” düğmesini kullanıp belirteci elle yapıştır.") + "\n\n" + ex.Message);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Apple ID giriş akışındaki pencereleri aynı görünümde aç; dış bağlantıları sistem tarayıcısına devret.
        e.Handled = true;
        try
        {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) &&
                (uri.Host.EndsWith("apple.com", StringComparison.OrdinalIgnoreCase)))
            {
                Browser.CoreWebView2?.Navigate(e.Uri);
            }
            else if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var external) &&
                     (external.Scheme == Uri.UriSchemeHttp || external.Scheme == Uri.UriSchemeHttps))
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
                Loc.Tr("Apple Music sayfası yüklenemedi"),
                Loc.Tr("İnternet bağlantını kontrol edip tekrar dene. Sayfa açılmazsa Apple Music'e tarayıcıdan giriş yapıp belirteci Ayarlar > Servisler bölümünden elle yapıştırabilirsin."));
            return;
        }
        _firstNavigationDone = true;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Visible;

        var host = Browser.Source?.Host ?? string.Empty;
        if (host.Contains("music.apple.com", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus(Loc.Tr("Giriş bekleniyor… Apple ID'nle giriş yaptığında pencere kendiliğinden kapanır."), false);
        }
        else
        {
            SetStatus(Loc.Tr("Apple ID ile giriş yapılıyor…"), false);
        }

        await CheckForTokenAsync();
    }

    private async Task CheckForTokenAsync()
    {
        if (_captured || _checking || !_coreReady) return;
        _checking = true;
        try
        {
            var core = Browser.CoreWebView2;
            if (core == null) return;

            // 1) Çerezler: media-user-token music.apple.com alan adına yazılır (HttpOnly olabilir).
            foreach (var scope in CookieScopes)
            {
                IReadOnlyList<CoreWebView2Cookie> cookies;
                try { cookies = await core.CookieManager.GetCookiesAsync(scope); }
                catch { continue; }
                foreach (var c in cookies)
                {
                    if (c.Name.Equals("media-user-token", StringComparison.OrdinalIgnoreCase) &&
                        LooksLikeToken(c.Value))
                    {
                        Capture(c.Value);
                        return;
                    }
                }
            }

            // 2) Sayfa içi yedek: localStorage / document.cookie üzerinden aynı adı ara.
            var source = Browser.Source;
            if (source == null || !source.Host.EndsWith("music.apple.com", StringComparison.OrdinalIgnoreCase)) return;

            string raw;
            try { raw = await core.ExecuteScriptAsync(TokenProbeScript); }
            catch { return; }
            if (string.IsNullOrWhiteSpace(raw) || raw == "null" || raw == "\"{}\"") return;

            string json;
            try
            {
                json = JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
            }
            catch { return; }
            if (string.IsNullOrWhiteSpace(json) || json == "{}") return;

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && LooksLikeToken(prop.Value.GetString()))
                    {
                        Capture(prop.Value.GetString()!);
                        return;
                    }
                }
            }
            catch { }
        }
        finally
        {
            _checking = false;
        }
    }

    private static bool LooksLikeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim().Trim('"');
        return v.Length >= 40 && v.All(ch => ch >= '!' && ch <= '~');
    }

    private void Capture(string token)
    {
        if (_captured) return;
        _captured = true;
        _poll?.Stop();
        CapturedToken = token.Trim().Trim('"');
        SetStatus(Loc.Tr("Giriş algılandı · Apple Music hesabın bağlanıyor…"), true);

        // Kullanıcı kısa onay mesajını görsün, sonra pencere kendiliğinden kapanır.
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
        var brushKey = success ? "SuccessBrush" : "TextSecondaryBrush";
        if (TryFindResource(brushKey) is Brush brush)
        {
            StatusGlyph.Foreground = brush;
            StatusText.Foreground = success ? brush : (TryFindResource("TextSecondaryBrush") as Brush ?? StatusText.Foreground);
        }
        if (success)
        {
            StatusGlyph.Text = "\uE73E";
            StatusGlyph.FontFamily = (FontFamily)FindResource("IconFont");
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
        try { MusicServiceBase.OpenUrl("https://music.apple.com/tr/login"); } catch { }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private const string TokenProbeScript = """
        (() => {
            try {
                const out = {};
                const re = /media[-_]?user[-_]?token/i;
                const add = (k, v) => { if (typeof v === 'string' && v.length >= 40 && v.length < 4000) out[k] = v; };
                const walk = (value, depth) => {
                    if (depth > 4 || value === null || value === undefined) return;
                    if (typeof value === 'string') {
                        const m = value.match(/"media-user-token"\s*:\s*"([^"]{40,})"/);
                        if (m) add('embedded', m[1]);
                        return;
                    }
                    if (typeof value !== 'object') return;
                    for (const k of Object.keys(value)) {
                        if (re.test(k)) add(k, value[k]);
                        walk(value[k], depth + 1);
                    }
                };
                for (let i = 0; i < localStorage.length; i++) {
                    const k = localStorage.key(i) || '';
                    const v = localStorage.getItem(k) || '';
                    if (re.test(k)) add(k, v);
                    if (v.indexOf('media-user-token') >= 0 || k === 'music') {
                        try { walk(JSON.parse(v), 0); } catch (e) {}
                    }
                }
                const m = document.cookie.match(/(?:^|;\s*)media-user-token=([^;]+)/);
                if (m) add('document.cookie', decodeURIComponent(m[1]));
                return JSON.stringify(out);
            } catch (e) { return '{}'; }
        })()
        """;
}
