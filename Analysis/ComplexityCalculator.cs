using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>
/// McCabe cyclomatic complexity: 1 + one per decision point. Lambdas count toward their
/// enclosing method; local functions are reported (and counted) separately.
/// </summary>
public static class ComplexityCalculator
{
    public static int Calculate(SyntaxNode member)
    {
        var complexity = 1;
        foreach (var node in CodeAnalyzer.DescendantsExcludingLocalFunctions(member))
        {
            complexity += node switch
            {
                IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax
                    or CommonForEachStatementSyntax or CatchClauseSyntax or ConditionalExpressionSyntax
                    or CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax => 1,
                SwitchExpressionArmSyntax arm => arm.Pattern is DiscardPatternSyntax ? 0 : 1,
                BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalAndExpression)
                    || b.IsKind(SyntaxKind.LogicalOrExpression)
                    || b.IsKind(SyntaxKind.CoalesceExpression) => 1,
                AssignmentExpressionSyntax a when a.IsKind(SyntaxKind.CoalesceAssignmentExpression) => 1,
                BinaryPatternSyntax => 1,
                _ => 0,
            };
        }
        return complexity;
    }
}
