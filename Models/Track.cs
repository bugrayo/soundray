using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using SoundRay.Services;

namespace SoundRay.Models;

/// <summary>
/// Uygulamadaki tüm müzik kaynaklarının ortak parça modeli.
/// </summary>
public class Track : INotifyPropertyChanged
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public string? LocalArtworkPath { get; set; }
    public TimeSpan Duration { get; set; }
    public string SourceId { get; set; } = "local";
    public string? SourceUrl { get; set; }
    public string? StreamUrl { get; set; }
    public string? LocalFilePath { get; set; }
    /// <summary>Servise özel ek bilgi (ör. arşiv kimliği|dosya adı, spotify uri).</summary>
    public string? Extra { get; set; }
    public bool IsLive { get; set; }
    public bool IsPreview { get; set; }
    public bool Downloadable { get; set; }
    public string? DownloadExtension { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string ArtworkKey => !string.IsNullOrWhiteSpace(LocalArtworkPath)
        ? "file:" + LocalArtworkPath
        : (ArtworkUrl ?? string.Empty);

    [JsonIgnore]
    public string DurationText => IsLive
        ? Loc.Tr("CANLI")
        : Duration.TotalSeconds >= 1
            ? (Duration.TotalHours >= 1 ? Duration.ToString(@"h\:mm\:ss") : Duration.ToString(@"m\:ss"))
            : "—";

    [JsonIgnore]
    public string DisplayArtist => string.IsNullOrWhiteSpace(Artist) ? Loc.Tr("Bilinmeyen sanatçı") : Artist;

    [JsonIgnore]
    public string Subtitle => string.IsNullOrWhiteSpace(Album) || Album == DisplayArtist
        ? DisplayArtist
        : $"{DisplayArtist} · {Album}";

    [JsonIgnore]
    public string SourceName => Loc.Tr(SourceId switch
    {
        "spotify" => "Spotify",
        "apple" => "Apple Music",
        "ytmusic" or "youtube" => "YouTube Music",
        "soundcloud" => "SoundCloud",
        "archive" => "Internet Archive",
        "radio" => "Radyo",
        "local" => "Yerel",
        "download" => "İndirildi",
        _ => SourceId
    });

    [JsonIgnore]
    public string SourceGlyph => SourceId switch
    {
        "spotify" => "\uE8B1",      // dalga benzeri
        "apple" => "\uE8D6",        // nota
        "ytmusic" or "youtube" => "\uE768",      // oynat
        "soundcloud" => "\uE753",   // bulut
        "archive" => "\uE8F1",      // kitaplık
        "radio" => "\uE93E",        // anten
        "local" => "\uE8B7",        // klasör
        "download" => "\uE896",     // indir
        _ => "\uEC4F"
    };

    private bool _isFavorite;
    [JsonIgnore]
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value) return;
            _isFavorite = value;
            OnPropertyChanged();
        }
    }

    private bool _isCurrent;
    /// <summary>Şu an çalan parça mı? (liste vurgusu için)</summary>
    [JsonIgnore]
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            OnPropertyChanged();
        }
    }

    private bool _isDownloaded;
    /// <summary>Bu parça indirildi mi? (indirme klasöründe çalınabilir dosyası var)</summary>
    [JsonIgnore]
    public bool IsDownloaded
    {
        get => _isDownloaded;
        set
        {
            if (_isDownloaded == value) return;
            _isDownloaded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowDownloadButton));
            OnPropertyChanged(nameof(ShowDownloadedBadge));
            OnPropertyChanged(nameof(CanDeleteDownload));
            OnPropertyChanged(nameof(AvailabilityText));
        }
    }

    private bool _isDownloading;
    /// <summary>Bu parça şu anda indirme kuyruğunda mı?</summary>
    [JsonIgnore]
    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (_isDownloading == value) return;
            _isDownloading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowDownloadButton));
            OnPropertyChanged(nameof(AvailabilityText));
        }
    }

    private double _downloadProgress;
    [JsonIgnore]
    public double DownloadProgress
    {
        get => _downloadProgress;
        set
        {
            var v = Math.Clamp(value, 0, 100);
            if (Math.Abs(_downloadProgress - v) < 0.01) return;
            _downloadProgress = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadProgressText));
            OnPropertyChanged(nameof(AvailabilityText));
        }
    }

    /// <summary>Parçanın çalınabilirlik / indirme durumunun kısa açıklaması (bilgi kartı için).</summary>
    [JsonIgnore]
    public string AvailabilityText
    {
        get
        {
            if (SourceId == "local") return Loc.Tr("Bilgisayarındaki dosya");
            if (SourceId == "download") return Loc.Tr("İndirildi · çevrimdışı oynatılabilir");
            if (IsDownloaded) return Loc.Tr("İndirildi · çevrimdışı oynatılabilir");
            if (IsDownloading) return Loc.F("avail_downloading", DownloadProgress);
            if (SourceId == "radio" || IsLive) return Loc.Tr("Canlı yayın · indirilemez");
            return CanBeDownloaded ? Loc.Tr("İndirilebilir · en yüksek kalite") : Loc.Tr("Akış olarak çalar");
        }
    }

    [JsonIgnore]
    public string SourceDetail => Loc.Tr(SourceId switch
    {
        "ytmusic" or "youtube" => "YouTube Music · yüksek kaliteli ses akışı",
        "spotify" => "Spotify · eşleşen akışla uygulamada çalar",
        "apple" => "Apple Music · eşleşen akışla uygulamada çalar",
        "soundcloud" => "SoundCloud · yüksek kaliteli ses akışı",
        "archive" => "Internet Archive · açık arşiv kaydı",
        "radio" => "İnternet radyosu · canlı yayın",
        "local" => "Yerel dosya",
        "download" => "İndirilen dosya",
        _ => SourceName
    });

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public Track Clone()
    {
        var copy = (Track)MemberwiseClone();
        copy._isFavorite = false;
        copy._isCurrent = false;
        copy._isDownloaded = false;
        copy._isDownloading = false;
        copy._downloadProgress = 0;
        copy.PropertyChanged = null;
        return copy;
    }

    /// <summary>Bu parça SoundRay içinden indirilebilir mi? (Canlı yayın, yerel dosya ve indirilmiş dosyalar hariç her çevrimiçi parça indirilebilir; gerekirse indirilebilir bir kaynakla eşleştirilir.)</summary>
    [JsonIgnore]
    public bool CanBeDownloaded => !IsLive && SourceId is not ("local" or "download" or "radio");

    /// <summary>Satırdaki indirme düğmesi gösterilsin mi? (zaten indirilmişse rozet, indiriliyorsa ilerleme görünür)</summary>
    [JsonIgnore]
    public bool ShowDownloadButton => CanBeDownloaded && !IsDownloaded && !IsDownloading;

    /// <summary>Satırda "İndirildi" rozeti gösterilsin mi? (indirilmiş akış parçaları için)</summary>
    [JsonIgnore]
    public bool ShowDownloadedBadge => IsDownloaded && SourceId != "local";

    /// <summary>Bu kaydın indirilmiş dosyası silinebilir mi?</summary>
    [JsonIgnore]
    public bool CanDeleteDownload => SourceId == "download" ? !string.IsNullOrWhiteSpace(LocalFilePath) : IsDownloaded;

    /// <summary>Bilgi kartında "Kaynağında aç" eylemi gösterilsin mi?</summary>
    [JsonIgnore]
    public bool HasSourceLink => SourceId is not ("local" or "download")
        && (!string.IsNullOrWhiteSpace(SourceUrl) || SourceId is "spotify" or "apple" or "ytmusic" or "youtube" or "soundcloud" or "archive" or "radio");

    /// <summary>İndirme ilerlemesi metni (satır içi gösterge).</summary>
    [JsonIgnore]
    public string DownloadProgressText => $"%{DownloadProgress:0}";

    [JsonIgnore]
    public string SearchKey => $"{Title} {Artist} {Album}".ToLowerInvariant();
}
