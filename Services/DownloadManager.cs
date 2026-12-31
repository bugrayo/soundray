using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using SoundRay.Models;
using SoundRay.Services.Platforms;
using SoundRay.ViewModels;

namespace SoundRay.Services;

/// <summary>ffmpeg çalıştırılabilir dosyasını ayarlardan, PATH'ten ve yaygın konumlardan bulur.</summary>
public static class FfmpegLocator
{
    private static readonly object Sync = new();
    private static string? _cached;
    private static bool _searched;

    public static string? Find(string? preferred = null)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred)) return preferred;

        lock (Sync)
        {
            if (_searched && !string.IsNullOrEmpty(_cached) && File.Exists(_cached)) return _cached;
            _searched = true;
            _cached = Search();
            return _cached;
        }
    }

    private static string? Search()
    {
        var candidates = new List<string>();
        var isWindows = OperatingSystem.IsWindows();
        var exeName = isWindows ? "ffmpeg.exe" : "ffmpeg";

        // PATH
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { candidates.Add(Path.Combine(dir.Trim('"'), exeName)); } catch { }
        }

        if (!isWindows)
        {
            candidates.Add("/usr/bin/ffmpeg");
            candidates.Add("/usr/local/bin/ffmpeg");
            candidates.Add("/snap/bin/ffmpeg");
            try { candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "ffmpeg")); } catch { }
            foreach (var c in candidates)
            {
                try { if (File.Exists(c)) return c; } catch { }
            }
            return null;
        }

        // Yaygın kurulum konumları (Windows)
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
        candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
        candidates.Add(@"C:\Program Files\ffmpeg\bin\ffmpeg.exe");
        try
        {
            var pyRoot = Path.Combine(local, "Programs", "Python");
            if (Directory.Exists(pyRoot))
            {
                foreach (var dir in Directory.GetDirectories(pyRoot, "Python*"))
                    candidates.Add(Path.Combine(dir, "Scripts", "ffmpeg.exe"));
            }
        }
        catch { }

        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }
}

/// <summary>İndirme kuyruğu: eşzamanlı indirme, ilerleme, iptal/yeniden deneme ve tamamlananları kitaplığa ekleme.</summary>
public class DownloadManager
{
    private const int MaxConcurrent = 2;

    private readonly LibraryService _library;
    private readonly SettingsService _settings;
    private readonly IReadOnlyDictionary<string, IMusicService> _services;
    private readonly NotificationService _notifications;
    private readonly LocalMusicService? _local;
    private readonly SynchronizationContext? _ui;
    private readonly Queue<DownloadItem> _pending = new();
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly Dictionary<string, string> _completedPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _completedBySongKey = new(StringComparer.Ordinal);
    private readonly List<(Track Track, string Path)> _downloadedMeta = new();
    private readonly object _indexLock = new();
    private List<(string Path, string NormTitle, string NormArtist, double Dur)>? _metaSnapshot;
    private DateTime _metaSnapshotAtUtc;
    private int _active;

    public ObservableCollection<DownloadItem> Items { get; } = new();
    public event EventHandler? Changed;

    public DownloadManager(LibraryService library, SettingsService settings,
        IReadOnlyDictionary<string, IMusicService> services, NotificationService notifications,
        LocalMusicService? local = null)
    {
        _library = library;
        _settings = settings;
        _services = services;
        _notifications = notifications;
        _local = local;
        _ui = SynchronizationContext.Current;

        IndexExistingDownloads();
    }

    /// <summary>Önceki oturumlardan kalan indirmeleri dizine alır (kimlik, şarkı anahtarı ve dosya yolu).</summary>
    private void IndexExistingDownloads()
    {
        try
        {
            lock (_indexLock)
            {
                _completedPaths.Clear();
                _completedBySongKey.Clear();
                _downloadedMeta.Clear();
                foreach (var d in _library.Downloads)
                {
                    if (string.IsNullOrWhiteSpace(d.LocalFilePath) || !File.Exists(d.LocalFilePath)) continue;
                    var path = d.LocalFilePath!;
                    if (!string.IsNullOrWhiteSpace(d.Extra)) _completedPaths[d.Extra!] = path;
                    AddDownloadedIndexLocked(d, path);
                }
            }
        }
        catch { }
    }

    private void AddDownloadedIndexLocked(Track track, string path)
    {
        var key = SongKey(track);
        if (key.Length > 0) _completedBySongKey[key] = path;
        _downloadedMeta.RemoveAll(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        _downloadedMeta.Add((track.Clone(), path));
        _metaSnapshot = null;
    }

    /// <summary>Bulanık eşleşme için indirilmiş parçaların önceden normalize edilmiş anlık görüntüsü (2 sn önbellek).
    /// Toplu listelerde her parça için tekrar tekrar dosya sistemi ve metin normalizasyonu yapılmasını önler.</summary>
    private List<(string Path, string NormTitle, string NormArtist, double Dur)> GetMetaSnapshot()
    {
        lock (_indexLock)
        {
            if (_metaSnapshot != null && (DateTime.UtcNow - _metaSnapshotAtUtc).TotalMilliseconds < 2000) return _metaSnapshot;
            var list = new List<(string Path, string NormTitle, string NormArtist, double Dur)>(_downloadedMeta.Count);
            foreach (var (t, p) in _downloadedMeta)
            {
                if (!File.Exists(p)) continue;
                list.Add((p, PlayerViewModel.NormalizeForMatch(t.Title), PlayerViewModel.NormalizeForMatch(t.Artist), t.Duration.TotalSeconds));
            }
            _metaSnapshot = list;
            _metaSnapshotAtUtc = DateTime.UtcNow;
            return list;
        }
    }

    // ---------------------------------------------------------------- indirme durumu / dizin
    public void SyncFlags(IEnumerable<Track>? tracks)
    {
        if (tracks == null) return;
        foreach (var t in tracks)
        {
            if (t == null) continue;
            if (t.SourceId is "local")
            {
                t.IsDownloaded = false;
                t.IsDownloading = false;
                continue;
            }
            if (t.SourceId == "download")
            {
                t.IsDownloaded = !string.IsNullOrWhiteSpace(t.LocalFilePath) && File.Exists(t.LocalFilePath);
                t.IsDownloading = false;
                continue;
            }
            var path = GetDownloadedPath(t);
            t.IsDownloaded = !string.IsNullOrEmpty(path);
            DownloadItem? active;
            var key = SongKey(t);
            lock (_indexLock)
            {
                active = Items.FirstOrDefault(i => i.IsActive &&
                    (string.Equals(i.Track.Id, t.Id, StringComparison.Ordinal) ||
                     (key.Length > 0 && string.Equals(SongKey(i.Track), key, StringComparison.Ordinal))));
            }
            t.IsDownloading = active != null;
            if (active != null) t.DownloadProgress = active.Progress;
        }
    }

    public string? GetDownloadedPath(string? originalTrackId)
    {
        if (string.IsNullOrWhiteSpace(originalTrackId)) return null;
        lock (_indexLock)
        {
            if (_completedPaths.TryGetValue(originalTrackId!, out var path) && File.Exists(path)) return path;
            if (_completedPaths.TryGetValue(originalTrackId!, out _)) _completedPaths.Remove(originalTrackId!);
        }
        return null;
    }

    /// <summary>
    /// Bir parçanın indirilmiş dosyasını bulur: önce kimlik, sonra platformdan bağımsız şarkı anahtarı
    /// (başlık + sanatçı), en sonunda bulanık eşleşme. Böylece başka bir platformdan indirilen şarkı
    /// tüm listelerde "İndirildi" görünür ve çevrimdışı çalar.
    /// </summary>
    public string? GetDownloadedPath(Track? track)
    {
        if (track == null) return null;
        if (track.SourceId is "local" or "radio") return null;
        if (track.SourceId == "download")
            return !string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath) ? track.LocalFilePath : null;

        var byId = GetDownloadedPath(track.Id);
        if (byId != null) return byId;

        var key = SongKey(track);
        if (key.Length > 0)
        {
            string? byKey = null;
            lock (_indexLock)
            {
                if (_completedBySongKey.TryGetValue(key, out var p) && File.Exists(p)) byKey = p;
                else if (_completedBySongKey.TryGetValue(key, out _)) _completedBySongKey.Remove(key);
            }
            if (byKey != null) return byKey;
        }

        // Bulanık eşleşme: farklı platformlardaki başlık/sanatçı yazım farklarını yakalar.
        var snapshot = GetMetaSnapshot();
        var st = PlayerViewModel.NormalizeForMatch(track.Title);
        var sa = PlayerViewModel.NormalizeForMatch(track.Artist);
        var sDur = track.Duration.TotalSeconds;
        string? best = null;
        var bestScore = 6.0; // yeterince güçlü eşik: başlık benzer + sanatçı eşleşmesi
        foreach (var (path, ct, ca, cDur) in snapshot)
        {
            // Süre bilgisi olmayan/çok farklı adaylarda yanlış eşleşmeyi azalt.
            if (sDur > 30 && cDur > 30 && Math.Abs(sDur - cDur) > 25) continue;
            var score = PlayerViewModel.MatchScoreNormalized(st, sa, sDur, ct, ca, cDur);
            if (score > bestScore)
            {
                bestScore = score;
                best = path;
            }
        }
        return best;
    }

    internal static string SongKey(Track? track)
    {
        if (track == null) return string.Empty;
        var title = NormalizeKey(LyricsService.CleanTitle(track.Title ?? string.Empty));
        var artist = NormalizeKey(LyricsService.CleanArtist(track.Artist ?? string.Empty));
        if (title.Length == 0 || artist.Length == 0) return string.Empty;
        // "Tarkan - Dudu" gibi başlıkta sanatçı tekrarı varsa kaldır.
        var artistDash = artist + " ";
        if (title.StartsWith(artistDash, StringComparison.Ordinal)) title = title[artistDash.Length..].Trim();
        var artistSuffix = " " + artist;
        if (title.EndsWith(artistSuffix, StringComparison.Ordinal)) title = title[..^artistSuffix.Length].Trim();
        if (title.Length == 0) return string.Empty;
        return artist + "|" + title;
    }

    private static string NormalizeKey(string? text)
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
                'ü' or 'û' => 'u',
                'ö' => 'o',
                'ç' => 'c',
                'â' or 'ä' or 'á' or 'à' => 'a',
                'é' or 'è' or 'ê' or 'ë' => 'e',
                'î' or 'í' or 'ì' or 'ï' => 'i',
                'ô' or 'ó' or 'ò' => 'o',
                _ => ch
            };
            if (char.IsLetterOrDigit(mapped)) sb.Append(mapped);
            else sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public bool TryGetLocalPath(Track? track, out string path)
    {
        path = string.Empty;
        if (track == null) return false;
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            path = track.LocalFilePath!;
            return true;
        }
        var found = GetDownloadedPath(track);
        if (found == null) return false;
        path = found;
        return true;
    }

    public bool IsDownloaded(string? originalTrackId) => GetDownloadedPath(originalTrackId) != null;

    public bool IsDownloaded(Track? track) => GetDownloadedPath(track) != null;

    public bool IsDownloading(string? originalTrackId)
    {
        if (string.IsNullOrWhiteSpace(originalTrackId)) return false;
        lock (_indexLock) return Items.Any(i => i.IsActive && i.Track.Id == originalTrackId);
    }

    public bool IsDownloading(Track? track)
    {
        if (track == null) return false;
        var key = SongKey(track);
        lock (_indexLock) return Items.Any(i => i.IsActive &&
            (string.Equals(i.Track.Id, track.Id, StringComparison.Ordinal) ||
             (key.Length > 0 && string.Equals(SongKey(i.Track), key, StringComparison.Ordinal))));
    }

    /// <summary>
    /// İndirilmiş bir parçayı (dosyasıyla birlikte) siler. Onay kullanıcı arayüzünde alınır.
    /// </summary>
    public bool DeleteDownloaded(Track? track, bool deleteFile = true)
    {
        if (track == null) return false;
        string? path = null;
        var key = SongKey(track);
        lock (_indexLock)
        {
            if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath) && track.SourceId == "download")
                path = track.LocalFilePath;
            if (path == null && !string.IsNullOrWhiteSpace(track.Id) && _completedPaths.TryGetValue(track.Id, out var p))
                path = p;
            if (path == null && key.Length > 0 && _completedBySongKey.TryGetValue(key, out var kp))
                path = kp;
            if (path == null && track.SourceId is not ("local" or "download" or "radio"))
            {
                var best = 6.0;
                foreach (var (candidate, p2) in _downloadedMeta)
                {
                    if (!File.Exists(p2)) continue;
                    var score = PlayerViewModel.MatchScore(track, candidate);
                    if (score > best) { best = score; path = p2; }
                }
            }
            if (path != null)
            {
                foreach (var kv in _completedPaths.Where(kv => string.Equals(kv.Value, path, StringComparison.OrdinalIgnoreCase)).ToList())
                    _completedPaths.Remove(kv.Key);
                foreach (var kv in _completedBySongKey.Where(kv => string.Equals(kv.Value, path, StringComparison.OrdinalIgnoreCase)).ToList())
                    _completedBySongKey.Remove(kv.Key);
                _downloadedMeta.RemoveAll(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
            path = track.LocalFilePath;

        if (deleteFile && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try { File.Delete(path); }
            catch (Exception ex)
            {
                _notifications.Error("Dosya silinemedi", ex.Message);
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            for (var i = Items.Count - 1; i >= 0; i--)
            {
                var it = Items[i];
                if (it.Status == DownloadStatus.Completed && string.Equals(it.FilePath, path, StringComparison.OrdinalIgnoreCase))
                    Items.RemoveAt(i);
            }
        }

        _local?.RemoveFile(path);
        _library.RemoveDownloaded(track.Id, path);
        track.IsDownloaded = false;
        track.IsDownloading = false;
        OnUi(() => Changed?.Invoke(this, EventArgs.Empty));
        return true;
    }

    /// <summary>İndirilen bir dosyayı listeden ve kitaplıktan kaldırır (dosya diskte kalır).</summary>
    public void ForgetDownloaded(DownloadItem item)
    {
        if (item == null) return;
        if (item.Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(item.FilePath))
        {
            lock (_indexLock)
            {
                foreach (var kv in _completedPaths.Where(kv => string.Equals(kv.Value, item.FilePath, StringComparison.OrdinalIgnoreCase)).ToList())
                    _completedPaths.Remove(kv.Key);
                foreach (var kv in _completedBySongKey.Where(kv => string.Equals(kv.Value, item.FilePath, StringComparison.OrdinalIgnoreCase)).ToList())
                    _completedBySongKey.Remove(kv.Key);
                _downloadedMeta.RemoveAll(m => string.Equals(m.Path, item.FilePath, StringComparison.OrdinalIgnoreCase));
            }
            _library.RemoveDownloaded(null, item.FilePath);
        }
        Items.Remove(item);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnUi(Action action)
    {
        if (_ui != null) _ui.Post(_ => action(), null);
        else action();
    }

    /// <summary>Parçayı indirme kuyruğuna ekler. Aynı parça zaten kuyrukta/tamamlandıysa mevcut öğeyi döndürür.</summary>
    public DownloadItem? Enqueue(Track track)
    {
        if (track == null) return null;
        if (_settings.Settings.OfflineMode)
        {
            _notifications.Warning("Çevrimdışı mod açık", "İndirme yapmak için Ayarlar > İndirme bölümünden çevrimdışı modu kapat.");
            return null;
        }
        if (!track.CanBeDownloaded)
        {
            _notifications.Warning("İndirilemiyor", "Canlı yayınlar, yerel dosyalar ve zaten indirilmiş parçalar yeniden indirilemez.");
            return null;
        }

        // Zaten tamamlanmış mı? (farklı platformdan indirilmiş aynı şarkı dahil)
        if (GetDownloadedPath(track) != null)
        {
            _notifications.Info("Zaten indirildi", Loc.F("already_in_playlists_fmt", track.DisplayArtist, track.Title));
            return null;
        }
        var done = Items.FirstOrDefault(i => i.Track.Id == track.Id && i.Status == DownloadStatus.Completed && i.FilePath != null && File.Exists(i.FilePath));
        if (done != null)
        {
            _notifications.Info("Zaten indirildi", Loc.F("already_in_library_fmt", track.DisplayArtist, track.Title));
            return done;
        }
        var active = Items.FirstOrDefault(i => i.Track.Id == track.Id && i.IsActive);
        if (active != null)
        {
            _notifications.Info("Zaten kuyrukta", Loc.F("already_downloading_fmt", track.DisplayArtist, track.Title));
            return active;
        }

        var item = new DownloadItem { Track = track.Clone(), Status = DownloadStatus.Queued, StatusText = "Sırada" };
        Items.Insert(0, item);
        _pending.Enqueue(item);
        track.IsDownloading = true;
        track.DownloadProgress = 0;
        Changed?.Invoke(this, EventArgs.Empty);
        _notifications.Info("İndirme kuyruğa alındı", $"{track.DisplayArtist} — {track.Title}");
        Pump();
        return item;
    }

    /// <summary>
    /// Bir liste/albümdeki parçaları topluca kuyruğa ekler. Zaten indirilmiş, kuyrukta olan veya
    /// indirilemeyen parçalar atlanır; tek bir özet bildirim gösterilir.
    /// </summary>
    public BulkDownloadResult EnqueueMany(IEnumerable<Track>? tracks)
    {
        var list = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (tracks != null)
        {
            foreach (var t in tracks)
            {
                if (t == null) continue;
                var dedupeKey = !string.IsNullOrWhiteSpace(t.Id) ? t.Id : SongKey(t);
                if (dedupeKey.Length > 0 && !seen.Add(dedupeKey)) continue;
                list.Add(t);
            }
        }
        if (list.Count == 0) return new BulkDownloadResult();

        if (_settings.Settings.OfflineMode)
        {
            _notifications.Warning("Çevrimdışı mod açık", "İndirme yapmak için Ayarlar > İndirme bölümünden çevrimdışı modu kapat.");
            return new BulkDownloadResult { Total = list.Count, Offline = true };
        }

        int queued = 0, alreadyDownloaded = 0, alreadyQueued = 0, notDownloadable = 0;
        foreach (var track in list)
        {
            if (!track.CanBeDownloaded)
            {
                notDownloadable++;
                continue;
            }
            if (GetDownloadedPath(track) != null)
            {
                alreadyDownloaded++;
                continue;
            }

            var key = SongKey(track);
            var duplicate = false;
            lock (_indexLock)
            {
                foreach (var i in Items)
                {
                    if (i.Status == DownloadStatus.Completed && i.FilePath != null && File.Exists(i.FilePath) &&
                        string.Equals(i.Track.Id, track.Id, StringComparison.Ordinal))
                    {
                        alreadyDownloaded++;
                        duplicate = true;
                        break;
                    }
                    if (i.IsActive &&
                        (string.Equals(i.Track.Id, track.Id, StringComparison.Ordinal) ||
                         (key.Length > 0 && string.Equals(SongKey(i.Track), key, StringComparison.Ordinal))))
                    {
                        alreadyQueued++;
                        duplicate = true;
                        break;
                    }
                }
            }
            if (duplicate) continue;

            var item = new DownloadItem { Track = track.Clone(), Status = DownloadStatus.Queued, StatusText = "Sırada" };
            Items.Insert(0, item);
            _pending.Enqueue(item);
            track.IsDownloading = true;
            track.DownloadProgress = 0;
            queued++;
        }

        var result = new BulkDownloadResult
        {
            Total = list.Count,
            Queued = queued,
            AlreadyDownloaded = alreadyDownloaded,
            AlreadyQueued = alreadyQueued,
            NotDownloadable = notDownloadable
        };

        if (queued > 0)
        {
            var parts = new List<string> { Loc.F("queue_added_fmt", queued) };
            if (alreadyDownloaded > 0) parts.Add(Loc.F("already_downloaded_fmt", alreadyDownloaded));
            if (alreadyQueued > 0) parts.Add(Loc.F("already_queued_fmt", alreadyQueued));
            if (notDownloadable > 0) parts.Add(Loc.F("not_downloadable_fmt", notDownloadable));
            _notifications.Success("İndirme kuyruğa alındı", string.Join(" · ", parts));
            Changed?.Invoke(this, EventArgs.Empty);
            Pump();
        }
        else
        {
            var detail = alreadyDownloaded == list.Count
                ? "Tüm parçalar zaten indirilmiş."
                : alreadyQueued > 0 && alreadyQueued + alreadyDownloaded + notDownloadable == list.Count
                    ? "Parçalar zaten indirme kuyruğunda."
                    : "İndirilebilir yeni parça yok.";
            _notifications.Info("İndirilecek yeni parça yok", detail);
        }
        return result;
    }

    private void Pump()
    {
        while (_active < MaxConcurrent && _pending.Count > 0)
        {
            var item = _pending.Dequeue();
            if (item.Status != DownloadStatus.Queued) continue;
            _active++;
            _ = Task.Run(() => ProcessAsync(item));
        }
    }

    private async Task ProcessAsync(DownloadItem item)
    {
        var cts = new CancellationTokenSource();
        lock (_running) _running[item.Id] = cts;
        var ct = cts.Token;
        var track = item.Track;
        string? savedPath = null;
        string? error = null;
        bool canceled = false;

        try
        {
            const int maxAttempts = 3;
            Exception? lastError = null;
            List<(IMusicService Service, Track Track)>? candidates = null;
            var folder = string.IsNullOrWhiteSpace(_settings.Settings.DownloadFolder)
                ? AppPaths.DefaultDownloadDir
                : _settings.Settings.DownloadFolder;
            Directory.CreateDirectory(folder);

            for (var attempt = 1; attempt <= maxAttempts && savedPath == null; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var attemptNo = attempt;
                OnUi(() =>
                {
                    item.Status = DownloadStatus.Downloading;
                    item.Progress = 0;
                    item.Error = null;
                    item.StatusText = attemptNo == 1 ? Loc.Tr("İndiriliyor…") : Loc.F("status_retry_fmt", attemptNo, maxAttempts);
                });

                try
                {
                    // Parça kendi kaynağından indirilemiyorsa (Spotify, Apple, SoundCloud kısıtı vb.)
                    // indirilebilir kaynaklarda (YouTube Music → SoundCloud) en iyi eşleşmeleri sırayla dene.
                    candidates ??= await ResolveDownloadSourcesAsync(track, ct).ConfigureAwait(false);
                    lastError = null;

                    foreach (var (service, sourceTrack) in candidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        OnUi(() =>
                        {
                            item.Status = DownloadStatus.Downloading;
                            item.StatusText = service.Id == "ytmusic"
                                ? (attemptNo == 1 ? Loc.T("status_downloading_hq") : Loc.F("status_retry_fmt", attemptNo, maxAttempts))
                                : (attemptNo == 1 ? Loc.Tr("İndiriliyor…") : Loc.F("status_retry_fmt", attemptNo, maxAttempts));
                            item.Error = null;
                        });

                        string? ffmpeg = null;
                        if (service.Id == "ytmusic" && _settings.Settings.ConvertYouTubeToMp3)
                            ffmpeg = FfmpegLocator.Find(string.IsNullOrWhiteSpace(_settings.Settings.FfmpegPath) ? null : _settings.Settings.FfmpegPath);

                        // İlerleme: 0-90 arası indirme, sonrası dönüştürme/sonlandırma
                        var progress = new UiProgress(this, p =>
                        {
                            if (ffmpeg != null && p >= 90)
                            {
                                if (item.Status != DownloadStatus.Converting)
                                {
                                    item.Status = DownloadStatus.Converting;
                                    item.StatusText = "MP3'e dönüştürülüyor…";
                                }
                                item.Progress = Math.Max(item.Progress, 90);
                            }
                            else
                            {
                                var value = ffmpeg != null ? Math.Clamp(p, 0, 100) * 0.9 : Math.Clamp(p, 0, 100);
                                if (value > item.Progress) item.Progress = value;
                            }
                            item.Track.DownloadProgress = item.Progress;
                            Changed?.Invoke(this, EventArgs.Empty);
                        });

                        try
                        {
                            var path = await service.DownloadAsync(sourceTrack, folder, ffmpeg, progress, ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested)
                            {
                                // İptal isteği işlem bittikten hemen sonra gelmiş olabilir; dosyayı temizle
                                try { if (File.Exists(path)) File.Delete(path); } catch { }
                                canceled = true;
                                break;
                            }
                            savedPath = path;
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            lastError = ex;
                            OnUi(() => { item.Progress = 0; item.Track.DownloadProgress = 0; });
                        }
                    }

                    if (savedPath == null && !canceled)
                        throw lastError ?? new InvalidOperationException("Bu parça için indirilebilir bir kaynak/eşleşme bulunamadı.");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < maxAttempts)
                    {
                        OnUi(() =>
                        {
                            item.Progress = 0;
                            item.Track.DownloadProgress = 0;
                            item.StatusText = $"Yeniden deneniyor ({attemptNo + 1}/{maxAttempts})…";
                        });
                        await Task.Delay(900 * attempt, ct).ConfigureAwait(false);
                    }
                }
            }

            if (savedPath == null && !canceled)
                throw lastError ?? new InvalidOperationException("Bu parça için indirilebilir bir kaynak/eşleşme bulunamadı.");
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
        }

        lock (_running) _running.Remove(item.Id);

        OnUi(() =>
        {
            if (canceled || error != null)
            {
                item.Track.IsDownloading = false;
                if (canceled)
                {
                    item.Status = DownloadStatus.Canceled;
                    item.StatusText = "İptal edildi";
                }
                else
                {
                    item.Status = DownloadStatus.Failed;
                    item.StatusText = "Başarısız";
                    item.Error = error;
                    try
                    {
                        _notifications.Error("İndirme başarısız",
                            Loc.F("download_failed_msg_fmt", track.DisplayArtist, track.Title, error));
                    }
                    catch { }
                }
            }
            else if (!string.IsNullOrEmpty(savedPath))
            {
                item.Status = DownloadStatus.Completed;
                item.Progress = 100;
                item.StatusText = "Tamamlandı";
                item.FilePath = savedPath;
                item.Track.IsDownloading = false;
                item.Track.IsDownloaded = true;
                item.Track.DownloadProgress = 100;
                try { RegisterDownloaded(track, savedPath!); }
                catch { }
                _notifications.Success("İndirme tamamlandı", $"{track.DisplayArtist} — {track.Title}");
            }
            Changed?.Invoke(this, EventArgs.Empty);
            _active = Math.Max(0, _active - 1);
            Pump();
        });
    }

    /// <summary>
    /// İndirme için denenecek kaynak/aday listesi: parçanın kendi servisi indirebiliyorsa ilk sırada o,
    /// ardından eşleşme sırasındaki (YouTube Music → SoundCloud…) en iyi indirilebilir adaylar gelir.
    /// </summary>
    private async Task<List<(IMusicService Service, Track Track)>> ResolveDownloadSourcesAsync(Track track, CancellationToken ct)
    {
        var result = new List<(IMusicService Service, Track Track)>();
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_settings.IsServiceEnabled(track.SourceId) &&
            _services.TryGetValue(track.SourceId, out var primary) && primary.CanDownloadTrack(track))
        {
            result.Add((primary, track));
            tried.Add(track.SourceId);
        }

        var query = PlayerViewModel.BuildFallbackQuery(track);
        if (!string.IsNullOrWhiteSpace(query))
        {
            foreach (var id in PlayerViewModel.FallbackOrder(track.SourceId))
            {
                if (tried.Contains(id)) continue;
                if (!_settings.IsServiceEnabled(id)) continue;
                if (!_services.TryGetValue(id, out var candidateSvc) || !candidateSvc.CanDownload) continue;
                tried.Add(id);

                IReadOnlyList<Track> candidates;
                try { candidates = await candidateSvc.SearchAsync(query, 5, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { continue; }

                var ranked = candidates
                    .Where(c => candidateSvc.CanDownloadTrack(c))
                    .Select(c => (Track: c, Score: PlayerViewModel.MatchScore(track, c)))
                    .Where(x => x.Score >= 2.0)
                    .OrderByDescending(x => x.Score)
                    .Take(3)
                    .ToList();
                foreach (var (candidate, _) in ranked)
                    result.Add((candidateSvc, candidate));
            }
        }

        if (result.Count == 0)
            throw new InvalidOperationException("Bu parça için indirilebilir bir kaynak/eşleşme bulunamadı.");
        return result;
    }

    private void RegisterDownloaded(Track original, string path)
    {
        lock (_indexLock)
        {
            _completedPaths[original.Id] = path;
            AddDownloadedIndexLocked(original, path);
        }
        original.IsDownloaded = true;

        var localTrack = _local?.AddFile(path, original.SourceId);
        if (localTrack != null)
        {
            localTrack.Title = original.Title;
            localTrack.Artist = original.Artist;
            localTrack.Album = original.Album;
            if (string.IsNullOrWhiteSpace(localTrack.ArtworkUrl)) localTrack.ArtworkUrl = original.ArtworkUrl;
            localTrack.SourceId = "download";
            localTrack.Downloadable = false;
            localTrack.Extra = original.Id;
            localTrack.IsDownloaded = true;
            localTrack.IsDownloading = false;
            _library.AddDownloaded(localTrack);
        }
        else
        {
            var copy = original.Clone();
            copy.Id = "download:" + path.ToLowerInvariant();
            copy.SourceId = "download";
            copy.LocalFilePath = path;
            copy.Downloadable = false;
            copy.Extra = original.Id;
            copy.IsDownloaded = true;
            _library.AddDownloaded(copy);
        }
    }

    private static string Describe(Exception ex)
    {
        var msg = ex.Message;
        if (ex is AggregateException agg && agg.InnerException != null) msg = agg.InnerException.Message;
        if (string.IsNullOrWhiteSpace(msg)) msg = "Bilinmeyen bir hata oluştu.";
        if (msg.Length > 220) msg = msg[..220] + "…";
        return msg;
    }

    public void Cancel(DownloadItem item)
    {
        if (item == null) return;
        var wasPending = item.Status == DownloadStatus.Queued;
        CancellationTokenSource? cts;
        lock (_running) _running.TryGetValue(item.Id, out cts);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        else if (wasPending)
        {
            item.Status = DownloadStatus.Canceled;
            item.StatusText = "İptal edildi";
            item.Track.IsDownloading = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Retry(DownloadItem item)
    {
        if (item == null || !item.CanRetry) return;
        item.Status = DownloadStatus.Queued;
        item.StatusText = "Sırada";
        item.Progress = 0;
        item.Error = null;
        item.FilePath = null;
        _pending.Enqueue(item);
        Changed?.Invoke(this, EventArgs.Empty);
        Pump();
    }

    public void Remove(DownloadItem item)
    {
        if (item == null) return;
        if (item.IsActive)
        {
            Cancel(item);
            CancellationTokenSource? cts;
            lock (_running) _running.TryGetValue(item.Id, out cts);
            if (cts != null) return; // iptal tamamlanınca öğe kaldırılabilir
        }
        Items.Remove(item);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>İlerleme bildirimlerini UI iş parçacığına taşır.</summary>
    private sealed class UiProgress : IProgress<double>
    {
        private readonly DownloadManager _owner;
        private readonly Action<double> _handler;
        public UiProgress(DownloadManager owner, Action<double> handler)
        {
            _owner = owner;
            _handler = handler;
        }
        public void Report(double value) => _owner.OnUi(() => _handler(value));
    }

    public void ClearCompleted()
    {
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            var s = Items[i].Status;
            if (s is DownloadStatus.Completed or DownloadStatus.Canceled or DownloadStatus.Failed)
                Items.RemoveAt(i);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static void OpenInExplorer(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return;
            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                else if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                return;
            }
            var target = File.Exists(path) ? (Path.GetDirectoryName(path) ?? path) : path;
            if (!Directory.Exists(target)) return;
            if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{target}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{target}\"") { UseShellExecute = false });
        }
        catch { }
    }
}
