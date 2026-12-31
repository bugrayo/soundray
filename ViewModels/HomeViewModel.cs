using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

public class HomeViewModel : ObservableObject, IPageViewModel
{
    private readonly PlayerViewModel _player;
    private readonly LibraryService _library;
    private readonly DownloadManager _downloads;
    private readonly Action<string> _navigate;

    public ObservableCollection<Track> Recents { get; } = new();
    public ObservableCollection<Track> Favorites { get; } = new();
    public ObservableCollection<Track> Downloads { get; } = new();

    public HomeViewModel(PlayerViewModel player, LibraryService library, SettingsService settings,
        DownloadManager downloads, Action<string> navigate)
    {
        _player = player;
        _library = library;
        _downloads = downloads;
        _navigate = navigate;

        GoSearchCommand = new RelayCommand(() => _navigate("search"));
        GoLibraryCommand = new RelayCommand(() => _navigate("library"));
        GoPlaylistsCommand = new RelayCommand(() => _navigate("playlists"));
        GoDownloadsCommand = new RelayCommand(() => _navigate("downloads"));
        ShuffleFavoritesCommand = new RelayCommand(ShuffleFavorites);

        _library.Changed += (_, _) =>
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) Refresh();
            else d.BeginInvoke(Refresh);
        };

        Refresh();
    }

    public ICommand GoSearchCommand { get; }
    public ICommand GoLibraryCommand { get; }
    public ICommand GoPlaylistsCommand { get; }
    public ICommand GoDownloadsCommand { get; }
    public ICommand ShuffleFavoritesCommand { get; }

    public string Greeting
    {
        get
        {
            var hour = DateTime.Now.Hour;
            if (hour < 6) return Loc.T("greet_night");
            if (hour < 12) return Loc.T("greet_morning");
            if (hour < 18) return Loc.T("greet_day");
            return Loc.T("greet_evening");
        }
    }

    private static readonly string[] TurkishMonths =
        { "Ocak", "Şubat", "Mart", "Nisan", "Mayıs", "Haziran", "Temmuz", "Ağustos", "Eylül", "Ekim", "Kasım", "Aralık" };
    private static readonly string[] TurkishDays = { "Pazar", "Pazartesi", "Salı", "Çarşamba", "Perşembe", "Cuma", "Cumartesi" };

    /// <summary>Kültür verisinden (ICU) bağımsız Türkçe tarih metni; ör. "28 Aralık Pazar".</summary>
    public string DateText
    {
        get
        {
            var now = DateTime.Now;
            if (Loc.CurrentCode != "tr")
            {
                try { return now.ToString("dddd, MMMM d", System.Globalization.CultureInfo.CurrentUICulture); } catch { }
            }
            return $"{now.Day} {TurkishMonths[now.Month - 1]} {TurkishDays[(int)now.DayOfWeek]}";
        }
    }

    public string HeroSubtitle => "Bugün ne dinlemek istersin? Tek aramayla şarkı bul, tek tıkla çal, istersen çevrimdışı için indir.";

    public bool HasRecents => Recents.Count > 0;
    public bool HasFavorites => Favorites.Count > 0;
    public bool HasDownloads => Downloads.Count > 0;
    public bool HasContent => HasRecents || HasFavorites || HasDownloads;
    public bool IsEmpty => !HasContent;
    public bool CanShuffleFavorites => Favorites.Count > 0;

    public string SummaryText
    {
        get
        {
            var parts = new List<string>();
            if (Favorites.Count > 0) parts.Add($"{Favorites.Count} favori");
            if (Recents.Count > 0) parts.Add($"{Recents.Count} son çalınan");
            if (Downloads.Count > 0) parts.Add($"{Downloads.Count} indirme");
            return parts.Count == 0 ? "Henüz içerik yok" : string.Join(" · ", parts);
        }
    }

    public void OnActivated() => Refresh();

    public void Refresh()
    {
        Fill(Recents, _library.Recent, 16);
        Fill(Favorites, _library.Favorites, 20);
        Fill(Downloads, _library.Downloads, 16);
        OnPropertyChanged(nameof(HasRecents));
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanShuffleFavorites));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(Greeting));
        OnPropertyChanged(nameof(DateText));
    }

    private void Fill(ObservableCollection<Track> target, IReadOnlyList<Track> source, int max)
    {
        target.Clear();
        var items = source.Take(max).Select(t => t.Clone()).ToList();
        _library.SyncFlags(items);
        _downloads.SyncFlags(items);
        foreach (var t in items) target.Add(t);
    }

    private void ShuffleFavorites()
    {
        if (_library.Favorites.Count == 0) return;
        var list = _library.Favorites.Select(t => t.Clone()).ToList();
        var start = list[Random.Shared.Next(list.Count)];
        _ = _player.PlayFromList(list, start);
    }
}
