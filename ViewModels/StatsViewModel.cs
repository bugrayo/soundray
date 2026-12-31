using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using SoundRay.Services;
using SoundRay.Services.Platforms;

namespace SoundRay.ViewModels;

public sealed class TopTrackVm
{
    public int Rank { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string CountText { get; init; } = string.Empty;
    public string TimeText { get; init; } = string.Empty;
}

public sealed class WeekBarVm
{
    public string DayLabel { get; init; } = string.Empty;
    public string ValueText { get; init; } = string.Empty;
    public double BarHeight { get; init; }
    public bool HasListening { get; init; }
}

public sealed class SourceShareVm
{
    public string Glyph { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string CountText { get; init; } = string.Empty;
    public string PercentText { get; init; } = string.Empty;
    public double Percent { get; init; }
    public SolidColorBrush Brush { get; init; } = Brushes.MediumPurple;
}

public class StatsViewModel : ObservableObject, IPageViewModel
{
    private readonly LibraryService _library;
    private readonly LocalMusicService _local;

    public ObservableCollection<TopTrackVm> TopTracks { get; } = new();
    public ObservableCollection<WeekBarVm> WeekBars { get; } = new();
    public ObservableCollection<SourceShareVm> SourceShares { get; } = new();

    public StatsViewModel(LibraryService library, LocalMusicService local)
    {
        _library = library;
        _local = local;
        Refresh();
    }

    public string TotalListenText { get; private set; } = "0 dk";
    public string TotalListenSub { get; private set; } = Loc.Tr("Henüz dinleme kaydı yok");
    public string TotalPlaysText { get; private set; } = "0";
    public string TotalPlaysSub { get; private set; } = Loc.Tr("başlatılan parça");
    public string FavoritesCountText { get; private set; } = "0";
    public string FavoritesSub { get; private set; } = Loc.Tr("favori parça");
    public string LibraryCountText { get; private set; } = "0";
    public string LibrarySub { get; private set; } = Loc.Tr("indirilen + yerel parça");
    public string WeekTotalText { get; private set; } = string.Empty;
    public bool HasTopTracks => TopTracks.Count > 0;
    public bool NoTopTracks => TopTracks.Count == 0;
    public bool HasShares => SourceShares.Count > 0;
    public bool NoShares => SourceShares.Count == 0;
    public bool HasAnyListening { get; private set; }

    public void OnActivated() => Refresh();

    public void Refresh()
    {
        var plays = _library.Plays;
        var totalSeconds = plays.Sum(p => p.Seconds);
        var totalPlays = plays.Count;

        TotalListenText = FormatDuration(totalSeconds);
        TotalListenSub = totalSeconds > 0 ? Loc.F("stats_tracks_played_fmt", totalPlays) : Loc.Tr("Henüz dinleme kaydı yok");
        TotalPlaysText = totalPlays.ToString("N0", CultureInfo.InvariantCulture);
        FavoritesCountText = _library.Favorites.Count.ToString();
        LibraryCountText = (_library.Downloads.Count + _local.ScannedTracks.Count(t => t.SourceId == "local")).ToString();

        // Son 7 gün
        var today = DateTime.Today;
        var dayShort = new[] { "Paz", "Pzt", "Sal", "Çar", "Per", "Cum", "Cmt" }.Select(Loc.Tr).ToArray();
        var days = new List<(DateTime Day, double Seconds)>();
        for (var i = 6; i >= 0; i--)
        {
            var day = today.AddDays(-i);
            var seconds = plays.Where(p => p.PlayedAt.LocalDateTime.Date == day).Sum(p => p.Seconds);
            days.Add((day, seconds));
        }
        var maxSeconds = Math.Max(60, days.Max(d => d.Seconds));
        WeekBars.Clear();
        foreach (var (day, seconds) in days)
        {
            var minutes = seconds / 60.0;
            var height = seconds > 0 ? Math.Max(10, 112 * (seconds / maxSeconds)) : 5;
            WeekBars.Add(new WeekBarVm
            {
                DayLabel = day == today ? Loc.Tr("Bugün") : dayShort[(int)day.DayOfWeek],
                ValueText = seconds >= 1 ? (minutes >= 1 ? Loc.F("stats_minutes_fmt", Math.Round(minutes)) : Loc.T("stats_less_minute")) : "",
                BarHeight = height,
                HasListening = seconds > 0
            });
        }
        var weekSeconds = days.Sum(d => d.Seconds);
        WeekTotalText = weekSeconds > 0 ? Loc.F("stats_week_total_fmt", FormatDuration(weekSeconds)) : Loc.Tr("Bu hafta henüz dinleme yok");
        HasAnyListening = weekSeconds > 0;
        OnPropertyChanged(nameof(HasAnyListening));

        // En çok dinlenenler
        TopTracks.Clear();
        var top = plays
            .GroupBy(p => string.IsNullOrEmpty(p.TrackId) ? p.Title + "|" + p.Artist : p.TrackId)
            .Select(g => new
            {
                Title = g.First().Title,
                Artist = g.First().Artist,
                Source = g.First().SourceId,
                Count = g.Count(),
                Seconds = g.Sum(x => x.Seconds)
            })
            .OrderByDescending(x => x.Seconds)
            .ThenByDescending(x => x.Count)
            .Take(8)
            .ToList();
        var rank = 1;
        foreach (var t in top)
        {
            TopTracks.Add(new TopTrackVm
            {
                Rank = rank++,
                Title = string.IsNullOrWhiteSpace(t.Title) ? Loc.Tr("Bilinmeyen parça") : t.Title,
                Artist = string.IsNullOrWhiteSpace(t.Artist) ? Loc.Tr("Bilinmeyen sanatçı") : t.Artist,
                CountText = Loc.F("stats_times_fmt", t.Count),
                TimeText = FormatDuration(t.Seconds)
            });
        }

        // Kaynak dağılımı
        SourceShares.Clear();
        var groups = plays.GroupBy(p => p.SourceId).Select(g => new { Id = g.Key, Count = g.Count(), Seconds = g.Sum(x => x.Seconds) })
            .OrderByDescending(g => g.Seconds).ToList();
        var allCount = groups.Sum(g => g.Count);
        foreach (var g in groups)
        {
            SourceShares.Add(new SourceShareVm
            {
                Glyph = SourceGlyph(g.Id),
                Name = Loc.Tr(PlayerViewModel.SourceNameOf(g.Id)),
                CountText = Loc.F("stats_plays_count_fmt", g.Count),
                Percent = allCount > 0 ? g.Count * 100.0 / allCount : 0,
                PercentText = allCount > 0 ? $"%{(int)Math.Round(g.Count * 100.0 / allCount)}" : "%0",
                Brush = ThemeService.BrushFromHex(PlayerViewModel.SourceColor(g.Id))
            });
        }

        OnPropertyChanged(nameof(TotalListenText));
        OnPropertyChanged(nameof(TotalListenSub));
        OnPropertyChanged(nameof(TotalPlaysText));
        OnPropertyChanged(nameof(TotalPlaysSub));
        OnPropertyChanged(nameof(FavoritesCountText));
        OnPropertyChanged(nameof(FavoritesSub));
        OnPropertyChanged(nameof(LibraryCountText));
        OnPropertyChanged(nameof(LibrarySub));
        OnPropertyChanged(nameof(WeekTotalText));
        OnPropertyChanged(nameof(HasTopTracks));
        OnPropertyChanged(nameof(NoTopTracks));
        OnPropertyChanged(nameof(HasShares));
        OnPropertyChanged(nameof(NoShares));
    }

    private static string SourceGlyph(string? id) => id switch
    {
        "spotify" => "\uE8B1",
        "apple" => "\uE8D6",
        "ytmusic" or "youtube" => "\uE768",
        "soundcloud" => "\uE753",
        "archive" => "\uE8F1",
        "radio" => "\uE93E",
        "local" => "\uE8B7",
        "download" => "\uE896",
        _ => "\uEC4F"
    };

    public static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (t.TotalSeconds < 60) return Loc.F("stats_seconds_fmt", Math.Round(t.TotalSeconds));
        if (t.TotalHours < 1) return Loc.F("stats_minutes_fmt", (int)t.TotalMinutes);
        return Loc.F("stats_hours_fmt", (int)t.TotalHours, t.Minutes);
    }
}
