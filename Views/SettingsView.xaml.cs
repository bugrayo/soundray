using System.Windows;
using System.Windows.Controls;
using SoundRay.Services;
using SoundRay.ViewModels;

namespace SoundRay.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private void OnCopyRedirect(object sender, RoutedEventArgs e)
    {
        try
        {
            var uri = (sender as FrameworkElement)?.DataContext is ServiceCardVm card
                ? card.SpotifyRedirectUri
                : null;
            if (string.IsNullOrEmpty(uri)) return;
            Clipboard.SetText(uri);
            if (AppServices.IsInitialized)
                AppServices.Notifications.Info("Kopyalandı", "Yönlendirme adresi panoya kopyalandı.");
        }
        catch { }
    }
}
