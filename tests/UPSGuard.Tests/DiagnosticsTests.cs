using System.IO.Compression;
using UPSGuard.Core;
using UPSGuard.Core.Config;
using UPSGuard.Core.Diagnostics;

namespace UPSGuard.Tests;

public class DiagnosticsTests
{
    private const string SecretConfig = """
    {
      "plug": {
        "host": "192.168.1.3",
        "mac": "d4:d6:df:bf:45:6b",
        "macs": { "192.168.1.3": "d4:d6:df:bf:45:6b" },
        "labels": { "d4:d6:df:bf:45:6b": "16A sensor" }
      },
      "notify": {
        "channels": {
          "telegram": {
            "bot_token": "123456:AAH-secret-token",
            "chat_id": "123456789",
            "owner_id": "987654321",
            "exec_password": "hunter2",
            "exec_admin_password": "admin-secret",
            "users": { "555666777": { "rights": ["view"] } }
          },
          "ntfy": { "server": "https://user:ntfy-pass@ntfy.example.com", "topic": "private-topic-name" },
          "webhook": { "url": "https://discord.com/api/webhooks/secret" },
          "email": {
            "username": "me@example.com",
            "password": "mail-password",
            "from": "me@example.com",
            "to": "you@example.com"
          }
        }
      }
    }
    """;

    [Fact]
    public void Redaction_removes_every_secret_but_keeps_the_shape()
    {
        var redacted = DiagnosticsBundle.RedactConfig(SecretConfig);

        Assert.DoesNotContain("AAH-secret-token", redacted);
        Assert.DoesNotContain("hunter2", redacted);
        Assert.DoesNotContain("admin-secret", redacted);
        Assert.DoesNotContain("private-topic-name", redacted);
        Assert.DoesNotContain("ntfy-pass", redacted);
        Assert.DoesNotContain("ntfy.example.com", redacted);
        Assert.DoesNotContain("discord.com/api/webhooks/secret", redacted);
        Assert.DoesNotContain("mail-password", redacted);
        Assert.DoesNotContain("123456789", redacted);
        Assert.DoesNotContain("987654321", redacted);
        Assert.DoesNotContain("555666777", redacted);
        Assert.DoesNotContain("d4:d6:df:bf:45:6b", redacted);

        Assert.Contains("***redacted***", redacted);
        Assert.Contains("192.168.1.3", redacted);
        Assert.Contains("16A sensor", redacted);
        Assert.Contains("m***@example.com", redacted);
        Assert.Contains("***6789", redacted);
    }

    [Fact]
    public void Broken_config_json_is_reported_not_thrown()
    {
        var redacted = DiagnosticsBundle.RedactConfig("{ not json");

        Assert.Contains("could not be parsed", redacted);
    }

    [Fact]
    public void Mac_addresses_are_masked_in_free_text()
    {
        var text = DiagnosticsBundle.RedactText(
            "UP (tcp 80, icmp, mac d4:d6:df:bf:45:6b) and D4-D6-DF-BF-45-6B");

        Assert.DoesNotContain("d4:d6:df:bf:45:6b", text);
        Assert.DoesNotContain("D4-D6-DF-BF-45-6B", text);
        Assert.Contains("**:**:**:**:**:6b", text);
    }

    [Fact]
    public async Task Bundle_contains_a_summary_a_masked_config_and_logs()
    {
        var target = Path.Combine(Path.GetTempPath(),
            $"UPSGuard-diagnostics-{Guid.NewGuid():N}.zip");
        var logPath = Path.Combine(Path.GetTempPath(),
            $"upsguard-diag-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllLines(logPath, new[]
            {
                "2026-12-03 10:00:00  INFO   monitoring started",
                "2026-12-03 10:01:00  WARN   sensor did not answer",
                "2026-12-03 10:02:00  INFO   sensor mac d4:d6:df:bf:45:6b came back",
            });
            var config = new AppConfig { Plug = { Host = "" } };
            var path = await DiagnosticsBundle.CreateAsync(
                config, new Log(logPath), target);

            Assert.True(File.Exists(path));
            using var archive = ZipFile.OpenRead(path);
            var names = archive.Entries.Select(entry => entry.FullName).ToList();
            Assert.Contains("summary.txt", names);
            Assert.Contains("config.redacted.json", names);
            Assert.Contains("logs/upsguard.log", names);

            using var reader = new StreamReader(
                archive.GetEntry("summary.txt")!.Open());
            var summary = reader.ReadToEnd();
            Assert.Contains($"Version:        {AppPaths.AppVersion}", summary);
            Assert.Contains("No sensor address is configured", summary);

            using var logReader = new StreamReader(
                archive.GetEntry("logs/upsguard.log")!.Open());
            var logText = logReader.ReadToEnd();
            Assert.Contains("monitoring started", logText);
            Assert.DoesNotContain("d4:d6:df:bf:45:6b", logText);
            Assert.Contains("**:**:**:**:**:6b", logText);
        }
        finally
        {
            if (File.Exists(target))
                File.Delete(target);
            if (File.Exists(logPath))
                File.Delete(logPath);
        }
    }
}
