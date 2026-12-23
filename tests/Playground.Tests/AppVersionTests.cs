using System.Reflection;
using System.Reflection.Emit;
using Playground.App.Core;
using Xunit;

namespace Playground.Tests;

public sealed class AppVersionTests
{
    static Assembly Stamped(string informational)
    {
        var attribute = new CustomAttributeBuilder(typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!, [informational]);
        return AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Stamped"), AssemblyBuilderAccess.RunAndCollect, [attribute]);
    }

    [Theory]
    [InlineData("1.1.1", "1.1.1")]
    [InlineData("1.2.0-rc.1", "1.2.0-rc.1")]
    [InlineData("1.1.1+2cff6ea0f1", "1.1.1")] // the SDK appends the commit
    public void Reports_the_version_the_build_was_stamped_with(string stamped, string reported) =>
        Assert.Equal(reported, AppVersion.Of(Stamped(stamped)));
}
