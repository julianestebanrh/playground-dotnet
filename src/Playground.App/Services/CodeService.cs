using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;

using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>
/// C# language services (completion, hover, signature help, diagnostics) over an in-process Roslyn workspace.
/// One workspace per project, fed with the project's real references (resolved by MSBuild from the pinned SDK, so
/// NuGet packages and the Kit are visible) and the files on disk, with the editor buffer overlaid. User code is never executed.
/// </summary>
public sealed partial class CodeService(ProjectService projects, SdkService sdks)
{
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

    /// <summary>Why the last load of the project's references gave up, or null.</summary>
    internal string? LoadError(string project) => contexts.TryGetValue(project, out var ctx) ? ctx.Error : null;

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
            // A stopped load says nothing about the project: the next request loads again. With none running, what was loaded stands.
            if (!stopped.IsCompleted) ctx.Key = "";
        }
        stop.Cancel();
        return stopped;
    }

    /// <summary>
    /// Stops the project's loads, runs <paramref name="remove"/> once their processes are gone and no request is reading
    /// the folder, and drops what was kept about it. No load or request starts on it in between.
    /// When <paramref name="remove"/> refuses (an <see cref="ApiException"/>, folder still there), the workspace stays.
    /// </summary>
    public async Task RemoveAsync(string project, Action remove)
    {
        var ctx = Context(project);
        lock (ctx) ctx.Removing = true;
        var dir = projects.Dir(project);
        var refused = false;
        try
        {
            await StopLoads(ctx);
            await ctx.Gate.WaitAsync(); // a request that has its turn is reading the folder
            try { remove(); }
            catch (ApiException) when (Directory.Exists(dir))
            {
                refused = true;
                throw;
            }
            finally { ctx.Gate.Release(); }
        }
        finally
        {
            // Gone, or given up half way: nothing kept about it can be trusted, and it stays marked so that a request
            // queued for its turn does not read it. A refusal touched nothing, so what was loaded stands.
            if (refused) lock (ctx) ctx.Removing = false;
            else contexts.TryRemove(project, out _);
        }
    }

    /// <summary>The live Roslyn workspace of the project, or null.</summary>
    internal object? Workspace(string project) => contexts.TryGetValue(project, out var ctx) ? ctx.Ws : null;

    Ctx Context(string project)
    {
        projects.Dir(project); // validates the name
        return contexts.GetOrAdd(project, p => new Ctx(p));
    }
}
