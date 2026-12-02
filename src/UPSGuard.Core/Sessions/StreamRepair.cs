using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace UPSGuard.Core.Sessions;

/// <summary>
/// Clears Sunshine helper processes that live outside the console session.
/// Native process/session APIs only - no PowerShell, no qwinsta, no taskkill.
/// </summary>
public static class StreamRepair
{
    public sealed record HelperInfo(int Pid, string Name, int Session);

    public static int? ConsoleSessionId()
    {
        var console = WTSGetActiveConsoleSessionId();
        if (console != uint.MaxValue)
            return (int)console;

        // Fallback: the session the Sunshine server itself runs in.
        foreach (var process in Process.GetProcessesByName("sunshine"))
        {
            try
            {
                return process.SessionId;
            }
            catch (InvalidOperationException)
            {
            }
        }
        return null;
    }

    public static IReadOnlyList<HelperInfo> MisplacedHelpers(int? consoleSession)
    {
        var helpers = new List<HelperInfo>();
        if (consoleSession is null)
            return helpers;

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var name = process.ProcessName;
                if (!name.StartsWith("sunshine", StringComparison.OrdinalIgnoreCase) ||
                    !name.Contains("helper", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (process.SessionId == consoleSession)
                    continue;
                helpers.Add(new HelperInfo(process.Id, name + ".exe", process.SessionId));
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
            }
            finally
            {
                process.Dispose();
            }
        }
        return helpers;
    }

    public sealed record KillResult(IReadOnlyList<HelperInfo> Found, IReadOnlyList<string> Errors)
    {
        public IReadOnlyList<HelperInfo> Killed =>
            Found.Where(helper => !Errors.Any(error => error.Contains($"pid {helper.Pid}"))).ToList();
    }

    public static KillResult KillMisplaced(int? consoleSession)
    {
        var found = MisplacedHelpers(consoleSession);
        var errors = new List<string>();
        foreach (var helper in found)
        {
            try
            {
                using var process = Process.GetProcessById(helper.Pid);
                process.Kill(true);
                process.WaitForExit(3000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                           System.ComponentModel.Win32Exception or NotSupportedException)
            {
                errors.Add($"pid {helper.Pid} ({helper.Name}): {ex.Message}");
            }
        }
        return new KillResult(found, errors);
    }

    /// <summary>Text for /streamfix, matching the Python build's wording.</summary>
    public static string RepairStreamsText(Func<IReadOnlyList<SessionInfo>>? sessions = null)
    {
        var console = ConsoleSessionId();
        if (console is null)
            return "No console session or sunshine.exe found - cannot tell which session is correct.";

        var found = MisplacedHelpers(console);
        if (found.Count == 0)
        {
            var note = "";
            if (sessions is not null)
            {
                var active = sessions().Count(session => session.IsActive && session.IsRdp);
                if (active > 0)
                    note = $" Note: {active} RDP session(s) still active - new helpers may spawn " +
                           "there again; /rdp disconnect closes them.";
            }
            return "All Sunshine helpers are in the console session - nothing to fix." + note;
        }

        var result = KillMisplaced(console);
        if (result.Killed.Count > 0 && result.Errors.Count == 0)
            return $"Killed {result.Killed.Count} misplaced helper(s): {Names(result.Killed)}. " +
                   "They will respawn in the console session on the next stream.";

        var summary = new StringBuilder();
        summary.Append($"Found {found.Count} misplaced helper(s) ({Names(found)})");
        if (result.Killed.Count > 0)
            summary.Append($", killed {result.Killed.Count}");
        if (result.Errors.Count > 0)
        {
            summary.Append(" - errors: ");
            summary.Append(string.Join("; ", result.Errors.Take(3)));
            if (result.Errors.Any(error => error.Contains("denied", StringComparison.OrdinalIgnoreCase)))
                summary.Append(" Direct kill was denied - run UPSGuard as admin.");
        }
        return summary.ToString() + ".";
    }

    public static string Names(IEnumerable<HelperInfo> helpers) =>
        string.Join(", ", helpers.Select(helper =>
            $"{helper.Name} (pid {helper.Pid}, session {helper.Session})"));

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
}
