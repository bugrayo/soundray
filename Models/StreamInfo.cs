namespace SoundRay.Models;

/// <summary>
/// Oynatıcıya verilecek çözümlenmiş akış bilgisi.
/// </summary>
public sealed record StreamInfo(string Url, string? UserAgent = null, string? Referer = null, bool IsLocal = false,
    int BitrateKbps = 0, string? Format = null);

public class LyricLine : System.ComponentModel.INotifyPropertyChanged
{
    public TimeSpan Time { get; set; }
    public string Text { get; set; } = string.Empty;

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    /// <summary>Aktif satırın hemen komşusu (biraz daha soluk, hafif bulanık).</summary>
    private bool _isNear;
    public bool IsNear
    {
        get => _isNear;
        set
        {
            if (_isNear == value) return;
            _isNear = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsNear)));
        }
    }

    /// <summary>Aktif satırdan uzak satır (soluk ve bulanık).</summary>
    private bool _isFar;
    public bool IsFar
    {
        get => _isFar;
        set
        {
            if (_isFar == value) return;
            _isFar = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsFar)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public class PlayRecord
{
    public string TrackId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string SourceId { get; set; } = "local";
    public DateTimeOffset PlayedAt { get; set; } = DateTimeOffset.UtcNow;
    public double Seconds { get; set; }
}
