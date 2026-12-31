using System.Globalization;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using SoundRay.Models;
using SoundRay.Services;

namespace SoundRay.Services.Platforms;

public class RadioBrowserService : MusicServiceBase
{
    private static readonly string[] ServerHosts =
    [
        "https://de1.api.radio-browser.info",
        "https://de2.api.radio-browser.info",
        "https://fi1.api.radio-browser.info",
        "https://all.api.radio-browser.info"
    ];

    public override string Id => "radio";
    public override string Name => "Radyo";
    public override string Glyph => "\uE93E";
    public override string BrandColor => "#22D3EE";
    public override string Tagline => "Dünyadan canlı radyo istasyonları";
    public override string Description => "Radio Browser topluluğunun binlerce canlı radyo istasyonunu arar ve doğrudan akış olarak çalar. API anahtarı gerekmez.";
    public override bool IsReady => true;
    public override string StatusText => "Canlı akış";
    public override bool CanDownload => false;
    public override bool RequiresSetup => false;

    public override async Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        if (limit <= 0)
            return Array.Empty<Track>();

        string safeQuery = Uri.EscapeDataString(query ?? string.Empty);
        string path = $"/json/stations/search?name={safeQuery}&limit={limit}&hidebroken=true&order=votes&reverse=true";

        Exception? lastException = null;
        foreach (string host in ServerHosts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, host + path);
                request.Headers.TryAddWithoutValidation("User-Agent", "SoundRay/1.0");

                using HttpResponseMessage response = await SoundRayHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

                return ParseStations(doc.RootElement, limit);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
        }

        if (lastException is not null)
            ExceptionDispatchInfo.Capture(lastException).Throw();

        return Array.Empty<Track>();
    }

    public override Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.StreamUrl))
            return Task.FromResult<StreamInfo?>(null);

        return Task.FromResult<StreamInfo?>(new StreamInfo(track.StreamUrl, SoundRayHttp.UserAgent));
    }

    public override bool CanDownloadTrack(Track track)
    {
        return false;
    }

    public override Task<string> DownloadAsync(
        Track track,
        string directory,
        string? ffmpegPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        throw new InvalidOperationException("Canlı radyo yayınları indirilemez.");
    }

    private static IReadOnlyList<Track> ParseStations(JsonElement root, int limit)
    {
        if (root.ValueKind != JsonValueKind.Array)
            return Array.Empty<Track>();

        var tracks = new List<Track>();
        foreach (JsonElement station in root.EnumerateArray())
        {
            if (station.ValueKind != JsonValueKind.Object)
                continue;

            string? name = ReadString(station, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            string? streamUrl = ReadString(station, "url_resolved") ?? ReadString(station, "url");
            if (!IsHttpUrl(streamUrl))
                continue;

            string stationUuid = ReadString(station, "stationuuid") ?? string.Empty;
            string? favicon = ReadString(station, "favicon");
            string? artworkUrl = IsHttpUrl(favicon) ? favicon : null;

            string? tagsText = ReadString(station, "tags");
            string? country = ReadString(station, "country");
            string? codec = ReadString(station, "codec");
            int bitrate = ReadInt(station, "bitrate");
            string? homepage = ReadString(station, "homepage");
            _ = ReadString(station, "language");

            string? formattedTags = FormatTags(tagsText);
            string artist = !string.IsNullOrWhiteSpace(formattedTags)
                ? formattedTags
                : (!string.IsNullOrWhiteSpace(country) ? country : Loc.Tr("Canlı Radyo"));

            string album = BuildAlbumText(codec, bitrate);

            tracks.Add(new Track
            {
                Id = $"radio:{stationUuid}",
                Title = name,
                Artist = artist,
                Album = album,
                ArtworkUrl = artworkUrl,
                Duration = TimeSpan.Zero,
                SourceId = "radio",
                SourceUrl = homepage,
                StreamUrl = streamUrl,
                IsLive = true,
                Downloadable = false
            });

            if (tracks.Count >= limit)
                break;
        }

        return tracks;
    }

    private static string BuildAlbumText(string? codec, int bitrate)
    {
        bool hasCodec = !string.IsNullOrWhiteSpace(codec);
        bool hasBitrate = bitrate > 0;

        if (!hasCodec && !hasBitrate)
            return Loc.Tr("Canlı Radyo");

        string suffix = hasCodec && hasBitrate
            ? $"{codec} {bitrate} kbps"
            : (hasCodec ? codec! : $"{bitrate} kbps");

        return Loc.Tr("Canlı Radyo") + $" · {suffix}";
    }

    private static string? FormatTags(string? rawTags)
    {
        if (string.IsNullOrWhiteSpace(rawTags))
            return null;

        var tags = rawTags
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Take(3)
            .ToArray();

        return tags.Length > 0 ? string.Join(", ", tags) : null;
    }

    private static bool IsHttpUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) &&
               Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;

        string? value = prop.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int ReadInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
            return 0;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num))
            return num;

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return 0;
    }
}
