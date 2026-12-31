using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SoundRay.Services;

namespace SoundRay.Converters;

public class PillRadiusConverter : IMultiValueConverter
{
    /// <summary>
    /// Genişlik/yüksekliğe göre kusursuz hap veya daire köşe yarıçapı üretir (min(w,h)/2).
    /// Sabit "999" gibi değerler WPF'de şekli elipse çevirdiği için bu dönüştürücü kullanılır.
    /// </summary>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        double w = 0, h = 0;
        if (values.Length > 0 && values[0] is double d1 && !double.IsNaN(d1)) w = d1;
        if (values.Length > 1 && values[1] is double d2 && !double.IsNaN(d2)) h = d2;
        if (w <= 0 || h <= 0) return new CornerRadius(0);
        return new CornerRadius(Math.Min(w, h) / 2.0);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool / sayı / metin / koleksiyon / nesne değerlerini Visibility'ye çevirir. Parametre "invert" ise tersler.</summary>
public class TruthyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool truthy = value switch
        {
            null => false,
            bool b => b,
            string s => !string.IsNullOrWhiteSpace(s),
            int i => i > 0,
            long l => l > 0,
            double d => d > 0.0001,
            ICollection c => c.Count > 0,
            IEnumerable e => e.GetEnumerator().MoveNext(),
            _ => true
        };
        if (parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase)) truthy = !truthy;
        return truthy ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public class HexBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hex = value as string;
        byte alpha = 255;
        if (parameter is string p && byte.TryParse(p, out var a)) alpha = a;
        return ThemeService.BrushFromHex(hex, alpha);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
