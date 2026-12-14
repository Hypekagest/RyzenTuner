using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace RyzenTuner;

public partial class App : Application
{
    public static bool IsStartupLaunch { get; private set; }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        IsStartupLaunch = e.Args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI Exception", e.Exception);
        MessageBox.Show(
            $"Si è verificato un errore in RyzenTuner:\n\n{e.Exception.GetBaseException().Message}\n\nDettagli salvati in crash.log nella cartella dell'applicazione.",
            "RyzenTuner — Errore",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash("Fatal Exception", ex);
        }
    }

    private static void LogCrash(string title, Exception ex)
    {
        try
        {
            string logPath = Path.Combine(AppContext.BaseDirectory, "crash.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}\n{ex}\n\n");
        }
        catch
        {
            // Ignore logging failures
        }
    }
}
