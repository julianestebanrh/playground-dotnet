using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public enum SdkNeed { Net10, Net10AsDefault, Net10AndOlder }

/// <summary>A test that builds with a real SDK: reported as skipped, never as passed, where the machine lacks it.</summary>
public sealed class SdkFactAttribute : FactAttribute
{
    public SdkFactAttribute(SdkNeed need = SdkNeed.Net10)
    {
        var sdks = new SdkService();
        var installed = sdks.Installed();
        var net10 = installed.Any(s => s.Major >= FileApp.MinSdk);
        var (met, reason) = need switch
        {
            SdkNeed.Net10AsDefault => (sdks.Default()?.Major >= FileApp.MinSdk, "Needs the .NET 10 SDK or later as the default one."),
            SdkNeed.Net10AndOlder => (net10 && installed.Any(s => s.Major < FileApp.MinSdk), "Needs the .NET 10 SDK or later and an older one."),
            _ => (net10, "Needs the .NET 10 SDK or later."),
        };
        if (!met) Skip = reason;
    }
}
