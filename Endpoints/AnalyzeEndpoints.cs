using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using RoslynAnalyzerApi.Analysis;
using RoslynAnalyzerApi.Models;
using RoslynAnalyzerApi.Services;

namespace RoslynAnalyzerApi.Endpoints;

public static class AnalyzeEndpoints
{
    private const int MaxMethodMatches = 10;

    public static IEndpointRouteBuilder MapAnalyzeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/Analyze").WithTags("Analyze");

        group.MapGet("/health", (RoslynWorkspaceService ws) => Results.Ok(ws.GetHealth()))
            .WithName("Health")
            .WithSummary("Service and workspace status. Call this first.")
            .WithDescription("Status is ready, loading, failed, or 'no workspace loaded'. Includes workspace load diagnostics and warnings (partial loads silently degrade analysis).")
            .Produces<HealthResponse>();

        group.MapPost("/reload", async (ReloadRequest? req, RoslynWorkspaceService ws) =>
        {
            var sw = Stopwatch.StartNew();

            if (req?.Files is { Count: > 0 } files)
            {
                if (!ws.IsLoaded)
                    return NotReady(ws);
                var (updated, removed, notInSolution) = await ws.RefreshFilesAsync(files);
                return Results.Ok(ws.BuildReloadResponse("incremental", sw.Elapsed, updated, removed, notInSolution));
            }

            var path = req?.Path ?? ws.LoadedPath ?? ws.ConfiguredPath;
            if (path is null)
                return Results.BadRequest(new { error = "path is required: no workspace is loaded and Roslyn:SolutionPath is not configured." });

            // Deliberately not tied to the request's cancellation token: an agent-side HTTP
            // timeout shouldn't abort a half-finished load and leave the workspace empty.
            await ws.LoadAsync(path, req?.Restore ?? ws.RestoreOnLoadDefault);
            return Results.Ok(ws.BuildReloadResponse("full", sw.Elapsed));
        })
            .WithName("Reload")
            .WithSummary("Load or reload the workspace after files change on disk.")
            .WithDescription("No body or 'path': full reload (optionally 'restore': true). With 'files': fast re-read of just those files; new/deleted project files need a full reload.")
            .Produces<ReloadResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/file", async (AnalyzeFileRequest req, RoslynWorkspaceService ws, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FilePath))
                return Results.BadRequest(new { error = "filePath is required." });
            if (!TryGetDocument(ws, req.FilePath, out var doc, out var error))
                return error;

            var result = await CodeAnalyzer.AnalyzeDocumentAsync(doc, "semantic", req.IncludeDiagnostics, ct);
            AddWorkspaceNotes(ws, result.Notes);
            return Results.Ok(result);
        })
            .WithName("AnalyzeFile")
            .WithSummary("Analyze one file: types, methods, complexity, resolved calls, patterns, compiler diagnostics.")
            .Produces<FileAnalysisResult>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/method", async (AnalyzeMethodRequest req, RoslynWorkspaceService ws, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FilePath))
                return Results.BadRequest(new { error = "filePath is required." });
            if (string.IsNullOrWhiteSpace(req.MethodName) && req.Line is null)
                return Results.BadRequest(new { error = "methodName or line is required." });
            if (!TryGetDocument(ws, req.FilePath, out var doc, out var error))
                return error;

            var root = await doc.GetSyntaxRootAsync(ct);
            var model = await doc.GetSemanticModelAsync(ct);
            if (root is null)
                return Results.Problem("Document has no syntax tree.");

            var all = CodeAnalyzer.MethodLikeNodes(root).ToList();
            IEnumerable<SyntaxNode> matches = all;
            if (!string.IsNullOrWhiteSpace(req.MethodName))
                matches = matches.Where(n => CodeAnalyzer.NameMatches(n, req.MethodName));
            if (!string.IsNullOrWhiteSpace(req.ContainingType))
                matches = matches.Where(n => CodeAnalyzer.ContainingTypeName(n) is { } t
                    && (t == req.ContainingType || t.EndsWith("." + req.ContainingType, StringComparison.Ordinal)));
            if (req.Line is int line)
            {
                // Innermost method containing the line (so a local function wins over its parent).
                matches = matches
                    .Where(n =>
                    {
                        var span = n.SyntaxTree.GetLineSpan(n.Span);
                        return span.StartLinePosition.Line + 1 <= line && line <= span.EndLinePosition.Line + 1;
                    })
                    .OrderBy(n => n.Span.Length)
                    .Take(1);
            }

            var selected = matches.ToList();
            if (selected.Count == 0)
            {
                var available = all
                    .Select(n => $"{CodeAnalyzer.ContainingTypeName(n)}.{CodeAnalyzer.DescribeMethodNode(n).Name} (line {CodeAnalyzer.LineOf(n)})")
                    .Take(100)
                    .ToList();
                return Results.NotFound(new { error = "No matching method in file.", available });
            }

            var notes = new List<string>();
            if (selected.Count > MaxMethodMatches)
                notes.Add($"{selected.Count} methods matched; showing the first {MaxMethodMatches}. Narrow with line or containingType.");
            else if (selected.Count > 1)
                notes.Add($"{selected.Count} methods matched (overloads or same-named members); all are returned.");
            AddWorkspaceNotes(ws, notes);

            var details = new List<MethodDetail>();
            foreach (var node in selected.Take(MaxMethodMatches))
            {
                details.Add(await MethodAnalyzer.AnalyzeAsync(
                    node, model, doc.Project.Solution, req.IncludeSource, req.IncludeCallers,
                    Math.Clamp(req.MaxCallers, 1, DeepAnalyzer.ResultLimit), ct));
            }

            return Results.Ok(new MethodAnalysisResult(doc.FilePath, doc.Project.Name, "semantic", details, notes));
        })
            .WithName("AnalyzeMethod")
            .WithSummary("Closer look at one method, found by methodName and/or line.")
            .WithDescription("Returns source, locals, members used, exceptions thrown, implemented interfaces, overrides, callers and diagnostics. On 404 the response lists the methods available in the file.")
            .Produces<MethodAnalysisResult>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/deep", async (DeepAnalysisRequest req, RoslynWorkspaceService ws, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FilePath))
                return Results.BadRequest(new { error = "filePath is required." });
            if (!TryGetDocument(ws, req.FilePath, out var doc, out var error))
                return error;

            var result = await DeepAnalyzer.AnalyzeAsync(doc, req, ct);
            AddWorkspaceNotes(ws, result.Notes);
            return Results.Ok(result);
        })
            .WithName("AnalyzeDeep")
            .WithSummary("Solution-aware analysis of a file: call graph, references, implementations, dependencies.")
            .WithDescription("Bounded by maxDepth (1-5) and maxResults (1-500); results grow quickly on real repositories.")
            .Produces<DeepAnalysisResult>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/code", async (AnalyzeCodeRequest req, RoslynWorkspaceService ws, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(req.Code))
                return Results.BadRequest(new { error = "code is required." });

            var result = await SnippetAnalyzer.AnalyzeAsync(req, ws, ct);
            if (result.AnalysisMode == "semantic-project")
                AddWorkspaceNotes(ws, result.Notes);
            return Results.Ok(result);
        })
            .WithName("AnalyzeCode")
            .WithSummary("Analyze code submitted in the request body.")
            .WithDescription("analysisMode says how much was resolved: 'semantic-project' (in memory inside a loaded project; disk untouched) or 'semantic-framework-only' (.NET base libraries only).")
            .Produces<FileAnalysisResult>()
            .Produces(StatusCodes.Status400BadRequest);

        group.MapPost("/diagnostics", async (DiagnosticsRequest? req, RoslynWorkspaceService ws, CancellationToken ct) =>
        {
            req ??= new DiagnosticsRequest();
            var solution = ws.CurrentSolution;
            if (solution is null)
                return NotReady(ws);

            var notes = new List<string>();
            AddWorkspaceNotes(ws, notes);

            if (req.Files is { Count: > 0 } files)
            {
                var documents = new List<Document>();
                foreach (var file in files)
                {
                    if (!TryGetDocument(ws, file, out var doc, out var error))
                        return error;
                    documents.Add(doc);
                }
                return Results.Ok(await DiagnosticsAnalyzer.AnalyzeFilesAsync(documents, req.IncludeWarnings, req.MaxResults, notes, ct));
            }

            var projects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
            if (req.Projects is { Count: > 0 } wanted)
            {
                var unknown = wanted.Where(w => !projects.Any(p => DiagnosticsAnalyzer.ProjectMatches(p, w, ws))).ToList();
                if (unknown.Count > 0)
                    return Results.NotFound(new { error = $"Project(s) not in loaded solution: {string.Join(", ", unknown)}", available = projects.Select(p => p.Name) });
                projects = projects.Where(p => wanted.Any(w => DiagnosticsAnalyzer.ProjectMatches(p, w, ws))).ToList();
            }
            return Results.Ok(await DiagnosticsAnalyzer.AnalyzeProjectsAsync(projects, req.IncludeWarnings, req.MaxResults, notes, ct));
        })
            .WithName("Diagnostics")
            .WithSummary("Compiler errors (and optionally warnings) for files, projects, or the whole solution.")
            .WithDescription("With 'files': diagnostics in just those files. Otherwise compiles each project (all C# projects, or those named in 'projects'); slower on large solutions. Call /reload with the edited files first. Counts cover everything; the list is capped by maxResults (1-500).")
            .Produces<DiagnosticsResult>()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/overview", async (OverviewRequest? req, RoslynWorkspaceService ws, CancellationToken ct) =>
        {
            var solution = ws.CurrentSolution;
            if (solution is null)
                return NotReady(ws);
            var result = await OverviewAnalyzer.AnalyzeAsync(solution, ws.RepoRoot, req ?? new OverviewRequest(), ct);
            AddWorkspaceNotes(ws, (List<string>)result.Notes);
            return Results.Ok(result);
        })
            .WithName("Overview")
            .WithSummary("Project map of the loaded solution: projects, frameworks, references, test → source projects, namespaces, main public types with member signatures (no bodies).")
            .WithDescription("Declarations only, as on disk. maxTypesPerProject (1-2000) and maxMembersPerType (0-200) bound the size; types whose name contains a priorityTerms word are always kept and flagged.")
            .Produces<OverviewResult>()
            .Produces(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static bool TryGetDocument(
        RoslynWorkspaceService ws, string path,
        [NotNullWhen(true)] out Document? document, [NotNullWhen(false)] out IResult? error)
    {
        document = null;
        error = null;

        var solution = ws.CurrentSolution;
        if (solution is null)
        {
            error = NotReady(ws);
            return false;
        }

        document = ws.FindDocument(solution, path);
        if (document is null)
        {
            var fileName = Path.GetFileName(path);
            var suggestions = solution.Projects
                .SelectMany(p => p.Documents)
                .Where(d => string.Equals(d.Name, fileName, RoslynWorkspaceService.PathComparison))
                .Select(d => d.FilePath)
                .Distinct()
                .Take(5)
                .ToList();
            error = Results.NotFound(new
            {
                error = $"File not in loaded solution: {ws.ResolvePath(path)}",
                suggestions,
                hint = "If the file was just created, run a full POST /api/Analyze/reload first.",
            });
            return false;
        }

        if (document.Project.Language != LanguageNames.CSharp)
        {
            error = Results.BadRequest(new { error = $"Only C# is supported; {path} belongs to a {document.Project.Language} project." });
            document = null;
            return false;
        }

        return true;
    }

    private static IResult NotReady(RoslynWorkspaceService ws) => Results.Json(
        new
        {
            error = "Workspace is not ready. Check GET /api/Analyze/health, then POST /api/Analyze/reload with a .sln/.csproj path.",
            status = ws.StatusText,
        },
        statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>Surface load problems in every response, not just /health — partial loads silently degrade results.</summary>
    private static void AddWorkspaceNotes(RoslynWorkspaceService ws, List<string> notes)
    {
        var diagnostics = ws.WorkspaceDiagnostics;
        if (diagnostics.Count > 0)
        {
            var failures = diagnostics.Count(d => d.Kind == "Failure");
            notes.Add($"Workspace load reported {diagnostics.Count} diagnostic(s) ({failures} failure(s)); symbol resolution may be incomplete. See GET /api/Analyze/health.");
        }
        if (ws.Warnings.Count > 0)
            notes.Add($"Workspace warnings: {string.Join(" | ", ws.Warnings.Take(3))}{(ws.Warnings.Count > 3 ? " …" : "")}");
    }
}
