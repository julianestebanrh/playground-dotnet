using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>The project's real references: restored and evaluated by MSBuild in the background, once per change.</summary>
public sealed partial class CodeService
{
    /// <summary>Reference assemblies are shared between projects (the same reference pack backs most of them).</summary>
    static readonly ConcurrentDictionary<(string Path, long Ticks), MetadataReference> RefCache = new();

    /// <summary>A restore that cannot finish must not hold up the builds queued behind it for ever.</summary>
    internal TimeSpan LoadTimeout { get; init; } = TimeSpan.FromMinutes(5);

    async Task<RefSet?> EnsureRefsAsync(Ctx ctx, CancellationToken ct)
    {
        Task<SdkInfo?> asking;
        CancellationTokenSource stop;
        Task<RefSet?>? task = null;
        lock (ctx)
        {
            if (ctx.Removing) return null;
            var dir = projects.Dir(ctx.Name);
            if (!File.Exists(ProjectService.BuildFile(dir))) return null;
            stop = ctx.LoadStop;
            asking = sdks.ForProjectAsync(projects.Get(ctx.Name).Sdk, dir);
            if (asking.IsCompletedSuccessfully) task = LoadFor(ctx, asking.Result);
            else ctx.Loads = Task.WhenAll(ctx.Loads, asking); // dotnet runs in the folder: a removal waits for it
        }
        if (task is null)
        {
            var sdk = await asking.WaitAsync(ct); // outside the lock: other requests and projects must not wait for dotnet
            lock (ctx)
            {
                if (ctx.LoadStop != stop) return null; // stopped while dotnet was asked
                task = LoadFor(ctx, sdk);
            }
        }
        return await task.WaitAsync(ct);
    }

    /// <summary>
    /// The load of the project's references with this SDK: what is already loaded, the one running, or a new one.
    /// Called with <paramref name="ctx"/> locked: the folder is read under it, and a removal waits there before it
    /// touches anything.
    /// </summary>
    Task<RefSet?> LoadFor(Ctx ctx, SdkInfo? sdk)
    {
        var none = Task.FromResult<RefSet?>(null);
        if (ctx.Removing) return none;
        var dir = projects.Dir(ctx.Name);
        if (!File.Exists(ProjectService.BuildFile(dir))) return none;
        var info = projects.Get(ctx.Name);
        if (sdk is null) { ctx.Error = SdkService.NotInstalled(info.Sdk); return none; }
        // A file-based app is defined by the managed props, brought up to date with the "#:" lines here.
        // Under the lock, so that nothing is written into a project that is being deleted.
        if (ProjectService.IsSingleFile(dir)) projects.EnsureKit(dir);
        var definition = ProjectService.DefinitionFile(dir);
        var assets = ProjectService.AssetsFile(dir, sdk.Major);
        var inputs = $"{sdk.Version}|{File.GetLastWriteTimeUtc(definition).Ticks}";
        var key = CacheKey(inputs, assets); // read under the lock: a load that restores moves ctx.Key to it
        // The assets file a running restore writes is that load's own doing: no reason to start another one.
        if (ctx.Restoring && ctx.Loading is { IsCompleted: false } && ctx.Key.StartsWith(inputs + "|", StringComparison.Ordinal)) key = ctx.Key;
        if (ctx.Refs is not null && ctx.Key == key) return Task.FromResult<RefSet?>(ctx.Refs);
        if (ctx.Loading is { IsCompleted: false } running && ctx.Key == key) return running;
        if (ctx.Key == key && ctx.Refs is null && ctx.Loading is not null && DateTime.UtcNow - ctx.FailedAt < TimeSpan.FromSeconds(20)) return none;
        ctx.Key = key;
        ctx.Restoring = !File.Exists(assets) || File.GetLastWriteTimeUtc(assets) < File.GetLastWriteTimeUtc(definition);
        var task = LoadRefsAsync(ctx, key, inputs, ctx.Restoring, dir, assets, sdk, ctx.LoadStop.Token);
        ctx.Loading = task;
        ctx.Loads = Task.WhenAll(ctx.Loads, task);
        return task;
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
}
