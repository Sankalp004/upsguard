using System.Runtime.InteropServices;

namespace UPSGuard.Core.Power;

/// <summary>
/// Native power actions. No shutdown.exe / rundll32: the APIs Windows itself
/// uses, with the shutdown privilege enabled on the calling token.
/// </summary>
public static class NativePower
{
    public enum Action
    {
        Shutdown,
        Restart,
        Sleep,
        Hibernate,
    }

    /// <summary>
    /// Shut down or restart. <paramref name="graceSeconds"/> is the final
    /// window Windows gives applications to close before the power action
    /// (Python: <c>shutdown /s /t N</c>). Returns false when Windows refused.
    /// </summary>
    public static bool Initiate(Action action, bool force, string message, int graceSeconds = 0)
    {
        if (action is Action.Sleep or Action.Hibernate)
            return Suspend(action == Action.Hibernate, force);

        if (!TryEnableShutdownPrivilege(out var error))
        {
            Log.Error($"Could not enable the shutdown privilege: {error}");
            return false;
        }

        return InitiateSystemShutdownEx(
            null, message, (uint)Math.Max(0, graceSeconds), force ? 1 : 0,
            action == Action.Restart ? 1 : 0, ShutdownReasonMajorOther);
    }

    private static bool Suspend(bool hibernate, bool force)
    {
        // SetSuspendState(hibernate, forceCritical, disableWakeEvent)
        return SetSuspendState(hibernate ? 1 : 0, force ? 1 : 0, 0);
    }

    /// <summary>Abort a shutdown Windows is already counting down (from any source).</summary>
    public static bool AbortShutdown()
    {
        if (!TryEnableShutdownPrivilege(out _))
            return false;
        return AbortSystemShutdown(null);
    }

    private static bool TryEnableShutdownPrivilege(out string error)
    {
        error = "";
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            error = $"OpenProcessToken failed ({Marshal.GetLastWin32Error()})";
            return false;
        }
        try
        {
            var luid = new Luid();
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", ref luid))
            {
                error = $"LookupPrivilegeValue failed ({Marshal.GetLastWin32Error()})";
                return false;
            }
            var state = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Privileges = new LuidAndAttributes
                {
                    Luid = luid,
                    Attributes = SePrivilegeEnabled,
                },
            };
            if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero))
            {
                error = $"AdjustTokenPrivileges failed ({Marshal.GetLastWin32Error()})";
                return false;
            }
            if (Marshal.GetLastWin32Error() != 0)
            {
                error = $"the token cannot hold SeShutdownPrivilege ({Marshal.GetLastWin32Error()})";
                return false;
            }
            return true;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint ShutdownReasonMajorOther = 0x00000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes
    {
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public LuidAndAttributes Privileges;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(
        IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValue(
        string? system, string name, ref Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr token, bool disableAll, ref TokenPrivileges newState,
        int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InitiateSystemShutdownEx(
        string? machineName, string message, uint timeout, int forceAppsClosed,
        int rebootAfterShutdown, uint reason);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool AbortSystemShutdown(string? machineName);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(int hibernate, int forceCritical, int disableWakeEvent);

    private static readonly Log Log = new();
}
