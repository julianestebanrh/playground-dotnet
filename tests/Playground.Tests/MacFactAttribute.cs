using Xunit;

namespace Playground.Tests;

/// <summary>A test that needs macOS; reported as skipped elsewhere.</summary>
public sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute(string why)
    {
        if (!OperatingSystem.IsMacOS()) Skip = $"Only on macOS: {why}.";
    }
}
