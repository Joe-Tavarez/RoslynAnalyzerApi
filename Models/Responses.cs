namespace RoslynAnalyzerApi.Models;

// Explicit DTOs only — raw Roslyn types (ISymbol, SyntaxNode) don't serialize cleanly.
// Line and column numbers are 1-based.

public sealed record WorkspaceDiagnosticInfo(string Kind, string Message);

public sealed record DiagnosticInfo(string Id, string Severity, string Message, int Line, int Column);

public sealed record ProjectSummary(string Name, string? FilePath, int DocumentCount, int MetadataReferenceCount);

public sealed record HealthResponse(
    string Status,
    string? SolutionPath,
    DateTimeOffset? LoadedAt,
    long? LoadDurationMs,
    int ProjectCount,
    int DocumentCount,
    int WorkspaceDiagnosticCount,
    IReadOnlyList<WorkspaceDiagnosticInfo> WorkspaceDiagnostics,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> SkippedProjects,
    IReadOnlyList<ProjectSummary> Projects,
    string? Error);

public sealed record ReloadResponse(
    bool Success,
    string Mode,
    string Status,
    string? SolutionPath,
    long ElapsedMs,
    int ProjectCount,
    int DocumentCount,
    int WorkspaceDiagnosticCount,
    IReadOnlyList<WorkspaceDiagnosticInfo> WorkspaceDiagnostics,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> SkippedProjects,
    IReadOnlyList<string>? Updated,
    IReadOnlyList<string>? Removed,
    IReadOnlyList<string>? NotInSolution,
    string? Error);

public sealed record TypeSummary(
    string Name,
    string FullName,
    string Kind,
    IReadOnlyList<string> Modifiers,
    int StartLine,
    int EndLine,
    string? BaseType,
    IReadOnlyList<string> Interfaces,
    IReadOnlyList<string> Attributes,
    int MemberCount);

public sealed record MethodSummary(
    string Name,
    string Kind,
    string? ContainingType,
    string Signature,
    string? ReturnType,
    IReadOnlyList<string> Modifiers,
    IReadOnlyList<string> Parameters,
    int StartLine,
    int EndLine,
    int CyclomaticComplexity,
    bool IsAsync,
    IReadOnlyList<string> Calls);

public sealed record DetectedPattern(string Pattern, string Target, string Evidence);

public sealed record FileMetrics(
    int TotalLines,
    int TypeCount,
    int MethodCount,
    double AverageComplexity,
    int MaxComplexity,
    string? MostComplexMethod);

/// <param name="AnalysisMode">
/// "semantic" (file from the loaded solution), "semantic-project" (submitted code analyzed inside a
/// loaded project), "semantic-framework-only" (submitted code, .NET base libraries only), or
/// "syntax-only".
/// </param>
public sealed record FileAnalysisResult(
    string? FilePath,
    string? Project,
    string AnalysisMode,
    FileMetrics Metrics,
    IReadOnlyList<string> Usings,
    IReadOnlyList<TypeSummary> Types,
    IReadOnlyList<MethodSummary> Methods,
    IReadOnlyList<DetectedPattern> Patterns,
    IReadOnlyList<DiagnosticInfo>? Diagnostics,
    List<string> Notes);

public sealed record SymbolLocation(string Symbol, string? FilePath, int Line);

public sealed record ReferencedMember(string Symbol, string Kind);

public sealed record MethodDetail(
    MethodSummary Method,
    string? Source,
    IReadOnlyList<string> Locals,
    IReadOnlyList<ReferencedMember> ReferencedMembers,
    IReadOnlyList<string> ThrownExceptions,
    int AwaitCount,
    int ReturnCount,
    IReadOnlyList<string> Implements,
    string? Overrides,
    IReadOnlyList<SymbolLocation>? Callers,
    bool CallersTruncated,
    IReadOnlyList<DiagnosticInfo> Diagnostics);

public sealed record MethodAnalysisResult(
    string? FilePath,
    string? Project,
    string AnalysisMode,
    IReadOnlyList<MethodDetail> Matches,
    List<string> Notes);

public sealed record CallEdge(string Caller, string Callee, string? FilePath, int Line, int Depth);

public sealed record CallGraph(IReadOnlyList<CallEdge> Callers, IReadOnlyList<CallEdge> Callees, bool Truncated);

public sealed record ReferenceLocationInfo(string? FilePath, int Line, string Snippet);

public sealed record ReferenceGroup(string Symbol, int TotalCount, IReadOnlyList<ReferenceLocationInfo> Locations);

/// <param name="Relation">implements, inherits, implementedBy, derivedBy, overriddenBy</param>
public sealed record ImplementationInfo(string Symbol, string Relation, string Other, string? FilePath, int Line);

/// <param name="Origin">"solution" (declared in the loaded repo) or "external" (assembly/package)</param>
public sealed record TypeDependency(string Type, string Origin, string Container, string? FilePath);

public sealed record ProjectDependencies(
    string Project,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> ReferencedBy,
    int MetadataReferenceCount);

public sealed record DependencyInfo(ProjectDependencies Project, IReadOnlyList<TypeDependency> Types, bool Truncated);

public sealed record DeepAnalysisResult(
    FileAnalysisResult File,
    CallGraph? CallGraph,
    IReadOnlyList<ReferenceGroup>? References,
    IReadOnlyList<ImplementationInfo>? Implementations,
    DependencyInfo? Dependencies,
    long ElapsedMs,
    List<string> Notes);

public sealed record LocatedDiagnosticInfo(
    string? FilePath, string Project, string Id, string Severity, string Message, int Line, int Column);

public sealed record ProjectDiagnosticCount(string Project, int Errors, int Warnings);

/// <param name="Scope">"files" (only the requested files) or "projects" (whole-project compilation)</param>
public sealed record DiagnosticsResult(
    string Scope,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<ProjectDiagnosticCount> Projects,
    IReadOnlyList<LocatedDiagnosticInfo> Diagnostics,
    bool Truncated,
    long ElapsedMs,
    List<string> Notes);

public sealed record OverviewNamespace(string Name, int TypeCount);

public sealed record OverviewType(
    string Name,
    string Kind,
    string? File,
    IReadOnlyList<string> BaseTypes,
    IReadOnlyList<string> Members,
    int MemberCount,
    int DerivedCount,
    IReadOnlyList<string> MatchedTerms);

public sealed record OverviewProject(
    string Name,
    string? Path,
    IReadOnlyList<string> TargetFrameworks,
    bool IsTestProject,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> TestedProjects,
    int DocumentCount,
    IReadOnlyList<OverviewNamespace> Namespaces,
    int PublicTypeCount,
    IReadOnlyList<OverviewType> Types);

public sealed record OverviewResult(
    string? SolutionPath,
    string? RepoRoot,
    IReadOnlyList<OverviewProject> Projects,
    IReadOnlyList<string> Notes);
