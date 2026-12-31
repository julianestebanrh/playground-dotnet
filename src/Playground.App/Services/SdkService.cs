using System.Text.Json;
using System.Text.RegularExpressions;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed record SdkInfo(string Version, int Major, string Channel, string Root, string Dotnet, bool Managed, bool Preview, bool Lts)
{
    /// <summary>The variables that keep <see cref="Dotnet"/> on its own SDKs and runtimes. A new copy each time: callers add to it.</summary>
    internal Dictionary<string, string?> PinnedEnv() => new() { ["DOTNET_ROOT"] = Root, ["DOTNET_MULTILEVEL_LOOKUP"] = "0" };
}

public sealed record ChannelInfo(string Channel, string LatestSdk, string LatestRuntime, string Support, string ReleaseType, string? Eol, bool Installed);

/// <summary>Where a running install is: "preparing", "downloading" (bytes so far, total when known) or "extracting".</summary>
public sealed record InstallProgress(string Phase, long Bytes = 0, long? Total = null);

public sealed record InstallResult(bool Ok, bool UpToDate);

internal sealed record InstallCommand(string Exe, List<string> Args, Dictionary<string, string?> Env);

/// <summary>
/// Discovers installed SDKs (system + app-managed) and installs more through Microsoft's official dotnet-install script
/// into a private folder, so no admin rights are needed and the system install is never touched.
/// </summary>
public sealed partial class SdkService
{
    static readonly string Exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)(-.+)?$")]
    private static partial Regex VersionRx();

    [GeneratedRegex(@"^\d+\.\d+(\.\d{3}xx)?$|^\d+\.\d+\.\d{3,4}(-[A-Za-z0-9.]+)?$")]
    private static partial Regex RequestRx();

    readonly Func<IEnumerable<(string Root, bool Managed)>> roots;

    public SdkService() => roots = CandidateRoots;

    /// <summary>For tests: looks for SDKs in these folders only, to stand in for a machine that lacks some.</summary>
    internal SdkService(IReadOnlyList<string> only) => roots = () => only.Select(root => (root, false));

    public IReadOnlyList<SdkInfo> Installed()
    {
        var found = new Dictionary<string, SdkInfo>();
        foreach (var (root, managed) in roots())
        {
            var sdkDir = Path.Combine(root, "sdk");
            var dotnet = Path.Combine(root, Exe);
            if (!Directory.Exists(sdkDir) || !File.Exists(dotnet)) continue;
            foreach (var dir in Directory.EnumerateDirectories(sdkDir))
            {
                var name = Path.GetFileName(dir);
                var m = VersionRx().Match(name);
                if (!m.Success || found.ContainsKey(name)) continue;
                var major = int.Parse(m.Groups[1].Value);
                found[name] = new SdkInfo(name, major, $"{major}.{m.Groups[2].Value}", root, dotnet, managed,
                    m.Groups[4].Success, major % 2 == 0);
            }
        }
        return found.Values.OrderByDescending(s => Sort(s.Version)).ToList();
    }

    static (int, int, int, int) Sort(string v)
    {
        var m = VersionRx().Match(v);
        if (!m.Success) return default;
        return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), m.Groups[4].Success ? 0 : 1);
    }

    public SdkInfo? Find(string? version) =>
        string.IsNullOrWhiteSpace(version) ? null : Installed().FirstOrDefault(s => s.Version == version);

    /// <summary>Prefers the newest stable LTS SDK, then the newest stable, then anything.</summary>
    public SdkInfo? Default()
    {
        var all = Installed();
        return all.FirstOrDefault(s => !s.Preview && s.Lts) ?? all.FirstOrDefault(s => !s.Preview) ?? all.FirstOrDefault();
    }

    public SdkInfo Resolve(string? version) =>
        Find(version) ?? Default() ?? throw new ApiException(409, "No .NET SDK found. Install one from the SDKs panel.");

    // What dotnet answered for a folder whose SDK is not installed: the editor asks on every request, and dotnet is a process.
    readonly Dictionary<string, (string Asked, Task<SdkInfo?> Answer, DateTime At)> picks = new();

    /// <summary>A refusal is asked again after this: an SDK may have been half installed then, or dotnet too slow to answer.</summary>
    internal TimeSpan RefusalTime { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The SDK that works on the project in <paramref name="dir"/>: the one it names or, when that one is not installed,
    /// the one dotnet picks for the folder's global.json. Null when no installed SDK satisfies that file.
    /// Done at once for an installed SDK that global.json asks for too; otherwise dotnet runs in the folder, so await
    /// it before taking a lock.
    /// </summary>
    public Task<SdkInfo?> ForProjectAsync(string? version, string dir)
    {
        var named = Find(version);
        // The toolbar writes both files alike; a global.json edited by hand may ask for something else.
        if (named is not null && PinnedIn(dir) is var pin && (pin is null || pin == named.Version)) return Task.FromResult<SdkInfo?>(named);
        var preferred = named?.Dotnet ?? Resolve(null).Dotnet; // refuses when there is no SDK at all
        var installed = Installed();
        var asked = $"{version}|{File.GetLastWriteTimeUtc(Path.Combine(dir, "global.json")).Ticks}|{string.Join(';', installed.Select(s => s.Dotnet + s.Version))}";
        lock (picks)
        {
            if (picks.TryGetValue(dir, out var known) && known.Asked == asked
                && (!known.Answer.IsCompleted || known.Answer is { IsCompletedSuccessfully: true, Result: not null } || DateTime.UtcNow - known.At < RefusalTime))
                return known.Answer;
            var answer = named is null ? AskAsync(installed, preferred, dir) : AcceptedAsync(named, dir);
            picks[dir] = (asked, answer, DateTime.UtcNow);
            return answer;
        }
    }

    /// <summary>The version the folder's global.json asks for, or null when it asks for none or cannot be read.</summary>
    static string? PinnedIn(string dir)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "global.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return json.RootElement.TryGetProperty("sdk", out var sdk) && sdk.TryGetProperty("version", out var version)
                ? version.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>The named SDK, when its dotnet accepts the folder's global.json, whichever version of its own that picks.</summary>
    static async Task<SdkInfo?> AcceptedAsync(SdkInfo named, string dir) =>
        (await Proc.Capture(named.Dotnet, ["--version"], dir)).Code == 0 ? named : null;

    static async Task<SdkInfo?> AskAsync(IReadOnlyList<SdkInfo> installed, string preferred, string dir)
    {
        // Each dotnet only sees its own folder, so every one is asked, the preferred SDK's first.
        foreach (var dotnet in installed.Select(s => s.Dotnet).Distinct().OrderByDescending(d => d == preferred))
        {
            var (code, output) = await Proc.Capture(dotnet, ["--version"], dir);
            if (code != 0) continue;
            var lines = output.Split('\n').Select(l => l.Trim()).ToHashSet();
            if (installed.FirstOrDefault(s => s.Dotnet == dotnet && lines.Contains(s.Version)) is { } sdk) return sdk;
        }
        return null;
    }

    public async Task<SdkInfo> RequireForProjectAsync(string? version, string dir) =>
        await ForProjectAsync(version, dir) ?? throw new ApiException(409, Refusal(version, dir));

    /// <summary>Why <see cref="ForProjectAsync"/> found no SDK: the one the project names, or what its global.json asks for.</summary>
    public string Refusal(string? version, string dir) =>
        Find(version) is not null && PinnedIn(dir) is { } pin
            ? $"This project's global.json asks for SDK {pin}, which is not installed. Fix that file, or install the SDK from the SDKs panel."
            : (version is null ? "The SDK this project's global.json asks for" : $"SDK {version}")
              + " is not installed. Pick an installed one in the toolbar, or install one from the SDKs panel.";

    static IEnumerable<(string Root, bool Managed)> CandidateRoots()
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var list = new List<(string, bool)>();
        void Add(string? p, bool managed)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                var full = Path.GetFullPath(p);
                if (seen.Add(full)) list.Add((full, managed));
            }
            catch { }
        }

        Add(Paths.DotnetRoot, true);
        Add(Environment.GetEnvironmentVariable("DOTNET_ROOT"), false);

        var onPath = Proc.Which("dotnet");
        if (onPath is not null)
        {
            try
            {
                var target = new FileInfo(onPath).ResolveLinkTarget(true)?.FullName ?? onPath;
                Add(Path.GetDirectoryName(target), false);
            }
            catch { }
        }

        if (OperatingSystem.IsWindows())
        {
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"), false);
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"), false);
        }
        else
        {
            Add("/usr/local/share/dotnet", false);
            Add("/usr/share/dotnet", false);
            Add("/usr/lib/dotnet", false);
            Add("/opt/homebrew/opt/dotnet/libexec", false);
        }
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"), false);
        return list;
    }

    // ───────────────────────── available channels ─────────────────────────

    const string IndexUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json";
    (DateTime At, List<ChannelInfo> Items)? _channels;

    public async Task<(List<ChannelInfo> Channels, bool Offline)> AvailableAsync(CancellationToken ct)
    {
        var installed = Installed().Select(s => s.Channel).ToHashSet();
        if (_channels is { } c && DateTime.UtcNow - c.At < TimeSpan.FromHours(6))
            return (Mark(c.Items, installed), false);

        string? json = null;
        var offline = false;
        try
        {
            json = await Net.Client.GetStringAsync(IndexUrl, ct);
            await File.WriteAllTextAsync(Paths.SdkIndexCache, json, ct);
        }
        catch
        {
            offline = true;
            if (File.Exists(Paths.SdkIndexCache)) json = await File.ReadAllTextAsync(Paths.SdkIndexCache, ct);
        }
        if (json is null) return ([], true);

        var items = ParseChannels(json);
        if (!offline) _channels = (DateTime.UtcNow, items);
        return (Mark(items, installed), offline);

        static List<ChannelInfo> Mark(List<ChannelInfo> src, HashSet<string> installed) =>
            src.Select(i => i with { Installed = installed.Contains(i.Channel) }).ToList();
    }

    /// <summary>
    /// Supported channels plus the out-of-support ones from .NET 6 on: people still need them to reproduce or maintain old code.
    /// </summary>
    internal static List<ChannelInfo> ParseChannels(string json)
    {
        var items = new List<ChannelInfo>();
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.GetProperty("releases-index").EnumerateArray())
        {
            string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var phase = S("support-phase");
            var channel = S("channel-version");
            if (phase == "eol" && !(int.TryParse(channel.Split('.')[0], out var major) && major >= 6)) continue;
            items.Add(new ChannelInfo(channel, S("latest-sdk"), S("latest-runtime"), phase, S("release-type"),
                string.IsNullOrEmpty(S("eol-date")) ? null : S("eol-date"), false));
        }
        return items;
    }

    // ───────────────────────── install / uninstall ─────────────────────────

    /// <summary>Installs a channel ("10.0", "9.0.1xx") or an exact version into the managed root.</summary>
    public async Task<InstallResult> InstallAsync(string request, bool preview, Action<string> log, Action<InstallProgress> progress, CancellationToken ct)
    {
        if (!RequestRx().IsMatch(request)) throw new ApiException(400, "Invalid SDK channel or version.");

        progress(new("preparing"));
        log("Preparing the official dotnet-install script…\n");
        await EnsureScriptAsync(ct);

        // We choose the download path so its size can be watched: the script itself reports no progress.
        var archive = Path.Combine(Paths.Data, $"sdk-download-{Guid.NewGuid():N}.tmp");
        var command = BuildInstallCommand(OperatingSystem.IsWindows(), Paths.InstallScript, Paths.DotnetRoot, request, preview, archive);
        var total = await ArchiveSizeAsync(command, ct);

        log($"Installing .NET SDK {request} into {Paths.DotnetRoot}\n");
        var upToDate = false;
        var extracting = false;
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = WatchDownloadAsync(archive, total, () => Volatile.Read(ref extracting), progress, watching.Token);
        try
        {
            var code = await Proc.Stream(Proc.Info(command.Exe, command.Args, Paths.Data, command.Env), (s, _) =>
            {
                if (s.Contains("is already installed", StringComparison.Ordinal)) upToDate = true;
                if (s.Contains("Extracting", StringComparison.Ordinal))
                {
                    Volatile.Write(ref extracting, true);
                    progress(new("extracting", 0, total));
                }
                log(s);
            }, ct, TimeSpan.FromMinutes(20));
            return new InstallResult(code == 0, code == 0 && upToDate);
        }
        finally
        {
            watching.Cancel();
            await watcher;
            try { File.Delete(archive); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static InstallCommand BuildInstallCommand(bool windows, string script, string installDir, string request, bool preview, string archive)
    {
        var isVersion = Regex.IsMatch(request, @"^\d+\.\d+\.\d{3,4}");
        List<string> args;
        var env = new Dictionary<string, string?>();
        string exe;
        if (windows)
        {
            exe = Proc.Which("powershell") ?? "powershell.exe";
            args = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                    isVersion ? "-Version" : "-Channel", request, "-InstallDir", installDir, "-NoPath", "-ZipPath", archive];
            if (!isVersion && preview) { args.Add("-Quality"); args.Add("preview"); }
            // For .NET 11+ the script switches to tar.gz and whatever `tar` is on PATH; zip is what older SDKs already use.
            env["DOTNET_INSTALL_SKIP_TAR"] = "1";
        }
        else
        {
            exe = "/bin/bash";
            args = [script, isVersion ? "--version" : "--channel", request, "--install-dir", installDir, "--no-path", "--zip-path", archive];
            if (!isVersion && preview) { args.Add("--quality"); args.Add("preview"); }
        }
        return new InstallCommand(exe, args, env);
    }

    [GeneratedRegex(@"URL #0\b.*?(https://\S+)")]
    private static partial Regex PayloadUrlRx();

    /// <summary>Size of what is about to be downloaded (dry run + HEAD), or null: progress then shows without a percentage.</summary>
    static async Task<long?> ArchiveSizeAsync(InstallCommand command, CancellationToken ct)
    {
        try
        {
            var dryRun = command.Args.Append(command.Exe == "/bin/bash" ? "--dry-run" : "-DryRun");
            var (_, output) = await Proc.Capture(command.Exe, dryRun, Paths.Data, command.Env, TimeSpan.FromSeconds(30), ct);
            var url = PayloadUrlRx().Match(output);
            if (!url.Success) return null;
            using var head = new HttpRequestMessage(HttpMethod.Head, url.Groups[1].Value);
            using var response = await Net.Client.SendAsync(head, ct);
            return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or UriFormatException or InvalidOperationException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    static async Task WatchDownloadAsync(string archive, long? total, Func<bool> extracting, Action<InstallProgress> progress, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(500, ct);
                var file = new FileInfo(archive);
                if (!extracting() && file.Exists) progress(new("downloading", file.Length, total));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { /* the script removed the file between the check and the read */ }
    }

    async Task EnsureScriptAsync(CancellationToken ct)
    {
        var path = Paths.InstallScript;
        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(7)) return;
        var url = OperatingSystem.IsWindows() ? "https://dot.net/v1/dotnet-install.ps1" : "https://dot.net/v1/dotnet-install.sh";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var text = await http.GetStringAsync(url, ct);
        await File.WriteAllTextAsync(path, text, ct);
    }

    /// <summary>
    /// What an installed SDK brings along besides its own folder: the runtime it bundles and the name of its workload
    /// manifest folder ("10.0.300" for a stable SDK, "11.0.100-preview.3" for a preview).
    /// </summary>
    sealed record Layout(string? Runtime, string ManifestKey);

    [GeneratedRegex(@"<BundledNETCoreAppPackageVersion>\s*([^<\s]+)\s*</BundledNETCoreAppPackageVersion>")]
    private static partial Regex BundledRuntimeRx();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+\-]*$")]
    private static partial Regex SafeNameRx();

    static Layout ReadLayout(string sdkDir)
    {
        var version = Path.GetFileName(sdkDir);
        string? runtime = null;
        var props = Path.Combine(sdkDir, "Microsoft.NETCoreSdk.BundledVersions.props");
        try
        {
            if (File.Exists(props))
            {
                var m = BundledRuntimeRx().Match(File.ReadAllText(props));
                if (m.Success && SafeNameRx().IsMatch(m.Groups[1].Value)) runtime = m.Groups[1].Value;
            }
        }
        catch (IOException) { /* treated as unknown: nothing beyond the SDK folder is removed */ }

        var v = VersionRx().Match(version);
        var key = version;
        if (v.Success)
        {
            key = $"{v.Groups[1].Value}.{v.Groups[2].Value}.{int.Parse(v.Groups[3].Value) / 100 * 100}";
            if (v.Groups[4].Success) key += "-" + string.Join('.', v.Groups[4].Value.TrimStart('-').Split('.').Take(2));
        }
        return new Layout(runtime, key);
    }

    /// <summary>
    /// Removes an SDK that Playground installed, together with the pieces only it needed (its bundled runtime, targeting packs,
    /// templates and workload manifests), so the disk space is really freed. Anything another installed SDK still uses stays.
    /// System SDKs are never touched.
    /// </summary>
    public void Uninstall(string version)
    {
        var sdk = Find(version) ?? throw new ApiException(404, "SDK not found.");
        if (!sdk.Managed) throw new ApiException(400, "Only SDKs installed by Playground can be removed here.");
        var sdkRoot = Path.Combine(sdk.Root, "sdk");
        var dir = Paths.Inside(sdkRoot, version);
        var removed = ReadLayout(dir);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);

        var remaining = Directory.Exists(sdkRoot)
            ? Directory.EnumerateDirectories(sdkRoot).Where(d => VersionRx().IsMatch(Path.GetFileName(d))).Select(ReadLayout).ToList()
            : [];

        if (remaining.Count == 0)
        {
            // Last managed SDK: nothing in the private folder is needed any more.
            foreach (var d in Directory.EnumerateDirectories(sdk.Root)) Directory.Delete(d, true);
            foreach (var f in Directory.EnumerateFiles(sdk.Root)) File.Delete(f);
            return;
        }

        if (removed.Runtime is { } rt && remaining.All(r => r.Runtime != rt))
        {
            foreach (var parent in new[] { "shared", "packs" })
            {
                var parentDir = Path.Combine(sdk.Root, parent);
                if (!Directory.Exists(parentDir)) continue;
                foreach (var component in Directory.EnumerateDirectories(parentDir)) DeleteChild(sdk.Root, component, rt);
            }
            DeleteChild(sdk.Root, Path.Combine(sdk.Root, "templates"), rt);
            DeleteChild(sdk.Root, Path.Combine(sdk.Root, "host", "fxr"), rt);
        }

        if (remaining.All(r => r.ManifestKey != removed.ManifestKey))
        {
            DeleteChild(sdk.Root, Path.Combine(sdk.Root, "sdk-manifests"), removed.ManifestKey);
            DeleteChild(sdk.Root, Path.Combine(sdk.Root, "metadata", "workloads"), removed.ManifestKey);
        }
    }

    /// <summary>Deletes <c>parent/name</c> if it exists. The path is re-validated to stay inside the managed root.</summary>
    static void DeleteChild(string root, string parent, string name)
    {
        var target = Path.Combine(parent, name);
        if (!Directory.Exists(target)) return;
        var rel = Path.GetRelativePath(root, target);
        Directory.Delete(Paths.Inside(root, rel), true);
    }
}
