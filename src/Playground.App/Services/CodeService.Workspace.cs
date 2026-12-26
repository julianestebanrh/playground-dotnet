using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;

namespace Playground.App.Services;

/// <summary>The Roslyn workspace: kept in step with the files on disk and the editor buffer, and handed out as a session.</summary>
public sealed partial class CodeService
{
    static readonly Lazy<MefHostServices> Host = new(() =>
    {
        var names = new[] { "Microsoft.CodeAnalysis.Workspaces", "Microsoft.CodeAnalysis.CSharp.Workspaces", "Microsoft.CodeAnalysis.Features", "Microsoft.CodeAnalysis.CSharp.Features" };
        return MefHostServices.Create(names.Select(Assembly.Load));
    });

    const string GlobalUsingsPath = "/__playground/GlobalUsings.g.cs";

    /// <summary>For tests: runs when a request has its turn and is about to read the project folder.</summary>
    internal Action? BeforeSnapshot;

    /// <summary>Builds the current snapshot of the project (disk files + the editor buffer for <paramref name="path"/>). Caller holds the gate.</summary>
    Document? Sync(Ctx ctx, RefSet refs, string path, string text)
    {
        var dir = projects.Dir(ctx.Name);

        if (ctx.Ws is null || ctx.Pid is null || !ReferenceEquals(ctx.BuiltFor, refs))
        {
            ctx.BuiltFor = refs;
            ctx.Ws?.Dispose();
            ctx.Ws = new AdhocWorkspace(Host.Value);
            ctx.Docs.Clear();
            ctx.Pid = ProjectId.CreateNewId();
            var info = Microsoft.CodeAnalysis.ProjectInfo.Create(ctx.Pid, VersionStamp.Create(), ctx.Name, ctx.Name, LanguageNames.CSharp)
                .WithCompilationOptions(refs.Options).WithParseOptions(refs.Parse).WithMetadataReferences(refs.References);
            ctx.Ws.AddProject(info);
        }
        var ws = ctx.Ws;

        var wanted = new Dictionary<string, string>(StringComparer.Ordinal) { [GlobalUsingsPath] = refs.GlobalUsings };
        foreach (var rel in CsFiles(dir))
        {
            var full = Path.Combine(dir, rel);
            try
            {
                var fi = new FileInfo(full);
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint) || fi.Length > 2_000_000) continue; // never follow links
                if (!ctx.Disk.TryGetValue(rel, out var cached) || cached.Ticks != fi.LastWriteTimeUtc.Ticks || cached.Len != fi.Length)
                {
                    cached = (fi.LastWriteTimeUtc.Ticks, fi.Length, File.ReadAllText(full));
                    ctx.Disk[rel] = cached;
                }
                wanted[rel] = cached.Text;
            }
            catch (IOException) { /* being written; skip this round */ }
        }
        wanted[path] = text; // the buffer wins over the disk (and covers files not saved yet)

        var solution = ws.CurrentSolution;
        foreach (var (rel, id) in ctx.Docs.ToList())
            if (!wanted.ContainsKey(rel)) { solution = solution.RemoveDocument(id); ctx.Docs.Remove(rel); }
        foreach (var (rel, content) in wanted)
        {
            if (ctx.Docs.TryGetValue(rel, out var id))
            {
                var existing = solution.GetDocument(id);
                if (existing is not null && existing.TryGetText(out var old) && old.ToString() == content) continue;
                solution = solution.WithDocumentText(id, SourceText.From(content, Encoding.UTF8));
            }
            else
            {
                id = DocumentId.CreateNewId(ctx.Pid!);
                ctx.Docs[rel] = id;
                solution = solution.AddDocument(id, Path.GetFileName(rel), SourceText.From(content, Encoding.UTF8), filePath: rel == GlobalUsingsPath ? rel : Path.Combine(dir, rel));
            }
        }
        if (!ReferenceEquals(solution, ws.CurrentSolution)) ws.TryApplyChanges(solution);
        return ws.CurrentSolution.GetDocument(ctx.Docs[path]);
    }

    static IEnumerable<string> CsFiles(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(Path.Combine(dir, ".pg"), "*.cs", SearchOption.TopDirectoryOnly)) yield return ".pg/" + Path.GetFileName(f);
        // A file-based app compiles its entry file only, whatever else was left in the folder.
        if (ProjectService.IsSingleFile(dir)) { yield return FileApp.Entry; yield break; }
        foreach (var rel in Walk(dir, "")) yield return rel;

        static IEnumerable<string> Walk(string current, string rel)
        {
            foreach (var f in Directory.EnumerateFiles(current, "*.cs")) yield return rel + Path.GetFileName(f);
            foreach (var d in Directory.EnumerateDirectories(current))
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith('.') || n is "bin" or "obj" or "node_modules") continue;
                if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var x in Walk(d, rel + n + "/")) yield return x;
            }
        }
    }

    sealed record Session(Ctx Ctx, Document Doc, SourceText Text, int Position);

    /// <summary>Waits for the references (bounded) and takes the gate; returns null when the language service is not ready yet.</summary>
    async Task<Session?> BeginAsync(string project, string path, string text, int offset, CancellationToken ct)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.Contains("..") || Path.IsPathRooted(path)) return null;
        path = path.Replace('\\', '/');
        var ctx = Context(project);
        ctx.LastUsed = DateTime.UtcNow;
        EnsureSweeper();
        RefSet? refs;
        try { refs = await EnsureRefsAsync(ctx, ct).WaitAsync(TimeSpan.FromSeconds(4), ct); }
        catch (TimeoutException) { return null; }
        if (refs is null) return null;

        await ctx.Gate.WaitAsync(ct);
        try
        {
            if (ctx.Removing) { ctx.Gate.Release(); return null; } // asked for before the removal, its turn came after
            BeforeSnapshot?.Invoke();
            var doc = Sync(ctx, refs, path, text);
            if (doc is null) { ctx.Gate.Release(); return null; }
            var sourceText = await doc.GetTextAsync(ct);
            return new Session(ctx, doc, sourceText, Math.Clamp(offset, 0, sourceText.Length));
        }
        catch { ctx.Gate.Release(); throw; }
    }
}
