using System.Diagnostics;
using SoundRay.Models;

namespace SoundRay.Services.Platforms;

public abstract class MusicServiceBase : IMusicService
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Glyph { get; }
    public abstract string BrandColor { get; }
    public virtual string Tagline => string.Empty;
    public virtual string Description => string.Empty;

    public virtual bool IsReady => true;
    public virtual string StatusText => "Hazır";
    public virtual bool CanDownload => true;
    public virtual bool RequiresSetup => false;

    public event EventHandler? StateChanged;
    protected void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public abstract Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default);
    public abstract Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default);

    public virtual Task<string?> TryPlayExternallyAsync(Track track, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    public virtual Task OpenExternallyAsync(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.SourceUrl))
            OpenUrl(track.SourceUrl);
        return Task.CompletedTask;
    }

    public virtual bool CanDownloadTrack(Track track) => CanDownload && track.Downloadable;

    public virtual async Task<string> DownloadAsync(Track track, string directory, string? ffmpegPath,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var stream = await ResolveStreamAsync(track, ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Bu parça için indirilebilir bir akış bulunamadı.");
        var ext = track.DownloadExtension ?? GuessExtension(stream.Url);
        var baseName = $"{track.DisplayArtist} - {track.Title}";
        if (track.IsPreview) baseName += " (önizleme)";
        return await SoundRayHttp.DownloadToFileAsync(stream.Url, directory, baseName, ext, progress, ct,
            stream.UserAgent, stream.Referer).ConfigureAwait(false);
    }

    public virtual bool SupportsPlaylists => false;

    public virtual Task<IReadOnlyList<PlaylistSection>> GetPlaylistSectionsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PlaylistSection>>(Array.Empty<PlaylistSection>());

    public virtual Task<PlaylistInfo?> GetPlaylistAsync(string playlistIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<PlaylistInfo?>(null);

    public virtual Task<IReadOnlyList<PlaylistInfo>> SearchPlaylistsAsync(string query, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PlaylistInfo>>(Array.Empty<PlaylistInfo>());

    public virtual Task<IReadOnlyList<Track>> GetPlaylistTracksAsync(string playlistIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());

    public virtual Task<PlaylistInfo?> CreatePlaylistAsync(string name, string? description = null,
        bool publicVisible = false, CancellationToken ct = default)
        => Task.FromResult<PlaylistInfo?>(null);

    public virtual Task<bool> RenamePlaylistAsync(string playlistId, string newName, CancellationToken ct = default)
        => Task.FromResult(false);

    public virtual Task<bool> DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
        => Task.FromResult(false);

    public virtual Task<bool> AddTrackToPlaylistAsync(string playlistId, Track track, CancellationToken ct = default)
        => Task.FromResult(false);

    public virtual Task<bool> RemoveTrackFromPlaylistAsync(string playlistId, string trackUriOrId, CancellationToken ct = default)
        => Task.FromResult(false);

    // ---------------------------------------------------------------- albümler ve sanatçılar
    public virtual Task<IReadOnlyList<AlbumInfo>> SearchAlbumsAsync(string query, int limit = 12, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AlbumInfo>>(Array.Empty<AlbumInfo>());

    public virtual Task<AlbumInfo?> GetAlbumAsync(string albumIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<AlbumInfo?>(null);

    public virtual Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());

    public virtual Task<IReadOnlyList<ArtistInfo>> SearchArtistsAsync(string query, int limit = 12, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ArtistInfo>>(Array.Empty<ArtistInfo>());

    public virtual Task<ArtistInfo?> GetArtistAsync(string artistIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<ArtistInfo?>(null);

    public virtual Task<IReadOnlyList<Track>> GetArtistTopTracksAsync(string artistIdOrUrl, int limit = 10, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());

    public virtual Task<IReadOnlyList<AlbumInfo>> GetArtistAlbumsAsync(string artistIdOrUrl, int limit = 12, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AlbumInfo>>(Array.Empty<AlbumInfo>());

    // ---------------------------------------------------------------- arama alaka filtresi
    /// <summary>Karşılaştırma için küçük harfe indirger, Türkçe/aksat işaretlerini sadeleştirir, noktalama atar.</summary>
    protected static string NormalizeForRelevance(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lower = text.ToLowerInvariant();
        var sb = new System.Text.StringBuilder(lower.Length);
        foreach (var ch in lower)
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

    /// <summary>Albüm adı, sanatçı veya yıl sorgudaki tüm anlamlı kelimeleri içermeli; sağlayıcının ilgisiz önerilerini eler.</summary>
    protected static bool AlbumMatchesQuery(AlbumInfo album, string query)
    {
        var tokens = NormalizeForRelevance(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return true;
        var hay = NormalizeForRelevance($"{album.Name} {album.Artist} {album.Year}");
        if (hay.Length == 0) return false;
        foreach (var tok in tokens)
        {
            if (!hay.Contains(tok, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>Sanatçı adı sorguyu içermeli ya da sorgu sanatçı adını içermeli ("Tarkan" ↔ "Tarkan Aslan").</summary>
    protected static bool ArtistMatchesQuery(string? name, string query)
    {
        var wanted = NormalizeForRelevance(query);
        if (wanted.Length == 0) return true;
        var candidate = NormalizeForRelevance(name);
        if (candidate.Length == 0) return false;
        if (candidate.Contains(wanted, StringComparison.Ordinal)) return true;
        if (wanted.Contains(candidate, StringComparison.Ordinal)) return true;
        var tokens = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 1)
        {
            foreach (var tok in tokens)
            {
                if (!candidate.Contains(tok, StringComparison.Ordinal)) return false;
            }
            return true;
        }
        return false;
    }

    protected static string GuessExtension(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (ext is "mp3" or "m4a" or "aac" or "ogg" or "oga" or "opus" or "flac" or "wav" or "webm")
                return ext;
        }
        catch { }
        return "mp3";
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}
