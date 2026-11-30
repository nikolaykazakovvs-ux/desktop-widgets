using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Runtime.CompilerServices;

internal static class UpdateTestFaults
{
    [ModuleInitializer]
    internal static void Inject()
    {
        // This copy of the test executable stands in for a provider which has not answered yet.
        string slow = Environment.GetEnvironmentVariable("LIMITS_TEST_SLOW_PROVIDER");
        if (slow != null && Environment.GetCommandLineArgs().Contains("--input-format"))
        {
            File.WriteAllText(slow + ".started", Environment.ProcessId.ToString());
            for (int i = 0; i < 2000 && !File.Exists(slow + ".release"); i++) Thread.Sleep(100);
            Environment.Exit(0);
        }
        string fault = Environment.GetEnvironmentVariable("LIMITS_TEST_FAIL_ARGUMENT");
        if (fault != null && Environment.GetCommandLineArgs().Contains(fault)) Environment.Exit(42);
    }
}
