using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>Closer look at a single method: body facts, interface contracts and callers.</summary>
public static class MethodAnalyzer
{
    private const int MaxSourceChars = 20_000;
    private const int MaxListItems = 100;

    public static async Task<MethodDetail> AnalyzeAsync(
        SyntaxNode node, SemanticModel? model, Solution? solution,
        bool includeSource, bool includeCallers, int maxCallers, CancellationToken ct)
    {
        var summary = CodeAnalyzer.SummarizeMethod(node, model, ct);
        var symbol = model?.GetDeclaredSymbol(node, ct) as IMethodSymbol;
        var body = CodeAnalyzer.DescendantsExcludingLocalFunctions(node).ToList();

        var locals = body
            .Where(n => n is VariableDeclaratorSyntax or SingleVariableDesignationSyntax or ForEachStatementSyntax)
            .Select(n => DescribeLocal(n, model, ct))
            .OfType<string>()
            .Distinct()
            .Take(MaxListItems)
            .ToList();

        var referenced = new List<ReferencedMember>();
        if (model is not null)
        {
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var id in body.OfType<IdentifierNameSyntax>())
            {
                var s = model.GetSymbolInfo(id, ct).Symbol;
                if (s is IFieldSymbol or IPropertySymbol or IEventSymbol && seen.Add(s))
                    referenced.Add(new ReferencedMember(s.ToDisplayString(CodeAnalyzer.MemberFormat), s.Kind.ToString()));
                if (referenced.Count >= MaxListItems)
                    break;
            }
        }

        var thrown = new List<string>();
        foreach (var n in body)
        {
            ExpressionSyntax? expr;
            if (n is ThrowStatementSyntax ts) expr = ts.Expression;
            else if (n is ThrowExpressionSyntax te) expr = te.Expression;
            else continue;

            var type = expr is null
                ? "(rethrow)"
                : model?.GetTypeInfo(expr, ct).Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                  ?? (expr as ObjectCreationExpressionSyntax)?.Type.ToString()
                  ?? expr.ToString();
            if (!thrown.Contains(type))
                thrown.Add(type);
        }

        var implements = new List<string>();
        if (symbol is not null)
        {
            implements.AddRange(symbol.ExplicitInterfaceImplementations.Select(i => i.ToDisplayString(CodeAnalyzer.MemberFormat)));
            if (symbol.ContainingType is { } containing)
            {
                foreach (var iface in containing.AllInterfaces)
                foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
                {
                    if (SymbolEqualityComparer.Default.Equals(containing.FindImplementationForInterfaceMember(member), symbol))
                        implements.Add(member.ToDisplayString(CodeAnalyzer.MemberFormat));
                }
            }
        }

        List<SymbolLocation>? callers = null;
        var callersTruncated = false;
        if (includeCallers && solution is not null && symbol is not null)
        {
            callers = [];
            foreach (var caller in await SymbolFinder.FindCallersAsync(symbol, solution, ct))
            {
                foreach (var loc in caller.Locations.Where(l => l.IsInSource))
                {
                    if (callers.Count >= maxCallers)
                    {
                        callersTruncated = true;
                        break;
                    }
                    callers.Add(new SymbolLocation(
                        caller.CallingSymbol.ToDisplayString(CodeAnalyzer.MemberFormat),
                        loc.GetLineSpan().Path,
                        CodeAnalyzer.LineOf(loc)));
                }
                if (callersTruncated)
                    break;
            }
        }

        string? source = null;
        if (includeSource)
        {
            source = node.ToString();
            if (source.Length > MaxSourceChars)
                source = source[..MaxSourceChars] + "\n// … truncated";
        }

        return new MethodDetail(
            summary,
            source,
            locals,
            referenced,
            thrown,
            body.Count(n => n is AwaitExpressionSyntax),
            body.Count(n => n is ReturnStatementSyntax),
            implements.Distinct().ToList(),
            symbol?.OverriddenMethod?.ToDisplayString(CodeAnalyzer.MemberFormat),
            callers,
            callersTruncated,
            CodeAnalyzer.CollectDiagnostics(node.SyntaxTree, model, node.Span, ct));
    }

    private static string? DescribeLocal(SyntaxNode node, SemanticModel? model, CancellationToken ct)
    {
        if (model?.GetDeclaredSymbol(node, ct) is ILocalSymbol local)
            return $"{local.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {local.Name}";
        return node switch
        {
            VariableDeclaratorSyntax v => v.Identifier.Text,
            SingleVariableDesignationSyntax s => s.Identifier.Text,
            ForEachStatementSyntax f => f.Identifier.Text,
            _ => null,
        };
    }
}
