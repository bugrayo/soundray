using System.IO;
using System.Text.Json;
using SoundRay.Models;
using SoundRay.Services.Platforms;

namespace SoundRay.Services;

public class LibraryData
{
    public List<Track> Favorites { get; set; } = new();
    public List<Track> Recent { get; set; } = new();
    public List<Track> Downloads { get; set; } = new();
    public List<LibraryPlaylist> Playlists { get; set; } = new();
    public List<string> Folders { get; set; } = new();
    public List<PlayRecord> Plays { get; set; } = new();
    public DateTimeOffset? LastScan { get; set; }
}

/// <summary>Kitaplığa eklenmiş çalma listesi (kaynak bilgisi arayüzde gösterilmez).</summary>
public class LibraryPlaylist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    /// <summary>Yalnızca aynı listenin tekrar eklenmesini engellemek için iç kimlik.</summary>
    public string? OriginKey { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<Track> Tracks { get; set; } = new();
}

/// <summary>
/// Favoriler, son çalınanlar, indirilenler, yerel klasörler ve dinleme geçmişini yönetir/persist eder.
/// </summary>
public class LibraryService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly LocalMusicService _local;
    private readonly SettingsService _settings;
    private readonly string _file;
    private readonly object _ioLock = new();

    public LibraryData Data { get; private set; } = new();
    public IReadOnlyList<Track> Favorites => Data.Favorites;
    public IReadOnlyList<Track> Recent => Data.Recent;
    public IReadOnlyList<Track> Downloads => Data.Downloads;
    public IReadOnlyList<LibraryPlaylist> Playlists => Data.Playlists;
    public IReadOnlyList<string> Folders => Data.Folders;
    public IReadOnlyList<PlayRecord> Plays => Data.Plays;

    public bool IsScanning { get; private set; }
    public event EventHandler? Changed;
    public event EventHandler? ScanStateChanged;

    public LibraryService(LocalMusicService local, SettingsService settings)
    {
        _local = local;
        _settings = settings;
        AppPaths.EnsureCreated();
        _file = Path.Combine(AppPaths.DataDir, "library.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_file))
                Data = JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(_file)) ?? new LibraryData();
        }
        catch { Data = new LibraryData(); }

        Data.Favorites ??= new();
        Data.Recent ??= new();
        Data.Downloads ??= new();
        Data.Playlists ??= new();
        Data.Folders ??= new();
        Data.Plays ??= new();
        foreach (var p in Data.Playlists) p.Tracks ??= new();
        foreach (var f in Data.Favorites) f.IsFavorite = true;
    }

    private int _saveScheduled;

    /// <summary>Kitaplığı arayüzü bloklamadan kısa bir gecikmeyle arka planda yazar.</summary>
    public void Save()
    {
        if (Interlocked.Exchange(ref _saveScheduled, 1) == 0)
            _ = SaveSoonAsync();
    }

    private async Task SaveSoonAsync()
    {
        try { await Task.Delay(280).ConfigureAwait(false); }
        finally { Interlocked.Exchange(ref _saveScheduled, 0); }
        SaveNow();
    }

    /// <summary>Kitaplığı hemen diske yazar (uygulama kapanırken ve kritik değişikliklerde).</summary>
    public void SaveNow()
    {
        lock (_ioLock)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(AppPaths.DataDir);
                    var json = JsonSerializer.Serialize(Data, JsonOptions);
                    var tmp = _file + ".tmp";
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, _file, overwrite: true);
                    return;
                }
                catch (InvalidOperationException) when (attempt < 3)
                {
                    Thread.Sleep(20); // eşzamanlı liste değişikliği; kısa süre sonra tekrar dene
                }
                catch { return; }
            }
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public bool IsFavorite(string? id)
        => !string.IsNullOrEmpty(id) && Data.Favorites.Any(t => t.Id == id);

    /// <summary>Listelerdeki kopya parçaların favori işaretlerini kitaplıkla eşitler.</summary>
    public void SyncFlags(IEnumerable<Track>? tracks)
    {
        if (tracks == null) return;
        var ids = new HashSet<string>(Data.Favorites.Select(t => t.Id), StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            if (t == null) continue;
            t.IsFavorite = ids.Contains(t.Id);
        }
    }

    /// <summary>Favori durumunu değiştirir; yeni durumu döndürür.</summary>
    public bool ToggleFavorite(Track track)
    {
        if (track == null || string.IsNullOrEmpty(track.Id)) return false;
        var existing = Data.Favorites.FirstOrDefault(t => t.Id == track.Id);
        bool nowFavorite;
        if (existing != null)
        {
            Data.Favorites.Remove(existing);
            nowFavorite = false;
        }
        else
        {
            var copy = track.Clone();
            copy.IsFavorite = true;
            copy.AddedAt = DateTimeOffset.UtcNow;
            Data.Favorites.Insert(0, copy);
            nowFavorite = true;
        }
        track.IsFavorite = nowFavorite;
        Save();
        RaiseChanged();
        return nowFavorite;
    }

    public void AddRecent(Track track)
    {
        if (track == null || string.IsNullOrEmpty(track.Id)) return;
        Data.Recent.RemoveAll(t => t.Id == track.Id);
        var copy = track.Clone();
        copy.AddedAt = DateTimeOffset.UtcNow;
        copy.IsFavorite = IsFavorite(copy.Id);
        Data.Recent.Insert(0, copy);
        if (Data.Recent.Count > 24) Data.Recent.RemoveRange(24, Data.Recent.Count - 24);
        Save();
        RaiseChanged();
    }

    public void RecordPlay(Track track, double seconds)
    {
        if (track == null || seconds < 3) return;
        Data.Plays.Add(new PlayRecord
        {
            TrackId = track.Id,
            Title = track.Title,
            Artist = track.DisplayArtist,
            SourceId = track.SourceId,
            PlayedAt = DateTimeOffset.UtcNow,
            Seconds = seconds
        });
        if (Data.Plays.Count > 4000) Data.Plays.RemoveRange(0, Data.Plays.Count - 4000);
        Save();
        RaiseChanged();
    }

    public void AddDownloaded(Track track)
    {
        if (track == null || string.IsNullOrEmpty(track.Id)) return;
        Data.Downloads.RemoveAll(t => t.Id == track.Id);
        var copy = track.Clone();
        copy.AddedAt = DateTimeOffset.UtcNow;
        Data.Downloads.Insert(0, copy);
        if (Data.Downloads.Count > 400) Data.Downloads.RemoveRange(400, Data.Downloads.Count - 400);
        Save();
        RaiseChanged();
    }

    /// <summary>İndirilenler listesinden ve kitaplıktan bir kaydı kaldırır (dosya silme işi çağırana aittir).</summary>
    public void RemoveDownloaded(string? originalTrackId, string? filePath)
    {
        var removed = Data.Downloads.RemoveAll(t =>
            (!string.IsNullOrWhiteSpace(originalTrackId) &&
                (string.Equals(t.Id, originalTrackId, StringComparison.Ordinal) ||
                 string.Equals(t.Extra, originalTrackId, StringComparison.Ordinal))) ||
            (!string.IsNullOrWhiteSpace(filePath) &&
                string.Equals(t.LocalFilePath, filePath, StringComparison.OrdinalIgnoreCase)));
        if (removed == 0) return;
        Save();
        RaiseChanged();
    }

    // ---------------- Kitaplık listeleri ----------------

    public LibraryPlaylist? FindPlaylistByOrigin(string? originKey)
    {
        if (string.IsNullOrWhiteSpace(originKey)) return null;
        return Data.Playlists.FirstOrDefault(p => string.Equals(p.OriginKey, originKey, StringComparison.OrdinalIgnoreCase));
    }

    public LibraryPlaylist? FindPlaylist(string id)
        => Data.Playlists.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>Bir çalma listesini kitaplığa ekler (ya da aynı kaynaktan eklenmişse içeriğini tazeler).</summary>
    public LibraryPlaylist AddPlaylist(string name, string? artworkUrl, IEnumerable<Track> tracks, string? originKey = null)
    {
        var list = tracks.Where(t => t != null).Select(t =>
        {
            var c = t.Clone();
            c.IsCurrent = false;
            c.AddedAt = DateTimeOffset.UtcNow;
            return c;
        }).ToList();
        SyncFlags(list);

        var existing = FindPlaylistByOrigin(originKey);
        if (existing != null)
        {
            existing.Name = string.IsNullOrWhiteSpace(name) ? existing.Name : name;
            existing.ArtworkUrl = string.IsNullOrWhiteSpace(artworkUrl) ? existing.ArtworkUrl : artworkUrl;
            existing.Tracks = list;
        }
        else
        {
            existing = new LibraryPlaylist
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Çalma Listesi" : name,
                ArtworkUrl = string.IsNullOrWhiteSpace(artworkUrl) ? null : artworkUrl,
                OriginKey = string.IsNullOrWhiteSpace(originKey) ? null : originKey,
                Tracks = list
            };
            Data.Playlists.Insert(0, existing);
        }
        Save();
        RaiseChanged();
        return existing;
    }

    public bool RemovePlaylist(string id)
    {
        var removed = Data.Playlists.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal)) > 0;
        if (!removed) return false;
        Save();
        RaiseChanged();
        return true;
    }

    public bool RenamePlaylist(string id, string name)
    {
        var p = FindPlaylist(id);
        if (p == null || string.IsNullOrWhiteSpace(name)) return false;
        p.Name = name.Trim();
        Save();
        RaiseChanged();
        return true;
    }

    public bool RemoveTrackFromPlaylist(string playlistId, Track track)
    {
        var p = FindPlaylist(playlistId);
        if (p == null || track == null) return false;
        var removed = p.Tracks.RemoveAll(t => string.Equals(t.Id, track.Id, StringComparison.Ordinal)) > 0;
        if (!removed) return false;
        Save();
        RaiseChanged();
        return true;
    }

    // ---------------- Klasörler / tarama ----------------

    public async Task AddFolderAsync(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        var full = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (!Data.Folders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
            Data.Folders.Add(full);
        Save();
        RaiseChanged();
        await RescanAsync().ConfigureAwait(false);
    }

    public void RemoveFolder(string folder)
    {
        var full = folder;
        try { full = Path.GetFullPath(folder).TrimEnd('\\', '/'); } catch { }
        Data.Folders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(f, full, StringComparison.OrdinalIgnoreCase));
        _local.RemoveFolderTracks(Data.Folders);
        Save();
        RaiseChanged();
    }

    public async Task RescanAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (IsScanning) return;
        IsScanning = true;
        ScanStateChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            var list = Data.Folders.ToList();
            if (list.Count == 0)
            {
                await _local.ScanAsync(Array.Empty<string>(), null, ct).ConfigureAwait(false);
            }
            else
            {
                var tracks = await _local.ScanAsync(list, progress, ct).ConfigureAwait(false);
                SyncFlags(tracks);
            }
            Data.LastScan = DateTimeOffset.UtcNow;
            Save();
        }
        finally
        {
            IsScanning = false;
            ScanStateChanged?.Invoke(this, EventArgs.Empty);
            RaiseChanged();
        }
    }

    /// <summary>Uygulama açılışında kayıtlı klasörleri arka planda tarar.</summary>
    public async Task InitializeAsync()
    {
        if (Data.Folders.Count > 0)
        {
            try { await RescanAsync().ConfigureAwait(false); }
            catch { }
        }
    }
}
