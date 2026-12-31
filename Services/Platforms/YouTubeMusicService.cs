using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoundRay.Models;
using YoutubeExplode;

namespace SoundRay.Services.Platforms;

/// <summary>
/// YouTube Music kataloğu (InnerTube WEB_REMIX istemcisi) ile arama, liste ve parça listesi çeker;
/// ses akışını ve indirmeyi yt-dlp ile çözer. Hesap çerezleri (cookies.txt) tanımlıysa kullanıcının
/// kitaplığındaki listeler de getirilir ve Premium hesaplarda en yüksek ses kalitesi kullanılır.
/// InnerTube (WEB_REMIX) istekleri ve yanıt ayrıştırma tamamen bu projeye aittir; hesap
/// kimliği gerektirmeyen akış çözümü için YoutubeExplode kütüphanesinden yararlanılır.
/// </summary>
public class YouTubeMusicService : MusicServiceBase
{
    private const string EndpointBase = "https://music.youtube.com/youtubei/v1/";
    private const string ClientName = "WEB_REMIX";
    private const string ClientNameId = "67";
    private const string SongsFilter = "EgWKAQIIAWoMEA4QChADEAQQCRAF";

    private readonly YoutubeClient _yt = new();
    private readonly SettingsService _settings;
    private string? _visitorData;

    public YouTubeMusicService(SettingsService settings)
    {
        _settings = settings;
    }

    public override string Id => "ytmusic";
    public override string Name => "YouTube Music";
    public override string Glyph => "\uE768";
    public override string BrandColor => "#FF0033";
    public override string Tagline => "Milyonlarca şarkı, akış ve indirme";
    public override string Description =>
        "YouTube Music kataloğunda şarkı arar; akışı yt-dlp ile doğrudan uygulamada oynatır ve diske indirir. API anahtarı gerekmez. Hesap bağlanırsa kendi listelerin görünür ve Premium'da 256 kbps kalite kullanılır.";

    public bool HasAccount => !string.IsNullOrWhiteSpace(CookiesFilePath) && File.Exists(CookiesFilePath);
    private string CookiesFilePath => Environment.ExpandEnvironmentVariables(_settings.Settings.YtMusicCookiesPath ?? string.Empty);

    private string? _cachedCookieHeader;
    private string? _cachedSapisid;
    private DateTime _cachedCookieWrite;

    public override string StatusText
    {
        get
        {
            if (!HasAccount) return "Hesap bağlı değil · Arama hazır";
            var who = string.IsNullOrWhiteSpace(_settings.Settings.YtMusicAccountName) ? string.Empty : $" · {_settings.Settings.YtMusicAccountName}";
            return _settings.Settings.YtMusicPremium ? $"Hesap bağlı{who} · Premium (256 kbps)" : $"Hesap bağlı{who}";
        }
    }

    private readonly object _cookieLock = new();

    private (string? CookieHeader, string? Sapisid) GetAuthCookies()
    {
        try
        {
            if (!HasAccount) return (null, null);
            var path = CookiesFilePath;
            var write = File.GetLastWriteTimeUtc(path);
            lock (_cookieLock)
            {
                if (_cachedCookieHeader != null && write == _cachedCookieWrite)
                    return (_cachedCookieHeader, _cachedSapisid);
            }

            var pairs = new List<string>();
            string? sapisid = null;
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase)) line = line["#HttpOnly_".Length..];
                else if (line.StartsWith('#')) continue;
                var parts = line.Split('\t');
                if (parts.Length < 7) continue;
                var domain = parts[0].TrimStart('.').ToLowerInvariant();
                if (!domain.EndsWith("youtube.com", StringComparison.Ordinal) && !domain.EndsWith("google.com", StringComparison.Ordinal)) continue;
                var name = parts[5].Trim();
                var value = parts[6].Trim();
                if (name.Length == 0 || value.Length == 0) continue;
                pairs.Add($"{name}={value}");
                if (name is "SAPISID" or "__Secure-3PAPISID") sapisid = value;
            }

            var header = pairs.Count > 0 ? string.Join("; ", pairs) : null;
            lock (_cookieLock)
            {
                _cachedCookieHeader = header;
                _cachedSapisid = sapisid;
                _cachedCookieWrite = write;
            }
            return (header, sapisid);
        }
        catch
        {
            return (null, null);
        }
    }

    private void ApplyAuth(HttpRequestMessage req)
    {
        var (cookieHeader, sapisid) = GetAuthCookies();
        if (string.IsNullOrEmpty(cookieHeader)) return;
        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        if (!string.IsNullOrEmpty(sapisid))
        {
            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var origin = "https://music.youtube.com";
                var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{ts} {sapisid} {origin}"))).ToLowerInvariant();
                req.Headers.TryAddWithoutValidation("Authorization", $"SAPISIDHASH {ts}_{hash}");
                req.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");
                req.Headers.TryAddWithoutValidation("X-Origin", origin);
            }
            catch { }
        }
    }

    /// <summary>Kaydedilen çerez dosyasını doğrular; hesap erişimi ve kaliteyi döndürür.</summary>
    public async Task<(bool Ok, bool Premium, string Message)> VerifyAccountAsync(CancellationToken ct = default)
        => await YtDlp.CheckAccountAsync(CookiesFilePath, ct).ConfigureAwait(false);

    // ---------------------------------------------------------------- albümler ve sanatçılar
    private const string AlbumsFilter = "EgWKAQIYAWoKEAkQChAFEAMQBA%3D%3D";
    private const string ArtistsFilter = "EgWKAQIgAWoKEAkQChAFEAMQBA%3D%3D";

    private async Task<List<JsonElement>> SearchRowsAsync(string query, string filterParams, CancellationToken ct)
    {
        var version = ClientVersion;
        var body = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["params"] = filterParams,
            ["context"] = new Dictionary<string, object?>
            {
                ["client"] = new Dictionary<string, object?>
                {
                    ["clientName"] = ClientName,
                    ["clientVersion"] = version,
                    ["hl"] = "tr",
                    ["gl"] = "TR",
                    ["visitorData"] = _visitorData
                },
                ["user"] = new Dictionary<string, object?>()
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{EndpointBase}search?prettyPrint=false&hl=tr");
        req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", ClientNameId);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", version);
        if (!string.IsNullOrEmpty(_visitorData)) req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", _visitorData);
        ApplyAuth(req);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await SoundRayHttp.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);
        if (string.IsNullOrEmpty(_visitorData) &&
            doc.RootElement.TryGetProperty("responseContext", out var rc) &&
            rc.TryGetProperty("visitorData", out var vd) && vd.ValueKind == JsonValueKind.String)
        {
            _visitorData = vd.GetString();
        }

        var rows = new List<JsonElement>();
        CollectRenderers(doc.RootElement, "musicResponsiveListItemRenderer", rows);
        // JsonDocument using bloğuyla atılacağı için satırları klonla; aksi halde çağıran tarafta erişim hatası olur.
        for (var i = 0; i < rows.Count; i++) rows[i] = rows[i].Clone();
        return rows;
    }

    private static string FirstFlexText(JsonElement row)
    {
        if (!row.TryGetProperty("flexColumns", out var cols) || cols.ValueKind != JsonValueKind.Array) return string.Empty;
        foreach (var col in cols.EnumerateArray())
            return string.Concat(GetRuns(col).Select(r => r.Text)).Trim();
        return string.Empty;
    }

    private static List<string> SecondFlexParts(JsonElement row)
    {
        var parts = new List<string>();
        if (!row.TryGetProperty("flexColumns", out var cols) || cols.ValueKind != JsonValueKind.Array) return parts;
        var idx = 0;
        foreach (var col in cols.EnumerateArray())
        {
            if (idx++ != 1) continue;
            foreach (var run in GetRuns(col))
            {
                var t = run.Text.Trim();
                if (t.Length > 0 && t != "•" && t != "&" && t != "-" && t != "|") parts.Add(t);
            }
        }
        return parts;
    }

    private static string RowArtwork(JsonElement row)
    {
        string? artwork = null;
        if (row.TryGetProperty("thumbnail", out var thumb))
        {
            var nodes = new List<JsonElement>();
            CollectRenderers(thumb, "musicThumbnailRenderer", nodes);
            if (nodes.Count > 0 &&
                nodes[0].TryGetProperty("thumbnail", out var th) &&
                th.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in thumbs.EnumerateArray())
                {
                    if (t.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                        artwork = u.GetString();
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(artwork))
            return Regex.Replace(artwork!, @"=w\d+-h\d+[^=]*$", "=w544-h544-l90-rj");
        return string.Empty;
    }

    private static void CollectBrowseIds(JsonElement node, List<string> ids, int depth = 0)
    {
        if (depth > 16) return;
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in node.EnumerateObject())
            {
                if (p.Name == "browseId" && p.Value.ValueKind == JsonValueKind.String)
                {
                    var v = p.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) ids.Add(v!);
                }
                else
                {
                    CollectBrowseIds(p.Value, ids, depth + 1);
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in node.EnumerateArray()) CollectBrowseIds(it, ids, depth + 1);
        }
    }

    private static string PickBrowseId(JsonElement row, params string[] prefixes)
    {
        var ids = new List<string>();
        CollectBrowseIds(row, ids);
        foreach (var pref in prefixes)
        {
            foreach (var id in ids)
            {
                if (id.StartsWith(pref, StringComparison.OrdinalIgnoreCase)) return id;
            }
        }
        return string.Empty;
    }

    private static AlbumInfo? ParseAlbumRow(JsonElement row)
    {
        var title = FirstFlexText(row);
        if (string.IsNullOrWhiteSpace(title)) return null;
        var browseId = PickBrowseId(row, "MPRE", "OLAK5");
        if (browseId.Length == 0) return null;

        var parts = SecondFlexParts(row);
        var year = parts.FirstOrDefault(p => Regex.IsMatch(p, @"^(19|20)\d{2}$")) ?? string.Empty;
        var artist = string.Empty;
        foreach (var p in parts)
        {
            if (p == year) continue;
            if (Regex.IsMatch(p, @"^(Albüm|Album|Single|EP|Albümü)$", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(p, @"^\d{4}$")) continue;
            artist = p;
            break;
        }

        return new AlbumInfo
        {
            Id = browseId,
            SourceId = "ytmusic",
            Name = title,
            Artist = artist,
            ArtworkUrl = RowArtwork(row),
            Year = year,
            SourceUrl = $"https://music.youtube.com/browse/{browseId}",
            Extra = browseId
        };
    }

    public override async Task<IReadOnlyList<AlbumInfo>> SearchAlbumsAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<AlbumInfo>();
        try
        {
            var rows = await SearchRowsAsync(query.Trim(), AlbumsFilter, ct).ConfigureAwait(false);
            var list = new List<AlbumInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var album = ParseAlbumRow(row);
                if (album == null || !seen.Add(album.Id)) continue;
                // InnerTube eşleşme yoksa ilgisiz öneri albümleri döndürebilir (ör. çocuk şarkıları); sorguyla ilgisizleri ele.
                if (!AlbumMatchesQuery(album, query)) continue;
                list.Add(album);
                if (list.Count >= limit) break;
            }
            return list;
        }
        catch (OperationCanceledException) { throw; }
        catch { return Array.Empty<AlbumInfo>(); }
    }

    public override async Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumIdOrUrl, CancellationToken ct = default)
    {
        var id = (albumIdOrUrl ?? string.Empty).Trim();
        if (id.Length == 0) return Array.Empty<Track>();
        string browseId;
        if (id.StartsWith("MPRE", StringComparison.OrdinalIgnoreCase)) browseId = id;
        else if (id.StartsWith("VL", StringComparison.OrdinalIgnoreCase)) browseId = id;
        else browseId = "VL" + id;

        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var raw = await PostInnerTubeAsync("browse", new Dictionary<string, object?> { ["browseId"] = browseId }, ct).ConfigureAwait(false);

        // Albüm sayfasındaki başlıktan albüm adı ve sanatçıyı al; parça satırlarında bunlar yok.
        string albumTitle = string.Empty, albumArtist = string.Empty;
        try
        {
            using var headerDoc = JsonDocument.Parse(raw);
            var headers = new List<JsonElement>();
            CollectRenderers(headerDoc.RootElement, "musicDetailHeaderRenderer", headers);
            if (headers.Count == 0) CollectRenderers(headerDoc.RootElement, "musicResponsiveHeaderRenderer", headers);
            if (headers.Count > 0)
            {
                var h = headers[0];
                if (h.TryGetProperty("title", out var titleEl))
                    albumTitle = string.Concat(GetRuns(titleEl).Select(r => r.Text)).Trim();
                // Sanatçı adı albüm başlığında straplineTextOne alanında gelir (ör. "Tarkan").
                if (h.TryGetProperty("straplineTextOne", out var strapEl))
                    albumArtist = string.Concat(GetRuns(strapEl).Select(r => r.Text)).Trim();
                if (albumArtist.Length == 0 && h.TryGetProperty("subtitle", out var subEl))
                {
                    foreach (var part in GetRuns(subEl).Select(r => r.Text.Trim(' ', '•', '·')))
                    {
                        if (part.Length == 0) continue;
                        if (Regex.IsMatch(part, @"^\d{4}$") || Regex.IsMatch(part, @"^(Albüm|Album|Single|EP|Albümü)$", RegexOptions.IgnoreCase)) continue;
                        albumArtist = part;
                        break;
                    }
                }
            }
        }
        catch { }

        AddPlaylistRows(raw, tracks, seen);
        foreach (var t in tracks)
        {
            if (albumTitle.Length > 0 && string.IsNullOrWhiteSpace(t.Album)) t.Album = albumTitle;
            if (albumArtist.Length > 0 && (string.IsNullOrWhiteSpace(t.Artist) || t.Artist == "YouTube Music")) t.Artist = albumArtist;
        }
        var tokens = ExtractContinuations(raw);
        for (var page = 0; page < 4 && tracks.Count < 300; page++)
        {
            var next = tokens.FirstOrDefault(t => !used.Contains(t));
            if (string.IsNullOrWhiteSpace(next)) break;
            used.Add(next);
            string nextRaw;
            try
            {
                nextRaw = await PostInnerTubeAsync("browse", new Dictionary<string, object?> { ["continuation"] = next }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch { break; }
            AddPlaylistRows(nextRaw, tracks, seen);
            foreach (var t in ExtractContinuations(nextRaw))
                if (!used.Contains(t)) tokens.Add(t);
        }
        return tracks;
    }

    public override async Task<IReadOnlyList<ArtistInfo>> SearchArtistsAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<ArtistInfo>();
        try
        {
            var rows = await SearchRowsAsync(query.Trim(), ArtistsFilter, ct).ConfigureAwait(false);
            var list = new List<ArtistInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wanted = NormalizeForMatch(query);
            foreach (var row in rows)
            {
                var name = FirstFlexText(row);
                if (string.IsNullOrWhiteSpace(name)) continue;
                // InnerTube yanıtı benzer/önerilen sanatçı satırlarını da içerebilir; sorguyla ilgisizleri ele.
                var candidate = NormalizeForMatch(name);
                if (wanted.Length > 0 && !candidate.Contains(wanted, StringComparison.Ordinal) && !wanted.Contains(candidate, StringComparison.Ordinal))
                    continue;
                var browseId = PickBrowseId(row, "UC", "MPLA");
                if (browseId.Length == 0) continue;
                var id = browseId + "|" + name;
                if (!seen.Add(id)) continue;
                list.Add(new ArtistInfo
                {
                    Id = id,
                    SourceId = "ytmusic",
                    Name = name,
                    ArtworkUrl = RowArtwork(row),
                    Subtitle = Loc.Tr("Sanatçı"),
                    SourceUrl = $"https://music.youtube.com/channel/{browseId}",
                    Extra = name
                });
                if (list.Count >= limit) break;
            }
            return list;
        }
        catch (OperationCanceledException) { throw; }
        catch { return Array.Empty<ArtistInfo>(); }
    }

    private static string YtArtistName(string idOrUrl)
    {
        var s = (idOrUrl ?? string.Empty).Trim();
        var bar = s.IndexOf('|');
        if (bar >= 0 && bar + 1 < s.Length) return s[(bar + 1)..].Trim();
        return s;
    }

    public override async Task<IReadOnlyList<Track>> GetArtistTopTracksAsync(string artistIdOrUrl, int limit = 10, CancellationToken ct = default)
    {
        var name = YtArtistName(artistIdOrUrl);
        if (name.Length == 0) return Array.Empty<Track>();
        try
        {
            var rows = await SearchRowsAsync(name, SongsFilter, ct).ConfigureAwait(false);
            var all = new List<Track>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var t = ParseRow(row);
                if (t == null || !seen.Add(t.Id)) continue;
                all.Add(t);
            }
            // Yalnızca adı eşleşen parçalar; aynı adlı parçalar (farklı albüm sürümleri) bir kez gösterilir.
            var matched = new List<Track>();
            var titles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in all)
            {
                if (!ArtistNameMatches(t.Artist, name)) continue;
                if (!titles.Add(NormalizeForMatch(LyricsService.CleanTitle(t.Title)))) continue;
                matched.Add(t);
                if (matched.Count >= limit) break;
            }
            return matched.Count > 0 ? matched : all.Take(limit).ToList();
        }
        catch (OperationCanceledException) { throw; }
        catch { return Array.Empty<Track>(); }
    }

    // ---------------------------------------------------------------- sanatçı adı eşleştirme
    private static string NormalizeForMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lower = text.ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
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

    /// <summary>"Tarkan" ile "OZ Tarkan" / "Tarkan Aslan" karışmaz; "Tarkan feat. X" eşleşir.</summary>
    private static bool ArtistNameMatches(string? rowArtist, string name)
    {
        var target = NormalizeForMatch(name);
        if (target.Length == 0) return false;
        var row = NormalizeForMatch(rowArtist);
        if (row.Length == 0) return false;
        if (row == target) return true;
        foreach (var sep in new[] { " feat ", " ft ", " with " })
        {
            var idx = row.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0 && row[..idx].Trim() == target) return true;
        }
        return false;
    }

    public override async Task<IReadOnlyList<AlbumInfo>> GetArtistAlbumsAsync(string artistIdOrUrl, int limit = 12, CancellationToken ct = default)
    {
        var name = YtArtistName(artistIdOrUrl);
        if (name.Length == 0) return Array.Empty<AlbumInfo>();
        try
        {
            var rows = await SearchRowsAsync(name, AlbumsFilter, ct).ConfigureAwait(false);
            var all = new List<AlbumInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var a = ParseAlbumRow(row);
                if (a == null || !seen.Add(a.Id)) continue;
                all.Add(a);
            }
            // Yalnızca sanatçısı birebir eşleşen albümler (benzer adlı sanatçıların albümleri karışmaz).
            return all.Where(a => ArtistNameMatches(a.Artist, name)).Take(limit).ToList();
        }
        catch (OperationCanceledException) { throw; }
        catch { return Array.Empty<AlbumInfo>(); }
    }

    private static string ClientVersion => $"1.{DateTime.UtcNow.AddDays(-3):yyyyMMdd}.01.00";

    public override async Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<Track>();
        limit = Math.Clamp(limit, 1, 40);

        try
        {
            var tracks = await SearchInnerTubeAsync(query, limit, ct).ConfigureAwait(false);
            if (tracks.Count > 0) return tracks;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* InnerTube başarısız olursa klasik YouTube aramasına düş */ }

        return await SearchFallbackAsync(query, limit, ct).ConfigureAwait(false);
    }

    private async Task<List<Track>> SearchInnerTubeAsync(string query, int limit, CancellationToken ct)
    {
        var version = ClientVersion;
        var body = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["params"] = SongsFilter,
            ["context"] = new Dictionary<string, object?>
            {
                ["client"] = new Dictionary<string, object?>
                {
                    ["clientName"] = ClientName,
                    ["clientVersion"] = version,
                    ["hl"] = "en",
                    ["gl"] = "TR",
                    ["visitorData"] = _visitorData
                },
                ["user"] = new Dictionary<string, object?>()
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{EndpointBase}search?prettyPrint=false&hl=en");
        req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", ClientNameId);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", version);
        if (!string.IsNullOrEmpty(_visitorData))
            req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", _visitorData);
        ApplyAuth(req);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await SoundRayHttp.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);

        // Ziyaretçi kimliği: sonraki isteklerde gönderilir.
        if (string.IsNullOrEmpty(_visitorData) &&
            doc.RootElement.TryGetProperty("responseContext", out var rc) &&
            rc.TryGetProperty("visitorData", out var vd) && vd.ValueKind == JsonValueKind.String)
        {
            _visitorData = vd.GetString();
        }

        var rows = new List<JsonElement>();
        CollectRenderers(doc.RootElement, "musicResponsiveListItemRenderer", rows);

        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var track = ParseRow(row);
            if (track == null) continue;
            if (seen.Add(track.Id)) tracks.Add(track);
            if (tracks.Count >= limit) break;
        }
        return tracks;
    }

    private async Task<IReadOnlyList<Track>> SearchFallbackAsync(string query, int limit, CancellationToken ct)
    {
        var list = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var v in _yt.Search.GetVideosAsync(query, ct).ConfigureAwait(false))
        {
            var id = v.Id.Value;
            if (!seen.Add(id)) continue;
            list.Add(new Track
            {
                Id = "ytmusic:" + id,
                Title = v.Title,
                Artist = string.IsNullOrWhiteSpace(v.Author.ChannelTitle) ? "YouTube" : v.Author.ChannelTitle,
                Album = "YouTube",
                ArtworkUrl = $"https://i.ytimg.com/vi/{id}/hqdefault.jpg",
                Duration = v.Duration ?? TimeSpan.Zero,
                SourceId = "ytmusic",
                SourceUrl = v.Url,
                Extra = id,
                IsLive = v.Duration == null,
                Downloadable = v.Duration != null,
                DownloadExtension = "m4a"
            });
            if (list.Count >= limit) break;
        }
        return list;
    }

    private static Track? ParseRow(JsonElement row)
    {
        try
        {
            string title = string.Empty;
            string artist = string.Empty;
            string album = string.Empty;
            TimeSpan duration = TimeSpan.Zero;

            if (row.TryGetProperty("flexColumns", out var cols) && cols.ValueKind == JsonValueKind.Array)
            {
                var colIndex = 0;
                foreach (var col in cols.EnumerateArray())
                {
                    var runs = GetRuns(col);
                    if (colIndex == 0)
                    {
                        title = string.Concat(runs.Select(r => r.Text)).Trim();
                    }
                    else if (colIndex == 1)
                    {
                        var parts = runs.Select(r => r.Text.Trim())
                            .Where(t => t.Length > 0 && t != "•" && t != "&" && t != "-" && t != "|")
                            .ToList();
                        var durIdx = parts.FindIndex(t => Regex.IsMatch(t, @"^\d{1,2}:\d{2}(:\d{2})?$"));
                        if (durIdx >= 0)
                        {
                            duration = ParseDuration(parts[durIdx]);
                            parts.RemoveAt(durIdx);
                        }
                        if (parts.Count > 0) artist = parts[0];
                        if (parts.Count > 1) album = string.Join(" ", parts.Skip(1));
                    }
                    colIndex++;
                }
            }

            // Sabit sütunda süre olabilir
            if (duration == TimeSpan.Zero && row.TryGetProperty("fixedColumns", out var fixedCols) && fixedCols.ValueKind == JsonValueKind.Array)
            {
                foreach (var fc in fixedCols.EnumerateArray())
                {
                    foreach (var r in GetRuns(fc))
                    {
                        var t = r.Text.Trim();
                        if (Regex.IsMatch(t, @"^\d{1,2}:\d{2}(:\d{2})?$")) { duration = ParseDuration(t); break; }
                    }
                }
            }

            var videoId = ExtractVideoId(row);
            if (videoId.Length != 11 || string.IsNullOrWhiteSpace(title)) return null;

            string? artwork = null;
            if (row.TryGetProperty("thumbnail", out var thumb))
            {
                var nodes = new List<JsonElement>();
                CollectRenderers(thumb, "musicThumbnailRenderer", nodes);
                if (nodes.Count > 0 &&
                    nodes[0].TryGetProperty("thumbnail", out var th) &&
                    th.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in thumbs.EnumerateArray())
                    {
                        if (t.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                            artwork = u.GetString();
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(artwork))
                artwork = Regex.Replace(artwork!, @"=w\d+-h\d+[^=]*$", "=w544-h544-l90-rj");
            else
                artwork = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

            return new Track
            {
                Id = "ytmusic:" + videoId,
                Title = title,
                Artist = string.IsNullOrWhiteSpace(artist) ? "YouTube Music" : artist,
                Album = album,
                ArtworkUrl = artwork,
                Duration = duration,
                SourceId = "ytmusic",
                SourceUrl = $"https://music.youtube.com/watch?v={videoId}",
                Extra = videoId,
                IsLive = duration == TimeSpan.Zero,
                Downloadable = true,
                DownloadExtension = "m4a"
            };
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct TextRun(string Text);

    private static List<TextRun> GetRuns(JsonElement node)
    {
        var result = new List<TextRun>();
        if (node.ValueKind != JsonValueKind.Object) return result;
        foreach (var prop in node.EnumerateObject())
        {
            if (prop.Name == "text" && prop.Value.ValueKind == JsonValueKind.String && node.TryGetProperty("runs", out _))
                continue;
            if (prop.Name == "runs" && prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var run in prop.Value.EnumerateArray())
                {
                    if (run.ValueKind == JsonValueKind.Object &&
                        run.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                        result.Add(new TextRun(txt.GetString() ?? string.Empty));
                }
                return result;
            }
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                var inner = GetRuns(prop.Value);
                if (inner.Count > 0) return inner;
            }
        }
        return result;
    }

    private static string ExtractVideoId(JsonElement row)
    {
        if (row.TryGetProperty("playlistItemData", out var pid) &&
            pid.TryGetProperty("videoId", out var pv) && pv.ValueKind == JsonValueKind.String)
            return pv.GetString() ?? string.Empty;

        if (row.TryGetProperty("overlay", out var overlay))
        {
            var nodes = new List<JsonElement>();
            CollectRenderers(overlay, "musicPlayButtonRenderer", nodes);
            foreach (var n in nodes)
            {
                var id = ReadWatchId(n, "playNavigationEndpoint");
                if (id.Length == 11) return id;
            }
        }

        if (row.TryGetProperty("navigationEndpoint", out _))
        {
            var id = ReadWatchId(row, "navigationEndpoint");
            if (id.Length == 11) return id;
        }
        return string.Empty;
    }

    private static string ReadWatchId(JsonElement node, string endpointName)
    {
        if (!node.TryGetProperty(endpointName, out var ep)) return string.Empty;
        if (ep.TryGetProperty("watchEndpoint", out var we) && we.TryGetProperty("videoId", out var vid) && vid.ValueKind == JsonValueKind.String)
            return vid.GetString() ?? string.Empty;
        if (ep.TryGetProperty("reelWatchEndpoint", out var rw) && rw.TryGetProperty("videoId", out var rvid) && rvid.ValueKind == JsonValueKind.String)
            return rvid.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static void CollectRenderers(JsonElement node, string rendererName, List<JsonElement> output)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Name == rendererName && prop.Value.ValueKind == JsonValueKind.Object)
                        output.Add(prop.Value);
                    else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        CollectRenderers(prop.Value, rendererName, output);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    CollectRenderers(item, rendererName, output);
                break;
        }
    }

    private static TimeSpan ParseDuration(string text)
    {
        var parts = text.Split(':');
        try
        {
            if (parts.Length == 2)
                return new TimeSpan(0, int.Parse(parts[0]), int.Parse(parts[1]));
            if (parts.Length == 3)
                return new TimeSpan(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
        }
        catch { }
        return TimeSpan.Zero;
    }

    private static string VideoIdOf(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Extra) && track.Extra!.Length == 11) return track.Extra;
        var idx = track.Id.LastIndexOf(':');
        return idx >= 0 ? track.Id[(idx + 1)..] : track.Id;
    }

    public override async Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default)
    {
        var videoId = VideoIdOf(track);
        var audio = await YtDlp.ResolveAudioAsync(videoId, ct).ConfigureAwait(false);
        return new StreamInfo(audio.Url, audio.UserAgent ?? SoundRayHttp.UserAgent, BitrateKbps: audio.BitrateKbps, Format: audio.Format);
    }

    public override async Task<string> DownloadAsync(Track track, string directory, string? ffmpegPath,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        System.IO.Directory.CreateDirectory(directory);
        var videoId = VideoIdOf(track);
        var convert = !string.IsNullOrWhiteSpace(ffmpegPath) && System.IO.File.Exists(ffmpegPath);
        var (tempPath, ext) = await YtDlp.DownloadAudioAsync(videoId, directory, Guid.NewGuid().ToString("N"),
            p => progress?.Report(convert ? p * 0.9 : p), ct).ConfigureAwait(false);

        try
        {
            if (ext == "m4a" || ext == "mp4")
                System.IO.File.SetAttributes(tempPath, System.IO.File.GetAttributes(tempPath) & ~System.IO.FileAttributes.ReadOnly);

            if (convert && ext != "mp3")
            {
                progress?.Report(92);
                var baseName = SoundRayHttp.SanitizeFileName($"{track.DisplayArtist} - {track.Title}");
                var finalPath = SoundRayHttp.UniquePath(directory, baseName, "mp3");
                var ok = await ConvertToMp3Async(ffmpegPath!, tempPath, finalPath, track, ct).ConfigureAwait(false);
                if (ok)
                {
                    try { System.IO.File.Delete(tempPath); } catch { }
                    progress?.Report(100);
                    return finalPath;
                }
                // dönüştürme başarısız olduysa orijinal ses dosyasını sakla
            }

            var name = SoundRayHttp.SanitizeFileName($"{track.DisplayArtist} - {track.Title}");
            var originalFinal = SoundRayHttp.UniquePath(directory, name, ext);
            System.IO.File.Move(tempPath, originalFinal, overwrite: true);
            progress?.Report(100);
            return originalFinal;
        }
        catch
        {
            try { if (System.IO.File.Exists(tempPath)) System.IO.File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static async Task<bool> ConvertToMp3Async(string ffmpegPath, string input, string output, Track track, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(input);
            psi.ArgumentList.Add("-vn");
            psi.ArgumentList.Add("-codec:a");
            psi.ArgumentList.Add("libmp3lame");
            psi.ArgumentList.Add("-q:a");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"title={track.Title}");
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"artist={track.DisplayArtist}");
            if (!string.IsNullOrWhiteSpace(track.Album))
            {
                psi.ArgumentList.Add("-metadata");
                psi.ArgumentList.Add($"album={track.Album}");
            }
            psi.ArgumentList.Add(output);

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            _ = proc.StandardOutput.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { if (System.IO.File.Exists(output)) System.IO.File.Delete(output); } catch { }
                if (ct.IsCancellationRequested) throw;
                return false;
            }
            await errTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 && System.IO.File.Exists(output))
            {
                try { System.IO.File.Delete(output); } catch { }
            }
            return proc.ExitCode == 0 && System.IO.File.Exists(output) && new System.IO.FileInfo(output).Length > 1024;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    public override bool CanDownloadTrack(Track track) => true;

    // ---------------------------------------------------------------- listeler (InnerTube browse)
    private const string CommunityPlaylistFilter = "EgeKAQQoAEABagwQDhAKEAMQBBAJEAU%3D";

    public override bool SupportsPlaylists => true;

    private async Task<string> PostInnerTubeAsync(string endpoint, Dictionary<string, object?> body, CancellationToken ct)
    {
        var version = ClientVersion;
        body["context"] = new Dictionary<string, object?>
        {
            ["client"] = new Dictionary<string, object?>
            {
                ["clientName"] = ClientName,
                ["clientVersion"] = version,
                ["hl"] = "en",
                ["gl"] = "TR",
                ["visitorData"] = _visitorData
            },
            ["user"] = new Dictionary<string, object?>()
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{EndpointBase}{endpoint}?prettyPrint=false&hl=en");
        req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", ClientNameId);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", version);
        if (!string.IsNullOrEmpty(_visitorData))
            req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", _visitorData);
        ApplyAuth(req);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await SoundRayHttp.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"YouTube Music isteği başarısız ({(int)resp.StatusCode}).", null, resp.StatusCode);

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (string.IsNullOrEmpty(_visitorData) &&
                doc.RootElement.TryGetProperty("responseContext", out var rc) &&
                rc.TryGetProperty("visitorData", out var vd) && vd.ValueKind == JsonValueKind.String)
            {
                _visitorData = vd.GetString();
            }
        }
        catch (JsonException) { }

        return raw;
    }

    public override async Task<IReadOnlyList<PlaylistSection>> GetPlaylistSectionsAsync(CancellationToken ct = default)
    {
        var sections = new List<PlaylistSection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Hesap bağlıysa kullanıcının kendi kitaplığındaki listeler en üstte
        if (HasAccount)
        {
            try
            {
                var raw = await PostInnerTubeAsync("browse", new Dictionary<string, object?>
                {
                    ["browseId"] = "FEmusic_library_landing"
                }, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var mine = new List<PlaylistInfo>();
                foreach (var p in ParseTwoRowPlaylists(doc.RootElement, Loc.Tr("Kitaplığın")))
                {
                    if (p.Id is "WL") continue;
                    if (seen.Add(p.Id)) mine.Add(p);
                }
                if (mine.Count > 0)
                {
                    sections.Add(new PlaylistSection
                    {
                        Title = Loc.Tr("Kitaplığın"),
                        SourceId = "ytmusic",
                        Items = mine
                    });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* hesap kitaplığı alınamadı; genel listelere devam et */ }
        }

        try
        {
            var raw = await PostInnerTubeAsync("browse", new Dictionary<string, object?>
            {
                ["browseId"] = "FEmusic_charts",
                ["formData"] = new Dictionary<string, object?> { ["selectedValues"] = new[] { "TR" } }
            }, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            CollectShelfSections(doc.RootElement, sections, seen);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        try
        {
            var raw = await PostInnerTubeAsync("browse", new Dictionary<string, object?>
            {
                ["browseId"] = "FEmusic_home"
            }, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            CollectShelfSections(doc.RootElement, sections, seen);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return sections;
    }

    private static void CollectShelfSections(JsonElement root, List<PlaylistSection> sections, HashSet<string> seen)
    {
        var shelves = new List<JsonElement>();
        CollectRenderers(root, "musicCarouselShelfRenderer", shelves);
        foreach (var shelf in shelves)
        {
            var title = string.Empty;
            if (shelf.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object)
            {
                if (header.TryGetProperty("title", out var ht))
                    title = string.Concat(GetRuns(ht).Select(r => r.Text)).Trim();
            }

            var playlists = ParseTwoRowPlaylists(shelf, title);
            var items = new List<PlaylistInfo>();
            foreach (var p in playlists)
            {
                if (seen.Add(p.Id)) items.Add(p);
            }

            if (items.Count == 0) continue;
            sections.Add(new PlaylistSection
            {
                Title = string.IsNullOrWhiteSpace(title) ? "Listeler" : title,
                SourceId = "ytmusic",
                Items = items
            });
        }
    }

    private static List<PlaylistInfo> ParseTwoRowPlaylists(JsonElement root, string category)
    {
        var renderers = new List<JsonElement>();
        CollectRenderers(root, "musicTwoRowItemRenderer", renderers);
        var list = new List<PlaylistInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in renderers)
        {
            string title = string.Empty;
            if (item.TryGetProperty("title", out var titleEl))
                title = string.Concat(GetRuns(titleEl).Select(r => r.Text)).Trim();

            var browseId = FindPlaylistBrowseId(item);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(browseId)) continue;

            var id = browseId.StartsWith("VL", StringComparison.Ordinal) ? browseId[2..] : browseId;
            if (!seen.Add(id)) continue;

            var subtitle = string.Empty;
            if (item.TryGetProperty("subtitle", out var subEl))
                subtitle = string.Join(" ", GetRuns(subEl).Select(r => r.Text.Trim()).Where(t => t.Length > 0));

            var owner = subtitle;
            var sep = subtitle.IndexOf(" • ", StringComparison.Ordinal);
            if (sep > 0) owner = subtitle[..sep].Trim();

            list.Add(new PlaylistInfo
            {
                Id = id,
                SourceId = "ytmusic",
                Name = title,
                Owner = owner,
                ArtworkUrl = FindThumbnailUrl(item),
                SourceUrl = $"https://music.youtube.com/playlist?list={id}",
                Extra = browseId,
                IsEditable = false,
                Category = category
            });
        }

        return list;
    }

    private static string FindPlaylistBrowseId(JsonElement node)
    {
        // 1) browseEndpoint (pageType = MUSIC_PAGE_TYPE_PLAYLIST)
        var browseId = FindPlaylistBrowseEndpoint(node, 0);
        if (!string.IsNullOrWhiteSpace(browseId)) return browseId;

        // 2) watchPlaylistEndpoint.playlistId (arama satırlarındaki oynat kaplaması)
        var playlistId = FindPropertyValue(node, "watchPlaylistEndpoint", "playlistId", 0);
        return string.IsNullOrWhiteSpace(playlistId) ? string.Empty : "VL" + playlistId;
    }

    private static string FindPlaylistBrowseEndpoint(JsonElement node, int depth)
    {
        if (depth > 24) return string.Empty;
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Name == "browseEndpoint" && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var be = prop.Value;
                        var bid = be.TryGetProperty("browseId", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(bid) && bid!.StartsWith("VL", StringComparison.Ordinal))
                            return bid;
                    }
                }
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        var found = FindPlaylistBrowseEndpoint(prop.Value, depth + 1);
                        if (!string.IsNullOrWhiteSpace(found)) return found;
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    var found = FindPlaylistBrowseEndpoint(item, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
                break;
        }
        return string.Empty;
    }

    private static string FindPropertyValue(JsonElement node, string objectName, string propertyName, int depth)
    {
        if (depth > 24) return string.Empty;
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Name == objectName && prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty(propertyName, out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString() ?? string.Empty;
                }
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        var found = FindPropertyValue(prop.Value, objectName, propertyName, depth + 1);
                        if (!string.IsNullOrWhiteSpace(found)) return found;
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    var found = FindPropertyValue(item, objectName, propertyName, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
                break;
        }
        return string.Empty;
    }

    private static string? FindThumbnailUrl(JsonElement node)
    {
        var thumbs = new List<JsonElement>();
        CollectRenderers(node, "musicThumbnailRenderer", thumbs);
        string? best = null;
        foreach (var renderer in thumbs)
        {
            if (!renderer.TryGetProperty("thumbnail", out var th) || !th.TryGetProperty("thumbnails", out var arr)
                || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var t in arr.EnumerateArray())
            {
                if (t.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                    best = u.GetString();
            }
        }
        if (best == null)
        {
            var urls = FindPropertyValue(node, "thumbnail", "url", 0);
            if (!string.IsNullOrWhiteSpace(urls)) best = urls;
        }
        return best;
    }

    public static string NormalizePlaylistBrowseId(string? playlistIdOrUrl)
    {
        if (string.IsNullOrWhiteSpace(playlistIdOrUrl)) return string.Empty;
        var s = playlistIdOrUrl.Trim();

        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            var query = uri.Query;
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0 && string.Equals(pair[..eq], "list", StringComparison.OrdinalIgnoreCase))
                {
                    var listId = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();
                    if (listId.Length > 0) return NormalizePlaylistBrowseId(listId);
                }
            }
            return string.Empty;
        }

        if (s.StartsWith("VL", StringComparison.Ordinal)) return s;
        return "VL" + s;
    }

    public override async Task<PlaylistInfo?> GetPlaylistAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        var browseId = NormalizePlaylistBrowseId(playlistIdOrUrl);
        if (string.IsNullOrWhiteSpace(browseId)) return null;

        var raw = await PostInnerTubeAsync("browse", new Dictionary<string, object?>
        {
            ["browseId"] = browseId
        }, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);
        return ParsePlaylistHeader(doc.RootElement, browseId);
    }

    private static PlaylistInfo? ParsePlaylistHeader(JsonElement root, string browseId)
    {
        var headers = new List<JsonElement>();
        CollectRenderers(root, "musicResponsiveHeaderRenderer", headers);
        if (headers.Count == 0)
        {
            // Bazı sayfalar (ör. albüm) musicDetailHeaderRenderer kullanır.
            CollectRenderers(root, "musicDetailHeaderRenderer", headers);
        }

        var title = string.Empty;
        var subtitle = string.Empty;
        var secondSubtitle = string.Empty;
        string? art = null;
        int? songCount = null;

        if (headers.Count > 0)
        {
            var h = headers[0];
            if (h.TryGetProperty("title", out var t))
                title = string.Concat(GetRuns(t).Select(r => r.Text)).Trim();
            if (h.TryGetProperty("subtitle", out var st))
                subtitle = string.Join(" ", GetRuns(st).Select(r => r.Text.Trim()).Where(x => x.Length > 0));
            if (h.TryGetProperty("secondSubtitle", out var ss))
                secondSubtitle = string.Join(" ", GetRuns(ss).Select(r => r.Text.Trim()).Where(x => x.Length > 0));
            art = FindThumbnailUrl(h);
        }

        if (string.IsNullOrWhiteSpace(title)) return null;

        var totalText = secondSubtitle + " " + subtitle;
        var m = Regex.Match(totalText, @"(\d+)\s+(?:songs?|tracks?|parça)", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var parsed)) songCount = parsed;

        var owner = string.Empty;
        foreach (var part in subtitle.Split('•', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.Trim();
            if (p.Length > 0) owner = p;
        }

        var id = browseId.StartsWith("VL", StringComparison.Ordinal) ? browseId[2..] : browseId;
        return new PlaylistInfo
        {
            Id = id,
            SourceId = "ytmusic",
            Name = title,
            Description = secondSubtitle,
            Owner = owner,
            ArtworkUrl = art,
            TrackCount = songCount ?? 0,
            SourceUrl = $"https://music.youtube.com/playlist?list={id}",
            Extra = browseId,
            IsEditable = false,
            Category = "playlist"
        };
    }

    public override async Task<IReadOnlyList<PlaylistInfo>> SearchPlaylistsAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<PlaylistInfo>();

        var raw = await PostInnerTubeAsync("search", new Dictionary<string, object?>
        {
            ["query"] = query.Trim(),
            ["params"] = CommunityPlaylistFilter
        }, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);
        var list = new List<PlaylistInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in ParseTwoRowPlaylists(doc.RootElement, "search"))
        {
            if (seen.Add(p.Id)) list.Add(p);
        }

        var rows = new List<JsonElement>();
        CollectRenderers(doc.RootElement, "musicResponsiveListItemRenderer", rows);
        foreach (var row in rows)
        {
            var browseId = FindPlaylistBrowseId(row);
            if (string.IsNullOrWhiteSpace(browseId)) continue;
            var id = browseId.StartsWith("VL", StringComparison.Ordinal) ? browseId[2..] : browseId;
            if (!seen.Add(id)) continue;

            var title = string.Empty;
            var owner = string.Empty;
            if (row.TryGetProperty("flexColumns", out var cols) && cols.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var col in cols.EnumerateArray())
                {
                    var runs = GetRuns(col);
                    if (idx == 0)
                    {
                        title = string.Concat(runs.Select(r => r.Text)).Trim();
                    }
                    else if (idx == 1)
                    {
                        var parts = runs.Select(r => r.Text.Trim()).Where(t => t.Length > 0).ToList();
                        if (parts.Count > 0) owner = parts[0];
                    }
                    idx++;
                }
            }

            if (string.IsNullOrWhiteSpace(title)) continue;
            list.Add(new PlaylistInfo
            {
                Id = id,
                SourceId = "ytmusic",
                Name = title,
                Owner = owner,
                ArtworkUrl = FindThumbnailUrl(row),
                SourceUrl = $"https://music.youtube.com/playlist?list={id}",
                Extra = browseId,
                IsEditable = false,
                Category = "search"
            });
            if (list.Count >= 20) break;
        }

        return list;
    }

    public override async Task<IReadOnlyList<Track>> GetPlaylistTracksAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        var browseId = NormalizePlaylistBrowseId(playlistIdOrUrl);
        if (string.IsNullOrWhiteSpace(browseId)) return Array.Empty<Track>();

        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var usedTokens = new HashSet<string>(StringComparer.Ordinal);

        var raw = await PostInnerTubeAsync("browse", new Dictionary<string, object?>
        {
            ["browseId"] = browseId
        }, ct).ConfigureAwait(false);
        AddPlaylistRows(raw, tracks, seen);
        var tokens = ExtractContinuations(raw);

        for (var page = 0; page < 8 && tracks.Count < 500; page++)
        {
            var next = tokens.FirstOrDefault(t => !usedTokens.Contains(t));
            if (string.IsNullOrWhiteSpace(next)) break;
            usedTokens.Add(next);

            string nextRaw;
            try
            {
                nextRaw = await PostInnerTubeAsync("browse", new Dictionary<string, object?>
                {
                    ["continuation"] = next
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch { break; }

            var before = tracks.Count;
            AddPlaylistRows(nextRaw, tracks, seen);
            foreach (var t in ExtractContinuations(nextRaw))
            {
                if (!usedTokens.Contains(t)) tokens.Add(t);
            }
            if (tracks.Count == before && tokens.All(usedTokens.Contains)) break;
        }

        return tracks;
    }

    private static void AddPlaylistRows(string raw, List<Track> tracks, HashSet<string> seen)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var rows = new List<JsonElement>();
            CollectRenderers(doc.RootElement, "musicResponsiveListItemRenderer", rows);
            foreach (var row in rows)
            {
                if (tracks.Count >= 500) break;
                var track = ParseRow(row);
                if (track == null) continue;
                if (seen.Add(track.Id)) tracks.Add(track);
            }
        }
        catch (JsonException) { }
    }

    private static List<string> ExtractContinuations(string raw)
    {
        var tokens = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            CollectContinuationTokens(doc.RootElement, tokens, 0);
        }
        catch (JsonException) { }
        return tokens;
    }

    private static void CollectContinuationTokens(JsonElement node, List<string> tokens, int depth)
    {
        if (depth > 40) return;
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    if ((prop.Name == "reloadContinuationData" || prop.Name == "nextContinuationData")
                        && prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Value.TryGetProperty("continuation", out var c)
                        && c.ValueKind == JsonValueKind.String)
                    {
                        var tok = c.GetString();
                        if (!string.IsNullOrWhiteSpace(tok) && !tokens.Contains(tok)) tokens.Add(tok);
                    }
                    else if (prop.Name == "continuationCommand" && prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Value.TryGetProperty("token", out var ctok)
                        && ctok.ValueKind == JsonValueKind.String)
                    {
                        var tok = ctok.GetString();
                        if (!string.IsNullOrWhiteSpace(tok) && !tokens.Contains(tok)) tokens.Add(tok);
                    }
                    else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectContinuationTokens(prop.Value, tokens, depth + 1);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    CollectContinuationTokens(item, tokens, depth + 1);
                break;
        }
    }
}
