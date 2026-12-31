using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

/// <summary>
/// Oynatıcı durumu: kuyruk, karıştır/tekrar, ses, ilerleme, sözler ve harici (Spotify) oynatma akışı.
/// </summary>
public class PlayerViewModel : ObservableObject
{
    private readonly AudioPlayer _audio;
    private readonly LibraryService _library;
    private readonly IReadOnlyDictionary<string, IMusicService> _services;
    private readonly DownloadManager _downloads;
    private readonly NotificationService _notify;
    private readonly SettingsService _settings;
    private readonly LyricsService _lyrics;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _seekTimer;
    private readonly DispatcherTimer _loadWatchdog;
    private readonly List<Track> _queue = new();

    private int _index = -1;
    private int _generation;
    private int _watchdogGen;
    private bool _watchdogRetried;
    private bool _lastCanDownloadCurrent;
    private bool _loading;
    private bool _paused;
    private bool _wantPaused;
    private string _qualityText = string.Empty;
    private CancellationTokenSource? _playCts;
    private double _sessionSeconds;
    private double _lastPositionSeconds;
    private long _pendingSeekMs;
    private DateTime _seekHoldUntil = DateTime.MinValue;
    private int _activeLyricIndex = -1;
    private bool _lyricsSynced;
    private double _lastNonZeroVolume;
    private string? _playOriginNote;
    private readonly Dictionary<string, (string ServiceId, Track Candidate)> _fallbackMatches = new(StringComparer.Ordinal);

    public PlayerViewModel(AudioPlayer audio, LibraryService library, IReadOnlyDictionary<string, IMusicService> services,
        DownloadManager downloads, NotificationService notify, SettingsService settings, LyricsService lyrics)
    {
        _audio = audio;
        _library = library;
        _services = services;
        _downloads = downloads;
        _notify = notify;
        _settings = settings;
        _lyrics = lyrics;

        _volume = Math.Clamp(settings.Settings.Volume, 0, 100);
        _lastNonZeroVolume = _volume > 0 ? _volume : 70;
        _shuffle = settings.Settings.Shuffle;
        _repeatMode = Math.Clamp(settings.Settings.RepeatMode, 0, 2);
        _audio.SetVolume((int)Math.Round(_volume));

        PlayPauseCommand = new AsyncRelayCommand(TogglePlayPauseAsync);
        NextCommand = new AsyncRelayCommand(() => NextAsync(false));
        PreviousCommand = new AsyncRelayCommand(PreviousAsync);
        ToggleShuffleCommand = new RelayCommand(() => Shuffle = !Shuffle);
        CycleRepeatCommand = new RelayCommand(() => RepeatMode = (RepeatMode + 1) % 3);
        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
        ToggleFavoriteCommand = new RelayCommand(ToggleFavorite);
        OpenNowPlayingCommand = new RelayCommand(() => IsNowPlayingOpen = true);
        CloseNowPlayingCommand = new RelayCommand(() => IsNowPlayingOpen = false);
        DownloadCurrentCommand = new RelayCommand(DownloadCurrent, () => CanDownloadCurrent);
        OpenSourceCommand = new RelayCommand(OpenSource, () => HasTrack);
        JumpToCommand = new AsyncRelayCommand<Track>(JumpToAsync);
        AddToQueueCommand = new RelayCommand<Track>(t => { if (t != null) _ = AddToQueueAsync(t); });
        RemoveFromQueueCommand = new RelayCommand<Track>(RemoveFromQueue);

        _audio.Playing += (_, _) => OnUi(OnPlaying);
        _audio.Paused += (_, _) => OnUi(OnPaused);
        _audio.Stopped += (_, _) => OnUi(OnStopped);
        _audio.EndReached += (_, _) => OnUi(OnEndReached);
        _audio.EncounteredError += (_, _) => OnUi(OnError);

        _library.Changed += (_, _) => OnUi(() =>
        {
            OnPropertyChanged(nameof(IsFavorite));
            OnPropertyChanged(nameof(FavoriteGlyph));
        });

        // İndirme başladı / bitti / silindi: geçerli parçanın rozet ve düğme durumunu güncelle.
        _downloads.Changed += (_, _) => OnUi(() =>
        {
            if (CurrentTrack is { } t)
            {
                _downloads.SyncFlags(new[] { t });
                OnPropertyChanged(nameof(IsFavorite));
                OnPropertyChanged(nameof(FavoriteGlyph));
            }
            _lastCanDownloadCurrent = CanDownloadCurrent;
            OnPropertyChanged(nameof(CanDownloadCurrent));
            CommandManager.InvalidateRequerySuggested();
        });

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += OnTick;
        _timer.Start();

        _seekTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(110) };
        _seekTimer.Tick += (_, _) => ApplyPendingSeek();

        // 12 sn içinde ses akışı başlamazsa yükleme durumunun takılı kalmasını önle.
        _loadWatchdog = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(12) };
        _loadWatchdog.Tick += async (_, _) => await OnLoadWatchdogAsync();
    }

    // ---------------------------------------------------------------- komutlar
    public ICommand PlayPauseCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand ToggleShuffleCommand { get; }
    public ICommand CycleRepeatCommand { get; }
    public ICommand ToggleMuteCommand { get; }
    public ICommand ToggleFavoriteCommand { get; }
    public ICommand OpenNowPlayingCommand { get; }
    public ICommand CloseNowPlayingCommand { get; }
    public ICommand DownloadCurrentCommand { get; }
    public ICommand OpenSourceCommand { get; }
    public ICommand JumpToCommand { get; }
    public ICommand AddToQueueCommand { get; }
    public ICommand RemoveFromQueueCommand { get; }

    // ---------------------------------------------------------------- özellikler
    private Track? _currentTrack;
    public Track? CurrentTrack
    {
        get => _currentTrack;
        private set
        {
            if (!Set(ref _currentTrack, value)) return;
            OnPropertyChanged(nameof(HasTrack));
            OnPropertyChanged(nameof(HasNoTrack));
            OnPropertyChanged(nameof(HasNoLyrics));
            OnPropertyChanged(nameof(IsFavorite));
            OnPropertyChanged(nameof(FavoriteGlyph));
            OnPropertyChanged(nameof(CanDownloadCurrent));
            _lastCanDownloadCurrent = CanDownloadCurrent;
            OnPropertyChanged(nameof(IsLive));
            OnPropertyChanged(nameof(CanSeek));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(SourceColorHex));
            OnPropertyChanged(nameof(SourceName));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool HasTrack => CurrentTrack != null;
    public bool HasNoTrack => CurrentTrack == null;
    public bool IsLive => CurrentTrack?.IsLive == true;

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (!Set(ref _isPlaying, value)) return;
            OnPropertyChanged(nameof(PlayPauseGlyph));
        }
    }

    private bool _isLoading;
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }

    private string _statusText = "Hazır";
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    /// <summary>Çalan akışın/parçanın ses kalitesi (ör. "AAC · 256 kbps", "MP3 · 320 kbps").</summary>
    public string QualityText
    {
        get => _qualityText;
        private set
        {
            if (Set(ref _qualityText, value)) OnPropertyChanged(nameof(HasQualityText));
        }
    }
    public bool HasQualityText => !string.IsNullOrWhiteSpace(_qualityText);

    public bool CanSeek => HasTrack && !IsLive && Duration.TotalSeconds > 1;

    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";

    private TimeSpan _duration;
    public TimeSpan Duration
    {
        get => _duration;
        private set
        {
            if (!Set(ref _duration, value)) return;
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(CanSeek));
            UpdateProgressFromPosition();
        }
    }

    public string DurationText => IsLive ? "CANLI" : FormatTime(Duration);

    private double _positionSeconds;
    public double PositionSeconds
    {
        get => _positionSeconds;
        private set
        {
            if (!Set(ref _positionSeconds, value)) return;
            OnPropertyChanged(nameof(PositionText));
            UpdateProgressFromPosition();
        }
    }

    public string PositionText => FormatTime(TimeSpan.FromSeconds(_positionSeconds));

    private double _progress;
    /// <summary>Kaydırıcı değeri (0-100). Kullanıcı sürüklediğinde parça konumu değişir.</summary>
    public double Progress
    {
        get => _progress;
        set
        {
            var v = Math.Clamp(value, 0, 100);
            if (Math.Abs(_progress - v) < 0.01) return;
            _progress = v;
            OnPropertyChanged();
            if (!CanSeek || Duration.TotalMilliseconds <= 0) return;
            _pendingSeekMs = (long)(v / 100.0 * Duration.TotalMilliseconds);
            _seekTimer.Stop();
            _seekTimer.Start();
        }
    }

    private void UpdateProgressFromPosition()
    {
        var total = Duration.TotalSeconds;
        var p = total > 0.5 && !IsLive ? Math.Clamp(_positionSeconds / total * 100.0, 0, 100) : 0;
        if (Math.Abs(_progress - p) < 0.01) return;
        _progress = p;
        OnPropertyChanged(nameof(Progress));
    }

    private void ApplyPendingSeek()
    {
        _seekTimer.Stop();
        if (!CanSeek) return;
        var ms = Math.Clamp(_pendingSeekMs, 0, (long)Duration.TotalMilliseconds);
        _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(800);
        _lastPositionSeconds = ms / 1000.0;
        PositionSeconds = ms / 1000.0;
        _audio.SeekTo(ms);
    }

    private void SeekToStart()
    {
        _seekTimer.Stop();
        _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(500);
        _lastPositionSeconds = 0;
        PositionSeconds = 0;
        _audio.SeekTo(0);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!HasTrack) return;
        if (IsPlaying) _sessionSeconds += 0.25;

        // LibVLC gerçek durumuyla (gecikmiş olaylar, dış duraklatma) kendini onar.
        if (!IsLoading && !_paused && _audio.IsPlaying && !IsPlaying)
        {
            IsPlaying = true;
            if (StatusText is "Durduruldu" or "Duraklatıldı" or "Hazır" or "Yükleniyor…")
                StatusText = string.IsNullOrEmpty(_playOriginNote) ? "Çalıyor" : $"Çalıyor · {_playOriginNote}";
        }

        // İndirme durumu değişince oynatıcı çubuğundaki indirme düğmesini tazele.
        var canDownload = CanDownloadCurrent;
        if (canDownload != _lastCanDownloadCurrent)
        {
            _lastCanDownloadCurrent = canDownload;
            OnPropertyChanged(nameof(CanDownloadCurrent));
            CommandManager.InvalidateRequerySuggested();
        }

        if (_seekTimer.IsEnabled || DateTime.UtcNow < _seekHoldUntil) return;
        if (IsPlaying && !IsLive)
        {
            var ms = _audio.PositionMs;
            var lenMs = _audio.LengthMs;
            if (lenMs > 1000 && Math.Abs(lenMs - Duration.TotalMilliseconds) > 1200)
                Duration = TimeSpan.FromMilliseconds(lenMs);
            if (ms > 0)
            {
                _lastPositionSeconds = ms / 1000.0;
                PositionSeconds = _lastPositionSeconds;
            }
        }
        UpdateLyricsPosition(TimeSpan.FromSeconds(_lastPositionSeconds));
    }

    private double _volume;
    public double Volume
    {
        get => _volume;
        set
        {
            var v = Math.Clamp(value, 0, 100);
            if (!Set(ref _volume, v)) return;
            if (v > 0) _lastNonZeroVolume = v;
            _audio.SetVolume((int)Math.Round(v));
            if (v > 0 && _isMuted)
            {
                _isMuted = false;
                _audio.IsMuted = false;
                OnPropertyChanged(nameof(IsMuted));
            }
            OnPropertyChanged(nameof(VolumeGlyph));
            _settings.Settings.Volume = v;
            _settings.Save();
        }
    }

    private bool _isMuted;
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (!Set(ref _isMuted, value)) return;
            _audio.IsMuted = value;
            OnPropertyChanged(nameof(VolumeGlyph));
        }
    }

    public string VolumeGlyph => _isMuted || _volume <= 0 ? "\uE74F" : "\uE767";

    private bool _shuffle;
    public bool Shuffle
    {
        get => _shuffle;
        set
        {
            if (!Set(ref _shuffle, value)) return;
            _settings.Settings.Shuffle = value;
            _settings.Save();
        }
    }

    private int _repeatMode;
    public int RepeatMode
    {
        get => _repeatMode;
        set
        {
            var v = ((value % 3) + 3) % 3;
            if (!Set(ref _repeatMode, v)) return;
            _settings.Settings.RepeatMode = v;
            _settings.Save();
            OnPropertyChanged(nameof(RepeatGlyph));
            OnPropertyChanged(nameof(IsRepeatActive));
            OnPropertyChanged(nameof(RepeatTooltip));
        }
    }

    public string RepeatGlyph => _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
    public bool IsRepeatActive => _repeatMode != 0;
    public string RepeatTooltip => _repeatMode switch
    {
        1 => "Tekrar: Tüm liste",
        2 => "Tekrar: Tek parça",
        _ => "Tekrar: Kapalı"
    };

    private bool _isNowPlayingOpen;
    public bool IsNowPlayingOpen { get => _isNowPlayingOpen; set => Set(ref _isNowPlayingOpen, value); }

    public bool IsFavorite => CurrentTrack?.IsFavorite == true;
    public string FavoriteGlyph => IsFavorite ? "\uEB52" : "\uEB51";

    public bool CanDownloadCurrent
    {
        get
        {
            var t = CurrentTrack;
            if (t == null || !t.CanBeDownloaded) return false;
            if (t.IsDownloading || _downloads.IsDownloading(t)) return false;
            if (t.IsDownloaded || _downloads.GetDownloadedPath(t) != null) return false;
            return true;
        }
    }

    public string SourceColorHex => SourceColor(CurrentTrack?.SourceId);
    public string SourceName => CurrentTrack == null ? string.Empty : SourceNameOf(CurrentTrack.SourceId);

    public ObservableCollection<Track> Queue { get; } = new();
    public ObservableCollection<Track> UpNext { get; } = new();
    public bool HasQueue => UpNext.Count > 0;
    public int UpNextCount => UpNext.Count;

    public ObservableCollection<LyricLine> Lyrics { get; } = new();
    private bool _hasLyrics;
    public bool HasLyrics { get => _hasLyrics; private set { if (Set(ref _hasLyrics, value)) { OnPropertyChanged(nameof(HasNoLyrics)); } } }
    private bool _isLyricsLoading;
    public bool IsLyricsLoading { get => _isLyricsLoading; private set { if (Set(ref _isLyricsLoading, value)) { OnPropertyChanged(nameof(HasNoLyrics)); } } }
    public bool HasNoLyrics => HasTrack && !_isLyricsLoading && !_hasLyrics;
    private bool _isLyricsSynced;
    public bool IsLyricsSynced { get => _isLyricsSynced; private set => Set(ref _isLyricsSynced, value); }
    private string _lyricsSource = string.Empty;
    public string LyricsSource { get => _lyricsSource; private set => Set(ref _lyricsSource, value); }
    public int ActiveLyricIndex => _activeLyricIndex;

    // ---------------------------------------------------------------- oynatma akışı
    /// <summary>Verilen listeden başlayarak parçayı çalar; liste kuyruk olur.</summary>
    public async Task PlayFromList(IEnumerable<Track> tracks, Track start)
    {
        var list = tracks.Where(t => t != null).Select(t => t.Clone()).ToList();
        if (list.Count == 0) return;
        var idx = list.FindIndex(t => t.Id == start.Id);
        if (idx < 0)
        {
            list.Insert(0, start.Clone());
            idx = 0;
        }
        _queue.Clear();
        _queue.AddRange(list);
        Queue.Clear();
        foreach (var t in list) Queue.Add(t);
        await PlayAtAsync(idx);
    }

    public Task PlaySingle(Track track) => PlayFromList(new[] { track }, track);

    public async Task AddToQueueAsync(Track track)
    {
        if (track == null) return;
        if (!HasTrack)
        {
            await PlaySingle(track);
            return;
        }
        var copy = track.Clone();
        _queue.Add(copy);
        Queue.Add(copy);
        RebuildUpNext();
        _notify.Success("Sıraya eklendi", $"{track.DisplayArtist} — {track.Title}");
    }

    private void RemoveFromQueue(Track? track)
    {
        if (track == null || _loading) return;
        var idx = _queue.IndexOf(track);
        if (idx < 0 || idx == _index) return;
        _queue.RemoveAt(idx);
        Queue.RemoveAt(idx);
        if (idx < _index) _index--;
        RebuildUpNext();
    }

    private async Task JumpToAsync(Track? track)
    {
        if (track == null) return;
        var idx = _queue.IndexOf(track);
        if (idx < 0) return;
        await PlayAtAsync(idx);
    }

    private void RebuildUpNext()
    {
        UpNext.Clear();
        for (var i = _index + 1; i < _queue.Count; i++) UpNext.Add(_queue[i]);
        OnPropertyChanged(nameof(HasQueue));
        OnPropertyChanged(nameof(UpNextCount));
    }

    private async Task TogglePlayPauseAsync()
    {
        if (!HasTrack || IsLoading) return;
        if (IsPlaying)
        {
            // UI anında tepki verir; LibVLC olayı geldiğinde durum doğrulanır.
            _wantPaused = true;
            _paused = true;
            IsPlaying = false;
            StatusText = "Duraklatıldı";
            _audio.Pause();
            return;
        }
        if (_paused)
        {
            _wantPaused = false;
            _paused = false;
            IsPlaying = true;
            StatusText = string.IsNullOrEmpty(_playOriginNote) ? "Çalıyor" : $"Çalıyor · {_playOriginNote}";
            _audio.Resume();
            return;
        }
        await PlayAtAsync(_index);
    }

    private async Task NextAsync(bool auto)
    {
        if (_queue.Count == 0)
        {
            if (auto) StopAtEnd();
            return;
        }
        if (auto && _repeatMode == 2 && _index >= 0)
        {
            await PlayAtAsync(_index);
            return;
        }
        int next;
        if (_shuffle && _queue.Count > 1)
        {
            do { next = Random.Shared.Next(_queue.Count); } while (next == _index);
        }
        else
        {
            next = _index + 1;
            if (next >= _queue.Count)
            {
                if (!auto || _repeatMode == 1) next = 0;
                else { StopAtEnd(); return; }
            }
        }
        await PlayAtAsync(next);
    }

    private async Task PreviousAsync()
    {
        if (!HasTrack) return;
        if (PositionSeconds > 3 && CanSeek)
        {
            SeekToStart();
            return;
        }
        if (_queue.Count == 0) return;
        int prev;
        if (_shuffle && _queue.Count > 1)
        {
            do { prev = Random.Shared.Next(_queue.Count); } while (prev == _index);
        }
        else
        {
            prev = _index - 1;
            if (prev < 0) prev = _queue.Count - 1;
        }
        await PlayAtAsync(prev);
    }

    private void StopAtEnd()
    {
        FlushStats();
        _loadWatchdog.Stop();
        _loading = false;
        _paused = false;
        _seekTimer.Stop();
        _audio.Stop();
        IsLoading = false;
        IsPlaying = false;
        _seekHoldUntil = DateTime.MinValue;
        _lastPositionSeconds = 0;
        PositionSeconds = 0;
        SetActiveLyric(-1);
        StatusText = "Durduruldu";
    }

    private void SetCurrentTrack(Track? track)
    {
        foreach (var q in _queue) q.IsCurrent = false;
        if (track != null) track.IsCurrent = true;
        CurrentTrack = track;
    }

    private async Task PlayAtAsync(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        FlushStats();

        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        var ct = _playCts.Token;
        var gen = ++_generation;

        _index = index;
        var track = _queue[index];
        _loadWatchdog.Stop();
        _watchdogRetried = false;
        _loading = true;
        _paused = false;
        _wantPaused = false;
        _seekTimer.Stop();
        _seekHoldUntil = DateTime.MinValue;
        IsLoading = true;
        IsPlaying = false;
        QualityText = string.Empty;
        StatusText = "Yükleniyor…";
        _lastPositionSeconds = 0;
        PositionSeconds = 0;
        SetCurrentTrack(track);
        Duration = track.IsLive ? TimeSpan.Zero : track.Duration;
        UpdateProgressFromPosition();
        RebuildUpNext();

        // Sözler
        Lyrics.Clear();
        HasLyrics = false;
        IsLyricsSynced = false;
        LyricsSource = string.Empty;
        IsLyricsLoading = true;
        _activeLyricIndex = -1;
        OnPropertyChanged(nameof(ActiveLyricIndex));
        _ = LoadLyricsAsync(track, gen);

        try
        {
            StreamInfo? stream = null;
            IMusicService? svc = null;
            _playOriginNote = null;

            // 1) İndirilmiş dosya varsa ağa hiç çıkmadan onu çal (en yüksek kalite, çevrimdışı da çalışır).
            if (_downloads.TryGetLocalPath(track, out var downloadedPath)
                && track.SourceId is not ("radio" or "archive"))
            {
                stream = new StreamInfo(downloadedPath, IsLocal: true);
            }
            else if (track.SourceId is "local" or "download")
            {
                // Dosya bulunamadı; aşağıda hata olarak ele alınır.
            }
            else if (_settings.Settings.OfflineMode)
            {
                // Çevrimdışı mod: indirilmemiş parçalar için ağa istek atma.
                _loading = false;
                IsLoading = false;
                IsPlaying = false;
                IsLyricsLoading = false;
                StatusText = "Çevrimdışı mod açık";
                _notify.Warning("Çevrimdışı mod açık", $"{track.DisplayArtist} — {track.Title} indirilmediği için çalınamıyor.");
                return;
            }
            else if (_services.TryGetValue(track.SourceId, out svc))
            {
                // Kaynak kullanıcı tarafından kapatıldıysa doğrudan çözümleme yapma; eşleşmeli yedeğe geç.
                if (_settings.IsServiceEnabled(track.SourceId))
                {
                    try
                    {
                        stream = await svc.ResolveStreamAsync(track, ct).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        stream = null;
                    }
                    if (gen != _generation) return;
                }

                // Doğrudan akışı olmayan ya da kaynağı kapalı parçalar için uygulama içi eşleşme aranır.
                if (stream == null)
                {
                    var (fallbackStream, fallbackServiceId) = await ResolveFallbackStreamAsync(track, ct).ConfigureAwait(true);
                    if (gen != _generation) return;
                    if (fallbackStream != null)
                    {
                        stream = fallbackStream;
                        _playOriginNote = SourceNameOf(fallbackServiceId);
                    }
                }
            }
            if (gen != _generation) return;

            if (stream == null)
            {
                _loading = false;
                IsLoading = false;
                IsPlaying = false;

                var externalOk = false;
                if (svc != null)
                {
                    string? msg = null;
                    try { msg = await svc.TryPlayExternallyAsync(track, ct).ConfigureAwait(true); }
                    catch (OperationCanceledException) { return; }
                    catch { }
                    if (gen != _generation) return;
                    if (!string.IsNullOrEmpty(msg))
                    {
                        externalOk = true;
                        StatusText = msg;
                        _notify.Success(msg, $"{track.DisplayArtist} — {track.Title}");
                    }
                }

                if (!externalOk)
                {
                    StatusText = "Harici uygulamada açılıyor";
                    if (track.SourceId == "local" || track.SourceId == "download")
                        _notify.Error("Dosya bulunamadı", $"{track.DisplayArtist} — {track.Title} bilgisayarda bulunamadı.");
                    else
                        _notify.Warning("Akış bulunamadı", $"{track.DisplayArtist} — {track.Title} için oynatılabilir bir eşleşme bulunamadı.");

                    try
                    {
                        if (svc != null) await svc.OpenExternallyAsync(track).ConfigureAwait(true);
                        else if (!string.IsNullOrWhiteSpace(track.SourceUrl)) MusicServiceBase.OpenUrl(track.SourceUrl!);
                    }
                    catch { }
                }
                return;
            }

            _lastPositionSeconds = 0;
            _watchdogGen = gen;
            QualityText = BuildQualityText(stream, track);
            _audio.Play(stream);
            _loadWatchdog.Stop();
            _loadWatchdog.Start();
        }
        catch (OperationCanceledException)
        {
            if (gen == _generation)
            {
                _loadWatchdog.Stop();
                _loading = false;
                IsLoading = false;
                StatusText = "Hazır";
            }
        }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            _loadWatchdog.Stop();
            _loading = false;
            IsLoading = false;
            IsPlaying = false;
            StatusText = "Oynatılamadı";
            _notify.Error("Parça oynatılamadı", $"{track.DisplayArtist} — {track.Title}: {ShortError(ex.Message)}");
        }
    }

    /// <summary>
    /// Akış 12 saniye içinde başlamazsa: takılı "Yükleniyor…" durumunu temizler ve bir kez
    /// eşleşmeli yedek kaynakla yeniden dener; o da olmazsa hatayı bildirir.
    /// </summary>
    private async Task OnLoadWatchdogAsync()
    {
        _loadWatchdog.Stop();
        if (!_loading || _watchdogGen != _generation) return;
        var track = CurrentTrack;
        if (track == null) return;
        var gen = _generation;
        var ct = _playCts?.Token ?? CancellationToken.None;

        if (!_watchdogRetried && !_settings.Settings.OfflineMode && track.SourceId is not ("local" or "download"))
        {
            _watchdogRetried = true;
            _loading = false;
            IsLoading = false;
            IsPlaying = false;
            StatusText = "Başka kaynak deneniyor…";
            try
            {
                var (stream, fallbackId) = await ResolveFallbackStreamAsync(track, ct).ConfigureAwait(true);
                if (gen != _generation) return;
                if (stream != null)
                {
                    _playOriginNote = SourceNameOf(fallbackId);
                    _loading = true;
                    IsLoading = true;
                    IsPlaying = false;
                    QualityText = BuildQualityText(stream, track);
                    StatusText = "Yükleniyor…";
                    _watchdogGen = gen;
                    _audio.Play(stream);
                    _loadWatchdog.Stop();
                    _loadWatchdog.Start();
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch { }
            if (gen != _generation) return;
        }

        _loading = false;
        IsLoading = false;
        IsPlaying = false;
        StatusText = "Akış başlamadı";
        try { _audio.Stop(); } catch { }
        _notify.Error("Parça başlatılamadı", $"{track.DisplayArtist} — {track.Title} zaman aşımına uğradı.");
    }

    // ---------------------------------------------------------------- eşleşmeli oynatma (Spotify vb.)
    private async Task<(StreamInfo? Stream, string? ServiceId)> ResolveFallbackStreamAsync(Track track, CancellationToken ct)
    {
        if (track.IsLive) return (null, null);

        // Daha önce eşleşen adayı önce dene.
        if (_fallbackMatches.TryGetValue(track.Id, out var cached)
            && _settings.IsServiceEnabled(cached.ServiceId)
            && _services.TryGetValue(cached.ServiceId, out var cachedSvc))
        {
            try
            {
                var cachedStream = await cachedSvc.ResolveStreamAsync(cached.Candidate, ct).ConfigureAwait(true);
                if (cachedStream != null) return (cachedStream, cached.ServiceId);
            }
            catch (OperationCanceledException) { throw; }
            catch { _fallbackMatches.Remove(track.Id); }
        }

        var query = BuildFallbackQuery(track);
        if (string.IsNullOrWhiteSpace(query)) return (null, null);

        foreach (var id in FallbackOrder(track.SourceId))
        {
            if (string.Equals(id, track.SourceId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_settings.IsServiceEnabled(id)) continue;
            if (!_services.TryGetValue(id, out var candidateSvc)) continue;

            var (stream, match) = await TryResolveOnServiceAsync(candidateSvc, track, query, ct).ConfigureAwait(true);
            if (stream != null) return (stream, id);
            if (match != null)
            {
                if (_fallbackMatches.Count > 200) _fallbackMatches.Clear();
                _fallbackMatches[track.Id] = (id, match);
            }
        }

        return (null, null);
    }

    internal static string[] FallbackOrder(string sourceId) => sourceId switch
    {
        // Apple Music önizlemeleri kapatıldı; Apple listelerindeki parçalar çalınabilir kaynaklarla eşleşir.
        "spotify" => new[] { "ytmusic", "soundcloud" },
        "apple" => new[] { "ytmusic", "soundcloud" },
        "ytmusic" or "youtube" => new[] { "soundcloud" },
        "soundcloud" => new[] { "ytmusic" },
        _ => new[] { "ytmusic", "soundcloud" }
    };

    internal static string BuildFallbackQuery(Track track)
    {
        var title = track.Title ?? string.Empty;
        title = Regex.Replace(title,
            @"\s*[\(\[][^\)\]]*(official|video|audio|lyrics?|remaster|live|hd|4k|visualizer)[^\)\]]*[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase);
        title = title.Trim();
        var artist = (track.Artist ?? string.Empty).Trim();
        if (artist.StartsWith("Bilinmeyen", StringComparison.OrdinalIgnoreCase)) artist = string.Empty;
        var q = $"{artist} {title}".Trim();
        return q.Length > 0 ? q : track.Title ?? string.Empty;
    }

    private static async Task<(StreamInfo? Stream, Track? Match)> TryResolveOnServiceAsync(
        IMusicService service, Track source, string query, CancellationToken ct)
    {
        IReadOnlyList<Track> candidates;
        try
        {
            candidates = await service.SearchAsync(query, 5, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, null); }

        if (candidates.Count == 0) return (null, null);

        var ranked = candidates
            .Select(c => (Track: c, Score: MatchScore(source, c)))
            .Where(x => x.Score >= 2.0)
            .OrderByDescending(x => x.Score)
            .Take(3)
            .ToList();
        if (ranked.Count == 0) return (null, null);

        foreach (var (candidate, _) in ranked)
        {
            try
            {
                var stream = await service.ResolveStreamAsync(candidate, ct).ConfigureAwait(true);
                if (stream != null) return (stream, candidate);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        return (null, ranked[0].Track);
    }

    internal static double MatchScore(Track source, Track candidate)
        => MatchScoreNormalized(NormalizeForMatch(source.Title), NormalizeForMatch(source.Artist), source.Duration.TotalSeconds,
            NormalizeForMatch(candidate.Title), NormalizeForMatch(candidate.Artist), candidate.Duration.TotalSeconds);

    /// <summary>Önceden normalize edilmiş başlık/sanatçı ile hızlı eşleşme puanı (toplu taramalarda tekrar normalizasyonu önler).</summary>
    internal static double MatchScoreNormalized(string st, string sa, double sDur, string ct, string ca, double cDur)
    {
        if (st.Length == 0 || ct.Length == 0) return -1;

        double score;
        if (ct == st) score = 6;
        else if (ct.Contains(st, StringComparison.Ordinal) || st.Contains(ct, StringComparison.Ordinal)) score = 3.5;
        else
        {
            var a = st.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            var b = ct.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            if (a.Count == 0) return -1;
            var overlap = (double)a.Count(b.Contains) / a.Count;
            if (overlap < 0.5) return -1;
            score = 2.5 * overlap;
        }

        if (sa.Length > 0 && ca.Length > 0)
        {
            if (ca.Contains(sa, StringComparison.Ordinal) || sa.Contains(ca, StringComparison.Ordinal)) score += 3;
            else
            {
                foreach (var word in sa.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (word.Length > 2 && ca.Contains(word, StringComparison.Ordinal)) { score += 1.5; break; }
                }
            }
        }

        if (sDur > 20 && cDur > 20)
        {
            var diff = Math.Abs(sDur - cDur);
            if (diff <= 3) score += 2;
            else if (diff <= 8) score += 1;
            else if (diff > 60) score -= 1;
        }

        return score;
    }

    internal static string NormalizeForMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text.ToLowerInvariant();
        var sb = new System.Text.StringBuilder(s.Length);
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
            else if (char.IsWhiteSpace(mapped) || mapped is '-' or '_' or ',' or '.' or '(' or ')' or '[' or ']' or '/' or '&' or '\'')
                sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private void FlushStats()
    {
        if (CurrentTrack != null && _sessionSeconds >= 3)
        {
            try { _library.RecordPlay(CurrentTrack, _sessionSeconds); } catch { }
        }
        _sessionSeconds = 0;
    }

    // ---------------------------------------------------------------- oynatıcı olayları (UI iş parçacığı)
    private void OnPlaying()
    {
        _loadWatchdog.Stop();
        if (_wantPaused && !_loading) return; // eski/gecikmiş olay; kullanıcı duraklatmayı istedi
        _paused = false;
        if (_loading)
        {
            _loading = false;
            IsLoading = false;
            IsPlaying = true;
            StatusText = string.IsNullOrEmpty(_playOriginNote) ? "Çalıyor" : $"Çalıyor · {_playOriginNote}";
            var track = CurrentTrack;
            if (track != null)
            {
                try { _library.AddRecent(track); } catch { }
            }
        }
        else
        {
            IsPlaying = true;
            StatusText = string.IsNullOrEmpty(_playOriginNote) ? "Çalıyor" : $"Çalıyor · {_playOriginNote}";
        }
    }

    private void OnPaused()
    {
        if (_loading) return;
        if (!_wantPaused) return; // eski/gecikmiş olay; kullanıcı devam etmeyi istedi
        _paused = true;
        IsPlaying = false;
        StatusText = "Duraklatıldı";
    }

    private void OnStopped()
    {
        if (_loading) return;
        // Önceki medyanın gecikmiş "Stopped" olayı yeni parça çalarken gelebilir; yok say.
        if (_audio.IsPlaying) return;
        IsPlaying = false;
        _paused = false;
        if (StatusText is "Çalıyor" or "Yükleniyor…" || StatusText.StartsWith("Çalıyor · ", StringComparison.Ordinal))
            StatusText = "Durduruldu";
    }

    private void OnEndReached()
    {
        if (_loading) return;
        _ = HandleEndReachedAsync();
    }

    private async Task HandleEndReachedAsync()
    {
        if (CurrentTrack == null) return;
        FlushStats();
        if (CurrentTrack.IsLive)
        {
            IsPlaying = false;
            StatusText = "Yayın sona erdi";
            return;
        }
        await NextAsync(auto: true);
    }

    private void OnError()
    {
        if (!_loading && !IsPlaying && !_paused) return;
        var track = CurrentTrack;
        _loadWatchdog.Stop();
        _loading = false;
        _paused = false;
        _wantPaused = false;
        IsLoading = false;
        IsPlaying = false;
        StatusText = "Oynatılamadı";
        _notify.Error("Parça oynatılamadı",
            track != null ? $"{track.DisplayArtist} — {track.Title} akışına ulaşılamadı." : "Akışa ulaşılamadı.");
    }

    // ---------------------------------------------------------------- sözler
    private async Task LoadLyricsAsync(Track track, int gen)
    {
        try
        {
            var res = await _lyrics.GetAsync(track, _settings.Settings.OfflineMode).ConfigureAwait(true);
            if (gen != _generation) return;
            IsLyricsLoading = false;
            if (res == null || res.Lines.Count == 0)
            {
                HasLyrics = false;
                LyricsSource = string.Empty;
                return;
            }
            _lyricsSynced = res.Synced;
            IsLyricsSynced = res.Synced;
            foreach (var line in res.Lines)
            {
                if (!res.Synced)
                {
                    line.IsActive = true; // düz metin: tümü görünür
                    line.IsNear = false;
                    line.IsFar = false;
                }
                else
                {
                    line.IsActive = false;
                    line.IsNear = false;
                    line.IsFar = true;
                }
                Lyrics.Add(line);
            }
            HasLyrics = true;
            LyricsSource = res.Synced ? $"Eşzamanlı · {res.Source}" : $"Düz metin · {res.Source}";
            _activeLyricIndex = -1;
            UpdateLyricsPosition(TimeSpan.FromSeconds(_lastPositionSeconds));
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (gen == _generation)
            {
                IsLyricsLoading = false;
                HasLyrics = false;
            }
        }
    }

    private void UpdateLyricsPosition(TimeSpan pos)
    {
        if (!_lyricsSynced || Lyrics.Count == 0) return;
        var idx = -1;
        for (var i = 0; i < Lyrics.Count; i++)
        {
            if (Lyrics[i].Time <= pos + TimeSpan.FromMilliseconds(250)) idx = i;
            else break;
        }
        SetActiveLyric(idx);
    }

    private void SetActiveLyric(int idx)
    {
        if (idx == _activeLyricIndex) return;
        _activeLyricIndex = idx;
        for (var i = 0; i < Lyrics.Count; i++)
        {
            var line = Lyrics[i];
            var active = i == idx;
            var near = idx >= 0 && Math.Abs(i - idx) == 1;
            line.IsActive = active;
            line.IsNear = near;
            line.IsFar = !active && !near;
        }
        OnPropertyChanged(nameof(ActiveLyricIndex));
    }

    /// <summary>Çalan parçanın ses kalitesini kısa bir etiketle döndürür (ör. "AAC · 256 kbps").</summary>
    private string BuildQualityText(StreamInfo stream, Track track)
    {
        try
        {
            if (stream.IsLocal || track.SourceId is "local" or "download")
            {
                var path = stream.IsLocal && File.Exists(stream.Url) ? stream.Url : track.LocalFilePath;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                    var label = ext switch
                    {
                        "MP3" => "MP3",
                        "M4A" or "AAC" or "MP4" => "AAC",
                        "FLAC" => "FLAC",
                        "OGG" or "OGA" => "OGG",
                        "OPUS" => "Opus",
                        "WAV" => "WAV",
                        _ => string.IsNullOrWhiteSpace(ext) ? "Ses" : ext
                    };
                    var kbps = 0;
                    try
                    {
                        using var file = TagLib.File.Create(path);
                        kbps = file.Properties?.AudioBitrate ?? 0;
                    }
                    catch { }
                    return kbps > 0 ? $"{label} · {kbps} kbps" : label;
                }
            }

            var fmt = stream.Format;
            if (stream.BitrateKbps > 0)
                return string.IsNullOrWhiteSpace(fmt) ? $"{stream.BitrateKbps} kbps" : $"{fmt} · {stream.BitrateKbps} kbps";

            // Akıştan ölçülemiyorsa kaynağın bilinen kalitesini göster.
            var sourceId = track.SourceId;
            if (sourceId == "ytmusic")
            {
                var premium = _settings.Settings.YtMusicPremium;
                return premium ? "AAC · 256 kbps" : "AAC · 128 kbps";
            }
            if (sourceId == "soundcloud") return "MP3 · 128 kbps";
            if (sourceId == "archive") return "Ses akışı";
            if (sourceId == "radio") return "Canlı yayın";
            if (!string.IsNullOrWhiteSpace(fmt)) return fmt!;
            return "Ses akışı";
        }
        catch
        {
            return string.Empty;
        }
    }

    // ---------------------------------------------------------------- komut eylemleri
    private void ToggleFavorite()
    {
        var track = CurrentTrack;
        if (track == null) return;
        _library.ToggleFavorite(track);
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteGlyph));
    }

    private void DownloadCurrent()
    {
        var track = CurrentTrack;
        if (track != null) _downloads.Enqueue(track);
    }

    private void OpenSource()
    {
        var track = CurrentTrack;
        if (track == null) return;
        if (track.SourceId is "local" or "download")
        {
            DownloadManager.OpenInExplorer(track.LocalFilePath);
            return;
        }
        if (_services.TryGetValue(track.SourceId, out var svc)) _ = svc.OpenExternallyAsync(track);
        else if (!string.IsNullOrWhiteSpace(track.SourceUrl)) MusicServiceBase.OpenUrl(track.SourceUrl!);
    }

    // ---------------------------------------------------------------- yardımcılar
    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    private static string FormatTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private static string ShortError(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg)) return "bilinmeyen hata";
        msg = msg.Trim();
        return msg.Length > 140 ? msg[..140] + "…" : msg;
    }

    public static string SourceColor(string? sourceId) => sourceId switch
    {
        "spotify" => "#1DB954",
        "apple" => "#FA2D48",
        "ytmusic" or "youtube" => "#FF0033",
        "soundcloud" => "#FF5500",
        "archive" => "#E0A458",
        "radio" => "#22D3EE",
        "local" => "#A78BFA",
        "download" => "#34D399",
        _ => "#8B5CF6"
    };

    public static string SourceNameOf(string? sourceId) => sourceId switch
    {
        "spotify" => "Spotify",
        "apple" => "Apple Music",
        "ytmusic" or "youtube" => "YouTube Music",
        "soundcloud" => "SoundCloud",
        "archive" => "Internet Archive",
        "radio" => "Radyo",
        "local" => "Yerel Müzik",
        "download" => "İndirildi",
        _ => "SoundRay"
    };
}
