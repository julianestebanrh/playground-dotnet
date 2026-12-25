using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed record CompletionItemDto(string Label, string Kind, string? Insert, string? Filter, string? Sort, bool? Pre, string? Detail, string? Suffix);
public sealed record CompletionResult(bool Ready, int Rid, int Start, int End, List<CompletionItemDto> Items);
public sealed record ResolvedItem(string? Detail, string? Documentation);
public sealed record HoverResult(int Start, int End, string Markdown);
public sealed record DiagnosticDto(string Sev, string Code, string Msg, int L1, int C1, int L2, int C2);
public sealed record ParamDto(string Label, string? Doc);
public sealed record SignatureDto(string Label, string? Doc, List<ParamDto> Params);
public sealed record SignatureResult(List<SignatureDto> Signatures, int Active, int ActiveParam);

/// <summary>
/// C# language services (completion, hover, signature help, diagnostics) over an in-process Roslyn workspace.
/// One workspace per project, fed with the project's real references (resolved by MSBuild from the pinned SDK, so
/// NuGet packages and the Kit are visible) and the files on disk, with the editor buffer overlaid. User code is never executed.
/// </summary>
public sealed partial class CodeService(ProjectService projects, SdkService sdks)
{
    static readonly Lazy<MefHostServices> Host = new(() =>
    {
        var names = new[] { "Microsoft.CodeAnalysis.Workspaces", "Microsoft.CodeAnalysis.CSharp.Workspaces", "Microsoft.CodeAnalysis.Features", "Microsoft.CodeAnalysis.CSharp.Features" };
        return MefHostServices.Create(names.Select(Assembly.Load));
    });

    /// <summary>Reference assemblies are shared between projects (the same reference pack backs most of them).</summary>
    static readonly ConcurrentDictionary<(string Path, long Ticks), MetadataReference> RefCache = new();

    sealed class Ctx(string name)
    {
        public readonly string Name = name;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Task<RefSet?>? Loading;
        public Task Loads = Task.CompletedTask; // every load started since the last stop, superseded or finished ones too
        public CancellationTokenSource LoadStop = new(); // cancels all of them
        public bool Removing; // the project is being deleted: nothing may load it again
        public string Key = "";
        public bool Restoring; // the load for Key runs a restore, so the assets file changes under it
        public AdhocWorkspace? Ws;
        public ProjectId? Pid;
        public RefSet? Refs;
        public RefSet? BuiltFor; // the reference set the current workspace was created with
        public readonly Dictionary<string, DocumentId> Docs = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (long Ticks, long Len, string Text)> Disk = new(StringComparer.Ordinal);
        public int Rid;
        public CompletionList? LastList;
        public Document? LastDoc;
        public string? Error;
        public DateTime LastUsed = DateTime.UtcNow;
        public DateTime FailedAt; // a failed load is not retried on every keystroke
    }

    sealed record RefSet(ImmutableArray<MetadataReference> References, CSharpParseOptions Parse, CSharpCompilationOptions Options, string GlobalUsings);

    readonly ConcurrentDictionary<string, Ctx> contexts = new(StringComparer.OrdinalIgnoreCase);

    // A Roslyn workspace for a project with EF Core is a few hundred MB, so idle ones are dropped (the next request rebuilds it).
    const int MaxLiveWorkspaces = 2;
    static readonly TimeSpan IdleAfter = int.TryParse(Environment.GetEnvironmentVariable("PG_CODE_IDLE_SECONDS"), out var sec) && sec > 0 ? TimeSpan.FromSeconds(sec) : TimeSpan.FromMinutes(8);
    Timer? sweeper;

    void EnsureSweeper() => sweeper ??= new Timer(_ => Evict(IdleAfter, MaxLiveWorkspaces), null, SweepEvery, SweepEvery);
    static readonly TimeSpan SweepEvery = IdleAfter < TimeSpan.FromMinutes(2) ? TimeSpan.FromSeconds(Math.Max(1, IdleAfter.TotalSeconds / 2)) : TimeSpan.FromMinutes(1);

    /// <summary>Disposes workspaces idle for <paramref name="idle"/>, and the least recently used beyond <paramref name="keep"/>. Busy ones are skipped.</summary>
    internal void Evict(TimeSpan idle, int keep)
    {
        var live = contexts.Values.Where(c => c.Ws is not null).OrderByDescending(c => c.LastUsed).ToList();
        var dropped = false;
        for (var i = 0; i < live.Count; i++)
        {
            var c = live[i];
            if (i < keep && DateTime.UtcNow - c.LastUsed < idle) continue;
            if (!c.Gate.Wait(0)) continue;
            try
            {
                c.Ws?.Dispose();
                c.Ws = null; c.Pid = null; c.BuiltFor = null; c.LastList = null; c.LastDoc = null;
                c.Docs.Clear(); c.Disk.Clear();
                dropped = true;
            }
            finally { c.Gate.Release(); }
        }
        if (dropped) { GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true); }
    }


    const string GlobalUsingsPath = "/__playground/GlobalUsings.g.cs";

    // ───────────────────────────── lifecycle ─────────────────────────────

    /// <summary>Why the last load of the project's references gave up, or null.</summary>
    internal string? LoadError(string project) => contexts.TryGetValue(project, out var ctx) ? ctx.Error : null;

    /// <summary>A restore that cannot finish must not hold up the builds queued behind it for ever.</summary>
    internal TimeSpan LoadTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Starts (or reuses) the background load of the project's references and warms Roslyn up. Returns that load, unawaited.</summary>
    /// <param name="ct">Stops the load, whoever started it; the returned task then ends once its processes are gone.</param>
    public Task Open(string project, CancellationToken ct = default)
    {
        var ctx = Context(project);
        ctx.LastUsed = DateTime.UtcNow;
        EnsureSweeper();
        return OpenAsync(ctx, ct);
    }

    async Task OpenAsync(Ctx ctx, CancellationToken ct)
    {
        var load = EnsureRefsAsync(ctx, CancellationToken.None);
        var stopped = Task.CompletedTask;
        using (ct.Register(() => stopped = StopLoads(ctx))) // leaving the block waits for a stop in progress
            await load;
        await stopped;
    }

    /// <summary>Stops the loads running now and returns them: whoever waits must not wait for one started afterwards.</summary>
    static Task StopLoads(Ctx ctx)
    {
        CancellationTokenSource stop;
        Task stopped;
        lock (ctx)
        {
            (stop, stopped) = (ctx.LoadStop, ctx.Loads);
            (ctx.LoadStop, ctx.Loads) = (new(), Task.CompletedTask);
            ctx.Key = ""; // a stopped load says nothing about the project: the next request loads again
        }
        stop.Cancel();
        return stopped;
    }

    /// <summary>
    /// Stops the project's loads, runs <paramref name="remove"/> once their processes are gone, and drops what was
    /// kept about it. No load starts in between, so none is left working in a folder that is no longer there.
    /// </summary>
    public async Task RemoveAsync(string project, Action remove)
    {
        var ctx = Context(project);
        lock (ctx) ctx.Removing = true;
        try
        {
            await StopLoads(ctx);
            remove();
        }
        finally { contexts.TryRemove(project, out _); } // also when it failed: the next request starts over
    }

    Ctx Context(string project)
    {
        projects.Dir(project); // validates the name
        return contexts.GetOrAdd(project, p => new Ctx(p));
    }

    async Task<RefSet?> EnsureRefsAsync(Ctx ctx, CancellationToken ct)
    {
        var dir = projects.Dir(ctx.Name);
        if (!File.Exists(ProjectService.BuildFile(dir))) return null;
        var info = projects.Get(ctx.Name);
        var sdk = sdks.Resolve(info.Sdk);

        Task<RefSet?> task;
        lock (ctx)
        {
            if (ctx.Removing) return null;
            // A file-based app is defined by the managed props, brought up to date with the "#:" lines here.
            // Under the lock, so that nothing is written into a project that is being deleted.
            if (ProjectService.IsSingleFile(dir)) projects.EnsureKit(dir);
            var definition = ProjectService.DefinitionFile(dir);
            var assets = ProjectService.AssetsFile(dir, sdk.Major);
            var inputs = $"{sdk.Version}|{File.GetLastWriteTimeUtc(definition).Ticks}";
            var key = CacheKey(inputs, assets); // read under the lock: a load that restores moves ctx.Key to it
            // The assets file a running restore writes is that load's own doing: no reason to start another one.
            if (ctx.Restoring && ctx.Loading is { IsCompleted: false } && ctx.Key.StartsWith(inputs + "|", StringComparison.Ordinal)) key = ctx.Key;
            if (ctx.Refs is not null && ctx.Key == key) return ctx.Refs;
            if (ctx.Loading is { IsCompleted: false } running && ctx.Key == key) task = running;
            else if (ctx.Key == key && ctx.Refs is null && ctx.Loading is not null && DateTime.UtcNow - ctx.FailedAt < TimeSpan.FromSeconds(20)) return null;
            else
            {
                ctx.Key = key;
                ctx.Restoring = !File.Exists(assets) || File.GetLastWriteTimeUtc(assets) < File.GetLastWriteTimeUtc(definition);
                ctx.Loading = task = LoadRefsAsync(ctx, key, inputs, ctx.Restoring, dir, assets, sdk, ctx.LoadStop.Token);
                ctx.Loads = Task.WhenAll(ctx.Loads, task);
            }
        }
        return await task.WaitAsync(ct);
    }

    static string CacheKey(string inputs, string assets) => $"{inputs}|{(File.Exists(assets) ? File.GetLastWriteTimeUtc(assets).Ticks : 0)}";

    async Task<RefSet?> LoadRefsAsync(Ctx ctx, string key, string inputs, bool restore, string dir, string assets, SdkInfo sdk, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(LoadTimeout);
        try
        {
            projects.EnsureKit(dir);
            var env = new Dictionary<string, string?> { ["DOTNET_ROOT"] = sdk.Root, ["DOTNET_MULTILEVEL_LOOKUP"] = "0" };

            // A cancelled process only returns a failing exit code, so the token is checked on both sides of it.
            async Task<(int Code, string Output)> Dotnet(string[] args, TimeSpan timeout)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var result = await Proc.Capture(sdk.Dotnet, args, dir, env, timeout, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }

            var cacheKey = key; // what the result is kept under
            if (restore)
            {
                var (rc, _) = await Dotnet(ProjectService.RestoreArgs(dir), TimeSpan.FromMinutes(5));
                if (rc != 0) { ctx.Error = "restore failed"; ctx.FailedAt = DateTime.UtcNow; return null; }
                cacheKey = CacheKey(inputs, assets); // read now, so that a change made while msbuild runs is still noticed
            }

            var single = ProjectService.IsSingleFile(dir);
            // "dotnet msbuild" cannot read a file-based app; "dotnet build" can run the same targets on it.
            string[] evaluate = single
                ? ["build", .. ProjectService.BuildFileArgs(dir), "--no-restore"]
                : ["msbuild", .. ProjectService.BuildFileArgs(dir), "-nologo"];
            var (code, output) = await Dotnet(
            [
                .. evaluate, "-t:ResolveAssemblyReferences;FindReferenceAssembliesForReferences",
                "-getItem:ReferencePathWithRefAssemblies", "-getItem:Using",
                "-getProperty:LangVersion", "-getProperty:DefineConstants", "-getProperty:Nullable", "-getProperty:OutputType", "-getProperty:AllowUnsafeBlocks",
            ], TimeSpan.FromMinutes(2));
            var start = output.IndexOf('{');
            var end = output.LastIndexOf('}');
            if (code != 0 || start < 0 || end < start) { ctx.Error = "could not resolve references"; ctx.FailedAt = DateTime.UtcNow; return null; }

            using var doc = JsonDocument.Parse(output[start..(end + 1)]);
            var items = doc.RootElement.GetProperty("Items");
            var props = doc.RootElement.GetProperty("Properties");
            string Prop(string n) => props.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";

            var refs = ImmutableArray.CreateBuilder<MetadataReference>();
            foreach (var r in items.GetProperty("ReferencePathWithRefAssemblies").EnumerateArray())
            {
                var path = r.GetProperty("FullPath").GetString();
                if (path is not null && File.Exists(path)) refs.Add(ReferenceFor(path));
            }

            var usings = new StringBuilder();
            if (items.TryGetProperty("Using", out var us))
                foreach (var u in us.EnumerateArray())
                {
                    var id = u.GetProperty("Identity").GetString();
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var alias = u.TryGetProperty("Alias", out var a) ? a.GetString() : null;
                    var isStatic = u.TryGetProperty("Static", out var s) && string.Equals(s.GetString(), "true", StringComparison.OrdinalIgnoreCase);
                    usings.Append("global using ");
                    if (isStatic) usings.Append("static ");
                    if (!string.IsNullOrEmpty(alias)) usings.Append(alias).Append(" = ");
                    usings.Append("global::").Append(id).Append(";\n");
                }

            var lang = LanguageVersion.Default;
            var lv = Prop("LangVersion");
            if (lv.Length > 0 && !LanguageVersionFacts.TryParse(lv, out lang)) lang = LanguageVersion.Latest;
            var constants = Prop("DefineConstants").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
            var nullable = string.Equals(Prop("Nullable"), "enable", StringComparison.OrdinalIgnoreCase) ? NullableContextOptions.Enable : NullableContextOptions.Disable;
            var kind = Prop("OutputType") is "Library" ? OutputKind.DynamicallyLinkedLibrary : OutputKind.ConsoleApplication;

            var parse = new CSharpParseOptions(lang, DocumentationMode.Parse, SourceCodeKind.Regular, constants);
            if (single) parse = parse.WithFeatures([new("FileBasedProgram", "true")]); // else "#:" lines are errors
            var options = new CSharpCompilationOptions(kind, nullableContextOptions: nullable,
                allowUnsafe: string.Equals(Prop("AllowUnsafeBlocks"), "true", StringComparison.OrdinalIgnoreCase));

            var set = new RefSet(refs.ToImmutable(), parse, options, usings.ToString());
            // Unless a newer load superseded this one. Only a success moves the key: a failed load is retried as before.
            lock (ctx) { if (ctx.Key == key) { ctx.Key = cacheKey; ctx.Refs = set; ctx.Error = null; } }
            return set;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            ctx.Error = deadline.IsCancellationRequested ? "loading the references timed out" : ex.Message;
            ctx.FailedAt = DateTime.UtcNow;
            return null;
        }
    }

    static MetadataReference ReferenceFor(string path)
    {
        var ticks = File.GetLastWriteTimeUtc(path).Ticks;
        return RefCache.GetOrAdd((path, ticks), static k =>
        {
            var xml = Path.ChangeExtension(k.Path, ".xml");
            var docs = File.Exists(xml) ? XmlDocumentationProvider.CreateFromFile(xml) : DocumentationProvider.Default;
            return MetadataReference.CreateFromFile(k.Path, documentation: docs);
        });
    }

    // ───────────────────────────── workspace sync ─────────────────────────────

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
            var doc = Sync(ctx, refs, path, text);
            if (doc is null) { ctx.Gate.Release(); return null; }
            var sourceText = await doc.GetTextAsync(ct);
            return new Session(ctx, doc, sourceText, Math.Clamp(offset, 0, sourceText.Length));
        }
        catch { ctx.Gate.Release(); throw; }
    }

    // ───────────────────────────── completion ─────────────────────────────

    public async Task<CompletionResult> CompleteAsync(string project, string path, string text, int offset, string? triggerChar, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, offset, ct);
        if (s is null) return new CompletionResult(false, 0, 0, 0, []);
        try
        {
            var service = CompletionService.GetService(s.Doc);
            if (service is null) return new CompletionResult(false, 0, 0, 0, []);
            var trigger = triggerChar is { Length: 1 } ? CompletionTrigger.CreateInsertionTrigger(triggerChar[0]) : CompletionTrigger.Invoke;
            var list = await service.GetCompletionsAsync(s.Doc, s.Position, trigger, cancellationToken: ct);
            if (list.ItemsList.Count == 0) return new CompletionResult(true, 0, s.Position, s.Position, []);

            s.Ctx.LastList = list;
            s.Ctx.LastDoc = s.Doc;
            var rid = ++s.Ctx.Rid;
            var items = new List<CompletionItemDto>(list.ItemsList.Count);
            foreach (var item in list.ItemsList)
            {
                var insert = item.Properties.TryGetValue("InsertionText", out var ins) && ins != item.DisplayText ? ins : null;
                items.Add(new CompletionItemDto(
                    item.DisplayText,
                    KindOf(item.Tags),
                    insert,
                    item.FilterText != item.DisplayText ? item.FilterText : null,
                    item.SortText != item.DisplayText ? item.SortText : null,
                    item.Rules.MatchPriority == MatchPriority.Preselect ? true : null,
                    string.IsNullOrEmpty(item.InlineDescription) ? null : item.InlineDescription,
                    string.IsNullOrEmpty(item.DisplayTextSuffix) ? null : item.DisplayTextSuffix));
            }
            return new CompletionResult(true, rid, list.Span.Start, list.Span.End, items);
        }
        finally { s.Ctx.Gate.Release(); }
    }

    /// <summary>Lazily fetches the documentation of one item of the last completion list.</summary>
    public async Task<ResolvedItem?> ResolveAsync(string project, int rid, int index, CancellationToken ct)
    {
        var ctx = Context(project);
        await ctx.Gate.WaitAsync(ct);
        try
        {
            if (ctx.Rid != rid || ctx.LastList is null || ctx.LastDoc is null || index < 0 || index >= ctx.LastList.ItemsList.Count) return null;
            var service = CompletionService.GetService(ctx.LastDoc);
            if (service is null) return null;
            var d = await service.GetDescriptionAsync(ctx.LastDoc, ctx.LastList.ItemsList[index], ct);
            var textDesc = d?.Text;
            if (string.IsNullOrWhiteSpace(textDesc)) return null;
            var nl = textDesc.IndexOf('\n');
            return nl < 0 ? new ResolvedItem(textDesc.Trim(), null) : new ResolvedItem(textDesc[..nl].Trim(), textDesc[(nl + 1)..].Trim());
        }
        finally { ctx.Gate.Release(); }
    }

    static string KindOf(ImmutableArray<string> tags)
    {
        foreach (var t in tags)
        {
            switch (t)
            {
                case WellKnownTags.Method or WellKnownTags.ExtensionMethod: return "method";
                case WellKnownTags.Class or WellKnownTags.Delegate: return "class";
                case WellKnownTags.Structure: return "struct";
                case WellKnownTags.Interface: return "interface";
                case WellKnownTags.Enum: return "enum";
                case WellKnownTags.EnumMember: return "enummember";
                case WellKnownTags.Property: return "property";
                case WellKnownTags.Field: return "field";
                case WellKnownTags.Constant: return "constant";
                case WellKnownTags.Event: return "event";
                case WellKnownTags.Local or WellKnownTags.Parameter or WellKnownTags.RangeVariable: return "variable";
                case WellKnownTags.Keyword: return "keyword";
                case WellKnownTags.Namespace or WellKnownTags.Module: return "module";
                case WellKnownTags.TypeParameter: return "typeparameter";
                case WellKnownTags.Snippet: return "snippet";
            }
        }
        return "text";
    }

    // ───────────────────────────── hover ─────────────────────────────

    public async Task<HoverResult?> HoverAsync(string project, string path, string text, int offset, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, offset, ct);
        if (s is null) return null;
        try
        {
            var service = QuickInfoService.GetService(s.Doc);
            if (service is null) return null;
            var qi = await service.GetQuickInfoAsync(s.Doc, s.Position, ct);
            if (qi is null) return null;

            var md = new StringBuilder();
            foreach (var section in qi.Sections)
            {
                var t = section.Text;
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (section.Kind == QuickInfoSectionKinds.Description) md.Append("```csharp\n").Append(t.Trim()).Append("\n```\n");
                else md.Append(t.Trim()).Append("\n\n");
            }
            return md.Length == 0 ? null : new HoverResult(qi.Span.Start, qi.Span.End, md.ToString().TrimEnd());
        }
        finally { s.Ctx.Gate.Release(); }
    }

    // ───────────────────────────── diagnostics ─────────────────────────────

    public async Task<List<DiagnosticDto>?> DiagnosticsAsync(string project, string path, string text, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, 0, ct);
        if (s is null) return null;
        try
        {
            var model = await s.Doc.GetSemanticModelAsync(ct);
            var tree = await s.Doc.GetSyntaxTreeAsync(ct);
            if (model is null || tree is null) return null;

            var result = new List<DiagnosticDto>();
            var seen = new HashSet<(string, TextSpan)>();
            foreach (var d in tree.GetDiagnostics(ct).Concat(model.GetDiagnostics(cancellationToken: ct)))
            {
                if (d.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning)) continue;
                if (!seen.Add((d.Id, d.Location.SourceSpan))) continue; // syntax errors are reported by both sources
                var span = d.Location.GetLineSpan().Span;
                result.Add(new DiagnosticDto(d.Severity == DiagnosticSeverity.Error ? "error" : "warning", d.Id, d.GetMessage(),
                    span.Start.Line + 1, span.Start.Character + 1, span.End.Line + 1, Math.Max(span.End.Character + 1, span.Start.Character + 2)));
                if (result.Count >= 200) break;
            }
            return result;
        }
        finally { s.Ctx.Gate.Release(); }
    }

    // ───────────────────────────── signature help ─────────────────────────────

    static readonly SymbolDisplayFormat SigFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseAsterisksInMultiDimensionalArrays);

    public async Task<SignatureResult?> SignatureAsync(string project, string path, string text, int offset, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, offset, ct);
        if (s is null) return null;
        try
        {
            var model = await s.Doc.GetSemanticModelAsync(ct);
            var root = await s.Doc.GetSyntaxRootAsync(ct);
            if (model is null || root is null) return null;

            var token = root.FindToken(Math.Max(0, s.Position - 1));
            for (var node = token.Parent; node is not null; node = node.Parent)
            {
                ArgumentListSyntax? args = node switch
                {
                    InvocationExpressionSyntax inv => inv.ArgumentList,
                    ObjectCreationExpressionSyntax oc => oc.ArgumentList,
                    ImplicitObjectCreationExpressionSyntax io => io.ArgumentList,
                    _ => null,
                };
                if (args is null) continue;
                if (s.Position < args.OpenParenToken.Span.End) continue; // caret before "("
                if (!args.CloseParenToken.IsMissing && s.Position > args.CloseParenToken.SpanStart) continue; // caret after ")"

                var info = model.GetSymbolInfo(node, ct);
                var group = new List<IMethodSymbol>();
                if (node is InvocationExpressionSyntax call)
                    group.AddRange(model.GetMemberGroup(call.Expression, ct).OfType<IMethodSymbol>());
                else if (info.Symbol is IMethodSymbol ctor)
                    group.AddRange(ctor.ContainingType.Constructors.Where(c => !c.IsStatic && c.DeclaredAccessibility != Accessibility.Private));
                foreach (var c in info.CandidateSymbols.OfType<IMethodSymbol>())
                    if (!group.Any(g => SymbolEqualityComparer.Default.Equals(g, c))) group.Add(c);
                if (info.Symbol is IMethodSymbol chosen && !group.Any(g => SymbolEqualityComparer.Default.Equals(g, chosen))) group.Add(chosen);
                if (group.Count == 0) return null;

                var activeParam = args.Arguments.GetSeparators().Count(sep => sep.Span.End <= s.Position);
                group = group.OrderBy(g => g.Parameters.Length).ThenBy(g => g.ToDisplayString(SigFormat), StringComparer.Ordinal).ToList();
                var sigs = group.Select(ToSignature).ToList();
                var active = info.Symbol is IMethodSymbol sel
                    ? group.FindIndex(g => SymbolEqualityComparer.Default.Equals(g, sel))
                    : BestOverload(model, group, args, activeParam, ct);
                active = Math.Max(0, active);
                return new SignatureResult(sigs, active, activeParam);
            }
            return null;
        }
        finally { s.Ctx.Gate.Release(); }
    }

    /// <summary>
    /// Picks the overload to highlight while the call is still incomplete (so the compiler has no single answer):
    /// the one whose parameters accept the arguments typed so far, preferring exact type matches, then fewer parameters.
    /// Falls back to the first overload that has room for the argument being typed.
    /// </summary>
    static int BestOverload(SemanticModel model, List<IMethodSymbol> group, ArgumentListSyntax args, int activeParam, CancellationToken ct)
    {
        var given = new List<ITypeSymbol?>();
        foreach (var a in args.Arguments)
        {
            if (a.NameColon is not null || a.Expression.IsMissing) { given.Add(null); continue; }
            given.Add(model.GetTypeInfo(a.Expression, ct).Type);
        }

        static ITypeSymbol? ParamType(IMethodSymbol m, int i)
        {
            if (i < m.Parameters.Length)
            {
                var p = m.Parameters[i];
                return p.IsParams && p.Type is IArrayTypeSymbol arr && i == m.Parameters.Length - 1 ? arr.ElementType : p.Type;
            }
            return m.Parameters.LastOrDefault() is { IsParams: true, Type: IArrayTypeSymbol last } ? last.ElementType : null;
        }

        var best = -1;
        (int Exact, int Params) bestScore = default;
        for (var i = 0; i < group.Count; i++)
        {
            var m = group[i];
            var ok = true;
            var exact = 0;
            for (var a = 0; a < given.Count && ok; a++)
            {
                var type = given[a];
                if (type is null || type.TypeKind == TypeKind.Error) continue;
                var pt = ParamType(m, a);
                if (pt is null) { ok = false; break; }
                if (HasTypeParameter(pt)) continue; // generic parameter: any argument may fit, nothing to compare
                if (SymbolEqualityComparer.Default.Equals(type, pt)) exact++;
                else if (!model.Compilation.ClassifyConversion(type, pt).IsImplicit) ok = false;
            }
            if (!ok) continue;
            if (m.Parameters.Length <= activeParam && m.Parameters.LastOrDefault()?.IsParams != true) continue;
            if (best < 0 || exact > bestScore.Exact || (exact == bestScore.Exact && m.Parameters.Length < bestScore.Params))
            {
                best = i;
                bestScore = (exact, m.Parameters.Length);
            }
        }
        return best >= 0 ? best : group.FindIndex(g => g.Parameters.Length > activeParam || g.Parameters.LastOrDefault()?.IsParams == true);
    }

    static bool HasTypeParameter(ITypeSymbol t) => t switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol a => HasTypeParameter(a.ElementType),
        INamedTypeSymbol n => n.TypeArguments.Any(HasTypeParameter),
        _ => false,
    };

    static SignatureDto ToSignature(IMethodSymbol m)
    {
        var ps = m.Parameters.Select(p => new ParamDto(p.ToDisplayString(SigFormat), ParamDoc(m, p.Name))).ToList();
        var label = m.MethodKind == MethodKind.Constructor ? $"{m.ContainingType.Name}({string.Join(", ", ps.Select(p => p.Label))})" : m.ToDisplayString(SigFormat);
        return new SignatureDto(label, Summary(m), ps);
    }

    static string? Summary(ISymbol s)
    {
        var xml = s.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var el = System.Xml.Linq.XDocument.Parse("<r>" + xml + "</r>").Descendants("summary").FirstOrDefault();
            return el is null ? null : System.Text.RegularExpressions.Regex.Replace(el.Value, @"\s+", " ").Trim();
        }
        catch { return null; }
    }

    static string? ParamDoc(ISymbol s, string name)
    {
        var xml = s.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var el = System.Xml.Linq.XDocument.Parse("<r>" + xml + "</r>").Descendants("param").FirstOrDefault(p => (string?)p.Attribute("name") == name);
            return el is null ? null : System.Text.RegularExpressions.Regex.Replace(el.Value, @"\s+", " ").Trim();
        }
        catch { return null; }
    }
}
