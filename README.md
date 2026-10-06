# Roslyn Analyzer API

.NET 8 minimal API that wraps Roslyn's `MSBuildWorkspace` for an AI coding agent
(OpenHands, via a thin MCP layer). Part of the IS755 SWE-Sharp-Bench ablation:
text-only vs. text + Roslyn tools.

Requires the **.NET 8 SDK** (not only the runtime) on the machine or container where it runs.

## Run

```bash
dotnet run -- --solution C:/path/to/repo/Repo.sln
```

The server listens on `http://localhost:5050` (`Urls` in `appsettings.json`).
Swagger UI is at `http://localhost:5050/swagger` (`/` redirects there); the OpenAPI
document is at `/swagger/v1/swagger.json`, which is handy for generating the MCP tool layer. If you
don't pass a solution path, start the API and then `POST /api/Analyze/reload`.

| Setting (appsettings / env `Roslyn__X` / `--Roslyn:X`) | Default | Purpose |
|---|---|---|
| `Roslyn:SolutionPath` (or `--solution`) | — | `.sln`/`.csproj` to load at startup (in the background) |
| `Roslyn:RestoreOnLoad` | `false` | Run `dotnet restore` before every full load |
| `Roslyn:CallLogPath` | `logs/tool-calls.jsonl` | JSONL call log; empty string disables it |
| `Roslyn:RunId` | — | Default run/instance id in the log (or send an `X-Run-Id` header) |

## Endpoints

File paths can be absolute or relative to the loaded solution's directory. Lines are 1-based.

| Endpoint | Body | Returns |
|---|---|---|
| `GET /api/Analyze/health` | — | `status` (`ready` / `loading` / `failed` / `no workspace loaded`), projects, **workspace load diagnostics and warnings** |
| `POST /api/Analyze/reload` | `{ path?, files?, restore? }` | Full reload, or with `files` a fast re-read of just those files after edits |
| `POST /api/Analyze/file` | `{ filePath, includeDiagnostics? }` | Types, methods (complexity, resolved calls), detected patterns, compiler diagnostics |
| `POST /api/Analyze/method` | `{ filePath, methodName?, line?, containingType?, includeSource?, includeCallers?, maxCallers? }` | Per-method source, locals, members used, exceptions thrown, implemented interfaces, callers |
| `POST /api/Analyze/deep` | `{ filePath, methodName?, includeCallGraph?, includeReferences?, includeImplementations?, includeDependencies?, maxDepth? (≤5), maxResults? (≤500) }` | Callers/callees graph, references to the file's types, implementations/overrides, dependencies |
| `POST /api/Analyze/code` | `{ code, filePath?, projectPath?, solutionPath?, includeDiagnostics? }` | Same shape as `/file` for code you submit in the request body |

### Things the agent needs to know

- **Analyses return 503 until `/health` reports `ready`.**
- **After editing files**, call `/reload` with `{"files": [...]}` (fast). New or deleted
  project files, or `.csproj` changes, need a full `/reload` with no `files`.
- **`analysisMode`** in every analysis response:
  - `semantic`: a file from the loaded solution.
  - `semantic-project`: submitted code analyzed in memory inside a loaded project. Disk and the workspace are not changed.
  - `semantic-framework-only`: submitted code with no matching project, resolved against the .NET base libraries only.
- **`notes`** shows workspace load failures on every response, because a half-loaded
  project gives quietly wrong answers.
- `/file` and `/method` include compiler errors and warnings (`diagnostics`). Use them as a
  quick "does this still compile?" check after an edit.

## Examples

```bash
curl -s localhost:5050/api/Analyze/health
curl -s -X POST localhost:5050/api/Analyze/reload -H "Content-Type: application/json" -d "{\"path\":\"C:/repo/Repo.sln\",\"restore\":true}"
curl -s -X POST localhost:5050/api/Analyze/file   -H "Content-Type: application/json" -d "{\"filePath\":\"src/Foo/Bar.cs\"}"
curl -s -X POST localhost:5050/api/Analyze/method -H "Content-Type: application/json" -d "{\"filePath\":\"src/Foo/Bar.cs\",\"methodName\":\"Baz\"}"
curl -s -X POST localhost:5050/api/Analyze/deep   -H "Content-Type: application/json" -d "{\"filePath\":\"src/Foo/Bar.cs\",\"maxDepth\":2,\"maxResults\":30}"
curl -s -X POST localhost:5050/api/Analyze/code   -H "Content-Type: application/json" -d "{\"code\":\"class A { int F(int x) => x > 0 ? 1 : 0; }\"}"
curl -s -X POST localhost:5050/api/Analyze/reload -H "Content-Type: application/json" -d "{\"files\":[\"src/Foo/Bar.cs\"]}"
```

## Layout

- `Program.cs` calls `MSBuildLocator.RegisterDefaults()` first. Everything else is in `App.cs`.
- `Services/RoslynWorkspaceService.cs` is the singleton workspace: load, reload, incremental
  refresh, health, and warnings.
- `Analysis/` contains the file, method, deep, and snippet analyzers, plus complexity and
  pattern heuristics.
- `Endpoints/AnalyzeEndpoints.cs` defines the routes.
- `Infrastructure/CallLogging.cs` is the JSONL call log used for the ablation metrics.
