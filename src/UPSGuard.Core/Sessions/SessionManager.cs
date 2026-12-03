using System.Runtime.InteropServices;

namespace UPSGuard.Core.Sessions;

public sealed record SessionInfo
{
    public int Id { get; init; }
    public string User { get; init; } = "";
    public string Domain { get; init; } = "";
    public string Client { get; init; } = "";
    public string State { get; init; } = "";
    public string WinStation { get; init; } = "";

    public bool IsRdp =>
        WinStation.StartsWith("rdp-tcp", StringComparison.OrdinalIgnoreCase);

    public bool IsConsole =>
        WinStation.Equals("console", StringComparison.OrdinalIgnoreCase);

    public bool IsActive => State == "WTSActive";

    public string Kind =>
        IsRdp ? "rdp" : IsConsole ? "console" :
        WinStation.Equals("services", StringComparison.OrdinalIgnoreCase) ? "services" : "other";

    public string Display =>
        $"{(User.Length > 0 ? User : "(no user)")} - id {Id}, " +
        $"{(State.Length > 0 ? State : "?")}, {Kind}" +
        (Domain.Length > 0 ? $", domain {Domain}" : "") +
        (Client.Length > 0 ? $", from {Client}" : "");
}

/// <summary>
/// Terminal Services (WTS) session control: list sessions, disconnect RDP and
/// log off. Native APIs only - no qwinsta / rwinsta / logoff.exe.
/// </summary>
public sealed class SessionManager
{
    private static readonly IntPtr CurrentServer = IntPtr.Zero; // WTS_CURRENT_SERVER_HANDLE

    public IReadOnlyList<SessionInfo> List()
    {
        var sessions = new List<SessionInfo>();
        if (!WTSEnumerateSessions(CurrentServer, 0, 1, out var buffer, out var count))
            return sessions;

        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<WTS_SESSION_INFO>(buffer + i * size);
                sessions.Add(new SessionInfo
                {
                    Id = entry.SessionID,
                    User = QueryString(entry.SessionID, WTS_INFO_CLASS.WTSUserName),
                    Domain = QueryString(entry.SessionID, WTS_INFO_CLASS.WTSDomainName),
                    Client = QueryString(entry.SessionID, WTS_INFO_CLASS.WTSClientName),
                    State = entry.State.ToString(),
                    WinStation = entry.WinStationName ?? "",
                });
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
        return sessions;
    }

    public bool Disconnect(int sessionId) =>
        WTSDisconnectSession(CurrentServer, sessionId, false);

    public bool Logoff(int sessionId) =>
        WTSLogoffSession(CurrentServer, sessionId, false);

    public static int CurrentSessionId()
    {
        ProcessIdToSessionId((uint)Environment.ProcessId, out var id);
        return (int)id;
    }

    private static string QueryString(int sessionId, WTS_INFO_CLASS info)
    {
        if (!WTSQuerySessionInformation(CurrentServer, sessionId, info, out var buffer, out var bytes))
            return "";
        try
        {
            if (bytes <= 2) // Unicode strings need at least 2 bytes for null terminator
                return "";
            // WTSQuerySessionInformation returns a null-terminated Unicode string,
            // but the length includes the terminator. Use the byte count directly
            // to avoid reading past the end or getting garbage.
            var len = bytes / 2 - 1; // chars, excluding null
            if (len <= 0)
                return "";
            var chars = new char[len];
            Marshal.Copy(buffer, chars, 0, len);
            return new string(chars);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private enum WTS_CONNECTSTATE_CLASS
    {
        WTSActive,
        WTSConnected,
        WTSConnectQuery,
        WTSShadow,
        WTSDisconnected,
        WTSIdle,
        WTSListen,
        WTSReset,
        WTSDown,
        WTSInit,
    }

    private enum WTS_INFO_CLASS
    {
        WTSInitialProgram,
        WTSApplicationName,
        WTSWorkingDirectory,
        WTSOEMId,
        WTSSessionId,
        WTSUserName,
        WTSWinStationName,
        WTSDomainName,
        WTSConnectState,
        WTSClientBuildNumber,
        WTSClientName,
        WTSClientDirectory,
        WTSClientProductId,
        WTSClientHardwareId,
        WTSClientAddress,
        WTSClientDisplay,
        WTSClientProtocolType,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionID;
        [MarshalAs(UnmanagedType.LPWStr)] public string WinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

    // CharSet.Unicode is essential: without it these imports bind to the ANSI
    // entry points while the structs hold UTF-16 pointers, which garbles names
    // into random CJK characters.
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, int sessionId, WTS_INFO_CLASS info, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSDisconnectSession(IntPtr server, int sessionId, bool wait);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(IntPtr server, int sessionId, bool wait);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
}
