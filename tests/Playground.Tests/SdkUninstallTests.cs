using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Uninstall tests against a fake managed .NET root (no real SDK needed) under the test PG_HOME.</summary>
[Collection("dotnet root")] // swaps the managed runtime: nothing that launches dotnet may run beside it
public class SdkUninstallTests : IDisposable
{
    readonly SdkService sdks = new();
    readonly string root = Paths.DotnetRoot;

    public SdkUninstallTests() => Reset();
    public void Dispose() => Reset();

    void Reset()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
    }

    void Touch(string rel)
    {
        var p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "x");
    }

    /// <summary>Lays out an SDK the way dotnet-install does, bundling the given runtime.</summary>
    void AddSdk(string sdk, string runtime, string manifestBand)
    {
        if (!File.Exists(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))) Touch(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "sdk", sdk)).FullName, "Microsoft.NETCoreSdk.BundledVersions.props"),
            $"<Project><PropertyGroup><BundledNETCoreAppPackageVersion>{runtime}</BundledNETCoreAppPackageVersion></PropertyGroup></Project>");
        Touch($"shared/Microsoft.NETCore.App/{runtime}/a.dll");
        Touch($"shared/Microsoft.AspNetCore.App/{runtime}/a.dll");
        Touch($"packs/Microsoft.NETCore.App.Ref/{runtime}/a.dll");
        Touch($"templates/{runtime}/t.nupkg");
        Touch($"host/fxr/{runtime}/libhostfxr");
        Touch($"sdk-manifests/{manifestBand}/m/WorkloadManifest.json");
    }

    bool Exists(string rel) => Directory.Exists(Path.Combine(root, rel)) || File.Exists(Path.Combine(root, rel));

    [Fact]
    public void Removes_the_sdk_and_everything_only_it_needed()
    {
        AddSdk("10.0.301", "10.0.9", "10.0.300");
        AddSdk("9.0.307", "9.0.11", "9.0.300");

        sdks.Uninstall("10.0.301");

        Assert.False(Exists("sdk/10.0.301"));
        Assert.False(Exists("shared/Microsoft.NETCore.App/10.0.9"));
        Assert.False(Exists("shared/Microsoft.AspNetCore.App/10.0.9"));
        Assert.False(Exists("packs/Microsoft.NETCore.App.Ref/10.0.9"));
        Assert.False(Exists("templates/10.0.9"));
        Assert.False(Exists("host/fxr/10.0.9"));
        Assert.False(Exists("sdk-manifests/10.0.300"));

        Assert.True(Exists("sdk/9.0.307"));
        Assert.True(Exists("shared/Microsoft.NETCore.App/9.0.11"));
        Assert.True(Exists("packs/Microsoft.NETCore.App.Ref/9.0.11"));
        Assert.True(Exists("templates/9.0.11"));
        Assert.True(Exists("host/fxr/9.0.11"));
        Assert.True(Exists("sdk-manifests/9.0.300"));
    }

    [Fact]
    public void Keeps_the_runtime_and_manifests_another_sdk_still_uses()
    {
        AddSdk("10.0.301", "10.0.9", "10.0.300");
        AddSdk("10.0.350", "10.0.9", "10.0.300"); // same runtime, same feature band

        sdks.Uninstall("10.0.301");

        Assert.False(Exists("sdk/10.0.301"));
        Assert.True(Exists("sdk/10.0.350"));
        Assert.True(Exists("shared/Microsoft.NETCore.App/10.0.9"));
        Assert.True(Exists("templates/10.0.9"));
        Assert.True(Exists("sdk-manifests/10.0.300"));
    }

    [Fact]
    public void Removing_the_last_sdk_empties_the_private_folder()
    {
        AddSdk("10.0.301", "10.0.9", "10.0.300");

        sdks.Uninstall("10.0.301");

        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void Preview_sdk_takes_its_prerelease_manifest_folder_with_it()
    {
        AddSdk("11.0.100-preview.3.26207.106", "11.0.0-preview.3.26207.106", "11.0.100-preview.3");
        AddSdk("10.0.301", "10.0.9", "10.0.300");

        sdks.Uninstall("11.0.100-preview.3.26207.106");

        Assert.False(Exists("shared/Microsoft.NETCore.App/11.0.0-preview.3.26207.106"));
        Assert.False(Exists("sdk-manifests/11.0.100-preview.3"));
        Assert.True(Exists("shared/Microsoft.NETCore.App/10.0.9"));
        Assert.True(Exists("sdk-manifests/10.0.300"));
    }

    [Fact]
    public void Unknown_sdk_is_a_404_and_nothing_is_removed()
    {
        AddSdk("10.0.301", "10.0.9", "10.0.300");
        foreach (var bad in new[] { "10.0.999", "../sdk/10.0.301", "10.0.301/../../x", "" })
        {
            var ex = Assert.Throws<ApiException>(() => sdks.Uninstall(bad));
            Assert.Equal(404, ex.Status);
        }
        Assert.True(Exists("sdk/10.0.301"));
        Assert.True(Exists("shared/Microsoft.NETCore.App/10.0.9"));
    }

    [Fact]
    public void Unreadable_runtime_info_removes_only_the_sdk_folder()
    {
        AddSdk("10.0.301", "10.0.9", "10.0.300");
        AddSdk("9.0.307", "9.0.11", "9.0.300");
        File.Delete(Path.Combine(root, "sdk", "10.0.301", "Microsoft.NETCoreSdk.BundledVersions.props"));

        sdks.Uninstall("10.0.301");

        Assert.False(Exists("sdk/10.0.301"));
        Assert.True(Exists("shared/Microsoft.NETCore.App/10.0.9")); // unknown runtime: leave it rather than guess
        Assert.True(Exists("shared/Microsoft.NETCore.App/9.0.11"));
    }
}
