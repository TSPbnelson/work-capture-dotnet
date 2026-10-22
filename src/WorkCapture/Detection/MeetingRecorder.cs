using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using WorkCapture.Data;
using WorkCapture.Privacy.Redaction;

namespace WorkCapture.Detection;

/// <summary>
/// Meetings mode (BRAD-PC): records calls, nothing else. No screenshots, no keystrokes, no
/// activity stream: BRAD-PC is Brad's own desk machine. Teams (QTP and EIG), Zoom and RingCentral
/// (all business phone calls) run there, and until now no agent saw any of it: 13 of 34 Straus
/// minutes on 10-19, and 7 minutes of the 10-21 E&M meeting.
///
/// How a call is detected: Windows keeps, per app, when it last opened and released the
/// microphone and camera (HKCU\...\CapabilityAccessManager\ConsentStore\{microphone,webcam}).
/// LastUsedTimeStop = 0 (or older than LastUsedTimeStart) means the app holds the device now.
/// So a call is any stretch where any app holds the mic, whatever the product.
///
/// For WHO (decided server-side, Part 3) it also keeps the titles of the calling app's windows
/// during the call: a Teams meeting window carries the meeting name ("Project 7068 - ..."), which
/// the ticket matcher reads. Titles pass the same General redaction as screen text.
///
/// Polls every 5 s. A call ends after END_GRACE of no mic use (a dropped/rejoined call is one call).
/// </summary>
public sealed class MeetingRecorder : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EndGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxCall = TimeSpan.FromHours(8);
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";

    // Window titles are read from these processes during a call (plus whatever exe holds the mic).
    private static readonly HashSet<string> MeetingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ms-teams", "Teams", "Zoom", "RingCentral", "RingCentralMeetings", "CiscoCollabHost",
        "webexmta", "atmgr", "3CXDesktopApp", "3CXSoftphone", "slack", "chrome", "msedge", "firefox",
    };

    private readonly Database _db;
    private readonly SecretRedactor _redactor = new();
    private System.Threading.Timer? _timer;
    private readonly object _lock = new();

    private DateTime? _callStart;
    private DateTime _lastMicSeen;
    private readonly HashSet<string> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _titles = new();   // title -> polls seen
    private bool _camera;

    public long CallsWritten;
    public string LastState { get; private set; } = "idle";

    public MeetingRecorder(Database db) => _db = db;

    public void Start()
    {
        if (_timer != null) return;
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.Zero, Poll);
        Logger.Info("Meetings mode: call recorder started (mic/camera use per app, 5 s)");
    }

    public void Stop()
    {
        if (_timer == null) return;
        _timer.Dispose();
        _timer = null;
        lock (_lock) { EndCall(DateTime.Now); }
        Logger.Info($"Meetings mode stopped | calls written {Interlocked.Read(ref CallsWritten)}");
    }

    public string StatusText() => $"calls={Interlocked.Read(ref CallsWritten)} state={LastState}";

    private void Tick()
    {
        if (!Monitor.TryEnter(_lock)) return;
        try
        {
            var now = DateTime.Now;
            var mic = AppsUsing("microphone");
            if (mic.Count > 0)
            {
                _callStart ??= now;
                _lastMicSeen = now;
                foreach (var a in mic) _apps.Add(a);
                if (AppsUsing("webcam").Count > 0) _camera = true;
                foreach (var t in CallWindowTitles(mic))
                    _titles[t] = _titles.TryGetValue(t, out var n) ? n + 1 : 1;
                LastState = $"in call ({string.Join(",", _apps)})";
                if (now - _callStart.Value >= MaxCall) EndCall(now);   // never one 20-hour "call"
            }
            else if (_callStart != null && now - _lastMicSeen >= EndGrace)
            {
                EndCall(_lastMicSeen);
            }
            else if (_callStart == null)
            {
                LastState = "idle";
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Meeting poll failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally { Monitor.Exit(_lock); }
    }

    private void EndCall(DateTime end)
    {
        if (_callStart == null) return;
        var start = _callStart.Value;
        if ((end - start).TotalSeconds >= 10)   // ignore a mic test blip
        {
            var titles = _titles.OrderByDescending(kv => kv.Value).Take(10).Select(kv => kv.Key).ToList();
            _db.InsertMeetingCall(start, end, string.Join(",", _apps.OrderBy(a => a)),
                System.Text.Json.JsonSerializer.Serialize(titles), _camera);
            Interlocked.Increment(ref CallsWritten);
            Logger.Info($"Call recorded {start:HH:mm:ss}-{end:HH:mm:ss} apps={string.Join(",", _apps)} titles={titles.Count}");
        }
        _callStart = null;
        _apps.Clear();
        _titles.Clear();
        _camera = false;
        LastState = "idle";
    }

    /// <summary>Apps holding the device now, as short names ("ms-teams", "RingCentral", "MSTeams").</summary>
    internal static List<string> AppsUsing(string capability)
    {
        var users = new List<string>();
        using var store = Registry.CurrentUser.OpenSubKey($@"{Root}\{capability}");
        if (store == null) return users;
        foreach (var name in store.GetSubKeyNames())
        {
            using var k = store.OpenSubKey(name);
            if (k == null) continue;
            if (name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var exeKey in k.GetSubKeyNames())
                {
                    using var e = k.OpenSubKey(exeKey);
                    if (e != null && InUse(e))
                        users.Add(Path.GetFileNameWithoutExtension(exeKey.Replace('#', '\\')));
                }
            }
            else if (InUse(k))
            {
                users.Add(name.Split('_')[0]);   // "MSTeams_8wekyb3d8bbwe" -> "MSTeams"
            }
        }
        return users;
    }

    private static bool InUse(RegistryKey k)
    {
        long start = Convert.ToInt64(k.GetValue("LastUsedTimeStart") ?? 0L);
        long stop = Convert.ToInt64(k.GetValue("LastUsedTimeStop") ?? 0L);
        return start > 0 && (stop == 0 || stop < start);
    }

    /// <summary>Visible window titles of meeting apps and of whatever exe holds the mic.</summary>
    private List<string> CallWindowTitles(List<string> micApps)
    {
        var wanted = new HashSet<string>(MeetingProcesses, StringComparer.OrdinalIgnoreCase);
        foreach (var a in micApps) wanted.Add(a);
        if (micApps.Any(a => a.Equals("MSTeams", StringComparison.OrdinalIgnoreCase))) wanted.Add("ms-teams");

        var titles = new List<string>();
        var pidNames = new Dictionary<uint, string>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(512);
            if (GetWindowText(hwnd, sb, sb.Capacity) == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!pidNames.TryGetValue(pid, out var proc))
            {
                try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; }
                catch { proc = ""; }
                pidNames[pid] = proc;
            }
            // Browser windows only count when the browser itself holds the mic (a web meeting).
            bool isBrowser = proc is "chrome" or "msedge" or "firefox";
            if (wanted.Contains(proc) && (!isBrowser || micApps.Contains(proc, StringComparer.OrdinalIgnoreCase)))
            {
                var t = _redactor.Redact(sb.ToString(), RedactionMode.General).Text;
                if (t.Length > 0) titles.Add($"{proc}: {t}");
            }
            return true;
        }, IntPtr.Zero);
        return titles;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    public void Dispose() => Stop();
}
