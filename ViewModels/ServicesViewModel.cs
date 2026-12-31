using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SoundRay.Services;
using SoundRay.Services.Platforms;
using SoundRay.Views;

namespace SoundRay.ViewModels;

/// <summary>
/// Ayarlar > Servisler sekmesinde gösterilen servis kartı. Hesap gerektiren servisler (Spotify,
/// Apple Music, YouTube Music) için bağlan / kes eylemlerini yönetir; diğer kaynaklar durum kartıdır.
/// </summary>
public class ServiceCardVm : ObservableObject
{
    private readonly IMusicService _service;
    private readonly SettingsService _settings;
    private readonly SpotifyService? _spotify;
    private readonly AppleMusicService? _apple;
    private readonly YouTubeMusicService? _ytmusic;
    private readonly NotificationService _notify;
    private bool _isBusy;
    private string _appleTokenInput;
    private bool _isAppleManualOpen;
    private bool _isYtManualOpen;
    private string _ytCookiesInput;
    private string _busyText = string.Empty;

    public ServiceCardVm(IMusicService service, SettingsService settings, SpotifyService? spotify, NotificationService notify)
    {
        _service = service;
        _settings = settings;
        _spotify = spotify;
        _apple = service as AppleMusicService;
        _ytmusic = service as YouTubeMusicService;
        _notify = notify;

        _appleTokenInput = settings.Settings.AppleMediaUserToken ?? string.Empty;
        _ytCookiesInput = settings.Settings.YtMusicCookiesPath ?? string.Empty;

        BrandBrush = ThemeService.BrushFromHex(service.BrandColor);
        BrandSoftBrush = ThemeService.BrushFromHex(service.BrandColor, 38);

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => !IsBusy && IsAccountService);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => !IsBusy && IsLoggedIn);
        BrowseYtCookiesCommand = new RelayCommand(BrowseYtCookies, () => IsYtMusic);
        OpenAccountPageCommand = new RelayCommand(OpenAccountPage, () => IsAccountService && !IsSpotify);
        SaveSpotifyCommand = new RelayCommand(SaveSpotify);
        ConnectAppleWithTokenCommand = new AsyncRelayCommand(ConnectAppleWithTokenAsync, () => !IsBusy && IsApple);
        ToggleAppleManualCommand = new RelayCommand(ToggleAppleManual, () => IsApple);
        ConnectYtWithCookiesCommand = new AsyncRelayCommand(ConnectYoutubeWithCookiesAsync, () => !IsBusy && IsYtMusic);
        ToggleYtManualCommand = new RelayCommand(ToggleYtManual, () => IsYtMusic);
    }

    public IMusicService Service => _service;
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand BrowseYtCookiesCommand { get; }
    public ICommand OpenAccountPageCommand { get; }
    public ICommand SaveSpotifyCommand { get; }
    public ICommand ConnectAppleWithTokenCommand { get; }
    public ICommand ToggleAppleManualCommand { get; }
    public ICommand ConnectYtWithCookiesCommand { get; }
    public ICommand ToggleYtManualCommand { get; }

    public string Id => _service.Id;
    public string Name => Loc.Tr(_service.Name);
    public string Glyph => _service.Glyph;
    public string Tagline => Loc.Tr(_service.Tagline);
    public string Description => Loc.Tr(_service.Description);
    public SolidColorBrush BrandBrush { get; }
    public SolidColorBrush BrandSoftBrush { get; }

    public bool IsSpotify => _service.Id == "spotify";
    public bool IsApple => _service.Id == "apple";
    public bool IsYtMusic => _service.Id == "ytmusic";
    public bool IsSoundCloud => _service.Id == "soundcloud";
    public bool IsAccountService => IsSpotify || IsApple || IsYtMusic;
    public bool IsOther => !IsAccountService;

    /// <summary>Kaynak arama, oynatma ve listelerde kullanılsın mı? (Ayarlar > Servisler anahtarı)</summary>
    public bool ServiceEnabled
    {
        get => _settings.IsServiceEnabled(Id);
        set
        {
            if (ServiceEnabled == value) return;
            _settings.SetServiceEnabled(Id, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(BadgeText));
            OnPropertyChanged(nameof(BadgeIsGood));
        }
    }

    /// <summary>Kartta gösterilen kısa açıklama (uzun tanıtım metni yerine).</summary>
    public string ShortDescription => Loc.Tr(Id switch
    {
        "spotify" => "Kitaplık, listeler ve arama",
        "apple" => "Hesabının listeleri ve Apple Music listeleri",
        "ytmusic" => "Arama, oynatma, indirme ve listeler",
        "soundcloud" => "Topluluk ses kaynakları",
        "archive" => "Ücretsiz arşiv kayıtları",
        "radio" => "Canlı radyo istasyonları",
        _ => _service.Tagline
    });

    public bool IsLoggedIn => IsSpotify ? _spotify?.IsLoggedIn == true
        : IsApple ? _apple?.HasAccount == true
        : IsYtMusic && _ytmusic?.HasAccount == true;

    public bool IsReady => _service.IsReady;
    public string StatusText => Loc.Tr(_service.StatusText);
    private string BadgeTextRaw
    {
        get
        {
            if (IsOther) return ServiceEnabled ? "Açık" : "Kapalı";
            if (IsSpotify)
            {
                if (_spotify?.NeedsReconnectForLibrary == true) return "Yeniden bağlan";
                if (_spotify?.IsLoggedIn == true) return "Bağlı";
                return _spotify?.IsReady == true ? "Arama hazır" : "Kurulum gerekli";
            }
            if (IsLoggedIn) return IsYtMusic && _settings.Settings.YtMusicPremium ? "Bağlı · Premium" : "Bağlı";
            return "Bağlı değil";
        }
    }

    public string BadgeText => Loc.Tr(BadgeTextRaw);
    public bool BadgeIsGood => IsSpotify
        ? (IsLoggedIn ? !NeedsReconnect : IsReady)
        : IsLoggedIn;
    public bool BadgeIsWarn => IsSpotify && _spotify?.NeedsReconnectForLibrary == true;

    public bool NeedsReconnect => IsSpotify && _spotify?.NeedsReconnectForLibrary == true;
    public string ReconnectHint => NeedsReconnect
        ? Loc.Tr("Çalma listelerin ve beğenilen şarkıların için Spotify'ı yeni izinlerle yeniden bağla.")
        : string.Empty;
    public bool HasReconnectHint => !string.IsNullOrEmpty(ReconnectHint);

    public bool CanConnect => IsAccountService && !IsLoggedIn;
    public bool ShowReconnect => IsSpotify && NeedsReconnect;
    public bool ShowDisconnect => IsLoggedIn && !ShowReconnect;
    public bool ShowConnectButton => ShowReconnect || CanConnect;
    public bool ShowAccountFields => false;
    public bool ShowSpotifyFields => IsSpotify && (!IsLoggedIn || NeedsReconnect);

    public string ConnectButtonText
    {
        get
        {
            if (IsSpotify) return Loc.Tr(ShowReconnect || IsLoggedIn ? "Yeniden Bağlan" : "Spotify ile Bağlan");
            if (IsApple) return Loc.Tr("Apple Music ile Bağlan");
            return Loc.Tr("YouTube Music ile Bağlan");
        }
    }

    // ---------------------------------------------------------------- Spotify alanları
    public string SpotifyClientId
    {
        get => _settings.Settings.SpotifyClientId;
        set
        {
            var v = (value ?? string.Empty).Trim();
            if (string.Equals(_settings.Settings.SpotifyClientId, v, StringComparison.Ordinal)) return;
            _settings.Settings.SpotifyClientId = v;
            _settings.Save();
            OnPropertyChanged();
            _spotify?.NotifySettingsChanged();
            Refresh();
        }
    }

    public string SpotifyClientSecret
    {
        get => _settings.Settings.SpotifyClientSecret;
        set
        {
            var v = (value ?? string.Empty).Trim();
            if (string.Equals(_settings.Settings.SpotifyClientSecret, v, StringComparison.Ordinal)) return;
            _settings.Settings.SpotifyClientSecret = v;
            _settings.Save();
            OnPropertyChanged();
            _spotify?.NotifySettingsChanged();
            Refresh();
        }
    }

    public string SpotifyRedirectUri => SpotifyService.RedirectUri;
    public bool ShowSpotifySetup => IsSpotify;
    public string SpotifySetupHint =>
        Loc.Tr("Spotify ile bağlanmak için developer.spotify.com/dashboard üzerinden ücretsiz bir uygulama oluştur, Client ID'yi (isteğe bağlı Client Secret) buraya gir ve yönlendirme adresi olarak yukarıdaki adresi ekle.");

    // ---------------------------------------------------------------- Apple Music alanları
    public string AppleTokenInput
    {
        get => _appleTokenInput;
        set => Set(ref _appleTokenInput, value ?? string.Empty);
    }

    public string AppleManualToggleText => Loc.Tr(_isAppleManualOpen
        ? "Gelişmiş seçeneği gizle"
        : "Gelişmiş: belirteci elle yapıştır");

    public bool IsAppleManualOpen
    {
        get => _isAppleManualOpen;
        set
        {
            if (!Set(ref _isAppleManualOpen, value)) return;
            OnPropertyChanged(nameof(AppleManualToggleText));
        }
    }

    public string AppleSetupHint =>
        Loc.Tr("“Apple Music ile Bağlan”a bas, Apple ID'nle giriş yap; hesabın otomatik algılanır.");

    // ---------------------------------------------------------------- YouTube Music alanları
    public string YtCookiesInput
    {
        get => _ytCookiesInput;
        set => Set(ref _ytCookiesInput, value ?? string.Empty);
    }

    public bool IsYtManualOpen
    {
        get => _isYtManualOpen;
        set
        {
            if (!Set(ref _isYtManualOpen, value)) return;
            OnPropertyChanged(nameof(YtManualToggleText));
        }
    }

    public string YtManualToggleText => Loc.Tr(_isYtManualOpen
        ? "Gelişmiş seçeneği gizle"
        : "Gelişmiş: cookies.txt dosyası seç");

    public string YtSetupHint =>
        Loc.Tr("“YouTube Music ile Bağlan”a bas, Google hesabınla giriş yap; hesabın otomatik algılanır.");

    public bool ShowBusy => IsBusy;
    public string BusyText => Loc.Tr(_busyText);
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(ShowBusy));
            OnPropertyChanged(nameof(BusyText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsLoggedIn));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(BadgeIsGood));
        OnPropertyChanged(nameof(BadgeIsWarn));
        OnPropertyChanged(nameof(NeedsReconnect));
        OnPropertyChanged(nameof(HasReconnectHint));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(ShowReconnect));
        OnPropertyChanged(nameof(ShowDisconnect));
        OnPropertyChanged(nameof(ShowConnectButton));
        OnPropertyChanged(nameof(ShowAccountFields));
        OnPropertyChanged(nameof(ShowSpotifyFields));
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(ServiceEnabled));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SaveSpotify()
    {
        _settings.Save();
        _spotify?.NotifySettingsChanged();
        _notify.Success("Spotify bilgileri kaydedildi", string.IsNullOrWhiteSpace(SpotifyClientId) ? "Client ID boş; arama için gerekli." : "Artık bağlanabilirsin.");
        Refresh();
    }

    private async Task ConnectAsync()
    {
        if (IsBusy) return;
        if (IsSpotify) { await ConnectSpotifyAsync(); return; }
        if (IsApple) { await ConnectAppleAsync(); return; }
        if (IsYtMusic) await ConnectYoutubeMusicAsync();
    }

    private async Task ConnectSpotifyAsync()
    {
        if (_spotify == null) return;
        IsBusy = true;
        _busyText = "Tarayıcıda giriş bekleniyor… (180 sn)";
        OnPropertyChanged(nameof(BusyText));
        try
        {
            var ok = await _spotify.ConnectInteractiveAsync();
            if (ok) _notify.Success("Spotify bağlandı", "Hesabın SoundRay'e bağlandı.");
            Refresh();
        }
        catch (OperationCanceledException)
        {
            _notify.Warning("Spotify bağlantısı zaman aşımına uğradı", "Tarayıcıda girişi tamamladığından emin ol.");
        }
        catch (Exception ex)
        {
            _notify.Error("Spotify bağlanamadı", ex.Message);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task ConnectAppleAsync()
    {
        if (_apple == null || IsBusy) return;

        // Kullanıcı dostu akış: uygulama içi giriş penceresi açılır, belirteç otomatik yakalanır.
        var dialog = new AppleSignInWindow { Owner = Application.Current?.MainWindow };
        bool? result;
        try { result = dialog.ShowDialog(); }
        catch (Exception ex)
        {
            _notify.Error("Apple Music giriş penceresi açılamadı", ex.Message);
            return;
        }

        var captured = dialog.CapturedToken?.Trim() ?? string.Empty;
        if (result != true || captured.Length == 0)
        {
            // Kullanıcı girişi yarıda bıraktı; elle belirteç girme seçeneğini öne çıkar.
            return;
        }

        await ValidateAndSaveAppleTokenAsync(captured);
    }

    private async Task ConnectAppleWithTokenAsync()
    {
        if (_apple == null) return;
        var token = AppleTokenInput.Trim();
        if (token.Length == 0)
        {
            _notify.Warning("Belirteç gerekli", "Apple Music medya kullanıcı belirtecini (media-user-token) yapıştır.");
            return;
        }
        await ValidateAndSaveAppleTokenAsync(token);
    }

    private async Task ValidateAndSaveAppleTokenAsync(string token)
    {
        if (_apple == null) return;
        IsBusy = true;
        _busyText = "Apple Music hesabı doğrulanıyor…";
        OnPropertyChanged(nameof(BusyText));
        try
        {
            var (ok, msg) = await _apple.ValidateAccountAsync(token);
            if (!ok)
            {
                _notify.Error("Apple Music bağlanamadı", msg);
                return;
            }
            _settings.Settings.AppleMediaUserToken = token;
            _settings.Settings.AppleUserName = "Apple Music";
            _settings.Save();
            AppleTokenInput = token;
            IsAppleManualOpen = false;
            _notify.Success("Apple Music bağlandı", msg);
            Refresh();
        }
        catch (Exception ex)
        {
            _notify.Error("Apple Music bağlanamadı", ex.Message);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private void ToggleAppleManual()
    {
        IsAppleManualOpen = !IsAppleManualOpen;
    }

    private void ToggleYtManual()
    {
        IsYtManualOpen = !IsYtManualOpen;
    }

    private async Task ConnectYoutubeMusicAsync()
    {
        if (_ytmusic == null || IsBusy) return;

        // Kullanıcı dostu akış: uygulama içi Google girişi; çerezler otomatik dışa aktarılır.
        var dialog = new YouTubeSignInWindow { Owner = Application.Current?.MainWindow };
        bool? result;
        try { result = dialog.ShowDialog(); }
        catch (Exception ex)
        {
            _notify.Error("YouTube Music giriş penceresi açılamadı", ex.Message);
            return;
        }

        var path = dialog.CapturedCookiesPath;
        if (result != true || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        await ValidateYoutubeCookiesAsync(path);
    }

    private async Task ConnectYoutubeWithCookiesAsync()
    {
        if (_ytmusic == null) return;
        var input = YtCookiesInput.Trim().Trim('"');
        if (input.Length == 0)
        {
            _notify.Warning("Çerez dosyası gerekli", "Gelişmiş seçenekte cookies.txt dosyasının yolunu yaz ya da Gözat ile seç.");
            return;
        }
        if (!File.Exists(input))
        {
            _notify.Error("Çerez dosyası bulunamadı", input);
            return;
        }
        await ValidateYoutubeCookiesAsync(input);
    }

    private async Task ValidateYoutubeCookiesAsync(string input)
    {
        if (_ytmusic == null) return;
        IsBusy = true;
        _busyText = "YouTube Music hesabı doğrulanıyor…";
        OnPropertyChanged(nameof(BusyText));
        try
        {
            _settings.Settings.YtMusicCookiesPath = input;
            _settings.Save();
            YtDlp.CookiesPath = input;
            var (ok, premium, msg) = await _ytmusic.VerifyAccountAsync();
            if (!ok)
            {
                _settings.Settings.YtMusicCookiesPath = string.Empty;
                _settings.Settings.YtMusicAccountName = string.Empty;
                _settings.Settings.YtMusicPremium = false;
                _settings.Save();
                YtDlp.CookiesPath = null;
                _notify.Error("YouTube Music bağlanamadı", msg);
                Refresh();
                return;
            }
            _settings.Settings.YtMusicAccountName = "YouTube Music";
            _settings.Settings.YtMusicPremium = premium;
            _settings.Save();
            YtCookiesInput = input;
            IsYtManualOpen = false;
            _notify.Success("YouTube Music bağlandı", premium ? "Premium hesap · 256 kbps indirme" : msg);
            Refresh();
        }
        catch (Exception ex)
        {
            _notify.Error("YouTube Music bağlanamadı", ex.Message);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task DisconnectAsync()
    {
        if (IsBusy) return;
        try
        {
            if (IsSpotify && _spotify != null)
            {
                await _spotify.DisconnectAsync();
                _notify.Info("Spotify bağlantısı kesildi", "Hesap bilgileri temizlendi.");
            }
            else if (IsApple)
            {
                _settings.Settings.AppleMediaUserToken = string.Empty;
                _settings.Settings.AppleUserName = string.Empty;
                _settings.Save();
                AppleTokenInput = string.Empty;
                _notify.Info("Apple Music bağlantısı kesildi", "Hesap bilgileri temizlendi.");
            }
            else if (IsYtMusic)
            {
                _settings.Settings.YtMusicCookiesPath = string.Empty;
                _settings.Settings.YtMusicAccountName = string.Empty;
                _settings.Settings.YtMusicPremium = false;
                _settings.Save();
                YtDlp.CookiesPath = null;
                YtCookiesInput = string.Empty;
                _notify.Info("YouTube Music bağlantısı kesildi", "Hesap bilgileri temizlendi.");
            }
            Refresh();
        }
        catch (Exception ex)
        {
            _notify.Error("Bağlantı kesilemedi", ex.Message);
        }
    }

    private void BrowseYtCookies()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Tr("YouTube Music çerez dosyasını seç (cookies.txt)"),
            Filter = Loc.Tr("Çerez dosyası (cookies.txt)|*.txt|Tüm dosyalar (*.*)|*.*"),
            CheckFileExists = true
        };
        try
        {
            var current = YtCookiesInput.Trim().Trim('"');
            if (current.Length > 0 && File.Exists(current))
                dialog.InitialDirectory = Path.GetDirectoryName(current);
        }
        catch { }
        if (dialog.ShowDialog() == true) YtCookiesInput = dialog.FileName;
    }

    private void OpenAccountPage()
    {
        if (IsApple) MusicServiceBase.OpenUrl("https://music.apple.com/tr/browse");
        else if (IsYtMusic) MusicServiceBase.OpenUrl("https://music.youtube.com/");
    }
}

/// <summary>Ayarlar &gt; Servisler sekmesinin kart koleksiyonu.</summary>
public class ServicesViewModel : ObservableObject
{
    public ObservableCollection<ServiceCardVm> AccountCards { get; } = new();
    public ObservableCollection<ServiceCardVm> OtherCards { get; } = new();

    public ServicesViewModel(IEnumerable<IMusicService> services, SettingsService settings, SpotifyService? spotify, NotificationService notify)
    {
        foreach (var s in services)
        {
            var card = new ServiceCardVm(s, settings, spotify, notify);
            if (card.IsAccountService) AccountCards.Add(card);
            else OtherCards.Add(card);
            s.StateChanged += (_, _) =>
            {
                var d = Application.Current?.Dispatcher;
                if (d == null || d.CheckAccess()) card.Refresh();
                else d.BeginInvoke(card.Refresh);
            };
        }
    }

    public void RefreshAll()
    {
        foreach (var c in AccountCards) c.Refresh();
        foreach (var c in OtherCards) c.Refresh();
    }
}
