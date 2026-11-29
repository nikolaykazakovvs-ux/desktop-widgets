using System;
using System.IO;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class DesktopStartupTests
{
    [Fact]
    public void UiFailureKeepsItsOriginalStackInTheLogAndEscapesTheDesktopLifetime()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var cause = new InvalidOperationException("dispatcher fixture");
            void FailInsideDispatcher() => throw cause;
            var thrown = Assert.Throws<InvalidOperationException>(() => Program.RunDesktop(new FileLog(profile.FullName), FailInsideDispatcher));
            Assert.Same(cause, thrown);
            var log = File.ReadAllText(Path.Combine(profile.FullName, "widget.log"));
            Assert.Contains("InvalidOperationException: dispatcher fixture", log);
            Assert.Contains(nameof(FailInsideDispatcher), log);
            Assert.Contains(nameof(FailInsideDispatcher), thrown.StackTrace);
        }
        finally { profile.Delete(true); }
    }
}
