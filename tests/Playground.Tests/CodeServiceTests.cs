using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>
/// Language-service tests against a real project and the installed SDK (the same way the app uses them).
/// They return early on machines with no .NET SDK, because the service resolves references through `dotnet msbuild`.
/// </summary>
public class CodeServiceTests : IAsyncLifetime
{
    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly CodeService code;
    string name = "";

    public CodeServiceTests()
    {
        projects = new ProjectService(sdks, new NuGetService());
        code = new CodeService(projects, sdks);
    }

    bool HasSdk => sdks.Installed().Count > 0;

    public async Task InitializeAsync()
    {
        if (!HasSdk) return;
        name = (await projects.CreateAsync("lang-tests", "hello", null, CancellationToken.None)).Name;
    }

    public Task DisposeAsync()
    {
        if (name.Length > 0) { code.Forget(name); projects.Delete(name); }
        return Task.CompletedTask;
    }

    async Task<CompletionResult> Complete(string text, string? trigger = null)
    {
        for (var i = 0; i < 60; i++)
        {
            var r = await code.CompleteAsync(name, "Program.cs", text, text.Length, trigger, CancellationToken.None);
            if (r.Ready) return r;
            await Task.Delay(500);
        }
        throw new TimeoutException("The language service never became ready.");
    }

    [Fact]
    public async Task Completes_bcl_members_with_the_replacement_span()
    {
        if (!HasSdk) return;
        var text = "var xs = new List<int>();\nxs.Ad";
        var r = await Complete(text);
        Assert.Contains(r.Items, i => i.Label == "Add" && i.Kind == "method");
        Assert.Equal(text.Length - 2, r.Start); // the span covers the typed prefix "Ad"
        Assert.Equal(text.Length, r.End);
    }

    [Fact]
    public async Task Sees_the_injected_Pg_kit()
    {
        if (!HasSdk) return;
        var r = await Complete("Pg.");
        Assert.Contains(r.Items, i => i.Label == "Bench");
        Assert.Contains(r.Items, i => i.Label == "Section");
    }

    [Fact]
    public async Task Sees_other_files_of_the_project_and_the_unsaved_buffer()
    {
        if (!HasSdk) return;
        File.WriteAllText(Path.Combine(projects.Dir(name), "Helpers.cs"), "public static class Helpers { public static int Twice(int x) => x * 2; }\n");
        var r = await Complete("var n = Helpers.");
        Assert.Contains(r.Items, i => i.Label == "Twice");
    }

    [Fact]
    public async Task Resolves_documentation_for_an_item()
    {
        if (!HasSdk) return;
        var r = await Complete("Console.WriteL");
        var idx = r.Items.FindIndex(i => i.Label == "WriteLine");
        Assert.True(idx >= 0);
        var d = await code.ResolveAsync(name, r.Rid, idx, CancellationToken.None);
        Assert.NotNull(d);
        Assert.Contains("WriteLine", d!.Detail);
    }

    [Fact]
    public async Task Reports_semantic_errors_once_and_nothing_for_clean_code()
    {
        if (!HasSdk) return;
        await Complete("//warm up\n");
        var bad = await code.DiagnosticsAsync(name, "Program.cs", "int x = \"s\";\nint y = ;\n", CancellationToken.None);
        Assert.NotNull(bad);
        Assert.Contains(bad!, d => d.Code == "CS0029" && d.L1 == 1 && d.Sev == "error");
        Assert.Equal(bad!.Count, bad.Select(d => (d.Code, d.L1, d.C1)).Distinct().Count()); // no duplicates

        var clean = await code.DiagnosticsAsync(name, "Program.cs", "Console.WriteLine(1);\n", CancellationToken.None);
        Assert.Empty(clean!);
    }

    [Fact]
    public async Task Hover_shows_the_symbol_signature()
    {
        if (!HasSdk) return;
        await Complete("//warm up\n");
        var text = "var s = string.Join(\",\", new[] { \"a\" });";
        var r = await code.HoverAsync(name, "Program.cs", text, text.IndexOf("Join", StringComparison.Ordinal) + 1, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Contains("Join", r!.Markdown);
    }

    [Fact]
    public async Task Signature_help_tracks_the_active_parameter()
    {
        if (!HasSdk) return;
        await Complete("//warm up\n");
        var text = "Math.Max(1, ";
        var r = await code.SignatureAsync(name, "Program.cs", text, text.Length, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal(1, r!.ActiveParam);
        Assert.All(r.Signatures, s => Assert.Equal(2, s.Params.Count));
    }

    [Theory]
    [InlineData("Math.Max(1, ", "int Max(int val1, int val2)")]
    [InlineData("Math.Max(1.5, ", "double Max(double val1, double val2)")]
    [InlineData("Math.Max(1L, ", "long Max(long val1, long val2)")]
    [InlineData("Math.Max(2m, ", "decimal Max(decimal val1, decimal val2)")]
    [InlineData("Math.Max(", "byte Max(byte val1, byte val2)")] // nothing typed yet: the first overload is as good as any
    public async Task Signature_help_highlights_the_overload_that_fits_the_arguments_typed_so_far(string text, string expected)
    {
        if (!HasSdk) return;
        await Complete("//warm up\n");
        var r = await code.SignatureAsync(name, "Program.cs", text, text.Length, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal(expected, r!.Signatures[r.Active].Label);
    }

    [Fact]
    public async Task Rejects_paths_outside_the_project_and_non_csharp_files()
    {
        if (!HasSdk) return;
        foreach (var p in new[] { "../Program.cs", "/etc/passwd.cs", "notes.txt" })
        {
            var r = await code.CompleteAsync(name, p, "x", 1, null, CancellationToken.None);
            Assert.False(r.Ready);
        }
    }

    [Fact]
    public async Task Evicted_workspaces_are_rebuilt_on_the_next_request()
    {
        if (!HasSdk) return;
        await Complete("//warm up\n");
        code.Evict(TimeSpan.Zero, keep: 0);
        var r = await Complete("var xs = new List<int>();\nxs.Cou");
        Assert.Contains(r.Items, i => i.Label == "Count");
    }
}
