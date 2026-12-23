using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed record PackageHit(string Id, string Version, string? Description, string? Authors, long Downloads, bool Verified, string? Icon, string[] Tags);

/// <summary>Search and version lookup against the public nuget.org v3 API.</summary>
public sealed partial class NuGetService
{
    const string SearchUrl = "https://azuresearch-usnc.nuget.org/query";
    const string FlatUrl = "https://api.nuget.org/v3-flatcontainer";

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,100}$")]
    public static partial Regex IdRx();

    readonly ConcurrentDictionary<string, (DateTime At, List<string> Versions)> _versions = new(StringComparer.OrdinalIgnoreCase);

    public async Task<List<PackageHit>> SearchAsync(string query, bool prerelease, CancellationToken ct)
    {
        var url = $"{SearchUrl}?q={Uri.EscapeDataString(query ?? "")}&take=24&prerelease={(prerelease ? "true" : "false")}&semVerLevel=2.0.0";
        using var stream = await Net.Client.GetStreamAsync(url, ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var list = new List<PackageHit>();
        foreach (var e in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            string? S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string[] Arr(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
            list.Add(new PackageHit(
                S("id") ?? "", S("version") ?? "", S("description"), string.Join(", ", Arr("authors")),
                e.TryGetProperty("totalDownloads", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0,
                e.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.True,
                S("iconUrl"), Arr("tags").Take(5).ToArray()));
        }
        return list;
    }

    /// <summary>All versions, newest first.</summary>
    public async Task<List<string>> VersionsAsync(string id, CancellationToken ct)
    {
        if (!IdRx().IsMatch(id)) throw new ApiException(400, "Invalid package id.");
        if (_versions.TryGetValue(id, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(30)) return c.Versions;
        using var stream = await Net.Client.GetStreamAsync($"{FlatUrl}/{id.ToLowerInvariant()}/index.json", ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var all = doc.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetString()!).Reverse().ToList();
        _versions[id] = (DateTime.UtcNow, all);
        return all;
    }

    /// <summary>
    /// The stable version worth updating to, or null. <paramref name="alignedMajor"/> pins packages that follow the
    /// framework (EF Core, Microsoft.Extensions, …) to the project's major.
    /// </summary>
    public static string? NewerVersion(IReadOnlyList<string> newestFirst, string current, int? alignedMajor)
    {
        var at = 0;
        while (at < newestFirst.Count && !string.Equals(newestFirst[at], current, StringComparison.OrdinalIgnoreCase)) at++;
        if (at == newestFirst.Count) return null; // floating or unknown version
        return newestFirst.Take(at).FirstOrDefault(v => !v.Contains('-') && (alignedMajor is not { } major || v.StartsWith(major + ".")));
    }

    /// <summary>Latest stable version, preferring one whose major matches <paramref name="major"/>. Null when offline.</summary>
    public async Task<string?> LatestAsync(string id, int? major, CancellationToken ct)
    {
        try
        {
            var all = await VersionsAsync(id, ct);
            var stable = all.Where(v => !v.Contains('-')).ToList();
            if (major is { } m)
            {
                var aligned = stable.FirstOrDefault(v => v.StartsWith(m + "."));
                if (aligned is not null) return aligned;
            }
            return stable.FirstOrDefault() ?? all.FirstOrDefault();
        }
        catch { return null; }
    }
}
