using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Input;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

/// <summary>
/// Arama sayfasının katalog bölümü: etkin servislerde albüm, sanatçı (müzik grubu) ve çalma listesi arar,
/// detaylarını gösterir; tek tuşla topluca indirmeye izin verir. Sonuçlar sorgu+mod başına önbelleğe alınır,
/// böylece türler arasında geçiş anında olur. Kaynak ayrımı arayüzde hissettirilmez.
/// </summary>
public class AlbumsViewModel : ObservableObject
{
    /// <summary>Birleştirmede tercih sırası.</summary>
    private static readonly string[] ProviderIds = ["ytmusic", "apple", "spotify"];

    private sealed class DetailEntry
    {
        public AlbumInfo? Album { get; set; }
        public ArtistInfo? Artist { get; set; }
        public PlaylistInfo? Playlist { get; set; }
        public List<Track> Tracks { get; set; } = new();
        public List<AlbumInfo> Albums { get; set; } = new();
        public int ArtistTab { get; set; }
    }

    private sealed class SearchSnapshot
    {
        public List<AlbumInfo> Albums { get; init; } = new();
        public List<ArtistInfo> Artists { get; init; } = new();
        public List<PlaylistInfo> Playlists { get; init; } = new();
        public string Summary { get; init; } = string.Empty;
        public string Error { get; init; } = string.Empty;
    }

    private readonly Dictionary<string, IMusicService> _services;
    private readonly PlayerViewModel _player;
    private readonly LibraryService _library;
    private readonly DownloadManager _downloads;
    private readonly SettingsService _settings;
    private readonly Dictionary<string, SearchSnapshot> _cache = new(StringComparer.Ordinal);

    private readonly List<DetailEntry> _stack = new();
    private CancellationTokenSource? _cts;
    private int _searchVersion;
    private int _detailVersion;
    private int _artistTab;

    private string _mode = "albums";
    private bool _isSearching;
    private bool _hasSearched;
    private string _resultSummary = string.Empty;
    private string _errorText = string.Empty;
    private bool _isLoadingDetail;
    private string _detailError = string.Empty;

    public AlbumsViewModel(
        IEnumerable<IMusicService> services,
        PlayerViewModel player,
        LibraryService library,
        DownloadManager downloads,
        SettingsService settings)
    {
        _player = player;
        _library = library;
        _downloads = downloads;
        _settings = settings;
        _services = services
            .Where(s => ProviderIds.Contains(s.Id, StringComparer.OrdinalIgnoreCase))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        OpenAlbumCommand = new AsyncRelayCommand<AlbumInfo>(OpenAlbumAsync);
        OpenArtistCommand = new AsyncRelayCommand<ArtistInfo>(OpenArtistAsync);
        OpenPlaylistCommand = new AsyncRelayCommand<PlaylistInfo>(OpenPlaylistAsync);
        BackCommand = new RelayCommand(Back, () => _stack.Count > 0);
        PlayDetailCommand = new RelayCommand(PlayDetail, () => CanPlayDetail);
        ShuffleDetailCommand = new RelayCommand(ShuffleDetail, () => CanPlayDetail);
        DownloadDetailCommand = new RelayCommand(DownloadDetail, () => CanPlayDetail);
        SelectArtistTabCommand = new RelayCommand<string>(s =>
        {
            if (int.TryParse(s, out var t)) SetArtistTab(t);
        });

        _downloads.Changed += (_, _) => OnUi(() => _downloads.SyncFlags(DetailTracks));
    }

    // ---------------------------------------------------------------- koleksiyonlar
    public ObservableCollection<AlbumInfo> Albums { get; } = new();
    public ObservableCollection<ArtistInfo> Artists { get; } = new();
    public ObservableCollection<PlaylistInfo> Playlists { get; } = new();
    public ObservableCollection<Track> DetailTracks { get; } = new();
    public ObservableCollection<AlbumInfo> DetailAlbums { get; } = new();

    // ---------------------------------------------------------------- komutlar
    public ICommand OpenAlbumCommand { get; }
    public ICommand OpenArtistCommand { get; }
    public ICommand OpenPlaylistCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand PlayDetailCommand { get; }
    public ICommand ShuffleDetailCommand { get; }
    public ICommand DownloadDetailCommand { get; }
    public ICommand SelectArtistTabCommand { get; }

    // ---------------------------------------------------------------- mod
    public bool IsAlbumsMode => _mode == "albums";
    public bool IsArtistsMode => _mode == "artists";
    public bool IsPlaylistsMode => _mode == "playlists";
    public string EmptyText => _mode switch
    {
        "artists" => Loc.T("empty_artists"),
        "playlists" => Loc.T("empty_playlists"),
        _ => Loc.T("empty_albums")
    };

    private static string NormalizeMode(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "artists" => "artists",
        "playlists" => "playlists",
        _ => "albums"
    };

    private void ApplyMode(string mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        OnPropertyChanged(nameof(IsAlbumsMode));
        OnPropertyChanged(nameof(IsArtistsMode));
        OnPropertyChanged(nameof(IsPlaylistsMode));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>Sorgu boşken tür değiştirir; sonuçlar ve detay temizlenir, önbellek korunur.</summary>
    public void SwitchMode(string mode)
    {
        var m = NormalizeMode(mode);
        ApplyMode(m);
        ClearResultsAndDetail();
        IsSearching = false;
        _hasSearched = false;
        OnPropertyChanged(nameof(HasSearched));
        ResultSummary = string.Empty;
        ErrorText = string.Empty;
        RaiseState();
        RaiseDetailProps();
    }

    /// <summary>Arama kutusu temizlendiğinde tüm katalog durumunu sıfırlar.</summary>
    public void ResetAll()
    {
        _searchVersion++;
        _detailVersion++;
        _cts?.Cancel();
        IsSearching = false;
        _hasSearched = false;
        OnPropertyChanged(nameof(HasSearched));
        ClearResultsAndDetail();
        ResultSummary = string.Empty;
        ErrorText = string.Empty;
        RaiseState();
        RaiseDetailProps();
    }

    private void ClearResultsAndDetail()
    {
        Albums.Clear();
        Artists.Clear();
        Playlists.Clear();
        ClearDetail();
    }

    private void ClearDetail()
    {
        _stack.Clear();
        DetailTracks.Clear();
        DetailAlbums.Clear();
        _artistTab = 0;
        IsLoadingDetail = false;
        DetailError = string.Empty;
    }

    public void OnActivated() { }

    // ---------------------------------------------------------------- arama durumu
    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (!Set(ref _isSearching, value)) return;
            RaiseState();
        }
    }

    public bool HasSearched
    {
        get => _hasSearched;
        private set
        {
            if (!Set(ref _hasSearched, value)) return;
            OnPropertyChanged(nameof(ShowSummary));
        }
    }

    public string ResultSummary
    {
        get => _resultSummary;
        private set
        {
            if (!Set(ref _resultSummary, value)) return;
            OnPropertyChanged(nameof(ShowSummary));
        }
    }
    public bool ShowSummary => HasSearched && IsRoot && !string.IsNullOrWhiteSpace(ResultSummary);

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (!Set(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(ShowRootError));
        }
    }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool ShowRootError => IsRoot && HasError;

    // ---------------------------------------------------------------- kök / detay görünürlüğü
    private DetailEntry? Current => _stack.Count > 0 ? _stack[^1] : null;

    public bool IsRoot => _stack.Count == 0;
    public bool ShowRoot => IsRoot;
    public bool ShowInitial => !HasSearched && !IsSearching;
    public bool ShowLoading => IsSearching && Albums.Count == 0 && Artists.Count == 0 && Playlists.Count == 0;
    public bool ShowAlbumResults => IsAlbumsMode && Albums.Count > 0;
    public bool ShowArtistResults => IsArtistsMode && Artists.Count > 0;
    public bool ShowPlaylistResults => IsPlaylistsMode && Playlists.Count > 0;
    public bool ShowResults => ShowAlbumResults || ShowArtistResults || ShowPlaylistResults;
    public bool ShowEmpty => HasSearched && !IsSearching && !ShowResults;

    public bool ShowAlbumDetail => Current?.Album != null;
    public bool ShowArtistDetail => Current?.Artist != null;
    public bool ShowPlaylistDetail => Current?.Playlist != null;
    public bool ShowAlbumTrackList => ShowAlbumDetail && !IsLoadingDetail;
    public bool ShowPlaylistTrackList => ShowPlaylistDetail && !IsLoadingDetail;
    public bool IsArtistTracksTab => _artistTab == 0;
    public bool IsArtistAlbumsTab => _artistTab == 1;
    public bool ShowArtistTracksTab => ShowArtistDetail && !IsLoadingDetail && _artistTab == 0;
    public bool ShowArtistAlbumsTab => ShowArtistDetail && !IsLoadingDetail && _artistTab == 1;

    public bool IsLoadingDetail
    {
        get => _isLoadingDetail;
        private set
        {
            if (!Set(ref _isLoadingDetail, value)) return;
            RaiseState();
        }
    }

    public string DetailError
    {
        get => _detailError;
        private set
        {
            if (!Set(ref _detailError, value)) return;
            OnPropertyChanged(nameof(HasDetailError));
        }
    }
    public bool HasDetailError => !string.IsNullOrWhiteSpace(DetailError);

    // ---------------------------------------------------------------- detay başlığı
    public string DetailTitle => Current?.Album?.Name ?? Current?.Artist?.Name ?? Current?.Playlist?.Name ?? string.Empty;
    public string? DetailArtworkUrl => Current?.Album?.ArtworkUrl ?? Current?.Artist?.ArtworkUrl ?? Current?.Playlist?.ArtworkUrl;
    public string DetailPlaceholderGlyph => Current?.Album != null ? "\uE93C" : Current?.Artist != null ? "\uE77B" : "\uE8FD";

    public string DetailSubtitle
    {
        get
        {
            var cur = Current;
            if (cur == null) return string.Empty;
            if (cur.Album != null)
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(cur.Album.Artist)) parts.Add(cur.Album.Artist.Trim());
                if (!string.IsNullOrWhiteSpace(cur.Album.Year)) parts.Add(cur.Album.Year.Trim());
                var count = cur.Tracks.Count > 0 ? cur.Tracks.Count : cur.Album.TrackCount;
                if (count > 0) parts.Add(Loc.F("track_count_fmt", count));
                return string.Join(" · ", parts);
            }
            if (cur.Playlist != null)
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(cur.Playlist.Owner)) parts.Add(cur.Playlist.Owner.Trim());
                var count = DetailTracks.Count > 0 ? DetailTracks.Count : cur.Playlist.TrackCount;
                if (count > 0) parts.Add(Loc.F("track_count_fmt", count));
                return string.Join(" · ", parts);
            }
            var art = cur.Artist!;
            var sub = string.IsNullOrWhiteSpace(art.Subtitle) ? Loc.Tr("Sanatçı") : art.Subtitle!.Trim();
            if (cur.Albums.Count > 0) sub += " · " + Loc.F("album_count_fmt", cur.Albums.Count);
            return sub;
        }
    }

    public bool CanPlayDetail => DetailTracks.Count > 0;
    public bool HasDetailAlbums => DetailAlbums.Count > 0;
    public bool NoDetailAlbums => DetailAlbums.Count == 0;
    public string ArtistAlbumsTabText => Loc.F("artist_albums_tab_fmt", DetailAlbums.Count);

    // ---------------------------------------------------------------- arama
    /// <summary>Verilen türde (albums / artists / playlists) etkin servislerde arar. Aynı sorgu tekrarında önbellekten anında döner.</summary>
    public async Task SearchAsync(string query, string mode)
    {
        var q = (query ?? string.Empty).Trim();
        var m = NormalizeMode(mode);
        ApplyMode(m);

        if (q.Length == 0)
        {
            ResetAll();
            return;
        }

        var key = m + "|" + q.ToLowerInvariant();
        if (_cache.TryGetValue(key, out var cached))
        {
            _cts?.Cancel();
            _searchVersion++;
            _detailVersion++;
            ClearDetail();
            IsSearching = false;
            _hasSearched = true;
            OnPropertyChanged(nameof(HasSearched));
            ApplySnapshot(cached);
            RaiseDetailProps();
            RaiseState();
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var version = ++_searchVersion;

        var targets = new List<IMusicService>();
        foreach (var id in ProviderIds)
        {
            if (!_services.TryGetValue(id, out var svc)) continue;
            if (!_settings.IsServiceEnabled(id)) continue;
            if (!svc.IsReady) continue;
            targets.Add(svc);
        }

        // Arama başlarken detaydan kök sonuç görünümüne dön.
        _detailVersion++;
        ClearDetail();
        RaiseDetailProps();

        _hasSearched = true;
        OnPropertyChanged(nameof(HasSearched));
        IsSearching = true;
        Albums.Clear();
        Artists.Clear();
        Playlists.Clear();
        ErrorText = string.Empty;
        ResultSummary = Loc.Tr("Aranıyor…");
        RaiseState();

        if (targets.Count == 0)
        {
            IsSearching = false;
            ErrorText = Loc.T("no_active_service_msg");
            ResultSummary = string.Empty;
            RaiseState();
            return;
        }

        var errors = new List<string>();
        var snapshot = new SearchSnapshot();
        if (m == "albums")
        {
            var tasks = targets.Select(async svc =>
            {
                try { return await svc.SearchAlbumsAsync(q, 12, ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { return (IReadOnlyList<AlbumInfo>)Array.Empty<AlbumInfo>(); }
                catch (Exception ex)
                {
                    lock (errors) errors.Add($"{svc.Name}: {Short(ex.Message)}");
                    return (IReadOnlyList<AlbumInfo>)Array.Empty<AlbumInfo>();
                }
            }).ToList();

            var perSource = await Task.WhenAll(tasks).ConfigureAwait(true);
            if (version != _searchVersion || ct.IsCancellationRequested) return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var filtered = new List<List<AlbumInfo>>();
            foreach (var items in perSource)
            {
                var keep = new List<AlbumInfo>();
                foreach (var a in items)
                {
                    if (a == null || string.IsNullOrWhiteSpace(a.Name)) continue;
                    if (!seen.Add(AlbumKey(a))) continue;
                    keep.Add(a);
                }
                filtered.Add(keep);
            }
            snapshot = BuildSnapshot(null, null, filtered, errors, 36, "albüm");
        }
        else if (m == "artists")
        {
            var tasks = targets.Select(async svc =>
            {
                try { return await svc.SearchArtistsAsync(q, 12, ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { return (IReadOnlyList<ArtistInfo>)Array.Empty<ArtistInfo>(); }
                catch (Exception ex)
                {
                    lock (errors) errors.Add($"{svc.Name}: {Short(ex.Message)}");
                    return (IReadOnlyList<ArtistInfo>)Array.Empty<ArtistInfo>();
                }
            }).ToList();

            var perSource = await Task.WhenAll(tasks).ConfigureAwait(true);
            if (version != _searchVersion || ct.IsCancellationRequested) return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var filtered = new List<List<ArtistInfo>>();
            foreach (var items in perSource)
            {
                var keep = new List<ArtistInfo>();
                foreach (var a in items)
                {
                    if (a == null || string.IsNullOrWhiteSpace(a.Name)) continue;
                    if (!seen.Add(Normalize(a.Name))) continue;
                    keep.Add(a);
                }
                filtered.Add(keep);
            }
            snapshot = BuildSnapshot(null, filtered, null, errors, 30, "sanatçı");
        }
        else
        {
            var tasks = targets.Select(async svc =>
            {
                try { return await svc.SearchPlaylistsAsync(q, ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { return (IReadOnlyList<PlaylistInfo>)Array.Empty<PlaylistInfo>(); }
                catch (Exception ex)
                {
                    lock (errors) errors.Add($"{svc.Name}: {Short(ex.Message)}");
                    return (IReadOnlyList<PlaylistInfo>)Array.Empty<PlaylistInfo>();
                }
            }).ToList();

            var perSource = await Task.WhenAll(tasks).ConfigureAwait(true);
            if (version != _searchVersion || ct.IsCancellationRequested) return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var filtered = new List<List<PlaylistInfo>>();
            foreach (var items in perSource)
            {
                var keep = new List<PlaylistInfo>();
                foreach (var p in items)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Id)) continue;
                    if (!seen.Add(Normalize(p.Name) + "|" + Normalize(p.Owner))) continue;
                    keep.Add(p);
                }
                filtered.Add(keep);
            }
            snapshot = BuildSnapshot(filtered, null, null, errors, 30, "liste");
        }

        if (version != _searchVersion || ct.IsCancellationRequested) return;
        if (_cache.Count > 40) _cache.Clear();
        _cache[key] = snapshot;
        ApplySnapshot(snapshot);
        IsSearching = false;
        RaiseState();
    }

    private static SearchSnapshot BuildSnapshot(
        List<List<PlaylistInfo>>? playlistLists,
        List<List<ArtistInfo>>? artistLists,
        List<List<AlbumInfo>>? albumLists,
        List<string> errors,
        int max,
        string noun)
    {
        var snapshot = new SearchSnapshot { Error = errors.Count > 0 ? string.Join("  ·  ", errors) : string.Empty };
        if (albumLists != null)
        {
            InterleaveCore(albumLists, snapshot.Albums, max);
            if (snapshot.Albums.Count > 0) snapshot = new SearchSnapshot { Albums = snapshot.Albums, Error = snapshot.Error, Summary = Loc.F("count_albums", snapshot.Albums.Count) };
        }
        else if (artistLists != null)
        {
            InterleaveCore(artistLists, snapshot.Artists, max);
            if (snapshot.Artists.Count > 0) snapshot = new SearchSnapshot { Artists = snapshot.Artists, Error = snapshot.Error, Summary = Loc.F("count_artists", snapshot.Artists.Count) };
        }
        else if (playlistLists != null)
        {
            InterleaveCore(playlistLists, snapshot.Playlists, max);
            if (snapshot.Playlists.Count > 0) snapshot = new SearchSnapshot { Playlists = snapshot.Playlists, Error = snapshot.Error, Summary = Loc.F("count_playlists", snapshot.Playlists.Count) };
        }
        return snapshot;
    }

    private void ApplySnapshot(SearchSnapshot snapshot)
    {
        Albums.Clear();
        Artists.Clear();
        Playlists.Clear();
        foreach (var a in snapshot.Albums) Albums.Add(a);
        foreach (var a in snapshot.Artists) Artists.Add(a);
        foreach (var p in snapshot.Playlists) Playlists.Add(p);
        ResultSummary = snapshot.Summary;
        ErrorText = snapshot.Error;
    }

    private static void InterleaveCore<T>(List<List<T>> lists, List<T> target, int max)
    {
        var maxCount = lists.Count == 0 ? 0 : lists.Max(l => l.Count);
        for (var i = 0; i < maxCount && target.Count < max; i++)
        {
            foreach (var list in lists)
            {
                if (i >= list.Count) continue;
                target.Add(list[i]);
                if (target.Count >= max) break;
            }
        }
    }

    // ---------------------------------------------------------------- albüm detayı
    private async Task OpenAlbumAsync(AlbumInfo? album)
    {
        if (album == null) return;

        var entry = new DetailEntry { Album = album };
        _stack.Add(entry);
        var ver = ++_detailVersion;
        DetailTracks.Clear();
        DetailAlbums.Clear();
        _artistTab = 0;
        DetailError = string.Empty;
        RaiseDetailProps();
        IsLoadingDetail = true;

        var svc = GetService(album.SourceId);
        if (svc == null)
        {
            IsLoadingDetail = false;
            DetailError = Loc.Tr("Bu albümün kaynağı etkin değil. Ayarlar > Servisler'den servisi aç.");
            RaiseDetailProps();
            return;
        }

        var errors = new List<string>();
        AlbumInfo? detail;
        IReadOnlyList<Track>? loaded;
        try
        {
            var detailTask = SafeAsync(async () => (AlbumInfo?)(await svc.GetAlbumAsync(album.Id).ConfigureAwait(true)), errors);
            var tracksTask = SafeAsync(async () => (IReadOnlyList<Track>?)(await svc.GetAlbumTracksAsync(album.Id).ConfigureAwait(true)), errors);
            await Task.WhenAll(detailTask, tracksTask).ConfigureAwait(true);
            detail = await detailTask.ConfigureAwait(true);
            loaded = await tracksTask.ConfigureAwait(true);
        }
        catch (OperationCanceledException) { return; }

        if (ver != _detailVersion) return;

        var merged = MergeAlbum(album, detail);
        var tracks = new List<Track>();
        if (loaded != null)
        {
            foreach (var t in loaded)
            {
                if (t == null || string.IsNullOrWhiteSpace(t.Title)) continue;
                if (string.IsNullOrWhiteSpace(t.Album)) t.Album = merged.Name;
                if (string.IsNullOrWhiteSpace(t.Artist)) t.Artist = merged.Artist;
                tracks.Add(t);
            }
        }
        if (tracks.Count > 0) merged.TrackCount = tracks.Count;
        entry.Album = merged;

        DetailTracks.Clear();
        foreach (var t in tracks)
        {
            _library.SyncFlags(new[] { t });
            _downloads.SyncFlags(new[] { t });
            DetailTracks.Add(t);
        }
        entry.Tracks = DetailTracks.ToList();

        DetailError = tracks.Count == 0
            ? (errors.Count > 0 ? Short(errors[0]) : Loc.Tr("Albüm parçaları alınamadı. Lütfen tekrar dene."))
            : string.Empty;
        IsLoadingDetail = false;
        RaiseState();
        RaiseDetailProps();
    }

    // ---------------------------------------------------------------- sanatçı detayı
    private async Task OpenArtistAsync(ArtistInfo? artist)
    {
        if (artist == null) return;

        var entry = new DetailEntry { Artist = artist, ArtistTab = 0 };
        _stack.Add(entry);
        var ver = ++_detailVersion;
        DetailTracks.Clear();
        DetailAlbums.Clear();
        _artistTab = 0;
        DetailError = string.Empty;
        RaiseDetailProps();
        IsLoadingDetail = true;

        var svc = GetService(artist.SourceId);
        if (svc == null)
        {
            IsLoadingDetail = false;
            DetailError = Loc.Tr("Bu sanatçının kaynağı etkin değil. Ayarlar > Servisler'den servisi aç.");
            RaiseDetailProps();
            return;
        }

        var errors = new List<string>();
        ArtistInfo? detail;
        IReadOnlyList<Track>? top;
        IReadOnlyList<AlbumInfo>? albums;
        try
        {
            var detailTask = SafeAsync(async () => (ArtistInfo?)(await svc.GetArtistAsync(artist.Id).ConfigureAwait(true)), errors);
            var topTask = SafeAsync(async () => (IReadOnlyList<Track>?)(await svc.GetArtistTopTracksAsync(artist.Id, 10).ConfigureAwait(true)), errors);
            var albumsTask = SafeAsync(async () => (IReadOnlyList<AlbumInfo>?)(await svc.GetArtistAlbumsAsync(artist.Id, 12).ConfigureAwait(true)), errors);
            await Task.WhenAll(detailTask, topTask, albumsTask).ConfigureAwait(true);
            detail = await detailTask.ConfigureAwait(true);
            top = await topTask.ConfigureAwait(true);
            albums = await albumsTask.ConfigureAwait(true);
        }
        catch (OperationCanceledException) { return; }

        if (ver != _detailVersion) return;

        entry.Artist = MergeArtist(artist, detail);
        DetailTracks.Clear();
        if (top != null)
        {
            foreach (var t in top)
            {
                if (t == null || string.IsNullOrWhiteSpace(t.Title)) continue;
                _library.SyncFlags(new[] { t });
                _downloads.SyncFlags(new[] { t });
                DetailTracks.Add(t);
            }
        }
        entry.Tracks = DetailTracks.ToList();

        DetailAlbums.Clear();
        if (albums != null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in albums)
            {
                if (a == null || string.IsNullOrWhiteSpace(a.Name)) continue;
                if (string.IsNullOrWhiteSpace(a.Artist)) a.Artist = entry.Artist.Name;
                if (!seen.Add(AlbumKey(a))) continue;
                DetailAlbums.Add(a);
            }
        }
        entry.Albums = DetailAlbums.ToList();

        DetailError = DetailTracks.Count == 0 && DetailAlbums.Count == 0
            ? (errors.Count > 0 ? Short(errors[0]) : Loc.Tr("Sanatçı bilgileri alınamadı. Lütfen tekrar dene."))
            : string.Empty;
        IsLoadingDetail = false;
        RaiseState();
        RaiseDetailProps();
    }

    // ---------------------------------------------------------------- liste detayı
    private async Task OpenPlaylistAsync(PlaylistInfo? playlist)
    {
        if (playlist == null) return;

        var entry = new DetailEntry { Playlist = playlist };
        _stack.Add(entry);
        var ver = ++_detailVersion;
        DetailTracks.Clear();
        DetailAlbums.Clear();
        _artistTab = 0;
        DetailError = string.Empty;
        RaiseDetailProps();
        IsLoadingDetail = true;

        var svc = GetService(playlist.SourceId);
        if (svc == null)
        {
            IsLoadingDetail = false;
            DetailError = Loc.Tr("Bu listenin kaynağı etkin değil. Ayarlar > Servisler'den servisi aç.");
            RaiseDetailProps();
            return;
        }

        var errors = new List<string>();
        PlaylistInfo? detail;
        IReadOnlyList<Track>? loaded;
        try
        {
            var detailTask = SafeAsync(async () => (PlaylistInfo?)(await svc.GetPlaylistAsync(playlist.Id).ConfigureAwait(true)), errors);
            var tracksTask = SafeAsync(async () => (IReadOnlyList<Track>?)(await svc.GetPlaylistTracksAsync(playlist.Id).ConfigureAwait(true)), errors);
            await Task.WhenAll(detailTask, tracksTask).ConfigureAwait(true);
            detail = await detailTask.ConfigureAwait(true);
            loaded = await tracksTask.ConfigureAwait(true);
        }
        catch (OperationCanceledException) { return; }

        if (ver != _detailVersion) return;

        var merged = MergePlaylist(playlist, detail);
        var tracks = new List<Track>();
        if (loaded != null)
        {
            foreach (var t in loaded)
            {
                if (t == null || string.IsNullOrWhiteSpace(t.Title)) continue;
                tracks.Add(t);
            }
        }
        if (tracks.Count > 0) merged.TrackCount = tracks.Count;
        entry.Playlist = merged;

        DetailTracks.Clear();
        foreach (var t in tracks)
        {
            _library.SyncFlags(new[] { t });
            _downloads.SyncFlags(new[] { t });
            DetailTracks.Add(t);
        }
        entry.Tracks = DetailTracks.ToList();

        DetailError = tracks.Count == 0
            ? (errors.Count > 0 ? Short(errors[0]) : Loc.Tr("Liste parçaları alınamadı. Lütfen tekrar dene."))
            : string.Empty;
        IsLoadingDetail = false;
        RaiseState();
        RaiseDetailProps();
    }

    private void Back()
    {
        if (_stack.Count == 0) return;
        _detailVersion++;
        _stack.RemoveAt(_stack.Count - 1);
        IsLoadingDetail = false;
        DetailError = string.Empty;
        ApplyCurrentEntry();
        RaiseState();
        RaiseDetailProps();
    }

    private void ApplyCurrentEntry()
    {
        DetailTracks.Clear();
        DetailAlbums.Clear();
        var cur = Current;
        if (cur == null)
        {
            _artistTab = 0;
            return;
        }
        foreach (var t in cur.Tracks) DetailTracks.Add(t);
        foreach (var a in cur.Albums) DetailAlbums.Add(a);
        _artistTab = cur.ArtistTab;
        _downloads.SyncFlags(DetailTracks);
    }

    private void SetArtistTab(int tab)
    {
        tab = Math.Clamp(tab, 0, 1);
        if (_artistTab == tab) return;
        _artistTab = tab;
        var cur = Current;
        if (cur != null && cur.Artist != null) cur.ArtistTab = tab;
        RaiseState();
    }

    // ---------------------------------------------------------------- oynatma / indirme
    private void PlayDetail()
    {
        var list = DetailTracks.ToList();
        if (list.Count == 0) return;
        _ = _player.PlayFromList(list, list[0]);
    }

    private void ShuffleDetail()
    {
        var list = DetailTracks.ToList();
        if (list.Count == 0) return;
        _ = _player.PlayFromList(list, list[Random.Shared.Next(list.Count)]);
    }

    private void DownloadDetail()
    {
        if (DetailTracks.Count == 0) return;
        _downloads.EnqueueMany(DetailTracks.ToList());
        _downloads.SyncFlags(DetailTracks);
    }

    // ---------------------------------------------------------------- yardımcılar
    private IMusicService? GetService(string sourceId)
        => _services.TryGetValue(sourceId ?? string.Empty, out var svc) ? svc : null;

    private static Task<T?> SafeAsync<T>(Func<Task<T?>> action, List<string> errors) where T : class
    {
        return Run();
        async Task<T?> Run()
        {
            try { return await action().ConfigureAwait(true); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lock (errors) errors.Add(ex.Message);
                return null;
            }
        }
    }

    private static AlbumInfo MergeAlbum(AlbumInfo baseInfo, AlbumInfo? detail)
    {
        if (detail == null)
        {
            return new AlbumInfo
            {
                Id = baseInfo.Id,
                SourceId = baseInfo.SourceId,
                Name = baseInfo.Name,
                Artist = baseInfo.Artist,
                ArtworkUrl = baseInfo.ArtworkUrl,
                Year = baseInfo.Year,
                TrackCount = baseInfo.TrackCount,
                SourceUrl = baseInfo.SourceUrl,
                Extra = baseInfo.Extra
            };
        }
        return new AlbumInfo
        {
            Id = Pick(detail.Id, baseInfo.Id),
            SourceId = baseInfo.SourceId,
            Name = Pick(detail.Name, baseInfo.Name),
            Artist = Pick(detail.Artist, baseInfo.Artist),
            ArtworkUrl = Pick(detail.ArtworkUrl, baseInfo.ArtworkUrl),
            Year = Pick(detail.Year, baseInfo.Year),
            TrackCount = detail.TrackCount > 0 ? detail.TrackCount : baseInfo.TrackCount,
            SourceUrl = Pick(detail.SourceUrl, baseInfo.SourceUrl),
            Extra = Pick(detail.Extra, baseInfo.Extra)
        };
    }

    private static ArtistInfo MergeArtist(ArtistInfo baseInfo, ArtistInfo? detail)
    {
        if (detail == null)
        {
            return new ArtistInfo
            {
                Id = baseInfo.Id,
                SourceId = baseInfo.SourceId,
                Name = baseInfo.Name,
                ArtworkUrl = baseInfo.ArtworkUrl,
                Subtitle = baseInfo.Subtitle,
                SourceUrl = baseInfo.SourceUrl,
                Extra = baseInfo.Extra
            };
        }
        return new ArtistInfo
        {
            Id = Pick(detail.Id, baseInfo.Id),
            SourceId = baseInfo.SourceId,
            Name = Pick(detail.Name, baseInfo.Name),
            ArtworkUrl = Pick(detail.ArtworkUrl, baseInfo.ArtworkUrl),
            Subtitle = Pick(detail.Subtitle, baseInfo.Subtitle),
            SourceUrl = Pick(detail.SourceUrl, baseInfo.SourceUrl),
            Extra = Pick(detail.Extra, baseInfo.Extra)
        };
    }

    private static PlaylistInfo MergePlaylist(PlaylistInfo baseInfo, PlaylistInfo? detail)
    {
        if (detail == null)
        {
            return new PlaylistInfo
            {
                Id = baseInfo.Id,
                SourceId = baseInfo.SourceId,
                Name = baseInfo.Name,
                Description = baseInfo.Description,
                Owner = baseInfo.Owner,
                ArtworkUrl = baseInfo.ArtworkUrl,
                TrackCount = baseInfo.TrackCount,
                SourceUrl = baseInfo.SourceUrl,
                Extra = baseInfo.Extra
            };
        }
        return new PlaylistInfo
        {
            Id = Pick(detail.Id, baseInfo.Id),
            SourceId = baseInfo.SourceId,
            Name = Pick(detail.Name, baseInfo.Name),
            Description = Pick(detail.Description, baseInfo.Description),
            Owner = Pick(detail.Owner, baseInfo.Owner),
            ArtworkUrl = Pick(detail.ArtworkUrl, baseInfo.ArtworkUrl),
            TrackCount = detail.TrackCount > 0 ? detail.TrackCount : baseInfo.TrackCount,
            SourceUrl = Pick(detail.SourceUrl, baseInfo.SourceUrl),
            Extra = Pick(detail.Extra, baseInfo.Extra)
        };
    }

    private static string Pick(string? preferred, string? fallback)
        => !string.IsNullOrWhiteSpace(preferred) ? preferred! : (fallback ?? string.Empty);

    private static string AlbumKey(AlbumInfo a) => $"{Normalize(a.Name)}|{PrimaryArtist(a.Artist)}";

    private static string PrimaryArtist(string? artist)
    {
        var s = (artist ?? string.Empty).ToLowerInvariant();
        foreach (var sep in new[] { ",", "&", " feat", " ft.", " ft ", " with " })
        {
            var idx = s.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0) { s = s[..idx]; break; }
        }
        return Normalize(s);
    }

    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text.ToLowerInvariant();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            var mapped = ch switch
            {
                'ı' or 'İ' or 'i' => 'i',
                'ş' => 's',
                'ğ' => 'g',
                'ü' => 'u',
                'ö' => 'o',
                'ç' => 'c',
                'â' or 'ä' or 'á' or 'à' => 'a',
                'é' or 'è' or 'ê' or 'ë' => 'e',
                _ => ch
            };
            if (char.IsLetterOrDigit(mapped)) sb.Append(mapped);
            else if (char.IsWhiteSpace(mapped)) sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Short(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg)) return "hata";
        msg = msg.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return msg.Length > 90 ? msg[..90] + "…" : msg;
    }

    // ---------------------------------------------------------------- özellik bildirimleri
    private void RaiseState()
    {
        OnPropertyChanged(nameof(IsRoot));
        OnPropertyChanged(nameof(ShowRoot));
        OnPropertyChanged(nameof(ShowInitial));
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowAlbumResults));
        OnPropertyChanged(nameof(ShowArtistResults));
        OnPropertyChanged(nameof(ShowPlaylistResults));
        OnPropertyChanged(nameof(ShowResults));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowSummary));
        OnPropertyChanged(nameof(ShowRootError));
        OnPropertyChanged(nameof(ShowAlbumDetail));
        OnPropertyChanged(nameof(ShowArtistDetail));
        OnPropertyChanged(nameof(ShowPlaylistDetail));
        OnPropertyChanged(nameof(ShowAlbumTrackList));
        OnPropertyChanged(nameof(ShowPlaylistTrackList));
        OnPropertyChanged(nameof(IsArtistTracksTab));
        OnPropertyChanged(nameof(IsArtistAlbumsTab));
        OnPropertyChanged(nameof(ShowArtistTracksTab));
        OnPropertyChanged(nameof(ShowArtistAlbumsTab));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseDetailProps()
    {
        OnPropertyChanged(nameof(DetailTitle));
        OnPropertyChanged(nameof(DetailSubtitle));
        OnPropertyChanged(nameof(DetailArtworkUrl));
        OnPropertyChanged(nameof(DetailPlaceholderGlyph));
        OnPropertyChanged(nameof(CanPlayDetail));
        OnPropertyChanged(nameof(HasDetailAlbums));
        OnPropertyChanged(nameof(NoDetailAlbums));
        OnPropertyChanged(nameof(ArtistAlbumsTabText));
        RaiseState();
    }

    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }
}
