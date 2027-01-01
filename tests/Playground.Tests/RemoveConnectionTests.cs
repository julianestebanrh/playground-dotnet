using System.Text.Json;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>A removed connection leaves no project linked: its id, a slug of the name, can be taken again.</summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class RemoveConnectionTests : IDisposable
{
    readonly ProjectService projects = new(new SdkService(), new NuGetService());
    readonly DbService db;
    readonly string name = "c16-" + Guid.NewGuid().ToString("N")[..6];
    readonly List<string> folders = [];

    public RemoveConnectionTests() => db = new(projects);

    public void Dispose()
    {
        folders.ForEach(f => Directory.Delete(f, true));
        foreach (var c in db.All().Where(c => c.Name.StartsWith(name))) db.Remove(c.Id);
    }

    ConnectionInfo Add(string suffix = "", DockerInfo? docker = null) =>
        db.Add(name + suffix, "postgres", "Host=127.0.0.1;Database=" + Guid.NewGuid().ToString("N"), docker);

    string Project(params ConnectionInfo[] linked) => Folder($"{name}-p{folders.Count}", linked);

    string Folder(string project, params ConnectionInfo[] linked)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Paths.Projects, project)).FullName;
        folders.Add(folder);
        var info = new ProjectInfo { Name = project, Template = "postgres", Connections = [.. linked.Select(c => c.Id)] };
        File.WriteAllText(Path.Combine(folder, "playground.json"), JsonSerializer.Serialize(info, Net.Json));
        return project;
    }

    [Fact]
    public void Removing_a_connection_unlinks_it_from_every_project()
    {
        var removed = Add();
        var kept = Add("-kept");
        var first = Project(removed, kept);
        var second = Project(removed);

        db.Remove(removed.Id);

        Assert.Equal([kept.Id], projects.Get(first).Connections);
        Assert.Empty(projects.Get(second).Connections);
        Assert.Null(db.Find(removed.Id));
    }

    [Fact]
    public void A_new_connection_with_the_name_of_a_removed_one_starts_unlinked()
    {
        var old = Add();
        var project = Project(old);

        db.Remove(old.Id);
        var again = Add();

        Assert.Equal(old.Id, again.Id);
        Assert.Empty(projects.Get(project).Connections);
        // The server template drops and recreates its database: it must not get this one.
        Assert.Null(db.EnvFor(projects.Get(project), "project")["PG_CONN_DEFAULT"]);
    }

    [Fact]
    public void A_link_left_behind_by_an_earlier_version_is_dropped_when_its_id_is_taken_again()
    {
        var project = Project(new ConnectionInfo { Id = name });

        var added = Add();

        Assert.Equal(name, added.Id);
        Assert.Empty(projects.Get(project).Connections);
        Assert.Equal(added.Id, db.Find(added.Id)?.Id);
    }

    [Fact]
    public void A_folder_that_is_not_a_valid_project_does_not_block_adding_or_removing()
    {
        Folder($"{name} (1)"); // a copy made by hand: the list shows it, but it cannot be opened

        var added = Add();
        db.Remove(added.Id);

        Assert.Null(db.Find(added.Id));
    }

    [UnixFact("the fake docker is a shell script")]
    public async Task Removing_a_container_unlinks_its_connection()
    {
        // The name matches nothing real, should the real docker ever be the one that runs.
        var container = "pg-" + name;
        var removed = Add(docker: new DockerInfo { Container = container, Kind = "postgres" });
        var project = Project(removed);
        var bin = Directory.CreateTempSubdirectory("pg-fake-docker-").FullName;
        var fake = Path.Combine(bin, "docker");
        File.WriteAllText(fake, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);

            var (ok, _) = await new DockerService(db).ActAsync(container, "remove", CancellationToken.None);

            Assert.True(ok);
            Assert.Null(db.Find(removed.Id));
            Assert.Empty(projects.Get(project).Connections);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
            Directory.Delete(bin, true);
        }
    }
}
