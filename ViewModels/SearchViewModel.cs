using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows.Input;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

/// <summary>
/// Tek arama alanı: üstteki tür seçicileriyle (Şarkı / Albüm / Sanatçı / Liste) etkin servislerde arar.
/// Şarkı sonuçları tek listede birleştirilir; albüm, sanatçı ve listeler katalog bölümünde kart olarak
/// gösterilir. Sorgu başına sonuçlar önbelleğe alınır, türler arasında geçiş anında olur.
/// </summary>
public class SearchViewModel : ObservableObject, IPageViewModel
{
    /// <summary>Tekilleştirmede tercih sırası (önce çalınabilir/indirilebilir tam parçalar).</summary>
    private static readonly (string Id, int Limit)[] Targets =
    {
        ("ytmusic", 25),
        ("soundcloud", 20),
        ("spotify", 10),
        ("archive", 15),
        ("local", 30)
    };

    private sealed class SongSnapshot
    {
        public List<Track> Results { get; init; } = new();
        public string Summary { get; init; } = string.Empty;
        public string Error { get; init; } = string.Empty;
    }

    private readonly List<IMusicService> _services;
    private readonly LibraryService _library;
    private readonly DownloadManager _downloads;
    private readonly SettingsService _settings;
    private readonly Dictionary<string, SongSnapshot> _songCache = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private int _searchVersion;

    public AlbumsViewModel Catalog { get; }
    public ObservableCollection<Track> Results { get; } = new();

    public SearchViewModel(IEnumerable<IMusicService> services, LibraryService library, DownloadManager downloads,
        SettingsService settings, PlayerViewModel player)
    {
        _services = services.ToList();
        _library = library;
        _downloads = downloads;
        _settings = settings;
        Catalog = new AlbumsViewModel(_services, player, library, downloads, settings);
        Catalog.PropertyChanged += OnCatalogPropertyChanged;

        SearchCommand = new AsyncRelayCommand(RunSearchAsync);
        SuggestCommand = new RelayCommand<string>(s =>
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            Query = s;
            _ = RunSearchAsync();
        });
        ClearCommand = new RelayCommand(Clear);
        SetModeCommand = new RelayCommand<string>(s => SetMode(s ?? "songs"));
    }

    public ICommand SearchCommand { get; }
    public ICommand SuggestCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand SetModeCommand { get; }

    // ---------------------------------------------------------------- tür seçici
    private string _searchMode = "songs";
    public string SearchMode => _searchMode;
    public bool IsSongsMode => _searchMode == "songs";
    public bool IsAlbumsMode => _searchMode == "albums";
    public bool IsArtistsMode => _searchMode == "artists";
    public bool IsPlaylistsMode => _searchMode == "playlists";
    public bool IsCatalogMode => _searchMode != "songs";

    private void RaiseModeProps()
    {
        OnPropertyChanged(nameof(SearchMode));
        OnPropertyChanged(nameof(IsSongsMode));
        OnPropertyChanged(nameof(IsAlbumsMode));
        OnPropertyChanged(nameof(IsArtistsMode));
        OnPropertyChanged(nameof(IsPlaylistsMode));
        OnPropertyChanged(nameof(IsCatalogMode));
        RaiseSummaryProps();
    }

    public void SetMode(string mode)
    {
        var m = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (m is not ("songs" or "albums" or "artists" or "playlists")) m = "songs";
        if (_searchMode == m) return;
        _searchMode = m;
        RaiseModeProps();

        if (string.IsNullOrWhiteSpace(Query))
        {
            if (IsCatalogMode) Catalog.SwitchMode(m);
            else ResetSongState();
            return;
        }

        // Sorgu duruyorsa yeni türde hemen ara (önbellekte varsa anında döner).
        _ = RunSearchAsync();
    }

    private string _query = string.Empty;
    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value ?? string.Empty))
            {
                if (string.IsNullOrWhiteSpace(_query) && (HasSearched || IsSearching || Catalog.HasSearched) && !IsSearching)
                    ResetAll();
                OnPropertyChanged(nameof(CanSearch));
            }
        }
    }

    public bool CanSearch => !string.IsNullOrWhiteSpace(Query);

    // ---------------------------------------------------------------- şarkı arama durumu
    private bool _isSearching;
    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (!Set(ref _isSearching, value)) return;
            NotifyState();
        }
    }

    private bool _hasSearched;
    public bool HasSearched
    {
        get => _hasSearched;
        private set
        {
            if (!Set(ref _hasSearched, value)) return;
            NotifyState();
        }
    }

    private string _resultSummary = string.Empty;
    private string _errorText = string.Empty;

    /// <summary>Özet satırı: şarkı modunda şarkı sayısı, katalog modunda ilgili katalog özeti.</summary>
    public string ResultSummary => IsSongsMode ? _resultSummary : Catalog.ResultSummary;
    public string ErrorText => IsSongsMode ? _errorText : Catalog.ErrorText;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool ShowSummary => IsSongsMode ? (HasSearched && !string.IsNullOrWhiteSpace(_resultSummary)) : Catalog.ShowSummary;

    public bool ShowInitial => IsSongsMode && !HasSearched && !IsSearching;
    public bool ShowLoading => IsSongsMode && IsSearching && Results.Count == 0;
    public bool ShowResults => IsSongsMode && Results.Count > 0;
    public bool ShowEmpty => IsSongsMode && HasSearched && !IsSearching && Results.Count == 0;

    private void RaiseSummaryProps()
    {
        OnPropertyChanged(nameof(ResultSummary));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowSummary));
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(ShowInitial));
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowResults));
        RaiseSummaryProps();
    }

    private void OnCatalogPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsSongsMode)
        {
            // Katalog arka planda değişse bile özet yalnızca katalog modunda görünür; yine de ilgili anları tazele.
            if (e.PropertyName is nameof(AlbumsViewModel.ResultSummary) or nameof(AlbumsViewModel.ErrorText)
                or nameof(AlbumsViewModel.ShowSummary) or nameof(AlbumsViewModel.HasError))
                RaiseSummaryProps();
            return;
        }
        RaiseSummaryProps();
    }

    public void OnActivated() { }

    private void ResetSongState()
    {
        _searchVersion++;
        _cts?.Cancel();
        Results.Clear();
        _isSearching = false;
        _hasSearched = false;
        _errorText = string.Empty;
        _resultSummary = string.Empty;
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(HasSearched));
        NotifyState();
    }

    private void ResetAll()
    {
        ResetSongState();
        Catalog.ResetAll();
        RaiseSummaryProps();
    }

    private void Clear()
    {
        Query = string.Empty;
        ResetAll();
    }

    private async Task RunSearchAsync()
    {
        var q = Query.Trim();
        if (q.Length == 0) return;

        if (IsCatalogMode)
        {
            // Şarkı araması varsa iptal et; katalog araması kendi durumunu yönetir.
            _cts?.Cancel();
            _searchVersion++;
            if (_isSearching)
            {
                _isSearching = false;
                OnPropertyChanged(nameof(IsSearching));
                NotifyState();
            }
            RaiseSummaryProps();
            await Catalog.SearchAsync(q, _searchMode).ConfigureAwait(true);
            RaiseSummaryProps();
            return;
        }

        var cacheKey = q.ToLowerInvariant();
        if (_songCache.TryGetValue(cacheKey, out var cached))
        {
            _cts?.Cancel();
            _searchVersion++;
            ApplySongSnapshot(cached);
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var version = ++_searchVersion;

        var targets = new List<(IMusicService Service, int Limit)>();
        foreach (var (id, limit) in Targets)
        {
            var svc = _services.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (svc == null) continue;
            if (!_settings.IsServiceEnabled(id)) continue;
            if (id == "local" && !svc.IsReady) continue;
            if (id == "spotify" && !svc.IsReady) continue;
            if (id != "spotify" && id != "local" && !svc.IsReady) continue;
            targets.Add((svc, limit));
        }

        HasSearched = true;
        IsSearching = true;
        Results.Clear();
        _errorText = string.Empty;
        _resultSummary = Loc.Tr("Aranıyor…");
        NotifyState();

        if (targets.Count == 0)
        {
            IsSearching = false;
            _errorText = "Aktif kaynak yok.";
            _resultSummary = string.Empty;
            NotifyState();
            return;
        }

        var errors = new List<string>();
        var tasks = targets.Select(async t =>
        {
            try
            {
                var tracks = await t.Service.SearchAsync(q, t.Limit, ct).ConfigureAwait(true);
                return (t.Service.Id, Tracks: tracks);
            }
            catch (OperationCanceledException)
            {
                return (t.Service.Id, Tracks: (IReadOnlyList<Track>)Array.Empty<Track>());
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add($"{t.Service.Name}: {Short(ex.Message)}");
                return (t.Service.Id, Tracks: (IReadOnlyList<Track>)Array.Empty<Track>());
            }
        }).ToList();

        var perSource = await Task.WhenAll(tasks).ConfigureAwait(true);
        if (version != _searchVersion || ct.IsCancellationRequested) return;

        // 1) Tekilleştir: öncelik sırasına göre ilk görülen kayıt kazanır (tam parça > önizleme).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var filtered = new List<List<Track>>();
        foreach (var (_, tracks) in perSource)
        {
            var keep = new List<Track>();
            foreach (var t in tracks)
            {
                if (t == null || string.IsNullOrWhiteSpace(t.Title)) continue;
                var key = DedupeKey(t);
                if (!seen.Add(key)) continue;
                keep.Add(t);
            }
            filtered.Add(keep);
        }

        // 2) Kaynaklar arasında dönüşümlü birleştir (tek liste, kaynak etiketi yok).
        const int maxResults = 80;
        var merged = new List<Track>();
        var maxCount = filtered.Count == 0 ? 0 : filtered.Max(l => l.Count);
        for (var i = 0; i < maxCount && merged.Count < maxResults; i++)
        {
            foreach (var list in filtered)
            {
                if (i >= list.Count) continue;
                merged.Add(list[i]);
                if (merged.Count >= maxResults) break;
            }
        }

        var snapshot = new SongSnapshot
        {
            Results = merged,
            Summary = merged.Count == 0 ? string.Empty : Loc.F("count_songs", merged.Count),
            Error = errors.Count > 0 ? string.Join("  ·  ", errors) : string.Empty
        };
        if (_songCache.Count > 8) _songCache.Clear();
        _songCache[cacheKey] = snapshot;
        ApplySongSnapshot(snapshot);
    }

    private void ApplySongSnapshot(SongSnapshot snapshot)
    {
        Results.Clear();
        foreach (var track in snapshot.Results)
        {
            _library.SyncFlags(new[] { track });
            _downloads.SyncFlags(new[] { track });
            Results.Add(track);
        }
        _resultSummary = snapshot.Summary;
        _errorText = snapshot.Error;
        _isSearching = false;
        _hasSearched = true;
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(HasSearched));
        NotifyState();
    }

    // ---------------------------------------------------------------- tekilleştirme
    private static string DedupeKey(Track t)
    {
        var title = Normalize(LyricsService.CleanTitle(t.Title));
        title = title.Replace("official video", string.Empty, StringComparison.Ordinal)
                     .Replace("official audio", string.Empty, StringComparison.Ordinal)
                     .Replace("lyrics", string.Empty, StringComparison.Ordinal)
                     .Replace("lyric video", string.Empty, StringComparison.Ordinal)
                     .Trim();
        var artist = Normalize(t.Artist);
        // Sanatçı alanı bazen "A, B" ya da "A feat. B" olur; ilk sanatçıyı esas al.
        var primaryArtist = artist.Length > 0 ? artist.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? artist : string.Empty;
        return $"{title}|{primaryArtist}";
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
}
