using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>File-level analysis shared by /file, /code and /deep, plus syntax helpers.</summary>
public static class CodeAnalyzer
{
    private const int MaxCallsPerMethod = 100;
    private const int MaxDiagnostics = 100;
    private const int MaxUnresolvedCallText = 120;

    /// <summary>"Type.Member(paramTypes)" — compact but unambiguous.</summary>
    public static readonly SymbolDisplayFormat MemberFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public static async Task<FileAnalysisResult> AnalyzeDocumentAsync(
        Document document, string analysisMode, bool includeDiagnostics, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct)
            ?? throw new InvalidOperationException($"No syntax tree for {document.FilePath}");
        var model = await document.GetSemanticModelAsync(ct);
        return Analyze(root, model, document.FilePath, document.Project.Name, analysisMode, includeDiagnostics, ct);
    }

    public static FileAnalysisResult Analyze(
        SyntaxNode root, SemanticModel? model, string? filePath, string? projectName,
        string analysisMode, bool includeDiagnostics, CancellationToken ct)
    {
        var notes = new List<string>();
        if (model is null)
            notes.Add("Syntax-only: calls are textual, not resolved symbols; baseType is unknown and 'interfaces' lists the whole base list.");

        var usings = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<UsingDirectiveSyntax>()
            .Select(u => u.ToString())
            .ToList();

        var types = new List<TypeSummary>();
        var patterns = new List<DetectedPattern>();
        foreach (var decl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var symbol = model?.GetDeclaredSymbol(decl, ct);
            types.Add(SummarizeType(decl, symbol));
            patterns.AddRange(PatternDetector.Detect(decl, symbol));
        }

        var methods = MethodLikeNodes(root).Select(n => SummarizeMethod(n, model, ct)).ToList();
        var diagnostics = includeDiagnostics ? CollectDiagnostics(root.SyntaxTree, model, null, ct) : null;

        var mostComplex = methods.MaxBy(m => m.CyclomaticComplexity);
        var metrics = new FileMetrics(
            root.SyntaxTree.GetText(ct).Lines.Count,
            types.Count,
            methods.Count,
            methods.Count == 0 ? 0 : Math.Round(methods.Average(m => m.CyclomaticComplexity), 2),
            mostComplex?.CyclomaticComplexity ?? 0,
            mostComplex?.Signature);

        return new FileAnalysisResult(filePath, projectName, analysisMode, metrics, usings, types, methods, patterns, diagnostics, notes);
    }

    // ---- methods ---------------------------------------------------------------------------

    /// <summary>Methods, constructors, operators, local functions and bodied accessors.</summary>
    public static IEnumerable<SyntaxNode> MethodLikeNodes(SyntaxNode root) =>
        root.DescendantNodes().Where(n =>
            n is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax ||
            n is AccessorDeclarationSyntax a && (a.Body is not null || a.ExpressionBody is not null));

    public static (string Name, string Kind) DescribeMethodNode(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax m => (m.Identifier.Text, "method"),
        ConstructorDeclarationSyntax c => (c.Identifier.Text, c.Modifiers.Any(SyntaxKind.StaticKeyword) ? "staticConstructor" : "constructor"),
        DestructorDeclarationSyntax d => ("~" + d.Identifier.Text, "destructor"),
        OperatorDeclarationSyntax o => ("operator " + o.OperatorToken.Text, "operator"),
        ConversionOperatorDeclarationSyntax c => ($"{c.ImplicitOrExplicitKeyword.Text} operator {c.Type}", "conversionOperator"),
        LocalFunctionStatementSyntax l => (l.Identifier.Text, "localFunction"),
        AccessorDeclarationSyntax a => ($"{AccessorOwnerName(a)}.{a.Keyword.Text}", "accessor"),
        _ => (node.Kind().ToString(), "unknown"),
    };

    /// <summary>Accepts "Name", "Type.Name" or "Outer.Inner.Name".</summary>
    public static bool NameMatches(SyntaxNode node, string requested)
    {
        var (name, _) = DescribeMethodNode(node);
        if (name == requested)
            return true;
        var type = ContainingTypeName(node);
        if (type is null)
            return false;
        return $"{type}.{name}" == requested || $"{type.Split('.')[^1]}.{name}" == requested;
    }

    public static string? ContainingTypeName(SyntaxNode node)
    {
        var names = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().Select(t => t.Identifier.Text).Reverse().ToList();
        return names.Count == 0 ? null : string.Join(".", names);
    }

    public static MethodSummary SummarizeMethod(SyntaxNode node, SemanticModel? model, CancellationToken ct)
    {
        var symbol = model?.GetDeclaredSymbol(node, ct) as IMethodSymbol;
        var (name, kind) = DescribeMethodNode(node);
        var containingType = ContainingTypeName(node);
        var span = node.SyntaxTree.GetLineSpan(node.Span);
        var modifiers = ModifiersOf(node).Select(m => m.Text).ToList();

        var parameters = symbol is not null
            ? symbol.Parameters.Select(p => $"{p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {p.Name}").ToList()
            : ParameterListOf(node)?.Parameters.Select(p => p.ToString()).ToList() ?? [];

        var returnType = symbol is { MethodKind: not (MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor) }
            ? symbol.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
            : ReturnTypeSyntaxOf(node);

        var signature = symbol?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
            ?? $"{containingType}.{name}({string.Join(", ", parameters)})";

        return new MethodSummary(
            name, kind, containingType, signature, returnType, modifiers, parameters,
            span.StartLinePosition.Line + 1,
            span.EndLinePosition.Line + 1,
            ComplexityCalculator.Calculate(node),
            modifiers.Contains("async"),
            CollectCalls(node, model, ct));
    }

    public static IEnumerable<SyntaxNode> DescendantsExcludingLocalFunctions(SyntaxNode node) =>
        node.DescendantNodes(n => n == node || n is not LocalFunctionStatementSyntax);

    /// <summary>Resolved callee symbols when a semantic model exists, otherwise the call text.</summary>
    public static List<string> CollectCalls(SyntaxNode node, SemanticModel? model, CancellationToken ct)
    {
        var calls = new List<string>();
        var seen = new HashSet<string>();
        foreach (var n in DescendantsExcludingLocalFunctions(node))
        {
            string? call = n switch
            {
                InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } => null,
                InvocationExpressionSyntax inv => Describe(inv, inv.Expression.ToString()),
                ObjectCreationExpressionSyntax obj => Describe(obj, $"new {obj.Type}"),
                ImplicitObjectCreationExpressionSyntax imp => Describe(imp, "new()"),
                _ => null,
            };
            if (call is not null && seen.Add(call))
            {
                calls.Add(call);
                if (calls.Count >= MaxCallsPerMethod)
                    break;
            }
        }
        return calls;

        string Describe(SyntaxNode expr, string fallback)
        {
            if (fallback.Length > MaxUnresolvedCallText)
                fallback = fallback[..MaxUnresolvedCallText] + "…";
            if (model is null)
                return fallback;
            var info = model.GetSymbolInfo(expr, ct);
            var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            return symbol is null ? $"{fallback} (unresolved)" : Display(symbol);
        }
    }

    /// <summary>
    /// Display a symbol by its declaration. Extension methods are shown un-reduced
    /// ("StringExtensions.Shout(string)", not the call-site form "string.Shout()") so the
    /// agent can see which type actually defines them.
    /// </summary>
    public static string Display(ISymbol symbol) =>
        (symbol is IMethodSymbol { ReducedFrom: { } declared } ? declared : symbol).ToDisplayString(MemberFormat);

    // ---- diagnostics -----------------------------------------------------------------------

    public static List<DiagnosticInfo> CollectDiagnostics(SyntaxTree tree, SemanticModel? model, TextSpan? span, CancellationToken ct)
    {
        IEnumerable<Diagnostic> diagnostics = model is not null
            ? model.GetDiagnostics(span, ct)
            : tree.GetDiagnostics(ct).Where(d => span is null || span.Value.IntersectsWith(d.Location.SourceSpan));

        return diagnostics
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            .OrderByDescending(d => d.Severity)
            .ThenBy(d => d.Location.SourceSpan.Start)
            .Take(MaxDiagnostics)
            .Select(ToInfo)
            .ToList();
    }

    public static DiagnosticInfo ToInfo(Diagnostic d)
    {
        var pos = d.Location.GetLineSpan().StartLinePosition;
        return new DiagnosticInfo(d.Id, d.Severity.ToString(), d.GetMessage(), pos.Line + 1, pos.Character + 1);
    }

    public static int LineOf(Location location) => location.GetLineSpan().StartLinePosition.Line + 1;

    public static int LineOf(SyntaxNode node) => node.SyntaxTree.GetLineSpan(node.Span).StartLinePosition.Line + 1;

    // ---- private helpers -------------------------------------------------------------------

    private static TypeSummary SummarizeType(BaseTypeDeclarationSyntax decl, INamedTypeSymbol? symbol)
    {
        var span = decl.SyntaxTree.GetLineSpan(decl.Span);
        var kind = decl switch
        {
            RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
            ClassDeclarationSyntax => "class",
            StructDeclarationSyntax => "struct",
            InterfaceDeclarationSyntax => "interface",
            EnumDeclarationSyntax => "enum",
            _ => decl.Kind().ToString(),
        };

        string? baseType = null;
        List<string> interfaces;
        if (symbol is not null)
        {
            if (symbol.BaseType is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) } bt)
                baseType = bt.ToDisplayString();
            interfaces = symbol.Interfaces.Select(i => i.ToDisplayString()).ToList();
        }
        else
        {
            interfaces = decl.BaseList?.Types.Select(t => t.Type.ToString()).ToList() ?? [];
        }

        var memberCount = decl switch
        {
            TypeDeclarationSyntax t => t.Members.Count,
            EnumDeclarationSyntax e => e.Members.Count,
            _ => 0,
        };
        var name = decl is TypeDeclarationSyntax { TypeParameterList: { } tp }
            ? decl.Identifier.Text + tp
            : decl.Identifier.Text;
        var fullName = symbol?.ToDisplayString()
            ?? string.Join(".", decl.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Select(t => t.Identifier.Text).Reverse());

        return new TypeSummary(
            name, fullName, kind,
            decl.Modifiers.Select(m => m.Text).ToList(),
            span.StartLinePosition.Line + 1,
            span.EndLinePosition.Line + 1,
            baseType,
            interfaces,
            decl.AttributeLists.SelectMany(a => a.Attributes).Select(a => a.Name.ToString()).ToList(),
            memberCount);
    }

    private static string AccessorOwnerName(AccessorDeclarationSyntax accessor) => accessor.Parent?.Parent switch
    {
        PropertyDeclarationSyntax p => p.Identifier.Text,
        IndexerDeclarationSyntax => "this[]",
        EventDeclarationSyntax e => e.Identifier.Text,
        _ => "?",
    };

    private static SyntaxTokenList ModifiersOf(SyntaxNode node) => node switch
    {
        BaseMethodDeclarationSyntax m => m.Modifiers,
        LocalFunctionStatementSyntax l => l.Modifiers,
        AccessorDeclarationSyntax a => a.Modifiers,
        _ => default,
    };

    private static ParameterListSyntax? ParameterListOf(SyntaxNode node) => node switch
    {
        BaseMethodDeclarationSyntax m => m.ParameterList,
        LocalFunctionStatementSyntax l => l.ParameterList,
        _ => null,
    };

    private static string? ReturnTypeSyntaxOf(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax m => m.ReturnType.ToString(),
        LocalFunctionStatementSyntax l => l.ReturnType.ToString(),
        OperatorDeclarationSyntax o => o.ReturnType.ToString(),
        ConversionOperatorDeclarationSyntax c => c.Type.ToString(),
        _ => null,
    };
}
