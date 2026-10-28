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
| `Roslyn:LoadTimeoutSeconds` | `900` | Fail a load (and stop the blocked build host) instead of hanging |

## Endpoints

File paths can be absolute or relative. Relative paths are resolved against the solution's folder and then each parent up to the git repository root, so repo-root paths (`src/Foo/Bar.cs`) work even when the `.sln` lives in `src/`. Lines are 1-based. `/reload` accepts `.sln`, `.slnf` (solution filter) and `.csproj`.

| Endpoint | Body | Returns |
|---|---|---|
| `GET /api/Analyze/health` | — | `status` (`ready` / `loading` / `failed` / `no workspace loaded`), projects, **workspace load diagnostics and warnings** |
| `POST /api/Analyze/reload` | `{ path?, files?, restore? }` | Full reload, or with `files` a fast re-read of just those files after edits |
| `POST /api/Analyze/file` | `{ filePath, includeDiagnostics? }` | Types, methods (complexity, resolved calls), detected patterns, compiler diagnostics |
| `POST /api/Analyze/method` | `{ filePath, methodName?, line?, containingType?, includeSource?, includeCallers?, maxCallers? }` | Per-method source, locals, members used, exceptions thrown, implemented interfaces, callers |
| `POST /api/Analyze/deep` | `{ filePath, methodName?, includeCallGraph?, includeReferences?, includeImplementations?, includeDependencies?, maxDepth? (≤5), maxResults? (≤500) }` | Callers/callees graph, references to the file's types, implementations/overrides, dependencies |
| `POST /api/Analyze/code` | `{ code, filePath?, projectPath?, solutionPath?, includeDiagnostics? }` | Same shape as `/file` for code you submit in the request body |
| `POST /api/Analyze/diagnostics` | `{ files?, projects?, includeWarnings?, maxResults? (≤500) }` | Compiler errors (and optionally warnings) with file/line/id: for `files`, else for whole projects (`projects` by name or `.csproj`, default all). `errorCount`, `warningCount` and per-project counts cover everything; the list is capped |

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
  quick "does this still compile?" check after an edit. `/diagnostics` without `files` compiles
  whole projects, so it also catches errors an edit causes in other files (e.g. callers).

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

## Tests

```bash
dotnet test tests/RoslynAnalyzerApi.Tests
```

The tests run the API inside the test process using `WebApplicationFactory`, so there are
no ports to manage and no server is left running afterwards. They load a private temp copy of
`tests/Fixture`, a two-project solution where `App` references `Core`. Each test asks a
question that text search gets wrong but Roslyn gets right:

- which overload is called
- calls made through `var` and through extension methods
- callers found through an interface
- implementations and references that live in another project
- compiler type errors (CS0029)
- whether edits on disk show up after `/reload`

A control test sends the same code *without* the solution and expects it to fail to resolve.

`RealProcessTests` also starts the built API as a separate `dotnet RoslynAnalyzerApi.dll`
process on a free port, the same way it runs in a benchmark container. It checks that:

- the startup load set by `--solution` reaches `ready`
- Swagger and the endpoints respond over real HTTP
- the JSONL call log gets one line per call, including failed calls, tagged with the run ID

The test always stops the whole process tree when it finishes.

`global.json` pins the SDK to 8.0.x, the same version as the Docker image.
`MSBuildSetup` loads the MSBuild that matches the runtime's major version, so a newer
installed SDK such as .NET 10 isn't picked up by mistake.

## Loading real repositories

- `restore: true` runs `dotnet restore` **in the solution's folder**, so the repo's own
  `global.json` picks the SDK. Install every SDK the target repos pin (this machine has 6, 7, 8 and 10).
- Restore and design-time builds run with `NuGetAudit=false`. Without that, security advisories
  published after a benchmark task's `base_commit` turn into errors in repos that use
  `TreatWarningsAsErrors`, and whole projects fail to load even though the code hasn't changed.
- F#/VB projects in a solution are listed under `skippedProjects` and aren't counted as failures.
- `/health` `warnings` flag loaded-but-broken projects: no documents, no references, or not
  restored. The restore check also understands the `artifacts/obj` output layout.
- If a load hangs, it fails after `LoadTimeoutSeconds` and the stuck build host is killed.

## Load check (SWE-Sharp-Bench)

`loadcheck/loadcheck.py` loads one task per repository at that task's `base_commit`. For each repo
it records load time, memory, workspace diagnostics, and whether the files the real fix changes
resolve (unresolved calls and compiler errors). Results are in `loadcheck/results/summary.md`.
Per-repo setup steps that mirror the benchmark harness are in `REPO_SETUP`. Avalonia uses
`Avalonia.Desktop.slnf` and is built once first, because its `TaskHostFactory` build task hangs
inside design-time builds.

```bash
python loadcheck/loadcheck.py              # all 17 repos; --repos Polly serilog; --force to redo
```

## Agent file

`agent/AGENTS.md` holds the rules for the agent. Rule #1 makes Roslyn the source of truth: the
agent may not state or act on any fact about the code until a `roslyn_*` tool confirms it. The
other rules enforce that:

- check `roslyn_health` first
- confirm signatures and callers before editing
- reload after every edit
- prove that every changed file compiles, with no new errors compared with its pre-edit baseline

The file documents every tool, parameter, response field and error. A test
(`Agent_file_documents_every_tool_and_parameter`) fails if a tool or parameter is missing, so the
file can't drift from the MCP wrapper.

For benchmark runs, give every task an **identical, frozen** copy of the file, and leave the
"Project-specific notes" section empty or fixed, so no knowledge carries over between tasks.
Check where your OpenHands version reads repository instructions from (for example
`.openhands/microagents/repo.md` or `AGENTS.md`) before placing it.

## MCP wrapper (for OpenHands)

`mcp/RoslynAnalyzerMcp` exposes the API to agents as MCP tools. It's a thin layer: each tool
forwards to one HTTP endpoint, so every agent call still appears in the API's call log.

| MCP tool | Endpoint |
|---|---|
| `roslyn_health` | `GET /api/Analyze/health` |
| `roslyn_reload` | `POST /api/Analyze/reload` |
| `roslyn_analyze_file` | `POST /api/Analyze/file` |
| `roslyn_analyze_method` | `POST /api/Analyze/method` |
| `roslyn_analyze_deep` | `POST /api/Analyze/deep` |
| `roslyn_analyze_code` | `POST /api/Analyze/code` |
| `roslyn_diagnostics` | `POST /api/Analyze/diagnostics` |

The tool descriptions in `RoslynTools.cs` are what the agent reads to decide when to use each
tool. They are part of the experimental treatment, so change them deliberately and keep them
fixed across benchmark runs.

```bash
# 1. the API (loads the task repo)
dotnet run --project RoslynAnalyzerApi.csproj --no-launch-profile -- --solution C:/repos/Polly/Polly.sln --Roslyn:RestoreOnLoad true
# 2. the wrapper, reachable from Docker containers
dotnet run --project mcp/RoslynAnalyzerMcp -- --urls http://0.0.0.0:5051 --RoslynApi:RunId polly-2164 --PathMap:Agent /workspace/Polly --PathMap:Host C:/repos/Polly
```

| Setting | Default | Purpose |
|---|---|---|
| `RoslynApi:BaseUrl` | `http://localhost:5050` | Where the API is |
| `RoslynApi:RunId` | — | Sent as `X-Run-Id`, which tags this run's calls in the API log |
| `PathMap:Agent` / `PathMap:Host` | — | Translate the agent's container path to the host path in requests, and back in responses |
| `--stdio` | off | Use the stdio transport instead of HTTP at `/mcp` |

In OpenHands, register the wrapper as a Streamable HTTP MCP server at
`http://host.docker.internal:5051/mcp`. Check the exact setting name for your OpenHands version;
in `config.toml` it is under `[mcp]`.

## Layout

- `Program.cs` calls `MSBuildLocator.RegisterDefaults()` first. Everything else is in `App.cs`.
- `Services/RoslynWorkspaceService.cs` is the singleton workspace: load, reload, incremental
  refresh, health, and warnings.
- `Analysis/` contains the file, method, deep, and snippet analyzers, plus complexity and
  pattern heuristics.
- `Endpoints/AnalyzeEndpoints.cs` defines the routes.
- `Infrastructure/CallLogging.cs` is the JSONL call log used for the ablation metrics.
- `mcp/RoslynAnalyzerMcp/` is the MCP wrapper (tools, path mapping, HTTP forwarding).
