namespace Playground.App.Core;

/// <summary>Well-known folders. Everything lives under one visible home folder (override with PG_HOME).</summary>
public static class Paths
{
    public static readonly string Home = ResolveHome();

    public static string Projects => Dir(Path.Combine(Home, "Projects"));
    public static string Data => Dir(Path.Combine(Home, ".data"));
    public static string Exports => Dir(Path.Combine(Home, "Exports"));
    public static string DotnetRoot => Dir(Path.Combine(Data, "dotnet"));
    public static string ConnectionsFile => Path.Combine(Data, "connections.json");
    public static string SdkIndexCache => Path.Combine(Data, "releases-index.json");
    public static string InstallScript => Path.Combine(Data, OperatingSystem.IsWindows() ? "dotnet-install.ps1" : "dotnet-install.sh");

    static string ResolveHome()
    {
        var env = Environment.GetEnvironmentVariable("PG_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PlaygroundDotNet");
    }

    static string Dir(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Writes a file only the current user can read (connection strings hold passwords). Mode is set before the secret is written.</summary>
    public static void WriteSecret(string path, string content)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!File.Exists(path)) File.WriteAllBytes(path, []);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.WriteAllText(path, content);
    }

    /// <summary>Resolves <paramref name="relative"/> inside <paramref name="root"/>; throws when it escapes the root.</summary>
    public static string Inside(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('\\', '/')));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootFull, cmp)) throw new ApiException(400, "Path escapes the project folder.");

        // Never follow symlinks / junctions: a link inside the project could point anywhere on disk.
        var cur = rootFull.TrimEnd(Path.DirectorySeparatorChar);
        foreach (var part in full[rootFull.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            var info = new FileInfo(cur);
            if (!info.Exists && !Directory.Exists(cur)) break;
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ApiException(400, "Symbolic links are not followed.");
        }
        return full;
    }
}

public sealed class ApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
