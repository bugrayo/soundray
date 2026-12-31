using System.Text.Json.Serialization;

namespace SoundRay.Models;

/// <summary>
/// Tüm platformlar (Spotify, YouTube Music, Apple Music ve yerel) için ortak çalma listesi / albüm modeli.
/// </summary>
public class PlaylistInfo
{
    public string Id { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public int TrackCount { get; set; }
    public string? SourceUrl { get; set; }
    public string? Extra { get; set; }
    public bool IsEditable { get; set; }
    public bool IsChart { get; set; }
    public string Category { get; set; } = string.Empty;

    [JsonIgnore]
    public string Subtitle
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(Owner)) parts.Add(Owner.Trim());
            if (TrackCount > 0) parts.Add($"{TrackCount} parça");
            return string.Join(" · ", parts);
        }
    }
}

public class PlaylistSection
{
    public string Title { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public List<PlaylistInfo> Items { get; set; } = new();
}

/// <summary>Albüm kartı / detayı için ortak model.</summary>
public class AlbumInfo
{
    public string Id { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public string Year { get; set; } = string.Empty;
    public int TrackCount { get; set; }
    public string? SourceUrl { get; set; }
    public string? Extra { get; set; }
    public string Key => $"{SourceId}:{Id}";
    public string Subtitle => string.IsNullOrWhiteSpace(Year) ? Artist : $"{Artist} · {Year}";
}

/// <summary>Sanatçı kartı / detayı için ortak model.</summary>
public class ArtistInfo
{
    public string Id { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public string? Subtitle { get; set; }
    public string? SourceUrl { get; set; }
    public string? Extra { get; set; }
    public string Key => $"{SourceId}:{Id}";
}
