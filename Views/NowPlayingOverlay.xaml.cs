using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoundRay.ViewModels;

namespace SoundRay.Views;

public partial class NowPlayingOverlay : UserControl
{
    private PlayerViewModel? _player;
    private readonly DispatcherTimer _scrollTimer;
    private double _scrollFrom;
    private double _scrollTo;
    private long _scrollStartMs;
    private const double ScrollDurationMs = 560;

    public NowPlayingOverlay()
    {
        InitializeComponent();
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
        _scrollTimer.Tick += OnScrollTick;
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => { Hook(DataContext as PlayerViewModel); ScrollToActive(false); };
        Unloaded += (_, _) => { Hook(null); _scrollTimer.Stop(); };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Hook(e.NewValue as PlayerViewModel);
        ScrollToActive(false);
    }

    private void Hook(PlayerViewModel? player)
    {
        if (ReferenceEquals(_player, player)) return;
        if (_player != null) _player.PropertyChanged -= OnPlayerPropertyChanged;
        _player = player;
        if (_player != null) _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.ActiveLyricIndex):
                ScrollToActive(true);
                break;
            case nameof(PlayerViewModel.IsNowPlayingOpen):
                if (_player?.IsNowPlayingOpen == true) ScrollToActive(false);
                break;
            case nameof(PlayerViewModel.HasLyrics):
            case nameof(PlayerViewModel.IsLyricsSynced):
                ScrollToActive(false);
                break;
        }
    }

    /// <summary>Aktif söz satırını Apple Music benzeri yumuşak bir kaydırmayla dikeyde ortalar.</summary>
    private void ScrollToActive(bool animated)
    {
        var player = _player;
        if (player == null || !player.IsNowPlayingOpen || !player.IsLyricsSynced || !player.HasLyrics) return;
        var index = player.ActiveLyricIndex;
        if (index < 0) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_player == null || !_player.IsNowPlayingOpen || !_player.IsLyricsSynced) return;
            var target = _player.ActiveLyricIndex;
            if (target < 0 || target >= LyricsItems.Items.Count) return;
            if (LyricsItems.ItemContainerGenerator.ContainerFromIndex(target) is not FrameworkElement container) return;

            LyricsItems.UpdateLayout();
            double posInViewport;
            try
            {
                // Öğenin görünüm alanındaki güncel konumu (üst/alt boşluklar ve kaydırma dahil)
                posInViewport = container.TransformToAncestor(LyricsScroll).Transform(new Point(0, 0)).Y;
            }
            catch { return; }

            var viewport = LyricsScroll.ViewportHeight;
            if (viewport <= 0) return;
            var offset = LyricsScroll.VerticalOffset + posInViewport + container.ActualHeight / 2.0 - viewport / 2.0;
            var max = Math.Max(0, LyricsScroll.ScrollableHeight);
            offset = Math.Clamp(offset, 0, max);

            if (!animated || Math.Abs(offset - LyricsScroll.VerticalOffset) < 1.5)
            {
                _scrollTimer.Stop();
                LyricsScroll.ScrollToVerticalOffset(offset);
                return;
            }

            _scrollFrom = LyricsScroll.VerticalOffset;
            _scrollTo = offset;
            _scrollStartMs = Environment.TickCount64;
            _scrollTimer.Start();
        }), DispatcherPriority.Loaded);
    }

    private void OnScrollTick(object? sender, EventArgs e)
    {
        var t = Math.Clamp((Environment.TickCount64 - _scrollStartMs) / ScrollDurationMs, 0, 1);
        // Yumuşak yavaşlayan (ease-out cubic) kayma
        var eased = 1.0 - Math.Pow(1.0 - t, 3);
        var offset = _scrollFrom + (_scrollTo - _scrollFrom) * eased;
        LyricsScroll.ScrollToVerticalOffset(offset);
        if (t >= 1)
        {
            _scrollTimer.Stop();
            LyricsScroll.ScrollToVerticalOffset(_scrollTo);
        }
    }
}
