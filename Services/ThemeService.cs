using System.Windows;
using System.Windows.Media;

namespace SoundRay.Services;

/// <summary>Material 3 koyu tema tonal paleti. Renkler M3 tonal prensiplerine göre seçilmiştir.</summary>
public sealed record AccentPalette(
    string Id,
    string Label,
    string Primary,
    string OnPrimary,
    string PrimaryContainer,
    string OnPrimaryContainer,
    string Secondary,
    string SecondaryContainer,
    string OnSecondaryContainer,
    string Tertiary,
    string TertiaryContainer,
    string OnTertiaryContainer);

/// <summary>Uygulamanın vurgu (accent) paletini çalışma zamanında değiştirir.</summary>
public class ThemeService
{
    private readonly SettingsService? _settings;

    public ThemeService(SettingsService? settings = null)
    {
        _settings = settings;
        Apply(settings?.Settings.Accent);
    }

    public static IReadOnlyList<AccentPalette> Palettes { get; } = new[]
    {
        new AccentPalette("mono", "Gece",
            "#F2F2F2", "#1A1A1A", "#3A3A3A", "#F5F5F5",
            "#C9C9C9", "#333333", "#EDEDED",
            "#D6D6D6", "#3F3F3F", "#FAFAFA"),
        new AccentPalette("violet", "Lavanta",
            "#D0BCFF", "#381E72", "#4F378B", "#EADDFF",
            "#CCC2DC", "#4A4458", "#E8DEF8",
            "#EFB8C8", "#633B48", "#FFD8E4"),
        new AccentPalette("teal", "Adaçayı",
            "#8CD5BD", "#00382B", "#00513F", "#BFECDC",
            "#AFCDC2", "#324C43", "#CBE9DE",
            "#98CFE2", "#0B4D5E", "#BEE9F9"),
        new AccentPalette("blue", "Okyanus",
            "#9CCAFF", "#003353", "#004A76", "#D1E4FF",
            "#B6C8E0", "#37485C", "#D2E4FD",
            "#DDBCDF", "#593D5B", "#F4DBF5"),
        new AccentPalette("rose", "Gül",
            "#EDB5E4", "#55144F", "#6E2E67", "#FAD9F3",
            "#D7C0D2", "#544151", "#F3DCEF",
            "#F1B9B5", "#673A39", "#FFDAD7"),
        new AccentPalette("amber", "Kehribar",
            "#EAC081", "#422D00", "#5F4100", "#F6DFC1",
            "#D6C4AD", "#524531", "#F2E0C8",
            "#B2CEAA", "#344D2F", "#D4E8CD"),
        new AccentPalette("crimson", "Kızıl",
            "#FFB3AC", "#690006", "#93000D", "#FFDAD6",
            "#E7BDB7", "#5B3F3D", "#FFDAD6",
            "#D8C38A", "#54441F", "#F4E0A8"),
        new AccentPalette("emerald", "Zümrüt",
            "#9BD5A2", "#00391A", "#14512B", "#B6F1BD",
            "#B4CCB6", "#374A3A", "#D0E8D2",
            "#A1CFDA", "#0A4A56", "#BDE9F4")
    };

    public AccentPalette Current { get; private set; } = Palettes[0];
    public event Action? Changed;

    public AccentPalette? Find(string? id)
        => Palettes.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public void Apply(string? id)
    {
        var p = Find(id) ?? Palettes[0];
        Current = p;
        if (_settings != null && !string.Equals(_settings.Settings.Accent, p.Id, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Settings.Accent = p.Id;
            _settings.Save();
        }
        var app = Application.Current;
        if (app == null) return;

        var primary = Parse(p.Primary);
        var tertiary = Parse(p.Tertiary);
        var res = app.Resources;

        // --- Material 3 rol token'ları ---
        res["PrimaryColor"] = primary;
        res["PrimaryBrush"] = Freeze(new SolidColorBrush(primary));
        res["OnPrimaryBrush"] = Freeze(new SolidColorBrush(Parse(p.OnPrimary)));
        res["PrimaryContainerBrush"] = Freeze(new SolidColorBrush(Parse(p.PrimaryContainer)));
        res["OnPrimaryContainerBrush"] = Freeze(new SolidColorBrush(Parse(p.OnPrimaryContainer)));
        res["PrimarySoftBrush"] = Freeze(new SolidColorBrush(primary) { Opacity = 0.14 });
        res["SecondaryBrush"] = Freeze(new SolidColorBrush(Parse(p.Secondary)));
        res["SecondaryContainerBrush"] = Freeze(new SolidColorBrush(Parse(p.SecondaryContainer)));
        res["OnSecondaryContainerBrush"] = Freeze(new SolidColorBrush(Parse(p.OnSecondaryContainer)));
        res["TertiaryBrush"] = Freeze(new SolidColorBrush(tertiary));
        res["TertiaryContainerBrush"] = Freeze(new SolidColorBrush(Parse(p.TertiaryContainer)));
        res["OnTertiaryContainerBrush"] = Freeze(new SolidColorBrush(Parse(p.OnTertiaryContainer)));

        // --- Geriye dönük uyumluluk (eski anahtarlar artık düz M3 renklerine işaret eder) ---
        res["AccentColor"] = primary;
        res["AccentColor2"] = tertiary;
        res["AccentSolidBrush"] = res["PrimaryBrush"];
        res["AccentSolid2Brush"] = Freeze(new SolidColorBrush(tertiary));
        res["AccentSoftBrush"] = Freeze(new SolidColorBrush(primary) { Opacity = 0.14 });
        res["AccentSoft2Brush"] = Freeze(new SolidColorBrush(tertiary) { Opacity = 0.12 });
        res["AccentBorderBrush"] = Freeze(new SolidColorBrush(primary) { Opacity = 0.5 });
        res["AccentGlowBrush"] = Freeze(new SolidColorBrush(primary) { Opacity = 0.2 });
        res["AccentBrush"] = res["PrimaryBrush"];
        res["AccentHorizontalBrush"] = res["PrimaryBrush"];

        Changed?.Invoke();
    }

    public static Color Parse(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex)!; }
        catch { return Color.FromRgb(0xD0, 0xBC, 0xFF); }
    }

    public static SolidColorBrush BrushFromHex(string? hex, byte alpha = 255)
    {
        var c = Parse(string.IsNullOrWhiteSpace(hex) ? "#D0BCFF" : hex!);
        if (alpha < 255) c.A = alpha;
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
