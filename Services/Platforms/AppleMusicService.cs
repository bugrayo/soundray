using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoundRay.Models;

namespace SoundRay.Services.Platforms;

/// <summary>
/// Apple Music hesabı ve kataloğu. Hesap bağlıyken (medya kullanıcı belirteci) kullanıcının kendi
/// çalma listeleri getirilir; ayrıca Apple Music web'in editöryel listeleri görüntülenebilir.
/// Arama ve önizleme oynatma bu sürümde kapalıdır.
/// </summary>
public class AppleMusicService : MusicServiceBase
{
    private const string AmpBase = "https://amp-api.music.apple.com";
    private const string Storefront = "tr";
    private const string Language = "tr-TR";
    private const string WebBase = "https://music.apple.com";

    private readonly SettingsService _settings;

    public AppleMusicService(SettingsService settings)
    {
        _settings = settings;
    }

    public bool HasAccount => !string.IsNullOrWhiteSpace(_settings.Settings.AppleMediaUserToken);
    public override bool IsReady => true;
    public override bool CanDownload => false;
    public override string StatusText => HasAccount
        ? "Bağlı · Kendi listelerin ve Apple Music listeleri"
        : "Bağlı değil · Yalnızca Apple Music listeleri";

    private static readonly Regex BundleRegex = new(
        @"/assets/index[^""'\s]+\.js",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JwtRegex = new(
        @"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClientVersionRegex = new(
        @"\b(\d+(?:\.\d+)+-external)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _developerToken;
    private string? _clientVersion;
    private DateTimeOffset _developerTokenExpiry = DateTimeOffset.MinValue;

    /// <summary>
    /// amp-api uçları Accept-Encoding başlığı taşıyan istekleri 401 ile reddedebiliyor;
    /// bu yüzden sıkıştırma istemeyen ayrı bir istemci kullanılır.
    /// </summary>
    private static readonly HttpClient AmpClient = CreateAmpClient();

    private static HttpClient CreateAmpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", SoundRayHttp.UserAgent);
        return client;
    }

    public override string Id => "apple";
    public override string Name => "Apple Music";
    public override string Glyph => "\uE8D6";
    public override string BrandColor => "#FA2D48";
    public override string Tagline => "Hesabın ve Apple Music listeleri";
    public override string Description =>
        "Apple Music hesabını bağla (medya kullanıcı belirteci), kendi çalma listelerin ve Apple Music'in " +
        "editöryel listeleri SoundRay içinde görünsün. Arama ve önizleme oynatma bu sürümde kapalıdır; Apple listelerindeki " +
        "parçalar diğer bağlı kaynaklardan eşleşen akışla çalar ve indirilebilir.";
    public override bool SupportsPlaylists => true;

    /// <summary>Arama bu sürümde kapalı (yalnızca hesap ve çalma listeleri).</summary>
    public override Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());

    /// <summary>Önizleme oynatma kapatıldı; Apple parçaları diğer kaynaklardan eşleşmeyle çalar.</summary>
    public override Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default)
        => Task.FromResult<StreamInfo?>(null);

    public override bool CanDownloadTrack(Track track) => false;

    // ---------------------------------------------------------------- listeler (amp-api)
    private async Task<string> GetDeveloperTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_developerToken) && _developerTokenExpiry > DateTimeOffset.UtcNow)
            return _developerToken!;

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_developerToken) && _developerTokenExpiry > DateTimeOffset.UtcNow)
                return _developerToken!;

            if (forceRefresh)
            {
                _developerToken = null;
                _clientVersion = null;
                _developerTokenExpiry = DateTimeOffset.MinValue;
            }

            var scraped = await ScrapeDeveloperTokenAsync(ct).ConfigureAwait(false);
            _developerToken = scraped.Token;
            _clientVersion = scraped.ClientVersion;
            _developerTokenExpiry = scraped.Expiry;
            return _developerToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static async Task<(string Token, string? ClientVersion, DateTimeOffset Expiry)> ScrapeDeveloperTokenAsync(CancellationToken ct)
    {
        var pageUrl = $"{WebBase}/{Storefront}/browse";
        var html = await SoundRayHttp.GetStringAsync(pageUrl, ct, SoundRayHttp.UserAgent).ConfigureAwait(false);

        var bundlePath = BundleRegex.Match(html).Value;
        if (string.IsNullOrWhiteSpace(bundlePath))
            throw new InvalidOperationException("Apple Music web paketi bulunamadı.");

        var js = await SoundRayHttp.GetStringAsync(WebBase + bundlePath, ct, SoundRayHttp.UserAgent).ConfigureAwait(false);

        var clientVersion = ClientVersionRegex.Match(js) is { Success: true } vm ? vm.Groups[1].Value : null;

        string? fallback = null;
        var fallbackExp = DateTimeOffset.UtcNow.AddHours(1);
        string? preferred = null;
        var preferredExp = DateTimeOffset.UtcNow.AddHours(1);

        foreach (Match m in JwtRegex.Matches(js))
        {
            var value = m.Value;
            if (value.Length < 120) continue;
            var exp = TryReadJwtExpiry(value);
            if (exp <= DateTimeOffset.UtcNow.AddMinutes(5)) continue;

            var payload = DecodeJwtPayload(value);
            if (payload == null) continue;

            // Web oynatıcının varsayılan istemci belirteci: iss = AMPWebPlay
            if (payload.Contains("\"iss\":\"AMPWebPlay\"", StringComparison.Ordinal))
            {
                preferred = value;
                preferredExp = exp;
                break;
            }

            if (fallback == null || exp > fallbackExp)
            {
                fallback = value;
                fallbackExp = exp;
            }
        }

        var chosen = preferred ?? fallback;
        if (string.IsNullOrWhiteSpace(chosen))
            throw new InvalidOperationException("Apple Music geliştirici token'ı bulunamadı.");

        var expiry = (preferred != null ? preferredExp : fallbackExp) - TimeSpan.FromHours(1);
        if (expiry <= DateTimeOffset.UtcNow) expiry = DateTimeOffset.UtcNow.AddMinutes(30);
        return (chosen, clientVersion, expiry);
    }

    private static string? DecodeJwtPayload(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            var pad = payload.Length % 4;
            if (pad > 0) payload += new string('=', 4 - pad);
            var bytes = Convert.FromBase64String(payload);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset TryReadJwtExpiry(string jwt)
    {
        var payload = DecodeJwtPayload(jwt);
        if (payload == null) return DateTimeOffset.MinValue;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("exp", out var expEl) && expEl.ValueKind == JsonValueKind.Number)
                return DateTimeOffset.FromUnixTimeSeconds(expEl.GetInt64());
        }
        catch { }
        return DateTimeOffset.MinValue;
    }

    private async Task<string> AmpGetAsync(string pathOrUrl, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var token = await GetDeveloperTokenAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            var url = pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? pathOrUrl : AmpBase + pathOrUrl;

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            req.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://music.apple.com/");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            var musicUserToken = _settings.Settings.AppleMediaUserToken;
            if (!string.IsNullOrWhiteSpace(musicUserToken))
                req.Headers.TryAddWithoutValidation("Music-User-Token", musicUserToken.Trim());
            var clientVersion = _clientVersion;
            if (!string.IsNullOrWhiteSpace(clientVersion))
                req.Headers.TryAddWithoutValidation("x-apple-client-version", clientVersion);

            using var resp = await AmpClient.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return body;

            if (attempt < maxAttempts - 1 && resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                await Task.Delay(attempt == 0 ? 400 : 1200, ct).ConfigureAwait(false);
                continue;
            }

            throw new HttpRequestException(
                $"Apple Music isteği başarısız ({(int)resp.StatusCode}).",
                null,
                resp.StatusCode);
        }

        throw new InvalidOperationException("Apple Music yetkilendirmesi alınamadı.");
    }

    /// <summary>Verilen medya kullanıcı belirtecini Apple Music hesabına karşı doğrular.</summary>
    public async Task<(bool Ok, string Message)> ValidateAccountAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return (false, "Belirteç boş.");
        var previous = _settings.Settings.AppleMediaUserToken;
        try
        {
            _settings.Settings.AppleMediaUserToken = token.Trim();
            var json = await AmpGetAsync("/v1/me/library/playlists?limit=1&l=tr-TR", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var count = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array ? data.GetArrayLength() : 0;
            return (true, count > 0 ? "Hesap doğrulandı · Listelerin hazır." : "Hesap doğrulandı.");
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException hex) when (hex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _settings.Settings.AppleMediaUserToken = previous;
            return (false, "Belirteç geçersiz veya süresi dolmuş. Lütfen “Apple Music ile Bağlan” ile yeniden giriş yap.");
        }
        catch (Exception ex)
        {
            _settings.Settings.AppleMediaUserToken = previous;
            return (false, "Hesap doğrulanamadı: " + ex.Message);
        }
    }

    private async Task<List<PlaylistInfo>> GetLibraryPlaylistsAsync(CancellationToken ct)
    {
        var list = new List<PlaylistInfo>();
        if (!HasAccount) return list;
        try
        {
            var json = await AmpGetAsync("/v1/me/library/playlists?limit=25&l=tr-TR", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in data.EnumerateArray())
            {
                var info = ParsePlaylist(item, Loc.Tr("Kitaplığın"));
                if (info != null) list.Add(info);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return list;
    }

    public override async Task<IReadOnlyList<PlaylistSection>> GetPlaylistSectionsAsync(CancellationToken ct = default)
    {
        var sections = new List<PlaylistSection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var mine = await GetLibraryPlaylistsAsync(ct).ConfigureAwait(false);
        if (mine.Count > 0)
        {
            foreach (var p in mine) seen.Add(p.Id);
            sections.Add(new PlaylistSection { Title = Loc.Tr("Kitaplığın"), SourceId = Id, Items = mine });
        }

        var json = await AmpGetAsync(
            $"/v1/catalog/{Storefront}/charts?types=playlists&limit=10&l={Language}", ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results)
            || !results.TryGetProperty("playlists", out var playlists))
            return sections;

        var charts = new List<JsonElement>();
        if (playlists.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in playlists.EnumerateArray()) charts.Add(c);
        }
        else if (playlists.ValueKind == JsonValueKind.Object)
        {
            charts.Add(playlists);
        }

        foreach (var chart in charts)
        {
            var title = GetString(chart, "name");
            if (string.IsNullOrWhiteSpace(title)) title = Loc.Tr("Popüler Listeler");
            if (!chart.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;

            var items = new List<PlaylistInfo>();
            foreach (var item in data.EnumerateArray())
            {
                var info = ParsePlaylist(item, title);
                if (info == null) continue;
                if (seen.Add(info.Id)) items.Add(info);
            }

            if (items.Count > 0)
            {
                sections.Add(new PlaylistSection { Title = title, SourceId = Id, Items = items });
            }
        }

        return sections;
    }

    public override async Task<IReadOnlyList<PlaylistInfo>> SearchPlaylistsAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<PlaylistInfo>();

        var json = await AmpGetAsync(
            $"/v1/catalog/{Storefront}/search?term={Uri.EscapeDataString(query.Trim())}&types=playlists&limit=10&l={Language}",
            ct).ConfigureAwait(false);

        var list = new List<PlaylistInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("results", out var results)
            && results.TryGetProperty("playlists", out var playlists)
            && playlists.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                var info = ParsePlaylist(item, "search");
                if (info != null) list.Add(info);
            }
        }
        return list;
    }

    public override async Task<PlaylistInfo?> GetPlaylistAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistIdOrUrl);
        if (string.IsNullOrWhiteSpace(id)) return null;

        var url = id.StartsWith("p.", StringComparison.OrdinalIgnoreCase)
            ? $"/v1/me/library/playlists/{Uri.EscapeDataString(id)}?l={Language}"
            : $"/v1/catalog/{Storefront}/playlists/{Uri.EscapeDataString(id)}?l={Language}";
        var json = await AmpGetAsync(url, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in data.EnumerateArray())
        {
            var info = ParsePlaylist(item, "playlist");
            if (info != null) return info;
        }
        return null;
    }

    public override async Task<IReadOnlyList<Track>> GetPlaylistTracksAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizePlaylistId(playlistIdOrUrl);
        if (string.IsNullOrWhiteSpace(id)) return Array.Empty<Track>();

        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var isLibrary = id.StartsWith("p.", StringComparison.OrdinalIgnoreCase);
        var next = isLibrary
            ? $"/v1/me/library/playlists/{Uri.EscapeDataString(id)}?include=tracks&limit%5Btracks%5D=100&l={Language}"
            : $"/v1/catalog/{Storefront}/playlists/{Uri.EscapeDataString(id)}?include=tracks&limit%5Btracks%5D=100&l={Language}";

        for (var page = 0; page < 20 && !string.IsNullOrWhiteSpace(next) && tracks.Count < 1000; page++)
        {
            var json = await AmpGetAsync(next, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
                break;

            string? following = null;
            var first = data[0];
            if (first.ValueKind == JsonValueKind.Object &&
                first.TryGetProperty("relationships", out var rel) && rel.ValueKind == JsonValueKind.Object &&
                rel.TryGetProperty("tracks", out var trEl) && trEl.ValueKind == JsonValueKind.Object)
            {
                // İlk sayfa: çalma listesi nesnesi ve ilişkili parçaları
                if (trEl.TryGetProperty("data", out var trData) && trData.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in trData.EnumerateArray())
                    {
                        var t = ParseTrack(item);
                        if (t != null && seen.Add(t.Id)) tracks.Add(t);
                    }
                }
                if (trEl.TryGetProperty("next", out var nextEl) && nextEl.ValueKind == JsonValueKind.String)
                    following = nextEl.GetString();
            }
            else
            {
                // Devam sayfası: data doğrudan parça dizisidir, sonraki adres kökteki next alanındadır.
                foreach (var item in data.EnumerateArray())
                {
                    var t = ParseTrack(item);
                    if (t != null && seen.Add(t.Id)) tracks.Add(t);
                }
                if (doc.RootElement.TryGetProperty("next", out var nextEl) && nextEl.ValueKind == JsonValueKind.String)
                    following = nextEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(following) || string.Equals(following, next, StringComparison.Ordinal))
                break;
            next = following!;
        }

        return tracks;
    }

    // ---------------------------------------------------------------- albümler ve sanatçılar
    public override async Task<IReadOnlyList<AlbumInfo>> SearchAlbumsAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<AlbumInfo>();
        var take = Math.Clamp(limit, 1, 25);
        var json = await AmpGetAsync(
            $"/v1/catalog/{Storefront}/search?term={Uri.EscapeDataString(query.Trim())}&types=albums&limit={take}&l={Language}", ct).ConfigureAwait(false);
        var list = new List<AlbumInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("results", out var results) &&
            results.TryGetProperty("albums", out var albums) &&
            albums.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                var a = ParseAlbum(item);
                if (a != null && AlbumMatchesQuery(a, query)) list.Add(a);
            }
        }
        return list;
    }

    private static AlbumInfo? ParseAlbum(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!item.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object) return null;
        var name = GetString(attr, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var art = string.Empty;
        if (attr.TryGetProperty("artwork", out var artEl) && artEl.ValueKind == JsonValueKind.Object) art = GetString(artEl, "url");
        var rel = GetString(attr, "releaseDate");
        var year = rel.Length >= 4 ? rel[..4] : string.Empty;
        var count = 0;
        if (attr.TryGetProperty("trackCount", out var tc) && tc.ValueKind == JsonValueKind.Number) count = tc.GetInt32();
        return new AlbumInfo
        {
            Id = id,
            SourceId = "apple",
            Name = name,
            Artist = GetString(attr, "artistName"),
            ArtworkUrl = AppleArtwork(art),
            Year = year,
            TrackCount = count,
            SourceUrl = $"https://music.apple.com/{Storefront}/album/{id}",
            Extra = id
        };
    }

    private static string NormalizeAppleId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = segs.Length - 1; i >= 0; i--)
            {
                if (!segs[i].Equals("album", StringComparison.OrdinalIgnoreCase) &&
                    !segs[i].Equals("artist", StringComparison.OrdinalIgnoreCase) &&
                    !segs[i].Equals("song", StringComparison.OrdinalIgnoreCase))
                    return segs[i];
            }
            return segs.Length > 0 ? segs[^1] : string.Empty;
        }
        var slash = s.LastIndexOf('/');
        if (slash >= 0) s = s[(slash + 1)..];
        return s.Trim();
    }

    public override async Task<AlbumInfo?> GetAlbumAsync(string albumIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizeAppleId(albumIdOrUrl);
        if (id.Length == 0) return null;
        var json = await AmpGetAsync($"/v1/catalog/{Storefront}/albums/{Uri.EscapeDataString(id)}?l={Language}", ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray()) return ParseAlbum(item);
            }
        }
        catch (JsonException) { }
        return null;
    }

    public override async Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizeAppleId(albumIdOrUrl);
        if (id.Length == 0) return Array.Empty<Track>();
        var json = await AmpGetAsync($"/v1/catalog/{Storefront}/albums/{Uri.EscapeDataString(id)}?include=tracks&l={Language}", ct).ConfigureAwait(false);
        var list = new List<Track>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
            foreach (var album in data.EnumerateArray())
            {
                if (!album.TryGetProperty("relationships", out var rels) || rels.ValueKind != JsonValueKind.Object) continue;
                if (!rels.TryGetProperty("tracks", out var tracksRel) || tracksRel.ValueKind != JsonValueKind.Object) continue;
                if (!tracksRel.TryGetProperty("data", out var tracks) || tracks.ValueKind != JsonValueKind.Array) continue;
                foreach (var t in tracks.EnumerateArray())
                {
                    var track = ParseTrack(t);
                    if (track != null) list.Add(track);
                }
                break;
            }
        }
        catch (JsonException) { }
        return list;
    }

    public override async Task<IReadOnlyList<ArtistInfo>> SearchArtistsAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<ArtistInfo>();
        var take = Math.Clamp(limit, 1, 25);
        var json = await AmpGetAsync(
            $"/v1/catalog/{Storefront}/search?term={Uri.EscapeDataString(query.Trim())}&types=artists&limit={take}&l={Language}", ct).ConfigureAwait(false);
        var list = new List<ArtistInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out var results) &&
                results.TryGetProperty("artists", out var artists) &&
                artists.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    var a = ParseArtistItem(item);
                    if (a != null && ArtistMatchesQuery(a.Name, query)) list.Add(a);
                }
            }
        }
        catch (JsonException) { }
        return list;
    }

    private static ArtistInfo? ParseArtistItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!item.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object) return null;
        var name = GetString(attr, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var art = string.Empty;
        if (attr.TryGetProperty("artwork", out var artEl) && artEl.ValueKind == JsonValueKind.Object) art = GetString(artEl, "url");
        var url = GetString(attr, "url");
        return new ArtistInfo
        {
            Id = id,
            SourceId = "apple",
            Name = name,
            ArtworkUrl = AppleArtwork(art),
            Subtitle = Loc.Tr("Sanatçı"),
            SourceUrl = string.IsNullOrWhiteSpace(url) ? $"https://music.apple.com/{Storefront}/artist/{id}" : url,
            Extra = name
        };
    }

    public override async Task<ArtistInfo?> GetArtistAsync(string artistIdOrUrl, CancellationToken ct = default)
    {
        var id = NormalizeAppleId(artistIdOrUrl);
        if (id.Length == 0) return null;
        var json = await AmpGetAsync($"/v1/catalog/{Storefront}/artists/{Uri.EscapeDataString(id)}?l={Language}", ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray()) return ParseArtistItem(item);
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string FoldForMatch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.ToLowerInvariant();
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s)
        {
            var c = ch switch
            {
                'ı' or 'İ' or 'i' => 'i', 'ş' => 's', 'ğ' => 'g', 'ü' or 'û' => 'u', 'ö' => 'o', 'ç' => 'c',
                'â' or 'ä' or 'á' or 'à' => 'a', 'é' or 'è' or 'ê' or 'ë' => 'e', _ => ch
            };
            if (char.IsLetterOrDigit(c) || c == ' ') sb.Append(c);
            else sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public override async Task<IReadOnlyList<Track>> GetArtistTopTracksAsync(string artistIdOrUrl, int limit = 10, CancellationToken ct = default)
    {
        var artist = await GetArtistAsync(artistIdOrUrl, ct).ConfigureAwait(false);
        if (artist == null || string.IsNullOrWhiteSpace(artist.Name)) return Array.Empty<Track>();
        var json = await AmpGetAsync(
            $"/v1/catalog/{Storefront}/search?term={Uri.EscapeDataString(artist.Name)}&types=songs&limit=25&l={Language}", ct).ConfigureAwait(false);
        var list = new List<Track>();
        var fallback = new List<Track>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out var results) &&
                results.TryGetProperty("songs", out var songs) &&
                songs.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                var needle = FoldForMatch(artist.Name);
                foreach (var item in data.EnumerateArray())
                {
                    var t = ParseTrack(item);
                    if (t == null) continue;
                    if (fallback.Count < limit) fallback.Add(t);
                    if (needle.Length > 0 && FoldForMatch(t.Artist).Contains(needle, StringComparison.Ordinal))
                    {
                        list.Add(t);
                        if (list.Count >= limit) break;
                    }
                }
            }
        }
        catch (JsonException) { }
        return list.Count > 0 ? list : fallback.Take(limit).ToList();
    }

    public override async Task<IReadOnlyList<AlbumInfo>> GetArtistAlbumsAsync(string artistIdOrUrl, int limit = 12, CancellationToken ct = default)
    {
        var artist = await GetArtistAsync(artistIdOrUrl, ct).ConfigureAwait(false);
        if (artist == null || string.IsNullOrWhiteSpace(artist.Name)) return Array.Empty<AlbumInfo>();
        var take = Math.Clamp(limit, 1, 25);
        var json = await AmpGetAsync(
            $"/v1/catalog/{Storefront}/search?term={Uri.EscapeDataString(artist.Name)}&types=albums&limit=25&l={Language}", ct).ConfigureAwait(false);
        var matched = new List<AlbumInfo>();
        var fallback = new List<AlbumInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out var results) &&
                results.TryGetProperty("albums", out var albums) &&
                albums.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                var needle = FoldForMatch(artist.Name);
                foreach (var item in data.EnumerateArray())
                {
                    var a = ParseAlbum(item);
                    if (a == null) continue;
                    if (fallback.Count < take) fallback.Add(a);
                    if (needle.Length > 0 && FoldForMatch(a.Artist).Contains(needle, StringComparison.Ordinal))
                    {
                        matched.Add(a);
                        if (matched.Count >= take) break;
                    }
                }
            }
        }
        catch (JsonException) { }
        return matched.Count > 0 ? matched : fallback;
    }

    private static PlaylistInfo? ParsePlaylist(JsonElement item, string category)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!item.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object) return null;

        var name = GetString(attr, "name");
        if (string.IsNullOrWhiteSpace(name)) name = "Apple Music Listesi";

        var description = string.Empty;
        if (attr.TryGetProperty("description", out var descEl))
        {
            if (descEl.ValueKind == JsonValueKind.String) description = descEl.GetString() ?? string.Empty;
            else if (descEl.ValueKind == JsonValueKind.Object)
            {
                description = GetString(descEl, "short") ?? GetString(descEl, "standard") ?? string.Empty;
            }
        }

        var artwork = string.Empty;
        if (attr.TryGetProperty("artwork", out var artEl) && artEl.ValueKind == JsonValueKind.Object)
            artwork = GetString(artEl, "url");

        int count = 0;
        if (attr.TryGetProperty("trackCount", out var tcEl) && tcEl.ValueKind == JsonValueKind.Number) count = tcEl.GetInt32();

        var kind = GetString(attr, "playlistType");
        var isLibrary = id.StartsWith("p.", StringComparison.OrdinalIgnoreCase);
        return new PlaylistInfo
        {
            Id = id,
            SourceId = "apple",
            Name = name,
            Description = description,
            Owner = GetString(attr, "curatorName") ?? "Apple Music",
            ArtworkUrl = AppleArtwork(artwork),
            TrackCount = count,
            SourceUrl = isLibrary ? $"https://music.apple.com/library/playlist/{id}" : $"https://music.apple.com/{Storefront}/playlist/{id}",
            Extra = id,
            IsEditable = false,
            Category = category
        };
    }

    private static Track? ParseTrack(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (!item.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object) return null;

        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var title = GetString(attr, "name");
        if (string.IsNullOrWhiteSpace(title)) return null;

        var artist = GetString(attr, "artistName");
        var album = GetString(attr, "albumName");
        long durationMs = 0;
        if (attr.TryGetProperty("durationInMillis", out var dEl) && dEl.ValueKind == JsonValueKind.Number)
            durationMs = dEl.GetInt64();

        var art = string.Empty;
        if (attr.TryGetProperty("artwork", out var artEl) && artEl.ValueKind == JsonValueKind.Object)
            art = GetString(artEl, "url");

        // Önizleme oynatma bu sürümde kapalı: parçalar bağlı diğer kaynaklardan eşleşen akışla çalar.
        return new Track
        {
            Id = "apple:" + id,
            Title = title,
            Artist = string.IsNullOrWhiteSpace(artist) ? "Apple Music" : artist,
            Album = album ?? string.Empty,
            ArtworkUrl = AppleArtwork(art),
            Duration = TimeSpan.FromMilliseconds(Math.Max(0, durationMs)),
            SourceId = "apple",
            SourceUrl = $"https://music.apple.com/{Storefront}/song/{id}",
            Extra = "apple:" + id,
            IsPreview = false,
            Downloadable = false,
            DownloadExtension = null
        };
    }

    private static string? AppleArtwork(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return url.Replace("{w}x{h}", "600x600").Replace("{w}", "600").Replace("{h}", "600");
    }

    public static string NormalizePlaylistId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        if (s.StartsWith("pl.", StringComparison.OrdinalIgnoreCase)) return s;
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = segments.Length - 1; i >= 0; i--)
            {
                if (segments[i].StartsWith("pl.", StringComparison.OrdinalIgnoreCase)) return segments[i];
            }
            return segments.Length > 0 ? segments[^1] : string.Empty;
        }
        var idx = s.LastIndexOf('/');
        return idx >= 0 ? s[(idx + 1)..].Trim() : s;
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        };
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
