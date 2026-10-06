using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynAnalyzerApi.Models;
using RoslynAnalyzerApi.Services;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>
/// Analyzes code submitted in the request body (/code). If it can be placed inside a loaded
/// project it gets full symbol resolution in a forked, in-memory solution (the workspace and
/// disk are untouched). Otherwise it compiles against the .NET base libraries only, and the
/// response's analysisMode/notes say so — the agent must know which one it got.
/// </summary>
public static class SnippetAnalyzer
{
    private const string DefaultFileName = "Submitted.cs";

    // Mirrors the SDK's ImplicitUsings so typical snippets don't drown in CS0246 errors.
    private const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private static readonly Lazy<IReadOnlyList<MetadataReference>> FrameworkReferences = new(LoadFrameworkReferences);

    public static async Task<FileAnalysisResult> AnalyzeAsync(AnalyzeCodeRequest req, RoslynWorkspaceService ws, CancellationToken ct)
    {
        var code = req.Code ?? "";
        var notes = new List<string>();
        var fullFilePath = req.FilePath is null ? null : ws.ResolvePath(req.FilePath);

        var solution = ws.CurrentSolution;
        if (solution is null)
        {
            notes.Add($"Workspace status is '{ws.StatusText}', so no project context is available.");
        }
        else if (req.SolutionPath is not null && !ws.IsSamePath(req.SolutionPath, ws.LoadedPath))
        {
            notes.Add($"solutionPath '{req.SolutionPath}' is not the loaded workspace ('{ws.LoadedPath}'). " +
                      "POST /api/Analyze/reload with that path to analyze against it.");
            solution = null;
        }

        DocumentId? existingId = null;
        var project = solution is null ? null : FindProject(solution, req, fullFilePath, ws, notes, out existingId);

        if (project is not null && project.Language == LanguageNames.CSharp)
        {
            Document doc;
            if (existingId is not null && existingId.ProjectId == project.Id)
            {
                doc = project.Solution.WithDocumentText(existingId, SourceText.From(code)).GetDocument(existingId)!;
                notes.Add($"Analyzed as an in-memory replacement of {fullFilePath} in project '{project.Name}'. The file on disk and the loaded workspace are unchanged.");
            }
            else
            {
                var projectDir = project.FilePath is null ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(project.FilePath)!;
                var path = fullFilePath ?? Path.Combine(projectDir, DefaultFileName);
                doc = project.AddDocument(Path.GetFileName(path), SourceText.From(code), filePath: path);
                notes.Add($"Analyzed as an in-memory new document in project '{project.Name}'. The file on disk and the loaded workspace are unchanged.");
            }

            var result = await CodeAnalyzer.AnalyzeDocumentAsync(doc, "semantic-project", req.IncludeDiagnostics, ct);
            result.Notes.InsertRange(0, notes);
            return result;
        }

        var tree = CSharpSyntaxTree.ParseText(code, path: fullFilePath ?? DefaultFileName, cancellationToken: ct);
        var usingsTree = CSharpSyntaxTree.ParseText(ImplicitUsings, path: "__ImplicitUsings.cs", cancellationToken: ct);
        var compilation = CSharpCompilation.Create(
            "SubmittedCode",
            [tree, usingsTree],
            FrameworkReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        notes.Add("No matching project in the loaded workspace: symbols were resolved against the .NET base libraries " +
                  "(plus SDK implicit usings) only. Types from the repository or NuGet packages are unresolved, so " +
                  "related errors such as CS0246 are expected and such calls are marked '(unresolved)'. " +
                  "Pass filePath or projectPath inside the loaded solution for full resolution.");

        var fallback = CodeAnalyzer.Analyze(
            await tree.GetRootAsync(ct), compilation.GetSemanticModel(tree), fullFilePath, null,
            "semantic-framework-only", req.IncludeDiagnostics, ct);
        fallback.Notes.InsertRange(0, notes);
        return fallback;
    }

    private static Project? FindProject(
        Solution solution, AnalyzeCodeRequest req, string? fullFilePath, RoslynWorkspaceService ws,
        List<string> notes, out DocumentId? existingId)
    {
        existingId = null;

        // 1. The file already exists in the solution.
        if (fullFilePath is not null)
        {
            existingId = solution.GetDocumentIdsWithFilePath(fullFilePath).FirstOrDefault();
            if (existingId is not null)
                return solution.GetProject(existingId.ProjectId);
        }

        // 2. An explicit project.
        if (req.ProjectPath is not null)
        {
            var projectPath = ws.ResolvePath(req.ProjectPath);
            var match = solution.Projects.FirstOrDefault(p =>
                p.FilePath is not null && string.Equals(Path.GetFullPath(p.FilePath), projectPath, RoslynWorkspaceService.PathComparison));
            if (match is not null)
                return match;
            notes.Add($"projectPath '{req.ProjectPath}' is not in the loaded solution.");
        }

        // 3. A new file: the project whose directory most specifically contains it.
        if (fullFilePath is not null)
        {
            var owner = solution.Projects
                .Where(p => p.FilePath is not null && p.Language == LanguageNames.CSharp)
                .Select(p => (Project: p, Dir: Path.GetDirectoryName(Path.GetFullPath(p.FilePath!))! + Path.DirectorySeparatorChar))
                .Where(x => fullFilePath.StartsWith(x.Dir, RoslynWorkspaceService.PathComparison))
                .OrderByDescending(x => x.Dir.Length)
                .Select(x => x.Project)
                .FirstOrDefault();
            if (owner is not null)
                return owner;
        }

        // 4. Only the solution was named: usable only if it's unambiguous.
        if (req.SolutionPath is not null)
        {
            var csharp = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
            if (csharp.Count == 1)
                return csharp[0];
            notes.Add($"solutionPath alone is ambiguous ({csharp.Count} C# projects); pass filePath or projectPath.");
        }

        return null;
    }

    private static IReadOnlyList<MetadataReference> LoadFrameworkReferences()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path =>
            {
                var name = Path.GetFileNameWithoutExtension(path);
                return name is "mscorlib" or "netstandard"
                    || name.StartsWith("System", StringComparison.Ordinal)
                    || (name.StartsWith("Microsoft.", StringComparison.Ordinal)
                        && !name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                        && !name.StartsWith("Microsoft.Build", StringComparison.Ordinal));
            })
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
    }
}
