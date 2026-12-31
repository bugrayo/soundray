using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoundRay.Models;
using SoundRay.Services;

namespace SoundRay.Services.Platforms;

public class InternetArchiveService : MusicServiceBase
{
    private const int MaxConcurrentMetadataRequests = 5;
    private const int MaxTracksPerItem = 3;
    private const long MinFileSizeBytes = 100_000;

    private static readonly Regex TrackNumberPrefixRegex = new(@"^\s*\d{1,3}\s*[-._)]\s*", RegexOptions.Compiled);

    public override string Id => "archive";
    public override string Name => "Internet Archive";
    public override string Glyph => "\uE8F1";
    public override string BrandColor => "#E0A458";
    public override string Tagline => "Kamu malı ve arşiv kayıtları";
    public override string Description => "Internet Archive'ın binlerce ücretsiz albüm, konser ve plak kaydını arar; MP3 akışlarını oynatır ve indirir. API anahtarı gerekmez.";
    public override bool IsReady => true;
    public override string StatusText => "Arama hazır";
    public override bool CanDownload => true;
    public override bool RequiresSetup => false;

    public override async Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
            return Array.Empty<Track>();

        int itemCount = Math.Max(4, Math.Min(limit, 10));
        string searchUrl =
            $"https://archive.org/advancedsearch.php?q={Uri.EscapeDataString("(" + query + ") AND mediatype:(audio) AND NOT collection:(etree)")}&fl[]=identifier&fl[]=title&fl[]=creator&fl[]=downloads&rows={itemCount}&page=1&output=json&sort[]=downloads desc";

        using HttpResponseMessage searchResponse = await SoundRayHttp.Client.GetAsync(searchUrl, ct).ConfigureAwait(false);
        searchResponse.EnsureSuccessStatusCode();

        await using var searchStream = await searchResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using JsonDocument searchDoc = await JsonDocument.ParseAsync(searchStream, cancellationToken: ct).ConfigureAwait(false);

        var searchItems = ParseSearchItems(searchDoc.RootElement);
        if (searchItems.Count == 0)
            return Array.Empty<Track>();

        using var semaphore = new SemaphoreSlim(MaxConcurrentMetadataRequests, MaxConcurrentMetadataRequests);
        var itemBuckets = new List<Track>[searchItems.Count];
        var tasks = new List<Task>(searchItems.Count);

        for (int i = 0; i < searchItems.Count; i++)
        {
            int index = i;
            SearchItem item = searchItems[i];
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    itemBuckets[index] = await FetchItemTracksAsync(item, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    itemBuckets[index] = [];
                }
                finally
                {
                    semaphore.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var results = new List<Track>(Math.Min(limit, searchItems.Count * MaxTracksPerItem));
        foreach (var bucket in itemBuckets)
        {
            if (bucket is null)
                continue;

            foreach (var track in bucket)
            {
                results.Add(track);
                if (results.Count >= limit)
                    return results;
            }
        }

        return results;
    }

    public override Task<StreamInfo?> ResolveStreamAsync(Track track, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(track.StreamUrl))
            return Task.FromResult<StreamInfo?>(null);

        return Task.FromResult<StreamInfo?>(new StreamInfo(track.StreamUrl));
    }

    public override bool CanDownloadTrack(Track track)
    {
        return CanDownload && track.Downloadable && !string.IsNullOrEmpty(track.StreamUrl);
    }

    private static List<SearchItem> ParseSearchItems(JsonElement root)
    {
        var items = new List<SearchItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("response", out var responseEl) ||
            responseEl.ValueKind != JsonValueKind.Object ||
            !responseEl.TryGetProperty("docs", out var docsEl) ||
            docsEl.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (JsonElement doc in docsEl.EnumerateArray())
        {
            string? identifier = ReadString(doc, "identifier");
            if (string.IsNullOrWhiteSpace(identifier))
                continue;

            string? title = ReadStringOrArray(doc, "title");
            string? creator = ReadStringOrArray(doc, "creator");
            items.Add(new SearchItem(identifier, title, creator));
        }

        return items;
    }

    private static async Task<List<Track>> FetchItemTracksAsync(SearchItem item, CancellationToken ct)
    {
        string metadataUrl = $"https://archive.org/metadata/{Uri.EscapeDataString(item.Identifier)}";
        using HttpResponseMessage response = await SoundRayHttp.Client.GetAsync(metadataUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return [];

        string? metaTitle = null;
        string? metaCreator = null;
        if (root.TryGetProperty("metadata", out var metadataEl) && metadataEl.ValueKind == JsonValueKind.Object)
        {
            metaTitle = ReadStringOrArray(metadataEl, "title");
            metaCreator = ReadStringOrArray(metadataEl, "creator");
        }

        string albumTitle = !string.IsNullOrWhiteSpace(metaTitle)
            ? metaTitle
            : (!string.IsNullOrWhiteSpace(item.Title) ? item.Title : item.Identifier);

        string artistName = !string.IsNullOrWhiteSpace(metaCreator)
            ? metaCreator
            : (!string.IsNullOrWhiteSpace(item.Creator) ? item.Creator : "Internet Archive");

        if (!root.TryGetProperty("files", out var filesEl) || filesEl.ValueKind != JsonValueKind.Array)
            return [];

        var candidates = new List<AudioFileCandidate>();
        foreach (JsonElement fileEl in filesEl.EnumerateArray())
        {
            if (fileEl.ValueKind != JsonValueKind.Object)
                continue;

            string? name = ReadString(fileEl, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            string? format = ReadString(fileEl, "format");
            if (IsExcludedFormat(format))
                continue;

            string rawExt = Path.GetExtension(name);
            string ext = rawExt.TrimStart('.').ToLowerInvariant();
            int? rank = GetFormatRank(ext, format);
            if (rank is null)
                continue;

            if (!IsValidFileSize(fileEl))
                continue;

            string? fileTitle = ReadString(fileEl, "title");
            TimeSpan duration = ReadDuration(fileEl);

            candidates.Add(new AudioFileCandidate(name, ext, rank.Value, fileTitle, duration));
        }

        if (candidates.Count == 0)
            return [];

        var selected = candidates
            .OrderBy(c => c.Rank)
            .Take(MaxTracksPerItem)
            .ToList();

        string escapedIdentifier = Uri.EscapeDataString(item.Identifier);
        string artworkUrl = $"https://archive.org/services/img/{escapedIdentifier}";
        string sourceUrl = $"https://archive.org/details/{escapedIdentifier}";

        var tracks = new List<Track>(selected.Count);
        foreach (AudioFileCandidate candidate in selected)
        {
            string title = !string.IsNullOrWhiteSpace(candidate.Title)
                ? candidate.Title
                : CleanFileTitle(candidate.Name);

            string escapedFilePath = string.Join(
                "/",
                candidate.Name.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

            string streamUrl = $"https://archive.org/download/{escapedIdentifier}/{escapedFilePath}";

            tracks.Add(new Track
            {
                Id = $"archive:{item.Identifier}/{candidate.Name}",
                Title = title,
                Artist = artistName,
                Album = albumTitle,
                ArtworkUrl = artworkUrl,
                Duration = candidate.Duration,
                SourceId = "archive",
                SourceUrl = sourceUrl,
                StreamUrl = streamUrl,
                Extra = $"{item.Identifier}|{candidate.Name}|{candidate.Extension}",
                IsLive = false,
                Downloadable = true,
                DownloadExtension = candidate.Extension
            });
        }

        return tracks;
    }

    private static bool IsExcludedFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return false;

        return format.Contains("Spectrogram", StringComparison.OrdinalIgnoreCase) ||
               format.Contains("Peaks", StringComparison.OrdinalIgnoreCase) ||
               format.Contains("Metadata", StringComparison.OrdinalIgnoreCase) ||
               format.Contains("Fingerprint", StringComparison.OrdinalIgnoreCase);
    }

    private static int? GetFormatRank(string extension, string? format)
    {
        return extension switch
        {
            "mp3" => !string.IsNullOrWhiteSpace(format) && format.Contains("VBR MP3", StringComparison.OrdinalIgnoreCase) ? 0 : 1,
            "ogg" => 2,
            "m4a" => 3,
            "wav" => 4,
            "flac" => 5,
            _ => null
        };
    }

    private static bool IsValidFileSize(JsonElement fileEl)
    {
        if (!fileEl.TryGetProperty("size", out var sizeEl) || sizeEl.ValueKind == JsonValueKind.Null)
            return true;

        if (sizeEl.ValueKind == JsonValueKind.Number && sizeEl.TryGetInt64(out long numericSize))
            return numericSize > MinFileSizeBytes;

        if (sizeEl.ValueKind == JsonValueKind.String &&
            long.TryParse(sizeEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSize))
        {
            return parsedSize > MinFileSizeBytes;
        }

        return false;
    }

    private static TimeSpan ReadDuration(JsonElement fileEl)
    {
        if (!fileEl.TryGetProperty("length", out var lengthEl))
            return TimeSpan.Zero;

        if (lengthEl.ValueKind == JsonValueKind.Number && lengthEl.TryGetDouble(out double numSeconds) && numSeconds > 0)
            return TimeSpan.FromSeconds(numSeconds);

        if (lengthEl.ValueKind != JsonValueKind.String)
            return TimeSpan.Zero;

        string? text = lengthEl.GetString()?.Trim();
        if (string.IsNullOrEmpty(text))
            return TimeSpan.Zero;

        if (text.Contains(':'))
        {
            string[] parts = text.Split(':');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double mins) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double secs) &&
                mins >= 0 && secs >= 0)
            {
                return TimeSpan.FromSeconds(mins * 60 + secs);
            }

            if (parts.Length == 3 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double hours) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
                hours >= 0 && minutes >= 0 && seconds >= 0)
            {
                return TimeSpan.FromSeconds(hours * 3600 + minutes * 60 + seconds);
            }

            return TimeSpan.Zero;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double totalSeconds) && totalSeconds > 0)
            return TimeSpan.FromSeconds(totalSeconds);

        return TimeSpan.Zero;
    }

    private static string CleanFileTitle(string fileName)
    {
        string withoutExt = Path.GetFileNameWithoutExtension(fileName).Trim();
        string cleaned = TrackNumberPrefixRegex.Replace(withoutExt, string.Empty).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? withoutExt : cleaned;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var prop) ||
            prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = prop.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ReadStringOrArray(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            string? value = prop.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        if (prop.ValueKind == JsonValueKind.Array)
        {
            var values = new List<string>();
            foreach (JsonElement item in prop.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;

                string? entry = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(entry))
                    values.Add(entry);
            }

            return values.Count > 0 ? string.Join(", ", values) : null;
        }

        return null;
    }

    private sealed record SearchItem(string Identifier, string? Title, string? Creator);

    private sealed record AudioFileCandidate(string Name, string Extension, int Rank, string? Title, TimeSpan Duration);
}
