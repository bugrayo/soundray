using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SoundRay.Services;

public static class AppPaths
{
    public static string DataDir { get; } = ResolveDataDir();
    public static string ArtCacheDir { get; } = Path.Combine(DataDir, "artcache");
    public static string DefaultDownloadDir { get; } = Path.Combine(ResolveMusicDir(), "SoundRay İndirilenler");

    private static string HomeDir()
    {
        try { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
        catch { return "."; }
    }

    private static string ResolveDataDir()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoundRay");
        // Linux / macOS: XDG Base Directory (varsayılan ~/.local/share/SoundRay)
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var baseDir = string.IsNullOrWhiteSpace(xdg) ? Path.Combine(HomeDir(), ".local", "share") : xdg!;
        return Path.Combine(baseDir, "SoundRay");
    }

    private static string ResolveMusicDir()
    {
        var home = HomeDir();
        if (!OperatingSystem.IsWindows())
        {
            // ~/.config/user-dirs.dirs içindeki XDG_MUSIC_DIR tanımına saygı göster
            try
            {
                var cfgHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                var dirs = Path.Combine(string.IsNullOrWhiteSpace(cfgHome) ? Path.Combine(home, ".config") : cfgHome!, "user-dirs.dirs");
                if (File.Exists(dirs))
                {
                    foreach (var line in File.ReadLines(dirs))
                    {
                        var t = line.Trim();
                        if (!t.StartsWith("XDG_MUSIC_DIR=", StringComparison.Ordinal)) continue;
                        var raw = t["XDG_MUSIC_DIR=".Length..].Trim('"').Replace("$HOME", home);
                        if (raw.Length > 0 && Directory.Exists(raw)) return raw;
                    }
                }
            }
            catch { }
            return Path.Combine(home, "Music");
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
    }

    static AppPaths() => MigrateLegacyData();

    /// <summary>Eski uygulama klasöründeki ayarlar ve kitaplık ilk açılışta yeni klasöre taşınır (yalnızca Windows).</summary>
    private static void MigrateLegacyData()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var legacy = Path.Combine(local, "Tini");
            if (!Directory.Exists(legacy) || File.Exists(Path.Combine(DataDir, "settings.json"))) return;
            Directory.CreateDirectory(DataDir);
            foreach (var name in new[] { "settings.json", "library.json", "stats.json", "ytmusic-cookies.txt" })
            {
                var src = Path.Combine(legacy, name);
                if (File.Exists(src)) File.Copy(src, Path.Combine(DataDir, name), overwrite: true);
            }
        }
        catch { }
    }

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ArtCacheDir);
    }
}

/// <summary>Ortak HTTP istemcileri ve dosya indirme yardımcıları.</summary>
public static class SoundRayHttp
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public static HttpClient Client { get; } = CreateClient(TimeSpan.FromSeconds(30));

    /// <summary>Uzun süren indirmeler için zaman aşımı olmayan istemci.</summary>
    public static HttpClient Download { get; } = CreateClient(Timeout.InfiniteTimeSpan);

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        var c = new HttpClient(handler) { Timeout = timeout };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,en;q=0.8");
        return c;
    }

    public static HttpRequestMessage Request(HttpMethod method, string url, string? userAgent = null, string? referer = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (userAgent != null) req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
        return req;
    }

    public static async Task<string> GetStringAsync(string url, CancellationToken ct = default,
        string? userAgent = null, string? referer = null)
    {
        using var req = Request(HttpMethod.Get, url, userAgent, referer);
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default,
        string? userAgent = null, string? referer = null)
    {
        using var req = Request(HttpMethod.Get, url, userAgent, referer);
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct = default,
        string? userAgent = null, string? referer = null)
    {
        var text = await GetStringAsync(url, ct, userAgent, referer).ConfigureAwait(false);
        return JsonDocument.Parse(text);
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(invalid.Contains(ch) || ch == '\r' || ch == '\n' || ch == '\t' ? ' ' : ch);
        var result = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        if (result.Length > 110) result = result[..110].Trim();
        return string.IsNullOrWhiteSpace(result) ? "parca" : result;
    }

    /// <summary>Hedef klasörde çakışmayan bir dosya yolu üretir (ad.ext, ad (2).ext ...).</summary>
    public static string UniquePath(string directory, string baseName, string extension)
    {
        Directory.CreateDirectory(directory);
        var ext = extension.TrimStart('.');
        if (string.IsNullOrEmpty(ext)) ext = "bin";
        var safe = SanitizeFileName(baseName);
        var candidate = Path.Combine(directory, $"{safe}.{ext}");
        var i = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(directory, $"{safe} ({i++}).{ext}");
        return candidate;
    }

    /// <summary>
    /// Bir URL'yi akış olarak indirir; ilerlemeyi 0-100 arasında bildirir ve tamamlanan dosyanın yolunu döndürür.
    /// </summary>
    public static async Task<string> DownloadToFileAsync(string url, string directory, string baseName, string extension,
        IProgress<double>? progress = null, CancellationToken ct = default, string? userAgent = null, string? referer = null)
    {
        Directory.CreateDirectory(directory);
        var finalPath = UniquePath(directory, baseName, extension);
        var tempPath = finalPath + ".part";

        try
        {
            using var req = Request(HttpMethod.Get, url, userAgent, referer);
            using var resp = await Download.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength ?? -1;
            await using (var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (total > 0) progress?.Report(readTotal * 100.0 / total);
                }
            }

            File.Move(tempPath, finalPath, overwrite: true);
            progress?.Report(100);
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }
}
