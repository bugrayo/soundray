using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.Services.Platforms;
using SoundRay.ViewModels;

namespace SoundRay.Controls;

/// <summary>
/// Yeniden kullanılabilir parça listesi: kapak, başlık, sanatçı, indirildi rozeti, süre, favori,
/// indirme (ve ilerleme), bilgi penceresi ve sağ tık menüsü. Tek tıkla oynatır; favori/indirme/çalan
/// durumları kitaplık, indirme yöneticisi ve oynatıcıyla eşitlenir.
/// </summary>
public partial class TrackList : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(TrackList), new PropertyMetadata(null, OnItemsSourceChanged));

    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(TrackList), new PropertyMetadata("Henüz parça yok"));

    public static readonly DependencyProperty EmptyGlyphProperty = DependencyProperty.Register(
        nameof(EmptyGlyph), typeof(string), typeof(TrackList), new PropertyMetadata("\uEC4F"));

    public static readonly DependencyProperty RemoveCommandProperty = DependencyProperty.Register(
        nameof(RemoveCommand), typeof(ICommand), typeof(TrackList), new PropertyMetadata(null));

    public static readonly DependencyProperty RemoveLabelProperty = DependencyProperty.Register(
        nameof(RemoveLabel), typeof(string), typeof(TrackList), new PropertyMetadata("Listeden çıkar"));

    /// <summary>Satırlarda kaynak platform rozeti gösterilsin mi? (varsayılan: evet)</summary>
    public static readonly DependencyProperty ShowSourceProperty = DependencyProperty.Register(
        nameof(ShowSource), typeof(bool), typeof(TrackList), new PropertyMetadata(true));

    /// <summary>Satırlarda "..." bilgi düğmesi gösterilsin mi? Kaynak platform bilgisi buradadır.</summary>
    public static readonly DependencyProperty ShowInfoProperty = DependencyProperty.Register(
        nameof(ShowInfo), typeof(bool), typeof(TrackList), new PropertyMetadata(false));

    private INotifyCollectionChanged? _observed;
    private Track? _contextTrack;
    private Track? _infoTrack;
    private bool _hooked;

    public TrackList()
    {
        InitializeComponent();
        Loaded += (_, _) => Hook();
        Unloaded += (_, _) => Unhook();
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public string EmptyGlyph
    {
        get => (string)GetValue(EmptyGlyphProperty);
        set => SetValue(EmptyGlyphProperty, value);
    }

    /// <summary>Verilirse her satırda ve sağ tık menüsünde "listeden çıkar" eylemi gösterilir; parametre Track'tir.</summary>
    public ICommand? RemoveCommand
    {
        get => (ICommand?)GetValue(RemoveCommandProperty);
        set => SetValue(RemoveCommandProperty, value);
    }

    public string RemoveLabel
    {
        get => (string)GetValue(RemoveLabelProperty);
        set => SetValue(RemoveLabelProperty, value);
    }

    public bool ShowSource
    {
        get => (bool)GetValue(ShowSourceProperty);
        set => SetValue(ShowSourceProperty, value);
    }

    public bool ShowInfo
    {
        get => (bool)GetValue(ShowInfoProperty);
        set => SetValue(ShowInfoProperty, value);
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var list = (TrackList)d;
        list.DetachSource();
        list.AttachSource(e.NewValue as IEnumerable);
    }

    private void AttachSource(IEnumerable? source)
    {
        if (source is INotifyCollectionChanged n)
        {
            _observed = n;
            n.CollectionChanged += OnCollectionChanged;
        }
        RefreshState();
    }

    private void DetachSource()
    {
        if (_observed != null) _observed.CollectionChanged -= OnCollectionChanged;
        _observed = null;
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshState();

    private void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        if (AppServices.IsInitialized)
        {
            AppServices.Player.PropertyChanged += OnPlayerPropertyChanged;
            AppServices.Library.Changed += OnLibraryChanged;
            AppServices.Downloads.Changed += OnDownloadsChanged;
        }
        RefreshState();
    }

    private void Unhook()
    {
        if (!_hooked) return;
        _hooked = false;
        if (AppServices.IsInitialized)
        {
            AppServices.Player.PropertyChanged -= OnPlayerPropertyChanged;
            AppServices.Library.Changed -= OnLibraryChanged;
            AppServices.Downloads.Changed -= OnDownloadsChanged;
        }
        InfoPopup.IsOpen = false;
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack)) UpdateCurrent();
    }

    private void OnLibraryChanged(object? sender, EventArgs e) => SyncRowState();

    private void OnDownloadsChanged(object? sender, EventArgs e) => SyncRowState();

    private void SyncRowState()
    {
        // Favori + indirme durumlarını (rozet, ilerleme, silme) satırlara yansıt.
        if (Dispatcher.CheckAccess()) SyncNow();
        else Dispatcher.BeginInvoke(SyncNow);
    }

    private void SyncNow()
    {
        if (!AppServices.IsInitialized) return;
        var list = Items.ToList();
        AppServices.Library.SyncFlags(list);
        AppServices.Downloads.SyncFlags(list);
    }

    private IEnumerable<Track> Items => ItemsSource?.OfType<Track>() ?? Enumerable.Empty<Track>();

    private void RefreshState()
    {
        SyncNow();
        UpdateCurrent();
        EmptyPanel.Visibility = ItemsSource == null || !Items.Any() ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCurrent()
    {
        var currentId = AppServices.IsInitialized ? AppServices.Player.CurrentTrack?.Id : null;
        foreach (var t in Items) t.IsCurrent = currentId != null && t.Id == currentId;
    }

    // ---------------------------------------------------------------- tıklama / klavye
    private void OnListClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src && FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(src) != null) return;
        var track = TrackFromSource(e.OriginalSource as DependencyObject);
        if (track == null) return;
        // Bilgi penceresi açıkken satıra tıklamak pencereyi kapatır, ekstra oynatma başlatmaz.
        if (InfoPopup.IsOpen)
        {
            InfoPopup.IsOpen = false;
            e.Handled = true;
            return;
        }
        Play(track);
        e.Handled = true;
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && InfoPopup.IsOpen)
        {
            InfoPopup.IsOpen = false;
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if (List.SelectedItem is Track t)
        {
            Play(t);
            e.Handled = true;
        }
    }

    private void Play(Track track)
    {
        var list = Items.ToList();
        if (list.Count == 0) return;
        _ = AppServices.Player.PlayFromList(list, track);
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is Track t)
            AppServices.Library.ToggleFavorite(t);
        e.Handled = true;
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is Track t)
            AppServices.Downloads.Enqueue(t);
        e.Handled = true;
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is Track t)
        {
            var cmd = RemoveCommand;
            if (cmd != null && cmd.CanExecute(t)) cmd.Execute(t);
        }
        e.Handled = true;
    }

    // ---------------------------------------------------------------- bilgi penceresi
    private void OnInfoClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not Track t) return;
        e.Handled = true;
        if (InfoPopup.IsOpen && ReferenceEquals(_infoTrack, t))
        {
            InfoPopup.IsOpen = false;
            return;
        }
        OpenInfo(t, fe, anchoredToButton: true);
    }

    private void OpenInfo(Track track, FrameworkElement anchor, bool anchoredToButton)
    {
        _infoTrack = track;
        InfoCard.DataContext = track;
        InfoPopup.PlacementTarget = anchor;
        InfoPopup.Placement = anchoredToButton
            ? System.Windows.Controls.Primitives.PlacementMode.Bottom
            : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        InfoPopup.HorizontalOffset = anchoredToButton ? -292 : 0;
        InfoPopup.VerticalOffset = anchoredToButton ? 6 : 0;
        InfoPopup.IsOpen = false;
        InfoPopup.IsOpen = true;
    }

    private void CloseInfo()
    {
        InfoPopup.IsOpen = false;
    }

    private void OnInfoPopupClosed(object? sender, EventArgs e)
    {
        _infoTrack = null;
    }

    private void OnInfoPlayClick(object sender, RoutedEventArgs e)
    {
        var t = _infoTrack;
        CloseInfo();
        if (t != null) Play(t);
        e.Handled = true;
    }

    private void OnInfoDownloadClick(object sender, RoutedEventArgs e)
    {
        var t = _infoTrack;
        CloseInfo();
        if (t != null) AppServices.Downloads.Enqueue(t);
        e.Handled = true;
    }

    private void OnInfoDeleteClick(object sender, RoutedEventArgs e)
    {
        var t = _infoTrack;
        CloseInfo();
        ConfirmAndDeleteDownload(t);
        e.Handled = true;
    }

    private void OnInfoSourceClick(object sender, RoutedEventArgs e)
    {
        var t = _infoTrack;
        CloseInfo();
        OpenSourceFor(t);
        e.Handled = true;
    }

    private void OnInfoCloseClick(object sender, RoutedEventArgs e)
    {
        CloseInfo();
        e.Handled = true;
    }

    private void ConfirmAndDeleteDownload(Track? track)
    {
        if (track == null) return;
        var owner = Window.GetWindow(this);
        var message = $"“{track.Title}” parçasının indirilen dosyası bu bilgisayardan silinsin mi?\n\nParçayı istediğin zaman yeniden indirebilirsin.";
        var result = owner != null
            ? MessageBox.Show(owner, message, "İndirilmişi sil", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, "İndirilmişi sil", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;

        if (AppServices.Downloads.DeleteDownloaded(track))
            AppServices.Notifications.Success("İndirilen dosya silindi", $"{track.DisplayArtist} — {track.Title}");
        else
            AppServices.Notifications.Warning("Dosya silinemedi", "Parça çalıyor ya da dosya başka bir uygulama tarafından kullanılıyor olabilir.");
    }

    private void OpenSourceFor(Track? track)
    {
        if (track == null) return;
        if (track.SourceId is "local" or "download")
        {
            DownloadManager.OpenInExplorer(track.LocalFilePath);
            return;
        }
        var svc = AppServices.GetService(track.SourceId);
        if (svc != null) _ = svc.OpenExternallyAsync(track);
        else if (!string.IsNullOrWhiteSpace(track.SourceUrl)) MusicServiceBase.OpenUrl(track.SourceUrl!);
    }

    // ---------------------------------------------------------------- sağ tık menüsü
    private void OnListRightClick(object sender, MouseButtonEventArgs e)
    {
        _contextTrack = TrackFromSource(e.OriginalSource as DependencyObject);
        if (_contextTrack != null) List.SelectedItem = _contextTrack;
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (InfoPopup.IsOpen) InfoPopup.IsOpen = false;
        var track = _contextTrack ?? List.SelectedItem as Track;
        if (track == null)
        {
            e.Handled = true;
            return;
        }
        _contextTrack = track;
        MenuFav.Header = track.IsFavorite ? "Favorilerden çıkar" : "Favorilere ekle";
        var svc = AppServices.GetService(track.SourceId);
        var canDownload = track.ShowDownloadButton;
        MenuDownload.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
        MenuDownload.Header = track.IsDownloading ? "İndiriliyor…" : "İndir";
        MenuDownload.IsEnabled = canDownload;
        MenuDeleteDownload.Visibility = track.CanDeleteDownload ? Visibility.Visible : Visibility.Collapsed;

        var removeCmd = RemoveCommand;
        MenuRemove.Visibility = removeCmd != null ? Visibility.Visible : Visibility.Collapsed;
        MenuRemove.Header = string.IsNullOrWhiteSpace(RemoveLabel) ? "Listeden çıkar" : RemoveLabel;
        MenuRemove.IsEnabled = removeCmd?.CanExecute(track) ?? false;

        var isFile = track.SourceId is "local" or "download";
        var hasFile = !string.IsNullOrWhiteSpace(track.LocalFilePath) && System.IO.File.Exists(track.LocalFilePath);
        MenuFolder.Visibility = isFile && hasFile ? Visibility.Visible : Visibility.Collapsed;
        var hasSource = !string.IsNullOrWhiteSpace(track.SourceUrl);
        MenuSource.Visibility = !isFile && (hasSource || (svc != null && track.SourceId is not "local")) ? Visibility.Visible : Visibility.Collapsed;
        MenuSource.Header = track.SourceId switch
        {
            "apple" => "Apple Music'te aç",
            "ytmusic" => "YouTube Music'te aç",
            "soundcloud" => "SoundCloud'da aç",
            "radio" => "İstasyon sitesini aç",
            "archive" => "Internet Archive'da aç",
            "spotify" => "Spotify'da aç",
            _ => "Kaynağında aç"
        };
    }

    private void OnMenuPlay(object sender, RoutedEventArgs e)
    {
        if (_contextTrack != null) Play(_contextTrack);
    }

    private void OnMenuQueue(object sender, RoutedEventArgs e)
    {
        if (_contextTrack != null) _ = AppServices.Player.AddToQueueAsync(_contextTrack);
    }

    private void OnMenuFav(object sender, RoutedEventArgs e)
    {
        if (_contextTrack != null) AppServices.Library.ToggleFavorite(_contextTrack);
    }

    private void OnMenuDownload(object sender, RoutedEventArgs e)
    {
        if (_contextTrack != null) AppServices.Downloads.Enqueue(_contextTrack);
    }

    private void OnMenuDeleteDownload(object sender, RoutedEventArgs e)
    {
        ConfirmAndDeleteDownload(_contextTrack);
    }

    private void OnMenuRemove(object sender, RoutedEventArgs e)
    {
        var t = _contextTrack;
        var cmd = RemoveCommand;
        if (t != null && cmd != null && cmd.CanExecute(t)) cmd.Execute(t);
    }

    private void OnMenuInfo(object sender, RoutedEventArgs e)
    {
        if (_contextTrack == null) return;
        OpenInfo(_contextTrack, List, anchoredToButton: false);
    }

    private void OnMenuSource(object sender, RoutedEventArgs e)
    {
        var t = _contextTrack;
        if (t == null) return;
        var svc = AppServices.GetService(t.SourceId);
        if (svc != null) _ = svc.OpenExternallyAsync(t);
        else if (!string.IsNullOrWhiteSpace(t.SourceUrl)) MusicServiceBase.OpenUrl(t.SourceUrl!);
    }

    private void OnMenuFolder(object sender, RoutedEventArgs e)
    {
        var t = _contextTrack;
        if (t != null) DownloadManager.OpenInExplorer(t.LocalFilePath);
    }

    // ---------------------------------------------------------------- yardımcılar
    internal static Track? TrackFromSource(DependencyObject? source)
    {
        var item = FindAncestor<ListBoxItem>(source);
        return item?.DataContext as Track;
    }

    internal static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
