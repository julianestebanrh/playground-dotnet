# Third-party notices

Playground .NET is released under the [MIT License](LICENSE). It bundles or depends on the components below, each
under its own license. The full license texts are in the upstream repositories linked here.

## Bundled in the repository (`src/Playground.App/wwwroot/lib`)

| Component | License | Copyright | Upstream |
|---|---|---|---|
| Monaco Editor 0.52.2 | MIT | Microsoft Corporation | https://github.com/microsoft/monaco-editor |
| Preact | MIT | Jason Miller | https://github.com/preactjs/preact |
| htm | Apache-2.0 | Google Inc. | https://github.com/developit/htm |

## NuGet packages (included in the published app bundles)

| Package | License |
|---|---|
| Microsoft.CodeAnalysis.CSharp.Features (Roslyn) | MIT |
| Photino.NET | Apache-2.0 |
| Microsoft.Data.Sqlite | MIT |
| Microsoft.Data.SqlClient | MIT |
| MySqlConnector | MIT |
| Npgsql | PostgreSQL License |
| SQLitePCLRaw (e_sqlite3) | Apache-2.0 |

The published bundles also contain the .NET runtime and ASP.NET Core (MIT, .NET Foundation and contributors).
Transitive dependencies keep their own licenses; `dotnet list package --include-transitive` lists them.
