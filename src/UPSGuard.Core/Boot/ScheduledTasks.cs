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
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int AccessDenied = unchecked((int)0x80070005);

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
            dynamic service = Connect();
            dynamic folder = service.GetFolder("\\");
            dynamic definition = service.NewTask(0);
            definition.XmlText = xml;
            folder.RegisterTaskDefinition(name, definition, TaskCreateOrUpdate,
                "SYSTEM", null, TaskLogonServiceAccount, null);
            Log.Info($"Installed the {name} scheduled task");
            return true;
        }
        catch (Exception ex)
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
            dynamic service = Connect();
            dynamic folder = service.GetFolder("\\");
            folder.DeleteTask(name, 0);
            Log.Info($"Removed the {name} scheduled task");
            return true;
        }
        catch (Exception ex) when (ex.HResult == FileNotFound)
        {
            return true; // already gone
        }
        catch (Exception ex)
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
            dynamic service = Connect();
            dynamic folder = service.GetFolder("\\");
            _ = folder.GetTask(name);
            return true;
        }
        catch (Exception ex) when (ex.HResult == FileNotFound)
        {
            return false;
        }
        catch (Exception ex) when (ex.HResult == AccessDenied)
        {
            // A SYSTEM task is not readable without elevation, but it does exist.
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not query the {name} task: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Connect to the local Task Scheduler. Calls are late-bound by name so we
    /// depend on the public COM surface instead of hand-rolled vtable layouts.
    /// </summary>
    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Task Scheduler is not available");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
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

    private static readonly Log Log = new();
}
