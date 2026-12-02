using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UPSGuard.Core.Boot;

/// <summary>
/// Cross-session coordination for the boot-time monitor.
///
/// <c>Local\</c> mutexes are per logon session, so the SYSTEM monitor in
/// session 0 and the tray app in the user session cannot see each other. They
/// coordinate through small JSON files instead, scoped to the current boot.
/// </summary>
public static class BootCoordinator
{
    private const double BootToleranceSeconds = 120.0;
    private const double TakeoverMaxAgeSeconds = 120.0;

    public sealed class PidFile
    {
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("started")] public string Started { get; set; } = "";
        [JsonPropertyName("boot")] public double? Boot { get; set; }
    }

    public static double? BootTime()
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            return now - Environment.TickCount64 / 1000.0;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool PidAlive(int pid)
    {
        if (pid <= 0)
            return false;
        var handle = OpenProcess(Synchronize, false, pid);
        if (handle == IntPtr.Zero)
            return Marshal.GetLastWin32Error() == ErrorAccessDenied;
        try
        {
            return WaitForSingleObject(handle, 0) != WaitObject0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static void WritePid(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = new PidFile
        {
            Pid = Environment.ProcessId,
            Started = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            Boot = BootTime(),
        };
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
        File.Move(tmp, path, overwrite: true);
    }

    public static PidFile Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new PidFile();
            var text = File.ReadAllText(path).Trim();
            if (text.Length == 0)
                return new PidFile();
            if (int.TryParse(text, out var plain))
                return new PidFile { Pid = plain };
            return JsonSerializer.Deserialize<PidFile>(text) ?? new PidFile();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new PidFile();
        }
    }

    private static bool IsStale(string path, PidFile data)
    {
        var boot = BootTime();
        if (boot is null)
            return false;
        if (data.Boot is { } recorded)
            return Math.Abs(recorded - boot.Value) > BootToleranceSeconds;
        try
        {
            var age = File.GetLastWriteTimeUtc(path);
            var bootUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)(boot.Value * 1000)).UtcDateTime;
            return age < bootUtc.AddSeconds(-5);
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>PID of the live owner of a file, deleting it when stale or dead.</summary>
    public static int? OwnerPid(string path)
    {
        if (!File.Exists(path))
            return null;
        var data = Read(path);
        if (data.Pid > 0 && !IsStale(path, data) && PidAlive(data.Pid))
            return data.Pid;
        TryDelete(path);
        return null;
    }

    public static void RemoveOwn(string path)
    {
        if (!File.Exists(path))
            return;
        var data = Read(path);
        if (data.Pid == 0 || data.Pid == Environment.ProcessId)
            TryDelete(path);
    }

    public static bool ExitRequested()
    {
        if (!File.Exists(AppPaths.ExitFile))
            return false;
        var boot = BootTime();
        if (boot is not null)
        {
            var written = new DateTimeOffset(File.GetLastWriteTimeUtc(AppPaths.ExitFile)).ToUnixTimeSeconds();
            if (written < boot.Value - 5)
            {
                TryDelete(AppPaths.ExitFile);
                return false;
            }
        }
        return true;
    }

    public static bool TakeoverRequested()
    {
        var path = AppPaths.TakeoverFile;
        if (!File.Exists(path))
            return false;

        var age = DateTimeOffset.UtcNow - new DateTimeOffset(File.GetLastWriteTimeUtc(path));
        if (age.TotalSeconds > TakeoverMaxAgeSeconds)
        {
            TryDelete(path);
            return false;
        }

        var data = Read(path);
        if (data.Pid != 0 && !PidAlive(data.Pid))
        {
            TryDelete(path);
            return false;
        }
        return true;
    }

    /// <summary>Tray side: ask the boot monitor to hand over, and wait for it.</summary>
    public static bool RequestTakeover(double timeoutSeconds = 25.0)
    {
        if (OwnerPid(AppPaths.HeadlessFile) is null)
        {
            TryDelete(AppPaths.TakeoverFile);
            return true;
        }

        WritePid(AppPaths.TakeoverFile);
        var until = DateTime.UtcNow.AddSeconds(Math.Max(1.0, timeoutSeconds));
        while (DateTime.UtcNow < until)
        {
            if (OwnerPid(AppPaths.HeadlessFile) is null)
            {
                TryDelete(AppPaths.TakeoverFile);
                return true;
            }
            Thread.Sleep(250);
        }
        TryDelete(AppPaths.TakeoverFile);
        return OwnerPid(AppPaths.HeadlessFile) is null;
    }

    public static void ClearTakeover() => TryDelete(AppPaths.TakeoverFile);

    public static bool ShouldStartHeadless(out string reason)
    {
        if (OwnerPid(AppPaths.UiFile) is not null)
        {
            reason = "ui";
            return false;
        }
        if (OwnerPid(AppPaths.HeadlessFile) is not null)
        {
            reason = "headless";
            return false;
        }
        if (ExitRequested())
        {
            reason = "exit";
            return false;
        }
        reason = "start";
        return true;
    }

    public static bool StartHeadless(string? exePath = null, string? dataDir = null)
    {
        exePath ??= Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
        dataDir ??= AppPaths.DataDir;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--boot --data \"{dataDir}\"",
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Note("Boot monitor started");
            return true;
        }
        catch (Exception ex)
        {
            Note($"Could not start the boot monitor: {ex.Message}");
            return false;
        }
    }

    /// <summary>Entry point for the SYSTEM task's --boot-check.</summary>
    public static int RunBootCheck()
    {
        if (!ShouldStartHeadless(out var reason))
            return 0;
        return StartHeadless() ? 0 : 1;
    }

    public static void Note(string text)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            File.AppendAllText(
                Path.Combine(AppPaths.LogDir, "boot.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private const uint Synchronize = 0x00100000;
    private const int ErrorAccessDenied = 5;
    private const uint WaitObject0 = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
