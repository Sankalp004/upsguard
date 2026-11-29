using System.Runtime.CompilerServices;
using UPSGuard.Core;

namespace UPSGuard.Tests;

internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void Initialise()
    {
        var dir = Path.Combine(Path.GetTempPath(), "upsguard-cs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("UPSGUARD_DATA", dir);
        _ = AppPaths.DataDir;
    }
}
