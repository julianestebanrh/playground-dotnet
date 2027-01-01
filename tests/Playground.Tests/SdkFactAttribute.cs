using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public enum SdkNeed { Net10, Net10AsDefault, Net10AndOlder, Any, Net10AndShell, Net8 }

/// <summary>A test that builds with a real SDK: reported as skipped, never as passed, where the machine lacks it.</summary>
public sealed class SdkFactAttribute : FactAttribute
{
    public SdkFactAttribute(SdkNeed need = SdkNeed.Net10)
    {
        if (Unmet(need) is { } reason) Skip = reason;
    }

    /// <summary>Why this machine cannot run such a test, or null when it can.</summary>
    internal static string? Unmet(SdkNeed need)
    {
        var sdks = new SdkService();
        var installed = sdks.Installed();
        var net10 = installed.Any(s => s.Major >= FileApp.MinSdk);
        var (met, reason) = need switch
        {
            SdkNeed.Net10AsDefault => (sdks.Default()?.Major >= FileApp.MinSdk, "Needs the .NET 10 SDK or later as the default one."),
            SdkNeed.Any => (installed.Count > 0, "Needs a .NET SDK."),
            SdkNeed.Net8 => (installed.Any(s => s.Major < 9), "Needs the .NET 8 SDK or older."),
            SdkNeed.Net10AndOlder => (net10 && installed.Any(s => s.Major < FileApp.MinSdk), "Needs the .NET 10 SDK or later and an older one."),
            SdkNeed.Net10AndShell => (net10 && !OperatingSystem.IsWindows(), "Needs the .NET 10 SDK or later and a shell script for a stand-in dotnet."),
            _ => (net10, "Needs the .NET 10 SDK or later."),
        };
        return met ? null : reason;
    }
}

/// <summary>The same as <see cref="SdkFactAttribute"/>, for a theory.</summary>
public sealed class SdkTheoryAttribute : TheoryAttribute
{
    public SdkTheoryAttribute(SdkNeed need = SdkNeed.Net10)
    {
        if (SdkFactAttribute.Unmet(need) is { } reason) Skip = reason;
    }
}
