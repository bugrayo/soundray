using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoundRay.Services;

namespace SoundRay.Controls;

/// <summary>
/// Image kontrolüne artwork anahtarı (URL veya "file:yol") bağlar; kapak resmini önbellekli olarak yükler.
/// Kullanım: <c>controls:ImageLoader.Source="{Binding ArtworkKey}" controls:ImageLoader.DecodeWidth="128"</c>
/// </summary>
public static class ImageLoader
{
    private sealed class LoadState
    {
        public int Version;
    }

    private static readonly ConditionalWeakTable<Image, LoadState> LoadStates = new();

    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(string), typeof(ImageLoader), new PropertyMetadata(null, OnSourceChanged));

    public static string? GetSource(DependencyObject obj) => (string?)obj.GetValue(SourceProperty);
    public static void SetSource(DependencyObject obj, string? value) => obj.SetValue(SourceProperty, value);

    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.RegisterAttached(
        "DecodeWidth", typeof(int), typeof(ImageLoader), new PropertyMetadata(256, OnDecodeWidthChanged));

    public static int GetDecodeWidth(DependencyObject obj) => (int)obj.GetValue(DecodeWidthProperty);
    public static void SetDecodeWidth(DependencyObject obj, int value) => obj.SetValue(DecodeWidthProperty, value);

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Image image)
            _ = LoadImageAsync(image);
    }

    private static void OnDecodeWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Image image)
            _ = LoadImageAsync(image);
    }

    private static async Task LoadImageAsync(Image image)
    {
        var state = LoadStates.GetOrCreateValue(image);
        var version = unchecked(++state.Version);
        var key = GetSource(image);
        var width = GetDecodeWidth(image);

        if (string.IsNullOrWhiteSpace(key))
        {
            image.Source = null;
            return;
        }

        try
        {
            var bitmap = await AppServices.Artwork.GetAsync(key, width).ConfigureAwait(true);
            if (state.Version != version ||
                !string.Equals(GetSource(image), key, StringComparison.Ordinal) ||
                GetDecodeWidth(image) != width)
            {
                return;
            }

            image.Source = bitmap;
        }
        catch
        {
            // Yükleme hatası arayüz iş parçacığını düşürmemeli.
        }
    }
}

/// <summary>
/// Bir Border'ın köşe yarıçapını gerçek boyutuna göre (min(genişlik, yükseklik)/2) ayarlar.
/// Yuvarlak ikon butonları ve hap butonlar böylece her boyutta kusursuz daire/hap olur.
/// </summary>
public static class PillRadius
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PillRadius), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        fe.SizeChanged -= OnSizeChanged;
        if (e.NewValue is true)
        {
            fe.SizeChanged += OnSizeChanged;
            Apply(fe);
        }
        else if (fe is Border border)
        {
            border.ClearValue(Border.CornerRadiusProperty);
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe) Apply(fe);
    }

    private static void Apply(FrameworkElement fe)
    {
        if (fe is Border border && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            border.CornerRadius = new CornerRadius(Math.Min(fe.ActualWidth, fe.ActualHeight) / 2.0);
    }
}

/// <summary>Herhangi bir FrameworkElement'i (ör. Image) yuvarlatılmış köşelerle kırpar.</summary>
public static class RoundedClip
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(double), typeof(RoundedClip), new PropertyMetadata(0d, OnRadiusChanged));

    public static double GetRadius(DependencyObject obj) => (double)obj.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject obj, double value) => obj.SetValue(RadiusProperty, value);

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        fe.SizeChanged -= OnSizeChanged;
        if ((double)e.NewValue > 0)
        {
            fe.SizeChanged += OnSizeChanged;
            Apply(fe);
        }
        else
        {
            fe.Clip = null;
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe) Apply(fe);
    }

    private static void Apply(FrameworkElement fe)
    {
        var radius = GetRadius(fe);
        if (radius <= 0 || fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return;
        var r = Math.Min(radius, Math.Min(fe.ActualWidth, fe.ActualHeight) / 2.0);
        fe.Clip = new RectangleGeometry(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight), r, r);
    }
}
