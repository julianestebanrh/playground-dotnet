# Playground .NET

A fast desktop playground for .NET (macOS and Windows). Write C#, hit **Run**, and get the output together with
performance metrics: benchmarks, allocations, GC, JIT, and every SQL command your LINQ / EF Core / Dapper code sends.

- **Real projects, not snippets.** Every project is a normal folder with an `app.csproj`. Open it in Rider, VS Code or the terminal any time.
- **Any SDK.** Uses the SDKs already on your machine, or installs one (official `dotnet-install` script, no admin rights) into the app's own folder.
- **NuGet built in.** Search nuget.org, pick a version, add it. The restore is validated immediately, and a package or version that cannot be had is refused, so a bad one never breaks the project.
- **Databases without setup.** SQLite works out of the box (`Pg.SqliteConnectionString`). PostgreSQL, MySQL and SQL Server can be started as Docker containers with one click, or you can connect to any server you already have.
- **Real C# IntelliSense.** Completion, hover docs, signature help and live error squiggles come from Roslyn, running against your project's actual references (BCL, NuGet packages, the `Pg` kit).
- **Format and quick fixes.** Shift+Alt+F formats the file; the light bulb (or ⌘/Ctrl + .) adds a missing `using`, implements an interface and applies Roslyn's other fixes.
- **Share projects and stay current.** Export a project as a zip (sources only; no build output, history or local databases) and import it on another machine. The Packages view offers newer versions of installed NuGet packages.
- **Compare benchmarks.** Each result shows the change against the previous comparable run, or against a run you pin as baseline (time and allocations).
- **Metrics that explain things.** `Pg.Bench` (statistically sound micro-benchmarks), `Pg.Time`, process CPU / peak memory / GC / JIT, a SQL timeline with N+1, slow-query and repeated-query warnings, the estimated plan of any captured query (SQLite, PostgreSQL, MySQL, SQL Server), and a comparison against your previous run.

## Run it

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) to build from source.

```bash
scripts/dev.sh                 # native window (WKWebView on macOS, WebView2 on Windows)
scripts/dev.sh --browser       # same UI in your normal browser, handy for UI work
```

Self-contained builds (no .NET needed to launch the app itself):

```bash
scripts/build-mac.sh           # dist/<rid>/Playground .NET.app + dmg, for this Mac's architecture
scripts/build-mac.sh osx-x64   # Intel build (can be cross-built on Apple Silicon); osx-arm64 for Apple Silicon
pwsh scripts/build-win.ps1     # dist/win-x64/app/PlaygroundDotNet.exe + zip (can be cross-built from macOS or Linux)
```

Before your first commit, install the git hooks. One refuses secrets (it needs [gitleaks](https://github.com/gitleaks/gitleaks); CI scans the history too) and one refuses a push while `scripts/verify.sh` fails:

```bash
scripts/install-hooks.sh
```

Set `VERSION` (or pass `-Version` to `build-win.ps1`) to stamp the app with a version. The release workflow takes it from the `v*` tag; other builds report 1.0.0.

On macOS, open the `.dmg` and drag the app onto Applications. The bundle is ad-hoc signed, not notarized: on first launch use right-click → Open, or run
`xattr -dr com.apple.quarantine "/Applications/Playground .NET.app"` once it is copied. Apple Silicon needs the `osx-arm64` disk image and Intel Macs the `osx-x64` one (the bundles are thin, not universal). Releases do not include the Intel image by default: build it with `scripts/build-mac.sh osx-x64`, or run the CI workflow by hand with **Also build the Intel macOS package** checked (on a `v*` tag it joins the draft release; running that tag again without the box removes it from the draft).

## Using it

1. **New project** (`+` in the Projects list) → pick a template: Hello, LINQ Lab, Micro-benchmarks, Async & Parallel, EF Core + SQLite, Dapper + SQLite, PostgreSQL, MySQL, SQL Server, Single file, Blank. **MySQL** needs the .NET 9 SDK or later. **Single file** (.NET 10 or later, to create or import one) is one `Program.cs` that `dotnet run Program.cs` can also run from the project folder: its packages are `#:package` lines in that file.
2. **Run** with `⌘/Ctrl + Enter`. Pick *Release* (default, what you want for measuring) or *Debug*.
3. Read the result in the bottom panel: **Output**, **Metrics**, **Queries**, **Tables**, **Problems**.
4. `⌘/Ctrl + K` opens the command palette. `⌘/Ctrl + S` saves (and runs, with **Run on save** on), `⌘/Ctrl + B` toggles the sidebar, `⌘/Ctrl + J` the bottom panel.

### The `Pg` helpers

Every project gets a tiny kit in `.pg/` (plain C#, readable and not hidden magic):

```csharp
Pg.Section("Sorting");
Pg.Bench("OrderBy", () => items.OrderBy(x => x).ToArray());     // warm-up, calibration, outlier trimming, allocations per op
Pg.Time("one-off job", () => Work());                           // single measurement with GC + allocation info
Pg.BenchAsync("HTTP", async () => await client.GetAsync(url));  // async delegates, same statistics
orders.Take(5).Dump("Top orders");                              // pretty table in the Tables tab
using var conn = new SqliteConnection(Pg.SqliteConnectionString).Profile();   // ADO.NET commands show up in Queries
var cs = Pg.Connection("name");                                 // connection string of a saved connection
// EF Core: optionsBuilder.UsePgProfiler();                     // same for EF (see the EF template)
```

### Databases

- **SQLite**: `Pg.SqliteConnectionString` points at `data.db` inside the project.
- **Docker**: *Databases & Docker → + PostgreSQL / MySQL / SQL Server*. Containers are named `pg-<name>`, bound to `127.0.0.1`, with a named volume so data survives restarts. SQL Server requires you to accept Microsoft's EULA in the dialog.
- **Default connection**: `Pg.Connection()` without a name returns the first database linked to the project. In a project made from the PostgreSQL, MySQL or SQL Server template it returns the first linked one of that kind, whatever else is linked, because those programs drop and recreate their database.
- **Existing servers**: add a connection string; test it; open the SQL console or the schema browser; read its connection string from code with `Pg.Connection("name")`. In the SQL console, **Explain** shows the plan of one SELECT, INSERT, UPDATE or DELETE without running it (SQLite, PostgreSQL, MySQL and SQL Server): select it if the editor holds more than one. As with captured queries, a `;` inside a string is refused. **Run** executes everything in the editor (or the selection), and says how many rows were changed even when the script also returns rows. It gives up after a minute: the statement running then is cancelled, and nothing after it runs. For that, on PostgreSQL and MySQL the console ends its own session, and never one it cannot prove is its own. It may not be able to behind a proxy, a pooler or a balancer, or when the server takes more than a few seconds to accept another connection. Then on PostgreSQL it can only cancel, and on MySQL it sends nothing to stop the script and says that it may still be running on the server, because a MySQL cancel goes by a session number that can be another client's there. A MySQL proxy that handles `KILL` with numbers of its own must also answer `SELECT CONNECTION_ID()` with them, as ProxySQL does; otherwise the console could end another of your sessions. On MySQL, **Explain**, **Benchmark**, the schema browser and the connection test stop the same way, both when they are stopped and when one statement runs out of time, and say so when the query may still be running. On SQL Server the console sends a cancel on its own connection; if the server has not confirmed it within five seconds, as when it stops responding, the console closes that connection and says that the script may still be running. The schema browser (after 30 seconds on one query, or a minute in all) and the connection test (after about 12 seconds) give up the same way and say that the database did not answer in time. On PostgreSQL, a `do` block or a function that catches `query_canceled` goes on past a cancel: the console ends the session first when the script itself names that condition (or `operator_intervention`, or its code), not when only a function already in the database does. A statement that fails ends the script there too, in every database (on SQL Server also inside a procedure the script calls, unless it has its own `TRY`). What was already committed stays; PostgreSQL runs a script as one transaction, so there a failure also undoes what the script had not committed itself. `COPY ... TO STDOUT` is not supported, and a script that has it does not run at all. A value the console cannot show appears as `(unreadable ... value)` and does not count as a failure. On PostgreSQL that is so for a value of a composite type (a table's row type too). The value of a type that someone else has just made can also appear that way once, and shows on the next run; after a `create type`, `domain` or `extension` run in the console it shows at once, except in the script that made it. A `DELETE` or `UPDATE` with no `WHERE` asks for confirmation first, and Explain points it out. Explain also warns when the plan reads a whole table, sorts without an index or builds a temporary one. **Benchmark** times each SELECT many times and compares them (up to five, separated by `;`), with the same warnings; it only reads, so it refuses anything else. It gives up after a minute, and still shows what it measured until then. SQL Server has no read-only transaction and needs no `;` between statements, so there a query must also pass two more checks before it runs: it may not contain a word that starts another statement (quote it, as in `[open]`, if it is a name), and the server's own plan has to show a single SELECT that uses no sequence, linked server or function that calls a procedure. Both Explain and Benchmark ask for that plan, which needs the `SHOWPLAN` permission, and neither takes `OPENQUERY`, `OPENROWSET` or `OPENDATASOURCE`. The plan does not show what an encrypted function does, so Benchmark refuses a query that uses one. It does not show every call into CLR code either, so on a SQL Server with `clr enabled` there is no Benchmark, only Explain. While it builds a plan, SQL Server itself may send the text of an `OPENQUERY` written inside a stored function to its linked server. In the **Queries** tab, the plan of a captured SQL Server query is estimated without its parameter values (the parameters are declared with their types only), so it can differ from the plan the program got. A saved SQL Server connection that names no database is used on the database the query ran on. What `SaveChanges` of EF Core sends to SQL Server is explained too: after its `SET NOCOUNT ON`, the `INSERT`, `UPDATE`, `DELETE` and `MERGE` statements of one command, each with its own plan. As with any captured query, a command longer than 4,000 characters is not explained (a large batch can be), and the plan shown stops at 500 lines. The writes it builds for a table declared with a trigger (or with `UseSqlOutputClause(false)`) also read rows back, and are not explained.

  Two more limits of **Run**. On PostgreSQL, a script that names the cancel, even in a comment or a string, first opens the connection that will end its session: it can start up to 5 seconds later on a slow server, within the same minute. If that connection cannot be opened, has been closed meanwhile (an idle session timeout) or does not answer in 2 seconds, the cancel goes first, so the script can run on past it until another connection ends the session, and the answer can take a few seconds longer. On MySQL under `SslMode=VerifyCA` or `VerifyFull` with `AllowLoadLocalInfile=true`, a script that loads a local file the console cannot read does not run at all.

## How it works

```
 Photino window ──► http://127.0.0.1:<random port>  (ASP.NET Core minimal API + static UI)
                          │
                          ├─ ProjectService   folders, templates, csproj edits
                          ├─ Runner           restore → build (incremental) → run, streamed as NDJSON
                          ├─ SdkService       discover / install SDKs
                          ├─ NuGetService     search, versions, add/remove
                          ├─ CodeService      Roslyn completion / hover / signature help / diagnostics / format / quick fixes
                          └─ DbService / DockerService
```

- The runner builds with `dotnet build --no-restore` into `.pg/bin/<config>` and caches by content hash, so unchanged code re-runs in well under a second.
- Your program prints metric lines on a private channel; the host parses them into the UI. Nothing is injected into your process besides the `.pg/*.cs` files in your own project.
- IntelliSense runs in-process: `dotnet msbuild -getItem:ReferencePathWithRefAssemblies` (with the project's pinned SDK) gives the exact reference assemblies, language version and implicit usings, which feed a Roslyn workspace together with your files and the editor buffer. It is cached until `app.csproj`, the restore output or the SDK changes, never executes your code, and idle workspaces are dropped after 8 minutes. Endpoints: `POST /api/projects/{name}/code/{open|complete|resolve|hover|signature|format|fixes|diagnostics}`.
- In `src/Playground.App`, `Api/Endpoints.cs` composes the routes and each area has its own `Api/Endpoints.<Area>.cs`. `CodeService` is split the same way: `Services/CodeService.cs` keeps the per-project contexts and their lifetime, and each concern lives in `Services/CodeService.<Concern>.cs` (the Roslyn workspace is built in `CodeService.Workspace.cs`).
- The UI is vanilla ES modules (Preact + htm vendored) and Monaco, both bundled: **no build step and no internet needed** to start the app.

## Security model

The API can execute arbitrary code, so it is locked down:

- It only listens on `127.0.0.1`. Each launch creates a random token that is exchanged for an `HttpOnly`, `SameSite=Strict` cookie.
- The `Host` header must be loopback and every non-GET request must carry an `Origin` equal to the app's own origin (blocks DNS rebinding and cross-site requests; CORS preflights are refused).
- File APIs refuse paths that leave the project folder and never follow symlinks or junctions. Project names are sanitized (no separators, no Windows device names).
- `.data/connections.json` is stored with mode `0600` (plain text on Windows: use throw-away credentials for local containers).
- A user program only receives the connections linked to its own project (`PG_CONN_*`), never the whole list, and a clean MSBuild environment. Stop and the time limit (120 s by default) kill the whole process tree; output is capped at 4 MB.

What it is **not**: a sandbox. Your code runs with your user's permissions and inherits your environment, exactly like running `dotnet run` in a terminal. Only run code you trust.

## Where things live

| What | Where |
| --- | --- |
| Projects | `~/PlaygroundDotNet/Projects/<name>` (override with `PG_HOME`) |
| Managed SDKs, connections, caches | `~/PlaygroundDotNet/.data` |
| Theme, last project, open tabs and layout | `~/PlaygroundDotNet/.data/preferences.json` |
| Exports made in `--browser` mode | `~/PlaygroundDotNet/Exports` (the native window asks where to save) |
| Per-project build output and run history | `<project>/.pg` |

## Tests

```bash
scripts/verify.sh                      # all of the below, plus a build where warnings are errors; CI and pre-push run it
dotnet test tests/Playground.Tests     # unit + language-service tests (path guard, line splitting, Roslyn completion/hover/diagnostics)
node --test tests/ui/*.test.mjs        # UI logic tests (needs Node)
scripts/smoke.sh [template]            # end to end: security gate, create, build, run, metrics, language service
```

`ApiContractTests` pins every route under `/api` and how a failed request answers (status and `{"error": "..."}`): adding, renaming or removing a route means changing its list too.

The SQL plan tests against PostgreSQL and MySQL are skipped unless `PG_TEST_POSTGRES` / `PG_TEST_MYSQL` hold a connection string to a throwaway database (the user must be able to create tables and functions). On a MySQL server with binary logging on, creating a function also takes the `SUPER` privilege, or `log_bin_trust_function_creators=1` set on the server.

## Known limits

- IntelliSense covers completion, hover, signature help and diagnostics for C#. Not included: go to definition, find references, rename and refactorings; quick fixes are limited to the ones that change only the current file. The first request after opening a project takes 1-2 s (Roslyn warm-up and reference resolution, which also restores the project if needed) and the language service holds roughly 150-250 MB of memory once used. Unsaved edits in *other* files are only seen after the 700 ms autosave.
- Windows and the Photino window on macOS were not exercised on every OS version; `--browser` mode is the fallback.

## License

[MIT](LICENSE). Bundled and third-party components keep their own licenses, listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
