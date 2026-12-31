using SoundRay.Models;

namespace SoundRay.Services.Platforms;

/// <summary>
/// Tüm müzik kaynaklarının (Spotify, Apple Music, YouTube Music, SoundCloud, Internet Archive, Radyo, Yerel) ortak arayüzü.
/// </summary>
public interface IMusicService
{
    string Id { get; }
    string Name { get; }
    /// <summary>Segoe Fluent Icons glifi.</summary>
    string Glyph { get; }
    /// <summary>Marka rengi (#RRGGBB).</summary>
    string BrandColor { get; }
    string Tagline { get; }
    string Description { get; }

    bool IsReady { get; }
    string StatusText { get; }
    /// <summary>Bu kaynak indirme destekliyor mu (genel).</summary>
    bool CanDownload { get; }
    /// <summary>Kullanıcıdan anahtar/hesap ister mi (Servisler ekranında "Kurulum" gösterilir).</summary>
    bool RequiresSetup { get; }

    event EventHandler? StateChanged;

    Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default);

    /// <summary>Parçayı oynatılabilir bir akışa çevirir. Doğrudan oynatılamıyorsa null döner.</summary>
    Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default);

    /// <summary>
    /// Uygulama içinde oynatılamayan parçayı harici oynatıcıda başlatmayı dener (ör. Spotify Connect).
    /// Başarılıysa kullanıcıya gösterilecek kısa bir mesaj döner; aksi halde null.
    /// </summary>
    Task<string?> TryPlayExternallyAsync(Track track, CancellationToken ct = default);

    /// <summary>Uygulama içinden Spotify'da aç vb. harici açma.</summary>
    Task OpenExternallyAsync(Track track);

    bool CanDownloadTrack(Track track);

    Task<string> DownloadAsync(Track track, string directory, string? ffmpegPath,
        IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>Bu kaynak çalma listeleri / listeler sunuyor mu?</summary>
    bool SupportsPlaylists => false;

    Task<IReadOnlyList<PlaylistSection>> GetPlaylistSectionsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PlaylistSection>>(Array.Empty<PlaylistSection>());

    Task<PlaylistInfo?> GetPlaylistAsync(string playlistIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<PlaylistInfo?>(null);

    Task<IReadOnlyList<PlaylistInfo>> SearchPlaylistsAsync(string query, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PlaylistInfo>>(Array.Empty<PlaylistInfo>());

    Task<bool> AddTrackToPlaylistAsync(string playlistId, Track track, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> RemoveTrackFromPlaylistAsync(string playlistId, string trackUriOrId, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<PlaylistInfo?> CreatePlaylistAsync(string name, string? description = null, bool publicVisible = false, CancellationToken ct = default)
        => Task.FromResult<PlaylistInfo?>(null);

    Task<bool> DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<IReadOnlyList<Track>> GetPlaylistTracksAsync(string playlistIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());

    Task<bool> RenamePlaylistAsync(string playlistId, string newName, CancellationToken ct = default)
        => Task.FromResult(false);

    // ---------------------------------------------------------------- albümler ve sanatçılar
    Task<IReadOnlyList<AlbumInfo>> SearchAlbumsAsync(string query, int limit = 12, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AlbumInfo>>(Array.Empty<AlbumInfo>());
    Task<AlbumInfo?> GetAlbumAsync(string albumIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<AlbumInfo?>(null);
    Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());
    Task<IReadOnlyList<ArtistInfo>> SearchArtistsAsync(string query, int limit = 12, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ArtistInfo>>(Array.Empty<ArtistInfo>());
    Task<ArtistInfo?> GetArtistAsync(string artistIdOrUrl, CancellationToken ct = default)
        => Task.FromResult<ArtistInfo?>(null);
    Task<IReadOnlyList<Track>> GetArtistTopTracksAsync(string artistIdOrUrl, int limit = 10, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());
    Task<IReadOnlyList<AlbumInfo>> GetArtistAlbumsAsync(string artistIdOrUrl, int limit = 12, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AlbumInfo>>(Array.Empty<AlbumInfo>());
}
