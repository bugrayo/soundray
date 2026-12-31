using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using SoundRay.Models;
using SoundRay.Services;

namespace SoundRay.ViewModels;

public class DownloadsViewModel : ObservableObject, IPageViewModel
{
    private readonly DownloadManager _downloads;
    private readonly LibraryService _library;
    private readonly SettingsService _settings;
    private readonly PlayerViewModel _player;
    private readonly NotificationService _notify;

    public ObservableCollection<DownloadItem> Items => _downloads.Items;

    /// <summary>Kitaplıkta kayıtlı, diski dolu indirilmiş parçalar (oturumlar arası kalıcı).</summary>
    public ObservableCollection<Track> DownloadedTracks { get; } = new();

    public DownloadsViewModel(DownloadManager downloads, SettingsService settings, PlayerViewModel player, NotificationService notify, LibraryService library)
    {
        _downloads = downloads;
        _library = library;
        _settings = settings;
        _player = player;
        _notify = notify;

        CancelCommand = new RelayCommand<DownloadItem>(d => { if (d != null) _downloads.Cancel(d); });
        RetryCommand = new RelayCommand<DownloadItem>(d => { if (d != null) _downloads.Retry(d); });
        RemoveCommand = new RelayCommand<DownloadItem>(d => { if (d != null) _downloads.Remove(d); });
        ClearCompletedCommand = new RelayCommand(() => _downloads.ClearCompleted(), () => CanClearCompleted);
        OpenFolderCommand = new RelayCommand(OpenDownloadFolder);
        OpenFileCommand = new RelayCommand<DownloadItem>(d => { if (d != null) DownloadManager.OpenInExplorer(d.FilePath); });
        PlayDownloadedCommand = new AsyncRelayCommand<DownloadItem>(PlayDownloadedAsync);

        foreach (var item in _downloads.Items) item.PropertyChanged += OnItemChanged;
        _downloads.Items.CollectionChanged += OnItemsChanged;
        _downloads.Changed += (_, _) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(new Action(() => { RefreshCounts(); RefreshDownloaded(); }));
            else
            {
                RefreshCounts();
                RefreshDownloaded();
            }
        };
        RefreshCounts();
        RefreshDownloaded();
    }

    public ICommand CancelCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ClearCompletedCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand OpenFileCommand { get; }
    public ICommand PlayDownloadedCommand { get; }

    public string DownloadFolder => string.IsNullOrWhiteSpace(_settings.Settings.DownloadFolder)
        ? AppPaths.DefaultDownloadDir
        : _settings.Settings.DownloadFolder;

    private int _activeCount;
    public int ActiveCount { get => _activeCount; private set => Set(ref _activeCount, value); }

    private int _completedCount;
    public int CompletedCount { get => _completedCount; private set => Set(ref _completedCount, value); }

    private int _failedCount;
    public int FailedCount { get => _failedCount; private set => Set(ref _failedCount, value); }

    public bool IsEmpty => Items.Count == 0;
    public bool HasItems => Items.Count > 0;
    public bool HasDownloaded => DownloadedTracks.Count > 0;
    public bool IsCompletelyEmpty => Items.Count == 0 && DownloadedTracks.Count == 0;
    public string DownloadedHeader => Loc.F("downloaded_header_fmt", DownloadedTracks.Count);
    public string OfflineReadyText => DownloadedTracks.Count == 0
        ? Loc.Tr("Çevrimdışı dinlemeye hazır")
        : Loc.F("downloaded_ready_fmt", DownloadedTracks.Count);
    public bool CanClearCompleted => Items.Any(i => i.IsCompleted || i.IsFailed);
    public string SummaryText => Items.Count == 0
        ? (DownloadedTracks.Count > 0 ? Loc.F("downloaded_count_fmt", DownloadedTracks.Count) : Loc.Tr("İndirme kuyruğu boş"))
        : Loc.F("downloads_active_fmt", ActiveCount, CompletedCount) + (FailedCount > 0 ? Loc.F("downloads_failed_fmt", FailedCount) : string.Empty);

    public void OnActivated()
    {
        OnPropertyChanged(nameof(DownloadFolder));
        RefreshCounts();
        RefreshDownloaded();
    }

    private void RefreshDownloaded()
    {
        var items = _library.Downloads.Select(t => t.Clone()).ToList();
        _library.SyncFlags(items);
        _downloads.SyncFlags(items);
        DownloadedTracks.Clear();
        foreach (var t in items) DownloadedTracks.Add(t);
        OnPropertyChanged(nameof(HasDownloaded));
        OnPropertyChanged(nameof(IsCompletelyEmpty));
        OnPropertyChanged(nameof(DownloadedHeader));
        OnPropertyChanged(nameof(OfflineReadyText));
        OnPropertyChanged(nameof(SummaryText));
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (DownloadItem item in e.OldItems) item.PropertyChanged -= OnItemChanged;
        if (e.NewItems != null)
            foreach (DownloadItem item in e.NewItems) item.PropertyChanged += OnItemChanged;
        RefreshCounts();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItem.Status) or nameof(DownloadItem.Progress) or nameof(DownloadItem.FilePath))
            RefreshCounts();
    }

    private void RefreshCounts()
    {
        ActiveCount = Items.Count(i => i.IsActive);
        CompletedCount = Items.Count(i => i.IsCompleted);
        FailedCount = Items.Count(i => i.IsFailed);
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsCompletelyEmpty));
        OnPropertyChanged(nameof(CanClearCompleted));
        OnPropertyChanged(nameof(SummaryText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void OpenDownloadFolder()
    {
        try
        {
            var folder = DownloadFolder;
            Directory.CreateDirectory(folder);
            DownloadManager.OpenInExplorer(folder);
        }
        catch (Exception ex)
        {
            _notify.Error("Klasör açılamadı", ex.Message);
        }
    }

    private async Task PlayDownloadedAsync(DownloadItem? item)
    {
        if (item == null || item.Status != DownloadStatus.Completed || string.IsNullOrWhiteSpace(item.FilePath)) return;
        if (!File.Exists(item.FilePath))
        {
            _notify.Error("Dosya bulunamadı", "İndirilen dosya taşınmış ya da silinmiş olabilir.");
            return;
        }
        var track = item.Track.Clone();
        track.SourceId = "download";
        track.LocalFilePath = item.FilePath;
        track.StreamUrl = null;
        track.Extra = null;
        track.IsLive = false;
        track.IsPreview = false;
        track.Downloadable = false;
        await _player.PlaySingle(track);
    }
}
