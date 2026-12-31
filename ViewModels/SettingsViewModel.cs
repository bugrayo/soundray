using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SoundRay.Services;

namespace SoundRay.ViewModels;

public class AccentOption : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public SolidColorBrush Preview { get; init; } = Brushes.MediumPurple;
    public SolidColorBrush Container { get; init; } = Brushes.DimGray;

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public class LanguageOption : ObservableObject
{
    public string Id { get; init; } = "auto";
    public string Label { get; init; } = string.Empty;

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly SettingsService _settings;
    private readonly ThemeService _theme;
    private readonly NotificationService _notify;

    private static readonly string[] TabIds = ["general", "services", "downloads", "about"];
    private string _tab = "general";

    public ObservableCollection<AccentOption> Accents { get; } = new();
    public ObservableCollection<LanguageOption> Languages { get; } = new();
    public ServicesViewModel Services { get; }

    public string AppVersion => "0.1 Beta";
    public string VersionLabel => Loc.F("version_fmt", AppVersion);
    public string Copyright => "© 2026 bugrayo · Apache-2.0";
    public string ComponentsNote => Loc.T("about_components");
    public string DataDir => AppPaths.DataDir;

    public SettingsViewModel(SettingsService settings, ThemeService theme, NotificationService notify, ServicesViewModel services)
    {
        _settings = settings;
        _theme = theme;
        _notify = notify;
        Services = services;

        foreach (var p in ThemeService.Palettes)
        {
            Accents.Add(new AccentOption
            {
                Id = p.Id,
                Label = p.Label,
                Preview = ThemeService.BrushFromHex(p.Primary),
                Container = ThemeService.BrushFromHex(p.PrimaryContainer),
                IsSelected = string.Equals(p.Id, theme.Current.Id, StringComparison.OrdinalIgnoreCase)
            });
        }

        BuildLanguages();
        Loc.LanguageChanged += () =>
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) { BuildLanguages(); RaiseLanguageProps(); }
            else d.BeginInvoke(() => { BuildLanguages(); RaiseLanguageProps(); });
        };

        SelectTabCommand = new RelayCommand<string>(id => { if (!string.IsNullOrWhiteSpace(id)) Tab = id!; });
        SelectAccentCommand = new RelayCommand<AccentOption>(SelectAccent);
        SelectLanguageCommand = new RelayCommand<LanguageOption>(SelectLanguage);
        BrowseDownloadFolderCommand = new RelayCommand(BrowseDownloadFolder);
        BrowseFfmpegCommand = new RelayCommand(BrowseFfmpeg);
        OpenDownloadFolderCommand = new RelayCommand(OpenDownloadFolder);
        OpenDataFolderCommand = new RelayCommand(() => DownloadManager.OpenInExplorer(AppPaths.DataDir));

        RefreshFfmpeg();
    }

    // ---------------------------------------------------------------- sekmeler
    public string Tab
    {
        get => _tab;
        set
        {
            var v = (value ?? string.Empty).ToLowerInvariant();
            if (!TabIds.Contains(v)) v = "general";
            if (!Set(ref _tab, v)) return;
            OnPropertyChanged(nameof(IsGeneralTab));
            OnPropertyChanged(nameof(IsServicesTab));
            OnPropertyChanged(nameof(IsDownloadsTab));
            OnPropertyChanged(nameof(IsAboutTab));
        }
    }

    public bool IsGeneralTab => _tab == "general";
    public bool IsServicesTab => _tab == "services";
    public bool IsDownloadsTab => _tab == "downloads";
    public bool IsAboutTab => _tab == "about";

    public ICommand SelectTabCommand { get; }
    public ICommand SelectAccentCommand { get; }
    public ICommand SelectLanguageCommand { get; }

    private void BuildLanguages()
    {
        var current = Loc.Resolve(_settings.Settings.Language);
        Languages.Clear();
        Languages.Add(new LanguageOption { Id = "auto", Label = Loc.T("lang_auto"), IsSelected = string.Equals(_settings.Settings.Language, "auto", StringComparison.OrdinalIgnoreCase) });
        Languages.Add(new LanguageOption { Id = "tr", Label = "Türkçe", IsSelected = current == "tr" && !string.Equals(_settings.Settings.Language, "auto", StringComparison.OrdinalIgnoreCase) });
        Languages.Add(new LanguageOption { Id = "en", Label = "English", IsSelected = current == "en" && !string.Equals(_settings.Settings.Language, "auto", StringComparison.OrdinalIgnoreCase) });
        Languages.Add(new LanguageOption { Id = "de", Label = "Deutsch", IsSelected = current == "de" && !string.Equals(_settings.Settings.Language, "auto", StringComparison.OrdinalIgnoreCase) });
        Languages.Add(new LanguageOption { Id = "fr", Label = "Français", IsSelected = current == "fr" && !string.Equals(_settings.Settings.Language, "auto", StringComparison.OrdinalIgnoreCase) });
        Languages.Add(new LanguageOption { Id = "es", Label = "Español", IsSelected = current == "es" && !string.Equals(_settings.Settings.Language, "auto", StringComparison.OrdinalIgnoreCase) });
    }

    private void SelectLanguage(LanguageOption? option)
    {
        if (option == null) return;
        _settings.Settings.Language = option.Id;
        _settings.Save();
        Loc.SetLanguage(option.Id);
        BuildLanguages();
        RaiseLanguageProps();
    }

    private void RaiseLanguageProps()
    {
        OnPropertyChanged(nameof(VersionLabel));
        OnPropertyChanged(nameof(ComponentsNote));
        OnPropertyChanged(nameof(Languages));
    }
    public ICommand BrowseDownloadFolderCommand { get; }
    public ICommand BrowseFfmpegCommand { get; }
    public ICommand OpenDownloadFolderCommand { get; }
    public ICommand OpenDataFolderCommand { get; }

    // ---------------------------------------------------------------- indirme / oynatma
    public string DownloadFolder
    {
        get => string.IsNullOrWhiteSpace(_settings.Settings.DownloadFolder) ? AppPaths.DefaultDownloadDir : _settings.Settings.DownloadFolder;
        set
        {
            if (string.Equals(_settings.Settings.DownloadFolder, value, StringComparison.Ordinal)) return;
            _settings.Settings.DownloadFolder = value ?? string.Empty;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public bool ConvertToMp3
    {
        get => _settings.Settings.ConvertYouTubeToMp3;
        set
        {
            if (_settings.Settings.ConvertYouTubeToMp3 == value) return;
            _settings.Settings.ConvertYouTubeToMp3 = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public bool OfflineMode
    {
        get => _settings.Settings.OfflineMode;
        set
        {
            if (_settings.Settings.OfflineMode == value) return;
            _settings.Settings.OfflineMode = value;
            _settings.Save();
            OnPropertyChanged();
            _notify.Info(value ? "Çevrimdışı mod açık" : "Çevrimdışı mod kapalı",
                value ? "Yalnızca indirilmiş parçalar çalınır." : "Çevrimiçi kaynaklar yeniden kullanılabilir.");
        }
    }

    public string OfflineHint => "Açıkken yalnızca indirilmiş parçalar çalar.";

    public string FfmpegPath
    {
        get => _settings.Settings.FfmpegPath;
        set
        {
            var v = value ?? string.Empty;
            if (string.Equals(_settings.Settings.FfmpegPath, v, StringComparison.Ordinal)) return;
            _settings.Settings.FfmpegPath = v;
            _settings.Save();
            OnPropertyChanged();
            RefreshFfmpeg();
        }
    }

    private string _ffmpegStatus = string.Empty;
    public string FfmpegStatus { get => _ffmpegStatus; private set => Set(ref _ffmpegStatus, value); }

    private bool _isFfmpegFound;
    public bool IsFfmpegFound { get => _isFfmpegFound; private set => Set(ref _isFfmpegFound, value); }

    public string ConvertHint => "İndirilen YouTube parçaları FFmpeg varsa MP3'e dönüştürülür.";

    public void OnActivated()
    {
        OnPropertyChanged(nameof(DownloadFolder));
        OnPropertyChanged(nameof(ConvertToMp3));
        OnPropertyChanged(nameof(OfflineMode));
        OnPropertyChanged(nameof(FfmpegPath));
        RefreshFfmpeg();
        Services.RefreshAll();
    }

    private void RefreshFfmpeg()
    {
        var explicitPath = _settings.Settings.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            IsFfmpegFound = true;
            FfmpegStatus = $"ffmpeg bulundu: {explicitPath}";
            return;
        }
        if (!string.IsNullOrWhiteSpace(explicitPath) && !File.Exists(explicitPath))
        {
            var fallback = FfmpegLocator.Find(null);
            if (fallback != null)
            {
                IsFfmpegFound = true;
                FfmpegStatus = $"Girilen yol bulunamadı. Otomatik bulunan: {fallback}";
            }
            else
            {
                IsFfmpegFound = false;
                FfmpegStatus = "Girilen konumda ffmpeg.exe bulunamadı.";
            }
            return;
        }
        var found = FfmpegLocator.Find(null);
        if (found != null)
        {
            IsFfmpegFound = true;
            FfmpegStatus = $"Otomatik bulundu: {found}";
        }
        else
        {
            IsFfmpegFound = false;
            FfmpegStatus = "ffmpeg bulunamadı.";
        }
    }

    private void SelectAccent(AccentOption? option)
    {
        if (option == null) return;
        foreach (var a in Accents) a.IsSelected = ReferenceEquals(a, option);
        _settings.Settings.Accent = option.Id;
        _settings.Save();
        _theme.Apply(option.Id);
    }

    private void BrowseDownloadFolder()
    {
        var dialog = new OpenFolderDialog { Title = "İndirme klasörünü seç", Multiselect = false };
        try { dialog.InitialDirectory = Directory.Exists(DownloadFolder) ? DownloadFolder : AppPaths.DefaultDownloadDir; } catch { }
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            DownloadFolder = dialog.FolderName;
    }

    private void BrowseFfmpeg()
    {
        var dialog = new OpenFileDialog
        {
            Title = "ffmpeg.exe dosyasını seç",
            Filter = "ffmpeg (ffmpeg.exe)|ffmpeg.exe|Çalıştırılabilir dosyalar (*.exe)|*.exe|Tüm dosyalar (*.*)|*.*",
            CheckFileExists = true
        };
        try
        {
            var current = FfmpegLocator.Find(string.IsNullOrWhiteSpace(FfmpegPath) ? null : FfmpegPath);
            if (!string.IsNullOrEmpty(current)) dialog.InitialDirectory = Path.GetDirectoryName(current);
        }
        catch { }
        if (dialog.ShowDialog() == true) FfmpegPath = dialog.FileName;
    }

    private void OpenDownloadFolder()
    {
        try
        {
            Directory.CreateDirectory(DownloadFolder);
            DownloadManager.OpenInExplorer(DownloadFolder);
        }
        catch (Exception ex)
        {
            _notify.Error("Klasör açılamadı", ex.Message);
        }
    }
}
