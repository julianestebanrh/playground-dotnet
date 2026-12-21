using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed record DockerStatus(bool Installed, bool Running, string? Version, string? Error);
public sealed record ContainerState(string Id, string Name, string State, string Status, string Image, int Port, string Kind, string? ConnectionId);
public sealed record DbKind(string Kind, string Label, string Image, int InternalPort, string DataPath, string Password, bool NeedsEula, string? Note);

/// <summary>Creates throwaway database containers bound to 127.0.0.1 only, labelled so they can be listed and cleaned up.</summary>
public sealed partial class DockerService(DbService db)
{
    const string Label = "playground.net=1";

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,30}$")]
    private static partial Regex NameRx();

    public static readonly IReadOnlyList<DbKind> Kinds =
    [
        new("postgres", "PostgreSQL 17", "postgres:17", 5432, "/var/lib/postgresql/data", "playground", false, null),
        new("mysql", "MySQL 8.4", "mysql:8.4", 3306, "/var/lib/mysql", "playground", false, null),
        new("sqlserver", "SQL Server 2022", "mcr.microsoft.com/mssql/server:2022-latest", 1433, "/var/opt/mssql", "Playground_123", true,
            RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? "Runs under x86 emulation on Apple Silicon: enable Rosetta in Docker Desktop. Slower to start."
                : null),
    ];

    static string? Exe => Proc.Which("docker");

    public async Task<DockerStatus> StatusAsync(CancellationToken ct)
    {
        var exe = Exe;
        if (exe is null) return new DockerStatus(false, false, null, "Docker is not installed. Get Docker Desktop to use containers.");
        var (code, output) = await Proc.Capture(exe, ["version", "--format", "{{.Server.Version}}"], timeout: TimeSpan.FromSeconds(8), ct: ct);
        if (code == 0 && output.Trim().Length > 0) return new DockerStatus(true, true, output.Trim(), null);
        return new DockerStatus(true, false, null, "Docker is installed but not running. Start Docker Desktop and try again.");
    }

    public async Task<List<ContainerState>> ListAsync(CancellationToken ct)
    {
        var exe = Exe;
        if (exe is null) return [];
        var (code, output) = await Proc.Capture(exe, ["ps", "-a", "--filter", $"label={Label}", "--format", "{{json .}}"], timeout: TimeSpan.FromSeconds(10), ct: ct);
        if (code != 0) return [];
        var conns = db.All();
        var list = new List<ContainerState>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                string S(string n) => r.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";
                var name = S("Names");
                var conn = conns.FirstOrDefault(c => c.Docker?.Container == name);
                list.Add(new ContainerState(S("ID"), name, S("State"), S("Status"), S("Image"), conn?.Docker?.Port ?? 0, conn?.Docker?.Kind ?? "", conn?.Id));
            }
            catch { }
        }
        return list;
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async Task<ConnectionInfo?> CreateAsync(string kind, string name, bool acceptEula, Action<string> log, CancellationToken ct)
    {
        var spec = Kinds.FirstOrDefault(k => k.Kind == kind) ?? throw new ApiException(400, "Unknown database kind.");
        if (spec.NeedsEula && !acceptEula) throw new ApiException(400, "You must accept the SQL Server license terms to create this container.");
        name = string.IsNullOrWhiteSpace(name) ? kind : name.Trim().ToLowerInvariant();
        if (!NameRx().IsMatch(name)) throw new ApiException(400, "Name may contain lowercase letters, digits, '-' and '_'.");

        var status = await StatusAsync(ct);
        if (!status.Running) throw new ApiException(409, status.Error ?? "Docker is not available.");

        var container = $"pg-{name}";
        var port = FreePort();
        var args = new List<string> { "run", "-d", "--name", container, "--label", Label,
            "-p", $"127.0.0.1:{port}:{spec.InternalPort}", "-v", $"pgvol-{name}:{spec.DataPath}" };

        switch (kind)
        {
            case "postgres": args.AddRange(["-e", $"POSTGRES_PASSWORD={spec.Password}", "-e", "POSTGRES_DB=playground"]); break;
            case "mysql": args.AddRange(["-e", $"MYSQL_ROOT_PASSWORD={spec.Password}", "-e", "MYSQL_DATABASE=playground"]); break;
            case "sqlserver":
                args.AddRange(["-e", "ACCEPT_EULA=Y", "-e", $"MSSQL_SA_PASSWORD={spec.Password}", "-e", "MSSQL_PID=Developer"]);
                if (RuntimeInformation.OSArchitecture == Architecture.Arm64) args.AddRange(["--platform", "linux/amd64"]);
                break;
        }
        args.Add(spec.Image);

        log($"Starting {spec.Label} on 127.0.0.1:{port} (first run downloads the image)…\n");
        var code = await Proc.Stream(Proc.Info(Exe!, args, null, null), (s, _) => log(s), ct, TimeSpan.FromMinutes(15));
        if (code != 0) return null;

        var cs = DbService.BuildConnectionString(kind, port, spec.Password);
        log("Waiting for the database to accept connections…\n");
        var deadline = DateTime.UtcNow.AddSeconds(kind == "sqlserver" ? 150 : 75);
        string? lastError = null;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            // SQL Server has no MSSQL_DATABASE: probe through master, the playground database is created below.
            var t = await db.TestRawAsync(kind, kind == "sqlserver" ? cs.Replace("Database=playground", "Database=master") : cs, ct);
            if (t.Ok) { log($"Ready ({t.Version}).\n"); break; }
            lastError = t.Error;
            await Task.Delay(1500, ct);
        }
        if (DateTime.UtcNow >= deadline) log($"The container is running but did not answer yet ({lastError}). You can retry the connection test in a moment.\n");

        var info = db.Add(name, kind, cs, new DockerInfo { Container = container, Image = spec.Image, Port = port, Kind = kind });
        if (kind == "sqlserver" && DateTime.UtcNow < deadline)
        {
            // Templates call EnsureDeleted/EnsureCreated on the connection's database: never let that be master.
            var error = await db.ExecRawAsync(kind, cs.Replace("Database=playground", "Database=master"), "IF DB_ID('playground') IS NULL CREATE DATABASE playground", ct);
            if (error is not null) log($"Could not create the 'playground' database: {error}\n");
        }
        return info;
    }

    public async Task<(bool Ok, string Output)> ActAsync(string container, string action, CancellationToken ct)
    {
        if (!container.StartsWith("pg-") || !NameRx().IsMatch(container["pg-".Length..])) throw new ApiException(400, "Not a Playground container.");
        var exe = Exe ?? throw new ApiException(409, "Docker is not installed.");
        List<string> args = action switch
        {
            "start" => ["start", container],
            "stop" => ["stop", "-t", "5", container],
            "remove" => ["rm", "-f", "-v", container],
            _ => throw new ApiException(400, "Unknown action."),
        };
        var (code, output) = await Proc.Capture(exe, args, timeout: TimeSpan.FromSeconds(60), ct: ct);
        if (code == 0 && action == "remove")
        {
            var vol = "pgvol-" + container["pg-".Length..];
            await Proc.Capture(exe, ["volume", "rm", "-f", vol], timeout: TimeSpan.FromSeconds(20), ct: ct);
            var conn = db.All().FirstOrDefault(c => c.Docker?.Container == container);
            if (conn is not null) db.Remove(conn.Id);
        }
        return (code == 0, output.Trim());
    }
}
