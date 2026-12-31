using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoundRay.Services.Platforms;

internal readonly record struct YtDlpAudio(string Url, string? UserAgent, int BitrateKbps = 0, string? Format = null);

/// <summary>
/// YouTube ses akışlarını ve indirmelerini yt-dlp ile çözer. InnerTube player istekleri
/// bot doğrulamasına takıldığında yt-dlp güncel istemci ve imza çözümlemesini kullanır.
/// </summary>
internal static class YtDlp
{
    private const string AudioFormat = "bestaudio[ext=m4a]/bestaudio/best";

    private static readonly Regex VideoIdRegex = new(@"^[A-Za-z0-9_\-]{11}$", RegexOptions.Compiled);
    private static readonly Regex ProgressRegex = new(@"^\[download\]\s+(\d+(?:[.,]\d+)?)%", RegexOptions.Compiled);
    private static readonly SemaphoreSlim Gate = new(3, 3);
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Uygulama klasöründeki (Tools\yt-dlp.exe) veya kullanıcı verisindeki yt-dlp yolu.</summary>
    public static string? ExePath { get; } = FindExe();

    /// <summary>
    /// Hesap çerezi (Netscape cookies.txt). Ayarlardan seçildiğinde yt-dlp bu dosyayı kullanır;
    /// Premium hesaplarda en yüksek ses kalitesi ve özel içerik erişimi sağlar.
    /// </summary>
    public static string? CookiesPath { get; set; }

    private readonly record struct CacheEntry(string Url, string? UserAgent, int BitrateKbps, string? Format, DateTimeOffset ExpiresAt);

    private static string? FindExe()
    {
        var baseDir = AppContext.BaseDirectory;
        var asmDir = Path.GetDirectoryName(typeof(YtDlp).Assembly.Location) ?? baseDir;
        var isWindows = OperatingSystem.IsWindows();
        var exeName = isWindows ? "yt-dlp.exe" : "yt-dlp";
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "Tools", exeName),
            Path.Combine(asmDir, "Tools", exeName),
            Path.Combine(baseDir, exeName),
            Path.Combine(AppPaths.DataDir, "tools", exeName)
        };
        if (!isWindows)
        {
            foreach (var dir in new[] { "/usr/bin", "/usr/local/bin", "/snap/bin" })
                candidates.Add(Path.Combine(dir, exeName));
            try
            {
                var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                candidates.Add(Path.Combine(string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".local", "share") : xdg!, "SoundRay", "tools", exeName));
            }
            catch { }
        }
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    /// <summary>Video için doğrudan oynatılabilir ses akışı adresini döndürür (kısa süre önbelleklenir).</summary>
    public static async Task<YtDlpAudio> ResolveAudioAsync(string videoId, CancellationToken ct)
    {
        if (!VideoIdRegex.IsMatch(videoId))
            throw new ArgumentException("Geçersiz YouTube video kimliği.", nameof(videoId));

        lock (CacheLock)
        {
            if (Cache.TryGetValue(videoId, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
                return new YtDlpAudio(cached.Url, cached.UserAgent, cached.BitrateKbps, cached.Format);
        }

        var args = new List<string>
        {
            "-J", "--no-playlist", "--no-warnings", "--no-progress",
            "-f", AudioFormat,
            $"https://music.youtube.com/watch?v={videoId}"
        };
        AppendCookies(args);
        var (exit, stdout, stderr) = await RunAsync(args, ResolveTimeout, null, ct).ConfigureAwait(false);
        if (exit != 0)
            throw new InvalidOperationException("YouTube akışı çözülemedi: " + ShortError(stderr));

        string url;
        string? userAgent = null;
        var bitrateKbps = 0;
        string? format = null;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            url = ReadUrl(root);
            if (root.TryGetProperty("http_headers", out var headers) && headers.ValueKind == JsonValueKind.Object &&
                headers.TryGetProperty("User-Agent", out var ua) && ua.ValueKind == JsonValueKind.String)
                userAgent = ua.GetString();
            bitrateKbps = ReadBitrate(root);
            format = ReadFormat(root);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("YouTube yanıtı okunamadı: " + ex.Message, ex);
        }

        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("YouTube akış adresi bulunamadı.");

        var expiry = DateTimeOffset.UtcNow + CacheLifetime;
        if (TryReadExpire(url, out var exp) && exp < expiry) expiry = exp;

        lock (CacheLock)
        {
            if (Cache.Count > 200) Cache.Clear();
            Cache[videoId] = new CacheEntry(url, userAgent, bitrateKbps, format, expiry);
        }
        return new YtDlpAudio(url, userAgent, bitrateKbps, format);
    }

    private static int ReadBitrate(JsonElement root)
    {
        foreach (var name in new[] { "abr", "tbr" })
        {
            if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value) && value > 0)
                return (int)Math.Round(value);
        }
        // Bazı yanıtlarda seçilen biçim requested_formats / formats içinde gelir.
        foreach (var arrName in new[] { "requested_formats", "formats" })
        {
            if (!root.TryGetProperty(arrName, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("vcodec", out var vc) && vc.ValueKind == JsonValueKind.String && vc.GetString() != "none") continue;
                foreach (var name in new[] { "abr", "tbr" })
                {
                    if (item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value) && value > 0)
                        return (int)Math.Round(value);
                }
            }
        }
        return 0;
    }

    private static string? ReadFormat(JsonElement root)
    {
        var acodec = root.TryGetProperty("acodec", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        var ext = root.TryGetProperty("ext", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (!string.IsNullOrWhiteSpace(acodec))
        {
            var codec = acodec.ToLowerInvariant();
            if (codec.Contains("mp4a") || codec.Contains("aac")) return "AAC";
            if (codec.Contains("opus")) return "Opus";
            if (codec.Contains("vorbis")) return "Vorbis";
            if (codec.Contains("mp3")) return "MP3";
            if (codec.Contains("flac")) return "FLAC";
        }
        return string.IsNullOrWhiteSpace(ext) ? null : ext.ToUpperInvariant();
    }

    /// <summary>
    /// Ses akışını geçici bir dosyaya indirir (soundray_{token}.{uzantı}) ve yolunu döndürür.
    /// İlerleme 0-100 arasında bildirilir.
    /// </summary>
    public static async Task<(string Path, string Extension)> DownloadAudioAsync(
        string videoId, string directory, string token, Action<double> onProgress, CancellationToken ct)
    {
        if (!VideoIdRegex.IsMatch(videoId))
            throw new ArgumentException("Geçersiz YouTube video kimliği.", nameof(videoId));

        System.IO.Directory.CreateDirectory(directory);
        var prefix = "soundray_" + token;
        var template = Path.Combine(directory, prefix + ".%(ext)s");
        // İlk iki deneme varsayılan istemciyle, son deneme farklı istemcilerle yapılır;
        // YouTube'un ara sıra döndürdüğü geçici 403 / "format yok" hatalarına karşı.
        string?[] attemptClients = { null, null, "tv_embedded,web" };
        var lastError = "bilinmeyen hata";
        for (var attempt = 0; attempt < attemptClients.Length; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var args = new List<string>
            {
                // --fixup never: m4a kapsayıcı düzeltmesi ffmpeg gerektirir; ffmpeg yoksa indirme hata vermesin.
                "--no-playlist", "--newline", "--no-warnings", "--no-mtime", "--fixup", "never",
                "-f", AudioFormat,
                "-o", template
            };
            var client = attemptClients[attempt];
            if (client != null)
            {
                args.Add("--extractor-args");
                args.Add("youtube:player_client=" + client);
            }
            args.Add($"https://music.youtube.com/watch?v={videoId}");
            AppendCookies(args);

            try
            {
                var (exit, _, stderr) = await RunAsync(args, DownloadTimeout, line =>
                {
                    var m = ProgressRegex.Match(line);
                    if (m.Success &&
                        double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                        onProgress(Math.Clamp(pct, 0, 100));
                }, ct).ConfigureAwait(false);

                string? file = null;
                foreach (var f in System.IO.Directory.EnumerateFiles(directory, prefix + ".*"))
                {
                    var ext = System.IO.Path.GetExtension(f);
                    if (ext.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                        ext.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
                        ext.EndsWith(".temp", StringComparison.OrdinalIgnoreCase))
                        continue;
                    file = f;
                }

                if (exit == 0 && file != null && new FileInfo(file).Length >= 1024)
                    return (file, System.IO.Path.GetExtension(file).TrimStart('.'));

                lastError = ShortError(stderr);
            }
            catch (OperationCanceledException)
            {
                Cleanup(directory, prefix);
                throw;
            }
            catch (Exception ex)
            {
                lastError = ShortError(ex.Message);
            }

            Cleanup(directory, prefix);
            if (attempt + 1 < attemptClients.Length)
            {
                try { await Task.Delay(800, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
            }
        }

        Cleanup(directory, prefix);
        throw new InvalidOperationException("YouTube indirmesi başarısız: " + lastError);
    }

    private static void AppendCookies(List<string> args)
    {
        var path = CookiesPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        // Seçenekler URL'den önce gelmeli (liste son elemanı URL'dir).
        var at = Math.Max(0, args.Count - 1);
        args.Insert(at, "--cookies");
        args.Insert(at + 1, path);
    }

    public static bool HasCookies => !string.IsNullOrWhiteSpace(CookiesPath) && File.Exists(CookiesPath);

    /// <summary>
    /// Verilen çerez dosyasıyla YouTube Music hesabına erişilebiliyor mu diye dener;
    /// beğenilen müzik listesinden bir parça çözerek kullanılabilir ses kalitesini bildirir.
    /// </summary>
    public static async Task<(bool Ok, bool Premium, string Message)> CheckAccountAsync(string cookiesPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cookiesPath) || !File.Exists(cookiesPath))
            return (false, false, "Çerez dosyası bulunamadı.");

        string? videoId = null;
        string title = string.Empty;
        try
        {
            var probe = new List<string>
            {
                "--cookies", cookiesPath, "--flat-playlist", "--playlist-end", "1",
                "--no-warnings", "--print", "%(id)s", "https://music.youtube.com/playlist?list=LM"
            };
            var (exit, stdout, stderr) = await RunAsync(probe, ResolveTimeout, null, ct).ConfigureAwait(false);
            if (exit != 0)
                return (false, false, "Hesap doğrulanamadı: " + ShortError(stderr));
            videoId = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).FirstOrDefault(l => VideoIdRegex.IsMatch(l));

            if (string.IsNullOrEmpty(videoId))
                return (false, false, "Hesap doğrulanamadı: beğenilen müziklere erişilemedi (çerezler süresi dolmuş olabilir).");

            var titleProbe = new List<string>
            {
                "--cookies", cookiesPath, "--flat-playlist", "--playlist-end", "1",
                "--no-warnings", "--print", "%(title)s", "https://music.youtube.com/playlist?list=LM"
            };
            var (_, tt, _) = await RunAsync(titleProbe, ResolveTimeout, null, ct).ConfigureAwait(false);
            title = tt.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).FirstOrDefault() ?? string.Empty;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, false, "Hesap doğrulanamadı: " + ShortError(ex.Message));
        }

        var premium = false;
        try
        {
            var args = new List<string>
            {
                "-J", "--no-playlist", "--no-warnings", "--cookies", cookiesPath,
                "-f", AudioFormat, $"https://music.youtube.com/watch?v={videoId}"
            };
            var (exit, stdout, _) = await RunAsync(args, ResolveTimeout, null, ct).ConfigureAwait(false);
            if (exit == 0)
            {
                using var doc = JsonDocument.Parse(stdout);
                var abr = ReadAbr(doc.RootElement);
                premium = abr >= 190;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var label = string.IsNullOrWhiteSpace(title) ? string.Empty : $" · {title}";
        var msg = (premium
            ? "Hesap doğrulandı · Premium kalite (256 kbps) kullanılabilir."
            : "Hesap doğrulandı · Standart kalite kullanılabilir (Premium ise 256 kbps seçilir).") + label;
        return (true, premium, msg);
    }

    private static double ReadAbr(JsonElement root)
    {
        double best = 0;
        if (root.TryGetProperty("abr", out var abrEl) && abrEl.ValueKind == JsonValueKind.Number) best = Math.Max(best, abrEl.GetDouble());
        if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in formats.EnumerateArray())
            {
                if (f.TryGetProperty("abr", out var fa) && fa.ValueKind == JsonValueKind.Number)
                    best = Math.Max(best, fa.GetDouble());
            }
        }
        return best;
    }

    private static void Cleanup(string directory, string prefix)
    {
        try
        {
            foreach (var f in System.IO.Directory.EnumerateFiles(directory, prefix + ".*"))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    private static string ReadUrl(JsonElement root)
    {
        if (root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
            return u.GetString() ?? string.Empty;
        if (root.TryGetProperty("requested_downloads", out var rd) && rd.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rd.EnumerateArray())
            {
                if (item.TryGetProperty("url", out var du) && du.ValueKind == JsonValueKind.String)
                    return du.GetString() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static bool TryReadExpire(string url, out DateTimeOffset expire)
    {
        expire = default;
        try
        {
            var q = url.IndexOf('?');
            if (q < 0) return false;
            foreach (var pair in url[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!pair.StartsWith("expire=", StringComparison.Ordinal)) continue;
                if (long.TryParse(pair["expire=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs) && secs > 0)
                {
                    expire = DateTimeOffset.FromUnixTimeSeconds(secs);
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        IReadOnlyList<string> args, TimeSpan timeout, Action<string>? onStdoutLine, CancellationToken ct)
    {
        var exe = ExePath ?? throw new InvalidOperationException("yt-dlp.exe bulunamadı (Tools klasörü).");
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) throw new InvalidOperationException("yt-dlp başlatılamadı.");

            var stdout = new StringBuilder();
            var stdoutTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (stdout.Length < 4_000_000) stdout.AppendLine(line);
                    onStdoutLine?.Invoke(line);
                }
            });
            var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                await Task.WhenAny(stdoutTask, Task.Delay(1000)).ConfigureAwait(false);
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException("yt-dlp zaman aşımına uğradı.");
            }

            await Task.WhenAny(stdoutTask, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            var stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return (proc.ExitCode, stdout.ToString(), stderr);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string ShortError(string? stderr)
    {
        var text = (stderr ?? string.Empty).Trim();
        if (text.Length == 0) return "bilinmeyen hata";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var line = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault() ?? text;
        line = Regex.Replace(line, @"^ERROR:\s*", string.Empty, RegexOptions.IgnoreCase);
        return line.Length > 240 ? line[..240] + "…" : line;
    }
}
