using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Which linked database a program gets from Pg.Connection().</summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class DefaultConnectionTests : IDisposable
{
    readonly DbService db = new(new ProjectService(new SdkService(), new NuGetService()));
    readonly List<string> saved = [];

    public void Dispose() => saved.ForEach(db.Remove);

    ConnectionInfo Add(string provider, string? name = null)
    {
        var info = db.Add(name ?? $"{provider}-{Guid.NewGuid().ToString("N")[..6]}", provider, "Data Source=" + Guid.NewGuid().ToString("N"));
        saved.Add(info.Id);
        return info;
    }

    Dictionary<string, string?> Env(string template, params ConnectionInfo[] linked) =>
        db.EnvFor(new ProjectInfo { Template = template, Connections = [.. linked.Select(c => c.Id)] }, "project");

    [Theory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("sqlserver")]
    public void A_server_template_takes_the_first_linked_database_of_its_own_kind(string kind)
    {
        var others = DbService.Providers.Where(p => p != kind).Select(p => Add(p)).ToArray();
        // Named "default", it writes the same variable Pg.Connection() reads.
        var trap = Add(others[0].Provider, "default");
        var first = Add(kind);
        var second = Add(kind);

        var env = Env(kind, [.. others, first, trap, second]);
        Assert.Equal(first.ConnectionString, env["PG_CONN_DEFAULT"]);
        Assert.Equal(kind, env["PG_PROVIDER_DEFAULT"]);
        // Every linked database is still there under its own name.
        Assert.All([.. others, first, second], c => Assert.Equal(c.ConnectionString, env["PG_CONN_" + c.Name.ToUpperInvariant().Replace('-', '_')]));

        Assert.Equal(second.ConnectionString, Env(kind, second, first)["PG_CONN_DEFAULT"]);
    }

    [Theory]
    [InlineData("postgres", "PostgreSQL")]
    [InlineData("mysql", "MySQL")]
    [InlineData("sqlserver", "SQL Server")]
    public void A_server_template_gets_no_database_of_another_kind(string kind, string label)
    {
        var others = DbService.Providers.Where(p => p != kind).Select(p => Add(p)).ToArray();
        var trap = Add(others[0].Provider, "default");

        var env = Env(kind, [.. others, trap]);

        // A null value takes the variable out of the program's environment, also one the app itself inherited.
        Assert.Null(env["PG_CONN_DEFAULT"]);
        Assert.Null(env["PG_PROVIDER_DEFAULT"]);
        Assert.Equal(label, env["PG_DEFAULT_NEEDS"]);
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("efsqlite")]
    [InlineData("blank")]
    [InlineData("no-longer-a-template")]
    public void Other_projects_take_the_first_linked_database(string template)
    {
        var first = Add("sqlserver");
        var second = Add("sqlite");

        var env = Env(template, first, second);

        Assert.Equal(first.ConnectionString, env["PG_CONN_DEFAULT"]);
        Assert.Equal("sqlserver", env["PG_PROVIDER_DEFAULT"]);
        Assert.False(env.ContainsKey("PG_DEFAULT_NEEDS"));
    }
}
