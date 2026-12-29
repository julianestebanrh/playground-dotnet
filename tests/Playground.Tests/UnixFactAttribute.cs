using Xunit;

namespace Playground.Tests;

/// <summary>A test that cannot run on Windows: reported there as skipped, never as passed.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute(string why)
    {
        if (OperatingSystem.IsWindows()) Skip = $"Not on Windows: {why}.";
    }
}
