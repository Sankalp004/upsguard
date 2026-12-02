using System.Runtime.InteropServices;

namespace UPSGuard.Core.Lifecycle;

/// <summary>
/// Listens for Windows ending the session (shutdown, restart, logoff, suspend)
/// on a hidden top-level window and records it in last-exit.json. Message-only
/// windows do not receive this broadcast, so a real (never shown) window is
/// created on its own message-loop thread.
///
/// The callback runs synchronously because Windows may terminate the process
/// as soon as the window procedure returns; callers must bound their own time.
/// </summary>
public sealed class SessionEndWatcher : IDisposable
{
    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmClose = 0x0010;
    private const uint WmDestroy = 0x0002;
    private const uint EndSessionLogoff = 0x80000000;
    private const uint EndSessionCloseApp = 0x00000001;
    private const uint PbtApmSuspend = 0x0004;
    private const uint PbtApmResumeAutomatic = 0x0012;

    private static WndProcDelegate? _keepAlive;
    private static int _classSequence;

    private readonly Action<string> _onEnd;
    private readonly Action? _onCancelled;
    private readonly HashSet<string> _fired = new(StringComparer.Ordinal);
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private IntPtr _hwnd;
    private string _className = "";
    private bool _ended;
    private bool _closeAppQuery;
    private bool _stopped;

    public SessionEndWatcher(Action<string> onEnd, Action? onCancelled = null)
    {
        _onEnd = onEnd;
        _onCancelled = onCancelled;
    }

    public bool Start()
    {
        if (_thread is { IsAlive: true })
            return true;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "UPSGuard session-end watch",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
        return _hwnd != IntPtr.Zero;
    }

    public void Stop()
    {
        _stopped = true;
        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        _className = $"UPSGuardSessionEnd-{Environment.ProcessId}-{Interlocked.Increment(ref _classSequence)}";
        _keepAlive = WndProc;

        var instance = GetModuleHandle(null);
        var windowClass = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_keepAlive),
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = instance,
            hIcon = IntPtr.Zero,
            hCursor = IntPtr.Zero,
            hbrBackground = IntPtr.Zero,
            lpszMenuName = null,
            lpszClassName = _className,
            hIconSm = IntPtr.Zero,
        };

        if (RegisterClassEx(ref windowClass) == 0)
        {
            _ready.Set();
            return;
        }

        _hwnd = CreateWindowEx(
            0, _className, "UPSGuard", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        _ready.Set();
        if (_hwnd == IntPtr.Zero)
        {
            UnregisterClass(_className, instance);
            return;
        }

        while (!_stopped && GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        if (_hwnd != IntPtr.Zero)
            DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        UnregisterClass(_className, instance);
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (message)
            {
                case WmQueryEndSession:
                {
                    var reason = ReasonForQueryEnd((uint)lParam.ToInt64());
                    if (reason == "closeapp")
                    {
                        _closeAppQuery = true;
                        Log.Info("Close requested by an installer - no shutdown announced");
                        return (IntPtr)1;
                    }
                    _closeAppQuery = false;
                    Fire(reason);
                    return (IntPtr)1;
                }
                case WmEndSession:
                    if (_closeAppQuery)
                    {
                        _closeAppQuery = false;
                        return IntPtr.Zero;
                    }
                    if (wParam != IntPtr.Zero)
                        Fire("shutdown");
                    else
                        Cancelled();
                    return IntPtr.Zero;
                case WmPowerBroadcast:
                    if (wParam.ToInt64() == PbtApmSuspend)
                        Fire("sleep");
                    else if (wParam.ToInt64() == PbtApmResumeAutomatic)
                        lock (_fired)
                            _fired.Remove("sleep");
                    return (IntPtr)1;
                case WmClose:
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                case WmDestroy:
                    PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Session-end window callback failed", ex);
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void Fire(string reason)
    {
        lock (_fired)
        {
            if (_fired.Contains(reason))
                return;
            if (reason != "sleep" && _ended)
                return;
            _fired.Add(reason);
            if (reason != "sleep")
                _ended = true;
        }

        // Sleep is not a clean end: the PC may never wake up.
        ExitMarkerStore.Write(reason != "sleep", reason);
        Log.Warn($"Windows is ending the session ({reason})");
        try
        {
            _onEnd(reason);
        }
        catch (Exception ex)
        {
            Log.Error("Could not report the session end", ex);
        }
    }

    private void Cancelled()
    {
        ExitMarkerStore.Write(false, "running");
        Log.Info("Windows cancelled the session end");
        try
        {
            _onCancelled?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("Could not handle the cancelled shutdown", ex);
        }
    }

    private static string ReasonForQueryEnd(uint flags)
    {
        if ((flags & EndSessionLogoff) != 0)
            return "logoff";
        if ((flags & EndSessionCloseApp) != 0)
            return "closeapp";
        return "shutdown";
    }

    public void Dispose() => Stop();

    // -- Win32 plumbing ------------------------------------------------------ #

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WndClassEx windowClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, IntPtr instance);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg message, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private static readonly Log Log = new();
}
