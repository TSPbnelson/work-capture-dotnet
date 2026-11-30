using System.Runtime.InteropServices;

namespace WorkCapture.Detection;

/// <summary>
/// Connect state of THIS process's own session (worker side). The worker uses it to self-exit when
/// its session goes Disconnected, so it never lingers capturing a dead desktop — the "WorkCapture
/// Worker" scheduled task then starts a fresh worker in whatever session becomes active (its logon /
/// reconnect triggers). Mirrors the WTS_CURRENT_SESSION check ActivityRecorder already uses for
/// session_state.
/// </summary>
public static class SessionInfo
{
    private const int WTS_CURRENT_SESSION = -1;
    private const int WTSConnectState = 8;
    private const int WTSActive = 0, WTSConnected = 1;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    /// <summary>True if our own session is Active or Connected. Unknown counts as connected (fail safe).</summary>
    public static bool IsCurrentSessionConnected()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, WTS_CURRENT_SESSION, WTSConnectState, out var buf, out _))
            return true;
        try
        {
            int state = Marshal.ReadInt32(buf);
            return state is WTSActive or WTSConnected;
        }
        finally { WTSFreeMemory(buf); }
    }
}
