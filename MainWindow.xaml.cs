using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SoundRay.Services;
using SoundRay.ViewModels;
using SoundRay.Views;

namespace SoundRay;

public partial class MainWindow : Window
{
    private MainViewModel? _main;
    private bool _firstPage = true;
    private readonly Dictionary<object, FrameworkElement> _views = new();
    private IntPtr _hwnd;
    private bool _dwmRoundSupported;

    public MainWindow()
    {
        InitializeComponent();

        // Yüksek DPI'lı küçük ekranlarda (ör. 1800x1200 @ %150) pencere çalışma alanını aşmasın.
        var wa = SystemParameters.WorkArea;
        if (wa.Width > 0 && Width > wa.Width) Width = wa.Width;
        if (wa.Height > 0 && Height > wa.Height) Height = wa.Height;

        StateChanged += (_, _) => { UpdateMaxGlyph(); UpdateFallbackRegion(); };
        SizeChanged += (_, _) => UpdateFallbackRegion();
        DataContextChanged += OnDataContextChanged;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += (_, _) => Hook(null);
    }

    // ---------------------------------------------------------------- yuvarlatılmış pencere köşeleri
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int CornerRadius = 14;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);

    private void ApplyWindowCorners(IntPtr hwnd)
    {
        try
        {
            var pref = DwmwcpRound;
            _dwmRoundSupported = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int)) == 0;
        }
        catch { _dwmRoundSupported = false; }
        // Windows 11 öncesinde DWM köşe tercihini desteklemez; bölge (region) ile yuvarlatılır.
        UpdateFallbackRegion();
    }

    private void UpdateFallbackRegion()
    {
        if (_hwnd == IntPtr.Zero || _dwmRoundSupported) return;
        if (WindowState == WindowState.Maximized)
        {
            SetWindowRgn(_hwnd, IntPtr.Zero, true);
            return;
        }
        var source = PresentationSource.FromVisual(this) as HwndSource;
        var scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        var w = (int)Math.Round(ActualWidth * scale);
        var h = (int)Math.Round(ActualHeight * scale);
        if (w <= 0 || h <= 0) return;
        var r = (int)Math.Round(CornerRadius * scale);
        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r, r);
        SetWindowRgn(_hwnd, rgn, true);
    }

    // ---------------------------------------------------------------- ekranı kapla sınırları
    // WindowStyle=None + WindowChrome penceresi ekranı kaplandığında varsayılan olarak tüm
    // monitörü (görev çubuğu dahil) kaplar; WM_GETMINMAXINFO ile çalışma alanına sınırlıyoruz.
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        ApplyWindowCorners(_hwnd);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                    var work = info.Work;
                    mmi.MaxPosition.X = work.Left - info.Monitor.Left;
                    mmi.MaxPosition.Y = work.Top - info.Monitor.Top;
                    mmi.MaxSize.X = work.Right - work.Left;
                    mmi.MaxSize.Y = work.Bottom - work.Top;
                    mmi.MaxTrackSize.X = Math.Max(mmi.MaxSize.X, mmi.MinTrackSize.X);
                    mmi.MaxTrackSize.Y = Math.Max(mmi.MaxSize.Y, mmi.MinTrackSize.Y);
                    Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
        }
        return IntPtr.Zero;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Hook(e.NewValue as MainViewModel);
        ShowPage(_main?.CurrentPage);
    }

    /// <summary>Sayfa görünümleri ilk ziyarette oluşturulur ve önbellekte tutulur; gezinme anında olur.</summary>
    private void ShowPage(object? page)
    {
        if (page == null) return;
        if (!_views.TryGetValue(page, out var view))
        {
            view = page switch
            {
                HomeViewModel => new HomeView(),
                SearchViewModel => new SearchView(),
                LibraryViewModel => new LibraryView(),
                PlaylistsViewModel => new PlaylistsView(),
                AlbumsViewModel => new AlbumsView(),
                SettingsViewModel => new SettingsView(),
                StatsViewModel => new StatsView(),
                _ => null
            };
            if (view != null)
            {
                view.DataContext = page;
                _views[page] = view;
            }
        }
        PageHost.Content = view ?? page;
        AnimatePage();
    }

    private void Hook(MainViewModel? main)
    {
        if (ReferenceEquals(_main, main)) return;
        if (_main != null) _main.PropertyChanged -= OnMainPropertyChanged;
        _main = main;
        if (_main != null) _main.PropertyChanged += OnMainPropertyChanged;
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage)) ShowPage(_main?.CurrentPage);
    }

    private void AnimatePage()
    {
        if (AppServices.Settings?.Settings.ReduceMotion == true)
        {
            PageHost.BeginAnimation(OpacityProperty, null);
            PageShift.BeginAnimation(TranslateTransform.YProperty, null);
            PageHost.Opacity = 1;
            PageShift.Y = 0;
            _firstPage = false;
            return;
        }
        var duration = _firstPage ? TimeSpan.FromMilliseconds(420) : TimeSpan.FromMilliseconds(240);
        _firstPage = false;

        var fade = new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        PageHost.BeginAnimation(OpacityProperty, fade);

        var slide = new DoubleAnimation(10, 0, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        PageShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
    }

    // ---------------------------------------------------------------- pencere düğmeleri
    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaxGlyph()
    {
        if (MaxGlyph != null)
            MaxGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    // ---------------------------------------------------------------- klavye kısayolları
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!AppServices.IsInitialized) return;
        var player = AppServices.Player;

        switch (e.Key)
        {
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true;
                FocusSearch();
                return;

            case Key.Escape when player.IsNowPlayingOpen:
                player.IsNowPlayingOpen = false;
                e.Handled = true;
                return;

            case Key.Space when !player.IsNowPlayingOpen:
                if (Keyboard.FocusedElement is TextBoxBase or ButtonBase or ListBoxItem or ComboBox or ComboBoxItem or PasswordBox) return;
                if (player.HasTrack)
                {
                    player.PlayPauseCommand.Execute(null);
                    e.Handled = true;
                }
                return;

            case Key.MediaPlayPause:
                player.PlayPauseCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.MediaNextTrack:
                if (player.HasTrack) player.NextCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.MediaPreviousTrack:
                if (player.HasTrack) player.PreviousCommand.Execute(null);
                e.Handled = true;
                return;
        }
    }

    /// <summary>Ctrl+F: Ara sayfasına geçip arama kutusuna odaklanır.</summary>
    private void FocusSearch()
    {
        if (_main == null) return;
        _main.NavigateCommand.Execute("search");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            FindChild<SearchView>(PageHost)?.FocusSearchInput();
        }), DispatcherPriority.ApplicationIdle);
    }

    private static T? FindChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var nested = FindChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }
}
