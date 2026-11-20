using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>
/// Compact project map of the loaded solution, as it is on disk (no method bodies): projects and target
/// frameworks, project-to-project references, test project → source projects, namespaces, and the main
/// public types with their member signatures. Built for an up-front context block, so it only declares,
/// never binds bodies, and is deterministic for a given checkout.
/// </summary>
public static class OverviewAnalyzer
{
    // Assemblies a test project references (any of them marks it as a test project).
    private static readonly string[] TestAssemblies =
    [
        "xunit.core", "xunit.assert", "xunit.v3.core", "nunit.framework", "Microsoft.VisualStudio.TestPlatform.TestFramework",
        "MSTest.TestFramework", "Microsoft.TestPlatform.CoreUtilities", "Microsoft.VisualStudio.TestPlatform.ObjectModel",
    ];
    private static readonly Regex TestName = new(@"(^|[.\-_])(Unit|Integration|Functional|Acceptance)?(Test|Tests|Spec|Specs)$", RegexOptions.IgnoreCase);
    private static readonly Regex TfmSuffix = new(@"^(?<name>.*)\((?<tfm>[^()]+)\)$");
    private static readonly Regex TfmLike = new(@"^(net\d|netstandard\d|netcoreapp\d|net\d{2,3}$)", RegexOptions.IgnoreCase);

    private static readonly SymbolDisplayFormat TypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat ShortTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat MemberFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType |
                       SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeRef,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
                          SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                              SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static async Task<OverviewResult> AnalyzeAsync(Solution solution, string? repoRoot, OverviewRequest req, CancellationToken ct)
    {
        var maxTypes = Math.Clamp(req.MaxTypesPerProject, 1, 2000);
        var maxMembers = Math.Clamp(req.MaxMembersPerType, 0, 200);
        var terms = (req.PriorityTerms ?? [])
            .Select(t => t.Trim()).Where(t => t.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var notes = new List<string>();

        string? Rel(string? path) =>
            path is null ? null : repoRoot is null ? path : Path.GetRelativePath(repoRoot, path).Replace('\\', '/');

        // One entry per project file: MSBuildWorkspace loads a multi-targeted project once per framework
        // ("Serilog(net8.0)"). The framework with the most documents represents it; frameworks are unioned.
        var groups = solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp)
            .GroupBy(p => p.FilePath ?? p.Name)
            .Select(g => new
            {
                Projects = g.ToList(),
                Main = g.OrderByDescending(p => p.DocumentIds.Count).ThenBy(p => p.Name, StringComparer.Ordinal).First(),
            })
            .OrderBy(g => Rel(g.Main.FilePath), StringComparer.Ordinal)
            .ToList();
        var byId = new Dictionary<ProjectId, string>();
        foreach (var g in groups)
            foreach (var p in g.Projects)
                byId[p.Id] = BaseName(g.Main.Name);

        // Pass 1: declared source types of each project.
        var declared = new List<(string Project, List<INamedTypeSymbol> Types)>();
        foreach (var g in groups)
        {
            ct.ThrowIfCancellationRequested();
            var compilation = await g.Main.GetCompilationAsync(ct);
            var types = compilation is null ? [] : AllTypes(compilation.Assembly.GlobalNamespace)
                .Where(t => !t.IsImplicitlyDeclared && t.Locations.Any(l => l.IsInSource && !IsGenerated(l.SourceTree?.FilePath)))
                .ToList();
            declared.Add((byId[g.Main.Id], types));
        }

        // How many source types (anywhere in the solution) derive from / implement each type.
        var derived = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, types) in declared)
            foreach (var t in types)
                foreach (var b in (t.BaseType is { } bt ? [bt] : Array.Empty<INamedTypeSymbol>()).Concat(t.Interfaces))
                {
                    var key = b.OriginalDefinition.ToDisplayString(TypeFormat);
                    derived[key] = derived.GetValueOrDefault(key) + 1;
                }

        var result = new List<OverviewProject>();
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var p = g.Main;
            var name = BaseName(p.Name);
            var refs = g.Projects.SelectMany(x => x.ProjectReferences).Select(r => byId.GetValueOrDefault(r.ProjectId))
                .OfType<string>().Where(r => r != name).Distinct().OrderBy(r => r, StringComparer.Ordinal).ToList();
            var isTest = IsTestProject(p, name);

            var types = declared[i].Types;
            var namespaces = types
                .GroupBy(t => t.ContainingNamespace.IsGlobalNamespace ? "(global)" : t.ContainingNamespace.ToDisplayString())
                .Select(n => new OverviewNamespace(n.Key, n.Count()))
                .OrderByDescending(n => n.TypeCount).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();

            var publicTypes = types.Where(IsPublicApi).ToList();
            var scored = publicTypes.Select(t =>
            {
                var key = t.OriginalDefinition.ToDisplayString(TypeFormat);
                var members = ApiMembers(t).ToList();
                var matched = terms.Where(term => t.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
                var d = derived.GetValueOrDefault(key);
                // Importance without binding bodies: size of the public surface plus how many types build on it.
                var score = Math.Min(members.Count, 50) + 3 * d + (t.ContainingType is null ? 5 : 0);
                return (Type: t, Key: key, Members: members, Matched: matched, Derived: d, Score: score);
            })
                .OrderByDescending(x => x.Matched.Count > 0).ThenByDescending(x => x.Score).ThenBy(x => x.Key, StringComparer.Ordinal)
                .ToList();
            var kept = scored.Where((x, idx) => idx < maxTypes || x.Matched.Count > 0).ToList();

            result.Add(new OverviewProject(
                name,
                Rel(p.FilePath),
                TargetFrameworks(g.Projects),
                isTest,
                refs,
                [],                    // filled below (needs every project's isTest)
                p.DocumentIds.Count,
                namespaces,
                publicTypes.Count,
                kept.Select(x => new OverviewType(
                    x.Type.ToDisplayString(ShortTypeFormat),
                    Kind(x.Type),
                    Rel(x.Type.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath),
                    BaseList(x.Type),
                    x.Members.Take(maxMembers).Select(Signature).ToList(),
                    x.Members.Count,
                    x.Derived,
                    x.Matched)).ToList()));
        }

        // Test project → the non-test projects it references (directly).
        var testFlags = result.ToDictionary(r => r.Name, r => r.IsTestProject);
        result = result.Select(r => r.IsTestProject
            ? r with { TestedProjects = r.ProjectReferences.Where(x => testFlags.TryGetValue(x, out var t) && !t).ToList() }
            : r).ToList();

        if (result.Any(r => r.PublicTypeCount > maxTypes))
            notes.Add($"Projects with more than {maxTypes} public types list the top {maxTypes} by score (plus any matching a priority term).");
        return new OverviewResult(solution.FilePath, repoRoot, result, notes);
    }

    private static string BaseName(string projectName) =>
        TfmSuffix.Match(projectName) is { Success: true } m ? m.Groups["name"].Value : projectName;

    private static IReadOnlyList<string> TargetFrameworks(IEnumerable<Project> projects)
    {
        var tfms = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
        {
            if (TfmSuffix.Match(p.Name) is { Success: true } m)
                tfms.Add(m.Groups["tfm"].Value);
            else if ((p.CompilationOutputInfo.AssemblyPath ?? p.OutputFilePath) is { } output &&
                     Path.GetFileName(Path.GetDirectoryName(output)) is { } dir && TfmLike.IsMatch(dir))
                tfms.Add(dir);
        }
        return tfms.ToList();
    }

    private static bool IsTestProject(Project p, string name) =>
        p.MetadataReferences.OfType<PortableExecutableReference>()
            .Any(r => r.FilePath is { } f && TestAssemblies.Contains(Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase))
        || TestName.IsMatch(name);

    private static bool IsGenerated(string? path) =>
        path is null || path.Contains("/obj/", StringComparison.Ordinal) || path.Contains("\\obj\\", StringComparison.Ordinal)
        || path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers())
            foreach (var x in WithNested(t))
                yield return x;
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var t in AllTypes(child))
                yield return t;
    }

    private static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol t)
    {
        yield return t;
        foreach (var n in t.GetTypeMembers())
            foreach (var x in WithNested(n))
                yield return x;
    }

    /// <summary>Public, and every containing type public too.</summary>
    private static bool IsPublicApi(INamedTypeSymbol t)
    {
        for (ISymbol? s = t; s is INamedTypeSymbol nt; s = nt.ContainingType)
            if (nt.DeclaredAccessibility != Accessibility.Public)
                return false;
        return true;
    }

    private static IEnumerable<ISymbol> ApiMembers(INamedTypeSymbol t)
    {
        if (t.TypeKind == TypeKind.Enum)
            return t.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue);
        return t.GetMembers().Where(m =>
            !m.IsImplicitlyDeclared &&
            m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal &&
            m is not INamedTypeSymbol &&
            m is not IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd
                or MethodKind.EventRemove or MethodKind.StaticConstructor or MethodKind.Destructor });
    }

    private static string Signature(ISymbol m) => m switch
    {
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } f => f.Name,
        _ => (m.DeclaredAccessibility == Accessibility.Public ? "" : "protected ") + m.ToDisplayString(MemberFormat),
    };

    private static string Kind(INamedTypeSymbol t) => t switch
    {
        { IsRecord: true, TypeKind: TypeKind.Struct } => "record struct",
        { IsRecord: true } => "record",
        { TypeKind: TypeKind.Class, IsStatic: true } => "static class",
        { TypeKind: TypeKind.Class, IsAbstract: true } => "abstract class",
        _ => t.TypeKind.ToString().ToLowerInvariant(),
    };

    private static IReadOnlyList<string> BaseList(INamedTypeSymbol t)
    {
        var list = new List<string>();
        if (t.TypeKind == TypeKind.Class && t.BaseType is { SpecialType: not SpecialType.System_Object } b)
            list.Add(b.ToDisplayString(ShortTypeFormat));
        list.AddRange(t.Interfaces.Select(i => i.ToDisplayString(ShortTypeFormat)));
        return list;
    }
}
