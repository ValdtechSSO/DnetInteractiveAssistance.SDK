using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace FunctionalMap.Analyzer;

/// <summary>Sitio de uso de un control, con lo que el agrupador necesita y el grafo no expone.</summary>
internal sealed record TargetSite(string Node, string View, string Scope, string Id, string? Label, string Component, int Order, string? ActionId, FieldFacts? Field, bool Repeated, bool Conditional, bool Shared, IReadOnlyList<string> Evidence);

/// <summary>Lo que declara el <c>DnetFormField</c> que contiene un campo.</summary>
internal sealed record FieldFacts(string Label, bool Required, string Evidence);

/// <summary>Regla declarada con <c>AssistanceFact</c> en la clase de una pantalla.</summary>
internal sealed record FactSite(string Scope, string Id, string Statement, IReadOnlyList<string> Terms, string Evidence);

internal sealed record Extraction(IReadOnlyList<Evidence> Evidence, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges, IReadOnlyList<UiCandidate> Inventory,
    IReadOnlyList<TargetSite> Targets, IReadOnlyList<FactSite> Facts, IReadOnlyDictionary<(string Scope, string Id), string> SampleKeys, IReadOnlyList<string> Problems);

/// <summary>
/// Extrae hechos de la compilación exacta mediante símbolos y operaciones. Lo que no puede resolver no lo deduce del nombre: queda sin
/// arista o marcado como condicional.
/// </summary>
internal sealed class UiExtractor(ExactBuild build)
{
    public const string Version = "ui-extractor/5";
    private const int MaxDepth = 12;
    private const string MenuEntry = "Dnet.NetWasm.Components.AdminLayout.Menu.NavigationMenu";
    private const string Assistance = "Dnet.NetWasm.Infrastructure.Assistance.";

    private readonly NwuiSourceMapper mapper = new(build);
    private readonly Dictionary<INamedTypeSymbol, List<Part>> views = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> placed = new(SymbolEqualityComparer.Default);
    private readonly HashSet<SyntaxNode> inventoried = [];
    private readonly Dictionary<IParameterSymbol, IOperation> bound = new(SymbolEqualityComparer.Default);
    private ILookup<INamedTypeSymbol, INamedTypeSymbol>? implementations;
    private readonly Dictionary<string, Evidence> evidence = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GraphNode> nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string, EdgeKind), GraphEdge> edges = [];
    private readonly List<UiCandidate> inventory = [];
    private readonly List<TargetSite> targets = [];
    private readonly List<FactSite> facts = [];
    private readonly Dictionary<(string, string), string> sampleKeys = [];
    private readonly List<string> problems = [];
    private readonly Dictionary<string, string> fileHashes = new(StringComparer.Ordinal);
    private readonly INamedTypeSymbol component = build.Compilation.GetTypeByMetadataName("NetWasm.UI.Component") ?? throw new InvalidOperationException("The project does not use NetWasm.UI.");

    private sealed record Part(SyntaxTree Tree, ClassDeclarationSyntax Node);

    public Extraction Run()
    {
        foreach (var tree in build.Trees)
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
                if (Model(tree).GetDeclaredSymbol(declaration) is { } type && IsComponent(type))
                {
                    if (!views.TryGetValue(type, out var known)) views[type] = known = [];
                    known.Add(new(tree, declaration));
                }
        var ordered = views.Keys.OrderBy(Name, StringComparer.Ordinal).ToList();

        foreach (var type in ordered) ExtractView(type, views[type]);
        foreach (var tree in build.Trees) ExtractRoutes(tree);
        foreach (var rendered in edges.Values.Where(e => e.Kind == EdgeKind.Renders && nodes.ContainsKey(e.To)))
            if (nodes[rendered.To].Metadata.TryGetValue("routeId", out var routeId))
                nodes[rendered.From] = nodes[rendered.From] with { Metadata = new Dictionary<string, string> { ["routeId"] = routeId } };
        // Primero las pantallas con ámbito: sus subcomponentes sin ámbito propio se recorren dentro de ellas, igual que lo heredan al ejecutarse.
        foreach (var type in ordered.OrderBy(t => ScopesOf(t).Count == 0)) ExtractControls(type);
        foreach (var group in targets.GroupBy(t => (t.Scope, t.Id)).Where(g => g.Count() > 1))
            problems.Add($"Duplicate target {group.Key.Scope}/{group.Key.Id} ({group.Count()} uses)");
        foreach (var edge in edges.Values.Where(e => !nodes.ContainsKey(e.To)).ToList()) edges.Remove((edge.From, edge.To, edge.Kind));
        return new([.. evidence.Values.OrderBy(e => e.Id, StringComparer.Ordinal)], [.. nodes.Values.OrderBy(n => n.Id, StringComparer.Ordinal)],
            [.. edges.Values.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.Kind).ThenBy(e => e.To, StringComparer.Ordinal)],
            [.. inventory.OrderBy(c => c.File, StringComparer.Ordinal).ThenBy(c => c.Line).ThenBy(c => c.Column)], targets, facts, sampleKeys, problems);
    }

    // ---- pantallas: ámbito, rutas y acciones -----------------------------------------------------------------------

    private void ExtractView(INamedTypeSymbol type, List<Part> parts)
    {
        var view = NodeIds.View(Name(type));
        var handwritten = parts.OrderBy(p => p.Tree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)).First();
        AddNode(view, NodeKind.View, type.Name, At(handwritten.Tree, handwritten.Node.Identifier));
        foreach (var (tree, node) in parts)
        {
            var model = Model(tree);
            foreach (var call in node.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method || model.GetOperation(call) is not IInvocationOperation operation) continue;
                switch (Name(method.ContainingType) + "." + method.Name)
                {
                    case Assistance + "DnetAssistance.ProvideScope" when Constant(Argument(operation, "scope")) is { } scope:
                        AddNode(NodeIds.Scope(scope), NodeKind.Scope, scope, At(tree, call));
                        AddEdge(view, NodeIds.Scope(scope), EdgeKind.ProvidesScope, Certainty.Static, At(tree, call));
                        break;
                    // La pantalla comunica su ruta lógica: une el identificador del catálogo con el router real.
                    case "InteractiveAssistance.Core.SemanticRegistry.SetRoute" when Constant(operation.Arguments[0].Value) is { } routeId:
                        nodes[view] = nodes[view] with { Metadata = new Dictionary<string, string>(nodes[view].Metadata) { ["routeId"] = routeId } };
                        break;
                    case "InteractiveAssistance.Core.SemanticRegistry.RegisterSampleFill":
                    {
                        var creation = operation.Arguments[0].Descendants().OfType<IObjectCreationOperation>().FirstOrDefault();
                        // La clave es la constante con la que la aplicación compara el parámetro del relleno.
                        var key = operation.Arguments[1].Descendants().OfType<IBinaryOperation>().Where(b => b.LeftOperand is IParameterReferenceOperation).Select(b => Constant(b.RightOperand)).FirstOrDefault(k => k is not null);
                        if (creation is { Arguments.Length: >= 2 } && Constant(creation.Arguments[0].Value) is { } s && Constant(creation.Arguments[1].Value) is { } id && key is not null) sampleKeys[(s, id)] = key;
                        break;
                    }
                }
            }
            foreach (var creation in node.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                if (model.GetTypeInfo(creation).Type is not INamedTypeSymbol created || Name(created) != "InteractiveAssistance.Core.ActionRegistration") continue;
                if (Constant(Property(model, creation, "Id")) is not { } id) continue;
                var metadata = new Dictionary<string, string>();
                if (Constant(Property(model, creation, "Scope")) is { } scope) metadata["scope"] = scope;
                if (Property(model, creation, "Impact") is IFieldReferenceOperation impact) metadata["impact"] = impact.Field.Name;
                AddNode(NodeIds.Action(id), NodeKind.RegisteredAction, id, At(tree, creation), metadata);
            }
        }
    }

    /// <summary>Rutas, estén en una pantalla o en una clase aparte.</summary>
    private void ExtractRoutes(SyntaxTree tree)
    {
        foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c => c.Expression is IdentifierNameSyntax { Identifier.ValueText: "Route" } or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Route" }))
        {
            if (Model(tree).GetOperation(call) is not IInvocationOperation operation || Name(operation.TargetMethod.ContainingType) != "NetWasm.UI.Html" || Constant(operation.Arguments.FirstOrDefault()?.Value) is not { } path) continue;
            AddNode(NodeIds.Route(path), NodeKind.Route, path, At(tree, call));
            foreach (var rendered in operation.Descendants().OfType<IObjectCreationOperation>().Where(o => o.Type is INamedTypeSymbol t && IsOwnView(t)))
                AddEdge(NodeIds.Route(path), NodeIds.View(Name(rendered.Type!)), EdgeKind.Renders, IsConditional(rendered, operation) ? Certainty.Conditional : Certainty.Static, At(tree, call));
        }
    }

    /// <summary>Reglas de una pantalla. Sin un ámbito único no se sabe a cuál pertenecen.</summary>
    private void ExtractFacts(INamedTypeSymbol type, List<string> scopes)
    {
        foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass is { } c && Name(c) == "InteractiveAssistance.Core.AssistanceFactAttribute"))
        {
            if (attribute.ApplicationSyntaxReference?.GetSyntax() is not { } syntax || attribute.ConstructorArguments is not [{ Value: string id }, { Value: string statement }, { Kind: TypedConstantKind.Array } terms]) continue;
            if (scopes.Count != 1) problems.Add($"Fact {id} needs a view with exactly one scope");
            else if (facts.Any(f => f.Id == id)) problems.Add($"Duplicate fact {id}");
            else facts.Add(new FactSite(scopes[0], id, statement, [.. terms.Values.Select(t => t.Value).OfType<string>()], At(syntax.SyntaxTree, syntax)));
        }
    }

    // ---- controles: identidad, evento y recorrido del handler --------------------------------------------------------

    /// <summary>Creación de un componente y lo que la rodea en la pantalla.</summary>
    /// <param name="Field"><c>DnetFormField</c> que la contiene, aunque el control se cree en un método aparte.</param>
    /// <param name="Rendered">Forma parte de lo que dibuja la pantalla; no la crea un handler ni otro servicio.</param>
    private sealed record Site(BaseObjectCreationExpressionSyntax Creation, SyntaxTree Tree, BaseObjectCreationExpressionSyntax? Field, bool Rendered, bool Repeated, bool Conditional);

    private List<string> ScopesOf(INamedTypeSymbol type) => [.. edges.Values.Where(e => e.From == NodeIds.View(Name(type)) && e.Kind == EdgeKind.ProvidesScope).Select(e => e.To["scope:".Length..])];

    private void ExtractControls(INamedTypeSymbol type)
    {
        var scopes = ScopesOf(type);
        ExtractFacts(type, scopes);
        if (scopes.Count == 0 && placed.Contains(type)) return;
        Walk(type, NodeIds.View(Name(type)), scopes, false, false, [type]);
    }

    /// <summary>
    /// Creaciones de una pantalla en el orden en que se ven: las plantillas primero, y los métodos que devuelven interfaz en el lugar donde se
    /// llaman.
    /// </summary>
    private List<Site> Sites(INamedTypeSymbol type)
    {
        var sites = new List<Site>();
        var (seen, visited) = (new HashSet<SyntaxNode>(), new HashSet<SyntaxNode>());
        var builders = type.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary && m.Name != "Build" && m.ReturnType is INamedTypeSymbol r && (r.ContainingNamespace?.ToDisplayString() == "NetWasm.UI" || IsComponent(r))).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var part in views[type])
            foreach (var build in part.Node.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == "Build")) Visit(build, null, true, false, false);
        foreach (var part in views[type])
            foreach (var creation in part.Node.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                if (seen.Add(creation)) sites.Add(new(creation, part.Tree, FieldAround(creation), false, IsRepeated(creation, Model(part.Tree)), IsOptional(creation, Model(part.Tree))));
        return sites;

        void Visit(SyntaxNode root, BaseObjectCreationExpressionSyntax? field, bool rendered, bool repeated, bool optional)
        {
            // Cuenta el primer lugar donde se llama: volver a recorrerlo no añadiría nada.
            if (!visited.Add(root)) return;
            var model = Model(root.SyntaxTree);
            foreach (var node in root.DescendantNodes())
                switch (node)
                {
                    case BaseObjectCreationExpressionSyntax creation when seen.Add(creation):
                        sites.Add(new(creation, root.SyntaxTree, FieldAround(creation) ?? field, rendered && IsDrawn(creation, root, model), repeated || IsRepeated(creation, model), optional || IsOptional(creation, model)));
                        break;
                    case IdentifierNameSyntax name when builders.Contains(name.Identifier.ValueText) && model.GetSymbolInfo(name).Symbol is IMethodSymbol method && SymbolEqualityComparer.Default.Equals(method.ContainingType, type):
                        foreach (var body in method.DeclaringSyntaxReferences.Select(r => r.GetSyntax()))
                            Visit(body, FieldAround(name) ?? field, rendered && IsDrawn(name, root, model), repeated || IsRepeated(name, model), optional || IsOptional(name, model));
                        break;
                }
        }
    }

    /// <summary>Lo que crea un handler, o un servicio que lo coloca en otra parte de la página, no hereda el ámbito de la pantalla.</summary>
    private static bool IsDrawn(SyntaxNode node, SyntaxNode root, SemanticModel model)
    {
        foreach (var ancestor in node.Ancestors().TakeWhile(a => a != root))
            switch (ancestor)
            {
                case AnonymousFunctionExpressionSyntax lambda when model.GetSymbolInfo(lambda).Symbol is IMethodSymbol { ReturnType: var r } && (r.SpecialType == SpecialType.System_Void || r.Name == "Task"): return false;
                case InvocationExpressionSyntax call when call.Expression is not MemberAccessExpressionSyntax { Expression: var target } || !target.Span.Contains(node.Span):
                    if (model.GetSymbolInfo(call).Symbol is IMethodSymbol { ContainingType: var owner } && owner.ContainingNamespace.ToDisplayString() != "NetWasm.UI" && !SymbolEqualityComparer.Default.Equals(owner, model.GetEnclosingSymbol(node.SpanStart)?.ContainingType)) return false;
                    break;
            }
        return true;
    }

    /// <summary>Recorre los controles de una pantalla y de los subcomponentes que dibuja sin ámbito propio.</summary>
    private void Walk(INamedTypeSymbol type, string rootView, List<string> scopes, bool repeatedAround, bool optionalAround, HashSet<INamedTypeSymbol> path)
    {
        var view = NodeIds.View(Name(type));
        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var anchors = new Dictionary<SyntaxNode, string>();
        foreach (var part in views[type])
            foreach (var creation in part.Node.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                if (Model(part.Tree).GetTypeInfo(creation).Type is INamedTypeSymbol control && IsInteractive(control))
                {
                    var name = Name(control.OriginalDefinition);
                    anchors[creation] = "auto-" + ExactBuild.Sha256(Encoding.UTF8.GetBytes($"{Name(type)}|{name}|{ordinals[name] = ordinals.GetValueOrDefault(name) + 1}"))[..12];
                }

        foreach (var site in Sites(type))
        {
            var model = Model(site.Tree);
            var (repeated, optional) = (repeatedAround || site.Repeated, optionalAround || site.Conditional);
            if (model.GetTypeInfo(site.Creation).Type is not INamedTypeSymbol created) continue;
            if (IsOwnView(created))
            {
                foreach (var use in ForwardedIdentities(site, created)) Target(use.Control, use.Assistance, use.Binding, use.Where, null);
                if (site.Rendered && scopes.Count > 0 && ScopesOf(created).Count == 0 && views.ContainsKey(created.OriginalDefinition) && path.Add(created.OriginalDefinition))
                {
                    placed.Add(created.OriginalDefinition);
                    Walk(created.OriginalDefinition, rootView, scopes, repeated, optional, path);
                    path.Remove(created.OriginalDefinition);
                }
                continue;
            }
            if (!IsInteractive(created)) continue;

            var where = At(site.Tree, NameToken(site.Creation), isTagName: true);
            var binding = PropertySyntax(site.Creation, EventOf(created));
            var identity = Property(model, site.Creation, IdentityProperty(created));
            var assistance = Resolve(identity);
            // Un método que recibe la identidad crea un control distinto en cada llamada.
            if (assistance is not null && Unwrap(Property(Model(assistance.SyntaxTree), assistance, "Id")) is IParameterReferenceOperation { Parameter: { ContainingSymbol: IMethodSymbol factory } })
            {
                Inventory(TagStatus.AlreadyTagged, "Each call gives its own identity", null, null);
                foreach (var call in Calls(type, factory))
                {
                    foreach (var argument in call.Arguments) if (argument.Parameter is { } parameter) bound[parameter] = argument.Value;
                    Target(created, assistance, binding, At(call.Syntax.SyntaxTree, call.Syntax), null);
                    bound.Clear();
                }
                continue;
            }

            var target = assistance is null ? null : ConstantProperty(assistance, "Id");
            var scope = (assistance is null ? null : ConstantProperty(assistance, "Scope")) ?? (scopes.Count == 1 ? scopes[0] : null);
            var forwards = Unwrap(identity) is IPropertyReferenceOperation { Property: { SetMethod: not null } given } && SymbolEqualityComparer.Default.Equals(given.ContainingType, type);
            var (status, reason) = target is not null ? (TagStatus.AlreadyTagged, null)
                : created.GetMembers(IdentityProperty(created)).Length == 0 ? (TagStatus.Unsupported, "The component has no Assistance property")
                : forwards ? (TagStatus.AlreadyTagged, "Each use of the view gives its own identity")
                : site.Repeated ? (TagStatus.Dynamic, "Repeated per item: it needs an instance reference")
                : scope is null ? (TagStatus.NeedsReview, scopes.Count == 0 ? "The view has no scope: call DnetAssistance.ProvideScope" : "The view has several scopes")
                : evidence[where].Quality is not ("SourceCSharp" or "ExactToken") ? (TagStatus.NeedsReview, "The tag could not be located exactly")
                : assistance is not null ? (TagStatus.NeedsReview, "The Assistance value is not a constant")
                : (TagStatus.Taggable, (string?)null);
            Inventory(status, reason, target, scope);
            if (target is not null) Target(created, assistance!, binding, where, FieldOf(site));

            void Inventory(TagStatus status, string? reason, string? target, string? scope)
            {
                if (!inventoried.Add(site.Creation)) return;
                var handler = binding is null ? null : Handler(model, binding);
                var place = evidence[where];
                var anchor = anchors[site.Creation];
                inventory.Add(new UiCandidate(anchor, type.Name, scope, created.Name, target, status == TagStatus.Taggable ? Propose(scope!, handler?.Symbol, anchor) : null, handler?.Name, status, reason, place.File, place.Line, place.Column));
            }

            void Target(INamedTypeSymbol control, BaseObjectCreationExpressionSyntax assistance, ExpressionSyntax? binding, string where, FieldFacts? field)
            {
                if (ConstantProperty(assistance, "Id") is not { } target) return;
                if ((ConstantProperty(assistance, "Scope") ?? (scopes.Count == 1 ? scopes[0] : null)) is not { } scope) { problems.Add($"Target {target} has no scope ({evidence[where].File}:{evidence[where].Line})"); return; }
                var id = NodeIds.Target(scope, target);
                var isMenuEntry = Name(control) == MenuEntry;
                var label = LabelOf(assistance) ?? (isMenuEntry ? TextOf(Property(model, site.Creation, "Text")) : null) ?? field?.Label;
                var actionId = ConstantProperty(assistance, "ActionId");
                var metadata = new Dictionary<string, string> { ["component"] = control.Name };
                if (label is not null) metadata["label"] = label;
                AddNode(id, NodeKind.UiTarget, target, where, metadata);
                AddEdge(view, id, EdgeKind.Contains, optional ? Certainty.Conditional : Certainty.Static, where);
                AddNode(NodeIds.Scope(scope), NodeKind.Scope, scope, where);
                AddEdge(NodeIds.Scope(scope), id, EdgeKind.Contains, optional ? Certainty.Conditional : Certainty.Static, where);
                if (actionId is not null) AddEdge(id, NodeIds.Action(actionId), EdgeKind.ExposesAction, Unwrap(Property(Model(assistance.SyntaxTree), assistance, "ActionId")) is IConditionalOperation ? Certainty.Conditional : Certainty.Static, where);
                targets.Add(new TargetSite(id, rootView, scope, target, label, control.Name, targets.Count, actionId, field, repeated || PropertySyntax(assistance, "Instance") is not null, optional, view != rootView, [where]));
                // Una entrada de menú navega por su enlace, sin handler. El router admite el enlace sin barra inicial.
                if (isMenuEntry && Constant(Property(model, site.Creation, "Link")) is { Length: > 0 } link) AddEdge(id, NodeIds.Route("/" + link.TrimStart('/')), EdgeKind.NavigatesTo, Certainty.Static, where);
                if (binding is not null && Handler(Model(binding.SyntaxTree), binding) is { } handler) Bind(id, handler, At(binding.SyntaxTree, binding));
            }
        }
    }

    private IEnumerable<IInvocationOperation> Calls(INamedTypeSymbol type, IMethodSymbol method) => views[type].SelectMany(p => p.Node.DescendantNodes().OfType<InvocationExpressionSyntax>()
        .Where(c => c.Expression is IdentifierNameSyntax n && n.Identifier.ValueText == method.Name).Select(c => Model(p.Tree).GetOperation(c)).OfType<IInvocationOperation>()).Where(c => SymbolEqualityComparer.Default.Equals(c.TargetMethod, method));

    /// <summary>
    /// Identidades que una pantalla da a los controles internos de un componente compartido, con la propiedad que ese control usa como evento:
    /// <c>&lt;Acciones AddAssistance="…" OnAdd="…" /&gt;</c>.
    /// </summary>
    private IEnumerable<(INamedTypeSymbol Control, BaseObjectCreationExpressionSyntax Assistance, ExpressionSyntax? Binding, string Where)> ForwardedIdentities(Site site, INamedTypeSymbol shared)
    {
        var model = Model(site.Tree);
        foreach (var assignment in site.Creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>() ?? [])
        {
            if (model.GetSymbolInfo(assignment.Left).Symbol is not IPropertySymbol { Type.Name: "DnetAssistanceTarget" } property || Resolve(model.GetOperation(assignment.Right)) is not { } assistance || !views.TryGetValue(shared.OriginalDefinition, out var parts)) continue;
            foreach (var part in parts)
                foreach (var inner in part.Node.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                {
                    var its = Model(part.Tree);
                    if (its.GetTypeInfo(inner).Type is not INamedTypeSymbol control || !IsInteractive(control)
                        || Unwrap(Property(its, inner, IdentityProperty(control))) is not IPropertyReferenceOperation given || !SymbolEqualityComparer.Default.Equals(given.Property.OriginalDefinition, property.OriginalDefinition)) continue;
                    var raised = Property(its, inner, EventOf(control))?.DescendantsAndSelf().OfType<IPropertyReferenceOperation>().Where(p => p.Type?.TypeKind == TypeKind.Delegate).Select(p => p.Property.Name).Distinct().ToList();
                    yield return (control, assistance, raised is [var name] ? PropertySyntax(site.Creation, name) : null, At(site.Tree, NameToken(site.Creation), isTagName: true));
                }
        }
    }

    private void Bind(string from, (string Name, ISymbol? Symbol, IOperation Operation) handler, string where)
    {
        var id = NodeIds.Handler(handler.Name);
        AddNode(id, NodeKind.Handler, handler.Name, where);
        AddEdge(from, id, EdgeKind.BindsEvent, Certainty.Static, where);
        Follow(id, handler.Operation, Certainty.Static, 0, []);
    }

    /// <summary>Sigue llamadas a código propio. Las ramas y los delegados se marcan como condicionales, y los ciclos se cortan.</summary>
    private void Follow(string from, IOperation root, Certainty certainty, int depth, HashSet<ISymbol> visited)
    {
        if (depth == MaxDepth) return;
        foreach (var operation in root.DescendantsAndSelf())
        {
            var here = certainty == Certainty.Conditional || IsConditional(operation, root) ? Certainty.Conditional : Certainty.Static;
            switch (operation)
            {
                case IObjectCreationOperation { Type: INamedTypeSymbol created } when IsOwnView(created):
                {
                    var view = NodeIds.View(Name(created));
                    var where = At(operation.Syntax.SyntaxTree, operation.Syntax);
                    AddEdge(from, view, EdgeKind.Constructs, here, where);
                    foreach (var scope in edges.Values.Where(e => e.From == view && e.Kind == EdgeKind.ProvidesScope).ToList()) AddEdge(from, scope.To, EdgeKind.OpensScope, here, where);
                    break;
                }
                case IInvocationOperation call when Name(call.TargetMethod.ContainingType) == "NetWasm.UI.Routing.Router" && call.TargetMethod.Name == "Navigate" && Constant(call.Arguments[0].Value) is { } path:
                    AddEdge(from, NodeIds.Route(path), EdgeKind.NavigatesTo, here, At(call.Syntax.SyntaxTree, call.Syntax));
                    break;
                case IInvocationOperation call when HttpVerb(call.TargetMethod) is { } verb && Constant(Argument(call, "requestUri")) is { } address && !address.Contains("://", StringComparison.Ordinal):
                {
                    var url = "/" + address.TrimStart('/');
                    var where = At(call.Syntax.SyntaxTree, call.Syntax);
                    AddNode(NodeIds.Endpoint(verb, url), NodeKind.Endpoint, $"{verb} {url}", where);
                    AddEdge(from, NodeIds.Endpoint(verb, url), EdgeKind.CallsEndpoint, here, where);
                    break;
                }
                case IInvocationOperation call:
                    Enter(call.TargetMethod, here, call.Syntax);
                    break;
                case IMethodReferenceOperation reference when operation != root:
                    Enter(reference.Method, Certainty.Conditional, reference.Syntax);
                    break;
            }
        }

        void Enter(IMethodSymbol method, Certainty here, SyntaxNode at)
        {
            // Una interfaz con una sola implementación en la aplicación lleva a ella, aunque otro registro podría cambiarla. Con varias, y en los
            // métodos virtuales, no se elige una.
            if (OnlyImplementation(method) is { } implementation) (method, here) = (implementation, Certainty.Conditional);
            if (method.IsAbstract || method.IsVirtual || method.IsOverride || Body(method) is not { } body || !visited.Add(method)) return;
            var id = NodeIds.Handler(HandlerName(method));
            AddNode(id, NodeKind.Handler, HandlerName(method), At(at.SyntaxTree, at));
            AddEdge(from, id, EdgeKind.Calls, here, At(at.SyntaxTree, at));
            Follow(id, body, here, depth + 1, visited);
        }
    }

    private IMethodSymbol? OnlyImplementation(IMethodSymbol method)
    {
        if (method.ContainingType.TypeKind != TypeKind.Interface || !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, build.Compilation.Assembly)) return null;
        implementations ??= build.Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Select(d => Model(t).GetDeclaredSymbol(d))).OfType<INamedTypeSymbol>().Where(t => t.TypeKind == TypeKind.Class)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).SelectMany(t => t.AllInterfaces.Select(i => (Interface: i.OriginalDefinition, Type: t))).ToLookup(p => p.Interface, p => p.Type, (IEqualityComparer<INamedTypeSymbol>)SymbolEqualityComparer.Default);
        return implementations[method.ContainingType.OriginalDefinition].ToList() is [var only] ? only.FindImplementationForInterfaceMember(method) as IMethodSymbol : null;
    }

    // ---- utilidades semánticas ---------------------------------------------------------------------------------------

    private (string Name, ISymbol? Symbol, IOperation Operation)? Handler(SemanticModel model, ExpressionSyntax value)
    {
        while (value is ParenthesizedExpressionSyntax p) value = p.Expression;
        var operation = Unwrap(model.GetOperation(value));
        if (operation is IMethodReferenceOperation { Method: var method } && Body(method) is { } body) return (HandlerName(method), method, body);
        if (operation is not IAnonymousFunctionOperation lambda) return null;
        // El nombre de una lambda es su única llamada propia; si hay varias, no se le atribuye ninguna.
        var calls = lambda.Body.Descendants().OfType<IInvocationOperation>().Where(c => c.Parent is not IInvocationOperation).Select(c => c.TargetMethod).ToList();
        var single = calls.Count == 1 && Body(calls[0]) is not null ? calls[0] : null;
        var container = Name(model.GetEnclosingSymbol(value.SpanStart)!.ContainingType);
        var hash = ExactBuild.Sha256(Encoding.UTF8.GetBytes(value.ToString()))[..8];
        return ($"{container}.lambda-{hash}", single, lambda);
    }

    private static IOperation? Unwrap(IOperation? operation)
    {
        while (true)
            switch (operation)
            {
                case IConversionOperation c: operation = c.Operand; break;
                case IDelegateCreationOperation d: operation = d.Target; break;
                case IParenthesizedOperation p: operation = p.Operand; break;
                default: return operation;
            }
    }

    private IOperation? Body(IMethodSymbol method) =>
        method.OriginalDefinition.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).FirstOrDefault(s => build.Compilation.ContainsSyntaxTree(s.SyntaxTree)
            && s is MethodDeclarationSyntax { Body: not null } or MethodDeclarationSyntax { ExpressionBody: not null } or LocalFunctionStatementSyntax) is { } syntax ? Model(syntax.SyntaxTree).GetOperation(syntax) : null;

    internal static string HandlerName(IMethodSymbol method)
    {
        var parameters = string.Join(',', method.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        var container = method.MethodKind == MethodKind.LocalFunction && method.ContainingSymbol is IMethodSymbol outer ? $"{Name(outer.ContainingType)}.{outer.Name}" : Name(method.ContainingType);
        return $"{container}.{method.Name}({parameters})";
    }

    /// <summary>Valor de Assistance escrito en el sitio, o el inicializador del miembro propio al que se refiere.</summary>
    private BaseObjectCreationExpressionSyntax? Resolve(IOperation? value)
    {
        value = Unwrap(value);
        // "id is null ? null : new() { Id = id }"
        if (value is IConditionalOperation { WhenFalse: { } otherwise } choice)
            value = Unwrap(choice.WhenTrue)?.ConstantValue is { HasValue: true, Value: null } ? Unwrap(otherwise) : Unwrap(otherwise)?.ConstantValue is { HasValue: true, Value: null } ? Unwrap(choice.WhenTrue) : value;
        if (value is IObjectCreationOperation { Syntax: BaseObjectCreationExpressionSyntax direct }) return direct;
        ISymbol? member = value switch { IFieldReferenceOperation f => f.Field, IPropertyReferenceOperation p => p.Property, _ => null };
        // Un miembro que se puede reasignar no es una constante fiable.
        if (member is not (IFieldSymbol { IsReadOnly: true } or IPropertySymbol { SetMethod: null })) return null;
        return member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
        {
            VariableDeclaratorSyntax { Initializer.Value: BaseObjectCreationExpressionSyntax c } => c,
            PropertyDeclarationSyntax { Initializer.Value: BaseObjectCreationExpressionSyntax c } => c,
            _ => null,
        };
    }

    private string? ConstantProperty(BaseObjectCreationExpressionSyntax creation, string name)
    {
        var value = Property(Model(creation.SyntaxTree), creation, name);
        // "condición ? id : null" declara la acción solo en algunos entornos.
        return Constant(value) ?? (Unwrap(value) is IConditionalOperation c ? Constant(c.WhenTrue) ?? Constant(c.WhenFalse) : null);
    }

    private string? LabelOf(BaseObjectCreationExpressionSyntax creation) => TextOf(Property(Model(creation.SyntaxTree), creation, "Label"));

    /// <summary>Texto visible: una constante o, si la aplicación lo toma por clave de sus recursos, el de esa clave.</summary>
    private string? TextOf(IOperation? operation)
    {
        operation = Unwrap(operation);
        if (operation is IObjectCreationOperation { Arguments: [{ Value: var inner }], Type.Name: "Prop" }) operation = Unwrap(inner);
        if (operation is IAnonymousFunctionOperation { Body.Operations: [IReturnOperation { ReturnedValue: { } returned }] }) operation = Unwrap(returned);
        if (operation is IParameterReferenceOperation { Parameter: var parameter } && bound.TryGetValue(parameter, out var argument)) operation = Unwrap(argument);
        return operation is IPropertyReferenceOperation { Property: { IsIndexer: true, Type.SpecialType: SpecialType.System_String }, Arguments: [{ Value: var key }] } && Constant(key) is { } name
            ? build.Texts.GetValueOrDefault(name) : Constant(operation);
    }

    private BaseObjectCreationExpressionSyntax? FieldAround(SyntaxNode node) =>
        node.Ancestors().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault(a => Model(a.SyntaxTree).GetTypeInfo(a).Type is INamedTypeSymbol t && Name(t) == "Dnet.NetWasm.Components.Form.DnetFormField");

    private FieldFacts? FieldOf(Site site)
    {
        if (site.Field is not { } field) return null;
        var model = Model(field.SyntaxTree);
        if (TextOf(Property(model, field, "Label")) is not { } label) return null;
        var required = Unwrap(Property(model, field, "IsRequired"));
        if (required is IObjectCreationOperation { Arguments: [{ Value: var inner }], Type.Name: "Prop" }) required = Unwrap(inner);
        var constant = required?.ConstantValue is { HasValue: true, Value: bool value } ? value : required is null ? false : (bool?)null;
        return constant is null ? null : new FieldFacts(label, constant.Value, At(field.SyntaxTree, NameToken(field), isTagName: true));
    }

    private static ExpressionSyntax? PropertySyntax(BaseObjectCreationExpressionSyntax creation, string name) =>
        creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().FirstOrDefault(a => a.Left is IdentifierNameSyntax id && id.Identifier.ValueText == name)?.Right;

    private static IOperation? Property(SemanticModel model, BaseObjectCreationExpressionSyntax creation, string name)
    {
        var value = PropertySyntax(creation, name);
        while (value is ParenthesizedExpressionSyntax p) value = p.Expression;
        return value is null ? null : model.GetOperation(value);
    }

    private static IOperation? Argument(IInvocationOperation call, string name) => call.Arguments.FirstOrDefault(a => a.Parameter?.Name == name)?.Value;

    private string? Constant(IOperation? operation)
    {
        operation = Unwrap(operation);
        if (operation is IParameterReferenceOperation { Parameter: var parameter } && bound.TryGetValue(parameter, out var argument)) operation = Unwrap(argument);
        // En una plantilla, un literal puede llegar envuelto en el constructor de Prop<T>.
        if (operation is IObjectCreationOperation { Arguments: [{ Value: var inner }], Type.Name: "Prop" }) operation = Unwrap(inner);
        return operation?.ConstantValue is { HasValue: true, Value: string text } ? text : null;
    }

    private static bool IsConditional(IOperation operation, IOperation root)
    {
        for (var (child, parent) = (operation, operation.Parent); parent is not null && child != root; (child, parent) = (parent, parent.Parent))
            if (parent is IConditionalOperation c && child != c.Condition || parent is IBlockOperation block && CanLeaveBefore(block, child) || parent is ISwitchOperation or ISwitchExpressionOperation or ILoopOperation or ICatchClauseOperation or IEventAssignmentOperation || parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } b && child == b.RightOperand) return true;
        return false;
    }

    /// <summary>Antes de <paramref name="next"/> hay una instrucción que puede terminar el método, así que puede no ejecutarse.</summary>
    private static bool CanLeaveBefore(IBlockOperation block, IOperation next) => block.Operations.TakeWhile(o => o != next).Any(o => o is not (IReturnOperation or ILocalFunctionOperation)
        && o.Descendants().OfType<IReturnOperation>().Any(r => { for (var p = r.Parent; p != o && p is not null; p = p.Parent) if (p is IAnonymousFunctionOperation or ILocalFunctionOperation) return false; return true; }));

    private static bool IsRepeated(SyntaxNode node, SemanticModel model) =>
        node.Ancestors().TakeWhile(a => a is not MemberDeclarationSyntax).Any(a => a is CommonForEachStatementSyntax or ForStatementSyntax or WhileStatementSyntax
            || a is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol { Name: "Each" or "For" or "Select" or "Repeat" }
            // La plantilla de una fila o de una celda: "CellTemplateFn = p => …".
            || a is LambdaExpressionSyntax { Parent: AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "ItemContent" or "CellTemplateFn" or "CellTemplate" or "ListItemContent" } } });

    /// <summary>Solo aparece si se cumple una condición.</summary>
    private static bool IsOptional(SyntaxNode node, SemanticModel model) =>
        node.Ancestors().TakeWhile(a => a is not MemberDeclarationSyntax).Any(a => a is InvocationExpressionSyntax call && !call.Expression.Span.Contains(node.Span) && model.GetSymbolInfo(call).Symbol is IMethodSymbol { Name: "When" or "Switch", ContainingType.Name: "Html" }
            || a is IfStatementSyntax or ConditionalExpressionSyntax or SwitchExpressionSyntax);

    private static string? HttpVerb(IMethodSymbol method) => method.ContainingNamespace.ToDisplayString() is not ("System.Net.Http" or "System.Net.Http.Json") ? null
        : method.Name.StartsWith("Get", StringComparison.Ordinal) ? "GET" : method.Name.StartsWith("Post", StringComparison.Ordinal) ? "POST"
        : method.Name.StartsWith("Put", StringComparison.Ordinal) ? "PUT" : method.Name.StartsWith("Patch", StringComparison.Ordinal) ? "PATCH" : method.Name.StartsWith("Delete", StringComparison.Ordinal) ? "DELETE" : null;

    private bool IsOwnView(INamedTypeSymbol type) => IsComponent(type) && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, build.Compilation.Assembly);

    private bool IsComponent(INamedTypeSymbol type)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType) if (SymbolEqualityComparer.Default.Equals(t, component)) return true;
        return false;
    }

    /// <summary>Controles de Dnet que el usuario acciona. Se cuentan aunque aún no admitan identidad.</summary>
    private static bool IsInteractive(INamedTypeSymbol type) => type.ContainingNamespace.ToDisplayString().StartsWith("Dnet.NetWasm.Components.", StringComparison.Ordinal)
        && (type.Name is "DnetButton" or "DnetSelect" or "DnetAutocomplete" or "DnetSlideToggle" or "DnetDatePicker" or "DnetTimePicker" or "DnetPillTabs" || type.Name.StartsWith("DnetInput", StringComparison.Ordinal) || type.Name is "DesktopHeader" or "BlgGrid" || Name(type) == MenuEntry);

    private static string EventOf(INamedTypeSymbol control) => control.Name == "DnetButton" ? "OnClick" : "ValueChanged";

    private static string IdentityProperty(INamedTypeSymbol control) => control.Name == "DesktopHeader" ? "MenuAssistance" : "Assistance";

    /// <summary>Nombre legible si el handler lo tiene; si no, la clave técnica. Nunca se usa la etiqueta visible.</summary>
    private static string Propose(string scope, ISymbol? handler, string anchor)
    {
        if (handler is null) return anchor;
        var kebab = new StringBuilder();
        foreach (var c in handler.Name) { if (char.IsUpper(c) && kebab.Length > 0) kebab.Append('-'); if (char.IsAsciiLetterOrDigit(c)) kebab.Append(char.ToLowerInvariant(c)); }
        return kebab.Length == 0 ? anchor : $"{scope}.{kebab}";
    }

    /// <summary>Token que sitúa la creación: el nombre del tipo, o <c>new</c> si el tipo se deduce del destino.</summary>
    private static SyntaxToken NameToken(BaseObjectCreationExpressionSyntax creation) => creation is ObjectCreationExpressionSyntax { Type: var type } ? TypeNameToken(type) : creation.NewKeyword;

    private static SyntaxToken TypeNameToken(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier, AliasQualifiedNameSyntax a => a.Name.Identifier, SimpleNameSyntax n => n.Identifier, _ => type.GetFirstToken(),
    };

    // Uno por archivo: cada modelo recuerda lo que ya enlazó, y las plantillas anidan muchas lambdas.
    private readonly Dictionary<SyntaxTree, SemanticModel> models = [];

    private SemanticModel Model(SyntaxTree tree) => models.TryGetValue(tree, out var known) ? known : models[tree] = build.Compilation.GetSemanticModel(tree);
    private static string Name(ITypeSymbol type) => type.ToDisplayString();

    // ---- grafo y evidencia -------------------------------------------------------------------------------------------

    private string At(SyntaxTree tree, SyntaxNodeOrToken place, bool isTagName = false)
    {
        string file, sha, quality;
        int line, column;
        if (tree.FilePath.EndsWith(".nwui.g.cs", StringComparison.Ordinal))
        {
            var mapping = mapper.Map(tree, place.Span, isTagName);
            quality = mapping.Quality.ToString();
            if (mapping.Template is { } template) (file, sha, line, column) = (template.RelativePath, template.Sha256, mapping.Start.Line + 1, mapping.Start.Character + 1);
            else (file, sha, line, column) = (Path.GetFileName(tree.FilePath), ExactBuild.Sha256(Encoding.UTF8.GetBytes(tree.ToString().Replace(build.Root, "", StringComparison.Ordinal))), tree.GetLineSpan(place.Span).StartLinePosition.Line + 1, 1);
        }
        else
        {
            file = Path.GetRelativePath(build.Root, tree.FilePath);
            if (!fileHashes.TryGetValue(tree.FilePath, out sha!)) fileHashes[tree.FilePath] = sha = ExactBuild.Sha256(File.ReadAllBytes(tree.FilePath));
            var start = tree.GetLineSpan(place.Span).StartLinePosition;
            (line, column, quality) = (start.Line + 1, start.Character + 1, "SourceCSharp");
        }
        var id = $"ev:{file}:{line}:{column}";
        evidence.TryAdd(id, new Evidence(id, Version, file, line, column, sha, quality));
        return id;
    }

    private void AddNode(string id, NodeKind kind, string name, string where, Dictionary<string, string>? metadata = null)
    {
        if (nodes.TryGetValue(id, out var known)) { if (!known.Evidence.Contains(where)) nodes[id] = known with { Evidence = [.. known.Evidence, where] }; }
        else nodes[id] = new GraphNode(id, kind, name, metadata ?? [], [where]);
    }

    private void AddEdge(string from, string to, EdgeKind kind, Certainty certainty, string where)
    {
        if (!edges.TryGetValue((from, to, kind), out var known)) edges[(from, to, kind)] = new GraphEdge(from, to, kind, certainty, [where]);
        else edges[(from, to, kind)] = known with { Certainty = known.Certainty < certainty ? known.Certainty : certainty, Evidence = known.Evidence.Contains(where) ? known.Evidence : [.. known.Evidence, where] };
    }
}
