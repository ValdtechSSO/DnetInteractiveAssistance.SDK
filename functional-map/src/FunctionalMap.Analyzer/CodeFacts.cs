using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace FunctionalMap.Analyzer;

/// <summary>Código propio de un proyecto y de los que referencia, con el modelo semántico de cada archivo.</summary>
internal sealed class SourceSet
{
    private readonly Dictionary<SyntaxTree, Compilation> trees = [];
    private readonly Dictionary<SyntaxTree, SemanticModel> models = [];
    private readonly Lazy<ILookup<INamedTypeSymbol, INamedTypeSymbol>> implementations;
    public string Root { get; }
    public IReadOnlyDictionary<string, string> Texts { get; }
    // Siempre en el mismo orden: el mismo código tiene que dar el mismo resultado.
    public IReadOnlyCollection<SyntaxTree> Trees => ordered ??= [.. trees.Keys.OrderBy(t => t.FilePath, StringComparer.Ordinal)];
    private IReadOnlyCollection<SyntaxTree>? ordered;

    public SourceSet(Compilation compilation, string root, IReadOnlyDictionary<string, string> texts)
    {
        (Root, Texts) = (root, texts);
        Add(compilation, []);
        implementations = new(() => Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Select(d => Model(t).GetDeclaredSymbol(d))).OfType<INamedTypeSymbol>()
            .Where(t => t is { TypeKind: TypeKind.Class, IsAbstract: false }).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .SelectMany(t => t.AllInterfaces.Concat(Bases(t)).Select(i => (Key: i.OriginalDefinition, Type: t))).ToLookup(p => p.Key, p => p.Type, (IEqualityComparer<INamedTypeSymbol>)SymbolEqualityComparer.Default));
    }

    private void Add(Compilation compilation, HashSet<Compilation> seen)
    {
        if (!seen.Add(compilation)) return;
        // El código generado no tiene ruta propia: es de esta aplicación si el resto de su proyecto lo es.
        var own = compilation.SyntaxTrees.Any(t => t.FilePath.StartsWith(Root + "/", StringComparison.Ordinal) && !t.FilePath.Contains("/obj/", StringComparison.Ordinal));
        foreach (var tree in compilation.SyntaxTrees)
            if (own && (tree.FilePath.EndsWith(".nwui.g.cs", StringComparison.Ordinal) || tree.FilePath.StartsWith(Root + "/", StringComparison.Ordinal) && !tree.FilePath.Contains("/obj/", StringComparison.Ordinal) && !tree.FilePath.Contains("/Migrations/", StringComparison.Ordinal))) trees.TryAdd(tree, compilation);
        foreach (var reference in compilation.References.OfType<CompilationReference>()) Add(reference.Compilation, seen);
    }

    private static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type) { for (var t = type.BaseType; t is not null; t = t.BaseType) yield return t; }

    public bool Contains(SyntaxTree tree) => trees.ContainsKey(tree);
    public SemanticModel Model(SyntaxTree tree) => models.TryGetValue(tree, out var known) ? known : models[tree] = trees[tree].GetSemanticModel(tree);

    public IEnumerable<SyntaxNode> Declarations(ISymbol symbol) => symbol.OriginalDefinition.DeclaringSyntaxReferences.Where(r => trees.ContainsKey(r.SyntaxTree)).Select(r => r.GetSyntax());

    /// <summary>Implementaciones propias a las que puede llegar una llamada. Con una inyección se conoce el contrato, no la clase.</summary>
    public IReadOnlyList<IMethodSymbol> Targets(IMethodSymbol method)
    {
        method = method.ReducedFrom ?? method;
        if (method.ContainingType is not { } owner) return [method];
        if (owner.TypeKind == TypeKind.Interface) return [.. implementations.Value[owner.OriginalDefinition].Select(t => t.FindImplementationForInterfaceMember(FindIn(t, method)) as IMethodSymbol).OfType<IMethodSymbol>().Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)];
        if (!method.IsAbstract && !method.IsVirtual && !method.IsOverride) return [method];
        return [.. implementations.Value[owner.OriginalDefinition].SelectMany(t => t.GetMembers(method.Name).OfType<IMethodSymbol>()).Where(m => m.IsOverride && m.Parameters.Length == method.Parameters.Length).Append(method).Where(m => !m.IsAbstract).Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)];

        static ISymbol FindIn(INamedTypeSymbol type, IMethodSymbol method) =>
            type.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, method.ContainingType.OriginalDefinition))?.GetMembers(method.Name).FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, method.OriginalDefinition)) ?? method;
    }

    public (string File, int Line) Place(SyntaxNode node)
    {
        var span = node.SyntaxTree.GetMappedLineSpan(node.Span);
        return (Path.GetRelativePath(Root, span.Path), span.StartLinePosition.Line + 1);
    }

    /// <summary>Comentario de documentación de un símbolo, o el que precede a una instrucción.</summary>
    public string? Summary(ISymbol symbol) => Declarations(symbol).Select(Comment).FirstOrDefault(c => c is not null);

    public static string? Comment(SyntaxNode node)
    {
        var lines = node.GetLeadingTrivia().ToFullString().Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("//", StringComparison.Ordinal)).Select(l => l.TrimStart('/').Trim());
        var text = Regex.Replace(Regex.Replace(string.Join(' ', lines), """<(?:see|paramref|typeparamref)\s+\w+="(?:[A-Z]:)?([^"]*)"\s*/>""", "$1"), "<[^>]+>", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim().Trim('-', ' ');
        return text.Length == 0 ? null : text;
    }
}

/// <summary>Lo que hace un método por sí mismo, sin lo que llama.</summary>
internal sealed class Facts
{
    public HashSet<string> Calls { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Opens { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Navigates { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Messages { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Refusals { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Writes { get; } = new(StringComparer.Ordinal);
    public HashSet<ISymbol> Callees { get; } = new(SymbolEqualityComparer.Default);
    /// <summary>Peticiones cuya dirección depende de un parámetro del método, marcado como <c>‹nombre›</c>.</summary>
    public HashSet<(string Verb, string Address)> Open { get; } = [];
    /// <summary>Llamados sin argumentos a la vista: pasados como valor o lanzados por un evento.</summary>
    public HashSet<ISymbol> Loose { get; } = new(SymbolEqualityComparer.Default);

    public void Add(Facts other)
    {
        Calls.UnionWith(other.Calls); Opens.UnionWith(other.Opens); Navigates.UnionWith(other.Navigates); Messages.UnionWith(other.Messages); Refusals.UnionWith(other.Refusals); Writes.UnionWith(other.Writes);
    }

    public SurfaceEffects Effects => new([.. Calls.Order(StringComparer.Ordinal)], [.. Opens], [.. Navigates.Order(StringComparer.Ordinal)], [.. Messages.Order(StringComparer.Ordinal)]);
}

/// <summary>Sigue el código propio desde un punto y reúne lo que puede provocar.</summary>
internal sealed partial class CodeWalker(SourceSet source, Func<INamedTypeSymbol, bool> isView)
{
    private readonly Dictionary<ISymbol, Facts> known = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, string?> verbs = new(SymbolEqualityComparer.Default);
    /// <summary>Lo que cada pantalla asigna a los eventos de los componentes propios que usa.</summary>
    public Dictionary<ISymbol, List<SyntaxNode>> Assigned { get; } = new(SymbolEqualityComparer.Default);
    public List<SurfaceGap> Gaps { get; } = [];
    private readonly HashSet<SyntaxNode> reported = [];
    public HashSet<string> Crossed { get; } = new(StringComparer.Ordinal);
    public HashSet<SyntaxNode> ReachedAddresses { get; } = [];

    public Facts Follow(IEnumerable<SyntaxNode> roots, bool throughEvents = true)
    {
        var total = new Facts();
        var pending = new Queue<ISymbol>();
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var loose = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var root in roots) Take(Direct(root), true);
        while (pending.TryDequeue(out var next)) Take(Of(next), loose.Contains(next));
        return total;

        void Take(Facts facts, bool unknown)
        {
            total.Add(facts);
            if (unknown) foreach (var (verb, address) in facts.Open) foreach (var known in Complete(Marker().Replace(address, "{}"))) total.Calls.Add($"{verb} {known}");
            loose.UnionWith(facts.Loose);
            foreach (var callee in facts.Callees)
                if ((throughEvents || callee is not IPropertySymbol { Type.TypeKind: TypeKind.Delegate }) && visited.Add(callee)) pending.Enqueue(callee);
        }
    }

    private Facts Of(ISymbol symbol)
    {
        if (known.TryGetValue(symbol, out var facts)) return facts;
        known[symbol] = facts = new Facts();
        if (Assigned.TryGetValue(symbol, out var given)) foreach (var value in given) Merge(facts, Direct(value));
        foreach (var node in source.Declarations(symbol))
            if (Bodies(node) is { } body) Merge(facts, Direct(body));
        return facts;

        static void Merge(Facts into, Facts from) { into.Add(from); into.Callees.UnionWith(from.Callees); into.Open.UnionWith(from.Open); into.Loose.UnionWith(from.Loose); }
    }

    private static bool IsComputed(SyntaxNode node) => node is PropertyDeclarationSyntax p && (p.ExpressionBody is not null || p.AccessorList?.Accessors.Any(a => a.Body is not null || a.ExpressionBody is not null) == true);

    private static SyntaxNode? Bodies(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody, LocalFunctionStatementSyntax f => (SyntaxNode?)f.Body ?? f.ExpressionBody,
        PropertyDeclarationSyntax p => p.ExpressionBody ?? p.Initializer?.Value ?? (SyntaxNode?)p.AccessorList, ConstructorDeclarationSyntax c => (SyntaxNode?)c.Body ?? c.ExpressionBody, AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
        VariableDeclaratorSyntax { Initializer.Value: var v } => v, _ => null,
    };

    /// <summary>Hechos escritos en un fragmento, incluidas sus lambdas.</summary>
    public Facts Direct(SyntaxNode root)
    {
        var facts = new Facts();
        if (!source.Contains(root.SyntaxTree)) return facts;
        var model = source.Model(root.SyntaxTree);
        foreach (var node in root.DescendantNodesAndSelf())
            switch (node)
            {
                case InvocationExpressionSyntax call when model.GetSymbolInfo(call).Symbol is IMethodSymbol method:
                    if (method.ContainingType?.ToDisplayString() == "NetWasm.UI.Routing.Router" && method.Name == "Navigate" && call.ArgumentList.Arguments.FirstOrDefault()?.Expression is { } to) facts.Navigates.Add(Address(to, model) ?? Markup.Readable(to.ToString(), source.Texts));
                    if (method.Name is "Problem" or "BadRequest" or "Conflict" or "ValidationProblem" or "UnprocessableEntity" or "NotFound" or "Forbid" && method.ContainingNamespace?.ToDisplayString().StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true) facts.Refusals.Add(Refusal(method.Name, call.ArgumentList, model));
                    Callee(method);
                    foreach (var target in source.Targets(method).Where(t => source.Declarations(t).Any()))
                        foreach (var (verb, address) in Of(target.OriginalDefinition).Open.ToList())
                        {
                            var read = new List<SyntaxNode>();
                            var complete = Marker().Replace(address, m => Given(target, m.Groups[1].Value, call.ArgumentList, model, read) ?? "{}");
                            if (Marker().IsMatch(complete)) facts.Open.Add((verb, complete)); else foreach (var full in Complete(complete))
                            {
                                facts.Calls.Add($"{verb} {full}");
                                if (complete.Contains('¦')) Crossed.Add($"{verb} {full}");
                            }
                            ReachedAddresses.UnionWith(read);
                        }
                    break;
                case ArgumentSyntax argument: Request(argument.Expression, argument.Parent!.Parent!); break;
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "RequestUri" } } uri: Request(uri.Right, uri); break;
                case BaseObjectCreationExpressionSyntax creation when model.GetTypeInfo(creation).Type is INamedTypeSymbol type:
                    if (isView(type)) facts.Opens.Add(type.Name);
                    // También la negativa que prepara un método aparte: "throw LastAdmin()" con "LastAdmin() => new(…)".
                    if (creation.Parent is ThrowStatementSyntax or ThrowExpressionSyntax || creation.Parent is ArrowExpressionClauseSyntax or ReturnStatementSyntax && IsException(type)) facts.Refusals.Add(Refusal(type.Name, creation.ArgumentList, model));
                    else if (model.GetSymbolInfo(creation).Symbol is IMethodSymbol { IsImplicitlyDeclared: false } constructor && !isView(type)) Callee(constructor);
                    break;
                // "Save = …" al crear un panel: se da el evento, no se lanza.
                case SimpleNameSyntax { Parent: AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } given } target when given.Left == target: break;
                case SimpleNameSyntax name when model.GetSymbolInfo(name).Symbol is { } symbol:
                    // Un método pasado como valor, una propiedad calculada o un evento del componente.
                    if (symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction } reference)
                    {
                        if ((name.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax ? name.Parent : name) is { Parent: InvocationExpressionSyntax invoked } called && invoked.Expression == called) break;
                        Callee(reference, true);
                    }
                    else if (symbol is IPropertySymbol property && (property.Type.TypeKind == TypeKind.Delegate || source.Declarations(property).Any(IsComputed))) { facts.Callees.Add(property.OriginalDefinition); facts.Loose.Add(property.OriginalDefinition); }
                    else if (symbol is IFieldSymbol { IsConst: false } field && source.Declarations(field).Any(d => d is VariableDeclaratorSyntax { Initializer.Value: not LiteralExpressionSyntax })) facts.Callees.Add(field.OriginalDefinition);
                    break;
                case ElementAccessExpressionSyntax { ArgumentList.Arguments: [{ Expression: var key }, ..] } when model.GetConstantValue(key) is { HasValue: true, Value: string id } && source.Texts.TryGetValue(id, out var text):
                    facts.Messages.Add(text);
                    break;
                case ExpressionSyntax expression when expression is LiteralExpressionSyntax or InterpolatedStringExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }:
                    if (expression.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }) break;
                    if (Raw(expression, model, null) is { } raw) foreach (Match write in Sql().Matches(raw)) facts.Writes.Add(write.Groups[1].Value);
                    break;
            }
        return facts;

        void Callee(IMethodSymbol method, bool loose = false)
        {
            foreach (var target in source.Targets(method)) if (source.Declarations(target).Any()) { facts.Callees.Add(target.OriginalDefinition); if (loose) facts.Loose.Add(target.OriginalDefinition); }
        }

        // La dirección cuenta donde se usa, no donde se escribe: ahí se conoce la operación.
        void Request(ExpressionSyntax expression, SyntaxNode use)
        {
            while (expression is ParenthesizedExpressionSyntax inner) expression = inner.Expression;
            if (expression is ConditionalExpressionSyntax choice) { Request(choice.WhenTrue, use); Request(choice.WhenFalse, use); return; }
            if (use is ExpressionSyntax outer and (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax) && Raw(outer, model, null) is not null) return;
            var read = new List<SyntaxNode>();
            if (Raw(expression, model, read) is not { } raw || !(raw.TrimStart('/', '⟦').StartsWith("api/", StringComparison.OrdinalIgnoreCase) || raw.StartsWith('‹'))) return;
            var method = use is InvocationExpressionSyntax call ? model.GetSymbolInfo(call).Symbol as IMethodSymbol : null;
            // Un método propio que recibe la dirección ya declara la petición que hace con ella.
            if (method is not null && source.Targets(method).Any(t => source.Declarations(t).Any() && Of(t.OriginalDefinition).Open.Count > 0)) { ReachedAddresses.UnionWith(read); return; }
            var sends = method?.ContainingNamespace?.ToDisplayString().StartsWith("System.Net.Http", StringComparison.Ordinal) == true || use is not InvocationExpressionSyntax;
            if (raw.StartsWith('‹') && !sends) return;
            var found = Verbs(expression, model);
            if (found.Count == 0)
            {
                if (!raw.StartsWith('‹') && reported.Add(expression)) { var (file, line) = source.Place(expression); Gaps.Add(new("VerboDesconocido", raw, file, line)); }
                return;
            }
            ReachedAddresses.UnionWith(read);
            foreach (var verb in found) if (Marker().IsMatch(raw)) facts.Open.Add((verb, raw)); else foreach (var full in Complete(raw))
                {
                    facts.Calls.Add($"{verb} {full}");
                    if (raw.Contains('¦')) Crossed.Add($"{verb} {full}");
                }
        }
    }

    private static bool IsException(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.BaseType) if (t is { Name: "Exception", ContainingNamespace.Name: "System" }) return true;
        return false;
    }

    private string Refusal(string kind, BaseArgumentListSyntax? arguments, SemanticModel model)
    {
        var said = (arguments?.DescendantNodes().OfType<ExpressionSyntax>() ?? []).Where(e => e is LiteralExpressionSyntax or InterpolatedStringExpressionSyntax or MemberAccessExpressionSyntax or IdentifierNameSyntax)
            .Select(e => model.GetConstantValue(e) is { HasValue: true, Value: string s } ? s : e is InterpolatedStringExpressionSyntax ? Raw(e, model, null) is { } r ? Marker().Replace(r, "{}") : null : null).Where(s => !string.IsNullOrWhiteSpace(s)).SelectMany(s => Expand(s!)).Select(s => source.Texts.GetValueOrDefault(s, s)).Distinct();
        var detail = string.Join(" · ", said);
        return detail.Length == 0 ? kind : $"{kind}: {detail}";
    }

    private string? Given(IMethodSymbol method, string name, ArgumentListSyntax arguments, SemanticModel model, List<SyntaxNode> read)
    {
        if (method.Parameters.FirstOrDefault(p => p.Name == name) is not { } parameter) return null;
        var argument = arguments.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == name) ?? arguments.Arguments.ElementAtOrDefault(parameter.Ordinal);
        return argument is { NameColon: null } || argument?.NameColon?.Name.Identifier.ValueText == name ? Raw(argument!.Expression, model, read) : parameter.HasExplicitDefaultValue ? parameter.ExplicitDefaultValue as string ?? "" : null;
    }

    /// <summary>
    /// Texto que forma una expresión, con <c>{}</c> donde el código pone un valor y <c>‹nombre›</c> donde pone un parámetro de texto. Entra en
    /// constantes, campos y métodos propios que solo componen un texto.
    /// </summary>
    private string? Raw(ExpressionSyntax expression, SemanticModel model, List<SyntaxNode>? read, int depth = 0)
    {
        if (depth > 6) return null;
        // La profundidad limita los saltos a otras declaraciones, no lo larga que sea una suma de textos.
        string? In(ExpressionSyntax e) => Raw(e, model, read, depth);
        switch (expression)
        {
            case LiteralExpressionSyntax: if (model.GetConstantValue(expression).Value is not string s) return null; read?.Add(expression); return s;
            case InterpolatedStringExpressionSyntax i: read?.Add(i); return string.Concat(i.Contents.Select(c => c is InterpolatedStringTextSyntax t ? t.TextToken.ValueText : c is InterpolationSyntax { Expression: var e } ? In(e) ?? "{}" : "{}"));
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } b: return (In(b.Left), In(b.Right)) switch { (null, null) => null, var (l, r) => (l ?? "{}") + (r ?? "{}") };
            case ParenthesizedExpressionSyntax p: return In(p.Expression);
            // El código elige entre dos textos conocidos: se siguen los dos.
            case ConditionalExpressionSyntax c when In(c.WhenTrue) is { } yes && In(c.WhenFalse) is { } no: return $"⟦{yes}¦{no}⟧";
            case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: > 0 } a } when model.GetTypeInfo(expression).Type?.Name == "Uri": return a.Select(x => In(x.Expression)).LastOrDefault(x => x is not null);
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                switch (model.GetSymbolInfo(expression).Symbol)
                {
                    case IParameterSymbol { Type.SpecialType: SpecialType.System_String } given: return $"‹{given.Name}›";
                    case ISymbol symbol and (IFieldSymbol or ILocalSymbol or IPropertySymbol) when (symbol as IFieldSymbol)?.Type is { } f && IsText(f) || (symbol as ILocalSymbol)?.Type is { } l && IsText(l) || (symbol as IPropertySymbol)?.Type is { } q && IsText(q):
                        foreach (var node in source.Declarations(symbol))
                            if (node switch { VariableDeclaratorSyntax { Initializer.Value: var v } => v, PropertyDeclarationSyntax { ExpressionBody.Expression: var v } => v, _ => null } is { } value) return Raw(value, source.Model(value.SyntaxTree), read, depth + 1);
                        return model.GetConstantValue(expression).Value as string;
                    default: return null;
                }
            case InvocationExpressionSyntax call when model.GetSymbolInfo(call).Symbol is IMethodSymbol method && IsText(method.ReturnType) && source.Declarations(method.ReducedFrom ?? method).FirstOrDefault() is { } own:
            {
                var body = own switch { MethodDeclarationSyntax { ExpressionBody.Expression: var e } => e, LocalFunctionStatementSyntax { ExpressionBody.Expression: var e } => e, MethodDeclarationSyntax { Body.Statements: [ReturnStatementSyntax { Expression: { } e }] } => e, _ => null };
                if (body is null || Raw(body, source.Model(body.SyntaxTree), read, depth + 1) is not { } text) return null;
                return Marker().Replace(text, m => Given(method, m.Groups[1].Value, call.ArgumentList, model, read ?? []) ?? "{}");
            }
            default: return null;
        }

        static bool IsText(ITypeSymbol type) => type.SpecialType == SpecialType.System_String || type.Name == "Uri";
    }

    private string? Address(ExpressionSyntax expression, SemanticModel model) => Raw(expression, model, null) is not { } raw ? null : Normalize(Expand(Marker().Replace(raw, "{}")) is [var only] ? only : Choice().Replace(raw, "{}"));

    private static IEnumerable<string> Complete(string address) => Expand(address).Where(a => a.TrimStart('/').StartsWith("api/", StringComparison.OrdinalIgnoreCase)).Select(Normalize).Distinct();

    /// <summary>Los textos que resultan de cada <c>⟦uno¦otro⟧</c>, de dentro afuera.</summary>
    private static List<string> Expand(string text)
    {
        if (Choice().Match(text) is not { Success: true } choice) return [text];
        return [.. Expand(text[..choice.Index] + choice.Groups[1].Value + text[(choice.Index + choice.Length)..]).Concat(Expand(text[..choice.Index] + choice.Groups[2].Value + text[(choice.Index + choice.Length)..])).Distinct()];
    }

    [GeneratedRegex("⟦([^⟦⟧¦]*)¦([^⟦⟧¦]*)⟧")] private static partial Regex Choice();

    public static string Normalize(string address)
    {
        address = Regex.Replace("/" + Regex.Replace(address.Split('?')[0], @"\{[^}]*\}", "{}").Trim('/'), "/{2,}", "/");
        // "…/lista{}": lo que sigue al nombre es la consulta.
        return Regex.Replace(address, @"(?<=\w)\{\}$", "");
    }

    private List<string> Verbs(SyntaxNode address, SemanticModel model)
    {
        foreach (var ancestor in address.Ancestors().TakeWhile(a => a is not MemberDeclarationSyntax))
        {
            if (ancestor is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)) continue;
            var arguments = (ancestor as InvocationExpressionSyntax)?.ArgumentList ?? (ancestor as BaseObjectCreationExpressionSyntax)?.ArgumentList;
            // "accion == … ? HttpMethod.Put : HttpMethod.Post": las dos son posibles.
            var given = (arguments?.Arguments ?? []).SelectMany(a => a.Expression.DescendantNodesAndSelf(n => n is not (LambdaExpressionSyntax or ArgumentListSyntax))).OfType<MemberAccessExpressionSyntax>()
                .Where(m => m.Expression.ToString().EndsWith("HttpMethod", StringComparison.Ordinal)).Select(m => m.Name.Identifier.ValueText.ToUpperInvariant()).Distinct().ToList();
            if (given.Count > 0) return given;
            if (ancestor is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol method && VerbOf(method) is { } verb) return [verb];
        }
        // La dirección se guarda antes en una variable: vale la única petición del método.
        var body = address.Ancestors().FirstOrDefault(a => a is MemberDeclarationSyntax or LocalFunctionStatementSyntax);
        var found = body?.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(c => model.GetSymbolInfo(c).Symbol).OfType<IMethodSymbol>().Select(VerbOf).OfType<string>().Distinct().ToList();
        return found is [var only] ? [only] : [];
    }

    private string? VerbOf(IMethodSymbol method)
    {
        var space = method.ContainingNamespace?.ToDisplayString();
        if (space is "System.Net.Http" or "System.Net.Http.Json")
            return ((string[])["Get", "Post", "Put", "Patch", "Delete"]).FirstOrDefault(v => method.Name.StartsWith(v, StringComparison.Ordinal))?.ToUpperInvariant();
        method = (method.ReducedFrom ?? method).OriginalDefinition;
        if (verbs.TryGetValue(method, out var verb)) return verb;
        verbs[method] = null;
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in source.Targets(method))
            foreach (var node in source.Declarations(target))
            {
                foreach (var m in node.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Where(m => m.Expression.ToString().EndsWith("HttpMethod", StringComparison.Ordinal))) found.Add(m.Name.Identifier.ValueText.ToUpperInvariant());
                var model = source.Model(node.SyntaxTree);
                foreach (var call in node.DescendantNodes().OfType<InvocationExpressionSyntax>()) if (model.GetSymbolInfo(call).Symbol is IMethodSymbol inner && VerbOf(inner) is { } v) found.Add(v);
            }
        return verbs[method] = found.Count == 1 ? found.Single() : null;
    }

    [GeneratedRegex("‹([^›]+)›")] private static partial Regex Marker();
    [GeneratedRegex("""\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE\s+INTO)\s+(?:ONLY\s+)?(?:"?\w+"?\.)?"?([A-Za-z_]\w+)"?(?=[\s(;]|$)""")] private static partial Regex Sql();
}
