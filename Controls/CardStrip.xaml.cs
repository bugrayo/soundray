using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundRay.Models;
using SoundRay.Services;
using SoundRay.ViewModels;

namespace SoundRay.Controls;

/// <summary>Yatay kaydırılabilir kapak kartları şeridi (son çalınanlar, favoriler, indirilenler).</summary>
public partial class CardStrip : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(CardStrip), new PropertyMetadata(null, OnItemsSourceChanged));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(CardStrip), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(CardStrip), new PropertyMetadata(string.Empty));

    private INotifyCollectionChanged? _observed;
    private bool _hooked;

    public CardStrip()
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

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var strip = (CardStrip)d;
        if (strip._observed != null) strip._observed.CollectionChanged -= strip.OnCollectionChanged;
        strip._observed = e.NewValue as INotifyCollectionChanged;
        if (strip._observed != null) strip._observed.CollectionChanged += strip.OnCollectionChanged;
        strip.RefreshState();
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
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack)) UpdateCurrent();
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) SyncFlags();
        else Dispatcher.BeginInvoke(SyncFlags);
    }

    private void OnDownloadsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) SyncFlags();
        else Dispatcher.BeginInvoke(SyncFlags);
    }

    private void SyncFlags()
    {
        if (!AppServices.IsInitialized) return;
        var list = Items.ToList();
        AppServices.Library.SyncFlags(list);
        AppServices.Downloads.SyncFlags(list);
    }

    private IEnumerable<Track> Items => ItemsSource?.OfType<Track>() ?? Enumerable.Empty<Track>();

    private void RefreshState()
    {
        SyncFlags();
        UpdateCurrent();
    }

    private void UpdateCurrent()
    {
        var currentId = AppServices.IsInitialized ? AppServices.Player.CurrentTrack?.Id : null;
        foreach (var t in Items) t.IsCurrent = currentId != null && t.Id == currentId;
    }

    private void OnStripWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        Strip.ScrollToHorizontalOffset(Strip.HorizontalOffset - e.Delta * 0.8);
        e.Handled = true;
    }

    private void OnItemsClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src && TrackList.FindAncestor<Button>(src) != null) return;
        var presenter = TrackList.FindAncestor<ContentPresenter>(e.OriginalSource as DependencyObject);
        if (presenter?.DataContext is Track t)
        {
            Play(t);
            e.Handled = true;
        }
    }

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is Track t)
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
}
