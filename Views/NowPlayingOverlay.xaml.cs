using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SoundRay.Services;
using SoundRay.ViewModels;

namespace SoundRay.Views;

/// <summary>
/// Sinematik "Şimdi Çalıyor" katmanı. Eşzamanlı sözler bir kutunun içinde değil, bulanık arka planın
/// üzerinde doğrudan durur. Kaydırma ve satır geçişleri layout/timer ile değil, GPU üzerinde çalışan
/// WPF kompozisyon animasyonlarıyla (TranslateTransform + DoubleAnimation / ColorAnimation) yapılır;
/// böylece 60+ fps akıcı, Apple Music benzeri yumuşak bir his elde edilir.
/// </summary>
public partial class NowPlayingOverlay : UserControl
{
    private struct LineState
    {
        public int Kind;
        public double Opacity;
        public double Scale;
        public Color Color;
    }

    private static readonly Color ColActive = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color ColNear = Color.FromRgb(0xE6, 0xE0, 0xEE);
    private static readonly Color ColFar = Color.FromRgb(0xC4, 0xBC, 0xD6);

    private PlayerViewModel? _player;
    private readonly List<LineState> _states = new();
    private bool _refreshQueued;
    private bool _snapQueued = true;
    private bool _backdropAnimating;
    private bool _introShown;
    private bool _introAnimated;
    private int _retry;

    public NowPlayingOverlay()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => { Hook(DataContext as PlayerViewModel); ApplyMotion(); QueueRefresh(true); };
        Unloaded += (_, _) => { Hook(null); StopBackdrop(); };
        SizeChanged += (_, _) => QueueRefresh(true);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Hook(e.NewValue as PlayerViewModel);
        ApplyMotion();
        QueueRefresh(true);
    }

    private void Hook(PlayerViewModel? player)
    {
        if (ReferenceEquals(_player, player)) return;
        if (_player != null)
        {
            _player.PropertyChanged -= OnPlayerPropertyChanged;
            _player.Lyrics.CollectionChanged -= OnLyricsCollectionChanged;
        }
        _player = player;
        if (_player != null)
        {
            _player.PropertyChanged += OnPlayerPropertyChanged;
            _player.Lyrics.CollectionChanged += OnLyricsCollectionChanged;
        }
    }

    private void OnLyricsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh(true);

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.ActiveLyricIndex):
                QueueRefresh(false);
                break;
            case nameof(PlayerViewModel.IsNowPlayingOpen):
                ApplyMotion();
                if (_player?.IsNowPlayingOpen == true) QueueRefresh(true);
                break;
            case nameof(PlayerViewModel.HasLyrics):
            case nameof(PlayerViewModel.IsLyricsSynced):
                QueueRefresh(true);
                break;
            case nameof(PlayerViewModel.CurrentTrack):
                QueueRefresh(true);
                break;
        }
    }

    private void QueueRefresh(bool snap)
    {
        if (snap) _snapQueued = true;
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(new Action(DoRefresh), DispatcherPriority.Loaded);
    }

    private bool MotionEnabled()
    {
        try { return AppServices.Settings?.Settings.ReduceMotion != true; }
        catch { return true; }
    }

    private double LyricFontSize()
    {
        try
        {
            var size = AppServices.Settings?.Settings.LyricsSize ?? 1;
            return size switch { 0 => 22, 2 => 31, _ => 26 };
        }
        catch { return 26; }
    }

    private void DoRefresh()
    {
        _refreshQueued = false;
        var player = _player;
        if (player == null || !player.IsNowPlayingOpen || !player.IsLyricsSynced || !player.HasLyrics) { _retry = 0; UpdateIntroNote(false, false); return; }

        var viewport = LyricsViewport.ActualHeight;
        var count = player.Lyrics.Count;
        if (viewport <= 1 || count == 0)
        {
            // Görünüm henüz ölçülmediyse kısa bir gecikmeyle birkaç kez dene.
            if (_retry++ < 6)
            {
                _refreshQueued = true;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                timer.Tick += (_, _) => { timer.Stop(); DoRefresh(); };
                timer.Start();
            }
            return;
        }
        _retry = 0;

        var snap = _snapQueued;
        _snapQueued = false;
        var motion = MotionEnabled();
        var font = LyricFontSize();

        // Satır durumlarını takip et
        while (_states.Count < count) _states.Add(new LineState { Kind = -1, Opacity = -1, Scale = -1, Color = Colors.Transparent });
        if (_states.Count > count) _states.RemoveRange(count, _states.Count - count);

        var active = player.ActiveLyricIndex;
        var styleActive = active >= 0 && active < count ? active : -1;
        var centerIdx = styleActive >= 0 ? styleActive : 0;
        // İlk söz zamanı gelmeden (enstrüman girişi) hiçbir satır aktif değildir; ortada nota gösterilir.
        var isIntro = styleActive < 0;
        UpdateIntroNote(isIntro, motion);

        LyricsItems.UpdateLayout();

        // Satır yazı tipi boyutu ve stilleri
        TextBlock? activeBlock = null;
        for (var i = 0; i < count; i++)
        {
            if (LyricsItems.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement cp) continue;
            var tb = FindLineText(cp);
            if (tb == null) continue;
            if (Math.Abs(tb.FontSize - font) > 0.01) tb.FontSize = font;

            var kind = i == styleActive ? 2 : ((styleActive < 0 ? i == 0 : Math.Abs(i - styleActive) == 1) ? 1 : 0);
            var targetOpacity = kind == 2 ? 1.0 : kind == 1 ? 0.62 : 0.27;
            var targetScale = kind == 2 ? 1.0 : kind == 1 ? 0.93 : 0.86;
            var targetColor = kind == 2 ? ColActive : kind == 1 ? ColNear : ColFar;

            var st = _states[i];
            var changed = st.Kind != kind || st.Opacity < 0;
            if (!changed) continue;

            var scale = EnsureScale(tb);
            var brush = EnsureBrush(tb);
            if (snap || !motion || st.Kind < 0)
            {
                tb.BeginAnimation(OpacityProperty, null);
                tb.Opacity = targetOpacity;
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = targetScale;
                scale.ScaleY = targetScale;
                brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                brush.Color = targetColor;
            }
            else
            {
                var dur = TimeSpan.FromMilliseconds(kind == 2 ? 460 : 420);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                tb.BeginAnimation(OpacityProperty, new DoubleAnimation(tb.Opacity, targetOpacity, dur) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale.ScaleX, targetScale, dur) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale.ScaleY, targetScale, dur) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(brush.Color, targetColor, dur) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
            }
            st.Kind = kind; st.Opacity = targetOpacity; st.Scale = targetScale; st.Color = targetColor;
            _states[i] = st;
            if (kind == 2) activeBlock = tb;
        }

        // Aktif satırı görünümün dikey ortasına getirecek kaydırmayı hesapla; kaydırma kompozisyon
        // animasyonuyla (TranslateTransform.Y) yapılır, böylece layout/scroll tetiklenmez.
        LyricsItems.UpdateLayout();
        if (LyricsItems.ItemContainerGenerator.ContainerFromIndex(centerIdx) is not FrameworkElement container) return;
        double top;
        try { top = container.TransformToAncestor(LyricsItems).Transform(new Point(0, 0)).Y; }
        catch { return; }
        // Girişte ilk satır, ortadaki notanın hemen altında konumlanır.
        var target = viewport / 2.0 - (top + container.ActualHeight / 2.0) + (isIntro ? 48 : 0);
        _ = activeBlock;

        if (snap || !motion)
        {
            LyricsShift.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsShift.Y = target;
            return;
        }

        var current = double.IsNaN(LyricsShift.Y) ? target : LyricsShift.Y;
        if (Math.Abs(current - target) < 0.6)
        {
            LyricsShift.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsShift.Y = target;
            return;
        }
        var distance = Math.Abs(target - current);
        var duration = TimeSpan.FromMilliseconds(Math.Clamp(520 + distance * 0.32, 560, 920));
        var slide = new DoubleAnimation(current, target, duration)
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        LyricsShift.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>Enstrüman girişinde ortada nabız gibi atan nota işaretini gösterir/gizler.</summary>
    private void UpdateIntroNote(bool show, bool motion)
    {
        try
        {
            if (!show)
            {
                if (!_introShown) return;
                _introShown = false;
                _introAnimated = false;
                IntroNote.BeginAnimation(OpacityProperty, null);
                IntroNoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                IntroNoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                IntroNote.Opacity = 0;
                return;
            }
            _introShown = true;
            if (motion)
            {
                if (_introAnimated) return;
                _introAnimated = true;
                var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
                var scale = new DoubleAnimation(0.92, 1.08, TimeSpan.FromMilliseconds(900))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease
                };
                IntroNoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
                IntroNoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
                var fade = new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(900))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease
                };
                IntroNote.BeginAnimation(OpacityProperty, fade);
            }
            else
            {
                _introAnimated = false;
                IntroNote.BeginAnimation(OpacityProperty, null);
                IntroNoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                IntroNoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                IntroNote.Opacity = 0.95;
                IntroNoteScale.ScaleX = 1;
                IntroNoteScale.ScaleY = 1;
            }
        }
        catch { }
    }

    private static TextBlock? FindLineText(DependencyObject cp)
    {
        if (cp is TextBlock tb) return tb;
        var n = VisualTreeHelper.GetChildrenCount(cp);
        for (var i = 0; i < n; i++)
        {
            var found = FindLineText(VisualTreeHelper.GetChild(cp, i));
            if (found != null) return found;
        }
        return null;
    }

    private static ScaleTransform EnsureScale(TextBlock tb)
    {
        if (tb.RenderTransform is ScaleTransform sc && !sc.IsFrozen) return sc;
        sc = new ScaleTransform(1, 1);
        tb.RenderTransform = sc;
        return sc;
    }

    private static SolidColorBrush EnsureBrush(TextBlock tb)
    {
        if (tb.Foreground is SolidColorBrush existing && !existing.IsFrozen) return existing;
        var color = tb.Foreground is SolidColorBrush b ? b.Color : ColFar;
        var nb = new SolidColorBrush(color);
        tb.Foreground = nb;
        return nb;
    }

    // ---------------------------------------------------------------- arka plan hareketi
    private void ApplyMotion()
    {
        var open = _player?.IsNowPlayingOpen == true;
        bool animate;
        try
        {
            var s = AppServices.Settings?.Settings;
            animate = open && (s == null || (s.BackdropMotion && !s.ReduceMotion));
        }
        catch { animate = open; }

        if (animate)
        {
            if (_backdropAnimating) return;
            _backdropAnimating = true;
            var a = new DoubleAnimation(1.22, 1.34, TimeSpan.FromSeconds(26))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            BackdropScale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            BackdropScale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }
        else
        {
            StopBackdrop();
        }
    }

    private void StopBackdrop()
    {
        _backdropAnimating = false;
        try
        {
            BackdropScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BackdropScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BackdropScale.ScaleX = 1.28;
            BackdropScale.ScaleY = 1.28;
        }
        catch { }
    }
}
