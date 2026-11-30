using System.Diagnostics;

namespace WorkCapture.Broker;

/// <summary>
/// The broker. Runs as LocalSystem (session 0) and guarantees exactly ONE capture worker is running
/// in whatever interactive session the human is using right now. When the active session changes
/// (RDP reconnect into a new session, console switch), the old worker self-exits because its own
/// session goes Disconnected (see TrayApplication's session self-watch), and the broker starts a
/// fresh worker in the new active session.
///
/// This is the fix for the wrong-session blindness audited on 2026-11-29: over 6 weeks, 36% of
/// Tier3/EIG work fired while TIER3-VM reported "disconnected" because the single pinned agent was
/// trapped in a dead session. With the broker, the agent follows the user.
///
/// Exactly-one-worker is the point (Rule 22: double-billing a minute is worse than losing it):
///  - the broker only ever launches into the single active interactive session, and
///  - a worker's per-session single-instance mutex ("Local\WorkCapture_SingleInstance") prevents a
///    second worker in the same session.
/// </summary>
public sealed class SessionBroker
{
    private const int PollSeconds = 5;
    private const string MutexName = @"Global\WorkCapture_Broker_SingleInstance";

    private readonly string _exePath;
    private readonly string _workDir;
    private int _workerSession = -1;
    private int _workerPid = -1;

    public SessionBroker()
    {
        _exePath = Environment.ProcessPath ?? throw new InvalidOperationException("ProcessPath unavailable");
        _workDir = Path.GetDirectoryName(_exePath) ?? Environment.CurrentDirectory;
    }

    public void Run()
    {
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew) { Logger.Info("Broker already running; exiting."); return; }

        Logger.Info($"WorkCapture broker started (SYSTEM). exe={_exePath}");
        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();

        while (!stop.IsSet)
        {
            try { Tick(); }
            catch (Exception ex) { Logger.Error($"Broker tick error: {ex.Message}"); }
            stop.Wait(TimeSpan.FromSeconds(PollSeconds));
        }
        Logger.Info("Broker stopping.");
    }

    private void Tick()
    {
        int active = SessionNative.ActiveInteractiveSession();

        if (active < 0)
        {
            // Nobody connected. The last worker (if any) self-exits as its session goes Disconnected.
            if (_workerSession != -1) { Logger.Info($"No active session; releasing worker tracking (was session {_workerSession})."); }
            _workerSession = -1; _workerPid = -1;
            return;
        }

        // A healthy worker already in the active session? Nothing to do.
        if (_workerSession == active && _workerPid != -1 && IsWorkerAlive(_workerPid)) return;

        // Either the active session changed, or the worker died/was never started. Launch one.
        try
        {
            string cmd = $"\"{_exePath}\" --worker";
            int pid = SessionNative.LaunchInSession(active, cmd, _workDir);
            _workerSession = active; _workerPid = pid;
            Logger.Info($"Launched worker pid={pid} into session {active}.");
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to launch worker into session {active}: {ex.Message}");
            _workerPid = -1;   // retry next tick
        }
    }

    private static bool IsWorkerAlive(int pid)
    {
        try
        {
            var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith("WorkCapture", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }   // no such process / pid reused
    }
}
