using System.Runtime.CompilerServices;

namespace Zion.AppGateway.Tests;

internal static class TestSetup
{
    // Every test gateway watches its config files. Linux allows 128 watchers per user by default,
    // shared with editors, so tests failed at random on a busy machine. Polling needs none.
    [ModuleInitializer]
    internal static void PollConfigFiles() =>
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");
}
