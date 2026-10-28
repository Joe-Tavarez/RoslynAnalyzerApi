using System.Diagnostics;
using Microsoft.CodeAnalysis;
using RoslynAnalyzerApi.Models;
using RoslynAnalyzerApi.Services;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>
/// "Does it compile?" for /diagnostics: compiler errors (and optionally warnings) for a set of files,
/// or for whole projects. Counts always cover everything found; only the listed items are capped.
/// </summary>
public static class DiagnosticsAnalyzer
{
    public const int ResultLimit = 500;

    public static async Task<DiagnosticsResult> AnalyzeFilesAsync(
        IReadOnlyList<Document> documents, bool includeWarnings, int maxResults, List<string> notes, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var found = new List<(Diagnostic Diagnostic, string Project)>();
        foreach (var doc in documents)
        {
            var model = await doc.GetSemanticModelAsync(ct);
            if (model is null)
                continue;
            found.AddRange(model.GetDiagnostics(cancellationToken: ct).Select(d => (d, doc.Project.Name)));
        }

        return Build("files", found, documents.Select(d => d.Project.Name), includeWarnings, maxResults, sw, notes);
    }

    public static async Task<DiagnosticsResult> AnalyzeProjectsAsync(
        IReadOnlyList<Project> projects, bool includeWarnings, int maxResults, List<string> notes, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var found = new List<(Diagnostic Diagnostic, string Project)>();
        foreach (var project in projects)
        {
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null)
            {
                notes.Add($"No compilation available for project {project.Name}.");
                continue;
            }
            found.AddRange(compilation.GetDiagnostics(ct).Select(d => (d, project.Name)));
        }

        return Build("projects", found, projects.Select(p => p.Name), includeWarnings, maxResults, sw, notes);
    }

    private static DiagnosticsResult Build(
        string scope, List<(Diagnostic Diagnostic, string Project)> found, IEnumerable<string> projectNames,
        bool includeWarnings, int maxResults, Stopwatch sw, List<string> notes)
    {
        var minSeverity = includeWarnings ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error;

        // Multi-targeted projects load once per target framework and report the same diagnostic each time.
        var items = found
            .Where(x => x.Diagnostic.Severity >= minSeverity)
            .Select(x => (x.Diagnostic, x.Project, Info: ToLocated(x.Diagnostic, x.Project)))
            .DistinctBy(x => (x.Info.FilePath, x.Info.Line, x.Info.Column, x.Info.Id, x.Info.Message))
            .ToList();

        var counts = projectNames
            .Distinct()
            .Select(name => new ProjectDiagnosticCount(
                name,
                items.Count(x => x.Project == name && x.Diagnostic.Severity == DiagnosticSeverity.Error),
                items.Count(x => x.Project == name && x.Diagnostic.Severity == DiagnosticSeverity.Warning)))
            .ToList();

        var limit = Math.Clamp(maxResults, 1, ResultLimit);
        var listed = items
            .OrderByDescending(x => x.Diagnostic.Severity)
            .ThenBy(x => x.Info.FilePath, StringComparer.Ordinal)
            .ThenBy(x => x.Info.Line)
            .Take(limit)
            .Select(x => x.Info)
            .ToList();

        if (items.Count > limit)
            notes.Add($"{items.Count} diagnostics found; listing the first {limit} (errors first). Counts include all of them.");

        return new DiagnosticsResult(
            scope,
            items.Count(x => x.Diagnostic.Severity == DiagnosticSeverity.Error),
            items.Count(x => x.Diagnostic.Severity == DiagnosticSeverity.Warning),
            counts,
            listed,
            items.Count > limit,
            sw.ElapsedMilliseconds,
            notes);
    }

    private static LocatedDiagnosticInfo ToLocated(Diagnostic d, string project)
    {
        var info = CodeAnalyzer.ToInfo(d);
        var path = d.Location.IsInSource ? d.Location.SourceTree?.FilePath : null;
        return new LocatedDiagnosticInfo(path, project, info.Id, info.Severity, info.Message, info.Line, info.Column);
    }

    /// <summary>Match by project name or by .csproj path.</summary>
    public static bool ProjectMatches(Project project, string nameOrPath, RoslynWorkspaceService ws) =>
        string.Equals(project.Name, nameOrPath, StringComparison.OrdinalIgnoreCase)
        // Multi-targeted projects are named "Foo(net8.0)".
        || project.Name.StartsWith(nameOrPath + "(", StringComparison.OrdinalIgnoreCase)
        || ws.IsSamePath(project.FilePath, nameOrPath);
}
