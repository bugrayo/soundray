using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoundRay.Models;
using SoundRay.Services;

namespace SoundRay.Services.Platforms;

public class SpotifyService : MusicServiceBase
{
    public const string RedirectUri = "http://127.0.0.1:5178/callback";

    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const string ApiBaseUrl = "https://api.spotify.com/v1";
    private const string Scopes =
        "user-read-private user-read-email user-read-playback-state user-modify-playback-state playlist-read-private playlist-read-collaborative playlist-modify-public playlist-modify-private user-library-read";
    private const string LibraryScope = "user-library-read";
    private const int CallbackPort = 5178;
    private const int InteractiveTimeoutSeconds = 180;
    private const int SearchPageSize = 10;
    private const int MaxSearchResults = 50;
    private static readonly char[] LineBreakChars = ['\r', '\n'];

    private readonly SettingsService _settings;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _appAccessToken;
    private DateTimeOffset _appTokenExpiry = DateTimeOffset.MinValue;
    private string? _appTokenClientId;
    private string? _appTokenClientSecret;

    public SpotifyService(SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    private AppSettings Settings => _settings.Settings;

    private bool HasAppCredentials =>
        !string.IsNullOrWhiteSpace(Settings.SpotifyClientId)
        && !string.IsNullOrWhiteSpace(Settings.SpotifyClientSecret);

    public override string Id => "spotify";

    public override string Name => "Spotify";

    public override string Glyph => "\uE8B1";

    public override string BrandColor => "#1DB954";

    public override string Tagline => "Kitaplık, listeler, arama ve sınırsız oynatma";

    public override string Description =>
        "Spotify kataloğunda arar, hesabınızın çalma listelerini ve beğenilen şarkılarını gösterir, listelerinizi düzenler. " +
        "Spotify parçaları Premium gerekmeden YouTube Music eşleşmesiyle uygulamada çalar; isterseniz Spotify'da da açılır.";

    public override bool RequiresSetup => true;

    public override bool CanDownload => false;

    public override bool SupportsPlaylists => true;

    public bool IsLoggedIn =>
        !string.IsNullOrEmpty(Settings.SpotifyRefreshToken)
        || (!string.IsNullOrEmpty(Settings.SpotifyAccessToken)
            && Settings.SpotifyTokenExpiry > DateTimeOffset.UtcNow.AddSeconds(30));

    public bool HasLibraryScope =>
        Settings.SpotifyScopes
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(LibraryScope, StringComparer.Ordinal);

    /// <summary>Hesap bağlı ama çalma listeleri / beğenilen şarkılar için yeni izinler gerekiyor.</summary>
    public bool NeedsReconnectForLibrary => IsLoggedIn && !HasLibraryScope;

    public bool CanUseCatalogSearch => IsLoggedIn || HasAppCredentials;

    public override bool IsReady => IsLoggedIn || HasAppCredentials;

    public override string StatusText
    {
        get
        {
            if (IsLoggedIn)
            {
                var name = string.IsNullOrWhiteSpace(Settings.SpotifyUserName)
                    ? "Spotify hesabı bağlı"
                    : $"{Settings.SpotifyUserName} olarak bağlı";
                return NeedsReconnectForLibrary ? name + " · listeler için yeniden bağla" : name;
            }

            return HasAppCredentials
                ? "Arama hazır (uygulama anahtarı)"
                : "Client ID gerekli";
        }
    }

    public async Task<bool> ConnectInteractiveAsync(CancellationToken ct = default)
    {
        var rawClientId = Settings.SpotifyClientId;
        if (string.IsNullOrWhiteSpace(rawClientId))
        {
            throw new InvalidOperationException("Önce Spotify Client ID girin.");
        }

        var clientId = rawClientId.Trim();
        var clientSecret = Settings.SpotifyClientSecret?.Trim();

        var codeVerifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(64));
        var codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

        var authorizeUrl = $"{AuthorizeEndpoint}"
            + $"?client_id={Uri.EscapeDataString(clientId)}"
            + "&response_type=code"
            + $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}"
            + "&code_challenge_method=S256"
            + $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + $"&state={Uri.EscapeDataString(state)}"
            + $"&scope={Uri.EscapeDataString(Scopes)}";

        var code = await WaitForAuthorizationCodeAsync(authorizeUrl, state, ct).ConfigureAwait(false);

        var formFields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = clientId,
            ["code_verifier"] = codeVerifier
        };

        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            formFields["client_secret"] = clientSecret;
        }

        var token = await RequestTokenAsync(formFields, "Spotify giriş token'ı alınamadı", ct).ConfigureAwait(false);
        var displayName = await FetchDisplayNameAsync(token.AccessToken, ct).ConfigureAwait(false);

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Settings.SpotifyAccessToken = token.AccessToken;
            Settings.SpotifyRefreshToken = token.RefreshToken ?? string.Empty;
            Settings.SpotifyTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, token.ExpiresIn - 30));
            Settings.SpotifyUserName = displayName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(token.Scope))
            {
                Settings.SpotifyScopes = token.Scope;
            }

            _settings.Save();
        }
        finally
        {
            _tokenLock.Release();
        }

        RaiseStateChanged();
        return true;
    }

    public async Task DisconnectAsync()
    {
        await _tokenLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Settings.SpotifyAccessToken = string.Empty;
            Settings.SpotifyRefreshToken = string.Empty;
            Settings.SpotifyTokenExpiry = DateTimeOffset.MinValue;
            Settings.SpotifyUserName = string.Empty;
            Settings.SpotifyScopes = string.Empty;
            _appAccessToken = null;
            _appTokenExpiry = DateTimeOffset.MinValue;
            _appTokenClientId = null;
            _appTokenClientSecret = null;
            _settings.Save();
        }
        finally
        {
            _tokenLock.Release();
        }

        RaiseStateChanged();
    }

    /// <summary>Ayarlardaki Client ID / Secret değiştikten sonra arayüzü bilgilendirir.</summary>
    public void NotifySettingsChanged()
    {
        _appAccessToken = null;
        _appTokenExpiry = DateTimeOffset.MinValue;
        RaiseStateChanged();
    }

    public override async Task<IReadOnlyList<Track>> SearchAsync(
        string query,
        int limit = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<Track>();
        }

        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var wanted = Math.Clamp(limit, 1, MaxSearchResults);
        var results = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;

        // Spotify bu uygulama için sayfa başına en fazla 10 sonuç kabul ediyor (limit>10 → 400).
        // İstenen sayıya ulaşmak için offset ile sayfalar çekilir.
        while (results.Count < wanted)
        {
            var pageSize = Math.Min(SearchPageSize, wanted - results.Count);
            var url = $"{ApiBaseUrl}/search?q={Uri.EscapeDataString(query.Trim())}&type=track"
                + $"&limit={pageSize}&offset={offset}";
            var json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify arama", ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var pageCount = doc.RootElement.TryGetProperty("tracks", out var tracksEl)
                && tracksEl.ValueKind == JsonValueKind.Object
                && tracksEl.TryGetProperty("items", out var itemsEl)
                && itemsEl.ValueKind == JsonValueKind.Array
                    ? itemsEl.GetArrayLength()
                    : 0;

            foreach (var t in ParseSearchResults(json))
            {
                if (seen.Add(t.Id)) results.Add(t);
            }

            if (results.Count >= wanted || pageCount < pageSize) break;
            offset += pageSize;
        }

        return results;
    }

    public override Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default) =>
        Task.FromResult<StreamInfo?>(null);

    public override async Task<string?> TryPlayExternallyAsync(Track track, CancellationToken ct = default)
    {
        if (track is null)
        {
            return null;
        }

        try
        {
            var userToken = await TryGetUserAccessTokenAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(userToken))
            {
                return null;
            }

            var trackUri = ResolveSpotifyTrackUri(track);
            if (string.IsNullOrWhiteSpace(trackUri))
            {
                return null;
            }

            var deviceId = await FindPlaybackDeviceIdAsync(userToken, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                return null;
            }

            var playUrl = $"{ApiBaseUrl}/me/player/play?device_id={Uri.EscapeDataString(deviceId)}";
            var payload = JsonSerializer.Serialize(new Dictionary<string, string[]>
            {
                ["uris"] = [trackUri]
            });

            using var request = new HttpRequestMessage(HttpMethod.Put, playUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);

            using var response = await SoundRayHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? "Spotify'da oynatılıyor" : null;
        }
        catch
        {
            return null;
        }
    }

    public override Task OpenExternallyAsync(Track track)
    {
        if (track is null)
        {
            return Task.CompletedTask;
        }

        var id = ExtractTrackId(track);
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                Process.Start(new ProcessStartInfo($"spotify:track:{id}")
                {
                    UseShellExecute = true
                });
                return Task.CompletedTask;
            }
            catch
            {
                // Spotify masaüstü uygulaması açılamazsa web bağlantısına düş.
            }
        }

        var webUrl = !string.IsNullOrWhiteSpace(track.SourceUrl)
            ? track.SourceUrl
            : (!string.IsNullOrWhiteSpace(id) ? $"https://open.spotify.com/track/{id}" : null);

        if (!string.IsNullOrWhiteSpace(webUrl)
            && Uri.TryCreate(webUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                // Tarayıcı başlatılamadı; exception fırlatma.
            }
        }

        return Task.CompletedTask;
    }

    public override bool CanDownloadTrack(Track track) => false;

    public override Task<string> DownloadAsync(
        Track track,
        string directory,
        string? ffmpegPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException("Spotify akışları indirilemez; parça YouTube Music eşleşmesiyle çalınır.");

    // ---------------------------------------------------------------- listeler / kitaplık
    public const string LikedPlaylistId = "liked";

    private string? _userId;

    public override async Task<IReadOnlyList<PlaylistSection>> GetPlaylistSectionsAsync(CancellationToken ct = default)
    {
        if (!IsLoggedIn) return Array.Empty<PlaylistSection>();

        var token = await RequireUserTokenAsync("Spotify listeleri", ct).ConfigureAwait(false);
        var sections = new List<PlaylistSection>();

        if (!NeedsReconnectForLibrary)
        {
            var liked = await TryLoadLikedAsync(token, ct).ConfigureAwait(false);
            if (liked != null)
            {
                sections.Add(new PlaylistSection
                {
                    Title = Loc.Tr("Kitaplığın"),
                    SourceId = Id,
                    Items = { liked }
                });
            }

            var playlists = await LoadUserPlaylistsAsync(token, ct).ConfigureAwait(false);
            if (playlists.Count > 0)
            {
                sections.Add(new PlaylistSection
                {
                    Title = Loc.Tr("Çalma listelerin"),
                    SourceId = Id,
                    Items = playlists
                });
            }
        }

        return sections;
    }

    public override async Task<IReadOnlyList<PlaylistInfo>> SearchPlaylistsAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<PlaylistInfo>();

        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var uid = await TryGetCurrentUserIdAsync(token, ct).ConfigureAwait(false);
        var url = $"{ApiBaseUrl}/search?q={Uri.EscapeDataString(query.Trim())}&type=playlist&limit={SearchPageSize}";
        var json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify liste araması", ct).ConfigureAwait(false);

        var list = new List<PlaylistInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("playlists", out var pls)
            && pls.ValueKind == JsonValueKind.Object
            && pls.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var info = ParsePlaylistSummary(item, uid);
                if (info != null) list.Add(info);
            }
        }
        return list;
    }

    public override async Task<PlaylistInfo?> GetPlaylistAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistIdOrUrl);
        if (string.IsNullOrWhiteSpace(id)) return null;

        if (id == LikedPlaylistId)
        {
            var userToken = await TryGetUserAccessTokenAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(userToken)) return null;
            return await TryLoadLikedAsync(userToken, ct).ConfigureAwait(false);
        }

        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var uid = await TryGetCurrentUserIdAsync(token, ct).ConfigureAwait(false);
        var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}", token, null, "Spotify liste", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        return ParsePlaylistSummary(doc.RootElement, uid);
    }

    public override async Task<IReadOnlyList<Track>> GetPlaylistTracksAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistIdOrUrl);
        if (string.IsNullOrWhiteSpace(id)) return Array.Empty<Track>();

        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;

        if (id == LikedPlaylistId)
        {
            var userToken = await TryGetUserAccessTokenAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Beğenilen şarkılar için Spotify hesabınızı bağlayın.");
            while (tracks.Count < 500)
            {
                var url = $"{ApiBaseUrl}/me/tracks?limit=50&offset={offset}";
                var json = await SendApiAsync(HttpMethod.Get, url, userToken, null, "Spotify beğenilen şarkılar", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) break;
                var count = 0;
                foreach (var item in items.EnumerateArray())
                {
                    count++;
                    var t = ParsePlaylistItem(item);
                    if (t != null && seen.Add(t.Id)) tracks.Add(t);
                }
                if (count < 50) break;
                offset += 50;
            }
            return tracks;
        }

        // Yeni Spotify API'si /items kullanır; eski /tracks ucu bazı uygulamalarda 403 döner.
        while (tracks.Count < 500)
        {
            var url = $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}/items?limit=100&offset={offset}";
            string json;
            try
            {
                json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify liste parçaları", ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
            {
                url = $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}/tracks?limit=50&offset={offset}";
                json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify liste parçaları", ct).ConfigureAwait(false);
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) break;
            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                var t = ParsePlaylistItem(item);
                if (t != null && seen.Add(t.Id)) tracks.Add(t);
            }
            if (count == 0) break;

            var hasNext = doc.RootElement.TryGetProperty("next", out var nextEl) && nextEl.ValueKind == JsonValueKind.String;
            var total = doc.RootElement.TryGetProperty("total", out var totalEl) && totalEl.ValueKind == JsonValueKind.Number
                ? totalEl.GetInt32() : -1;
            if (!hasNext && (total < 0 || offset + count >= total)) break;
            offset += count;
        }

        return tracks;
    }

    public override async Task<PlaylistInfo?> CreatePlaylistAsync(
        string name,
        string? description = null,
        bool publicVisible = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var token = await RequireUserTokenAsync("Spotify liste oluşturma", ct).ConfigureAwait(false);
        var uid = await GetCurrentUserIdAsync(token, ct).ConfigureAwait(false);
        var body = new Dictionary<string, object?>
        {
            ["name"] = name.Trim(),
            ["description"] = description ?? string.Empty,
            ["public"] = publicVisible
        };
        var json = await SendApiAsync(
            HttpMethod.Post,
            $"{ApiBaseUrl}/users/{Uri.EscapeDataString(uid)}/playlists",
            token,
            body,
            "Spotify liste oluşturma",
            ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        return ParsePlaylistSummary(doc.RootElement, uid);
    }

    public override async Task<bool> RenamePlaylistAsync(string playlistId, string newName, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistId);
        if (string.IsNullOrWhiteSpace(id) || id == LikedPlaylistId || string.IsNullOrWhiteSpace(newName)) return false;

        var token = await RequireUserTokenAsync("Spotify liste düzenleme", ct).ConfigureAwait(false);
        var body = new Dictionary<string, object?> { ["name"] = newName.Trim() };
        await SendApiAsync(HttpMethod.Put, $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}", token, body, "Spotify liste adı değiştirme", ct).ConfigureAwait(false);
        return true;
    }

    public override async Task<bool> DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistId);
        if (string.IsNullOrWhiteSpace(id) || id == LikedPlaylistId) return false;

        var token = await RequireUserTokenAsync("Spotify liste silme", ct).ConfigureAwait(false);
        await SendApiAsync(HttpMethod.Delete, $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}", token, null, "Spotify liste silme", ct).ConfigureAwait(false);
        return true;
    }

    public override async Task<bool> AddTrackToPlaylistAsync(string playlistId, Track track, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistId);
        if (string.IsNullOrWhiteSpace(id) || id == LikedPlaylistId || track == null) return false;
        if (!string.Equals(track.SourceId, "spotify", StringComparison.OrdinalIgnoreCase)) return false;

        var uri = ResolveSpotifyTrackUri(track);
        if (string.IsNullOrWhiteSpace(uri)) return false;

        var token = await RequireUserTokenAsync("Spotify listesine parça ekleme", ct).ConfigureAwait(false);
        var primaryUrl = $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}/items";
        var legacyUrl = $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}/tracks";
        var body = new Dictionary<string, object?> { ["uris"] = new[] { uri } };

        var (code, text) = await SendApiRawAsync(HttpMethod.Post, primaryUrl, token, body, ct).ConfigureAwait(false);
        if (IsSuccess(code)) return true;

        if (code is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
        {
            (code, text) = await SendApiRawAsync(HttpMethod.Post, legacyUrl, token, body, ct).ConfigureAwait(false);
            if (IsSuccess(code)) return true;
        }

        ThrowForApiFailure(code, text, "Spotify listesine parça ekleme");
        return false;
    }

    public override async Task<bool> RemoveTrackFromPlaylistAsync(string playlistId, string trackUriOrId, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistId);
        if (string.IsNullOrWhiteSpace(id) || id == LikedPlaylistId || string.IsNullOrWhiteSpace(trackUriOrId)) return false;

        var uri = NormalizeTrackUri(trackUriOrId);
        var token = await RequireUserTokenAsync("Spotify listesinden parça çıkarma", ct).ConfigureAwait(false);
        var primaryUrl = $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}/items";
        var legacyUrl = $"{ApiBaseUrl}/playlists/{Uri.EscapeDataString(id)}/tracks";

        var primaryBody = new Dictionary<string, object?> { ["items"] = new[] { new Dictionary<string, string> { ["uri"] = uri } } };
        var (code, text) = await SendApiRawAsync(HttpMethod.Delete, primaryUrl, token, primaryBody, ct).ConfigureAwait(false);
        if (IsSuccess(code)) return true;

        if (code is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
        {
            var legacyBody = new Dictionary<string, object?> { ["tracks"] = new[] { new Dictionary<string, string> { ["uri"] = uri } } };
            (code, text) = await SendApiRawAsync(HttpMethod.Delete, legacyUrl, token, legacyBody, ct).ConfigureAwait(false);
            if (IsSuccess(code)) return true;
        }

        ThrowForApiFailure(code, text, "Spotify listesinden parça çıkarma");
        return false;
    }

    // ---------------------------------------------------------------- albümler ve sanatçılar
    public override async Task<IReadOnlyList<AlbumInfo>> SearchAlbumsAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<AlbumInfo>();
        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var take = Math.Clamp(limit, 1, 10);
        var url = $"{ApiBaseUrl}/search?q={Uri.EscapeDataString(query.Trim())}&type=album&limit={take}";
        var json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify albüm araması", ct).ConfigureAwait(false);
        return ParseAlbumList(json, "albums", take).Where(a => AlbumMatchesQuery(a, query)).Take(take).ToList();
    }

    private static List<AlbumInfo> ParseAlbumList(string json, string property, int limit)
    {
        var list = new List<AlbumInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(property, out var node)) return list;
            JsonElement items;
            if (node.ValueKind == JsonValueKind.Array)
            {
                // /artists/{id}/albums yanıtında öğeler doğrudan "items" dizisindedir.
                items = node;
            }
            else if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("items", out var nested) && nested.ValueKind == JsonValueKind.Array)
            {
                items = nested;
            }
            else return list;
            foreach (var it in items.EnumerateArray())
            {
                var a = ParseAlbumSummary(it);
                if (a != null) list.Add(a);
                if (list.Count >= limit) break;
            }
        }
        catch (JsonException) { }
        return list;
    }

    private static string JoinSpotifyArtists(JsonElement item)
    {
        var names = new List<string>();
        if (item.TryGetProperty("artists", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                var n = GetString(a, "name");
                if (!string.IsNullOrWhiteSpace(n)) names.Add(n);
            }
        }
        return string.Join(", ", names);
    }

    private static AlbumInfo? ParseAlbumSummary(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var year = GetString(item, "release_date") ?? string.Empty;
        if (year.Length > 4) year = year[..4];
        var count = item.TryGetProperty("total_tracks", out var tc) && tc.ValueKind == JsonValueKind.Number && tc.TryGetInt32(out var n) ? n : 0;
        return new AlbumInfo
        {
            Id = id,
            SourceId = "spotify",
            Name = GetString(item, "name") ?? string.Empty,
            Artist = JoinSpotifyArtists(item),
            ArtworkUrl = SelectBestArtworkUrl(item),
            Year = year,
            TrackCount = count,
            SourceUrl = $"https://open.spotify.com/album/{id}",
            Extra = id
        };
    }

    private static string NormalizeSpotifyEntityId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return segs.Length > 0 ? segs[^1] : string.Empty;
        }
        var q = s.IndexOf('?');
        if (q >= 0) s = s[..q].Trim();
        var colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[(colon + 1)..];
        var slash = s.LastIndexOf('/');
        if (slash >= 0) s = s[(slash + 1)..];
        return s.Trim();
    }

    public override async Task<AlbumInfo?> GetAlbumAsync(string albumIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizeSpotifyEntityId(albumIdOrUrl);
        if (id.Length == 0) return null;
        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/albums/{Uri.EscapeDataString(id)}", token, null, "Spotify albüm", ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseAlbumSummary(doc.RootElement);
        }
        catch (JsonException) { return null; }
    }

    public override async Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizeSpotifyEntityId(albumIdOrUrl);
        if (id.Length == 0) return Array.Empty<Track>();
        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/albums/{Uri.EscapeDataString(id)}", token, null, "Spotify albüm parçaları", ct).ConfigureAwait(false);
        var list = new List<Track>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var albumName = GetString(root, "name") ?? string.Empty;
            var artwork = SelectBestArtworkUrl(root);
            var artist = JoinSpotifyArtists(root);
            if (!root.TryGetProperty("tracks", out var tracksEl) || tracksEl.ValueKind != JsonValueKind.Object) return list;
            if (!tracksEl.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
            foreach (var it in items.EnumerateArray())
            {
                if (it.ValueKind != JsonValueKind.Object) continue;
                var tid = GetString(it, "id");
                if (string.IsNullOrWhiteSpace(tid)) continue;
                var dur = it.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out var ms) ? ms : 0;
                list.Add(new Track
                {
                    Id = "spotify:" + tid,
                    Title = GetString(it, "name") ?? string.Empty,
                    Artist = string.IsNullOrWhiteSpace(artist) ? "Spotify" : artist,
                    Album = albumName,
                    ArtworkUrl = artwork,
                    Duration = TimeSpan.FromMilliseconds(Math.Max(0, dur)),
                    SourceId = "spotify",
                    SourceUrl = $"https://open.spotify.com/track/{tid}",
                    Extra = "spotify:track:" + tid,
                    Downloadable = false,
                    IsPreview = false
                });
            }
        }
        catch (JsonException) { }
        return list;
    }

    public override async Task<IReadOnlyList<ArtistInfo>> SearchArtistsAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<ArtistInfo>();
        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var take = Math.Clamp(limit, 1, 10);
        var url = $"{ApiBaseUrl}/search?q={Uri.EscapeDataString(query.Trim())}&type=artist&limit={take}";
        var json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify sanatçı araması", ct).ConfigureAwait(false);
        var list = new List<ArtistInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("artists", out var node) && node.ValueKind == JsonValueKind.Object &&
                node.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    var a = ParseArtistSummary(it);
                    if (a != null && ArtistMatchesQuery(a.Name, query)) list.Add(a);
                }
            }
        }
        catch (JsonException) { }
        return list;
    }

    private static ArtistInfo? ParseArtistSummary(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var name = GetString(item, "name") ?? string.Empty;
        string? url = null;
        if (item.TryGetProperty("external_urls", out var urls) && urls.ValueKind == JsonValueKind.Object) url = GetString(urls, "spotify");
        return new ArtistInfo
        {
            Id = id,
            SourceId = "spotify",
            Name = name,
            ArtworkUrl = SelectBestArtworkUrl(item),
            Subtitle = Loc.Tr("Sanatçı"),
            SourceUrl = string.IsNullOrWhiteSpace(url) ? $"https://open.spotify.com/artist/{id}" : url,
            Extra = name
        };
    }

    public override async Task<ArtistInfo?> GetArtistAsync(string artistIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizeSpotifyEntityId(artistIdOrUrl);
        if (id.Length == 0) return null;
        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/artists/{Uri.EscapeDataString(id)}", token, null, "Spotify sanatçı", ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseArtistSummary(doc.RootElement);
        }
        catch (JsonException) { return null; }
    }

    public override async Task<IReadOnlyList<Track>> GetArtistTopTracksAsync(string artistIdOrUrl, int limit = 10, CancellationToken ct = default)
    {
        var id = NormalizeSpotifyEntityId(artistIdOrUrl);
        if (id.Length == 0) return Array.Empty<Track>();
        var list = new List<Track>();
        try
        {
            var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
            var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/artists/{Uri.EscapeDataString(id)}/top-tracks?market=TR", token, null, "Spotify sanatçı şarkıları", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("tracks", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    var t = ParseTrackElement(it);
                    if (t != null) list.Add(t);
                    if (list.Count >= limit) break;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // top-tracks bazı Spotify uygulama modlarında kapalı olabiliyor (403); aramayla doldurulur.
        }
        if (list.Count > 0) return list;

        var artist = await GetArtistAsync(id, ct).ConfigureAwait(false);
        var name = artist?.Name;
        if (string.IsNullOrWhiteSpace(name)) return Array.Empty<Track>();
        IReadOnlyList<Track> found;
        try { found = await SearchAsync(name!, 30, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return Array.Empty<Track>(); }
        var matched = found.Where(t => (t.Artist ?? string.Empty).Contains(name!, StringComparison.OrdinalIgnoreCase)).Take(limit).ToList();
        return matched.Count > 0 ? matched : found.Take(limit).ToList();
    }

    public override async Task<IReadOnlyList<AlbumInfo>> GetArtistAlbumsAsync(string artistIdOrUrl, int limit = 12, CancellationToken ct = default)
    {
        var id = NormalizeSpotifyEntityId(artistIdOrUrl);
        if (id.Length == 0) return Array.Empty<AlbumInfo>();
        var token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var take = Math.Clamp(limit, 1, 20);
        var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/artists/{Uri.EscapeDataString(id)}/albums?include_groups=album,single&market=TR&limit={take}", token, null, "Spotify sanatçı albümleri", ct).ConfigureAwait(false);
        return ParseAlbumList(json, "items", take);
    }

    private async Task<string> RequireUserTokenAsync(string context, CancellationToken ct)
    {
        var token = await TryGetUserAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"{context} için Spotify hesabınızı bağlayın (Servisler ekranı).");
        }
        return token;
    }

    private async Task<string> GetCurrentUserIdAsync(string token, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_userId)) return _userId;
        var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/me", token, null, "Spotify hesabı", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var uid = GetString(doc.RootElement, "id");
        if (string.IsNullOrWhiteSpace(uid))
        {
            throw new InvalidOperationException("Spotify hesap kimliği alınamadı.");
        }
        _userId = uid;
        return uid;
    }

    private async Task<string?> TryGetCurrentUserIdAsync(string token, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_userId)) return _userId;
            var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/me", token, null, "Spotify hesabı", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            _userId = GetString(doc.RootElement, "id");
            return _userId;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<PlaylistInfo?> TryLoadLikedAsync(string token, CancellationToken ct)
    {
        try
        {
            var json = await SendApiAsync(HttpMethod.Get, $"{ApiBaseUrl}/me/tracks?limit=1&offset=0", token, null, "Spotify beğenilen şarkılar", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var total = root.TryGetProperty("total", out var totalEl) && totalEl.ValueKind == JsonValueKind.Number ? totalEl.GetInt32() : 0;
            string? art = null;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var first = ParsePlaylistItem(item);
                    art = first?.ArtworkUrl;
                    if (!string.IsNullOrWhiteSpace(art)) break;
                }
            }
            return new PlaylistInfo
            {
                Id = LikedPlaylistId,
                SourceId = Id,
                Name = Loc.Tr("Beğenilen Şarkılar"),
                Description = Loc.Tr("Spotify'da beğendiğin (kaydettiğin) şarkılar."),
                Owner = Settings.SpotifyUserName,
                ArtworkUrl = art,
                TrackCount = total,
                SourceUrl = "https://open.spotify.com/collection/tracks",
                Extra = "liked",
                IsEditable = false,
                Category = "liked"
            };
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private async Task<List<PlaylistInfo>> LoadUserPlaylistsAsync(string token, CancellationToken ct)
    {
        var result = new List<PlaylistInfo>();
        var uid = await TryGetCurrentUserIdAsync(token, ct).ConfigureAwait(false);
        var offset = 0;
        while (result.Count < 300)
        {
            var url = $"{ApiBaseUrl}/me/playlists?limit=50&offset={offset}";
            var json = await SendApiAsync(HttpMethod.Get, url, token, null, "Spotify çalma listeleri", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) break;
            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                var info = ParsePlaylistSummary(item, uid);
                if (info != null) result.Add(info);
            }
            var total = doc.RootElement.TryGetProperty("total", out var totalEl) && totalEl.ValueKind == JsonValueKind.Number
                ? totalEl.GetInt32() : -1;
            if (count == 0 || (total >= 0 && offset + count >= total)) break;
            offset += count;
        }
        return result;
    }

    private static PlaylistInfo? ParsePlaylistSummary(JsonElement item, string? currentUserId)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var name = GetString(item, "name") ?? Loc.Tr("Adsız liste");
        var ownerId = string.Empty;
        var owner = string.Empty;
        if (item.TryGetProperty("owner", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.Object)
        {
            ownerId = GetString(ownerEl, "id") ?? string.Empty;
            owner = GetString(ownerEl, "display_name") ?? ownerId;
        }

        var description = GetString(item, "description") ?? string.Empty;
        var artwork = SelectBestArtworkUrl(item);
        var url = string.Empty;
        if (item.TryGetProperty("external_urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Object)
        {
            url = GetString(urlsEl, "spotify") ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(url)) url = $"https://open.spotify.com/playlist/{id}";

        var count = 0;
        if (item.TryGetProperty("items", out var its) && its.ValueKind == JsonValueKind.Object)
        {
            if (its.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number) count = t.GetInt32();
        }
        if (count == 0 && item.TryGetProperty("tracks", out var tr) && tr.ValueKind == JsonValueKind.Object)
        {
            if (tr.TryGetProperty("total", out var t2) && t2.ValueKind == JsonValueKind.Number) count = t2.GetInt32();
        }

        return new PlaylistInfo
        {
            Id = id,
            SourceId = "spotify",
            Name = name,
            Description = description,
            Owner = owner,
            ArtworkUrl = artwork,
            TrackCount = count,
            SourceUrl = url,
            Extra = GetString(item, "uri") ?? $"spotify:playlist:{id}",
            IsEditable = !string.IsNullOrWhiteSpace(currentUserId)
                && string.Equals(ownerId, currentUserId, StringComparison.Ordinal),
            Category = "playlist"
        };
    }

    private static Track? ParsePlaylistItem(JsonElement wrapper)
    {
        if (wrapper.ValueKind != JsonValueKind.Object) return null;
        if (wrapper.TryGetProperty("is_local", out var localEl) && localEl.ValueKind == JsonValueKind.True) return null;

        JsonElement trackEl;
        if (wrapper.TryGetProperty("item", out var newItem) && newItem.ValueKind == JsonValueKind.Object)
            trackEl = newItem;
        else if (wrapper.TryGetProperty("track", out var oldItem) && oldItem.ValueKind == JsonValueKind.Object)
            trackEl = oldItem;
        else
            return null;

        if (trackEl.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
        {
            var type = typeEl.GetString();
            if (!string.Equals(type, "track", StringComparison.OrdinalIgnoreCase)) return null;
        }

        return ParseTrackElement(trackEl);
    }

    public static string NormalizePlaylistId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        if (string.Equals(s, LikedPlaylistId, StringComparison.OrdinalIgnoreCase)) return LikedPlaylistId;
        if (s.StartsWith("spotify:playlist:", StringComparison.OrdinalIgnoreCase))
        {
            var raw = s["spotify:playlist:".Length..].Trim();
            return raw.Split('?')[0];
        }
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            if (uri.AbsolutePath.Contains("/collection/tracks", StringComparison.OrdinalIgnoreCase)) return LikedPlaylistId;
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (string.Equals(segments[i], "playlist", StringComparison.OrdinalIgnoreCase))
                    return segments[i + 1].Trim();
            }
            return string.Empty;
        }
        // Düz kimlik ya da "playlist/ID" biçimi
        if (s.Contains('/'))
        {
            var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[^1].Trim() : string.Empty;
        }
        return s;
    }

    private static string NormalizeTrackUri(string value)
    {
        var s = value.Trim();
        if (s.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase)) return s;
        if (s.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase)) return s;
        var idx = s.LastIndexOf(':');
        if (idx >= 0 && s.StartsWith("spotify", StringComparison.OrdinalIgnoreCase)) return s;
        return $"spotify:track:{s}";
    }

    private static bool IsSuccess(HttpStatusCode code) => (int)code is >= 200 and < 300;

    private static async Task<(HttpStatusCode Code, string Body)> SendApiRawAsync(
        HttpMethod method,
        string url,
        string token,
        object? body,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await SoundRayHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (response.StatusCode, text);
    }

    private static void ThrowForApiFailure(HttpStatusCode code, string text, string context)
    {
        var detail = TryExtractApiError(text);
        var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" {detail}";
        switch (code)
        {
            case HttpStatusCode.Unauthorized:
                throw new InvalidOperationException(
                    "Spotify yetkilendirmesi geçersiz veya süresi dolmuş. Lütfen Servisler ekranından yeniden bağlanın.");
            case HttpStatusCode.Forbidden:
                throw new InvalidOperationException(
                    $"{context}: Spotify izin vermedi (403). Hesabı Servisler ekranından yeniden bağlayın.{suffix}");
            case HttpStatusCode.TooManyRequests:
                throw new HttpRequestException("Spotify istek sınırına ulaşıldı. Lütfen biraz sonra tekrar deneyin.", null, code);
            default:
                throw new HttpRequestException($"{context} hatası ({(int)code}).{suffix}", null, code);
        }
    }

    private static async Task<string> SendApiAsync(
        HttpMethod method,
        string url,
        string token,
        object? body,
        string context,
        CancellationToken ct)
    {
        var (code, text) = await SendApiRawAsync(method, url, token, body, ct).ConfigureAwait(false);
        if (IsSuccess(code)) return text;
        ThrowForApiFailure(code, text, context);
        return string.Empty;
    }

    private static string? TryExtractApiError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object)
                    return GetString(err, "message");
                if (err.ValueKind == JsonValueKind.String)
                    return err.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static Track? ParseTrackElement(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var title = GetString(item, "name") ?? string.Empty;
        var artistNames = new List<string>();
        if (item.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var artist in artistsEl.EnumerateArray())
            {
                if (artist.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var artistName = GetString(artist, "name");
                if (!string.IsNullOrWhiteSpace(artistName))
                {
                    artistNames.Add(artistName);
                }
            }
        }

        var albumName = string.Empty;
        string? artworkUrl = null;
        if (item.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Object)
        {
            albumName = GetString(albumEl, "name") ?? string.Empty;
            artworkUrl = SelectBestArtworkUrl(albumEl);
        }

        long durationMs = 0;
        if (item.TryGetProperty("duration_ms", out var durationEl)
            && durationEl.ValueKind == JsonValueKind.Number
            && durationEl.TryGetInt64(out var parsedDuration)
            && parsedDuration > 0)
        {
            durationMs = parsedDuration;
        }

        string? sourceUrl = null;
        if (item.TryGetProperty("external_urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Object)
        {
            sourceUrl = GetString(urlsEl, "spotify");
        }

        var uri = GetString(item, "uri") ?? $"spotify:track:{id}";

        return new Track
        {
            Id = $"spotify:{id}",
            Title = title,
            Artist = string.Join(", ", artistNames),
            Album = albumName,
            ArtworkUrl = artworkUrl,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            SourceId = "spotify",
            SourceUrl = sourceUrl ?? $"https://open.spotify.com/track/{id}",
            Extra = uri,
            Downloadable = false,
            IsPreview = false
        };
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasValidUserAccessToken())
            {
                return Settings.SpotifyAccessToken;
            }

            if (!string.IsNullOrEmpty(Settings.SpotifyRefreshToken))
            {
                return await RefreshUserTokenCoreAsync(ct).ConfigureAwait(false);
            }

            if (HasAppCredentials)
            {
                return await GetAppTokenCoreAsync(ct).ConfigureAwait(false);
            }

            throw new InvalidOperationException("Spotify bağlı değil. Servisler ekranından Client ID / giriş yapın.");
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string?> TryGetUserAccessTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasValidUserAccessToken())
            {
                return Settings.SpotifyAccessToken;
            }

            if (!string.IsNullOrEmpty(Settings.SpotifyRefreshToken))
            {
                return await RefreshUserTokenCoreAsync(ct).ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string> GetAppTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await GetAppTokenCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string> GetAppTokenCoreAsync(CancellationToken ct)
    {
        var rawClientId = Settings.SpotifyClientId;
        var rawClientSecret = Settings.SpotifyClientSecret;
        if (string.IsNullOrWhiteSpace(rawClientId) || string.IsNullOrWhiteSpace(rawClientSecret))
        {
            throw new InvalidOperationException("Spotify uygulama anahtarı için Client ID ve Client Secret gerekli.");
        }

        var clientId = rawClientId.Trim();
        var clientSecret = rawClientSecret.Trim();

        if (!string.IsNullOrEmpty(_appAccessToken)
            && _appTokenExpiry > DateTimeOffset.UtcNow
            && string.Equals(_appTokenClientId, clientId, StringComparison.Ordinal)
            && string.Equals(_appTokenClientSecret, clientSecret, StringComparison.Ordinal))
        {
            return _appAccessToken;
        }

        var formFields = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret
        };

        var token = await RequestTokenAsync(formFields, "Spotify uygulama token'ı alınamadı", ct).ConfigureAwait(false);
        _appAccessToken = token.AccessToken;
        _appTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, token.ExpiresIn - 60));
        _appTokenClientId = clientId;
        _appTokenClientSecret = clientSecret;

        return _appAccessToken;
    }

    private async Task<string> RefreshUserTokenCoreAsync(CancellationToken ct)
    {
        var rawClientId = Settings.SpotifyClientId;
        var refreshToken = Settings.SpotifyRefreshToken;

        if (string.IsNullOrWhiteSpace(rawClientId))
        {
            throw new InvalidOperationException("Spotify oturumu yenilenemedi: Client ID eksik.");
        }

        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new InvalidOperationException("Spotify oturumu yenilenemedi: refresh token eksik.");
        }

        var formFields = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken.Trim(),
            ["client_id"] = rawClientId.Trim()
        };

        var clientSecret = Settings.SpotifyClientSecret;
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            formFields["client_secret"] = clientSecret.Trim();
        }

        var token = await RequestTokenAsync(formFields, "Spotify oturumu yenilenemedi", ct).ConfigureAwait(false);
        Settings.SpotifyAccessToken = token.AccessToken;
        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            Settings.SpotifyRefreshToken = token.RefreshToken;
        }

        if (!string.IsNullOrWhiteSpace(token.Scope))
        {
            Settings.SpotifyScopes = token.Scope;
        }

        Settings.SpotifyTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, token.ExpiresIn - 30));
        _settings.Save();

        return token.AccessToken;
    }

    private bool HasValidUserAccessToken() =>
        !string.IsNullOrEmpty(Settings.SpotifyAccessToken)
        && Settings.SpotifyTokenExpiry > DateTimeOffset.UtcNow.AddSeconds(30);

    private static async Task<string> WaitForAuthorizationCodeAsync(
        string authorizeUrl,
        string expectedState,
        CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, CallbackPort);
        try
        {
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException(
                    $"Spotify geri dönüş portu (127.0.0.1:{CallbackPort}) açılamadı: {ex.Message}",
                    ex);
            }

            try
            {
                Process.Start(new ProcessStartInfo(authorizeUrl)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Spotify giriş sayfası tarayıcıda açılamadı: {ex.Message}", ex);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(InteractiveTimeoutSeconds));

            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Spotify giriş işlemi zaman aşımına uğradı ({InteractiveTimeoutSeconds} sn).");
                }

                using (client)
                await using (var stream = client.GetStream())
                {
                    var request = await ReadHttpRequestAsync(stream, timeoutCts.Token).ConfigureAwait(false);
                    if (request is null)
                    {
                        continue;
                    }

                    if (!string.Equals(request.Value.Path, "/callback", StringComparison.OrdinalIgnoreCase))
                    {
                        await TryWriteHtmlResponseAsync(
                            stream,
                            404,
                            "Not Found",
                            "Bulunamadı",
                            "Geçersiz geri dönüş adresi.",
                            ct).ConfigureAwait(false);
                        continue;
                    }

                    var query = request.Value.Query;

                    if (query.TryGetValue("error", out var error) && !string.IsNullOrWhiteSpace(error))
                    {
                        query.TryGetValue("error_description", out var description);
                        var errorDetail = string.IsNullOrWhiteSpace(description) ? error : description;
                        await TryWriteHtmlResponseAsync(
                            stream,
                            400,
                            "Bad Request",
                            "Giriş tamamlanamadı",
                            $"Spotify yetkilendirmesi reddedildi: {errorDetail}",
                            ct).ConfigureAwait(false);
                        throw new InvalidOperationException($"Spotify girişi iptal edildi veya reddedildi: {errorDetail}");
                    }

                    if (!query.TryGetValue("state", out var returnedState)
                        || !FixedTimeEquals(returnedState, expectedState))
                    {
                        await TryWriteHtmlResponseAsync(
                            stream,
                            400,
                            "Bad Request",
                            "Doğrulama hatası",
                            "OAuth state doğrulaması başarısız oldu.",
                            ct).ConfigureAwait(false);
                        throw new InvalidOperationException("Spotify OAuth state doğrulaması başarısız oldu.");
                    }

                    if (!query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                    {
                        await TryWriteHtmlResponseAsync(
                            stream,
                            400,
                            "Bad Request",
                            "Kod alınamadı",
                            "Spotify yetkilendirme kodu eksik.",
                            ct).ConfigureAwait(false);
                        throw new InvalidOperationException("Spotify yetkilendirme kodu alınamadı.");
                    }

                    await TryWriteHtmlResponseAsync(
                        stream,
                        200,
                        "OK",
                        "Giriş tamamlandı",
                        "Giriş tamamlandı, bu sekmeyi kapatabilirsiniz.",
                        ct).ConfigureAwait(false);

                    return code;
                }
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<TokenResponse> RequestTokenAsync(
        Dictionary<string, string> formFields,
        string errorContext,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(formFields)
        };

        using var response = await SoundRayHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var detail = TryExtractTokenError(body) ?? response.ReasonPhrase ?? $"HTTP {(int)response.StatusCode}";
            throw new InvalidOperationException($"{errorContext}: {detail}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = GetString(root, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException($"{errorContext}: Yanıtta access_token bulunamadı.");
        }

        var refreshToken = GetString(root, "refresh_token");
        var scope = GetString(root, "scope");
        var expiresIn = 3600;
        if (root.TryGetProperty("expires_in", out var expiresEl)
            && expiresEl.ValueKind == JsonValueKind.Number
            && expiresEl.TryGetInt32(out var parsedExpires)
            && parsedExpires > 0)
        {
            expiresIn = parsedExpires;
        }

        return new TokenResponse(accessToken, refreshToken, expiresIn, scope);
    }

    private static async Task<string?> FetchDisplayNameAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBaseUrl}/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await SoundRayHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var displayName = GetString(root, "display_name");
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                return displayName;
            }

            var id = GetString(root, "id");
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> FindPlaybackDeviceIdAsync(string userToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBaseUrl}/me/player/devices");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);

        using var response = await SoundRayHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? fallbackDeviceId = null;
        foreach (var device in devices.EnumerateArray())
        {
            if (device.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (device.TryGetProperty("is_restricted", out var restrictedEl)
                && restrictedEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            if (device.TryGetProperty("restricted", out var altRestrictedEl)
                && altRestrictedEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var deviceId = GetString(device, "id");
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                continue;
            }

            if (device.TryGetProperty("is_active", out var activeEl) && activeEl.ValueKind == JsonValueKind.True)
            {
                return deviceId;
            }

            fallbackDeviceId ??= deviceId;
        }

        return fallbackDeviceId;
    }

    private static IReadOnlyList<Track> ParseSearchResults(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("tracks", out var tracksEl)
            || tracksEl.ValueKind != JsonValueKind.Object
            || !tracksEl.TryGetProperty("items", out var itemsEl)
            || itemsEl.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<Track>();
        }

        var results = new List<Track>();
        foreach (var item in itemsEl.EnumerateArray())
        {
            var track = ParseTrackElement(item);
            if (track != null) results.Add(track);
        }

        return results;
    }

    private static string? SelectBestArtworkUrl(JsonElement album)
    {
        if (!album.TryGetProperty("images", out var imagesEl) || imagesEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? firstUrl = null;
        string? bestUrl = null;
        var bestDistance = int.MaxValue;

        foreach (var img in imagesEl.EnumerateArray())
        {
            if (img.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var url = GetString(img, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            firstUrl ??= url;

            if (img.TryGetProperty("width", out var widthEl)
                && widthEl.ValueKind == JsonValueKind.Number
                && widthEl.TryGetInt32(out var width)
                && width > 0)
            {
                var distance = Math.Abs(width - 300);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestUrl = url;
                }
            }
        }

        return bestUrl ?? firstUrl;
    }

    private static string BuildRateLimitMessage(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is { TotalSeconds: > 0 })
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.Value.TotalSeconds));
            return $"Spotify istek sınırına ulaşıldı. {seconds} sn sonra tekrar deneyin.";
        }

        return "Spotify istek sınırına ulaşıldı. Lütfen biraz sonra tekrar deneyin.";
    }

    private static string? ResolveSpotifyTrackUri(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Extra)
            && track.Extra.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase))
        {
            return track.Extra.Trim();
        }

        var id = ExtractTrackId(track);
        return string.IsNullOrWhiteSpace(id) ? null : $"spotify:track:{id}";
    }

    private static string? ExtractTrackId(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Id)
            && track.Id.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
        {
            var raw = track.Id["spotify:".Length..];
            if (raw.StartsWith("track:", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw["track:".Length..];
            }

            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(track.Extra)
            && track.Extra.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase))
        {
            var raw = track.Extra["spotify:track:".Length..];
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(track.SourceUrl)
            && Uri.TryCreate(track.SourceUrl, UriKind.Absolute, out var sourceUri))
        {
            var segments = sourceUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (string.Equals(segments[i], "track", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(segments[i + 1]))
                {
                    return segments[i + 1].Trim();
                }
            }
        }

        return null;
    }

    private static async Task<(string Path, Dictionary<string, string> Query)?> ReadHttpRequestAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var buffer = new byte[16384];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;

            var current = Encoding.ASCII.GetString(buffer, 0, totalRead);
            if (current.Contains("\r\n\r\n", StringComparison.Ordinal)
                || current.Contains("\n\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        if (totalRead == 0)
        {
            return null;
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, totalRead);
        var lineEnd = headerText.IndexOfAny(LineBreakChars);
        var requestLine = lineEnd >= 0 ? headerText[..lineEnd] : headerText;
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var target = parts[1];
        var queryIndex = target.IndexOf('?');
        var path = queryIndex >= 0 ? target[..queryIndex] : target;
        var queryString = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;

        return (path, ParseQueryString(queryString));
    }

    private static Dictionary<string, string> ParseQueryString(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(queryString))
        {
            return result;
        }

        foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eqIndex = pair.IndexOf('=');
            if (eqIndex < 0)
            {
                result[DecodeQueryComponent(pair)] = string.Empty;
            }
            else
            {
                var key = DecodeQueryComponent(pair[..eqIndex]);
                var value = DecodeQueryComponent(pair[(eqIndex + 1)..]);
                result[key] = value;
            }
        }

        return result;
    }

    private static string DecodeQueryComponent(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));

    private static async Task TryWriteHtmlResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string title,
        string message,
        CancellationToken ct)
    {
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(TimeSpan.FromSeconds(5));

            var safeTitle = WebUtility.HtmlEncode(title);
            var safeMessage = WebUtility.HtmlEncode(message);
            var html =
                "<!DOCTYPE html><html lang=\"tr\"><head><meta charset=\"utf-8\">"
                + $"<title>{safeTitle}</title>"
                + "<style>body{font-family:system-ui,-apple-system,Segoe UI,sans-serif;background:#121212;color:#fff;display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0;}"
                + ".card{background:#181818;border:1px solid #282828;border-radius:12px;padding:32px 40px;max-width:440px;text-align:center;}"
                + "h1{color:#1DB954;font-size:20px;margin:0 0 12px;}p{color:#b3b3b3;margin:0;line-height:1.5;}</style></head>"
                + $"<body><div class=\"card\"><h1>{safeTitle}</h1><p>{safeMessage}</p></div></body></html>";

            var bodyBytes = Encoding.UTF8.GetBytes(html);
            var header =
                $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n"
                + "Content-Type: text/html; charset=utf-8\r\n"
                + $"Content-Length: {bodyBytes.Length}\r\n"
                + "Connection: close\r\n"
                + "\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(header);

            await stream.WriteAsync(headerBytes, writeCts.Token).ConfigureAwait(false);
            await stream.WriteAsync(bodyBytes, writeCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Yanıt yazılamazsa asıl OAuth sonucunu gölgeleme.
        }
    }

    private static string? TryExtractTokenError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return GetString(root, "error_description") ?? GetString(root, "error");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private sealed record TokenResponse(string AccessToken, string? RefreshToken, int ExpiresIn, string? Scope = null);
}
