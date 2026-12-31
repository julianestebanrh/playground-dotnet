using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed class RunSession
{
    public required string Project { get; init; }
    public Channel<object> Events { get; } = Channel.CreateUnbounded<object>(new() { SingleReader = true });
    public CancellationTokenSource Cts { get; } = new();
    public Process? Process { get; set; }
    /// <summary>Set once the build is done and the program is starting: its output must not be overwritten from then on.</summary>
    public bool Launching { get; set; }
    public Task? Work { get; set; }

    public void Post(object ev) => Events.Writer.TryWrite(ev);
}

public sealed record RunOptions(string? Config, int? TimeoutSec, bool Rebuild);

/// <summary>
/// Build → run pipeline. Builds are cached by a content hash, restore only runs when the project file changed,
/// and the program streams its output plus structured metrics (Pg.*) back as events.
/// </summary>
public sealed partial class Runner(ProjectService projects, SdkService sdks, DbService db)
{
    readonly ConcurrentDictionary<string, RunSession> _active = new();
    // One build at a time per project: a Run clicked while the project is warming waits for that build and reuses it.
    readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (CancellationTokenSource Cts, Task Work)> _warming = new(StringComparer.OrdinalIgnoreCase);
    // Warnings of a warm build, shown by the first Run that reuses it.
    readonly ConcurrentDictionary<string, (string Stamp, List<object> Diags)> _warmDiags = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?<file>.+?)\((?<l>\d+),(?<c>\d+)(?:,(?<l2>\d+),(?<c2>\d+))?\):\s+(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+):\s+(?<msg>.*?)(?:\s+\[[^\]]+\.csproj\])?\s*$")]
    private static partial Regex FileDiag();

    // What the SDK says about a "#:" line of a file-based app: a line, with no column and no code.
    [GeneratedRegex(@"^(?<file>.+?\.cs)\((?<l>\d+)\):\s+(?<sev>error|warning)\s*:\s+(?<msg>.*?)\s*$")]
    private static partial Regex DirectiveDiag();

    [GeneratedRegex(@"^\s*(Build (succeeded|FAILED)\.?|\d+ (Warning|Error)\(s\)|Time Elapsed .*|Restore (complete|succeeded).*|Determining projects to restore.*|All projects are up-to-date.*)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseRx();

    [GeneratedRegex(@"^(?<src>.+?):\s+(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+):\s+(?<msg>.*?)(?:\s+\[[^\]]+\.csproj\])?\s*$")]
    private static partial Regex GlobalDiag();

    public bool IsRunning(string project) => _active.TryGetValue(project, out var s) && s.Work is { IsCompleted: false };

    public RunSession Start(string project, RunOptions options)
    {
        projects.Get(project); // validates the name

        if (_active.TryRemove(project, out var previous)) previous.Cts.Cancel();

        var session = new RunSession { Project = project };
        _active[project] = session;
        session.Work = Task.Run(async () =>
        {
            try { await ExecuteAsync(session, options); }
            catch (OperationCanceledException) { session.Post(new { t = "done", ok = false, cancelled = true }); }
            catch (ApiException ex) { session.Post(new { t = "err", s = ex.Message + "\n" }); session.Post(new { t = "done", ok = false }); }
            catch (Exception ex) { session.Post(new { t = "err", s = $"Unexpected error: {ex.Message}\n" }); session.Post(new { t = "done", ok = false }); }
            finally
            {
                session.Events.Writer.TryComplete();
                _active.TryRemove(new KeyValuePair<string, RunSession>(project, session));
            }
        });
        return session;
    }

    /// <summary>
    /// Stops every run and warm build and returns once they have ended: the OS can end the app right after this,
    /// and a process still being killed, or still starting, would outlive it.
    /// </summary>
    public void StopAll()
    {
        var work = new List<Task>();
        foreach (var s in _active.Values)
        {
            s.Cts.Cancel();
            if (s.Work is { } run) work.Add(run);
        }
        lock (_warming)
            foreach (var w in _warming.Values)
            {
                w.Cts.Cancel();
                work.Add(w.Work);
            }
        try { Task.WaitAll([.. work], TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { } // a build that failed has ended too
    }

    readonly ConcurrentDictionary<string, SemaphoreSlim> _changes = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _changing = new(StringComparer.OrdinalIgnoreCase); // guarded by _warming

    /// <summary>
    /// Runs a change that moves, removes or rebuilds what is in the project's folder: one at a time, with no warm-up
    /// beside it. So a delete or a rename waits for a clean or a package change, and those wait for each other.
    /// </summary>
    public async Task ChangeAsync(string project, Func<Task> change)
    {
        var turn = _changes.GetOrAdd(project, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try
        {
            lock (_warming) _changing.Add(project);
            await StopWarmAsync(project);
            await change();
        }
        finally
        {
            lock (_warming) _changing.Remove(project);
            turn.Release();
        }
    }

    /// <summary>Restores and builds in the background so the first Run finds the cache. Only one project warms at a time.</summary>
    /// <param name="restore">
    /// Starts work that restores the same project; it is awaited while holding the gate, so a Run never restores beside it.
    /// It must end, processes included, once its token is cancelled.
    /// </param>
    public Task WarmAsync(string project, Func<CancellationToken, Task>? restore = null)
    {
        lock (_warming)
        {
            if (_changing.Contains(project)) return Task.CompletedTask;
            foreach (var (other, w) in _warming)
                if (!other.Equals(project, StringComparison.OrdinalIgnoreCase)) w.Cts.Cancel();

            var previous = Task.CompletedTask;
            if (_warming.TryGetValue(project, out var last))
            {
                if (!last.Work.IsCompleted && !last.Cts.IsCancellationRequested) return last.Work;
                previous = last.Work; // chained, so whoever awaits the newest also waits for a cancelled one to die
            }
            var cts = new CancellationTokenSource();
            var restoring = restore?.Invoke(cts.Token) ?? Task.CompletedTask; // at once: it does not queue behind the gate
            var turn = Gate(project).WaitAsync(cts.Token); // asked for here, so a Run clicked next queues behind this build
            var work = Task.Run(async () => { await previous; await WarmCoreAsync(project, restoring, turn, cts.Token); });
            _warming[project] = (cts, work);
            return work;
        }
    }

    /// <summary>Cancels a warm build and waits for it, before its project is changed, moved or deleted.</summary>
    public async Task StopWarmAsync(string project)
    {
        Task work;
        lock (_warming)
        {
            if (!_warming.Remove(project, out var w)) return;
            w.Cts.Cancel();
            work = w.Work;
        }
        _warmDiags.TryRemove(project, out _);
        await work;
    }

    async Task WarmCoreAsync(string project, Task restoring, Task turn, CancellationToken ct)
    {
        try
        {
            await turn;
            try
            {
                await restoring;
                ct.ThrowIfCancellationRequested();
                // A program that is already running may hold the files a build would overwrite.
                if (_active.TryGetValue(project, out var session) && session.Launching) return;

                var build = await BuildAsync(new RunSession { Project = project }, await PlanForAsync(project, null), rebuild: false, ct);
                if (build is { FailedPhase: null, Cached: false, Diags.Count: > 0 } && !ct.IsCancellationRequested)
                    _warmDiags[project] = (build.Stamp, build.Diags);
            }
            finally { Gate(project).Release(); }
        }
        catch (Exception) { /* Warming only saves time: Run repeats the work and reports what goes wrong. */ }
        await Task.WhenAny(restoring); // stopped before its turn came: the warm-up is over only once the restore is
    }

    bool IsWarming(string project)
    {
        lock (_warming) return _warming.TryGetValue(project, out var w) && !w.Work.IsCompleted;
    }

    SemaphoreSlim Gate(string project) => _gates.GetOrAdd(project, _ => new SemaphoreSlim(1, 1));

    public bool Stop(string project)
    {
        if (!_active.TryGetValue(project, out var s)) return false;
        s.Cts.Cancel();
        return true;
    }

    public async Task<bool> SendInputAsync(string project, string text, bool eof)
    {
        if (!_active.TryGetValue(project, out var s) || s.Process is not { HasExited: false } p) return false;
        try
        {
            if (!p.StartInfo.RedirectStandardInput) return false;
            if (text.Length > 0) await p.StandardInput.WriteLineAsync(text);
            await p.StandardInput.FlushAsync();
            if (eof) p.StandardInput.Close();
            return true;
        }
        catch { return false; }
    }

    // ───────────────────────────── pipeline ─────────────────────────────

    sealed record Plan(string Project, ProjectInfo Info, string Dir, string Config, SdkInfo Sdk, Dictionary<string, string?> Env, string Dll);

    sealed record Build(string Stamp, bool Cached, long RestoreMs, long BuildMs, int Exit, string? FailedPhase, List<object> Diags);

    async Task<Plan> PlanForAsync(string project, string? requestedConfig)
    {
        var info = projects.Get(project);
        var dir = projects.Dir(project);
        var config = requestedConfig ?? info.Config;
        if (config is not ("Release" or "Debug")) config = "Release";
        var sdk = await sdks.RequireForProjectAsync(info.Sdk, dir);
        var env = sdk.PinnedEnv();
        env["DOTNET_gcServer"] = "0";
        var asm = Regex.Replace(project, @"[^A-Za-z0-9_]", "_");
        if (char.IsDigit(asm[0])) asm = "P" + asm;
        return new Plan(project, info, dir, config, sdk, env, Path.Combine(dir, ".pg", "bin", config, asm + ".dll"));
    }

    async Task ExecuteAsync(RunSession run, RunOptions options)
    {
        var ct = run.Cts.Token;
        var plan = await PlanForAsync(run.Project, options.Config);
        var (_, info, dir, config, sdk, env, dll) = plan;
        if (info.Sdk != sdk.Version)
            run.Post(new { t = "err", s = $"SDK {info.Sdk ?? "(none)"} is not installed; using {sdk.Version} instead. Pick one in the toolbar to silence this.\n" });

        var total = Stopwatch.StartNew();
        run.Post(new { t = "start", project = run.Project, sdk = sdk.Version, tfm = info.Tfm, config });

        Build build;
        var building = Gate(run.Project);
        var turn = building.WaitAsync(ct);
        if (!turn.IsCompleted && IsWarming(run.Project))
            run.Post(new { t = "log", s = "Waiting for the background build started when the project opened…\n" });
        await turn;
        try
        {
            build = await BuildAsync(run, plan, options.Rebuild, ct);
            if (_warmDiags.TryRemove(run.Project, out var warm) && build.Cached && warm.Stamp == build.Stamp)
                foreach (var diag in warm.Diags) run.Post(diag);
            run.Launching = build.FailedPhase is null; // inside the gate, so a queued warm build sees it
        }
        finally { building.Release(); }

        var (_, cached, restoreMs, buildMs, _, failedPhase, _) = build;
        if (failedPhase is not null) { Finish(run, false, build.Exit, restoreMs, buildMs, 0, total, dir, config, sdk, false, failedPhase); return; }

        // 3. run
        run.Post(new { t = "phase", name = "run", state = "start" });
        foreach (var (k, v) in db.EnvFor(info, dir)) env[k] = v;

        var args = new List<string> { dll };
        if (!string.IsNullOrWhiteSpace(info.Args)) args.AddRange(SplitArgs(info.Args));

        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSec ?? 120, 5, 3600));
        var psi = Proc.Info(sdk.Dotnet, args, dir, env, stdin: true);

        var bytes = 0L;
        var capped = false;
        Process? proc = null;
        JsonElement? procMetrics = null;
        var benches = new List<(string Name, string Group, double Mean, double Alloc)>();
        var sqlCount = 0;
        var sqlMs = 0.0;
        var gate = new object();

        void Handle(string text, bool isErr)
        {
            lock (gate)
            {
                var mark = text.IndexOf('\u001e');
                if (mark >= 0 && text.AsSpan(mark).StartsWith("\u001ePG\u001f".AsSpan()))
                {
                    if (mark > 0) Emit(text[..mark], isErr);
                    var json = text[(mark + 4)..].TrimEnd('\r', '\n');
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        var kind = root.GetProperty("k").GetString()!;
                        var data = root.GetProperty("d").Clone();
                        run.Post(new { t = "m", k = kind, d = data });
                        switch (kind)
                        {
                            case "proc": procMetrics = data; break;
                            case "bench":
                                benches.Add((data.GetProperty("name").GetString()!, data.GetProperty("group").GetString() ?? "", data.GetProperty("meanNs").GetDouble(), data.GetProperty("allocBytesPerOp").GetDouble()));
                                break;
                            case "sql": sqlCount++; sqlMs += data.GetProperty("ms").GetDouble(); break;
                        }
                    }
                    catch { Emit(text, isErr); }
                    return;
                }
                Emit(text, isErr);
            }
        }

        void Emit(string text, bool isErr)
        {
            if (text.Length == 0) return;
            bytes += text.Length;
            if (bytes > 4_000_000)
            {
                if (capped) return;
                capped = true;
                run.Post(new { t = "err", s = "\n… output truncated after 4 MB (the program keeps running).\n" });
                return;
            }
            run.Post(new { t = isErr ? "err" : "out", s = text });
        }

        var rsw = Stopwatch.StartNew();
        var exit = await Proc.Stream(psi, Handle, ct, timeout, p => { proc = p; run.Process = p; });
        var runMs = rsw.ElapsedMilliseconds;
        run.Post(new { t = "phase", name = "run", state = exit == 0 ? "ok" : "fail", ms = runMs });

        Finish(run, exit == 0 && !ct.IsCancellationRequested, exit, restoreMs, buildMs, runMs, total, dir, config, sdk, cached, null,
            procMetrics, benches, sqlCount, sqlMs);
    }

    /// <summary>Restore and build, skipped when nothing changed since the last one. Callers hold the project's gate.</summary>
    async Task<Build> BuildAsync(RunSession run, Plan plan, bool rebuild, CancellationToken ct)
    {
        var (project, _, dir, config, sdk, env, dll) = plan;
        projects.EnsureKit(dir);

        var single = ProjectService.IsSingleFile(dir);
        var definition = ProjectService.DefinitionFile(dir);
        var outDir = Path.GetDirectoryName(dll)!;
        var hashFile = Path.Combine(dir, ".pg", "build.hash");
        var stamp = config + "|" + ComputeHash(dir, config, sdk.Version);

        long restoreMs = 0, buildMs = 0;
        var cached = !rebuild && File.Exists(dll) && File.Exists(hashFile) && File.ReadAllText(hashFile) == stamp;
        var diagnostics = new List<(string File, int Line, int Col, string Sev, string Code, string Msg)>();
        var events = new List<object>();
        void Report(object diag) { events.Add(diag); run.Post(diag); }
        var seen = new HashSet<string>();

        void Diagnose(string raw)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) return;
            var m = FileDiag().Match(line);
            if (!m.Success && single) m = DirectiveDiag().Match(line);
            if (m.Success)
            {
                var rel = SafeRel(dir, m.Groups["file"].Value);
                var col = m.Groups["c"].Success ? int.Parse(m.Groups["c"].Value) : 1;
                var key = $"{rel}:{m.Groups["l"].Value}:{col}:{m.Groups["code"].Value}";
                if (!seen.Add(key)) return;
                Report(new
                {
                    t = "diag", file = rel, line = int.Parse(m.Groups["l"].Value), col,
                    endLine = m.Groups["l2"].Success ? int.Parse(m.Groups["l2"].Value) : (int?)null,
                    endCol = m.Groups["c2"].Success ? int.Parse(m.Groups["c2"].Value) : (int?)null,
                    sev = m.Groups["sev"].Value, code = m.Groups["code"].Value, msg = m.Groups["msg"].Value,
                });
                diagnostics.Add((rel, int.Parse(m.Groups["l"].Value), col, m.Groups["sev"].Value, m.Groups["code"].Value, m.Groups["msg"].Value));
            }
            else if (GlobalDiag().Match(line) is { Success: true } g)
            {
                var key = $"{g.Groups["code"].Value}:{g.Groups["msg"].Value}";
                if (!seen.Add(key)) return;
                Report(new { t = "diag", file = (string?)null, line = 0, col = 0, sev = g.Groups["sev"].Value, code = g.Groups["code"].Value, msg = g.Groups["msg"].Value });
                diagnostics.Add(("", 0, 0, g.Groups["sev"].Value, g.Groups["code"].Value, g.Groups["msg"].Value));
            }
            else if (!NoiseRx().IsMatch(line)) run.Post(new { t = "log", s = line + "\n" });
        }

        if (!cached)
        {
            // 1. restore, only when the project file is newer than the last restore
            var assets = ProjectService.AssetsFile(dir, sdk.Major);
            if (!File.Exists(assets) || File.GetLastWriteTimeUtc(assets) < File.GetLastWriteTimeUtc(definition))
            {
                run.Post(new { t = "phase", name = "restore", state = "start" });
                var sw = Stopwatch.StartNew();
                var rlines = new LineSplitter(Diagnose);
                var code = await Proc.Stream(
                    Proc.Info(sdk.Dotnet, ProjectService.RestoreArgs(dir), dir, env),
                    (s, _) => rlines.Append(s), ct, TimeSpan.FromMinutes(5));
                rlines.Flush();
                restoreMs = sw.ElapsedMilliseconds;
                run.Post(new { t = "phase", name = "restore", state = code == 0 ? "ok" : "fail", ms = restoreMs });
                if (code != 0) return new Build(stamp, false, restoreMs, 0, code, "restore", events);
            }

            // 2. build. Never incremental: MSBuild goes by timestamps, so it would keep the old assembly for a file saved while
            // the last build compiled, and would not repeat the warnings. The shared compiler server keeps this quick.
            run.Post(new { t = "phase", name = "build", state = "start" });
            var bsw = Stopwatch.StartNew();
            var blines = new LineSplitter(Diagnose);
            var bcode = await Proc.Stream(
                Proc.Info(sdk.Dotnet,
                [
                    "build", .. ProjectService.BuildFileArgs(dir), "-c", config, "--no-restore", "--no-incremental", "-o", outDir, "--nologo", "-v", "q",
                    // SDK 10.0.100 takes "-clp" on a file-based app for a project file.
                    .. single ? Array.Empty<string>() : ["-clp:NoSummary;ForceNoAlign"], "-p:GenerateFullPaths=true", "-p:ProduceReferenceAssembly=false",
                    "-p:UseSharedCompilation=true", "-p:TreatWarningsAsErrors=false", "-p:NuGetAudit=false",
                ], dir, env),
                (s, _) => blines.Append(s), ct, TimeSpan.FromMinutes(5));
            blines.Flush();
            buildMs = bsw.ElapsedMilliseconds;

            if (bcode != 0 || !File.Exists(dll))
            {
                run.Post(new { t = "phase", name = "build", state = "fail", ms = buildMs });
                if (!diagnostics.Any(d => d.Sev == "error"))
                    run.Post(new { t = "err", s = "The build failed without a recognizable error. See the build log above.\n" });
                return new Build(stamp, false, restoreMs, buildMs, bcode, "build", events);
            }
            // Sources that changed meanwhile may or may not be in the assembly: stamp nothing, so the next Run builds again.
            if (config + "|" + ComputeHash(dir, config, sdk.Version) == stamp) File.WriteAllText(hashFile, stamp);
            else File.Delete(hashFile);
            run.Post(new { t = "phase", name = "build", state = "ok", ms = buildMs, warnings = diagnostics.Count(d => d.Sev == "warning") });
        }
        else
        {
            run.Post(new { t = "phase", name = "build", state = "cached", ms = 0 });
        }

        return new Build(stamp, cached, restoreMs, buildMs, 0, null, events);
    }

    void Finish(RunSession run, bool ok, int exit, long restoreMs, long buildMs, long runMs, Stopwatch total, string dir, string config,
        SdkInfo sdk, bool cached, string? failedPhase, JsonElement? proc = null,
        List<(string Name, string Group, double Mean, double Alloc)>? benches = null, int sqlCount = 0, double sqlMs = 0)
    {
        var cancelled = run.Cts.IsCancellationRequested;
        run.Post(new { t = "done", ok, exitCode = exit, cancelled, restoreMs, buildMs, runMs, totalMs = total.ElapsedMilliseconds, cached, failedPhase });

        if (cancelled || failedPhase is not null) return;
        try
        {
            var record = new
            {
                at = DateTime.UtcNow, ok, exit, config, sdk = sdk.Version, buildMs, runMs, cached,
                proc, benches = benches?.Select(b => new { b.Name, b.Group, b.Mean, b.Alloc }), sqlCount, sqlMs,
            };
            var file = Path.Combine(dir, ".pg", "history.jsonl");
            var lines = File.Exists(file) ? File.ReadAllLines(file).TakeLast(49).ToList() : [];
            lines.Add(JsonSerializer.Serialize(record, Net.Json));
            File.WriteAllLines(file, lines);
        }
        catch { /* history is best effort */ }
    }

    public List<JsonElement> History(string project)
    {
        var file = Path.Combine(projects.Dir(project), ".pg", "history.jsonl");
        var list = new List<JsonElement>();
        if (!File.Exists(file)) return list;
        foreach (var line in File.ReadLines(file))
        {
            try { using var d = JsonDocument.Parse(line); list.Add(d.RootElement.Clone()); } catch { }
        }
        return list;
    }

    string BaselineFile(string project) => Path.Combine(projects.Dir(project), ".pg", "baseline.json");

    /// <summary>The benchmark run the user pinned for comparisons, if any. Stored with the project, not in the browser.</summary>
    public JsonElement? Baseline(string project)
    {
        var file = BaselineFile(project);
        if (!File.Exists(file)) return null;
        try { using var d = JsonDocument.Parse(File.ReadAllText(file)); return d.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    public void SetBaseline(string project, JsonElement? baseline)
    {
        var file = BaselineFile(project);
        if (baseline is not { ValueKind: JsonValueKind.Object } value) { if (File.Exists(file)) File.Delete(file); return; }
        var json = value.GetRawText();
        if (json.Length > 256_000) throw new ApiException(400, "That baseline is too large.");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", "node_modules" };

    static string ComputeHash(string dir, string config, string sdk)
    {
        using var sha = SHA256.Create();
        var sb = new StringBuilder().Append(config).Append('|').Append(sdk).Append('|');
        var files = new List<string>();
        Walk(dir);
        foreach (var f in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            sb.Append(Path.GetRelativePath(dir, f)).Append(':').Append(Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(f)))).Append('|');
        }
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));

        void Walk(string d)
        {
            foreach (var f in Directory.EnumerateFiles(d))
            {
                var n = Path.GetFileName(f);
                if (n == "playground.json" || n == "build.hash" || n == "history.jsonl") continue;
                var ext = Path.GetExtension(n).ToLowerInvariant();
                if (ext is ".db" or ".sqlite" or ".db-wal" or ".db-shm" or ".dll" or ".pdb" or ".log") continue;
                files.Add(f);
            }
            foreach (var sub in Directory.EnumerateDirectories(d))
            {
                var n = Path.GetFileName(sub);
                if (SkipDirs.Contains(n) || (n == ".pg" ? false : n.StartsWith('.'))) continue;
                if (n == ".pg" && Path.GetDirectoryName(sub) == dir) { WalkKit(sub); continue; }
                Walk(sub);
            }
        }

        void WalkKit(string pg)
        {
            foreach (var f in Directory.EnumerateFiles(pg, "*.cs")) files.Add(f);
        }
    }

    static string SafeRel(string dir, string file)
    {
        try { return Path.GetRelativePath(dir, file).Replace('\\', '/'); }
        catch { return file; }
    }

    /// <summary>Splits a command line honoring simple double/single quotes.</summary>
    static IEnumerable<string> SplitArgs(string s)
    {
        var sb = new StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var c in s)
        {
            if (quote is { } q) { if (c == q) quote = null; else sb.Append(c); }
            else if (c is '"' or '\'') { quote = c; any = true; }
            else if (char.IsWhiteSpace(c)) { if (sb.Length > 0 || any) { yield return sb.ToString(); sb.Clear(); any = false; } }
            else sb.Append(c);
        }
        if (sb.Length > 0 || any) yield return sb.ToString();
    }
}

/// <summary>Re-assembles complete lines from arbitrary text chunks (build tools can split a line across reads).</summary>
internal sealed class LineSplitter(Action<string> onLine)
{
    readonly StringBuilder _buf = new();
    readonly object _gate = new();

    public void Append(string text)
    {
        lock (_gate)
        {
            _buf.Append(text);
            var all = _buf.ToString();
            var start = 0;
            int nl;
            while ((nl = all.IndexOf('\n', start)) >= 0)
            {
                onLine(all[start..nl]);
                start = nl + 1;
            }
            _buf.Clear().Append(all, start, all.Length - start);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_buf.Length > 0) onLine(_buf.ToString());
            _buf.Clear();
        }
    }
}
