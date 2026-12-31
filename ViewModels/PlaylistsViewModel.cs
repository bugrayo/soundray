using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

public class PlaylistProviderVm : ObservableObject
{
    private bool _isSelected;
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Glyph { get; init; } = string.Empty;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public class PlaylistItemVm : ObservableObject
{
    private PlaylistInfo _info;
    private bool _isSelected;

    public PlaylistItemVm(PlaylistInfo info) => _info = info;

    public PlaylistInfo Info
    {
        get => _info;
        set
        {
            _info = value;
            Refresh();
        }
    }

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public bool IsPasted { get; init; }

    /// <summary>Servise geri gönderilecek anahtar (Spotify'da uri, YT Music'te browseId, Apple'da kimlik).</summary>
    public string Key => !string.IsNullOrWhiteSpace(_info.Extra)
        ? _info.Extra!
        : !string.IsNullOrWhiteSpace(_info.Id) ? _info.Id : _info.SourceUrl ?? string.Empty;

    public string SelectionKey => $"{_info.SourceId}:{Key}";
    public string Name => _info.Name;
    public string? ArtworkUrl => string.IsNullOrWhiteSpace(_info.ArtworkUrl) ? null : _info.ArtworkUrl;
    public string Glyph => "\uE8FD";

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_info.Owner)) parts.Add(_info.Owner.Trim());
            if (_info.TrackCount > 0) parts.Add(Loc.F("track_count_fmt", _info.TrackCount));
            if (IsPasted) parts.Add(Loc.Tr("bağlantı"));
            return parts.Count > 0 ? string.Join(" · ", parts) : Loc.Tr("Çalma listesi");
        }
    }

    public string Tooltip => string.IsNullOrWhiteSpace(_info.Description) ? Subtitle : $"{Subtitle}\n{_info.Description}";

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(ArtworkUrl));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Tooltip));
    }
}

public class PlaylistSectionVm : ObservableObject
{
    public PlaylistSectionVm(string title) => Title = title;

    public string Title { get; }
    public ObservableCollection<PlaylistItemVm> Items { get; } = new();
}

/// <summary>
/// "Listeler" sayfası: YouTube Music, Apple Music ve Spotify için grafikler, aramalar,
/// hesaplardaki listeler, yapıştırılan bağlantılar ve (Spotify'da) liste düzenleme.
/// </summary>
public class PlaylistsViewModel : ObservableObject, IPageViewModel
{
    private static readonly string[] ProviderIds = ["ytmusic", "apple", "spotify"];

    private readonly IMusicService[] _allServices;
    private readonly Dictionary<string, IMusicService> _services;
    private readonly PlayerViewModel _player;
    private readonly NotificationService _notify;
    private readonly SettingsService _settings;
    private readonly SpotifyService? _spotify;
    private readonly LibraryService _library;
    private readonly DownloadManager _downloads;

    private string _providerId = "ytmusic";
    private bool _sectionsLoaded;
    private string _spotifySignature = string.Empty;
    private int _sectionsVersion;
    private int _searchVersion;
    private int _playlistVersion;

    private List<PlaylistSectionVm> _serviceSections = new();
    private List<PlaylistItemVm> _pastedItems = new();
    private List<PlaylistItemVm> _searchItems = new();
    private bool _searchActive;

    private PlaylistItemVm? _selectedPlaylist;
    private bool _isLoadingSections;
    private bool _isSearchingPlaylists;
    private bool _isLoadingPlaylist;
    private string _sectionError = string.Empty;
    private string _playlistError = string.Empty;
    private string _playlistQuery = string.Empty;
    private string _linkText = string.Empty;
    private string _newPlaylistName = string.Empty;
    private bool _isRenaming;
    private string _renameText = string.Empty;
    private bool _isConnecting;
    private bool _isAddPanelOpen;
    private string _trackQuery = string.Empty;
    private bool _isSearchingTracks;

    public PlaylistsViewModel(
        IEnumerable<IMusicService> services,
        PlayerViewModel player,
        NotificationService notify,
        SettingsService settings,
        SpotifyService? spotify,
        LibraryService library,
        DownloadManager downloads)
    {
        _player = player;
        _notify = notify;
        _settings = settings;
        _spotify = spotify;
        _library = library;
        _downloads = downloads;
        _allServices = services.ToArray();
        _services = _allServices.Where(s => ProviderIds.Contains(s.Id, StringComparer.OrdinalIgnoreCase))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        _providerId = EnabledProviderIds().FirstOrDefault() ?? "ytmusic";
        RebuildProviders();

        _downloads.Changed += (_, _) => OnUi(() => _downloads.SyncFlags(SelectedTracks));
        _settings.ServiceEnabledChanged += (id, enabled) => OnUi(() => { _ = OnServiceToggledAsync(id); });

        SelectProviderCommand = new AsyncRelayCommand<string>(id => SwitchProviderAsync(id ?? string.Empty));
        ReloadCommand = new AsyncRelayCommand(LoadSectionsAsync);
        SearchPlaylistsCommand = new AsyncRelayCommand(SearchPlaylistsAsync);
        ClearPlaylistSearchCommand = new AsyncRelayCommand(() =>
        {
            PlaylistQuery = string.Empty;
            _searchActive = false;
            _searchItems.Clear();
            RebuildSections();
            RaiseSectionProps();
            return Task.CompletedTask;
        });
        AddLinkCommand = new AsyncRelayCommand(AddLinkAsync);
        SelectPlaylistCommand = new AsyncRelayCommand<PlaylistItemVm>(SelectPlaylistAsync);
        CreatePlaylistCommand = new AsyncRelayCommand(CreatePlaylistAsync);
        RenameCommand = new RelayCommand(BeginRename);
        SaveRenameCommand = new AsyncRelayCommand(SaveRenameAsync);
        CancelRenameCommand = new RelayCommand(() => { IsRenaming = false; RenameText = string.Empty; });
        DeletePlaylistCommand = new AsyncRelayCommand(DeletePlaylistAsync);
        ConnectSpotifyCommand = new AsyncRelayCommand(ConnectSpotifyAsync, () => !IsConnecting);
        OpenInSourceCommand = new RelayCommand(OpenInSource);
        PlaySelectedCommand = new RelayCommand(PlaySelected, () => CanPlaySelected);
        ShuffleSelectedCommand = new RelayCommand(ShuffleSelected, () => CanPlaySelected);
        SearchTracksCommand = new AsyncRelayCommand(SearchTracksAsync);
        CloseAddPanelCommand = new RelayCommand(() => IsAddPanelOpen = false);
        AddTrackCommand = new AsyncRelayCommand<Track>(AddTrackAsync);
        RemoveTrackCommand = new AsyncRelayCommand<Track>(RemoveTrackAsync);
        AddToLibraryCommand = new RelayCommand(AddSelectedToLibrary, () => HasSelection && SelectedTracks.Count > 0 && !IsSelectedInLibrary);
        BulkDownloadCommand = new RelayCommand(BulkDownloadSelected, () => SelectedTracks.Count > 0);
    }

    // ---------------------------------------------------------------- koleksiyonlar
    public ObservableCollection<PlaylistProviderVm> Providers { get; } = new();
    public ObservableCollection<PlaylistSectionVm> Sections { get; } = new();
    public ObservableCollection<Track> SelectedTracks { get; } = new();
    public ObservableCollection<Track> AddResults { get; } = new();

    // ---------------------------------------------------------------- komutlar
    public ICommand SelectProviderCommand { get; }
    public ICommand ReloadCommand { get; }
    public ICommand SearchPlaylistsCommand { get; }
    public ICommand ClearPlaylistSearchCommand { get; }
    public ICommand AddLinkCommand { get; }
    public ICommand SelectPlaylistCommand { get; }
    public ICommand CreatePlaylistCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand SaveRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }
    public ICommand DeletePlaylistCommand { get; }
    public ICommand ConnectSpotifyCommand { get; }
    public ICommand OpenInSourceCommand { get; }
    public ICommand PlaySelectedCommand { get; }
    public ICommand ShuffleSelectedCommand { get; }
    public ICommand SearchTracksCommand { get; }
    public ICommand CloseAddPanelCommand { get; }
    public ICommand AddTrackCommand { get; }
    public ICommand RemoveTrackCommand { get; }
    public ICommand AddToLibraryCommand { get; }
    public ICommand BulkDownloadCommand { get; }

    // ---------------------------------------------------------------- toplu indirme
    private void BulkDownloadSelected()
    {
        if (SelectedTracks.Count == 0) return;
        _downloads.EnqueueMany(SelectedTracks.ToList());
    }

    // ---------------------------------------------------------------- kitaplığa ekleme
    private string? SelectedOriginKey => SelectedPlaylist == null ? null : $"{_providerId}:{SelectedPlaylist.Key}";

    public bool IsSelectedInLibrary => _library.FindPlaylistByOrigin(SelectedOriginKey) != null;
    public string AddToLibraryText => Loc.Tr(IsSelectedInLibrary ? "Kitaplığımda" : "Kitaplığıma Ekle");

    private void AddSelectedToLibrary()
    {
        var item = SelectedPlaylist;
        if (item == null || SelectedTracks.Count == 0) return;
        var originKey = SelectedOriginKey;
        var playlist = _library.AddPlaylist(SelectedName, item.ArtworkUrl, SelectedTracks, originKey);
        _notify.Success("Kitaplığına eklendi", Loc.F("playlist_added_to_library", playlist.Name));
        OnPropertyChanged(nameof(IsSelectedInLibrary));
        OnPropertyChanged(nameof(AddToLibraryText));
        CommandManager.InvalidateRequerySuggested();
    }

    private List<string> EnabledProviderIds()
        => ProviderIds.Where(id => _services.ContainsKey(id) && _settings.IsServiceEnabled(id)).ToList();

    /// <summary>Açık servislerden sağlayıcı sekmelerini yeniden kurar; seçili sağlayıcı değiştiyse true döner.</summary>
    private bool RebuildProviders()
    {
        var enabled = EnabledProviderIds();
        var old = _providerId;
        if (!enabled.Contains(_providerId, StringComparer.OrdinalIgnoreCase))
            _providerId = enabled.FirstOrDefault() ?? string.Empty;
        Providers.Clear();
        foreach (var id in enabled)
        {
            if (!_services.TryGetValue(id, out var svc)) continue;
            Providers.Add(new PlaylistProviderVm
            {
                Id = id,
                Name = svc.Name,
                Glyph = svc.Glyph,
                IsSelected = string.Equals(id, _providerId, StringComparison.OrdinalIgnoreCase)
            });
        }
        return !string.Equals(old, _providerId, StringComparison.OrdinalIgnoreCase);
    }

    private async Task OnServiceToggledAsync(string toggledId)
    {
        var oldProvider = _providerId;
        RebuildProviders();
        _sectionsLoaded = false;
        _sectionsVersion++;
        _searchVersion++;
        IsSearchingPlaylists = false;
        PlaylistQuery = string.Empty;
        _searchActive = false;
        _searchItems.Clear();
        SectionError = string.Empty;

        if (string.IsNullOrEmpty(_providerId))
        {
            _serviceSections = new();
            _pastedItems = new();
            ClearSelection(raise: false);
            IsLoadingSections = false;
            RebuildSections();
            RaiseProviderProps();
            return;
        }

        if (!string.Equals(oldProvider, _providerId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toggledId, _providerId, StringComparison.OrdinalIgnoreCase))
        {
            await SwitchProviderAsync(_providerId);
        }
        else
        {
            RaiseProviderProps();
        }
    }

    private static void OnUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    // ---------------------------------------------------------------- sağlayıcı durumu
    public bool IsYtMusic => _providerId == "ytmusic";
    public bool IsApple => _providerId == "apple";
    public bool IsSpotify => _providerId == "spotify";

    public string ProviderHint => string.Empty;

    public bool IsLoadingSections
    {
        get => _isLoadingSections;
        private set
        {
            if (Set(ref _isLoadingSections, value)) RaiseSectionProps();
        }
    }

    public bool IsSearchingPlaylists
    {
        get => _isSearchingPlaylists;
        private set => Set(ref _isSearchingPlaylists, value);
    }

    public string SectionError
    {
        get => _sectionError;
        private set
        {
            if (Set(ref _sectionError, value)) RaiseSectionProps();
        }
    }

    public bool HasSectionError => !string.IsNullOrWhiteSpace(SectionError);
    public bool HasSections => Sections.Count > 0;

    public bool ShowSpotifySignIn => _providerId == "spotify" && _spotify != null && !_spotify.IsLoggedIn;
    public bool ShowSpotifyReconnect => _providerId == "spotify" && _spotify?.NeedsReconnectForLibrary == true;
    public bool ShowCreatePlaylist => _providerId == "spotify" && _spotify?.IsLoggedIn == true && !_spotify.NeedsReconnectForLibrary;
    public bool ShowNoSections => !IsLoadingSections && !HasSections && !ShowSpotifySignIn && !ShowSpotifyReconnect && !HasSectionError && !_searchActive;

    public string NoSectionsText => Loc.Tr(string.IsNullOrEmpty(_providerId)
        ? "Etkin servis yok. Ayarlar > Servisler'den bir servis aç."
        : "Liste bulunamadı. Yukarıdan arayabilir ya da bir liste bağlantısı yapıştırabilirsin.");

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (Set(ref _isConnecting, value))
            {
                OnPropertyChanged(nameof(ConnectButtonText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string ConnectButtonText => Loc.Tr(IsConnecting
        ? "Tarayıcıda giriş bekleniyor…"
        : ShowSpotifyReconnect ? "Yeniden Bağlan" : "Spotify ile Bağlan");

    // ---------------------------------------------------------------- sol panel formları
    public string PlaylistQuery
    {
        get => _playlistQuery;
        set
        {
            if (Set(ref _playlistQuery, value ?? string.Empty)) OnPropertyChanged(nameof(HasPlaylistQuery));
        }
    }

    public bool HasPlaylistQuery => !string.IsNullOrWhiteSpace(PlaylistQuery);

    public string LinkText
    {
        get => _linkText;
        set => Set(ref _linkText, value ?? string.Empty);
    }

    public string NewPlaylistName
    {
        get => _newPlaylistName;
        set => Set(ref _newPlaylistName, value ?? string.Empty);
    }

    // ---------------------------------------------------------------- seçili liste
    public PlaylistItemVm? SelectedPlaylist
    {
        get => _selectedPlaylist;
        private set => Set(ref _selectedPlaylist, value);
    }

    public bool HasSelection => SelectedPlaylist != null;
    public bool ShowEmptyState => !HasSelection && !ShowSpotifySignIn && !ShowSpotifyReconnect;
    public bool ShowPlaylistContent => HasSelection && !ShowSpotifySignIn && !ShowSpotifyReconnect;
    public bool HasProvider => !string.IsNullOrEmpty(_providerId);

    public string SelectedName => SelectedPlaylist?.Info.Name ?? string.Empty;
    public string SelectedDescription => SelectedPlaylist?.Info.Description ?? string.Empty;
    public bool HasDescription => false;
    public string? SelectedArtworkUrl => SelectedPlaylist?.ArtworkUrl;

    public string SelectedSubtitle
    {
        get
        {
            if (SelectedPlaylist == null) return string.Empty;
            var info = SelectedPlaylist.Info;
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(info.Owner) && !info.Owner.Contains("Apple Music", StringComparison.OrdinalIgnoreCase) &&
                !info.Owner.Contains("Spotify", StringComparison.OrdinalIgnoreCase) && !info.Owner.Contains("YouTube", StringComparison.OrdinalIgnoreCase))
                parts.Add(info.Owner.Trim());
            var count = SelectedTracks.Count > 0 ? SelectedTracks.Count : info.TrackCount;
            if (count > 0) parts.Add(Loc.F("track_count_fmt", count));
            return string.Join(" · ", parts);
        }
    }

    public bool CanEditSelected => HasSelection && SelectedPlaylist!.Info.IsEditable && _providerId == "spotify";
    public bool CanAddTrack => CanEditSelected && !string.Equals(SelectedPlaylist!.Key, SpotifyService.LikedPlaylistId, StringComparison.OrdinalIgnoreCase);
    public bool CanOpenSource => !string.IsNullOrWhiteSpace(SelectedPlaylist?.Info.SourceUrl);
    public bool CanPlaySelected => SelectedTracks.Count > 0;
    public bool HasSourceUrl => CanOpenSource;

    public bool IsLoadingPlaylist
    {
        get => _isLoadingPlaylist;
        private set
        {
            if (Set(ref _isLoadingPlaylist, value)) RaiseSelectionProps();
        }
    }

    public string PlaylistError
    {
        get => _playlistError;
        private set
        {
            if (Set(ref _playlistError, value)) OnPropertyChanged(nameof(HasPlaylistError));
        }
    }

    public bool HasPlaylistError => !string.IsNullOrWhiteSpace(PlaylistError);

    public string TracksEmptyText => Loc.Tr(CanEditSelected
        ? "Bu listede henüz parça yok. Yukarıdan şarkı arayıp ekleyebilirsin."
        : "Bu listede parça bulunamadı.");

    public string TracksEmptyGlyph => "\uE8FD";
    public string RemoveLabel => Loc.Tr("Listeden çıkar");

    /// <summary>TrackList'e bağlanır; yalnızca düzenlenebilir Spotify listelerinde "listeden çıkar" eylemi sunar.</summary>
    public ICommand? ActiveRemoveCommand => CanEditSelected ? RemoveTrackCommand : null;

    // ---------------------------------------------------------------- yeniden adlandırma
    public bool IsRenaming
    {
        get => _isRenaming;
        private set
        {
            if (Set(ref _isRenaming, value)) OnPropertyChanged(nameof(ShowNameText));
        }
    }

    public bool ShowNameText => !IsRenaming;

    public string RenameText
    {
        get => _renameText;
        set => Set(ref _renameText, value ?? string.Empty);
    }

    // ---------------------------------------------------------------- şarkı ekleme (Spotify)
    public string TrackQuery
    {
        get => _trackQuery;
        set => Set(ref _trackQuery, value ?? string.Empty);
    }

    public bool IsSearchingTracks
    {
        get => _isSearchingTracks;
        private set => Set(ref _isSearchingTracks, value);
    }

    public bool IsAddPanelOpen
    {
        get => _isAddPanelOpen;
        set
        {
            if (Set(ref _isAddPanelOpen, value)) OnPropertyChanged(nameof(ShowAddPanel));
        }
    }

    public bool ShowAddPanel => IsAddPanelOpen && AddResults.Count > 0;
    public bool HasAddResults => AddResults.Count > 0;

    // ---------------------------------------------------------------- sayfa yaşam döngüsü
    public void OnActivated()
    {
        RaiseProviderProps();
        var signature = $"{_spotify?.IsLoggedIn}|{_spotify?.HasLibraryScope}|{_settings.Settings.AppleMediaUserToken}|{_settings.Settings.YtMusicCookiesPath}";
        if (!_sectionsLoaded || signature != _spotifySignature)
        {
            _ = LoadSectionsAsync();
        }
    }

    private IMusicService? GetService(string providerId)
        => _services.TryGetValue(providerId, out var svc) ? svc : null;

    private string ProviderName(string id)
    {
        foreach (var p in Providers)
        {
            if (p.Id == id) return p.Name;
        }
        return id;
    }

    // ---------------------------------------------------------------- sağlayıcı değiştirme
    private async Task SwitchProviderAsync(string id)
    {
        if (!_services.ContainsKey(id) || !ProviderIds.Contains(id) || !_settings.IsServiceEnabled(id)) return;
        if (id == _providerId && _sectionsLoaded) return;

        _providerId = id;
        foreach (var p in Providers) p.IsSelected = p.Id == id;

        _sectionsVersion++;
        _searchVersion++;
        IsSearchingPlaylists = false;
        _sectionsLoaded = false;
        PlaylistQuery = string.Empty;
        _searchActive = false;
        _searchItems.Clear();
        LinkText = string.Empty;
        SectionError = string.Empty;
        _serviceSections = new List<PlaylistSectionVm>();
        _pastedItems = new List<PlaylistItemVm>();
        ClearSelection(raise: false);
        RaiseProviderProps();
        await LoadSectionsAsync();
    }

    // ---------------------------------------------------------------- bölümleri yükleme
    private async Task LoadSectionsAsync()
    {
        var provider = _providerId;
        var ver = ++_sectionsVersion;
        _sectionsLoaded = true;
        _spotifySignature = $"{_spotify?.IsLoggedIn}|{_spotify?.HasLibraryScope}|{_settings.Settings.AppleMediaUserToken}|{_settings.Settings.YtMusicCookiesPath}";
        IsLoadingSections = true;
        SectionError = string.Empty;
        OnPropertyChanged(nameof(ShowNoSections));

        var svc = GetService(provider);
        var loadedSections = new List<PlaylistSection>();

        var canQueryService = svc != null && _settings.IsServiceEnabled(provider) && (provider != "spotify"
            || (_spotify?.IsLoggedIn == true && !_spotify.NeedsReconnectForLibrary));

        if (canQueryService)
        {
            try
            {
                loadedSections = (await svc!.GetPlaylistSectionsAsync().ConfigureAwait(true)).ToList();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                if (ver == _sectionsVersion) SectionError = ex.Message;
            }
        }

        if (ver != _sectionsVersion) return;

        // Yapıştırılan bağlantılar (ayarlarda saklanır)
        var saved = _settings.Settings.SavedPlaylists
            .Where(p => string.Equals(p.SourceId, provider, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var pasted = new List<PlaylistItemVm>();
        if (saved.Count > 0 && svc != null)
        {
            var results = await Task.WhenAll(saved.Select(async s =>
            {
                var info = FromSaved(s);
                try
                {
                    var detail = await svc.GetPlaylistAsync(RestoreKey(s)).ConfigureAwait(true);
                    if (detail != null)
                    {
                        detail.Category = "pasted";
                        if (string.IsNullOrWhiteSpace(detail.SourceUrl)) detail.SourceUrl = s.Url;
                        info = detail;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* önbellekteki bilgiyle göster */ }
                return new PlaylistItemVm(info) { IsPasted = true };
            })).ConfigureAwait(true);
            pasted.AddRange(results);
        }
        else if (saved.Count > 0)
        {
            pasted.AddRange(saved.Select(s => new PlaylistItemVm(FromSaved(s)) { IsPasted = true }));
        }

        if (ver != _sectionsVersion) return;

        var sectionVms = new List<PlaylistSectionVm>();
        foreach (var sec in loadedSections)
        {
            var vm = new PlaylistSectionVm(sec.Title);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in sec.Items)
            {
                var item = new PlaylistItemVm(p);
                if (seen.Add(item.SelectionKey)) vm.Items.Add(item);
            }
            if (vm.Items.Count > 0) sectionVms.Add(vm);
        }

        if (ver != _sectionsVersion) return;
        _serviceSections = sectionVms;
        _pastedItems = pasted;
        IsLoadingSections = false;
        RebuildSections();
        RaiseProviderProps();
    }

    private static string RestoreKey(SavedPlaylistLink s)
    {
        if (!string.IsNullOrWhiteSpace(s.Extra)) return s.Extra!;
        if (!string.IsNullOrWhiteSpace(s.Id)) return s.Id;
        return s.Url;
    }

    private static PlaylistInfo FromSaved(SavedPlaylistLink s) => new()
    {
        Id = s.Id,
        SourceId = s.SourceId,
        Name = s.Name,
        Description = s.Description,
        Owner = s.Owner,
        ArtworkUrl = s.ArtworkUrl,
        TrackCount = s.TrackCount,
        SourceUrl = s.Url,
        Extra = s.Extra,
        IsEditable = false,
        Category = "pasted"
    };

    private void RebuildSections()
    {
        var selectedKey = SelectedPlaylist?.SelectionKey;

        Sections.Clear();
        if (_searchActive)
        {
            var searchSec = new PlaylistSectionVm(string.IsNullOrWhiteSpace(PlaylistQuery) ? Loc.Tr("Liste arama sonuçları") : Loc.F("search_results_for_fmt", PlaylistQuery.Trim()));
            foreach (var it in _searchItems) searchSec.Items.Add(it);
            Sections.Add(searchSec);
        }
        if (_pastedItems.Count > 0)
        {
            var pastedSec = new PlaylistSectionVm(Loc.Tr("Bağlantıdan eklenenler"));
            foreach (var it in _pastedItems) pastedSec.Items.Add(it);
            Sections.Add(pastedSec);
        }
        foreach (var sec in _serviceSections) Sections.Add(sec);

        PlaylistItemVm? found = null;
        foreach (var sec in Sections)
        {
            foreach (var it in sec.Items)
            {
                it.IsSelected = selectedKey != null && it.SelectionKey == selectedKey;
                if (it.IsSelected) found = it;
            }
        }

        if (selectedKey != null)
        {
            if (found != null) SelectedPlaylist = found;
            else ClearSelection(raise: false);
        }

        RaiseSectionProps();
        RaiseSelectionProps();
    }

    private PlaylistItemVm? FindByKey(string selectionKey)
    {
        foreach (var sec in Sections)
        {
            foreach (var it in sec.Items)
            {
                if (it.SelectionKey == selectionKey) return it;
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- liste arama / bağlantı
    private async Task SearchPlaylistsAsync()
    {
        var q = (PlaylistQuery ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            _searchActive = false;
            _searchItems.Clear();
            RebuildSections();
            RaiseSectionProps();
            return;
        }

        var provider = _providerId;
        var ver = ++_searchVersion;
        var svc = GetService(provider);
        if (svc == null) return;

        IsSearchingPlaylists = true;
        try
        {
            var res = await svc.SearchPlaylistsAsync(q).ConfigureAwait(true);
            if (ver != _searchVersion || provider != _providerId) return;
            _searchActive = true;
            _searchItems = res.Select(p => new PlaylistItemVm(p)).ToList();
            if (_searchItems.Count == 0)
            {
                _notify.Info("Liste bulunamadı", Loc.F("playlists_found_for_fmt", q, ProviderName(provider)));
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            if (ver == _searchVersion)
            {
                _searchActive = true;
                _searchItems.Clear();
                _notify.Warning("Liste aranamadı", ex.Message);
            }
        }
        finally
        {
            if (ver == _searchVersion) IsSearchingPlaylists = false;
        }

        if (ver != _searchVersion || provider != _providerId) return;
        RebuildSections();
        RaiseSectionProps();
        RaiseSelectionProps();
    }

    private static string? DetectSourceFromLink(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        var lower = s.ToLowerInvariant();
        if (lower.StartsWith("spotify:playlist:", StringComparison.Ordinal)
            || lower.Contains("spotify.com/", StringComparison.Ordinal)
            || lower.Contains("spotify.link/", StringComparison.Ordinal))
            return "spotify";
        if (lower.Contains("music.apple.com/", StringComparison.Ordinal)
            || (lower.Contains("apple.com/", StringComparison.Ordinal) && lower.Contains("/playlist/", StringComparison.Ordinal)))
            return "apple";
        if (lower.Contains("music.youtube.com/", StringComparison.Ordinal)
            || lower.Contains("youtube.com/playlist", StringComparison.Ordinal)
            || lower.Contains("youtu.be/playlist", StringComparison.Ordinal))
            return "ytmusic";
        return null;
    }

    private async Task AddLinkAsync()
    {
        var raw = (LinkText ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            _notify.Info("Bağlantı gerekli", "Spotify, YouTube Music veya Apple Music çalma listesi bağlantısını kutuya yapıştır.");
            return;
        }

        var source = DetectSourceFromLink(raw);
        if (source == null)
        {
            _notify.Warning("Bağlantı tanınamadı",
                "Spotify (open.spotify.com/playlist/…), YouTube Music (music.youtube.com/playlist?list=…) veya Apple Music (music.apple.com/…/playlist/…) bağlantısı yapıştır.");
            return;
        }

        var svc = GetService(source);
        if (svc == null)
        {
            _notify.Warning("Kaynak bulunamadı", Loc.F("provider_not_loaded_fmt", ProviderName(source)));
            return;
        }
        if (source == "spotify" && _spotify?.NeedsReconnectForLibrary == true)
        {
            _notify.Warning("Spotify yeniden bağlanmalı", "Listeleri açmak için Servisler ekranından Spotify hesabını yeni izinlerle yeniden bağla.");
            return;
        }

        if (source != _providerId) await SwitchProviderAsync(source).ConfigureAwait(true);
        else if (!_sectionsLoaded) await LoadSectionsAsync().ConfigureAwait(true);

        if (source != _providerId) return;

        try
        {
            var info = await svc.GetPlaylistAsync(raw).ConfigureAwait(true);
            if (info == null)
            {
                _notify.Warning("Liste bulunamadı", "Bağlantıdaki çalma listesi açılamadı. Bağlantının herkese açık bir listeye ait olduğundan emin ol.");
                return;
            }

            info.Category = "pasted";
            if (string.IsNullOrWhiteSpace(info.SourceUrl)) info.SourceUrl = raw;
            info.SourceId = source;

            // Zaten yüklenmiş bölümlerde varsa çoğaltmadan seç.
            var existing = FindByKey($"{source}:{ItemKeyFor(info)}");
            if (existing != null && !existing.IsPasted)
            {
                LinkText = string.Empty;
                await SelectPlaylistAsync(existing).ConfigureAwait(true);
                return;
            }

            var saved = _settings.Settings.SavedPlaylists.FirstOrDefault(p =>
                string.Equals(p.SourceId, source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(RestoreKey(p), ItemKeyFor(info), StringComparison.OrdinalIgnoreCase));

            if (saved == null && !string.IsNullOrWhiteSpace(raw))
            {
                saved = _settings.Settings.SavedPlaylists.FirstOrDefault(p =>
                    string.Equals(p.SourceId, source, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(p.Url, raw, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.Id, info.Id, StringComparison.OrdinalIgnoreCase)));
            }

            var vm = _pastedItems.FirstOrDefault(p => string.Equals(p.Key, ItemKeyFor(info), StringComparison.OrdinalIgnoreCase));
            if (vm != null)
            {
                vm.Info = info;
            }
            else
            {
                vm = new PlaylistItemVm(info) { IsPasted = true };
                _pastedItems.Add(vm);
            }

            if (saved == null)
            {
                _settings.Settings.SavedPlaylists.Add(new SavedPlaylistLink
                {
                    SourceId = source,
                    Url = raw,
                    Id = info.Id,
                    Name = info.Name,
                    Owner = info.Owner,
                    Description = info.Description,
                    ArtworkUrl = info.ArtworkUrl,
                    Extra = info.Extra,
                    TrackCount = info.TrackCount
                });
            }
            else
            {
                saved.Url = raw;
                saved.Id = info.Id;
                saved.Name = info.Name;
                saved.Owner = info.Owner;
                saved.Description = info.Description;
                saved.ArtworkUrl = info.ArtworkUrl;
                saved.Extra = info.Extra;
                saved.TrackCount = info.TrackCount;
            }
            _settings.Save();

            LinkText = string.Empty;
            RebuildSections();
            RaiseSectionProps();
            var added = _pastedItems.FirstOrDefault(p => string.Equals(p.Key, ItemKeyFor(info), StringComparison.OrdinalIgnoreCase)) ?? vm;
            _notify.Success("Liste eklendi", info.Name);
            await SelectPlaylistAsync(added).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Error("Liste eklenemedi", ex.Message);
        }
    }

    private static string ItemKeyFor(PlaylistInfo info)
        => !string.IsNullOrWhiteSpace(info.Extra) ? info.Extra! : info.Id;

    // ---------------------------------------------------------------- liste seçme / parçalar
    private async Task SelectPlaylistAsync(PlaylistItemVm? item)
    {
        if (item == null) return;

        if (SelectedPlaylist != null && !ReferenceEquals(SelectedPlaylist, item)) SelectedPlaylist.IsSelected = false;
        SelectedPlaylist = item;
        item.IsSelected = true;

        IsRenaming = false;
        RenameText = string.Empty;
        ResetTrackSearch();
        IsAddPanelOpen = false;
        PlaylistError = string.Empty;

        var ver = ++_playlistVersion;
        var provider = _providerId;
        var svc = GetService(provider);
        SelectedTracks.Clear();
        IsLoadingPlaylist = true;
        RaiseSelectionProps();

        if (svc == null)
        {
            IsLoadingPlaylist = false;
            RaiseSelectionProps();
            return;
        }

        var key = item.Key;
        string? error = null;
        var tracksLoaded = false;

        try
        {
            PlaylistInfo? detail = null;
            try
            {
                detail = await svc.GetPlaylistAsync(key).ConfigureAwait(true);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { error = ex.Message; }

            if (ver != _playlistVersion) return;

            if (detail != null)
            {
                var old = item.Info;
                item.Info = new PlaylistInfo
                {
                    Id = string.IsNullOrWhiteSpace(old.Id) ? detail.Id : old.Id,
                    SourceId = old.SourceId,
                    Name = string.IsNullOrWhiteSpace(detail.Name) ? old.Name : detail.Name,
                    Description = string.IsNullOrWhiteSpace(detail.Description) ? old.Description : detail.Description,
                    Owner = string.IsNullOrWhiteSpace(detail.Owner) ? old.Owner : detail.Owner,
                    ArtworkUrl = string.IsNullOrWhiteSpace(detail.ArtworkUrl) ? old.ArtworkUrl : detail.ArtworkUrl,
                    TrackCount = detail.TrackCount > 0 ? detail.TrackCount : old.TrackCount,
                    SourceUrl = string.IsNullOrWhiteSpace(old.SourceUrl) ? detail.SourceUrl : old.SourceUrl,
                    Extra = old.Extra ?? detail.Extra,
                    IsEditable = detail.IsEditable,
                    IsChart = old.IsChart,
                    Category = old.Category
                };
            }

            try
            {
                var tracks = await svc.GetPlaylistTracksAsync(key).ConfigureAwait(true);
                if (ver != _playlistVersion) return;
                foreach (var t in tracks)
                {
                    _library.SyncFlags(new[] { t });
                    _downloads.SyncFlags(new[] { t });
                    SelectedTracks.Add(t);
                }
                item.Info.TrackCount = tracks.Count;
                tracksLoaded = true;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { error = ex.Message; }

            item.Refresh();
            PlaylistError = tracksLoaded ? string.Empty : error ?? string.Empty;
        }
        finally
        {
            if (ver == _playlistVersion)
            {
                IsLoadingPlaylist = false;
                RaiseSelectionProps();
            }
        }
    }

    private async Task RefreshSelectedTracksAsync()
    {
        var item = SelectedPlaylist;
        var svc = GetService(_providerId);
        if (item == null || svc == null) return;
        var ver = _playlistVersion;
        try
        {
            var tracks = await svc.GetPlaylistTracksAsync(item.Key).ConfigureAwait(true);
            if (ver != _playlistVersion || !ReferenceEquals(SelectedPlaylist, item)) return;
            SelectedTracks.Clear();
            foreach (var t in tracks)
            {
                _library.SyncFlags(new[] { t });
                _downloads.SyncFlags(new[] { t });
                SelectedTracks.Add(t);
            }
            item.Info.TrackCount = tracks.Count;
            item.Refresh();
            PlaylistError = string.Empty;
        }
        catch (OperationCanceledException) { }
        catch { /* iyimser liste korunur */ }
        finally
        {
            if (ver == _playlistVersion && ReferenceEquals(SelectedPlaylist, item)) RaiseSelectionProps();
        }
    }

    private void ClearSelection(bool raise = true)
    {
        _playlistVersion++;
        if (SelectedPlaylist != null) SelectedPlaylist.IsSelected = false;
        SelectedPlaylist = null;
        SelectedTracks.Clear();
        IsLoadingPlaylist = false;
        IsRenaming = false;
        RenameText = string.Empty;
        PlaylistError = string.Empty;
        ResetTrackSearch();
        IsAddPanelOpen = false;
        if (raise) RaiseSelectionProps();
    }

    // ---------------------------------------------------------------- oynatma / kaynak
    private void PlaySelected()
    {
        var list = SelectedTracks.ToList();
        if (list.Count == 0) return;
        _ = _player.PlayFromList(list, list[0]);
    }

    private void ShuffleSelected()
    {
        var list = SelectedTracks.ToList();
        if (list.Count == 0) return;
        var start = list[Random.Shared.Next(list.Count)];
        _ = _player.PlayFromList(list, start);
    }

    private void OpenInSource()
    {
        var url = SelectedPlaylist?.Info.SourceUrl;
        if (!string.IsNullOrWhiteSpace(url)) MusicServiceBase.OpenUrl(url!);
    }

    // ---------------------------------------------------------------- Spotify: oluştur / adlandır / sil
    private async Task CreatePlaylistAsync()
    {
        var svc = GetService("spotify");
        var name = (NewPlaylistName ?? string.Empty).Trim();
        if (svc == null) return;
        if (name.Length == 0)
        {
            _notify.Info("Liste adı gerekli", "Yeni çalma listesi için bir ad yaz.");
            return;
        }

        try
        {
            var info = await svc.CreatePlaylistAsync(name).ConfigureAwait(true);
            if (info == null)
            {
                _notify.Warning("Liste oluşturulamadı", "Spotify yeni liste döndürmedi.");
                return;
            }
            info.SourceId = "spotify";
            NewPlaylistName = string.Empty;
            _notify.Success("Çalma listesi oluşturuldu", name);
            await LoadSectionsAsync().ConfigureAwait(true);
            var existing = FindByKey($"{info.SourceId}:{ItemKeyFor(info)}");
            if (existing != null) await SelectPlaylistAsync(existing).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Error("Liste oluşturulamadı", ex.Message);
        }
    }

    private void BeginRename()
    {
        if (!CanEditSelected || SelectedPlaylist == null) return;
        RenameText = SelectedPlaylist.Info.Name;
        IsRenaming = true;
    }

    private async Task SaveRenameAsync()
    {
        var item = SelectedPlaylist;
        var svc = GetService("spotify");
        if (item == null || svc == null || !CanEditSelected) { IsRenaming = false; return; }

        var name = (RenameText ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            _notify.Warning("Liste adı gerekli", "Çalma listesine bir ad yaz.");
            return;
        }
        if (string.Equals(name, item.Info.Name, StringComparison.Ordinal))
        {
            IsRenaming = false;
            return;
        }

        try
        {
            var ok = await svc.RenamePlaylistAsync(item.Key, name).ConfigureAwait(true);
            if (!ok)
            {
                _notify.Warning("Liste yeniden adlandırılamadı", "Spotify isteği reddetti.");
                return;
            }
            item.Info.Name = name;
            item.Refresh();
            IsRenaming = false;
            RenameText = string.Empty;
            _notify.Success("Liste yeniden adlandırıldı", name);
            RaiseSelectionProps();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Error("Liste yeniden adlandırılamadı", ex.Message);
        }
    }

    private async Task DeletePlaylistAsync()
    {
        var item = SelectedPlaylist;
        var svc = GetService("spotify");
        if (item == null || svc == null || !CanEditSelected) return;

        var owner = Application.Current?.MainWindow;
        var delTitle = Loc.Tr("Listeyi sil");
        var delMsg = Loc.F("delete_spotify_playlist_msg", item.Info.Name);
        var answer = owner != null
            ? MessageBox.Show(owner, delMsg, delTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(delMsg, delTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        var name = item.Info.Name;
        var key = item.Key;
        try
        {
            var ok = await svc.DeletePlaylistAsync(key).ConfigureAwait(true);
            if (!ok)
            {
                _notify.Warning("Liste silinemedi", "Spotify isteği reddetti.");
                return;
            }

            ClearSelection();
            foreach (var sec in _serviceSections)
            {
                for (var i = sec.Items.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(sec.Items[i], item)) sec.Items.RemoveAt(i);
                }
            }
            _serviceSections.RemoveAll(s => s.Items.Count == 0);
            _pastedItems.RemoveAll(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            var removed = _settings.Settings.SavedPlaylists.RemoveAll(p =>
                string.Equals(p.SourceId, "spotify", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(RestoreKey(p), key, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Id, item.Info.Id, StringComparison.OrdinalIgnoreCase)));
            if (removed > 0) _settings.Save();

            RebuildSections();
            RaiseSectionProps();
            _notify.Success("Çalma listesi silindi", name);
            await LoadSectionsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Error("Liste silinemedi", ex.Message);
        }
    }

    // ---------------------------------------------------------------- Spotify bağlantısı
    private async Task ConnectSpotifyAsync()
    {
        if (_spotify == null || IsConnecting) return;
        IsConnecting = true;
        try
        {
            var ok = await _spotify.ConnectInteractiveAsync().ConfigureAwait(true);
            if (ok)
            {
                _notify.Success("Spotify bağlandı", "Hesabın SoundRay'e bağlandı; listelerin yükleniyor.");
                await LoadSectionsAsync().ConfigureAwait(true);
            }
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
            IsConnecting = false;
            RaiseProviderProps();
        }
    }

    // ---------------------------------------------------------------- şarkı ekleme / çıkarma
    private void ResetTrackSearch()
    {
        TrackQuery = string.Empty;
        AddResults.Clear();
        IsSearchingTracks = false;
        IsAddPanelOpen = false;
        OnPropertyChanged(nameof(ShowAddPanel));
        OnPropertyChanged(nameof(HasAddResults));
    }

    private async Task SearchTracksAsync()
    {
        var q = (TrackQuery ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            AddResults.Clear();
            IsAddPanelOpen = false;
            OnPropertyChanged(nameof(ShowAddPanel));
            OnPropertyChanged(nameof(HasAddResults));
            return;
        }

        var svc = GetService("spotify");
        if (svc == null || !CanAddTrack) return;

        IsSearchingTracks = true;
        try
        {
            var res = await svc.SearchAsync(q, 12).ConfigureAwait(true);
            if (!CanAddTrack) return;
            AddResults.Clear();
            foreach (var t in res.Take(12)) AddResults.Add(t);
            IsAddPanelOpen = true;
            OnPropertyChanged(nameof(ShowAddPanel));
            OnPropertyChanged(nameof(HasAddResults));
            if (AddResults.Count == 0)
            {
                _notify.Info("Şarkı bulunamadı", Loc.F("spotify_song_no_result_fmt", q));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Warning("Şarkı aranamadı", ex.Message);
        }
        finally
        {
            IsSearchingTracks = false;
        }
    }

    private async Task AddTrackAsync(Track? track)
    {
        var item = SelectedPlaylist;
        var svc = GetService("spotify");
        if (track == null || item == null || svc == null || !CanAddTrack) return;

        try
        {
            var ok = await svc.AddTrackToPlaylistAsync(item.Key, track).ConfigureAwait(true);
            if (!ok)
            {
                _notify.Warning("Şarkı eklenemedi", "Spotify isteği reddetti.");
                return;
            }
            _notify.Success(Loc.T("added_to_playlist"), $"{track.DisplayArtist} — {track.Title}");
            if (ReferenceEquals(SelectedPlaylist, item))
            {
                if (SelectedTracks.All(t => !string.Equals(t.Id, track.Id, StringComparison.Ordinal)))
                {
                    SelectedTracks.Add(track);
                    item.Info.TrackCount = SelectedTracks.Count;
                    item.Refresh();
                }
                RaiseSelectionProps();
                await RefreshSelectedTracksAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Error("Şarkı eklenemedi", ex.Message);
        }
    }

    private async Task RemoveTrackAsync(Track? track)
    {
        var item = SelectedPlaylist;
        var svc = GetService("spotify");
        if (track == null || item == null || svc == null || !CanEditSelected) return;

        var uri = !string.IsNullOrWhiteSpace(track.Extra) ? track.Extra! : track.Id;
        try
        {
            var ok = await svc.RemoveTrackFromPlaylistAsync(item.Key, uri).ConfigureAwait(true);
            if (!ok)
            {
                _notify.Warning("Şarkı çıkarılamadı", "Spotify isteği reddetti.");
                return;
            }
            if (ReferenceEquals(SelectedPlaylist, item))
            {
                SelectedTracks.Remove(track);
                item.Info.TrackCount = SelectedTracks.Count;
                item.Refresh();
                RaiseSelectionProps();
                _notify.Info("Listeden çıkarıldı", $"{track.DisplayArtist} — {track.Title}");
                await RefreshSelectedTracksAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notify.Error("Şarkı çıkarılamadı", ex.Message);
        }
    }

    // ---------------------------------------------------------------- özellik bildirimleri
    private void RaiseSectionProps()
    {
        OnPropertyChanged(nameof(HasSections));
        OnPropertyChanged(nameof(ShowNoSections));
        OnPropertyChanged(nameof(NoSectionsText));
        OnPropertyChanged(nameof(HasSectionError));
    }

    private void RaiseProviderProps()
    {
        OnPropertyChanged(nameof(IsYtMusic));
        OnPropertyChanged(nameof(IsApple));
        OnPropertyChanged(nameof(IsSpotify));
        OnPropertyChanged(nameof(ProviderHint));
        OnPropertyChanged(nameof(ShowSpotifySignIn));
        OnPropertyChanged(nameof(ShowSpotifyReconnect));
        OnPropertyChanged(nameof(ShowCreatePlaylist));
        OnPropertyChanged(nameof(ShowNoSections));
        OnPropertyChanged(nameof(NoSectionsText));
        OnPropertyChanged(nameof(ConnectButtonText));
        RaiseSelectionProps();
    }

    private void RaiseSelectionProps()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowPlaylistContent));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedDescription));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(SelectedArtworkUrl));
        OnPropertyChanged(nameof(SelectedSubtitle));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(ActiveRemoveCommand));
        OnPropertyChanged(nameof(CanAddTrack));
        OnPropertyChanged(nameof(CanOpenSource));
        OnPropertyChanged(nameof(HasSourceUrl));
        OnPropertyChanged(nameof(CanPlaySelected));
        OnPropertyChanged(nameof(ShowNameText));
        OnPropertyChanged(nameof(TracksEmptyText));
        OnPropertyChanged(nameof(ShowAddPanel));
        OnPropertyChanged(nameof(HasAddResults));
        OnPropertyChanged(nameof(IsSelectedInLibrary));
        OnPropertyChanged(nameof(AddToLibraryText));
        OnPropertyChanged(nameof(HasProvider));
        CommandManager.InvalidateRequerySuggested();
    }
}
