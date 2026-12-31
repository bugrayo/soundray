using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

/// <summary>Kitaplıktaki bir çalma listesinin liste görünümü için özeti.</summary>
public class LibraryPlaylistItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? ArtworkUrl { get; init; }
    public int TrackCount { get; init; }
    public string TrackCountText => Loc.F("track_count_fmt", TrackCount);
}

public class LibraryViewModel : ObservableObject, IPageViewModel
{
    private readonly LibraryService _library;
    private readonly LocalMusicService _local;
    private readonly PlayerViewModel _player;
    private readonly NotificationService _notify;
    private readonly DownloadManager _downloads;
    private readonly Action<string> _navigate;
    private int _tab;
    private bool _isScanning;
    private string _scanStatus = string.Empty;
    private string _liveScanMessage = string.Empty;
    private LibraryPlaylistItem? _selectedPlaylist;

    public ObservableCollection<Track> Favorites { get; } = new();
    public ObservableCollection<Track> Recents { get; } = new();
    public ObservableCollection<Track> DownloadedTracks { get; } = new();
    public ObservableCollection<Track> LocalTracks { get; } = new();
    public ObservableCollection<string> Folders { get; } = new();
    public ObservableCollection<LibraryPlaylistItem> Playlists { get; } = new();
    public ObservableCollection<Track> PlaylistTracks { get; } = new();

    public LibraryViewModel(LibraryService library, LocalMusicService local, PlayerViewModel player, NotificationService notify,
        DownloadManager downloads, Action<string> navigate)
    {
        _library = library;
        _local = local;
        _player = player;
        _notify = notify;
        _downloads = downloads;
        _navigate = navigate;

        SelectTabCommand = new RelayCommand<string>(s =>
        {
            if (int.TryParse(s, out var t)) SelectTab(t);
        });
        AddFolderCommand = new AsyncRelayCommand(AddFolderAsync, () => !IsScanning);
        RemoveFolderCommand = new RelayCommand<string>(RemoveFolder);
        RescanCommand = new AsyncRelayCommand(() => RescanAsync(), () => !IsScanning);
        PlayAllCommand = new RelayCommand(PlayAll);
        ShuffleCommand = new RelayCommand(Shuffle);
        OpenPlaylistCommand = new RelayCommand<LibraryPlaylistItem>(OpenPlaylist);
        BackToPlaylistsCommand = new RelayCommand(ClosePlaylist);
        GoImportCommand = new RelayCommand(() => _navigate("playlists"));
        RemovePlaylistCommand = new RelayCommand<LibraryPlaylistItem>(RemovePlaylist);
        DownloadPlaylistCommand = new RelayCommand(DownloadSelectedPlaylist, () => IsPlaylistsTab && SelectedPlaylist != null && PlaylistTracks.Count > 0);

        // Kitaplık değişikliklerinde tüm listeleri sıfırdan kurmak yerine yalnızca özetleri tazele;
        // seçili listenin parçaları değişmediyse yeniden klonlanmaz (gezinme ve tıklama anında kalır).
        _library.Changed += (_, _) => OnUi(() => RefreshFromLibrary(false));
        _library.ScanStateChanged += (_, _) => OnUi(OnScanStateChanged);
        _local.StateChanged += (_, _) => OnUi(RefreshLocal);
        _downloads.Changed += (_, _) => OnUi(SyncDownloadFlags);
        Loc.LanguageChanged += () => OnUi(RaiseTabTexts);

        Refresh();
    }

    public ICommand SelectTabCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveFolderCommand { get; }
    public ICommand RescanCommand { get; }
    public ICommand PlayAllCommand { get; }
    public ICommand ShuffleCommand { get; }
    public ICommand OpenPlaylistCommand { get; }
    public ICommand BackToPlaylistsCommand { get; }
    public ICommand GoImportCommand { get; }
    public ICommand RemovePlaylistCommand { get; }
    public ICommand DownloadPlaylistCommand { get; }

    private void DownloadSelectedPlaylist()
    {
        if (SelectedPlaylist == null || PlaylistTracks.Count == 0) return;
        // Seçili listenin güncel kopyasını kullan (arayüzdeki liste bayat olabilir).
        var playlist = _library.FindPlaylist(SelectedPlaylist.Id);
        if (playlist != null && playlist.Tracks.Count > 0)
        {
            _downloads.EnqueueMany(playlist.Tracks);
            SyncDownloadFlags();
            return;
        }
        _downloads.EnqueueMany(PlaylistTracks.ToList());
    }

    // Sekmeler: 0 Listelerim, 1 Favoriler, 2 Son Çalınanlar, 3 İndirilenler, 4 Yerel Müzik
    public bool IsPlaylistsTab => _tab == 0;
    public bool IsFavoritesTab => _tab == 1;
    public bool IsRecentTab => _tab == 2;
    public bool IsDownloadsTab => _tab == 3;
    public bool IsLocalTab => _tab == 4;

    public LibraryPlaylistItem? SelectedPlaylist
    {
        get => _selectedPlaylist;
        private set
        {
            if (!Set(ref _selectedPlaylist, value)) return;
            OnPropertyChanged(nameof(HasSelectedPlaylist));
            OnPropertyChanged(nameof(ShowPlaylistGrid));
            OnPropertyChanged(nameof(ShowPlaylistDetail));
            OnPropertyChanged(nameof(SelectedPlaylistName));
            OnPropertyChanged(nameof(SelectedPlaylistCountText));
            OnPropertyChanged(nameof(SelectedPlaylistArtworkUrl));
            OnPropertyChanged(nameof(SelectedPlaylistCoverVisible));
            OnPropertyChanged(nameof(CanPlayOrShuffle));
            OnPropertyChanged(nameof(CanRemoveSelectedPlaylist));
        }
    }

    public bool HasSelectedPlaylist => SelectedPlaylist != null;
    public bool ShowPlaylistGrid => IsPlaylistsTab && SelectedPlaylist == null;
    public bool ShowPlaylistDetail => IsPlaylistsTab && SelectedPlaylist != null;
    public string SelectedPlaylistName => SelectedPlaylist?.Name ?? string.Empty;
    public string SelectedPlaylistCountText => Loc.F("count_tracks", PlaylistTracks.Count);
    public string? SelectedPlaylistArtworkUrl => SelectedPlaylist?.ArtworkUrl;
    public bool SelectedPlaylistCoverVisible => !string.IsNullOrWhiteSpace(SelectedPlaylistArtworkUrl);
    public bool CanRemoveSelectedPlaylist => SelectedPlaylist != null;

    public string PlaylistsTabText => Loc.F("tab_playlists", Playlists.Count);
    public string FavoritesTabText => Loc.F("tab_favorites", Favorites.Count);
    public string RecentsTabText => Loc.F("tab_recents", Recents.Count);
    public string DownloadsTabText => Loc.F("tab_downloads", DownloadedTracks.Count);
    public string LocalTabText => Loc.F("tab_local", LocalTracks.Count);

    private void RaiseTabTexts()
    {
        OnPropertyChanged(nameof(PlaylistsTabText));
        OnPropertyChanged(nameof(FavoritesTabText));
        OnPropertyChanged(nameof(RecentsTabText));
        OnPropertyChanged(nameof(DownloadsTabText));
        OnPropertyChanged(nameof(LocalTabText));
        OnPropertyChanged(nameof(SelectedPlaylistCountText));
    }
    public bool HasPlaylists => Playlists.Count > 0;
    public bool NoPlaylists => Playlists.Count == 0;
    public bool HasFolders => Folders.Count > 0;
    public bool NoFolders => Folders.Count == 0;
    public bool CanPlayOrShuffle => _tab switch
    {
        0 => SelectedPlaylist != null ? PlaylistTracks.Count > 0 : Playlists.Count > 0,
        1 => Favorites.Count > 0,
        2 => Recents.Count > 0,
        3 => DownloadedTracks.Count > 0,
        _ => LocalTracks.Count > 0
    };
    public bool ShowLibraryActions => _tab != 0;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (Set(ref _isScanning, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public string ScanStatus { get => _scanStatus; private set => Set(ref _scanStatus, value); }

    public void OnActivated()
    {
        RefreshFromLibrary(false);
        SyncDownloadFlags();
        UpdateScanStatus();
    }

    public void OpenTab(int tab) => SelectTab(tab);

    private void SelectTab(int tab)
    {
        _tab = Math.Clamp(tab, 0, 4);
        if (_tab != 0)
        {
            _selectedPlaylist = null;
            PlaylistTracks.Clear();
        }
        RaiseTabProps();
        SyncDownloadFlags();
    }

    private void RaiseTabProps()
    {
        OnPropertyChanged(nameof(IsPlaylistsTab));
        OnPropertyChanged(nameof(IsFavoritesTab));
        OnPropertyChanged(nameof(IsRecentTab));
        OnPropertyChanged(nameof(IsDownloadsTab));
        OnPropertyChanged(nameof(IsLocalTab));
        OnPropertyChanged(nameof(HasSelectedPlaylist));
        OnPropertyChanged(nameof(ShowPlaylistGrid));
        OnPropertyChanged(nameof(ShowPlaylistDetail));
        OnPropertyChanged(nameof(SelectedPlaylistName));
        OnPropertyChanged(nameof(SelectedPlaylistCountText));
        OnPropertyChanged(nameof(SelectedPlaylistArtworkUrl));
        OnPropertyChanged(nameof(SelectedPlaylistCoverVisible));
        OnPropertyChanged(nameof(CanPlayOrShuffle));
        OnPropertyChanged(nameof(ShowLibraryActions));
        OnPropertyChanged(nameof(CanRemoveSelectedPlaylist));
    }

    public void Refresh()
    {
        RefreshFromLibrary(true);

        Folders.Clear();
        foreach (var f in _library.Folders) Folders.Add(f);
        RefreshLocal();
        SyncDownloadFlags();

        OnPropertyChanged(nameof(HasFolders));
        OnPropertyChanged(nameof(NoFolders));
        RaiseTabProps();
        UpdateScanStatus();
    }

    private void RefreshFromLibrary(bool rebuildSelectedPlaylist)
    {
        Replace(Favorites, _library.Favorites.Select(t => t.Clone()));
        Replace(Recents, _library.Recent.Select(t => t.Clone()));
        Replace(DownloadedTracks, _library.Downloads.Select(t => t.Clone()));

        // Listelerim (kaynak bilgisi gösterilmeden; yalnızca ad, kapak ve parça sayısı)
        var selectedId = SelectedPlaylist?.Id;
        Playlists.Clear();
        foreach (var p in _library.Playlists)
        {
            Playlists.Add(new LibraryPlaylistItem
            {
                Id = p.Id,
                Name = p.Name,
                ArtworkUrl = p.ArtworkUrl,
                TrackCount = p.Tracks.Count
            });
        }

        _library.SyncFlags(Favorites);
        _library.SyncFlags(Recents);
        _library.SyncFlags(DownloadedTracks);

        if (selectedId != null)
        {
            var item = Playlists.FirstOrDefault(p => p.Id == selectedId);
            if (item == null)
            {
                _selectedPlaylist = null;
                PlaylistTracks.Clear();
            }
            else
            {
                _selectedPlaylist = item;
                var count = _library.FindPlaylist(selectedId)?.Tracks.Count ?? 0;
                if (rebuildSelectedPlaylist || count != PlaylistTracks.Count)
                    RefreshSelectedPlaylistTracks();
                else
                {
                    _library.SyncFlags(PlaylistTracks);
                    OnPropertyChanged(nameof(SelectedPlaylistCountText));
                    OnPropertyChanged(nameof(CanPlayOrShuffle));
                }
            }
        }

        OnPropertyChanged(nameof(PlaylistsTabText));
        OnPropertyChanged(nameof(FavoritesTabText));
        OnPropertyChanged(nameof(RecentsTabText));
        OnPropertyChanged(nameof(DownloadsTabText));
        OnPropertyChanged(nameof(HasPlaylists));
        OnPropertyChanged(nameof(NoPlaylists));
        RaiseTabProps();
    }

    private void RefreshSelectedPlaylistTracks()
    {
        PlaylistTracks.Clear();
        var playlist = SelectedPlaylist == null ? null : _library.FindPlaylist(SelectedPlaylist.Id);
        if (playlist != null)
        {
            var favorites = new HashSet<string>(_library.Favorites.Select(t => t.Id), StringComparer.Ordinal);
            foreach (var t in playlist.Tracks.Select(t => t.Clone()))
            {
                t.IsCurrent = false;
                t.IsFavorite = favorites.Contains(t.Id);
                PlaylistTracks.Add(t);
            }
            _downloads.SyncFlags(PlaylistTracks);
        }
        OnPropertyChanged(nameof(SelectedPlaylistCountText));
        OnPropertyChanged(nameof(CanPlayOrShuffle));
    }

    private void OpenPlaylist(LibraryPlaylistItem? item)
    {
        if (item == null) return;
        SelectedPlaylist = item;
        RefreshSelectedPlaylistTracks();
    }

    private void ClosePlaylist()
    {
        SelectedPlaylist = null;
        PlaylistTracks.Clear();
        RefreshFromLibrary(false);
    }

    private void RemovePlaylist(LibraryPlaylistItem? item)
    {
        if (item == null) return;
        var owner = Application.Current?.MainWindow;
        var title = Loc.Tr("Listeyi kaldır");
        var result = owner != null
            ? MessageBox.Show(owner, Loc.F("remove_playlist_msg", item.Name), title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(Loc.F("remove_playlist_msg_short", item.Name), title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;
        if (SelectedPlaylist?.Id == item.Id) SelectedPlaylist = null;
        _library.RemovePlaylist(item.Id);
        _notify.Info("Liste kaldırıldı", item.Name);
        Refresh();
    }

    private void RefreshLocal()
    {
        Replace(LocalTracks, _local.ScannedTracks.Select(t => t.Clone()));
        _library.SyncFlags(LocalTracks);
        _downloads.SyncFlags(LocalTracks);
        OnPropertyChanged(nameof(LocalTabText));
        OnPropertyChanged(nameof(CanPlayOrShuffle));
    }

    private void SyncDownloadFlags()
    {
        _downloads.SyncFlags(Favorites);
        _downloads.SyncFlags(Recents);
        _downloads.SyncFlags(DownloadedTracks);
        _downloads.SyncFlags(LocalTracks);
        _downloads.SyncFlags(PlaylistTracks);
    }

    private static void Replace(ObservableCollection<Track> target, IEnumerable<Track> items)
    {
        target.Clear();
        foreach (var t in items) target.Add(t);
    }

    private void OnScanStateChanged()
    {
        IsScanning = _library.IsScanning;
        if (IsScanning) _liveScanMessage = string.Empty;
        UpdateScanStatus();
    }

    private void UpdateScanStatus()
    {
        if (IsScanning)
        {
            ScanStatus = string.IsNullOrEmpty(_liveScanMessage) ? Loc.Tr("Klasörler taranıyor…") : _liveScanMessage;
            return;
        }
        var last = _library.Data.LastScan;
        ScanStatus = _library.Folders.Count == 0
            ? Loc.Tr("Henüz klasör eklenmedi")
            : last.HasValue
                ? $"Son tarama: {last.Value.ToLocalTime():dd.MM.yyyy HH:mm}"
                : Loc.Tr("Henüz taranmadı");
    }

    private async Task AddFolderAsync()
    {
        try
        {
            var dialog = new OpenFolderDialog { Title = Loc.Tr("Müzik klasörü seç"), Multiselect = false };
            if (dialog.ShowDialog() != true) return;
            var folder = dialog.FolderName;
            if (string.IsNullOrWhiteSpace(folder)) return;
            _notify.Info("Klasör ekleniyor", "Parçalar taranıyor…");
            await _library.AddFolderAsync(folder);
            _notify.Success("Tarama tamamlandı", Loc.F("track_count_found_fmt", LocalTracks.Count));
        }
        catch (Exception ex)
        {
            _notify.Error("Klasör eklenemedi", ex.Message);
        }
    }

    private void RemoveFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        _library.RemoveFolder(folder);
        _notify.Info("Klasör kaldırıldı", folder);
    }

    private async Task RescanAsync()
    {
        if (_library.IsScanning) return;
        IsScanning = true;
        var progress = new Progress<string>(m =>
        {
            _liveScanMessage = m;
            if (IsScanning) ScanStatus = m;
        });
        try
        {
            await _library.RescanAsync(progress);
            _notify.Success("Kitaplık güncellendi", Loc.F("track_count_scanned_fmt", LocalTracks.Count));
        }
        catch (Exception ex)
        {
            _notify.Error("Tarama başarısız", ex.Message);
        }
        finally
        {
            IsScanning = _library.IsScanning;
            UpdateScanStatus();
        }
    }

    private List<Track> ActiveList()
    {
        switch (_tab)
        {
            case 0:
                if (SelectedPlaylist != null) return PlaylistTracks.ToList();
                return Playlists.SelectMany(p => _library.FindPlaylist(p.Id)?.Tracks ?? new List<Track>())
                    .Select(t => t.Clone()).ToList();
            case 1: return Favorites.ToList();
            case 2: return Recents.ToList();
            case 3: return DownloadedTracks.ToList();
            default: return LocalTracks.ToList();
        }
    }

    private void PlayAll()
    {
        var list = ActiveList();
        if (list.Count == 0) return;
        if (_tab == 0 && SelectedPlaylist == null)
        {
            // Listelerim: ilk listenin ilk parçasından başlayarak tüm listelerin parçalarını çal.
            var first = _library.Playlists.FirstOrDefault();
            if (first != null && first.Tracks.Count > 0)
            {
                var ordered = _library.Playlists.SelectMany(p => p.Tracks).Where(t => t != null).Select(t => t.Clone()).ToList();
                if (ordered.Count > 0) _ = _player.PlayFromList(ordered, ordered[0]);
            }
            return;
        }
        _ = _player.PlayFromList(list, list[0]);
    }

    private void Shuffle()
    {
        var list = ActiveList();
        if (list.Count == 0) return;
        var start = list[Random.Shared.Next(list.Count)];
        _ = _player.PlayFromList(list, start);
    }

    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }
}
