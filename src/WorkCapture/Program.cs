using WorkCapture.App;
using WorkCapture.Config;

namespace WorkCapture;

/// <summary>
/// Work Capture - Real-time work tracking for MSP billing
/// </summary>
internal static class Program
{
    /// <summary>
    /// Application entry point
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        // One worker per interactive session, launched by the "WorkCapture Worker" scheduled task at
        // logon and on every RDP reconnect (see scripts/Install-ActiveSession.ps1), or by a hand
        // double-click. Task Scheduler builds the correct interactive-session token — the old SYSTEM
        // broker's CreateProcessAsUser launch built a subtly-wrong token and the worker died before
        // this point, which is why the broker was dropped 2026-11-30.

        // Breadcrumb before anything else, so a worker that dies during early startup still leaves a
        // trace even though the normal Logger isn't up yet.
        try { System.IO.File.AppendAllText(@"C:\WorkCapture\logs\worker-startup.log",
            $"{DateTime.Now:o} worker Main entered, args=[{string.Join(" ", args)}]\n"); } catch { }

        // Session-scoped single instance: exactly ONE worker per interactive session, but a NEW session
        // (RDP reconnect into a fresh session) always gets its own worker, because the Local\ namespace
        // is per-session on Windows. A task-launched duplicate in a session that already has a worker
        // exits silently; a hand double-click tells the user. (A GLOBAL mutex would block the new
        // session's worker — the wrong-session blindness this whole design fixes.)
        bool taskLaunched = Array.Exists(args, a => a.Equals("--worker", StringComparison.OrdinalIgnoreCase));
        var mutex = new Mutex(true, @"Local\WorkCapture_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            if (!taskLaunched)
                MessageBox.Show("Work Capture is already running in this session.", "Work Capture",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Enable visual styles for modern UI
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        // Handle unhandled exceptions
        Application.ThreadException += (s, e) =>
        {
            Logger.Error($"Unhandled thread exception: {e.Exception}");
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Logger.Error($"Unhandled domain exception: {e.ExceptionObject}");
        };

        try
        {
            // Load configuration
            var settings = Settings.Load();
            Logger.Initialize(settings.Storage.LogPath);
            Logger.Info("Work Capture starting...");

            // Create and run the tray application
            using var app = new TrayApplication(settings);
            app.Run();

            Logger.Info("Work Capture stopped.");
        }
        catch (Exception ex)
        {
            Logger.Error($"Fatal error: {ex}");
            MessageBox.Show($"Fatal error: {ex.Message}", "Work Capture Error",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        GC.KeepAlive(mutex);   // hold the single-instance mutex for the whole process lifetime
    }
}

/// <summary>
/// Simple file logger
/// </summary>
public static class Logger
{
    private static string? _logPath;
    private static readonly object _lock = new();

    public static void Initialize(string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        _logPath = Path.Combine(logDirectory, $"WorkCapture_{DateTime.Now:yyyy-MM-dd}.log");
    }

    public static void Info(string message) => Log("INFO", message);
    public static void Warning(string message) => Log("WARN", message);
    public static void Error(string message) => Log("ERROR", message);
    public static void Debug(string message)
    {
#if DEBUG
        Log("DEBUG", message);
#endif
    }

    private static void Log(string level, string message)
    {
        if (_logPath == null) return;

        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";

        lock (_lock)
        {
            try
            {
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch
            {
                // Ignore logging errors
            }
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine(line);
#endif
    }
}
