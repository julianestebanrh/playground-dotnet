using System.Text.Json;
using MySqlConnector;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>The "MySQL (Docker)" template: the project it creates builds, and its SQL reaches the Queries tab.</summary>
[Collection("dotnet root")] // restores and builds for real, so it must not see the fake runtime of the uninstall tests
public sealed class MySqlTemplateTests : IAsyncLifetime
{
    const string Provider = "Microting.EntityFrameworkCore.MySql";

    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly DbService db;
    readonly Runner runner;
    readonly List<string> created = [];

    public MySqlTemplateTests()
    {
        projects = new ProjectService(sdks, new NuGetService());
        db = new DbService(projects);
        runner = new Runner(projects, sdks, db);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var name in created)
        {
            await runner.StopWarmAsync(name);
            projects.Delete(name);
        }
    }

    async Task<ProjectInfo> New(SdkInfo sdk)
    {
        var info = await projects.CreateAsync("mysql-" + Guid.NewGuid().ToString("N")[..6], "mysql", sdk.Version, CancellationToken.None);
        created.Add(info.Name);
        return info;
    }

    async Task<List<JsonElement>> Run(string name)
    {
        var events = new List<JsonElement>();
        await foreach (var ev in runner.Start(name, new RunOptions(null, 180, false)).Events.Reader.ReadAllAsync())
            events.Add(JsonSerializer.SerializeToElement(ev));
        return events;
    }

    static string All(IEnumerable<JsonElement> events) => string.Join("\n", events.Select(e => e.GetRawText()));

    /// <summary>One SDK of each major from 10 on: the provider has a version for each.</summary>
    IEnumerable<SdkInfo> Sdks() => sdks.Installed().Where(s => s.Major >= 10 && !s.Preview).DistinctBy(s => s.Major);

    [SdkFact]
    public async Task The_provider_follows_the_major_of_the_sdk()
    {
        foreach (var sdk in Sdks())
        {
            var info = await New(sdk);
            var package = Assert.Single(projects.Packages(info.Name), p => p.Id == Provider);
            Assert.StartsWith($"{sdk.Major}.", package.Version);
            Assert.Equal(sdk.Major, ProjectService.AlignedMajor(Provider, info));
        }
    }

    /// <summary>Without a database the program still has to build: it fails only when it asks for the connection.</summary>
    [SdkFact]
    public async Task The_project_builds_and_asks_for_a_linked_database()
    {
        foreach (var sdk in Sdks())
        {
            var events = await Run((await New(sdk)).Name);
            Assert.Contains("is linked to this project", All(events));
        }
    }

    /// <summary>The program recreates its database with whatever Pg.Connection() gives it: never another kind's string.</summary>
    [SdkFact]
    public async Task A_linked_database_of_another_kind_is_not_handed_to_the_program()
    {
        var name = (await New(Sdks().First())).Name;
        var saved = db.Add(name, "sqlserver", "Server=127.0.0.1,1;TrustServerCertificate=True");
        try
        {
            projects.LinkDatabase(name, saved.Id);
            var output = All(await Run(name));
            Assert.True(output.Contains("No MySQL database is linked to this project"), output);
        }
        finally { db.Remove(saved.Id); }
    }

    [SdkFact(SdkNeed.Net8)]
    public async Task An_sdk_the_provider_has_no_version_for_is_refused()
    {
        var old = sdks.Installed().First(s => s.Major < 9);
        var ex = await Assert.ThrowsAsync<ApiException>(() => New(old));
        Assert.Equal(400, ex.Status);
        Assert.Contains(".NET 9", ex.Message);
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task It_runs_against_a_server_and_reports_its_sql()
    {
        // The program drops and creates its database: never the one the other server tests share.
        var cs = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!)
        {
            Database = "template_" + Guid.NewGuid().ToString("N")[..8],
        }.ConnectionString;
        try
        {
            foreach (var sdk in Sdks())
            {
                var name = (await New(sdk)).Name;
                var other = db.Add(name + "-other", "sqlserver", "Server=127.0.0.1,1;TrustServerCertificate=True");
                var saved = db.Add(name, "mysql", cs);
                try
                {
                    projects.LinkDatabase(name, other.Id); // switched on first, as in a project with several
                    projects.LinkDatabase(name, saved.Id);
                    var events = await Run(name);

                    var done = events.Single(e => e.TryGetProperty("t", out var t) && t.GetString() == "done");
                    Assert.True(done.GetProperty("ok").GetBoolean(), All(events));
                    var sql = All(events.Where(e => e.TryGetProperty("k", out var k) && k.GetString() == "sql"));
                    Assert.Contains("SELECT", sql);
                    Assert.Contains("\"mysql\"", sql);
                    Assert.Contains("Per category", All(events));
                }
                finally { db.Remove(saved.Id); db.Remove(other.Id); }
            }
        }
        finally
        {
            var server = new MySqlConnectionStringBuilder(cs);
            var database = server.Database;
            server.Database = "";
            await using var conn = new MySqlConnection(server.ConnectionString);
            await conn.OpenAsync();
            await using var drop = new MySqlCommand($"drop database if exists `{database}`", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
