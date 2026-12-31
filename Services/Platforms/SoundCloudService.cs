using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoundRay.Models;
using SoundRay.Services;

namespace SoundRay.Services.Platforms;

public class SoundCloudService : MusicServiceBase
{
    private const string HomeUrl = "https://soundcloud.com/";
    private const string SearchEndpoint = "https://api-v2.soundcloud.com/search/tracks";
    private const int MaxScriptsToInspect = 10;
    private const int MaxScriptBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan ClientIdCacheDuration = TimeSpan.FromHours(12);

    private static readonly Regex ScriptUrlRegex = new(
        @"src\s*=\s*[""'](https://a-v2\.sndcdn\.com/assets/[^""']+\.js)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ClientIdRegex = new(
        @"(?<![A-Za-z0-9_])client_id\s*:\s*""([A-Za-z0-9]{32})""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly SemaphoreSlim _clientIdLock = new(1, 1);
    private string? _cachedClientId;
    private DateTimeOffset _clientIdExpiresAt;

    public override string Id => "soundcloud";
    public override string Name => "SoundCloud";
    public override string Glyph => "\uE753";
    public override string BrandColor => "#FF5500";
    public override string Tagline => "Bağımsız sanatçılar ve ücretsiz akış";
    public override string Description => "Herkese açık SoundCloud kataloğunda arar; tam uzunluktaki MP3 akışlarını oynatır ve indirir. API anahtarı gerekmez.";
    public override bool IsReady => true;
    public override string StatusText => "Arama hazır";
    public override bool CanDownload => true;
    public override bool RequiresSetup => false;

    public SoundCloudService()
    {
    }

    public override async Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
        {
            return Array.Empty<Track>();
        }

        var boundedLimit = Math.Clamp(limit, 1, 200);
        var json = await GetStringWithClientIdAsync(
            cid => $"{SearchEndpoint}?q={Uri.EscapeDataString(query)}&limit={boundedLimit}&linked_partitioning=0&client_id={Uri.EscapeDataString(cid)}",
            ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("collection", out var collection) ||
            collection.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<Track>();
        }

        var tracks = new List<Track>(Math.Min(boundedLimit, collection.GetArrayLength()));
        foreach (var item in collection.EnumerateArray())
        {
            if (tracks.Count >= boundedLimit)
            {
                break;
            }

            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!string.Equals(GetStringProperty(item, "kind"), "track", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var trackId = GetInt64Property(item, "id");
            if (trackId is null)
            {
                continue;
            }

            var title = GetStringProperty(item, "title") ?? string.Empty;
            var artist = GetNestedStringProperty(item, "user", "username") ?? string.Empty;
            var genre = GetStringProperty(item, "genre");
            var permalinkUrl = GetStringProperty(item, "permalink_url");
            var durationMs = GetInt64Property(item, "duration") ?? 0;
            var policy = GetStringProperty(item, "policy");
            var trackAuthorization = GetStringProperty(item, "track_authorization");

            var artworkUrl = GetStringProperty(item, "artwork_url");
            artworkUrl = !string.IsNullOrWhiteSpace(artworkUrl)
                ? artworkUrl.Replace("-large", "-t500x500", StringComparison.Ordinal)
                : null;

            var transcodingUrl = SelectProgressiveMp3TranscodingUrl(item);
            var extra = transcodingUrl is null
                ? null
                : string.IsNullOrWhiteSpace(trackAuthorization)
                    ? transcodingUrl
                    : $"{transcodingUrl}\n{trackAuthorization}";

            var isAllowed = string.Equals(policy, "ALLOW", StringComparison.OrdinalIgnoreCase);
            var isSnip = string.Equals(policy, "SNIP", StringComparison.OrdinalIgnoreCase);
            // 30 saniyelik SNIP önizlemelerini listeleme; yalnızca tam parçalar gösterilir.
            if (isSnip) continue;

            tracks.Add(new Track
            {
                Id = $"soundcloud:{trackId.Value}",
                Title = title,
                Artist = artist,
                Album = string.IsNullOrWhiteSpace(genre) ? "SoundCloud" : genre,
                ArtworkUrl = artworkUrl,
                Duration = TimeSpan.FromMilliseconds(Math.Max(0, durationMs)),
                SourceId = Id,
                SourceUrl = permalinkUrl,
                Extra = extra,
                IsPreview = isSnip,
                Downloadable = transcodingUrl is not null && isAllowed,
                DownloadExtension = "mp3"
            });
        }

        return tracks;
    }

    public override async Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(track);

        var (transcodingUrl, trackAuthorization) = ParseExtra(track.Extra);
        if (string.IsNullOrWhiteSpace(transcodingUrl))
        {
            return !string.IsNullOrWhiteSpace(track.StreamUrl)
                ? new StreamInfo(track.StreamUrl, SoundRayHttp.UserAgent)
                : null;
        }

        try
        {
            var json = await GetStringWithClientIdAsync(
                cid => BuildTranscodingResolveUrl(transcodingUrl, cid, trackAuthorization),
                ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var streamUrl = GetStringProperty(doc.RootElement, "url");
            if (string.IsNullOrWhiteSpace(streamUrl) ||
                !streamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new StreamInfo(streamUrl, SoundRayHttp.UserAgent);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"SoundCloud akış adresi alınırken ağ hatası oluştu: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "SoundCloud akış yanıtı geçersiz JSON formatında.", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"SoundCloud akışı çözümlenemedi: {ex.Message}", ex);
        }
    }

    private async Task<string> GetStringWithClientIdAsync(Func<string, string> buildUrl, CancellationToken ct)
    {
        var clientId = await GetClientIdAsync(ct).ConfigureAwait(false);
        using var firstResponse = await SendGetAsync(buildUrl(clientId), ct).ConfigureAwait(false);

        if (firstResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            clientId = await RefreshClientIdAsync(clientId, ct).ConfigureAwait(false);
            using var retryResponse = await SendGetAsync(buildUrl(clientId), ct).ConfigureAwait(false);
            retryResponse.EnsureSuccessStatusCode();
            return await retryResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        firstResponse.EnsureSuccessStatusCode();
        return await firstResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> GetClientIdAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrEmpty(_cachedClientId) && now < _clientIdExpiresAt)
        {
            return _cachedClientId;
        }

        await _clientIdLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(_cachedClientId) && now < _clientIdExpiresAt)
            {
                return _cachedClientId;
            }

            var scraped = await ScrapeClientIdAsync(ct).ConfigureAwait(false);
            _cachedClientId = scraped;
            _clientIdExpiresAt = DateTimeOffset.UtcNow.Add(ClientIdCacheDuration);
            return scraped;
        }
        finally
        {
            _clientIdLock.Release();
        }
    }

    private async Task<string> RefreshClientIdAsync(string failedClientId, CancellationToken ct)
    {
        await _clientIdLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(_cachedClientId) &&
                !string.Equals(_cachedClientId, failedClientId, StringComparison.Ordinal) &&
                now < _clientIdExpiresAt)
            {
                return _cachedClientId;
            }

            _cachedClientId = null;
            _clientIdExpiresAt = DateTimeOffset.MinValue;

            var scraped = await ScrapeClientIdAsync(ct).ConfigureAwait(false);
            _cachedClientId = scraped;
            _clientIdExpiresAt = DateTimeOffset.UtcNow.Add(ClientIdCacheDuration);
            return scraped;
        }
        finally
        {
            _clientIdLock.Release();
        }
    }

    private async Task<string> ScrapeClientIdAsync(CancellationToken ct)
    {
        string html;
        try
        {
            using var homeResponse = await SendGetAsync(HomeUrl, ct).ConfigureAwait(false);
            homeResponse.EnsureSuccessStatusCode();
            html = await homeResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"SoundCloud ana sayfası yüklenemedi: {ex.Message}", ex);
        }

        var scriptUrls = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in ScriptUrlRegex.Matches(html))
        {
            var scriptUrl = match.Groups[1].Value;
            if (seen.Add(scriptUrl))
            {
                scriptUrls.Add(scriptUrl);
            }
        }

        for (int i = scriptUrls.Count - 1, inspected = 0; i >= 0 && inspected < MaxScriptsToInspect; i--, inspected++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var request = CreateRequest(scriptUrls[i]);
                using var response = await SoundRayHttp.Client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                if (response.Content.Headers.ContentLength is > MaxScriptBytes)
                {
                    continue;
                }

                var scriptContent = await ReadBoundedStringAsync(response.Content, MaxScriptBytes, ct).ConfigureAwait(false);
                if (scriptContent is null)
                {
                    continue;
                }

                var clientIdMatch = ClientIdRegex.Match(scriptContent);
                if (clientIdMatch.Success)
                {
                    return clientIdMatch.Groups[1].Value;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }
        }

        throw new InvalidOperationException("SoundCloud script dosyalarından client_id çıkarılamadı.");
    }

    private static Task<HttpResponseMessage> SendGetAsync(string url, CancellationToken ct)
    {
        var request = CreateRequest(url);
        return SoundRayHttp.Client.SendAsync(request, ct);
    }

    private static HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", SoundRayHttp.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return request;
    }

    private static async Task<string?> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        var totalRead = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return null;
            }

            memory.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    private static string BuildTranscodingResolveUrl(string transcodingUrl, string clientId, string? trackAuthorization)
    {
        var separator = transcodingUrl.Contains('?') ? '&' : '?';
        var url = $"{transcodingUrl}{separator}client_id={Uri.EscapeDataString(clientId)}";
        if (!string.IsNullOrWhiteSpace(trackAuthorization))
        {
            url += $"&track_authorization={Uri.EscapeDataString(trackAuthorization)}";
        }

        return url;
    }

    private static (string? TranscodingUrl, string? TrackAuthorization) ParseExtra(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
        {
            return (null, null);
        }

        var parts = extra.Split('\n', 2);
        var url = parts[0].Trim();
        var auth = parts.Length > 1 ? parts[1].Trim() : null;
        return (
            string.IsNullOrWhiteSpace(url) ? null : url,
            string.IsNullOrWhiteSpace(auth) ? null : auth);
    }

    private static string? SelectProgressiveMp3TranscodingUrl(JsonElement item)
    {
        if (!item.TryGetProperty("media", out var media) ||
            media.ValueKind != JsonValueKind.Object ||
            !media.TryGetProperty("transcodings", out var transcodings) ||
            transcodings.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var transcoding in transcodings.EnumerateArray())
        {
            if (transcoding.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (GetBoolProperty(transcoding, "snipped") == true)
            {
                continue;
            }

            if (!transcoding.TryGetProperty("format", out var format) ||
                format.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var protocol = GetStringProperty(format, "protocol");
            var mimeType = GetStringProperty(format, "mime_type");
            if (!string.Equals(protocol, "progressive", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(mimeType) ||
                !mimeType.StartsWith("audio/mpeg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var url = GetStringProperty(transcoding, "url");
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url;
            }
        }

        return null;
    }

    private static string? GetStringProperty(JsonElement obj, string propertyName)
    {
        return obj.ValueKind == JsonValueKind.Object &&
               obj.TryGetProperty(propertyName, out var prop) &&
               prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static string? GetNestedStringProperty(JsonElement obj, string objectName, string propertyName)
    {
        return obj.ValueKind == JsonValueKind.Object &&
               obj.TryGetProperty(objectName, out var nested) &&
               nested.ValueKind == JsonValueKind.Object
            ? GetStringProperty(nested, propertyName)
            : null;
    }

    private static long? GetInt64Property(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty(propertyName, out var prop) ||
            prop.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (prop.TryGetInt64(out var intVal))
        {
            return intVal;
        }

        return prop.TryGetDouble(out var doubleVal) ? (long)doubleVal : null;
    }

    private static bool? GetBoolProperty(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }
}
