using System.Runtime.InteropServices;

namespace WorkCapture.Broker;

/// <summary>
/// Win32 interop for session-aware launching. The broker runs as LocalSystem (session 0) and uses
/// these to (a) find the session the human is actually using and (b) start a worker process INSIDE
/// that session's interactive desktop. This is the fix for the "wrong-session blindness" bug: the
/// old agent could only ever capture the one session it was launched in (ScreenCapture.cs uses
/// CopyFromScreen of its own desktop), so an RDP reconnect into a new session left it blind.
///
/// Requires SeTcbPrivilege / SeAssignPrimaryTokenPrivilege — LocalSystem has both, which is why the
/// broker must run as SYSTEM (scheduled task /RU SYSTEM), not as the user.
/// </summary>
internal static class SessionNative
{
    // ---- WTS session enumeration ----
    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionId;
        [MarshalAs(UnmanagedType.LPWStr)] public string pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

    internal enum WTS_CONNECTSTATE_CLASS
    {
        Active, Connected, ConnectQuery, Shadow, Disconnected, Idle, Listen, Reset, Down, Init
    }

    private enum WTS_INFO_CLASS { WTSUserName = 5, WTSConnectState = 14 }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern int WTSEnumerateSessions(IntPtr hServer, int Reserved, int Version,
        ref IntPtr ppSessionInfo, ref int pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId,
        WTS_INFO_CLASS wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(int SessionId, out IntPtr phToken);

    [DllImport("kernel32.dll")]
    private static extern int WTSGetActiveConsoleSessionId();

    // ---- token + process creation ----
    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

    private enum SECURITY_IMPERSONATION_LEVEL { SecurityAnonymous, SecurityIdentification, SecurityImpersonation, SecurityDelegation }
    private enum TOKEN_TYPE { TokenPrimary = 1, TokenImpersonation }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess,
        IntPtr lpTokenAttributes, SECURITY_IMPERSONATION_LEVEL ImpersonationLevel, TOKEN_TYPE TokenType,
        out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(IntPtr hToken, string? lpApplicationName,
        string lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;

    internal readonly record struct SessionDesc(int SessionId, WTS_CONNECTSTATE_CLASS State, string User);

    /// <summary>All sessions that have a real logged-on user (skips Services/session 0 with no user).</summary>
    internal static List<SessionDesc> EnumerateUserSessions()
    {
        var result = new List<SessionDesc>();
        IntPtr pInfo = IntPtr.Zero; int count = 0;
        if (WTSEnumerateSessions(IntPtr.Zero, 0, 1, ref pInfo, ref count) == 0) return result;
        try
        {
            int sz = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(pInfo + i * sz);
                var user = QueryString(si.SessionId, WTS_INFO_CLASS.WTSUserName);
                if (string.IsNullOrEmpty(user)) continue;      // no interactive user (e.g. session 0)
                result.Add(new SessionDesc(si.SessionId, si.State, user));
            }
        }
        finally { WTSFreeMemory(pInfo); }
        return result;
    }

    /// <summary>
    /// The session the human is using right now, or -1 if nobody is connected. Prefer an Active
    /// session (a live RDP or console session with a user); fall back to the physical console.
    /// </summary>
    internal static int ActiveInteractiveSession()
    {
        var sessions = EnumerateUserSessions();
        var active = sessions.Where(s => s.State == WTS_CONNECTSTATE_CLASS.Active).ToList();
        if (active.Count == 1) return active[0].SessionId;
        if (active.Count > 1)
        {
            // Rare on a single-user VM. Prefer the physical console if it's one of them.
            int console = WTSGetActiveConsoleSessionId();
            if (active.Any(s => s.SessionId == console)) return console;
            return active[0].SessionId;                        // deterministic pick
        }
        return -1;                                             // nobody active -> genuinely disconnected
    }

    private static string QueryString(int sessionId, WTS_INFO_CLASS cls)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, cls, out var buf, out _)) return "";
        try { return Marshal.PtrToStringUni(buf) ?? ""; }
        finally { WTSFreeMemory(buf); }
    }

    /// <summary>
    /// Launch <paramref name="commandLine"/> inside <paramref name="sessionId"/> on the interactive
    /// desktop, as the user who owns that session. Returns the new PID, or -1 on failure.
    /// </summary>
    internal static int LaunchInSession(int sessionId, string commandLine, string workingDir)
    {
        IntPtr userToken = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            // WTSQueryUserToken returns a PRIMARY token for the session's user, usable directly with
            // CreateProcessAsUser. (The earlier code duplicated it to a SecurityIdentification token,
            // which gave the worker a broken environment — no usable %TEMP%, so the single-file .NET
            // host could not extract its runtime and the worker died before Main.)
            if (!WTSQueryUserToken(sessionId, out userToken))
                throw new InvalidOperationException($"WTSQueryUserToken failed: {Marshal.GetLastWin32Error()}");

            // A real environment block is REQUIRED: the single-file host extracts to %TEMP% from it.
            bool haveEnv = CreateEnvironmentBlock(out env, userToken, false);
            if (!haveEnv) env = IntPtr.Zero;

            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            uint flags = CREATE_NO_WINDOW | (haveEnv ? CREATE_UNICODE_ENVIRONMENT : 0u);

            if (!CreateProcessAsUser(userToken, null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    flags, env, workingDir, ref si, out var pi))
                throw new InvalidOperationException($"CreateProcessAsUser failed: {Marshal.GetLastWin32Error()}");

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }
}
