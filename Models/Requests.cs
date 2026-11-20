namespace RoslynAnalyzerApi.Models;

// File paths may be absolute or relative to the loaded solution's directory.

public sealed class AnalyzeFileRequest
{
    public string? FilePath { get; init; }
    public bool IncludeDiagnostics { get; init; } = true;
}

public sealed class AnalyzeMethodRequest
{
    public string? FilePath { get; init; }
    /// <summary>"Name" or "Type.Name". Accessors are "Property.get" etc.</summary>
    public string? MethodName { get; init; }
    public string? ContainingType { get; init; }
    /// <summary>1-based line anywhere inside the method; picks the innermost match.</summary>
    public int? Line { get; init; }
    public bool IncludeSource { get; init; } = true;
    public bool IncludeCallers { get; init; } = true;
    public int MaxCallers { get; init; } = 25;
}

public sealed class DeepAnalysisRequest
{
    public string? FilePath { get; init; }
    /// <summary>Restrict the call graph to one method instead of every method in the file.</summary>
    public string? MethodName { get; init; }
    public bool IncludeCallGraph { get; init; } = true;
    public bool IncludeReferences { get; init; } = true;
    public bool IncludeImplementations { get; init; } = true;
    public bool IncludeDependencies { get; init; } = true;
    public int MaxDepth { get; init; } = 2;
    public int MaxResults { get; init; } = 50;
}

public sealed class AnalyzeCodeRequest
{
    public string? Code { get; init; }
    public string? FilePath { get; init; }
    public string? ProjectPath { get; init; }
    public string? SolutionPath { get; init; }
    public bool IncludeDiagnostics { get; init; } = true;
}

public sealed class ReloadRequest
{
    /// <summary>.sln or .csproj. Defaults to the currently loaded / configured path.</summary>
    public string? Path { get; init; }
    /// <summary>If set, only re-reads these files from disk (fast). New files need a full reload.</summary>
    public List<string>? Files { get; init; }
    /// <summary>Run `dotnet restore` before loading (full reload only).</summary>
    public bool? Restore { get; init; }
}

public sealed class DiagnosticsRequest
{
    /// <summary>Only report diagnostics in these files. Omit to compile whole projects.</summary>
    public List<string>? Files { get; init; }
    /// <summary>Project names or .csproj paths to compile. Omit for every C# project in the solution.</summary>
    public List<string>? Projects { get; init; }
    public bool IncludeWarnings { get; init; }
    public int MaxResults { get; init; } = 100;
}

/// <summary>Project map for an up-front context block (exploratory roslyn-context condition).</summary>
public sealed class OverviewRequest
{
    /// <summary>Public types kept per project, highest score first (1-2000). Types matching a priority term are always kept.</summary>
    public int MaxTypesPerProject { get; init; } = 150;
    /// <summary>Member signatures kept per type (0-200); memberCount still counts all.</summary>
    public int MaxMembersPerType { get; init; } = 30;
    /// <summary>Words (e.g. from the task text); types whose name contains one are always kept and flagged.</summary>
    public List<string>? PriorityTerms { get; init; }
}
