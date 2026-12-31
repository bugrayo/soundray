using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoundRay.Models;

namespace SoundRay.Services;

public sealed class LyricsResult
{
    public List<LyricLine> Lines { get; init; } = new();
    public bool Synced { get; init; }
    public string Source { get; init; } = string.Empty;
}

/// <summary>
/// Şarkı sözlerini getirir: önce yerel .lrc, sonra LRCLIB (eşzamanlı LRC; önce imza ile
/// /api/get, sonra birkaç arama varyasyonu ve alaka puanına göre en iyi aday), bulunamazsa
/// lyrics.ovh (düz metin). Sonuçlar bellek içi önbellekte tutulur.
/// </summary>
public class LyricsService
{
    private static readonly ConcurrentDictionary<string, LyricsResult> Cache = new();

    public async Task<LyricsResult?> GetAsync(Track track, bool offlineOnly = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.Title) || track.IsLive) return null;
        var key = $"{track.SourceId}|{track.Title}|{track.Artist}|{(int)track.Duration.TotalSeconds}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        LyricsResult? result = null;

        // 1) Yerel .lrc dosyası
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath))
        {
            try
            {
                var lrcPath = Path.ChangeExtension(track.LocalFilePath, ".lrc");
                if (File.Exists(lrcPath))
                {
                    var lrc = await File.ReadAllTextAsync(lrcPath, ct).ConfigureAwait(false);
                    var parsed = ParseLrc(lrc);
                    if (parsed.Count > 0)
                        result = new LyricsResult { Lines = parsed, Synced = parsed.Any(l => l.Time > TimeSpan.Zero), Source = "Yerel .lrc" };
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 2) LRCLIB (eşzamanlı) — çevrimdışı modda yalnızca yerel .lrc kullanılır
        if (result == null && !offlineOnly)
        {
            try { result = await FetchFromLrclibAsync(track, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { App.Log("Sözler (LRCLIB) hatası: " + ex.Message); result = null; }
        }

        // 3) lyrics.ovh (düz metin)
        if (result == null && !offlineOnly)
        {
            try { result = await FetchFromLyricsOvhAsync(track, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { App.Log("Sözler (lyrics.ovh) hatası: " + ex.Message); result = null; }
        }

        if (result != null) Cache[key] = result;
        return result;
    }

    // ---------------------------------------------------------------- LRCLIB
    private static async Task<LyricsResult?> FetchFromLrclibAsync(Track track, CancellationToken ct)
    {
        var title = CleanTitle(track.Title);
        var artist = CleanArtist(track.Artist);
        if (artist.Length > 0 && title.StartsWith(artist + " - ", StringComparison.OrdinalIgnoreCase))
            title = title[(artist.Length + 3)..].Trim();
        else if (artist.Length > 0 && title.StartsWith(artist + " – ", StringComparison.OrdinalIgnoreCase))
            title = title[(artist.Length + 3)..].Trim();
        if (string.IsNullOrWhiteSpace(title)) return null;
        var duration = track.Duration.TotalSeconds;

        // a) İmza ile birebir getirme (en güvenilir yöntem).
        // /api/get yalnızca düz metin döndürebilir; bu durumda onu yedekte tutup
        // aramada eşzamanlı (LRC) bir sürüm var mı diye bakmaya devam ediyoruz.
        LyricsResult? exactPlain = null;
        if (!string.IsNullOrWhiteSpace(artist) && duration >= 10 && duration < 3600)
        {
            var url = "https://lrclib.net/api/get" +
                      $"?artist_name={Uri.EscapeDataString(artist)}" +
                      $"&track_name={Uri.EscapeDataString(title)}" +
                      $"&duration={(int)Math.Round(duration)}";
            var exact = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (exact is { } root && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out _))
            {
                var res = ResultFromLrclibItem(root, preferSynced: true);
                if (res is { Synced: true }) return res;
                exactPlain = res;
            }
        }

        // b) Arama varyasyonları
        var urls = new List<string>();
        if (!string.IsNullOrWhiteSpace(artist))
        {
            urls.Add($"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}");
            urls.Add($"https://lrclib.net/api/search?q={Uri.EscapeDataString(artist + " " + title)}");
        }
        urls.Add($"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}");
        if (!string.IsNullOrWhiteSpace(artist))
        {
            // Sanatçı adı kitaplıktaki gibi yazılmamış olabilir: yalnızca başlık + sanatçının ilk kelimesi
            var firstWord = artist.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstWord) && firstWord.Length > 2)
                urls.Add($"https://lrclib.net/api/search?q={Uri.EscapeDataString(firstWord + " " + title)}");
        }

        LyricsResult? bestSynced = null;
        LyricsResult? bestPlain = null;
        var bestSyncedScore = double.MinValue;
        var bestPlainScore = double.MinValue;

        foreach (var url in urls)
        {
            var root = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (root is not { } arr || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var s = Str(item, "syncedLyrics");
                var p = Str(item, "plainLyrics");
                if (string.IsNullOrWhiteSpace(s) && string.IsNullOrWhiteSpace(p)) continue;

                var candTitle = Str(item, "trackName") ?? Str(item, "name") ?? string.Empty;
                var candArtist = Str(item, "artistName") ?? string.Empty;
                var candDuration = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;

                var titleSim = Similarity(title, CleanTitle(candTitle));
                if (titleSim < 0.55) continue;
                var artistSim = string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(candArtist)
                    ? 0.5
                    : Similarity(artist, CleanArtist(candArtist));
                if (!string.IsNullOrWhiteSpace(artist) && artistSim < 0.25 && titleSim < 0.95) continue;

                var score = titleSim * 6 + artistSim * 4;
                if (duration >= 15 && candDuration > 0)
                {
                    var diff = Math.Abs(candDuration - duration);
                    score += diff <= 2 ? 3 : diff <= 5 ? 2 : diff <= 12 ? 1 : diff > 45 ? -3 : -0.5;
                }

                if (!string.IsNullOrWhiteSpace(s))
                {
                    if (score > bestSyncedScore)
                    {
                        var parsed = ParseLrc(s!);
                        if (parsed.Count > 0)
                        {
                            bestSynced = new LyricsResult { Lines = parsed, Synced = true, Source = "LRCLIB" };
                            bestSyncedScore = score;
                        }
                    }
                    // Yeterince güçlü eşleşme: daha fazla istek atmaya gerek yok
                    if (score >= 12.5 && bestSynced != null) return bestSynced;
                }
                else if (!string.IsNullOrWhiteSpace(p) && score > bestPlainScore)
                {
                    var lines = SplitPlain(p!);
                    if (lines.Count > 0)
                    {
                        bestPlain = new LyricsResult { Lines = lines, Synced = false, Source = "LRCLIB" };
                        bestPlainScore = score;
                    }
                }
            }
        }

        return bestSynced ?? bestPlain ?? exactPlain;
    }

    private static LyricsResult? ResultFromLrclibItem(JsonElement item, bool preferSynced)
    {
        var s = Str(item, "syncedLyrics");
        var p = Str(item, "plainLyrics");
        if (preferSynced && !string.IsNullOrWhiteSpace(s))
        {
            var lines = ParseLrc(s!);
            if (lines.Count > 0) return new LyricsResult { Lines = lines, Synced = true, Source = "LRCLIB" };
        }
        if (!string.IsNullOrWhiteSpace(p))
        {
            var lines = SplitPlain(p!);
            if (lines.Count > 0) return new LyricsResult { Lines = lines, Synced = false, Source = "LRCLIB" };
        }
        if (!string.IsNullOrWhiteSpace(s))
        {
            var lines = ParseLrc(s!);
            if (lines.Count > 0) return new LyricsResult { Lines = lines, Synced = true, Source = "LRCLIB" };
        }
        return null;
    }

    private static async Task<JsonElement?> GetJsonAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        // Başlık değeri yalnızca ASCII olmalı; aksi halde HttpClient isteği göndermeden hata verir.
        req.Headers.TryAddWithoutValidation("User-Agent", "SoundRay/0.1 (https://github.com/soundray)");
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("Lrclib-Client", "SoundRay/0.1");
        using var resp = await SoundRayHttp.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static List<LyricLine> SplitPlain(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0)
            .Select(l => new LyricLine { Time = TimeSpan.Zero, Text = l })
            .ToList();

    // ---------------------------------------------------------------- lyrics.ovh
    private static async Task<LyricsResult?> FetchFromLyricsOvhAsync(Track track, CancellationToken ct)
    {
        var title = CleanTitle(track.Title);
        var artist = CleanArtist(track.Artist);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return null;
        if (artist.StartsWith("Bilinmeyen", StringComparison.OrdinalIgnoreCase)) return null;

        var urls = new[]
        {
            $"https://api.lyrics.ovh/v1/{Uri.EscapeDataString(artist)}/{Uri.EscapeDataString(title)}",
            $"https://api.lyrics.ovh/v1/{Uri.EscapeDataString(artist.Split(',', '&', 'f')[0].Trim())}/{Uri.EscapeDataString(title)}"
        };
        foreach (var url in urls.Distinct())
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await SoundRayHttp.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) continue;
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? lyrics = null;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("lyrics", out var l) && l.ValueKind == JsonValueKind.String)
                    lyrics = l.GetString();
            }
            catch { continue; }
            if (string.IsNullOrWhiteSpace(lyrics)) continue;
            // "Parça bulunamadı" gibi kısa yanıtları ele
            var lines = SplitPlain(lyrics!);
            if (lines.Count < 2) continue;
            // Bazı yanıtlar başlık satırıyla başlar ("Parça: ...")
            if (lines.Count > 2 && lines[0].Text.StartsWith("Parça:", StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(0);
            return new LyricsResult { Lines = lines, Synced = false, Source = "lyrics.ovh" };
        }
        return null;
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------------------------------------------------------------- eşleştirme
    /// <summary>İki metin arasında 0-1 arası normalize benzerlik (tam eşleşme 1, içerme 0.85).</summary>
    private static double Similarity(string a, string b)
    {
        var x = NormalizeForCompare(a);
        var y = NormalizeForCompare(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        if (x == y) return 1;
        if (x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal)) return 0.85;
        var ta = x.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var tb = y.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (ta.Count == 0 || tb.Count == 0) return 0;
        var inter = ta.Count(tb.Contains);
        var union = ta.Count + tb.Count - inter;
        return union == 0 ? 0 : (double)inter / union;
    }

    private static string NormalizeForCompare(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text.ToLowerInvariant();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            var mapped = ch switch
            {
                'ı' or 'İ' or 'i' => 'i',
                'ş' => 's',
                'ğ' => 'g',
                'ü' or 'û' => 'u',
                'ö' => 'o',
                'ç' => 'c',
                'â' or 'ä' or 'á' or 'à' => 'a',
                'é' or 'è' or 'ê' or 'ë' => 'e',
                'î' or 'í' or 'ì' or 'ï' => 'i',
                'ô' or 'ó' or 'ò' => 'o',
                _ => ch
            };
            if (char.IsLetterOrDigit(mapped)) sb.Append(mapped);
            else sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static readonly Regex BracketNoise = new(
        @"\s*[\(\[\{](?:official|video|audio|lyrics?|visualizer|hd|hq|4k|remaster\w*|live|performance|m/v|mv|clip|full|türkçe|turkce|explicit|clean|color coded|with lyrics|sözleri|sarki sözleri|şarkı sözleri)[^\)\]\}]*[\)\]\}]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PipeSuffix = new(@"\s+\|\s+.*$", RegexOptions.Compiled);
    private static readonly Regex DashSuffix = new(@"\s+-\s+(?:official\s+)?(?:music\s+)?(?:video|audio|lyric(?:s)?(?:\s+video)?|visualizer|hd|4k)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string CleanTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var t = PipeSuffix.Replace(title, string.Empty);
        t = BracketNoise.Replace(t, string.Empty);
        t = DashSuffix.Replace(t, string.Empty);
        t = Regex.Replace(t, @"\s*-\s*Topic$", string.Empty, RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s+", " ").Trim();
        return t;
    }

    public static string CleanArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return string.Empty;
        var a = Regex.Replace(artist, @"\s*-\s*Topic$", string.Empty, RegexOptions.IgnoreCase);
        a = Regex.Replace(a, @"\s*(?:feat\.?|ft\.?|featuring)\s+.*$", string.Empty, RegexOptions.IgnoreCase);
        // "Sanatçı, Sanatçı2" → ilk sanatçı
        var comma = a.IndexOf(',');
        if (comma > 1) a = a[..comma];
        return a.Trim();
    }

    private static readonly Regex TimeTag = new(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex OffsetTag = new(@"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<LyricLine> ParseLrc(string? lrc)
    {
        var lines = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(lrc)) return lines;

        var offsetMs = 0;
        var offsetMatch = OffsetTag.Match(lrc);
        if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, out var off)) offsetMs = off;

        foreach (var raw in lrc.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var matches = TimeTag.Matches(line);
            if (matches.Count == 0) continue;

            // Son zaman etiketinden sonraki kısım söz metnidir
            var last = matches[^1];
            var text = line[(last.Index + last.Length)..].Trim();
            if (text.Length == 0) continue;

            foreach (Match m in matches)
            {
                var mm = int.Parse(m.Groups[1].Value);
                var ss = int.Parse(m.Groups[2].Value);
                var frac = m.Groups[3].Success ? m.Groups[3].Value : "0";
                var ms = frac.Length switch
                {
                    1 => int.Parse(frac) * 100,
                    2 => int.Parse(frac) * 10,
                    _ => int.Parse(frac[..3])
                };
                var time = new TimeSpan(0, 0, mm, ss, ms) + TimeSpan.FromMilliseconds(-offsetMs);
                if (time < TimeSpan.Zero) time = TimeSpan.Zero;
                lines.Add(new LyricLine { Time = time, Text = text });
            }
        }

        return lines.OrderBy(l => l.Time).ToList();
    }
}
