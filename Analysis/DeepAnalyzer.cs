using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>
/// Solution-aware analysis of one file: call graph, references, implementations and
/// dependencies. Everything is capped by MaxDepth / MaxResults because SymbolFinder
/// results grow fast on real repositories.
/// </summary>
public static class DeepAnalyzer
{
    public const int DepthLimit = 5;
    public const int ResultLimit = 500;
    private const int MaxSnippetChars = 200;

    public static async Task<DeepAnalysisResult> AnalyzeAsync(Document document, DeepAnalysisRequest req, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var solution = document.Project.Solution;
        var notes = new List<string>();
        var maxDepth = Math.Clamp(req.MaxDepth, 1, DepthLimit);
        var maxResults = Math.Clamp(req.MaxResults, 1, ResultLimit);
        if (maxDepth != req.MaxDepth || maxResults != req.MaxResults)
            notes.Add($"Limits clamped to maxDepth={maxDepth}, maxResults={maxResults} (allowed: depth 1-{DepthLimit}, results 1-{ResultLimit}).");

        var file = await CodeAnalyzer.AnalyzeDocumentAsync(document, "semantic", includeDiagnostics: true, ct);
        var root = await document.GetSyntaxRootAsync(ct) ?? throw new InvalidOperationException("No syntax root.");
        var model = await document.GetSemanticModelAsync(ct) ?? throw new InvalidOperationException("No semantic model.");

        var typeSymbols = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
            .Select(t => model.GetDeclaredSymbol(t, ct))
            .OfType<INamedTypeSymbol>()
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .ToList();

        var methodNodes = CodeAnalyzer.MethodLikeNodes(root);
        if (!string.IsNullOrWhiteSpace(req.MethodName))
            methodNodes = methodNodes.Where(n => CodeAnalyzer.NameMatches(n, req.MethodName));
        var methodSymbols = methodNodes
            .Select(n => model.GetDeclaredSymbol(n, ct))
            .OfType<IMethodSymbol>()
            .Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)
            .ToList();
        if (!string.IsNullOrWhiteSpace(req.MethodName) && methodSymbols.Count == 0)
            notes.Add($"No method named '{req.MethodName}' in this file; call graph is empty.");

        var callGraph = req.IncludeCallGraph ? await BuildCallGraphAsync(methodSymbols, solution, maxDepth, maxResults, ct) : null;
        var references = req.IncludeReferences ? await FindTypeReferencesAsync(typeSymbols, document, maxResults, ct) : null;
        var implementations = req.IncludeImplementations ? await FindImplementationsAsync(typeSymbols, solution, maxResults, ct) : null;
        var dependencies = req.IncludeDependencies ? CollectDependencies(document, root, model, typeSymbols, maxResults, ct) : null;

        return new DeepAnalysisResult(file, callGraph, references, implementations, dependencies, sw.ElapsedMilliseconds, notes);
    }

    // ---- call graph ------------------------------------------------------------------------

    private static async Task<CallGraph> BuildCallGraphAsync(
        IReadOnlyList<IMethodSymbol> roots, Solution solution, int maxDepth, int maxResults, CancellationToken ct)
    {
        var truncated = false;

        // Callers (who calls into this file), breadth-first up to maxDepth.
        var callers = new List<CallEdge>();
        var visited = new HashSet<ISymbol>(roots, SymbolEqualityComparer.Default);
        var queue = new Queue<(ISymbol Symbol, int Depth)>(roots.Select(r => ((ISymbol)r, 1)));
        while (queue.Count > 0 && !truncated)
        {
            var (target, depth) = queue.Dequeue();
            foreach (var caller in await SymbolFinder.FindCallersAsync(target, solution, ct))
            {
                if (callers.Count >= maxResults)
                {
                    truncated = true;
                    break;
                }
                var loc = caller.Locations.FirstOrDefault(l => l.IsInSource);
                callers.Add(new CallEdge(
                    Display(caller.CallingSymbol), Display(target),
                    loc?.GetLineSpan().Path, loc is null ? 0 : CodeAnalyzer.LineOf(loc), depth));
                if (depth < maxDepth && caller.CallingSymbol is IMethodSymbol or IPropertySymbol && visited.Add(caller.CallingSymbol))
                    queue.Enqueue((caller.CallingSymbol, depth + 1));
            }
        }

        // Callees (what this file calls), following only symbols declared in the solution.
        var callees = new List<CallEdge>();
        var seenEdges = new HashSet<string>();
        var expanded = new HashSet<ISymbol>(roots, SymbolEqualityComparer.Default);
        var pending = new Queue<(IMethodSymbol Method, int Depth)>(roots.Select(r => (r, 1)));
        var calleeTruncated = false;
        while (pending.Count > 0 && !calleeTruncated)
        {
            var (method, depth) = pending.Dequeue();
            foreach (var syntaxRef in method.DeclaringSyntaxReferences)
            {
                var doc = solution.GetDocument(syntaxRef.SyntaxTree);
                if (doc is null)
                    continue;
                var node = await syntaxRef.GetSyntaxAsync(ct);
                var sm = await doc.GetSemanticModelAsync(ct);
                if (sm is null)
                    continue;

                foreach (var call in CodeAnalyzer.DescendantsExcludingLocalFunctions(node)
                             .Where(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
                {
                    var info = sm.GetSymbolInfo(call, ct);
                    if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol callee)
                        continue;
                    var from = Display(method);
                    var to = Display(callee);
                    if (!seenEdges.Add($"{from}->{to}"))
                        continue;
                    if (callees.Count >= maxResults)
                    {
                        calleeTruncated = true;
                        break;
                    }
                    callees.Add(new CallEdge(from, to, doc.FilePath, CodeAnalyzer.LineOf(call), depth));

                    var definition = callee.ReducedFrom ?? callee.OriginalDefinition;
                    if (depth < maxDepth && definition.Locations.Any(l => l.IsInSource) && expanded.Add(definition))
                        pending.Enqueue((definition, depth + 1));
                }
                if (calleeTruncated)
                    break;
            }
        }

        return new CallGraph(callers, callees, truncated || calleeTruncated);
    }

    // ---- references ------------------------------------------------------------------------

    private static async Task<List<ReferenceGroup>> FindTypeReferencesAsync(
        IReadOnlyList<INamedTypeSymbol> types, Document document, int maxResults, CancellationToken ct)
    {
        var groups = new List<ReferenceGroup>();
        foreach (var type in types)
        {
            var refs = await SymbolFinder.FindReferencesAsync(type, document.Project.Solution, ct);
            var locations = refs.SelectMany(r => r.Locations)
                .Where(l => !l.IsImplicit)
                // References from other files are the interesting ones; list them first.
                .OrderBy(l => l.Document.Id == document.Id)
                .ThenBy(l => l.Document.FilePath)
                .ThenBy(l => l.Location.SourceSpan.Start)
                .ToList();

            var infos = new List<ReferenceLocationInfo>();
            foreach (var loc in locations.Take(maxResults))
            {
                var line = loc.Location.GetLineSpan().StartLinePosition.Line;
                var text = await loc.Document.GetTextAsync(ct);
                var snippet = text.Lines[line].ToString().Trim();
                if (snippet.Length > MaxSnippetChars)
                    snippet = snippet[..MaxSnippetChars] + "…";
                infos.Add(new ReferenceLocationInfo(loc.Document.FilePath, line + 1, snippet));
            }
            groups.Add(new ReferenceGroup(Display(type), locations.Count, infos));
        }
        return groups;
    }

    // ---- implementations -------------------------------------------------------------------

    private static async Task<List<ImplementationInfo>> FindImplementationsAsync(
        IReadOnlyList<INamedTypeSymbol> types, Solution solution, int maxResults, CancellationToken ct)
    {
        var results = new List<ImplementationInfo>();
        void Add(ISymbol symbol, string relation, ISymbol other)
        {
            if (results.Count >= maxResults)
                return;
            var loc = other.Locations.FirstOrDefault(l => l.IsInSource);
            results.Add(new ImplementationInfo(
                Display(symbol), relation, Display(other),
                loc?.GetLineSpan().Path, loc is null ? 0 : CodeAnalyzer.LineOf(loc)));
        }

        foreach (var type in types)
        {
            // Outward: what this type builds on.
            if (type.BaseType is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) } baseType)
                Add(type, "inherits", baseType);
            foreach (var iface in type.Interfaces)
                Add(type, "implements", iface);

            // Inward: what builds on this type.
            if (type.TypeKind == TypeKind.Interface)
            {
                foreach (var impl in await SymbolFinder.FindImplementationsAsync(type, solution, transitive: true, cancellationToken: ct))
                    Add(type, "implementedBy", impl);
                foreach (var derived in await SymbolFinder.FindDerivedInterfacesAsync(type, solution, transitive: true, cancellationToken: ct))
                    Add(type, "derivedBy", derived);
            }
            else if (type.TypeKind == TypeKind.Class && !type.IsSealed && !type.IsStatic)
            {
                foreach (var derived in await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: ct))
                    Add(type, "derivedBy", derived);
            }

            foreach (var member in type.GetMembers())
            {
                if (results.Count >= maxResults)
                    break;
                var isMethodLike = member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IEventSymbol;
                if (!isMethodLike)
                    continue;

                if (type.TypeKind == TypeKind.Interface)
                {
                    foreach (var impl in await SymbolFinder.FindImplementationsAsync(member, solution, cancellationToken: ct))
                        Add(member, "implementedBy", impl);
                }
                else if (member.IsAbstract || member.IsVirtual || member.IsOverride)
                {
                    foreach (var ov in await SymbolFinder.FindOverridesAsync(member, solution, cancellationToken: ct))
                        Add(member, "overriddenBy", ov);
                }
            }

            if (results.Count >= maxResults)
                break;
        }
        return results;
    }

    // ---- dependencies ----------------------------------------------------------------------

    private static DependencyInfo CollectDependencies(
        Document document, SyntaxNode root, SemanticModel model,
        IReadOnlyList<INamedTypeSymbol> ownTypes, int maxResults, CancellationToken ct)
    {
        var solution = document.Project.Solution;
        var project = document.Project;
        var own = new HashSet<ISymbol>(ownTypes, SymbolEqualityComparer.Default);
        var deps = new Dictionary<string, TypeDependency>();

        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var symbol = model.GetSymbolInfo(name, ct).Symbol;
            var type = symbol switch
            {
                INamedTypeSymbol nt => nt,
                IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol => symbol.ContainingType,
                _ => null,
            };
            if (type is null || type.SpecialType != SpecialType.None || type.IsAnonymousType || type.IsTupleType)
                continue;
            type = type.OriginalDefinition;
            if (own.Contains(type) || (type.ContainingType is { } outer && own.Contains(outer.OriginalDefinition)))
                continue;

            var key = type.ToDisplayString();
            if (deps.ContainsKey(key))
                continue;

            var source = type.Locations.FirstOrDefault(l => l.IsInSource);
            deps[key] = source is not null
                ? new TypeDependency(key, "solution", solution.GetDocument(source.SourceTree)?.Project.Name ?? "?", source.GetLineSpan().Path)
                : new TypeDependency(key, "external", type.ContainingAssembly?.Name ?? "?", null);
        }

        var ordered = deps.Values.OrderBy(d => d.Origin == "solution" ? 0 : 1).ThenBy(d => d.Type).ToList();
        var projectDeps = new ProjectDependencies(
            project.Name,
            project.ProjectReferences.Select(r => solution.GetProject(r.ProjectId)?.Name ?? r.ProjectId.ToString()).ToList(),
            solution.Projects.Where(p => p.ProjectReferences.Any(r => r.ProjectId == project.Id)).Select(p => p.Name).ToList(),
            project.MetadataReferences.Count);

        return new DependencyInfo(projectDeps, ordered.Take(maxResults).ToList(), ordered.Count > maxResults);
    }

    private static string Display(ISymbol symbol) => symbol.ToDisplayString(CodeAnalyzer.MemberFormat);
}
