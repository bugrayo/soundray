using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TagLib;
using SoundRay.Models;

namespace SoundRay.Services.Platforms;

/// <summary>
/// Bilgisayardaki ses dosyalarını tarar (TagLibSharp ile etiket, süre ve gömülü kapak resmi okur),
/// arar ve oynatılabilir yerel akışa çevirir.
/// </summary>
public class LocalMusicService : MusicServiceBase
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".wav", ".wma"
    };

    private volatile IReadOnlyList<Track> _tracks = Array.Empty<Track>();

    public override string Id => "local";
    public override string Name => "Yerel Müzik";
    public override string Glyph => "\uE8B7";
    public override string BrandColor => "#A78BFA";
    public override string Tagline => "Bilgisayarındaki müzikler";
    public override string Description =>
        "Bilgisayarınızdaki MP3, FLAC, M4A, OGG, OPUS, WAV ve WMA dosyalarını tarar; albüm kapağı, sanatçı ve süre bilgilerini etiketlerden okur. İnternet gerektirmez.";
    public override bool IsReady => true;
    public override string StatusText => _tracks.Count > 0 ? Loc.F("local_tracks_scanned_fmt", _tracks.Count) : Loc.Tr("Klasör ekleyin");
    public override bool CanDownload => false;
    public override bool RequiresSetup => false;

    public IReadOnlyList<Track> ScannedTracks => _tracks;

    public override Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());
        var terms = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        IReadOnlyList<Track> result = _tracks
            .Where(t => terms.All(term => t.SearchKey.Contains(term)))
            .Take(limit)
            .ToList();
        return Task.FromResult(result);
    }

    public override Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && System.IO.File.Exists(track.LocalFilePath))
            return Task.FromResult<StreamInfo?>(new StreamInfo(track.LocalFilePath, IsLocal: true));
        return Task.FromResult<StreamInfo?>(null);
    }

    public override Task OpenExternallyAsync(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && System.IO.File.Exists(track.LocalFilePath))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{track.LocalFilePath}\"") { UseShellExecute = true }); }
            catch { }
        }
        return Task.CompletedTask;
    }

    public override bool CanDownloadTrack(Track track) => false;

    public override Task<string> DownloadAsync(Track track, string directory, string? ffmpegPath,
        IProgress<double>? progress = null, CancellationToken ct = default)
        => throw new NotSupportedException("Yerel dosyalar zaten bilgisayarınızda.");

    /// <summary>Verilen klasörleri tarar ve parça listesini günceller.</summary>
    public async Task<IReadOnlyList<Track>> ScanAsync(IReadOnlyList<string> folders, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var files = new List<string>();
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
            try
            {
                files.AddRange(Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                    .Where(f => AudioExtensions.Contains(Path.GetExtension(f))
                                && !Path.GetFileName(f).StartsWith('.')));
            }
            catch { /* erişilemeyen klasörleri atla */ }
        }

        var result = new ConcurrentBag<Track>();
        var done = 0;
        try
        {
            await Task.Run(() =>
            {
                Parallel.ForEach(files, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                    CancellationToken = ct
                }, file =>
                {
                    ct.ThrowIfCancellationRequested();
                    var track = ReadTrack(file);
                    if (track != null) result.Add(track);
                    var n = Interlocked.Increment(ref done);
                    if (n % 15 == 0) progress?.Report(Loc.F("scan_progress_fmt", n, files.Count));
                });
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return _tracks;
        }

        var ordered = result
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(t => t.DisplayArtist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _tracks = ordered;
        RaiseStateChanged();
        return ordered;
    }

    /// <summary>Tek bir dosyayı kitaplığa ekler (ör. yeni indirilen parça). Kaynak "download" olarak işaretlenir.</summary>
    public Track? AddFile(string path, string? originSourceId = null)
    {
        var track = ReadTrack(path);
        if (track == null) return null;
        track.SourceId = originSourceId != null ? "download" : "local";
        track.Title = string.IsNullOrWhiteSpace(track.Title) ? Path.GetFileNameWithoutExtension(path) : track.Title;
        track.Duration = track.Duration;
        var list = _tracks.ToList();
        list.RemoveAll(t => t.Id == track.Id);
        list.Insert(0, track);
        _tracks = list;
        RaiseStateChanged();
        return track;
    }

    /// <summary>Bir dosyayı yerel parça listesinden çıkarır (ör. indirmesi silindiğinde).</summary>
    public void RemoveFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            var list = _tracks.ToList();
            var removed = list.RemoveAll(t =>
                string.Equals(t.LocalFilePath, full, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.Id, "local:" + full.ToLowerInvariant(), StringComparison.Ordinal));
            if (removed == 0) return;
            _tracks = list;
            RaiseStateChanged();
        }
        catch { }
    }

    /// <summary>Kaldırılan klasörlere ait taranmış parçaları listeden çıkarır.</summary>
    public void RemoveFolderTracks(IReadOnlyList<string> remainingFolders)
    {
        _tracks = _tracks.Where(t => t.SourceId == "download" ||
            remainingFolders.Any(f => !string.IsNullOrEmpty(t.LocalFilePath) &&
                t.LocalFilePath!.StartsWith(f.TrimEnd('\\') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        RaiseStateChanged();
    }

    private static Track? ReadTrack(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (info.Length < 20_000) return null; // çok küçük dosyalar (bildirim sesleri vb.)

            var fileName = Path.GetFileNameWithoutExtension(file);
            string title = fileName;
            string artist = Loc.Tr("Bilinmeyen sanatçı");
            string album = Path.GetFileName(Path.GetDirectoryName(file) ?? string.Empty);
            TimeSpan duration = TimeSpan.Zero;
            string? artPath = null;

            try
            {
                using var tagFile = TagLib.File.Create(file);
                var tag = tagFile.Tag;
                duration = tagFile.Properties?.Duration ?? TimeSpan.Zero;

                if (!string.IsNullOrWhiteSpace(tag.Title)) title = tag.Title.Trim();
                var performer = !string.IsNullOrWhiteSpace(tag.FirstPerformer)
                    ? tag.FirstPerformer
                    : tag.FirstAlbumArtist;
                if (!string.IsNullOrWhiteSpace(performer)) artist = performer.Trim();
                if (!string.IsNullOrWhiteSpace(tag.Album)) album = tag.Album.Trim();

                if (duration > TimeSpan.Zero && duration < TimeSpan.FromSeconds(2)) return null;

                var picture = tag.Pictures?.FirstOrDefault(p => p.Data != null && p.Data.Count > 0);
                if (picture != null)
                {
                    var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(file.ToLowerInvariant())))[..16];
                    var ext = picture.MimeType?.Contains("png", StringComparison.OrdinalIgnoreCase) == true ? "png" : "jpg";
                    var target = Path.Combine(AppPaths.ArtCacheDir, $"local_{hash}.{ext}");
                    if (!System.IO.File.Exists(target))
                    {
                        Directory.CreateDirectory(AppPaths.ArtCacheDir);
                        var pictureBytes = picture.Data.ToArray();
                        using var fs = System.IO.File.Create(target);
                        fs.Write(pictureBytes, 0, pictureBytes.Length);
                    }
                    artPath = target;
                }
            }
            catch
            {
                // Etiket okunamadıysa dosya adından tahmin et
                if (fileName.Contains(" - "))
                {
                    var parts = fileName.Split(" - ", 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2)
                    {
                        artist = parts[0];
                        title = parts[1];
                    }
                }
            }

            return new Track
            {
                Id = "local:" + Path.GetFullPath(file).ToLowerInvariant(),
                Title = title,
                Artist = artist,
                Album = album,
                Duration = duration,
                SourceId = "local",
                LocalFilePath = Path.GetFullPath(file),
                LocalArtworkPath = artPath,
                SourceUrl = null,
                Downloadable = false,
                AddedAt = info.CreationTimeUtc
            };
        }
        catch
        {
            return null;
        }
    }
}
