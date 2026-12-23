using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RyzenTuner.Services;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RyzenTuner;

public partial class App : Application
{
    public static bool IsStartupLaunch { get; private set; }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnSessionEnding;
    }

    private static void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        // Clean Windows shutdown / logoff / restart -> mark Black-Box clean so next boot doesn't false-alarm!
        try { new BlackBoxForensicsService().MarkCleanExit(); } catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Prevent legacy WPF Direct3D 9 (d3d9.dll / wpfgfx) surface-loss solid-gray/blank window
        // on AMD Radeon DXNavi & multi-monitor setups during ADLX live tuning and 3D gaming!
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        IsStartupLaunch = e.Args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI Exception", e.Exception);
        try { new BlackBoxForensicsService().MarkCleanExit(); } catch { }
        MessageBox.Show(
            $"Si è verificato un errore in RyzenTuner:\n\n{e.Exception.GetBaseException().Message}\n\nIl Watchdog ha salvato il report anonimo e lo invierà automaticamente al prossimo riavvio per il fix.",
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
        try { new BlackBoxForensicsService().MarkCleanExit(); } catch { }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("Background Task Exception", e.Exception);
        e.SetObserved();
    }

    private static void LogCrash(string title, Exception ex)
    {
        DiagnosticWatchdogService.RecordUnhandledCrash(title, ex);
        try
        {
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyzenTuner");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "crash.log");
            string safeDetails = DiagnosticWatchdogService.SanitizeText(ex.ToString());
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}\n{safeDetails}\n\n");
        }
        catch
        {
            // Ignore logging failures
        }
    }
}
