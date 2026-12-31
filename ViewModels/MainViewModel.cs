using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

public class MainViewModel : ObservableObject
{
    private readonly LibraryService _library;
    private readonly NotificationService _notify;
    private string _currentKey = "home";
    private object _currentPage;

    public PlayerViewModel Player { get; }
    public HomeViewModel Home { get; }
    public SearchViewModel Search { get; }
    public LibraryViewModel LibraryVm { get; }
    public PlaylistsViewModel PlaylistsVm { get; }
    public ServicesViewModel ServicesVm { get; }
    public SettingsViewModel SettingsVm { get; }
    public StatsViewModel StatsVm { get; }

    public ObservableCollection<ToastMessage> Toasts { get; } = new();

    public ICommand NavigateCommand { get; }
    public ICommand DismissToastCommand { get; }

    public MainViewModel(PlayerViewModel player, LibraryService library, List<IMusicService> services, SpotifyService spotify,
        SettingsService settings, DownloadManager downloads, NotificationService notify, ThemeService theme, LocalMusicService local)
    {
        Player = player;
        _library = library;
        _notify = notify;

        Search = new SearchViewModel(services, library, downloads, settings, player);
        Home = new HomeViewModel(player, library, settings, downloads, Navigate);
        LibraryVm = new LibraryViewModel(library, local, player, notify, downloads, Navigate);
        PlaylistsVm = new PlaylistsViewModel(services, player, notify, settings, spotify, library, downloads);
        ServicesVm = new ServicesViewModel(services, settings, spotify, notify);
        SettingsVm = new SettingsViewModel(settings, theme, notify, ServicesVm);
        StatsVm = new StatsViewModel(library, local);

        // Kişiselleştirme: kullanıcının seçtiği başlangıç sayfası
        switch ((settings.Settings.StartPage ?? "home").ToLowerInvariant())
        {
            case "search": _currentKey = "search"; _currentPage = Search; break;
            case "library": _currentKey = "library"; _currentPage = LibraryVm; break;
            case "playlists": _currentKey = "playlists"; _currentPage = PlaylistsVm; break;
            default: _currentKey = "home"; _currentPage = Home; break;
        }

        NavigateCommand = new RelayCommand<string>(key => Navigate(key ?? "home"));
        DismissToastCommand = new RelayCommand<ToastMessage>(t => { if (t != null && Toasts.Contains(t)) Toasts.Remove(t); });

        _library.Changed += (_, _) =>
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) OnPropertyChanged(nameof(LibrarySummaryText));
            else d.BeginInvoke(() => OnPropertyChanged(nameof(LibrarySummaryText)));
        };
        _notify.Raised += AddToast;
        Loc.LanguageChanged += () =>
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) OnPropertyChanged(nameof(LibrarySummaryText));
            else d.BeginInvoke(() => OnPropertyChanged(nameof(LibrarySummaryText)));
        };

        Home.OnActivated();
        if (_currentPage is IPageViewModel startVm && !ReferenceEquals(_currentPage, Home)) startVm.OnActivated();
    }

    public object CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    public string CurrentKey => _currentKey;
    public bool IsHomeSelected { get => _currentKey == "home"; set { if (value) Navigate("home"); } }
    public bool IsSearchSelected { get => _currentKey == "search"; set { if (value) Navigate("search"); } }
    public bool IsLibrarySelected { get => _currentKey == "library"; set { if (value) Navigate("library"); } }
    public bool IsPlaylistsSelected { get => _currentKey == "playlists"; set { if (value) Navigate("playlists"); } }
    public bool IsStatsSelected { get => _currentKey == "stats"; set { if (value) Navigate("stats"); } }
    public bool IsSettingsSelected { get => _currentKey == "settings"; set { if (value) Navigate("settings"); } }

    public string VersionText => "SoundRay 0.1.1 Beta";
    public string LibrarySummaryText => Loc.F("summary_lib", _library.Favorites.Count, _library.Recent.Count);

    public void Navigate(string key)
    {
        object page;
        string normalized;
        switch (key)
        {
            case "search": page = Search; normalized = "search"; break;
            case "library": page = LibraryVm; normalized = "library"; break;
            case "playlists": page = PlaylistsVm; normalized = "playlists"; break;
            case "downloads": LibraryVm.OpenTab(3); page = LibraryVm; normalized = "library"; break;
            case "services": page = SettingsVm; normalized = "settings"; SettingsVm.Tab = "services"; break;
            case "stats": page = StatsVm; normalized = "stats"; break;
            case "settings": page = SettingsVm; normalized = "settings"; break;
            default: page = Home; normalized = "home"; break;
        }
        _currentKey = normalized;
        CurrentPage = page;
        if (page is IPageViewModel vm) vm.OnActivated();
        OnPropertyChanged(nameof(CurrentKey));
        OnPropertyChanged(nameof(IsHomeSelected));
        OnPropertyChanged(nameof(IsSearchSelected));
        OnPropertyChanged(nameof(IsLibrarySelected));
        OnPropertyChanged(nameof(IsPlaylistsSelected));
        OnPropertyChanged(nameof(IsStatsSelected));
        OnPropertyChanged(nameof(IsSettingsSelected));
        OnPropertyChanged(nameof(LibrarySummaryText));
    }

    public void SearchInService(string sourceId)
    {
        Navigate("search");
    }

    private void AddToast(ToastMessage toast)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) AddToastCore(toast);
        else d.BeginInvoke(() => AddToastCore(toast));
    }

    private void AddToastCore(ToastMessage toast)
    {
        Toasts.Insert(0, toast);
        while (Toasts.Count > 4) Toasts.RemoveAt(Toasts.Count - 1);
        _ = RemoveLaterAsync(toast);
    }

    private async Task RemoveLaterAsync(ToastMessage toast)
    {
        await Task.Delay(toast.Kind == ToastKind.Error ? 7000 : 4200).ConfigureAwait(false);
        var d = Application.Current?.Dispatcher;
        if (d != null) await d.BeginInvoke(() => { if (Toasts.Contains(toast)) Toasts.Remove(toast); });
    }
}
