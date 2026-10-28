using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynAnalyzerMcp;

/// <summary>
/// One tool per Roslyn Analyzer API endpoint. The descriptions are what the agent reads to decide
/// when to use each tool; they are part of the experimental treatment, so change them deliberately.
/// Responses are the API's JSON (lines are 1-based).
/// </summary>
[McpServerToolType]
public sealed class RoslynTools(RoslynApiClient api, PathMapper paths)
{
    private const string FilePathHelp =
        "C# file path relative to the repository root (e.g. src/Foo/Bar.cs), or absolute.";

    [McpServerTool(Name = "roslyn_health", ReadOnly = true, Idempotent = true)]
    [Description(
        "Check that the Roslyn compiler service is running and the solution is loaded. Call this FIRST, " +
        "before any other roslyn_* tool. 'status' must be 'ready' (otherwise call roslyn_reload). If " +
        "workspaceDiagnosticCount > 0 or 'warnings' is non-empty, some projects loaded incompletely and " +
        "answers about code in them may be missing symbols.")]
    public Task<CallToolResult> Health(CancellationToken ct) => api.GetAsync("health", ct);

    [McpServerTool(Name = "roslyn_reload", Idempotent = true)]
    [Description(
        "Make Roslyn see changes on disk. Roslyn does NOT see your edits until you call this. After " +
        "editing existing .cs files, pass them in 'files' (fast). After creating or deleting files, or " +
        "editing .csproj/.sln/props files, call without 'files' for a full reload (slower: seconds to minutes).")]
    public Task<CallToolResult> Reload(
        [Description("Edited files to re-read (fast path). Omit for a full reload.")] string[]? files = null,
        [Description("Solution (.sln/.slnf) or project (.csproj) to load. Omit to reload the current one.")] string? path = null,
        [Description("Run 'dotnet restore' before a full reload (needed after changing package references).")] bool? restore = null,
        CancellationToken ct = default) =>
        api.PostAsync("reload", new { files = paths.ToHost(files), path = paths.ToHost(path), restore }, ct);

    [McpServerTool(Name = "roslyn_analyze_file", ReadOnly = true, Idempotent = true)]
    [Description(
        "Compiler-verified overview of one C# file: its types (base types, interfaces), every method with " +
        "its exact signature, cyclomatic complexity and the exact symbols it calls (overloads resolved), " +
        "detected patterns, and the compiler's errors and warnings for the file. Use it to learn real " +
        "signatures instead of guessing, and after an edit (+ roslyn_reload) to confirm the file compiles.")]
    public Task<CallToolResult> AnalyzeFile(
        [Description(FilePathHelp)] string filePath,
        [Description("Include compiler errors/warnings (default true).")] bool includeDiagnostics = true,
        CancellationToken ct = default) =>
        api.PostAsync("file", new { filePath = paths.ToHost(filePath), includeDiagnostics }, ct);

    [McpServerTool(Name = "roslyn_analyze_method", ReadOnly = true, Idempotent = true)]
    [Description(
        "Closer look at one method, found by name and/or a line inside it: source, typed locals, fields and " +
        "properties it uses, exceptions it throws, interface members it implements or overrides, and every " +
        "caller in the solution (overload-precise, including calls through interfaces). Use it before " +
        "changing a method's signature or behavior to find everything affected. If not found, the error " +
        "lists the methods available in the file.")]
    public Task<CallToolResult> AnalyzeMethod(
        [Description(FilePathHelp)] string filePath,
        [Description("Method name, or Type.Method. Accessors: Property.get / Property.set.")] string? methodName = null,
        [Description("1-based line anywhere inside the method (picks the innermost one).")] int? line = null,
        [Description("Containing type name, to disambiguate.")] string? containingType = null,
        [Description("Include the method's source (default true).")] bool includeSource = true,
        [Description("Find callers across the solution (default true).")] bool includeCallers = true,
        [Description("Maximum callers to return (default 25).")] int maxCallers = 25,
        CancellationToken ct = default) =>
        api.PostAsync("method", new
        {
            filePath = paths.ToHost(filePath), methodName, line, containingType, includeSource, includeCallers, maxCallers,
        }, ct);

    [McpServerTool(Name = "roslyn_analyze_deep", ReadOnly = true, Idempotent = true)]
    [Description(
        "Solution-wide view of one file: call graph (who calls its methods and what they call, up to " +
        "maxDepth), references to its types from other files and projects, implementations/overrides/" +
        "derived types, and the types and projects it depends on. Use it to understand the impact of a " +
        "change across the repository. Can be slow and large on big repositories: keep maxDepth and " +
        "maxResults small, or set methodName to focus the call graph.")]
    public Task<CallToolResult> AnalyzeDeep(
        [Description(FilePathHelp)] string filePath,
        [Description("Restrict the call graph to this method.")] string? methodName = null,
        [Description("Include callers/callees (default true).")] bool includeCallGraph = true,
        [Description("Include references to the file's types (default true).")] bool includeReferences = true,
        [Description("Include implementations, overrides and derived types (default true).")] bool includeImplementations = true,
        [Description("Include type and project dependencies (default true).")] bool includeDependencies = true,
        [Description("Call-graph depth, 1-5 (default 2).")] int maxDepth = 2,
        [Description("Maximum items per section, 1-500 (default 50).")] int maxResults = 50,
        CancellationToken ct = default) =>
        api.PostAsync("deep", new
        {
            filePath = paths.ToHost(filePath), methodName, includeCallGraph, includeReferences,
            includeImplementations, includeDependencies, maxDepth, maxResults,
        }, ct);

    [McpServerTool(Name = "roslyn_analyze_code", ReadOnly = true, Idempotent = true)]
    [Description(
        "Compile and analyze C# code passed as text, without writing it to disk, e.g. to check that a " +
        "planned edit compiles before applying it. Pass filePath (an existing file to replace in memory, " +
        "or a new file's path) so the code is compiled inside the right project. Check 'analysisMode' in " +
        "the result: 'semantic-project' means real project context; 'semantic-framework-only' means only " +
        ".NET base types were available, so errors about repository types are expected there.")]
    public Task<CallToolResult> AnalyzeCode(
        [Description("Complete C# source text (a whole file).")] string code,
        [Description("Where the code would live: " + FilePathHelp)] string? filePath = null,
        [Description("Project (.csproj) to compile in, if filePath doesn't identify one.")] string? projectPath = null,
        [Description("Include compiler errors/warnings (default true).")] bool includeDiagnostics = true,
        CancellationToken ct = default) =>
        api.PostAsync("code", new
        {
            code, filePath = paths.ToHost(filePath), projectPath = paths.ToHost(projectPath), includeDiagnostics,
        }, ct);

    [McpServerTool(Name = "roslyn_diagnostics", ReadOnly = true, Idempotent = true)]
    [Description(
        "Does the code compile? Returns compiler errors (and optionally warnings) with file, line and " +
        "error code, plus per-project counts. Call roslyn_reload with your edited files first. Pass 'files' " +
        "for a fast check of just the files you changed; omit it to compile whole projects (catches errors " +
        "your change caused elsewhere, e.g. in callers; slower). An errorCount of 0 means the compiler " +
        "found no errors.")]
    public Task<CallToolResult> Diagnostics(
        [Description("Only check these files. " + FilePathHelp)] string[]? files = null,
        [Description("Project names or .csproj paths to compile. Omit for every project.")] string[]? projects = null,
        [Description("Include warnings as well as errors (default false).")] bool includeWarnings = false,
        [Description("Maximum diagnostics to list, 1-500 (default 100).")] int maxResults = 100,
        CancellationToken ct = default) =>
        api.PostAsync("diagnostics", new
        {
            files = paths.ToHost(files), projects = paths.ToHost(projects), includeWarnings, maxResults,
        }, ct);
}
