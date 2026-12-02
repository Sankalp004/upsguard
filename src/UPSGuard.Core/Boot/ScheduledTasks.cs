using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace UPSGuard.Core.Boot;

/// <summary>
/// Per-user "Start with Windows" through the Run key - the same value the
/// installer and the settings window manage.
/// </summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "UPSGuard";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            var value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                key?.SetValue(ValueName, LaunchCommand(), RegistryValueKind.String);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Error($"Could not update the Run key: {ex.Message}");
        }
    }

    public static string LaunchCommand()
    {
        var exe = Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
        return $"\"{exe}\" --tray";
    }

    private static readonly Log Log = new();
}

/// <summary>
/// Native Task Scheduler registration for the pre-sign-in boot monitor. The
/// task runs UPSGuard --boot-check five minutes after boot and every five
/// minutes after that; it starts a SYSTEM monitor only when no tray or boot
/// monitor owns the watcher. No PowerShell, no schtasks.exe.
/// </summary>
public static class ScheduledTasks
{
    public const string BootTaskName = "UPSGuard-Boot";
    public const string WatchdogTaskName = "UPSGuard-Watchdog";

    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonServiceAccount = 5;

    public static bool InstallBootTask(string? exePath = null, string? dataDir = null)
    {
        exePath ??= Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
        dataDir ??= AppPaths.DataDir;
        return InstallTask(BootTaskName, BuildTaskXml(exePath, dataDir,
            Path.GetDirectoryName(exePath)!));
    }

    public static bool InstallWatchdogTask(string? exePath = null, string? dataDir = null)
    {
        exePath ??= Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
        dataDir ??= AppPaths.DataDir;
        return InstallTask(WatchdogTaskName, BuildWatchdogXml(exePath, dataDir,
            Path.GetDirectoryName(exePath)!));
    }

    private static bool InstallTask(string name, string xml)
    {
        try
        {
            var service = Connect();
            var folder = service.GetFolder("\\");
            var definition = service.NewTask(0);
            definition.XmlText = xml;
            folder.RegisterTaskDefinition(name, definition, TaskCreateOrUpdate,
                "SYSTEM", null, TaskLogonServiceAccount, null);
            Log.Info($"Installed the {name} scheduled task");
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       FileNotFoundException)
        {
            Log.Error($"Could not install the {name} task: {ex.Message}");
            return false;
        }
    }

    public static bool RemoveBootTask() => RemoveTask(BootTaskName);

    public static bool RemoveWatchdogTask() => RemoveTask(WatchdogTaskName);

    /// <summary>Remove tasks the Python 1.2.x build could leave behind.</summary>
    public static void RemoveLegacyTasks()
    {
        RemoveTask("UPSGuard-StreamFix");
        RemoveTask("UPSGuard-AutoStart");
    }

    private static bool RemoveTask(string name)
    {
        try
        {
            Connect().GetFolder("\\").DeleteTask(name, 0);
            Log.Info($"Removed the {name} scheduled task");
            return true;
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070002)
        {
            return true; // already gone
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       FileNotFoundException)
        {
            Log.Error($"Could not remove the {name} task: {ex.Message}");
            return false;
        }
    }

    public static bool BootTaskExists() => TaskExists(BootTaskName);

    public static bool WatchdogTaskExists() => TaskExists(WatchdogTaskName);

    private static bool TaskExists(string name)
    {
        try
        {
            _ = Connect().GetFolder("\\").GetTask(name);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       FileNotFoundException)
        {
            return false;
        }
    }

    private static ITaskService Connect()
    {
        var service = (ITaskService)Activator.CreateInstance(
            Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Task Scheduler is not available"))!;
        service.Connect(Type.Missing, Type.Missing, Type.Missing, Type.Missing);
        return service;
    }

    public static string BuildWatchdogXml(string exePath, string dataDir, string workingDirectory) =>
        $"""
         <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
           <RegistrationInfo>
             <Author>UPSGuard</Author>
             <Description>Restarts UPSGuard when it has stopped but the user did not ask it to exit.</Description>
           </RegistrationInfo>
           <Triggers>
             <TimeTrigger>
               <StartBoundary>2026-01-01T00:00:00</StartBoundary>
               <Repetition>
                 <Interval>PT5M</Interval>
                 <StopAtDurationEnd>false</StopAtDurationEnd>
               </Repetition>
               <Enabled>true</Enabled>
             </TimeTrigger>
           </Triggers>
           <Principals>
             <Principal id="Author">
               <UserId>S-1-5-18</UserId>
               <RunLevel>HighestAvailable</RunLevel>
             </Principal>
           </Principals>
           <Settings>
             <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
             <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
             <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
             <AllowHardTerminate>false</AllowHardTerminate>
             <StartWhenAvailable>true</StartWhenAvailable>
             <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>
             <Enabled>true</Enabled>
             <Hidden>false</Hidden>
             <AllowStartOnDemand>true</AllowStartOnDemand>
           </Settings>
           <Actions Context="Author">
             <Exec>
               <Command>{SecurityElement.Escape(exePath)}</Command>
               <Arguments>--watchdog --data &quot;{SecurityElement.Escape(dataDir)}&quot;</Arguments>
               <WorkingDirectory>{SecurityElement.Escape(workingDirectory)}</WorkingDirectory>
             </Exec>
           </Actions>
         </Task>
         """;

    public static string BuildTaskXml(string exePath, string dataDir, string workingDirectory) =>
        $"""
         <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
           <RegistrationInfo>
             <Author>UPSGuard</Author>
             <Description>Watches mains power before sign-in and restarts the boot monitor when needed.</Description>
           </RegistrationInfo>
           <Triggers>
             <BootTrigger>
               <Repetition>
                 <Interval>PT5M</Interval>
                 <StopAtDurationEnd>false</StopAtDurationEnd>
               </Repetition>
               <Enabled>true</Enabled>
             </BootTrigger>
           </Triggers>
           <Principals>
             <Principal id="Author">
               <UserId>S-1-5-18</UserId>
               <RunLevel>HighestAvailable</RunLevel>
             </Principal>
           </Principals>
           <Settings>
             <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
             <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
             <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
             <AllowHardTerminate>false</AllowHardTerminate>
             <StartWhenAvailable>true</StartWhenAvailable>
             <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
             <Enabled>true</Enabled>
             <Hidden>false</Hidden>
             <AllowStartOnDemand>true</AllowStartOnDemand>
           </Settings>
           <Actions Context="Author">
             <Exec>
               <Command>{SecurityElement.Escape(exePath)}</Command>
               <Arguments>--boot-check --data &quot;{SecurityElement.Escape(dataDir)}&quot;</Arguments>
               <WorkingDirectory>{SecurityElement.Escape(workingDirectory)}</WorkingDirectory>
             </Exec>
           </Actions>
         </Task>
         """;

    [ComImport]
    [Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskService
    {
        [DispId(1)] ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);
        [DispId(2)] object GetRunningTasks(int flags);
        [DispId(3)] ITaskDefinition NewTask(uint flags);
        [DispId(4)] void Connect(
            [MarshalAs(UnmanagedType.Struct)] object? server,
            [MarshalAs(UnmanagedType.Struct)] object? user,
            [MarshalAs(UnmanagedType.Struct)] object? domain,
            [MarshalAs(UnmanagedType.Struct)] object? password);
        [DispId(5)] bool Connected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
        [DispId(6)] string TargetServer { [return: MarshalAs(UnmanagedType.BStr)] get; }
        [DispId(7)] string ConnectedUser { [return: MarshalAs(UnmanagedType.BStr)] get; }
        [DispId(8)] string ConnectedDomain { [return: MarshalAs(UnmanagedType.BStr)] get; }
        [DispId(9)] int HighestVersion { get; }
    }

    [ComImport]
    [Guid("8cfac062-a080-4c15-9a88-aa7c2af80dfc")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskFolder
    {
        [DispId(1)] string Name { [return: MarshalAs(UnmanagedType.BStr)] get; }
        [DispId(2)] string Path { [return: MarshalAs(UnmanagedType.BStr)] get; }
        [DispId(3)] ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);
        [DispId(4)] object GetFolders(int flags);
        [DispId(5)] object GetTask([MarshalAs(UnmanagedType.BStr)] string path);
        [DispId(6)] object GetTasks(int flags);
        [DispId(7)] object RegisterTaskDefinition(
            [MarshalAs(UnmanagedType.BStr)] string path,
            [MarshalAs(UnmanagedType.Interface)] ITaskDefinition definition,
            int flags,
            [MarshalAs(UnmanagedType.Struct)] object? userId,
            [MarshalAs(UnmanagedType.Struct)] object? password,
            int logonType,
            [MarshalAs(UnmanagedType.Struct)] object? sddl);
        [DispId(8)] void DeleteTask([MarshalAs(UnmanagedType.BStr)] string name, int flags);
    }

    [ComImport]
    [Guid("f5bc8fc5-536d-4f77-b852-fbc1356fdeb6")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskDefinition
    {
        [DispId(1)] object RegistrationInfo
        {
            [return: MarshalAs(UnmanagedType.Interface)] get;
            [param: MarshalAs(UnmanagedType.Interface)] set;
        }
        [DispId(2)] object Triggers
        {
            [return: MarshalAs(UnmanagedType.Interface)] get;
            [param: MarshalAs(UnmanagedType.Interface)] set;
        }
        [DispId(3)] object Settings
        {
            [return: MarshalAs(UnmanagedType.Interface)] get;
            [param: MarshalAs(UnmanagedType.Interface)] set;
        }
        [DispId(4)] string Data
        {
            [return: MarshalAs(UnmanagedType.BStr)] get;
            [param: MarshalAs(UnmanagedType.BStr)] set;
        }
        [DispId(5)] object Principal
        {
            [return: MarshalAs(UnmanagedType.Interface)] get;
            [param: MarshalAs(UnmanagedType.Interface)] set;
        }
        [DispId(6)] object Actions
        {
            [return: MarshalAs(UnmanagedType.Interface)] get;
            [param: MarshalAs(UnmanagedType.Interface)] set;
        }
        [DispId(7)] string XmlText
        {
            [return: MarshalAs(UnmanagedType.BStr)] get;
            [param: MarshalAs(UnmanagedType.BStr)] set;
        }
    }

    private static readonly Log Log = new();
}
