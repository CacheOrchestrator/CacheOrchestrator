using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Collections.Immutable;

namespace CacheOrchestrator.Analyzers;

/// <summary>
/// Flags duplicate HTTP methods across cache identity attributes applying to the same action.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DuplicateCacheIdentityHttpMethodAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "COIDENTITY001";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Duplicate cache identity HTTP method",
        messageFormat: "HTTP method '{0}' is bound more than once by cache identity attributes on '{1}'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description:
            "Each HTTP method may be bound at most once across CacheIdentity and ContentHashCacheIdentity " +
            "attributes that apply to the same action (method and containing type).");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            INamedTypeSymbol? identity = start.Compilation.GetTypeByMetadataName("CacheOrchestrator.Identity.CacheIdentityAttribute");
            INamedTypeSymbol? contentHash = start.Compilation.GetTypeByMetadataName("CacheOrchestrator.Identity.ContentHashCacheIdentityAttribute");
            if (identity is not null || contentHash is not null)
            {
                start.RegisterSymbolAction(symbol => AnalyzeMethod(symbol, identity, contentHash), SymbolKind.Method);
                start.RegisterSymbolAction(symbol => AnalyzeInheritedActions(symbol, identity, contentHash), SymbolKind.NamedType);
            }
        });
    }

    private static void AnalyzeInheritedActions(SymbolAnalysisContext context, INamedTypeSymbol? identity, INamedTypeSymbol? contentHash)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.BaseType is null || type.BaseType.SpecialType == SpecialType.System_Object)
            return;

        var local = new List<(string HttpMethod, AttributeData Attribute)>();
        foreach (var attribute in type.GetAttributes())
            AppendMethods(attribute, local, identity, contentHash);
        if (local.Count == 0)
            return;

        // Declared methods (including overrides) already have their own symbol action.
        // Walk from the nearest base out, keeping overloads but skipping hidden signatures.
        var visible = type.GetMembers().OfType<IMethodSymbol>().ToList();
        for (var parent = type.BaseType; parent is not null && parent.SpecialType != SpecialType.System_Object; parent = parent.BaseType)
        {
            foreach (var method in parent.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.MethodKind != MethodKind.Ordinary || method.DeclaredAccessibility != Accessibility.Public
                    || method.IsStatic || method.IsGenericMethod || visible.Any(other => Hides(other, method)))
                    continue;

                visible.Add(method);
                if (method.IsAbstract || IsNonAction(method))
                    continue;

                var inherited = CollectBindings(method, identity, contentHash, type.BaseType);
                var seen = new HashSet<string>(inherited.Select(binding => binding.HttpMethod), StringComparer.OrdinalIgnoreCase);
                foreach ((string verb, AttributeData attribute) in local)
                {
                    if (!seen.Add(verb) && attribute.ApplicationSyntaxReference is { } syntax)
                        context.ReportDiagnostic(Diagnostic.Create(Rule, syntax.GetSyntax(context.CancellationToken).GetLocation(),
                            verb.ToUpperInvariant(), type.Name + "." + method.Name));
                }
            }
        }
    }

    private static bool Hides(IMethodSymbol candidate, IMethodSymbol method)
    {
        if (candidate.Name != method.Name || candidate.Arity != method.Arity || candidate.Parameters.Length != method.Parameters.Length)
            return false;
        for (int i = 0; i < method.Parameters.Length; i++)
        {
            if (candidate.Parameters[i].RefKind != method.Parameters[i].RefKind
                || !SymbolEqualityComparer.Default.Equals(candidate.Parameters[i].Type, method.Parameters[i].Type))
                return false;
        }
        return true;
    }

    private static bool IsNonAction(IMethodSymbol method)
    {
        for (IMethodSymbol? current = method; current is not null; current = current.OverriddenMethod)
        {
            if (current.ContainingType.SpecialType == SpecialType.System_Object
                || current.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Microsoft.AspNetCore.Mvc.NonActionAttribute"))
                return true;
        }
        return false;
    }

    private static void AnalyzeMethod(SymbolAnalysisContext context, INamedTypeSymbol? identity, INamedTypeSymbol? contentHash)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (method.MethodKind != MethodKind.Ordinary)
            return;

        List<(string HttpMethod, AttributeData Attribute)> bindings = CollectBindings(method, identity, contentHash);
        if (bindings.Count == 0)
            return;

        string targetName = method.ContainingType is null
            ? method.Name
            : method.ContainingType.Name + "." + method.Name;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string httpMethod, AttributeData attribute) in bindings)
        {
            if (seen.Add(httpMethod))
                continue;

            Location? location = attribute.ApplicationSyntaxReference
                ?.GetSyntax(context.CancellationToken)
                .GetLocation();

            if (location is null)
            {
                if (method.Locations.Length == 0)
                    continue;
                location = method.Locations[0];
            }

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Rule,
                    location,
                    httpMethod.ToUpperInvariant(),
                    targetName));
        }
    }

    private static List<(string HttpMethod, AttributeData Attribute)> CollectBindings(IMethodSymbol method, INamedTypeSymbol? identity,
        INamedTypeSymbol? contentHash, INamedTypeSymbol? containingType = null)
    {
        var result = new List<(string, AttributeData)>();

        // Type attributes first (base → derived), then method attributes, so a conflicting
        // method-level binding is reported on the method attribute.
        var types = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? type = containingType ?? method.ContainingType;
             type is not null && type.SpecialType != SpecialType.System_Object;
             type = type.BaseType)
        {
            types.Add(type);
        }

        for (int i = types.Count - 1; i >= 0; i--)
        {
            foreach (AttributeData attribute in types[i].GetAttributes())
                AppendMethods(attribute, result, identity, contentHash);
        }

        var methods = new List<IMethodSymbol>();
        for (IMethodSymbol? current = method; current is not null; current = current.OverriddenMethod)
            methods.Add(current);

        for (int i = methods.Count - 1; i >= 0; i--)
        {
            foreach (AttributeData attribute in methods[i].GetAttributes())
                AppendMethods(attribute, result, identity, contentHash);
        }

        return result;
    }

    private static void AppendMethods(
        AttributeData attribute,
        List<(string HttpMethod, AttributeData Attribute)> result,
        INamedTypeSymbol? identity, INamedTypeSymbol? contentHash)
    {
        if (attribute.AttributeClass is null
            || (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, identity)
                && !SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, contentHash)))
            return;

        if (attribute.ConstructorArguments.Length == 0)
            return;

        TypedConstant methodsArg = attribute.ConstructorArguments[0];
        if (methodsArg.Kind != TypedConstantKind.Array || methodsArg.IsNull || methodsArg.Values.IsDefaultOrEmpty)
            return;

        foreach (TypedConstant element in methodsArg.Values)
        {
            if (element.Value is not string raw || string.IsNullOrWhiteSpace(raw))
                continue;

            result.Add((raw.Trim(), attribute));
        }
    }

}
