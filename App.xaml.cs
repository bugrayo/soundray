using System.Windows;
using System.Windows.Threading;
using SoundRay.Services;

namespace SoundRay;

public partial class App : Application
{
    private static readonly object LogSync = new();

    /// <summary>Başlangıç ve hata tanılama günlüğü (%LocalAppData%\SoundRay\startup.log).</summary>
    public static void Log(string message)
    {
        try
        {
            AppPaths.EnsureCreated();
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}";
            lock (LogSync) File.AppendAllText(Path.Combine(AppPaths.DataDir, "startup.log"), line);
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log("OnStartup begin");

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log("AppDomain unhandled: " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log("Unobserved task: " + args.Exception);
            args.SetObserved();
        };

        try
        {
            Log("Initialize services…");
            AppServices.Initialize();
            Services.Loc.Initialize(AppServices.Settings.Settings.Language);
            Log("Services ready");

            var window = new MainWindow { DataContext = AppServices.Main };
            Log("MainWindow constructed");
            MainWindow = window;
            window.Show();
            Log("MainWindow shown");
        }
        catch (Exception ex)
        {
            Log("Startup failure: " + ex);
            MessageBox.Show("SoundRay başlatılamadı:\n\n" + ex.Message, "SoundRay", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Log("Dispatcher unhandled: " + e.Exception);
        try
        {
            AppServices.Notifications?.Error("Beklenmeyen bir hata oluştu", e.Exception.Message);
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            AppServices.Settings?.SaveNow();
            AppServices.Library?.SaveNow();
            AppServices.Audio?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
