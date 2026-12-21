using System.Runtime.CompilerServices;

namespace Playground.Tests;

/// <summary>Points PG_HOME at a throw-away folder before any test touches <c>Paths</c>, so tests never write into ~/PlaygroundDotNet.</summary>
static class TestEnv
{
    public static readonly string Home = Path.Combine(Path.GetTempPath(), "pg-tests-home-" + Guid.NewGuid().ToString("N")[..8]);

    [ModuleInitializer]
    internal static void Init()
    {
        Environment.SetEnvironmentVariable("PG_HOME", Home);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(Home, true); } catch { /* best effort */ } };
    }
}
