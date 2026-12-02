using System.Text.Json;

namespace UPSGuard.Core.Editor;

/// <summary>
/// The `--enable-autosave` helper: turn on after-delay auto-save in whichever
/// supported editor is installed. Files are patched textually so JSONC comments
/// and formatting survive.
/// </summary>
public static class AutoSave
{
    private static readonly (string Key, object Value)[] Keys =
    {
        ("files.autoSave", "afterDelay"),
        ("files.autoSaveDelay", 2000),
    };

    public static IReadOnlyList<string> Enable()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var report = new List<string>();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (var editor in new[] { "Code", "Code - Insiders", "Cursor", "VSCodium" })
        {
            var path = Path.Combine(appData, editor, "User", "settings.json");
            if (!Directory.Exists(Path.GetDirectoryName(path)))
                continue;
            var existed = File.Exists(path);
            var original = existed ? File.ReadAllText(path) : "";
            var (patched, added) = Patch(original);
            if (added.Count == 0)
            {
                report.Add($"{path}: already set");
                continue;
            }
            if (existed)
            {
                var backup = Path.Combine(Path.GetDirectoryName(path)!,
                    $"{Path.GetFileName(path)}.upsguard-{stamp}.bak");
                File.Copy(path, backup, overwrite: true);
                report.Add($"{path}: patched (backup {Path.GetFileName(backup)})");
            }
            else
            {
                report.Add($"{path}: created");
            }
            File.WriteAllText(path, patched);
        }
        if (report.Count == 0)
            report.Add("no supported editor settings found");
        return report;
    }

    private static (string Text, List<string> Added) Patch(string text)
    {
        var missing = Keys
            .Where(key => !text.Contains($"\"{key.Key}\"", StringComparison.Ordinal))
            .ToList();
        if (missing.Count == 0)
            return (text, new List<string>());

        var payload = string.Concat(missing.Select(key =>
            $"\n    {JsonSerializer.Serialize(key.Key)}: {JsonSerializer.Serialize(key.Value)},"));
        var brace = text.IndexOf('{');
        if (brace < 0)
            return ("{" + payload.TrimEnd(',') + "\n}\n", missing.Select(key => key.Key).ToList());
        var patched = text[..(brace + 1)] + payload + text[(brace + 1)..];
        return (patched, missing.Select(key => key.Key).ToList());
    }
}
