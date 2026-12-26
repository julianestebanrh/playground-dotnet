using System.Diagnostics;
using System.Text;

namespace Playground.App.Core;

/// <summary>Small, allocation-friendly process helpers shared by the runner, SDK installer and Docker service.</summary>
public static class Proc
{
    /// <summary>Environment prefixes that would leak host-app state into child `dotnet` invocations.</summary>
    static readonly string[] Scrub = ["MSBUILD", "MSBuild", "DOTNET_HOST_PATH", "DOTNET_CLI_", "DOTNET_ADDITIONAL_DEPS", "DOTNET_STARTUP_HOOKS", "COMPlus_", "ASPNETCORE_"];

    public static ProcessStartInfo Info(string exe, IEnumerable<string> args, string? cwd, IDictionary<string, string?>? env, bool stdin = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd ?? Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        foreach (var key in psi.Environment.Keys.ToList())
            if (Scrub.Any(p => key.StartsWith(p, StringComparison.Ordinal))) psi.Environment.Remove(key);

        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        psi.Environment["VSLANG"] = "1033";
        psi.Environment["PreferredUILang"] = "en-US";
        psi.Environment["NUGET_XMLDOC_MODE"] = "skip";
        if (env is not null)
            foreach (var (k, v) in env)
            {
                if (v is null) psi.Environment.Remove(k);
                else psi.Environment[k] = v;
            }
        return psi;
    }

    /// <summary>
    /// Runs a process and forwards output as it arrives. Partial lines (prompts such as "Name: ") are flushed immediately,
    /// except when they contain the Kit event marker, which is held until the line is complete.
    /// </summary>
    public static async Task<int> Stream(
        ProcessStartInfo psi,
        Action<string, bool> onText, // (text, isError); text may or may not end with a newline
        CancellationToken ct,
        TimeSpan? timeout = null,
        Action<Process>? onStarted = null)
    {
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try { p.Start(); }
        catch (Exception ex)
        {
            onText($"Could not start '{psi.FileName}': {ex.Message}\n", true);
            return -1;
        }
        onStarted?.Invoke(p);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) cts.CancelAfter(t);
        var timedOut = false;
        var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = new object();
        var closed = false;
        using var reg = cts.Token.Register(() =>
        {
            timedOut = !ct.IsCancellationRequested;
            KillTree(p);
            _ = Task.Delay(OutputGrace).ContinueWith(_ => givenUp.TrySetResult(), TaskScheduler.Default);
        });

        var outTask = Pump(p.StandardOutput, false);
        var errTask = Pump(p.StandardError, true);
        // A process that left the tree survives the kill and can hold the output open for good: it is not waited for.
        var read = Task.WhenAll(outTask, errTask);
        // Awaited when it is the one that ended, so that a failure while taking the output reaches the caller.
        if (await Task.WhenAny(read, givenUp.Task).ConfigureAwait(false) == read) await read.ConfigureAwait(false);
        lock (forwarding) closed = true; // nothing reaches the caller once this returns
        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

        if (timedOut) onText($"\n⏱ Stopped: exceeded the {timeout!.Value.TotalSeconds:0}s time limit.\n", true);
        return p.ExitCode;

        async Task Pump(StreamReader reader, bool isError)
        {
            var buf = new char[8192];
            var pending = new StringBuilder();
            int n;
            try
            {
                while ((n = await reader.ReadAsync(buf, CancellationToken.None).ConfigureAwait(false)) > 0)
                {
                    pending.Append(buf, 0, n);
                    var s = pending.ToString();
                    var start = 0;
                    int nl;
                    while ((nl = s.IndexOf('\n', start)) >= 0)
                    {
                        Forward(s.Substring(start, nl - start + 1), isError);
                        start = nl + 1;
                    }
                    var rest = s[start..];
                    pending.Clear();
                    if (rest.Length == 0) continue;
                    var mark = rest.IndexOf('\u001e');
                    if (mark < 0) Forward(rest, isError);
                    else
                    {
                        if (mark > 0) Forward(rest[..mark], isError);
                        pending.Append(rest, mark, rest.Length - mark);
                    }
                }
                if (pending.Length > 0) Forward(pending.ToString(), isError);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { } // the pipe was closed under a read that had been given up
        }

        void Forward(string text, bool isError)
        {
            lock (forwarding)
                if (!closed) onText(text, isError);
        }
    }

    /// <summary>How long output is still read after the process was killed.</summary>
    static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(2);

    /// <summary>Runs to completion and returns (exit code, combined output). For short probes such as `docker ps`.</summary>
    public static async Task<(int Code, string Output)> Capture(string exe, IEnumerable<string> args, string? cwd = null,
        IDictionary<string, string?>? env = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        var gate = new object();
        var code = await Stream(Info(exe, args, cwd, env), (s, _) => { lock (gate) sb.Append(s); }, ct, timeout ?? TimeSpan.FromSeconds(30));
        return (code, sb.ToString());
    }

    public static void KillTree(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch { /* already gone */ }
    }

    public static string? Which(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var extra = OperatingSystem.IsWindows()
            ? Array.Empty<string>()
            : new[] { "/usr/local/bin", "/opt/homebrew/bin", "/usr/bin", "/Applications/Docker.app/Contents/Resources/bin" };
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(extra))
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }
}
