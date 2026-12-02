using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace UPSGuard.Core.Audio;

public sealed record AudioDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public bool Virtual { get; init; }
    public bool Current { get; init; }

    public string Label =>
        Name.Length > 0 && Description.Length > 0 ? $"{Name} [{Description}]"
        : Name.Length > 0 ? Name
        : Description.Length > 0 ? Description
        : Id;

    public string SearchText => $"{Name} {Description} {Label}".ToLowerInvariant();
}

/// <summary>
/// Native playback-device switching through the Windows Core Audio COM API.
/// No helper process, no PowerShell, no admin rights required.
/// </summary>
public sealed class AudioSwitcher
{
    private const int DeviceStateActive = 0x1;
    private const uint ClsCtxAll = 0x17;
    private const uint CoInitApartmentThreaded = 0x2;
    private const int RpcChangedMode = unchecked((int)0x80010106);

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");

    private static readonly Guid ClsidPolicyConfig = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IidPolicyConfig = new("F8679F50-850C-4077-B091-95D7C8FBD29B");
    private static readonly Guid ClsidPolicyConfigVista = new("294935CE-F637-4E7C-A41B-AB255460B862");
    private static readonly Guid IidPolicyConfigVista = new("568B9108-44BF-40B4-9006-86AFE5B5A620");

    private enum EDataFlow
    {
        Render = 0,
        Capture = 1,
        All = 2,
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2,
    }

    public sealed class AudioException : Exception
    {
        public AudioException(string message) : base(message) { }
    }

    public IReadOnlyList<AudioDevice> Snapshot()
    {
        var devices = new List<AudioDevice>();
        using var com = ComScope.Enter();

        var enumeratorPtr = CreateInstance(ClsidMMDeviceEnumerator, IidMMDeviceEnumerator,
            "could not open the Windows audio device list");
        try
        {
            var enumerator = Marshal.GetObjectForIUnknown(enumeratorPtr) as IMMDeviceEnumerator
                ?? throw new AudioException("could not open the Windows audio device list");

            var defaultId = "";
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out var current) == 0)
                {
                    defaultId = current.GetId();
                    Marshal.ReleaseComObject(current);
                }
            }
            catch (COMException)
            {
            }

            if (enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceStateActive, out var collection) != 0)
                throw new AudioException("could not list the Windows playback devices");

            try
            {
                collection.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var device) != 0)
                        continue;
                    try
                    {
                        var id = device.GetId();
                        if (string.IsNullOrWhiteSpace(id))
                            continue;
                        var (name, description) = ReadLabels(id);
                        var combined = $"{name} {description}".ToLowerInvariant();
                        devices.Add(new AudioDevice
                        {
                            Id = id,
                            Name = name,
                            Description = description,
                            Virtual = combined.Contains("steam streaming"),
                            Current = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                        });
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
        }
        finally
        {
            Marshal.Release(enumeratorPtr);
        }
        return devices;
    }

    /// <summary>Make the device the default for all three roles; returns how many stuck.</summary>
    public int SetDefault(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new AudioException("no playback device was selected");

        using var com = ComScope.Enter();
        var changed = 0;
        foreach (var role in new[] { ERole.Console, ERole.Multimedia, ERole.Communications })
        {
            if (SetDefaultForRole(deviceId, role))
                changed++;
        }
        return changed;
    }

    private static bool SetDefaultForRole(string deviceId, ERole role)
    {
        // Vista-era interface first, then the Windows 7+ one - same order as
        // the Python build, because some machines only expose one of them.
        foreach (var (clsid, iid, slot) in new[]
                 {
                     (ClsidPolicyConfigVista, IidPolicyConfigVista, 12),
                     (ClsidPolicyConfig, IidPolicyConfig, 13),
                 })
        {
            var ptr = IntPtr.Zero;
            try
            {
                ptr = CreateInstance(clsid, iid, "could not change the default playback device");
                var vtable = Marshal.ReadIntPtr(ptr);
                var method = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
                var setDefault = Marshal.GetDelegateForFunctionPointer<SetDefaultEndpointDelegate>(method);
                if (setDefault(ptr, deviceId, role) == 0)
                    return true;
            }
            catch (AudioException)
            {
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                    Marshal.Release(ptr);
            }
        }
        return false;
    }

    /// <summary>Resolve "3", "local", "stream" or part of a name to a device.</summary>
    public AudioDevice Resolve(IReadOnlyList<AudioDevice> devices, string query)
    {
        var text = (query ?? "").Trim();
        var key = text.ToLowerInvariant();
        if (key.Length == 0)
            throw new AudioException("say which device to use");

        if (key.All(char.IsAsciiDigit))
        {
            var index = int.Parse(key);
            if (index >= 1 && index <= devices.Count)
                return devices[index - 1];
            throw new AudioException($"there is no device {index}; send /audio to see the list");
        }

        if (key is "local" or "speaker" or "speakers" or "real" or "pc")
        {
            var real = devices.Where(device => !device.Virtual).ToList();
            if (real.Count == 0)
                throw new AudioException(
                    "no real speaker is connected - only the Steam virtual devices are active. " +
                    "Turn on the Bluetooth speaker (it powers down when idle) or plug in " +
                    "headphones, then send /audio again.");
            foreach (var wanted in new[]
                     {
                         "tribit", "realtek", "nvidia high definition", "headphones", "speakers",
                     })
            {
                var match = real.FirstOrDefault(device => device.SearchText.Contains(wanted));
                if (match is not null)
                    return match;
            }
            return real[0];
        }

        if (key is "stream" or "steam" or "remote")
        {
            var match = devices.FirstOrDefault(device =>
                device.SearchText.Contains("steam streaming"));
            return match ?? throw new AudioException("Steam Streaming Speakers are not active right now");
        }

        var matches = devices.Where(device => device.SearchText.Contains(key)).ToList();
        var exact = matches.Where(device =>
            device.Name.ToLowerInvariant() == key ||
            device.Label.ToLowerInvariant() == key ||
            device.Description.ToLowerInvariant() == key).ToList();
        if (exact.Count == 1)
            return exact[0];
        if (matches.Count == 1)
            return matches[0];
        if (matches.Count > 1)
            throw new AudioException($"more than one device matches \"{text}\"");
        throw new AudioException($"no active playback device matches \"{text}\"");
    }

    private static (string Name, string Description) ReadLabels(string deviceId)
    {
        var name = "";
        var description = "";
        var guid = deviceId.Contains('}')
            ? deviceId[(deviceId.LastIndexOf('{'))..]
            : deviceId;
        try
        {
            using var key = RegistryKey
                .OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guid}\Properties");
            if (key is not null)
            {
                name = key.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string ?? "";
                description = key.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string ?? "";
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
        }
        return (name, description);
    }

    private static IntPtr CreateInstance(Guid clsid, Guid iid, string failure)
    {
        var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxAll, ref iid, out var ptr);
        if (hr != 0 || ptr == IntPtr.Zero)
            throw new AudioException(failure);
        return ptr;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int SetDefaultEndpointDelegate(IntPtr self, string deviceId, ERole role);

    private sealed class ComScope : IDisposable
    {
        private readonly bool _uninitialise;

        private ComScope(bool uninitialise) => _uninitialise = uninitialise;

        public static ComScope Enter()
        {
            var hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
            if (hr is 0 or 1)
                return new ComScope(true);
            if (hr == RpcChangedMode)
                return new ComScope(false);
            throw new AudioException($"could not start the Windows audio service (0x{hr:X8})");
        }

        public void Dispose()
        {
            if (_uninitialise)
                CoUninitialize();
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        int RegisterEndpointNotificationCallback(IntPtr client);
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out int count);
        int Item(int index, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int classContext, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        int OpenPropertyStore(int access, out IntPtr properties);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetId();
        int GetState(out int state);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr instance);
}
