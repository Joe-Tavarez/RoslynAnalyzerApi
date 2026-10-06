using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Analysis;

/// <summary>
/// Heuristic, type-level detection of common business/architectural patterns. Every match
/// carries the evidence that triggered it so the agent can judge how much to trust it.
/// With a semantic model, base types and interfaces are resolved through the full hierarchy;
/// without one, only the declared base list is visible.
/// </summary>
public static class PatternDetector
{
    public static IReadOnlyList<DetectedPattern> Detect(BaseTypeDeclarationSyntax decl, INamedTypeSymbol? symbol)
    {
        var name = decl.Identifier.Text;
        var (baseNames, interfaceNames) = Hierarchy(decl, symbol);
        var attributes = decl.AttributeLists.SelectMany(l => l.Attributes)
            .Select(a => StripAttributeSuffix(SimpleName(a.Name)))
            .ToHashSet();
        var members = decl is TypeDeclarationSyntax t ? t.Members : default;
        var results = new List<DetectedPattern>();

        void Check(string pattern, params string?[] evidence)
        {
            if (evidence.FirstOrDefault(e => e is not null) is { } why)
                results.Add(new DetectedPattern(pattern, name, why));
        }
        string? Suffix(params string[] suffixes) =>
            suffixes.FirstOrDefault(s => name.Length > s.Length && name.EndsWith(s, StringComparison.Ordinal)) is { } s
                ? $"name ends with '{s}'" : null;
        string? Inherits(params string[] types) =>
            types.FirstOrDefault(baseNames.Contains) is { } b ? $"inherits {b}" : null;
        string? Implements(params string[] types) =>
            types.FirstOrDefault(interfaceNames.Contains) is { } i ? $"implements {i}" : null;
        string? ImplementsLike(string suffix) =>
            interfaceNames.FirstOrDefault(i => i.Length > suffix.Length + 1 && i.StartsWith('I') && i.EndsWith(suffix, StringComparison.Ordinal))
                is { } i ? $"implements {i}" : null;
        string? Attribute(params string[] attrs) =>
            attrs.FirstOrDefault(attributes.Contains) is { } a ? $"[{a}] attribute" : null;

        Check("Controller (ASP.NET)", Attribute("ApiController"), Inherits("ControllerBase", "Controller"), Suffix("Controller"));
        Check("SignalR hub", Inherits("Hub"));
        Check("Repository", ImplementsLike("Repository"), Suffix("Repository"));
        Check("Data context (EF Core)", Inherits("DbContext", "IdentityDbContext"), Suffix("DbContext"));
        Check("Unit of Work", Implements("IUnitOfWork"), Suffix("UnitOfWork"));
        Check("Hosted/background service", Inherits("BackgroundService"), Implements("IHostedService"));
        if (!results.Any(r => r.Pattern == "Hosted/background service"))
            Check("Service", ImplementsLike("Service"), Suffix("Service"));
        Check("Request/command handler (CQRS/Mediator)",
            Implements("IRequestHandler", "INotificationHandler", "ICommandHandler", "IQueryHandler", "IEventHandler", "IConsumer"),
            Suffix("Handler"));
        Check("Command/query message", Implements("IRequest", "ICommand", "IQuery"), Suffix("Command", "Query"));
        Check("Domain/integration event", Implements("INotification", "IDomainEvent", "IIntegrationEvent"), Inherits("EventArgs"), Suffix("Event", "EventArgs"));
        Check("Validator", Inherits("AbstractValidator"), Implements("IValidator", "IValidatableObject"), Suffix("Validator"));
        Check("Factory", ImplementsLike("Factory"), Suffix("Factory"));
        Check("Builder", Suffix("Builder"));
        Check("Middleware", Implements("IMiddleware"), Suffix("Middleware"), HasMiddlewareInvoke(members));
        Check("Options/configuration", Suffix("Options", "Settings", "Configuration", "Config"));
        Check("Domain entity/aggregate", Inherits("Entity", "BaseEntity", "AggregateRoot"), Implements("IEntity", "IAggregateRoot"));
        Check("Value object", Inherits("ValueObject"));
        Check("Specification", Inherits("Specification"), Suffix("Specification"));
        Check("Mapping profile", Inherits("Profile"), Suffix("Mapper", "MappingProfile"));
        Check("DTO / API model", Suffix("Dto", "DTO", "Request", "Response", "ViewModel"), PropertyOnlyRecord(decl));
        Check("Custom exception", baseNames.FirstOrDefault(b => b.EndsWith("Exception", StringComparison.Ordinal)) is { } e ? $"inherits {e}" : null, Suffix("Exception"));
        Check("Extension methods", HasExtensionMethods(decl, members));
        Check("Singleton", Singleton(members));
        Check("Constructor injection", ConstructorInjection(members, symbol));
        Check("Test class", Attribute("TestClass", "TestFixture"), HasTestMethods(members));

        return results;
    }

    private static (HashSet<string> Bases, HashSet<string> Interfaces) Hierarchy(BaseTypeDeclarationSyntax decl, INamedTypeSymbol? symbol)
    {
        if (symbol is not null)
        {
            var bases = new HashSet<string>();
            for (var b = symbol.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
                bases.Add(b.Name);
            return (bases, symbol.AllInterfaces.Select(i => i.Name).ToHashSet());
        }

        // Syntax-only: can't tell base class from interface, so treat the base list as both.
        var declared = decl.BaseList?.Types.Select(t => SimpleName(t.Type)).ToHashSet() ?? [];
        return (declared, declared);
    }

    private static string SimpleName(TypeSyntax type) => type switch
    {
        GenericNameSyntax g => g.Identifier.Text,
        QualifiedNameSyntax q => SimpleName(q.Right),
        AliasQualifiedNameSyntax a => SimpleName(a.Name),
        IdentifierNameSyntax i => i.Identifier.Text,
        _ => type.ToString(),
    };

    private static string StripAttributeSuffix(string name) =>
        name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > 9 ? name[..^9] : name;

    private static string? HasMiddlewareInvoke(SyntaxList<MemberDeclarationSyntax> members) =>
        members.OfType<MethodDeclarationSyntax>().Any(m =>
            m.Identifier.Text is "Invoke" or "InvokeAsync" &&
            m.ParameterList.Parameters.Any(p => p.Type?.ToString() == "HttpContext"))
            ? "has Invoke/InvokeAsync(HttpContext)" : null;

    private static string? PropertyOnlyRecord(BaseTypeDeclarationSyntax decl) =>
        decl is RecordDeclarationSyntax r && !r.Members.OfType<MethodDeclarationSyntax>().Any()
            ? "record with no methods" : null;

    private static string? HasExtensionMethods(BaseTypeDeclarationSyntax decl, SyntaxList<MemberDeclarationSyntax> members) =>
        decl.Modifiers.Any(SyntaxKind.StaticKeyword) &&
        members.OfType<MethodDeclarationSyntax>().Any(m =>
            m.ParameterList.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true)
            ? "static class with extension methods" : null;

    private static string? Singleton(SyntaxList<MemberDeclarationSyntax> members)
    {
        var ctors = members.OfType<ConstructorDeclarationSyntax>().Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        var allPrivate = ctors.Count > 0 && ctors.All(c => c.Modifiers.Any(SyntaxKind.PrivateKeyword));
        var hasInstance = members.Any(m =>
            m.Modifiers.Any(SyntaxKind.StaticKeyword) &&
            (m is PropertyDeclarationSyntax { Identifier.Text: "Instance" or "Default" or "Current" } ||
             m is FieldDeclarationSyntax f && f.Declaration.Variables.Any(v => v.Identifier.Text is "Instance" or "Default" or "Current")));
        return allPrivate && hasInstance ? "private constructor + static Instance/Default/Current" : null;
    }

    private static string? ConstructorInjection(SyntaxList<MemberDeclarationSyntax> members, INamedTypeSymbol? symbol)
    {
        List<string> injected;
        if (symbol is not null)
        {
            injected = symbol.InstanceConstructors
                .SelectMany(c => c.Parameters)
                .Where(p => p.Type.TypeKind == TypeKind.Interface)
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .Distinct()
                .ToList();
        }
        else
        {
            injected = members.OfType<ConstructorDeclarationSyntax>()
                .SelectMany(c => c.ParameterList.Parameters)
                .Select(p => p.Type?.ToString() ?? "")
                .Where(t => t.Length > 1 && t[0] == 'I' && char.IsUpper(t[1]))
                .Distinct()
                .ToList();
        }
        if (injected.Count == 0)
            return null;
        var shown = string.Join(", ", injected.Take(6));
        return injected.Count > 6 ? $"injects {shown}, +{injected.Count - 6} more" : $"injects {shown}";
    }

    private static string? HasTestMethods(SyntaxList<MemberDeclarationSyntax> members) =>
        members.OfType<MethodDeclarationSyntax>()
            .SelectMany(m => m.AttributeLists.SelectMany(l => l.Attributes))
            .Select(a => StripAttributeSuffix(SimpleName(a.Name)))
            .FirstOrDefault(a => a is "Fact" or "Theory" or "Test" or "TestMethod" or "TestCase") is { } attr
            ? $"methods marked [{attr}]" : null;
}
