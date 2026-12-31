using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>
/// Language-service tests against a real project and the installed SDK (the same way the app uses them).
/// They return early on machines with no .NET SDK, because the service resolves references through `dotnet msbuild`.
/// </summary>
[Collection("dotnet root")] // loads real references, so it must not see the fake runtime of the uninstall tests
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

    public async Task InitializeAsync()
    {
        name = (await projects.CreateAsync("lang-tests", "hello", null, CancellationToken.None)).Name;
        await LoadReferences();
    }

    /// <summary>Waits for the references without the editor's time limit, so a test that asks once gets an answer on a slow machine.</summary>
    async Task LoadReferences()
    {
        await code.Open(name);
        Assert.Null(code.LoadError(name));
    }

    public Task DisposeAsync() => name.Length > 0 ? code.RemoveAsync(name, () => projects.Delete(name)) : Task.CompletedTask;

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

    [SdkFact(SdkNeed.Any)]
    public async Task Completes_bcl_members_with_the_replacement_span()
    {
        var text = "var xs = new List<int>();\nxs.Ad";
        var r = await Complete(text);
        Assert.Contains(r.Items, i => i.Label == "Add" && i.Kind == "method");
        Assert.Equal(text.Length - 2, r.Start); // the span covers the typed prefix "Ad"
        Assert.Equal(text.Length, r.End);
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Sees_the_injected_Pg_kit()
    {
        var r = await Complete("Pg.");
        Assert.Contains(r.Items, i => i.Label == "Bench");
        Assert.Contains(r.Items, i => i.Label == "Section");
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Sees_other_files_of_the_project_and_the_unsaved_buffer()
    {
        File.WriteAllText(Path.Combine(projects.Dir(name), "Helpers.cs"), "public static class Helpers { public static int Twice(int x) => x * 2; }\n");
        var r = await Complete("var n = Helpers.");
        Assert.Contains(r.Items, i => i.Label == "Twice");
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Resolves_documentation_for_an_item()
    {
        var r = await Complete("Console.WriteL");
        var idx = r.Items.FindIndex(i => i.Label == "WriteLine");
        Assert.True(idx >= 0);
        var d = await code.ResolveAsync(name, r.Rid, idx, CancellationToken.None);
        Assert.NotNull(d);
        Assert.Contains("WriteLine", d!.Detail);
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Reports_semantic_errors_once_and_nothing_for_clean_code()
    {
        var bad = await code.DiagnosticsAsync(name, "Program.cs", "int x = \"s\";\nint y = ;\n", CancellationToken.None);
        Assert.NotNull(bad);
        Assert.Contains(bad!, d => d.Code == "CS0029" && d.L1 == 1 && d.Sev == "error");
        Assert.Equal(bad!.Count, bad.Select(d => (d.Code, d.L1, d.C1)).Distinct().Count()); // no duplicates

        var clean = await code.DiagnosticsAsync(name, "Program.cs", "Console.WriteLine(1);\n", CancellationToken.None);
        Assert.Empty(clean!);
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Hover_shows_the_symbol_signature()
    {
        var text = "var s = string.Join(\",\", new[] { \"a\" });";
        var r = await code.HoverAsync(name, "Program.cs", text, text.IndexOf("Join", StringComparison.Ordinal) + 1, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Contains("Join", r!.Markdown);
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Signature_help_tracks_the_active_parameter()
    {
        var text = "Math.Max(1, ";
        var r = await code.SignatureAsync(name, "Program.cs", text, text.Length, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal(1, r!.ActiveParam);
        Assert.All(r.Signatures, s => Assert.Equal(2, s.Params.Count));
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Signature_help_gives_the_xml_docs_of_the_method_and_its_parameters_on_one_line()
    {
        var call = "C.Add(1, ";
        var text = call + """
            2);
            class C
            {
                /// <summary>
                /// Adds two
                /// numbers.
                /// </summary>
                /// <param name="a">The
                /// first one.</param>
                public static int Add(int a, int b) => a + b;
            }
            """;
        var r = await code.SignatureAsync(name, "Program.cs", text, call.Length, CancellationToken.None);
        var sig = Assert.Single(r!.Signatures);
        Assert.Equal("Adds two numbers.", sig.Doc);
        Assert.Equal(["The first one.", null], sig.Params.Select(p => p.Doc));
    }

    [SdkTheory(SdkNeed.Any)]
    [InlineData("Math.Max(1, ", "int Max(int val1, int val2)")]
    [InlineData("Math.Max(1.5, ", "double Max(double val1, double val2)")]
    [InlineData("Math.Max(1L, ", "long Max(long val1, long val2)")]
    [InlineData("Math.Max(2m, ", "decimal Max(decimal val1, decimal val2)")]
    [InlineData("Math.Max(", "byte Max(byte val1, byte val2)")] // nothing typed yet: the first overload is as good as any
    public async Task Signature_help_highlights_the_overload_that_fits_the_arguments_typed_so_far(string text, string expected)
    {
        var r = await code.SignatureAsync(name, "Program.cs", text, text.Length, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal(expected, r!.Signatures[r.Active].Label);
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Rejects_paths_outside_the_project_and_non_csharp_files()
    {
        foreach (var p in new[] { "../Program.cs", "/etc/passwd.cs", "notes.txt" })
        {
            var r = await code.CompleteAsync(name, p, "x", 1, null, CancellationToken.None);
            Assert.False(r.Ready);
        }
    }

    [SdkFact(SdkNeed.Any)]
    public async Task A_removal_that_fails_half_way_does_not_keep_what_was_loaded()
    {
        await Complete("//builds the workspace\n");

        await Assert.ThrowsAsync<IOException>(() => code.RemoveAsync(name, () =>
        {
            Directory.Delete(Path.Combine(projects.Dir(name), ".pg"), true); // gone before the delete gave up
            throw new IOException("in use");
        }));

        var r = await Complete("var xs = new List<int>();\nxs.Cou");
        Assert.Contains(r.Items, i => i.Label == "Count");
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Evicted_workspaces_are_rebuilt_on_the_next_request()
    {
        await Complete("//builds the workspace to evict\n");
        code.Evict(TimeSpan.Zero, keep: 0);
        var r = await Complete("var xs = new List<int>();\nxs.Cou");
        Assert.Contains(r.Items, i => i.Label == "Count");
    }

    static string Apply(string text, IEnumerable<TextEditDto> edits)
    {
        int Offset(int line, int col)
        {
            var at = 0;
            for (var l = 1; l < line; l++) at = text.IndexOf('\n', at) + 1;
            return at + col - 1;
        }
        foreach (var e in edits.OrderByDescending(e => Offset(e.L1, e.C1)))
        {
            var (from, to) = (Offset(e.L1, e.C1), Offset(e.L2, e.C2));
            text = text[..from] + e.Text + text[to..];
        }
        return text.ReplaceLineEndings("\n");
    }

    async Task<List<FixDto>> Fixes(string text, string at)
    {
        var offset = text.IndexOf(at, StringComparison.Ordinal);
        return await code.FixesAsync(name, "Program.cs", text, offset, offset + at.Length, CancellationToken.None) ?? [];
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Formats_the_document()
    {
        const string text = "class  A{void B( ){var x=1;}}\n";
        var edits = await code.FormatAsync(name, "Program.cs", text, CancellationToken.None);
        var formatted = Apply(text, edits!);
        Assert.Contains("class A", formatted);
        Assert.Contains("var x = 1;", formatted);
        Assert.Empty((await code.FormatAsync(name, "Program.cs", formatted, CancellationToken.None))!);
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Offers_to_add_the_missing_using()
    {
        const string text = "var sb = new StringBuilder();\nConsole.WriteLine(sb);\n";
        var fix = (await Fixes(text, "StringBuilder")).First(f => f.Title.Contains("using System.Text;"));
        Assert.Contains("using System.Text;\n", Apply(text, fix.Edits));
    }

    [SdkFact(SdkNeed.Any)]
    public async Task Offers_to_implement_an_interface()
    {
        const string text = "Console.WriteLine(1);\n\nclass C : IDisposable\n{\n}\n";
        var all = await Fixes(text, "IDisposable");
        var fix = all.FirstOrDefault(f => f.Title.Contains("Implement interface"));
        Assert.True(fix is not null, "offered: " + string.Join(" | ", all.Select(f => f.Title)));
        Assert.Contains("public void Dispose()", Apply(text, fix.Edits));
    }
}
