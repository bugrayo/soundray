using System.IO;
using LibVLCSharp.Shared;
using SoundRay.Models;

namespace SoundRay.Services;

/// <summary>LibVLC tabanlı ses oynatıcı sarmalayıcısı (yalnızca ses, görüntü yok).
/// LibVLC sistemde yoksa uygulama çökmez; <see cref="IsAvailable"/> false olur ve oynatma çağrıları sessizce yok sayılır.</summary>
public class AudioPlayer : IDisposable
{
    private LibVLC? _libvlc;
    private MediaPlayer? _mp;
    private Media? _media;
    private bool _disposed;

    public bool IsAvailable { get; private set; }
    public string? InitError { get; private set; }

    public event EventHandler? Playing;
    public event EventHandler? Paused;
    public event EventHandler? Stopped;
    public event EventHandler? EndReached;
    public event EventHandler? EncounteredError;
    public event EventHandler? Opening;
    public event EventHandler<float>? Buffering;

    public AudioPlayer()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // Linux'ta libvlc genellikle sistem kütüphane dizinlerinde libvlc.so.5 olarak bulunur.
                TryPreloadLinuxLibVlc();
            }
            Core.Initialize();
            _libvlc = new LibVLC("--no-video", "--no-osd", "--no-snapshot-preview", "--no-spu", "--quiet");
            _mp = new MediaPlayer(_libvlc);
            _mp.Playing += (_, _) => Playing?.Invoke(this, EventArgs.Empty);
            _mp.Paused += (_, _) => Paused?.Invoke(this, EventArgs.Empty);
            _mp.Stopped += (_, _) => Stopped?.Invoke(this, EventArgs.Empty);
            _mp.EndReached += (_, _) => EndReached?.Invoke(this, EventArgs.Empty);
            _mp.EncounteredError += (_, _) => EncounteredError?.Invoke(this, EventArgs.Empty);
            _mp.Opening += (_, _) => Opening?.Invoke(this, EventArgs.Empty);
            _mp.Buffering += (_, e) => Buffering?.Invoke(this, e.Cache);
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            InitError = ex.Message;
            IsAvailable = false;
            try { App.Log("[audio] LibVLC başlatılamadı: " + ex); } catch { }
            try { _mp?.Dispose(); } catch { }
            try { _libvlc?.Dispose(); } catch { }
            _mp = null;
            _libvlc = null;
        }
    }

    /// <summary>Linux'ta VLC paketinin sağladığı libvlc.so.5'i olası dizinlerden önceden yüklemeyi dener.</summary>
    private static void TryPreloadLinuxLibVlc()
    {
        try
        {
            var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
            {
                System.Runtime.InteropServices.Architecture.Arm64 => "aarch64-linux-gnu",
                System.Runtime.InteropServices.Architecture.X86 => "i386-linux-gnu",
                _ => "x86_64-linux-gnu"
            };
            var candidates = new[]
            {
                $"/usr/lib/{arch}/libvlc.so.5",
                $"/usr/lib/{arch}/vlc/libvlc.so.5",
                "/usr/lib/libvlc.so.5",
                "/usr/lib64/libvlc.so.5",
                "/usr/local/lib/libvlc.so.5",
                "/var/lib/flatpak/runtime/org.videolan.VLC.Plugin.PulseAudio/x86_64/stable/active/files/lib/libvlc.so.5"
            };
            foreach (var c in candidates)
            {
                if (File.Exists(c))
                {
                    try { System.Runtime.InteropServices.NativeLibrary.Load(c); } catch { }
                }
            }
        }
        catch { }
    }

    public bool IsPlaying => !_disposed && _mp != null && _mp.IsPlaying;
    public long PositionMs => _disposed || _mp == null ? 0 : Math.Max(0, _mp.Time);
    public long LengthMs => _disposed || _mp == null ? 0 : Math.Max(0, _mp.Length);
    public bool IsSeekable => !_disposed && _mp != null && _mp.IsSeekable;
    public bool IsMuted
    {
        get => !_disposed && _mp != null && _mp.Mute;
        set { if (!_disposed && _mp != null) _mp.Mute = value; }
    }

    public void SetVolume(int volume)
    {
        if (_disposed || _mp == null) return;
        try { _mp.Volume = Math.Clamp(volume, 0, 100); } catch { }
    }

    public void Play(StreamInfo info)
    {
        if (_disposed || _mp == null || _libvlc == null) return;
        StopInternal();
        try
        {
            Media media;
            if (info.IsLocal && File.Exists(info.Url))
            {
                media = new Media(_libvlc, info.Url, FromType.FromPath);
            }
            else
            {
                media = new Media(_libvlc, info.Url, FromType.FromLocation);
                if (!string.IsNullOrWhiteSpace(info.UserAgent))
                    media.AddOption($":http-user-agent={info.UserAgent}");
                if (!string.IsNullOrWhiteSpace(info.Referer))
                    media.AddOption($":http-referrer={info.Referer}");
                media.AddOption(":network-caching=1200");
                media.AddOption(":http-reconnect=true");
            }
            _media = media;
            _mp.Play(media);
        }
        catch
        {
            EncounteredError?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Çalan parçayı duraklatır (duraklatılmışsa devam ettirir).</summary>
    public void Pause()
    {
        if (_disposed || _mp == null) return;
        try { if (_mp.CanPause && _mp.IsPlaying) _mp.SetPause(true); } catch { }
    }

    public void Resume()
    {
        if (_disposed || _mp == null) return;
        try { _mp.SetPause(false); } catch { }
    }

    public void Stop()
    {
        if (_disposed || _mp == null) return;
        try { _mp.Stop(); } catch { }
    }

    private void StopInternal()
    {
        if (_mp == null) return;
        try { if (_mp.IsPlaying || _mp.Time > 0) _mp.Stop(); } catch { }
        try { _media?.Dispose(); } catch { }
        _media = null;
    }

    public void SeekTo(long ms)
    {
        if (_disposed || _mp == null) return;
        try
        {
            if (_mp.IsSeekable && ms >= 0)
                _mp.Time = ms;
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mp?.Stop(); } catch { }
        try { _media?.Dispose(); } catch { }
        try { _mp?.Dispose(); } catch { }
        try { _libvlc?.Dispose(); } catch { }
    }
}
