using Microsoft.UI.Xaml;
using System;
using System.IO;
using System.Threading.Tasks;

namespace Sitka;

/// <summary>
/// Step-by-step startup log. A native crash (CoreMessagingXP.dll,
/// 0xc000027b) kills the process before the managed crash-log handler
/// can run, so this writes each step to a file as it happens — the lines
/// written before the crash survive and show exactly how far startup got.
/// </summary>
public static class StartupLog
{
    public static void Write(string message)
    {
        try
        {
            // The app's own folder (%LOCALAPPDATA%\Sitka), not the
            // Desktop — this is where settings, library and annotations
            // already live. Created here so the log works even before
            // AppData.EnsureFolders runs.
            string folder = Services.AppData.Folder;
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "Sitka-startup.log");
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\n");
        }
        catch
        {
            // Logging must never throw.
        }
    }
}

public partial class App : Application
{
    private Window? m_window;

    public App()
    {
        StartupLog.Write("App ctor");
        InitializeComponent();
        UnhandledException += App_UnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupLog.Write("OnLaunched: creating MainWindow");
        m_window = new MainWindow();
        StartupLog.Write("OnLaunched: MainWindow created, activating");
        m_window.Activate();
        StartupLog.Write("OnLaunched: Activate returned");
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("WinUI UnhandledException", e.Exception);
        // Not marked handled: the app still crashes, but the log is written first.
    }

    private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("AppDomain UnhandledException", e.ExceptionObject as Exception);
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void WriteCrashLog(string source, Exception? ex)
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "Sitka-crash.log");
            string text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\n" +
                $"Type: {ex?.GetType().FullName}\n" +
                $"Message: {ex?.Message}\n" +
                $"StackTrace:\n{ex?.StackTrace}\n" +
                (ex?.InnerException != null
                    ? $"Inner: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}\n{ex.InnerException.StackTrace}\n"
                    : "") +
                "----\n";
            File.AppendAllText(path, text);
        }
        catch
        {
            // Logging must never throw.
        }
    }
}
