using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FunctionalMap.Analyzer;

/// <summary>Rutas que declara el servidor con las API mínimas de ASP.NET Core y lo que puede hacer cada una.</summary>
internal sealed class ServerExtractor(SourceSet source)
{
    private readonly CodeWalker walker = new(source, _ => false);
    private readonly Dictionary<ISymbol, List<(ExpressionSyntax Group, SyntaxTree Tree)>> callers = new(SymbolEqualityComparer.Default);

    public (List<SurfaceEndpoint> Endpoints, List<SurfaceJob> Jobs, List<SurfaceGap> Gaps) Run()
    {
        var (endpoints, jobs, gaps) = (new List<SurfaceEndpoint>(), new List<SurfaceJob>(), new List<SurfaceGap>());
        var maps = new List<(InvocationExpressionSyntax Call, string Verb)>();
        foreach (var tree in source.Trees)
        {
            if (!tree.ToString().Contains("Map", StringComparison.Ordinal) && !tree.ToString().Contains("BackgroundService", StringComparison.Ordinal)) continue;
            var model = source.Model(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol method)
                {
                    var space = (method.ReducedFrom ?? method).ContainingNamespace?.ToDisplayString();
                    if (space == "Microsoft.AspNetCore.Builder" && method.Name is "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch") maps.Add((call, method.Name[3..].ToUpperInvariant()));
                    else if (Group(method, call) is { } group && source.Declarations(method.ReducedFrom ?? method).Any())
                        (callers.TryGetValue((method.ReducedFrom ?? method).OriginalDefinition, out var list) ? list : callers[(method.ReducedFrom ?? method).OriginalDefinition] = []).Add((group, tree));
                }
                else if (node is ClassDeclarationSyntax type && model.GetDeclaredSymbol(type) is { IsAbstract: false } symbol && Bases(symbol).Any(b => b.Name == "BackgroundService"))
                {
                    var (file, line) = source.Place(type);
                    jobs.Add(new(symbol.Name, source.Summary(symbol), [.. walker.Follow(type.Members.OfType<MethodDeclarationSyntax>()).Writes.Order(StringComparer.Ordinal)], file, line));
                }
            }
        }
        foreach (var (call, verb) in maps)
        {
            var model = source.Model(call.SyntaxTree);
            var (file, line) = source.Place(call);
            if (call.ArgumentList.Arguments.Select(a => a.Expression).FirstOrDefault(e => model.GetTypeInfo(e).Type?.SpecialType == SpecialType.System_String) is not { } pattern || model.GetConstantValue(pattern) is not { HasValue: true, Value: string path } || Receiver(call) is not { } group) { gaps.Add(new("RutaDesconocida", call.Expression.ToString(), file, line)); continue; }
            var handler = call.ArgumentList.Arguments[^1].Expression;
            var facts = walker.Follow([handler]);
            var own = Chained(call, model).ToList();
            foreach (var (prefix, policies) in Prefixes(group, model, 0))
                endpoints.Add(new($"{verb} {CodeWalker.Normalize(prefix + "/" + path.TrimStart('/'))}", [.. policies.Concat(own).Distinct().Order(StringComparer.Ordinal)],
                    Describe(call, handler, model), [.. facts.Refusals.Order(StringComparer.Ordinal)], [.. facts.Writes.Order(StringComparer.Ordinal)], [], file, line));
        }
        return ([.. endpoints.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(e => e.Id, StringComparer.Ordinal)], [.. jobs.OrderBy(j => j.Name, StringComparer.Ordinal)], gaps);
    }

    /// <summary>Grupo de rutas que recibe un método propio, como extensión o como argumento.</summary>
    private static ExpressionSyntax? Group(IMethodSymbol method, InvocationExpressionSyntax call)
    {
        var whole = method.ReducedFrom ?? method;
        var index = whole.Parameters.ToList().FindIndex(p => p.Type.Name is "RouteGroupBuilder" or "IEndpointRouteBuilder" or "WebApplication");
        return index < 0 ? null : method.ReducedFrom is null ? call.ArgumentList.Arguments.ElementAtOrDefault(index)?.Expression : index == 0 ? Receiver(call) : call.ArgumentList.Arguments.ElementAtOrDefault(index - 1)?.Expression;
    }

    private string? Describe(InvocationExpressionSyntax call, ExpressionSyntax handler, SemanticModel model)
    {
        var comment = call.Ancestors().OfType<StatementSyntax>().FirstOrDefault() is { } statement ? SourceSet.Comment(statement) : null;
        // Lo que dice de sí misma la operación propia a la que llama la ruta.
        var symbols = handler is AnonymousFunctionExpressionSyntax ? handler.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(c => model.GetSymbolInfo(c).Symbol) : [model.GetSymbolInfo(handler).Symbol];
        var told = symbols.OfType<IMethodSymbol>().Where(m => m.ContainingType.TypeKind == TypeKind.Interface || handler is not AnonymousFunctionExpressionSyntax).Select(source.Summary).OfType<string>().Distinct();
        var all = string.Join(" ", told.Prepend(comment!).Where(t => t is not null));
        return all.Length == 0 ? null : all;
    }

    private static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type) { for (var t = type.BaseType; t is not null; t = t.BaseType) yield return t; }

    private static ExpressionSyntax? Receiver(InvocationExpressionSyntax call) => call.Expression is MemberAccessExpressionSyntax m ? m.Expression : call.ArgumentList.Arguments.FirstOrDefault()?.Expression;

    /// <summary>Autorizaciones encadenadas después de una llamada: <c>MapGet(…).RequireAuthorization("X")</c>.</summary>
    private IEnumerable<string> Chained(ExpressionSyntax expression, SemanticModel model)
    {
        for (var node = expression; node.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } access && access.Expression == node; node = next)
            foreach (var policy in Policy(next, access.Name.Identifier.ValueText, model)) yield return policy;
    }

    private IEnumerable<string> Policy(InvocationExpressionSyntax call, string name, SemanticModel model)
    {
        if (name == "AllowAnonymous") return ["anónimo"];
        if (name != "RequireAuthorization") return [];
        var said = call.ArgumentList.Arguments.Select(a => model.GetConstantValue(a.Expression) is { HasValue: true, Value: string s } ? s : a.Expression is AnonymousFunctionExpressionSyntax ? "sesión iniciada" : Built(a.Expression, model) ?? a.Expression.ToString()).ToList();
        return said.Count == 0 ? ["sesión iniciada"] : said;
    }

    /// <summary>Lo que exige una política construida en el código: <c>new AuthorizationPolicyBuilder().RequireClaim("permiso", "Leer").Build()</c>.</summary>
    private string? Built(ExpressionSyntax expression, SemanticModel model)
    {
        if (model.GetSymbolInfo(expression).Symbol is not { } symbol) return null;
        var value = source.Declarations(symbol).Select(d => d switch { VariableDeclaratorSyntax v => v.Initializer?.Value, PropertyDeclarationSyntax p => p.Initializer?.Value ?? p.ExpressionBody?.Expression, _ => null }).OfType<ExpressionSyntax>().FirstOrDefault();
        if (value is null) return null;
        var (its, said) = (source.Model(value.SyntaxTree), new List<string>());
        for (var call = value as InvocationExpressionSyntax; call is not null; call = (call.Expression as MemberAccessExpressionSyntax)?.Expression as InvocationExpressionSyntax)
            switch ((call.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText)
            {
                case "RequireRole": said.Insert(0, string.Join(" o ", call.ArgumentList.Arguments.Select(Word))); break;
                case "RequireClaim" when call.ArgumentList.Arguments.Count > 1: said.Insert(0, string.Join(" o ", call.ArgumentList.Arguments.Skip(1).Select(Word))); break;
                case "RequireAuthenticatedUser" or "Build" or "ToString": break;
                default: return null; // una condición propia no se puede resumir
            }
        return said.Count == 0 ? "sesión iniciada" : string.Join(", ", said);

        string Word(ArgumentSyntax a) => its.GetConstantValue(a.Expression) is { HasValue: true, Value: string s } ? s : a.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ToString", Expression: MemberAccessExpressionSyntax m } } ? m.Name.Identifier.ValueText : a.Expression.ToString();
    }

    private List<(string Prefix, List<string> Policies)> Prefixes(ExpressionSyntax expression, SemanticModel model, int depth)
    {
        if (depth > 12) return [];
        while (expression is ParenthesizedExpressionSyntax p) expression = p.Expression;
        if (expression is InvocationExpressionSyntax call && Receiver(call) is { } receiver)
        {
            var name = (call.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText ?? "";
            var segment = name == "MapGroup" && call.ArgumentList.Arguments.Select(a => model.GetConstantValue(a.Expression)).FirstOrDefault(c => c is { HasValue: true, Value: string }) is { HasValue: true, Value: string s } && s.Trim('/').Length > 0 ? "/" + s.Trim('/') : "";
            return [.. Prefixes(receiver, model, depth + 1).Select(p => (p.Prefix + segment, p.Policies.Concat(Policy(call, name, model)).ToList()))];
        }
        switch (model.GetSymbolInfo(expression).Symbol)
        {
            case ILocalSymbol local when source.Declarations(local).FirstOrDefault() is VariableDeclaratorSyntax { Initializer.Value: var value } declarator && value.ToString() != "builder.Build()":
            {
                var extra = Statements(declarator, local, model).ToList();
                return [.. Prefixes(value, model, depth + 1).Select(p => (p.Prefix, p.Policies.Concat(extra).ToList()))];
            }
            case IParameterSymbol { ContainingSymbol: IMethodSymbol method } parameter when callers.TryGetValue(method.OriginalDefinition, out var uses):
            {
                var extra = source.Declarations(method).SelectMany(d => Statements(d, parameter, model)).ToList();
                return [.. uses.SelectMany(u => Prefixes(u.Group, source.Model(u.Tree), depth + 1)).Select(p => (p.Prefix, p.Policies.Concat(extra).ToList()))];
            }
            default: return [("", [])];
        }
    }

    /// <summary>Autorizaciones añadidas al grupo en instrucciones aparte: <c>group.RequireAuthorization()</c>.</summary>
    private IEnumerable<string> Statements(SyntaxNode place, ISymbol group, SemanticModel model)
    {
        var scope = place as MethodDeclarationSyntax ?? (SyntaxNode?)place.Ancestors().FirstOrDefault(a => a is MethodDeclarationSyntax or CompilationUnitSyntax) ?? place;
        foreach (var statement in scope.DescendantNodes().OfType<ExpressionStatementSyntax>())
            for (var call = statement.Expression as InvocationExpressionSyntax; call is not null; call = (call.Expression as MemberAccessExpressionSyntax)?.Expression as InvocationExpressionSyntax)
                if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "RequireAuthorization" } access && Root(access.Expression) is { } root && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(root).Symbol, group))
                    foreach (var policy in Policy(call, "RequireAuthorization", model)) yield return policy;

        static ExpressionSyntax? Root(ExpressionSyntax e)
        {
            while (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m }) { if (m.Name.Identifier.ValueText.StartsWith("Map", StringComparison.Ordinal)) return null; e = m.Expression; }
            return e as IdentifierNameSyntax;
        }
    }
}
