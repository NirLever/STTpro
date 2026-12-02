using System.Runtime.CompilerServices;

namespace STTpro.Core.Tests;

internal static class TestSetup
{
    // Runs before any test, so nothing a test logs ends up in the user's real sttpro.log.
    [ModuleInitializer]
    internal static void KeepLogsOutOfAppData() =>
        Environment.SetEnvironmentVariable("STTPRO_LOG_DIR", Path.Combine(Path.GetTempPath(), "sttpro-tests"));
}
