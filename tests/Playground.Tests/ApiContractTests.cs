using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>What the page depends on: the routes under /api, and how a request that fails is answered.</summary>
[Collection("dotnet root")] // saves a connection (one shared file) and creates a project, which needs a real SDK
public sealed class ApiContractTests : IAsyncLifetime
{
    static readonly string[] Routes =
    [
        "GET /api/state",
        "GET /api/templates",
        "PUT /api/prefs",
        "POST /api/reveal",

        "GET /api/projects",
        "POST /api/projects",
        "GET /api/projects/{name}",
        "DELETE /api/projects/{name}",
        "POST /api/projects/{name}/rename",
        "POST /api/projects/{name}/export",
        "POST /api/projects/import",
        "POST /api/projects/{name}/duplicate",
        "POST /api/projects/{name}/clean",
        "PUT /api/projects/{name}/settings",

        "GET /api/projects/{name}/file",
        "PUT /api/projects/{name}/file",
        "DELETE /api/projects/{name}/file",
        "POST /api/projects/{name}/files",
        "POST /api/projects/{name}/file/rename",

        "GET /api/projects/{name}/packages/updates",
        "POST /api/projects/{name}/packages",
        "DELETE /api/projects/{name}/packages/{id}",
        "GET /api/nuget/search",
        "GET /api/nuget/{id}/versions",

        "POST /api/projects/{name}/code/open",
        "POST /api/projects/{name}/code/complete",
        "POST /api/projects/{name}/code/resolve",
        "POST /api/projects/{name}/code/hover",
        "POST /api/projects/{name}/code/signature",
        "POST /api/projects/{name}/code/format",
        "POST /api/projects/{name}/code/fixes",
        "POST /api/projects/{name}/code/diagnostics",

        "POST /api/projects/{name}/run",
        "POST /api/projects/{name}/stop",
        "POST /api/projects/{name}/stdin",
        "GET /api/projects/{name}/history",
        "GET /api/projects/{name}/baseline",
        "PUT /api/projects/{name}/baseline",

        "GET /api/sdks",
        "GET /api/sdks/available",
        "POST /api/sdks/install",
        "DELETE /api/sdks/{version}",

        "GET /api/db/connections",
        "POST /api/db/connections",
        "DELETE /api/db/connections/{id}",
        "POST /api/db/test",
        "POST /api/projects/{name}/explain",
        "POST /api/db/explain",
        "POST /api/db/benchmark",
        "POST /api/db/query",
        "GET /api/db/schema",

        "GET /api/docker/status",
        "GET /api/docker/kinds",
        "GET /api/docker/containers",
        "POST /api/docker/create",
        "POST /api/docker/{container}/{action}",
    ];

    readonly WebApplication app = Playground.App.Program.Build([], 0);
    HttpClient http = null!;

    public async Task InitializeAsync()
    {
        // A failure nothing in the app expects; added here so that no real defect has to be kept around to cause one.
        app.MapGet("/api/test/unexpected", IResult () => throw new InvalidOperationException("Something broke."));
        await app.StartAsync();
        // No cookie handling of its own: the header below is the launch secret the window receives as a cookie.
        http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.First()) };
        http.DefaultRequestHeaders.Add("Cookie", $"{Security.CookieName}={Security.Token}");
    }

    public async Task DisposeAsync()
    {
        http.Dispose();
        await app.DisposeAsync();
    }

    [Fact]
    public async Task The_routes_under_api_are_exactly_these()
    {
        await using var untouched = Playground.App.Program.Build([], 0); // without the route the other tests add
        var mapped =
            from source in ((IEndpointRouteBuilder)untouched).DataSources
            from endpoint in source.Endpoints.OfType<RouteEndpoint>()
            let path = endpoint.RoutePattern.RawText!
            where path.StartsWith("/api/")
            from method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"]
            select $"{method} {path}";

        Assert.Equal(Routes.Order(StringComparer.Ordinal), mapped.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("GET", "/api/projects/bad!name", null, 400, "Invalid project name.")]
    [InlineData("PUT", "/api/prefs", """{"theme":"light"}""", 400, "Unknown preference 'theme'.")]
    [InlineData("GET", "/api/projects/nope", null, 404, "Project 'nope' not found.")]
    [InlineData("POST", "/api/projects/nope/run", "{}", 404, "Project 'nope' not found.")] // before anything streams
    [InlineData("DELETE", "/api/db/connections/nope", null, 404, "Connection not found.")]
    [InlineData("GET", "/api/db/schema?id=nope", null, 404, "Connection not found.")] // not the 502 of a database that fails
    [InlineData("GET", "/api/test/unexpected", null, 500, "Something broke.")]
    public async Task A_failed_request_answers_its_status_and_an_error(string method, string path, string? body, int status, string error)
    {
        using var response = await Send(method, path, body);
        Assert.Equal((status, error), await Failure(response));
    }

    // The framework refuses these before the route runs; the words are its own, so only their subject is pinned.
    [Theory]
    [InlineData("DELETE", "/api/projects/nope/file", null, 400, "path")]
    [InlineData("GET", "/api/projects/nope/file", null, 400, "path")]
    [InlineData("GET", "/api/db/schema", null, 400, "id")]
    [InlineData("POST", "/api/projects", null, 400, "body")]
    [InlineData("POST", "/api/projects", "{", 400, "JSON")]
    [InlineData("PUT", "/api/prefs", "[]", 400, "JSON")]
    public async Task A_request_that_cannot_be_read_answers_its_status_and_an_error(string method, string path, string? body, int status, string about)
    {
        using var response = await Send(method, path, body);
        var (answered, error) = await Failure(response);
        Assert.Equal(status, answered);
        Assert.Contains(about, error, StringComparison.OrdinalIgnoreCase);
    }

    // Routing and the body reader answer these with a status alone; the app adds the body.
    [Theory]
    [InlineData("GET", "/api/nothing", "application/json", 404, "Not Found")]
    [InlineData("PATCH", "/api/prefs", "application/json", 405, "Method Not Allowed")]
    [InlineData("POST", "/api/projects", "text/plain", 415, "Unsupported Media Type")]
    public async Task A_request_no_route_takes_answers_its_status_and_an_error(string method, string path, string type, int status, string error)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent("{}", Encoding.UTF8, type),
        });
        Assert.Equal((status, error), await Failure(response));
    }

    [Fact]
    public async Task A_body_over_the_limit_answers_413_and_an_error()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/projects") { Content = new ByteArrayContent(new byte[31 * 1024 * 1024]) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.ExpectContinue = true; // the server says no before the body is sent

        using var response = await http.SendAsync(request);

        Assert.Equal((413, "Payload Too Large"), await Failure(response));
    }

    [Fact]
    public async Task A_page_that_does_not_exist_outside_the_api_still_answers_404_alone()
    {
        using var response = await http.GetAsync("/nothing.png");
        Assert.Equal((404, ""), ((int)response.StatusCode, await response.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task A_conflict_answers_409_and_an_error()
    {
        var projects = app.Services.GetRequiredService<ProjectService>();
        var sdk = app.Services.GetRequiredService<SdkService>().Installed().First(s => s.Major >= 10);
        var name = (await projects.CreateAsync("api-" + Guid.NewGuid().ToString("N")[..6], "hello", sdk.Version, CancellationToken.None)).Name;
        try
        {
            using var response = await Send("POST", $"/api/projects/{name}/files", """{"path":"Program.cs"}""");
            Assert.Equal((409, "A file with that name already exists."), await Failure(response));
        }
        finally { projects.Delete(name); }
    }

    [Fact]
    public async Task A_database_that_cannot_be_read_answers_502_and_an_error()
    {
        var db = app.Services.GetRequiredService<DbService>();
        var missing = Path.Combine(TestEnv.Home, "no-such-folder", "data.db");
        var id = db.Add("api-" + Guid.NewGuid().ToString("N")[..6], "sqlite", $"Data Source={missing}").Id;
        try
        {
            using var response = await Send("GET", $"/api/db/schema?id={id}", null);
            var (status, error) = await Failure(response);
            Assert.Equal(502, status);
            Assert.Contains("unable to open database file", error); // the driver's own words, cut to one line
        }
        finally { db.Remove(id); }
    }

    [Fact]
    public async Task A_database_that_stops_answering_answers_502_and_says_so()
    {
        using var mute = new TcpListener(IPAddress.Loopback, 0); // takes the connection and never says a word
        mute.Start();
        var port = ((IPEndPoint)mute.LocalEndpoint).Port;
        var db = app.Services.GetRequiredService<DbService>();
        var id = db.Add("api-" + Guid.NewGuid().ToString("N")[..6], "postgres",
            $"Host=127.0.0.1;Port={port};Username=u;Database=d;Timeout=2;SSL Mode=Disable;GSS Encryption Mode=Disable").Id;
        try
        {
            using var response = await Send("GET", $"/api/db/schema?id={id}", null);
            Assert.Equal((502, "The database did not answer in time."), await Failure(response));
        }
        finally { db.Remove(id); }
    }

    [Fact]
    public async Task A_project_whose_project_file_does_not_parse_still_opens_and_says_why()
    {
        var projects = app.Services.GetRequiredService<ProjectService>();
        var sdk = app.Services.GetRequiredService<SdkService>().Installed().First(s => s.Major >= 10);
        var name = (await projects.CreateAsync("api-" + Guid.NewGuid().ToString("N")[..6], "hello", sdk.Version, CancellationToken.None)).Name;
        try
        {
            projects.Write(name, ProjectService.CsprojName, "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGr");

            using var response = await Send("GET", $"/api/projects/{name}", null);

            Assert.Equal(200, (int)response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            Assert.StartsWith("app.csproj cannot be read: ", root.GetProperty("problem").GetString());
            Assert.Empty(root.GetProperty("packages").EnumerateArray());
            Assert.Contains(root.GetProperty("files").EnumerateArray(), f => f.GetProperty("path").GetString() == ProjectService.CsprojName);
        }
        finally { projects.Delete(name); }
    }

    Task<HttpResponseMessage> Send(string method, string path, string? body) =>
        http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        });

    /// <summary>The status and the message of a failed request, whose body must be <c>{"error": "..."}</c> and nothing else.</summary>
    static async Task<(int Status, string Error)> Failure(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.Content.Headers.ContentType?.MediaType == "application/json", $"{(int)response.StatusCode} without a JSON body: '{text}'");
        using var json = JsonDocument.Parse(text);
        var property = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("error", property.Name);
        return ((int)response.StatusCode, property.Value.GetString()!);
    }
}
