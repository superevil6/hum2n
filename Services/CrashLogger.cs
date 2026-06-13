using System;
using System.IO;
using System.Threading.Tasks;

namespace hum2n.Services;

public static class CrashLogger
{
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "hum2n");

    public static string LogPath { get; } = Path.Combine(LogDirectory, "crash.log");

    private static readonly object _writeLock = new();

    public static void Install()
    {
        Directory.CreateDirectory(LogDirectory);
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTask;
    }

    public static void Log(string source, Exception? ex, string? extra = null)
    {
        try
        {
            lock (_writeLock)
            {
                using var sw = new StreamWriter(LogPath, append: true);
                sw.WriteLine($"---- {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ---- [{source}]");
                if (extra is not null) sw.WriteLine(extra);
                if (ex is not null) sw.WriteLine(ex);
                sw.WriteLine();
            }
        }
        catch { /* never throw from the logger */ }
    }

    private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        => Log("AppDomain.UnhandledException", e.ExceptionObject as Exception,
               $"IsTerminating: {e.IsTerminating}");

    private static void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}
