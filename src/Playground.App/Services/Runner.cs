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

    [GeneratedRegex(@"^(?<file>.+?)\((?<l>\d+),(?<c>\d+)(?:,(?<l2>\d+),(?<c2>\d+))?\):\s+(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+):\s+(?<msg>.*?)(?:\s+\[[^\]]+\.csproj\])?\s*$")]
    private static partial Regex FileDiag();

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

    public void StopAll()
    {
        foreach (var s in _active.Values) s.Cts.Cancel();
    }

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

    async Task ExecuteAsync(RunSession run, RunOptions options)
    {
        var ct = run.Cts.Token;
        var info = projects.Get(run.Project);
        var dir = projects.Dir(run.Project);
        var config = options.Config ?? info.Config;
        if (config is not ("Release" or "Debug")) config = "Release";

        var sdk = sdks.Resolve(info.Sdk);
        if (info.Sdk != sdk.Version)
            run.Post(new { t = "err", s = $"SDK {info.Sdk ?? "(none)"} is not installed; using {sdk.Version} instead. Pick one in the toolbar to silence this.\n" });

        var total = Stopwatch.StartNew();
        run.Post(new { t = "start", project = run.Project, sdk = sdk.Version, tfm = info.Tfm, config });

        projects.EnsureKit(dir);

        var env = new Dictionary<string, string?>
        {
            ["DOTNET_ROOT"] = sdk.Root,
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
            ["DOTNET_gcServer"] = "0",
        };

        var asm = Regex.Replace(run.Project, @"[^A-Za-z0-9_]", "_");
        if (char.IsDigit(asm[0])) asm = "P" + asm;
        var csproj = Path.Combine(dir, ProjectService.CsprojName);
        var outDir = Path.Combine(dir, ".pg", "bin", config);
        var dll = Path.Combine(outDir, asm + ".dll");
        var hashFile = Path.Combine(dir, ".pg", "build.hash");
        var hash = ComputeHash(dir, config, sdk.Version);

        long restoreMs = 0, buildMs = 0;
        var cached = !options.Rebuild && File.Exists(dll) && File.Exists(hashFile) && File.ReadAllText(hashFile) == config + "|" + hash;
        var diagnostics = new List<(string File, int Line, int Col, string Sev, string Code, string Msg)>();
        var seen = new HashSet<string>();

        void Diagnose(string raw)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) return;
            if (FileDiag().Match(line) is { Success: true } m)
            {
                var rel = SafeRel(dir, m.Groups["file"].Value);
                var key = $"{rel}:{m.Groups["l"].Value}:{m.Groups["c"].Value}:{m.Groups["code"].Value}";
                if (!seen.Add(key)) return;
                run.Post(new
                {
                    t = "diag", file = rel, line = int.Parse(m.Groups["l"].Value), col = int.Parse(m.Groups["c"].Value),
                    endLine = m.Groups["l2"].Success ? int.Parse(m.Groups["l2"].Value) : (int?)null,
                    endCol = m.Groups["c2"].Success ? int.Parse(m.Groups["c2"].Value) : (int?)null,
                    sev = m.Groups["sev"].Value, code = m.Groups["code"].Value, msg = m.Groups["msg"].Value,
                });
                diagnostics.Add((rel, int.Parse(m.Groups["l"].Value), int.Parse(m.Groups["c"].Value), m.Groups["sev"].Value, m.Groups["code"].Value, m.Groups["msg"].Value));
            }
            else if (GlobalDiag().Match(line) is { Success: true } g)
            {
                var key = $"{g.Groups["code"].Value}:{g.Groups["msg"].Value}";
                if (!seen.Add(key)) return;
                run.Post(new { t = "diag", file = (string?)null, line = 0, col = 0, sev = g.Groups["sev"].Value, code = g.Groups["code"].Value, msg = g.Groups["msg"].Value });
                diagnostics.Add(("", 0, 0, g.Groups["sev"].Value, g.Groups["code"].Value, g.Groups["msg"].Value));
            }
            else if (!NoiseRx().IsMatch(line)) run.Post(new { t = "log", s = line + "\n" });
        }

        if (!cached)
        {
            // 1. restore, only when the project file is newer than the last restore
            var assets = Path.Combine(dir, "obj", "project.assets.json");
            if (!File.Exists(assets) || File.GetLastWriteTimeUtc(assets) < File.GetLastWriteTimeUtc(csproj))
            {
                run.Post(new { t = "phase", name = "restore", state = "start" });
                var sw = Stopwatch.StartNew();
                var rlines = new LineSplitter(Diagnose);
                var code = await Proc.Stream(
                    Proc.Info(sdk.Dotnet, ["restore", csproj, "--nologo", "-v", "q", "-p:NuGetAudit=false"], dir, env),
                    (s, _) => rlines.Append(s), ct, TimeSpan.FromMinutes(5));
                rlines.Flush();
                restoreMs = sw.ElapsedMilliseconds;
                run.Post(new { t = "phase", name = "restore", state = code == 0 ? "ok" : "fail", ms = restoreMs });
                if (code != 0) { Finish(run, false, code, restoreMs, 0, 0, total, dir, config, sdk, false, "restore"); return; }
            }

            // 2. build (incremental: the shared Roslyn compiler server stays warm between runs)
            run.Post(new { t = "phase", name = "build", state = "start" });
            var bsw = Stopwatch.StartNew();
            var blines = new LineSplitter(Diagnose);
            var bcode = await Proc.Stream(
                Proc.Info(sdk.Dotnet,
                [
                    "build", csproj, "-c", config, "--no-restore", "-o", outDir, "--nologo", "-v", "q",
                    "-clp:NoSummary;ForceNoAlign", "-p:GenerateFullPaths=true", "-p:ProduceReferenceAssembly=false",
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
                Finish(run, false, bcode, restoreMs, buildMs, 0, total, dir, config, sdk, false, "build");
                return;
            }
            File.WriteAllText(hashFile, config + "|" + hash);
            run.Post(new { t = "phase", name = "build", state = "ok", ms = buildMs, warnings = diagnostics.Count(d => d.Sev == "warning") });
        }
        else
        {
            run.Post(new { t = "phase", name = "build", state = "cached", ms = 0 });
        }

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
                if (n == "playground.json" || n == "build.hash" || n == "history.jsonl" || n == "baseline.json") continue;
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
