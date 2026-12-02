using System.Diagnostics;
using System.Text;
using UPSGuard.Core.Notify;

namespace UPSGuard.Core.Exec;

/// <summary>
/// Runs one command for an authenticated /run session. Native process API
/// only: cmd.exe is started directly (no helper scripts), output is captured
/// and the whole tree is killed at the timeout.
/// </summary>
public static class CommandRunner
{
    /// <summary>The Python build's safe subset: inspection only, no writes.</summary>
    public static readonly IReadOnlySet<string> ReadOnlySafe =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "arp", "driverquery", "fc", "find", "findstr", "getmac", "gpresult",
            "help", "hostname", "ipconfig", "nbtstat", "netstat", "nslookup",
            "openfiles", "pathping", "ping", "qprocess", "query", "qwinsta", "quser",
            "systeminfo", "tasklist", "tracert", "tree", "type", "ver", "vol", "where",
            "whoami", "comp",
        };

    public const int MaxOutput = 3500;

    public static bool IsReadOnly(string command)
    {
        var text = (command ?? "").Trim();
        if (text.Length == 0 || text.Contains('>') || text.Contains('<') || text.Contains('&'))
            return false;
        foreach (var segment in text.Split('|'))
        {
            var first = segment.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.ToLowerInvariant() ?? "";
            if (!ReadOnlySafe.Contains(first))
                return false;
        }
        return true;
    }

    public static (int Code, string Output) Run(string command, int timeoutSeconds = 60)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                    Arguments = "/d /s /c " + command,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
            };
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutSeconds * 1000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or
                                               System.ComponentModel.Win32Exception)
                {
                }
                return (-1, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult() +
                             $"\n[timed out after {timeoutSeconds}s]");
            }
            process.WaitForExit();
            return (process.ExitCode,
                stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is InvalidOperationException or
                                       System.ComponentModel.Win32Exception or IOException)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>Telegram HTML for one command, matching the Python build.</summary>
    public static string RunForTelegram(string command, bool readOnly)
    {
        if (readOnly && !IsReadOnly(command))
        {
            return "<b>Blocked:</b> exec read-only mode is ON - that command is " +
                   "not on the read-only list (or uses redirection/chaining).\n" +
                   "Allowed examples: ipconfig, ping, tasklist, netstat, " +
                   "systeminfo, qwinsta. Send /readonly off to allow writes.";
        }

        var (code, output) = Run(command);
        var text = (output ?? "").Trim();
        if (text.Length == 0)
            text = "(no output)";
        if (text.Length > MaxOutput)
            text = text[..MaxOutput] + "\n… (truncated)";
        return $"<pre>{Alert.EscapeHtml(text)}</pre>\n<i>exit code {code}</i>";
    }
}
