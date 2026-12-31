using System.ComponentModel;
using System.Runtime.CompilerServices;
using SoundRay.Services;

namespace SoundRay.Models;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Converting,
    Completed,
    Failed,
    Canceled
}

/// <summary>Toplu indirme (liste / albüm) sonucunun özeti.</summary>
public class BulkDownloadResult
{
    public int Total { get; init; }
    public int Queued { get; init; }
    public int AlreadyDownloaded { get; init; }
    public int AlreadyQueued { get; init; }
    public int NotDownloadable { get; init; }
    public bool Offline { get; init; }
    public int Skipped => AlreadyDownloaded + AlreadyQueued + NotDownloadable;
}

/// <summary>
/// İndirme kuyruğundaki bir öğe. Arayüz tarafından doğrudan dinlenir.
/// </summary>
public class DownloadItem : INotifyPropertyChanged
{
    private DownloadStatus _status = DownloadStatus.Queued;
    private double _progress;
    private string _statusText = "Sırada";
    private string? _error;
    private string? _filePath;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required Track Track { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public DownloadStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(IsIndeterminate));
        }
    }

    public double Progress
    {
        get => _progress;
        set { if (Math.Abs(_progress - value) < 0.01) return; _progress = Math.Clamp(value, 0, 100); OnPropertyChanged(); }
    }

    public string StatusText
    {
        get => Loc.Tr(_statusText);
        set { if (_statusText == value) return; _statusText = value; OnPropertyChanged(); }
    }

    public string? Error
    {
        get => _error;
        set { if (_error == value) return; _error = value; OnPropertyChanged(); }
    }

    public string? FilePath
    {
        get => _filePath;
        set { if (_filePath == value) return; _filePath = value; OnPropertyChanged(); }
    }

    public bool IsActive => Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Converting;
    public bool IsCompleted => Status == DownloadStatus.Completed;
    public bool IsFailed => Status is DownloadStatus.Failed or DownloadStatus.Canceled;
    public bool CanCancel => Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Converting;
    public bool CanRetry => IsFailed;
    public bool IsIndeterminate => Status == DownloadStatus.Converting || (Status == DownloadStatus.Queued);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
