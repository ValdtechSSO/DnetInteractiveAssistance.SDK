using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FunctionalMap.Analyzer;

/// <summary>
/// Reúne todo lo que una persona puede hacer en la interfaz: controles de Dnet, elementos nativos, gestos y teclas, estén o no etiquetados. Un
/// recuento independiente de las plantillas señala lo que no se haya recogido.
/// </summary>
internal sealed partial class SurfaceExtractor
{
    private readonly ExactBuild build;
    private readonly SourceSet source;
    private readonly CodeWalker walker;

    /// <summary>Peticiones que salen de cruzar dos elecciones del código, así que alguna puede no existir.</summary>
    public IReadOnlySet<string> Crossed => walker.Crossed;
    private readonly INamedTypeSymbol component;
    private readonly Dictionary<INamedTypeSymbol, List<ClassDeclarationSyntax>> views = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, Markup> markups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Microsoft.CodeAnalysis.Text.SourceText> templates = new(StringComparer.Ordinal);
    private readonly Dictionary<ISymbol, List<string>> assignments = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, List<SyntaxNode>> written = new(SymbolEqualityComparer.Default);
    private readonly List<Draft> drafts = [];
    private readonly Dictionary<string, IReadOnlyList<string>> repeatedViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> shownIn = new(StringComparer.Ordinal);
    private readonly HashSet<(string File, int Start)> covered = [];
    private readonly Dictionary<string, List<(int Position, Context Context)>> places = new(StringComparer.Ordinal);
    private readonly List<SurfaceGap> gaps = [];

    /// <summary>Lo que rodea a un control en el punto en que se dibuja.</summary>
    private sealed record Context(IReadOnlyList<SurfaceCondition> Conditions, IReadOnlyList<string> Repeated, string? Label, string? Hint, bool Required, IReadOnlyList<string> Path, IReadOnlyDictionary<ISymbol, string> Bound)
    {
        public static Context Empty { get; } = new([], [], null, null, false, [], new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default));
    }

    private sealed record Draft(string View, string Name, string Kind, string Element, string Event, string? Label, string? Hint, IReadOnlyList<string> Path, string? Binding, bool Required, string? Disabled, Context Context, IReadOnlyList<SyntaxNode> Handlers, string File, int Line)
    {
        /// <summary>Componente propio y evento suyo que atiende: el control de verdad está dentro de él.</summary>
        public (string Component, string Event)? Raised { get; init; }
        /// <summary>Evento propio que este control solo reenvía a quien usa la pantalla.</summary>
        public string? Forwards { get; init; }
        /// <summary>El control de verdad, dentro del componente que lo dibuja.</summary>
        public Draft? Drawn { get; init; }
        /// <summary>Lo que se le dio a cada propiedad al usarlo.</summary>
        public IReadOnlyDictionary<string, string> Given { get; init; } = new Dictionary<string, string>();
        /// <summary>Dónde está dentro de un componente de la biblioteca, que no dice nada en el código de la aplicación.</summary>
        public string? Css { get; init; }
        /// <summary>La etiqueta con la que lo escribe la pantalla, aunque lo dibuje un componente suyo.</summary>
        public string Tag { get; init; } = Element;
    }

    public SurfaceExtractor(ExactBuild build)
    {
        this.build = build;
        source = new SourceSet(build.Compilation, build.Root, build.Texts);
        component = build.Compilation.GetTypeByMetadataName("NetWasm.UI.Component") ?? throw new InvalidOperationException("The project does not use NetWasm.UI.");
        walker = new CodeWalker(source, IsOwnView);
        foreach (var template in build.Templates.Values) (markups[template.RelativePath], templates[template.RelativePath]) = (new Markup(template.Text.ToString(), build.Texts), template.Text);
    }

    /// <summary>Rótulos que acompañan a una dirección de la aplicación en la misma llamada o el mismo objeto: Entrada("Pedidos", text["orders"]).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Links(IEnumerable<string> routes)
    {
        var known = routes.Where(r => r.Trim('/').Length > 0 && !r.Contains('{', StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(r => r.Trim('/'), StringComparer.OrdinalIgnoreCase);
        var found = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var tree in source.Trees)
        {
            var model = source.Model(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                IEnumerable<ExpressionSyntax>? given = node switch
                {
                    InvocationExpressionSyntax call => call.ArgumentList.Arguments.Select(a => a.Expression),
                    BaseObjectCreationExpressionSyntax made => (made.ArgumentList?.Arguments.Select(a => a.Expression) ?? []).Concat(made.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().Select(a => a.Right) ?? []),
                    _ => null,
                };
                if (given is null || model.GetSymbolInfo(node).Symbol is IMethodSymbol { Name: "Route" }) continue;
                var values = given.ToList();
                foreach (var value in values)
                    if (Text(value) is { } address && known.TryGetValue(address.Trim('/'), out var route))
                        foreach (var label in values.Where(v => v != value).Select(v => Label(v, route)).OfType<string>())
                            (found.TryGetValue(route, out var labels) ? labels : found[route] = new(StringComparer.Ordinal)).Add(label);
            }
            string? Text(ExpressionSyntax e) => model.GetConstantValue(e) is { HasValue: true, Value: string text } ? text : null;
            // Un texto de recursos, o uno literal que no parezca una clase de CSS ni la dirección de otra página. "/pedidos" suele llamarse «Pedidos».
            string? Label(ExpressionSyntax e, string of) => e is ElementAccessExpressionSyntax { ArgumentList.Arguments: [var key] } ? Text(key.Expression) is { } name ? build.Texts.GetValueOrDefault(name) : null
                : Text(e) is { Length: > 1 } literal && char.IsUpper(literal[0]) && (!known.TryGetValue(literal.Trim('/'), out var other) || other == of) ? literal : null;
        }
        return found.ToDictionary(f => f.Key, f => (IReadOnlyList<string>)[.. f.Value], StringComparer.Ordinal);
    }

    public (List<SurfaceView> Views, List<SurfaceAction> Actions, List<SurfaceGap> Gaps) Run()
    {
        var routes = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in source.Trees)
        {
            var model = source.Model(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
                switch (node)
                {
                    case ClassDeclarationSyntax declaration when model.GetDeclaredSymbol(declaration) is { IsAbstract: false } type && IsOwnView(type):
                        (views.TryGetValue(type, out var parts) ? parts : views[type] = []).Add(declaration);
                        break;
                    case AssignmentExpressionSyntax assignment:
                    {
                        var left = assignment.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Value", Expression: var signal } ? signal : assignment.Left;
                        if (model.GetSymbolInfo(left).Symbol is { } target and (IFieldSymbol or IPropertySymbol))
                        {
                            (assignments.TryGetValue(target.OriginalDefinition, out var values) ? values : assignments[target.OriginalDefinition] = []).Add(Short(assignment.Right.ToString()));
                            // Columnas o pestañas que se componen al iniciar y se guardan en un campo.
                            if (assignment.Parent is not InitializerExpressionSyntax) (written.TryGetValue(target.OriginalDefinition, out var nodes) ? nodes : written[target.OriginalDefinition] = []).Add(assignment.Right);
                            // <Acciones OnAdd="…" />: lo que se ejecuta cuando el componente propio lanza ese evento.
                            if (target is IPropertySymbol { Type.TypeKind: TypeKind.Delegate } raised && source.Declarations(raised).Any())
                                (walker.Assigned.TryGetValue(raised.OriginalDefinition, out var given) ? given : walker.Assigned[raised.OriginalDefinition] = []).Add(assignment.Right);
                        }
                        break;
                    }
                    case InvocationExpressionSyntax call when call.Expression.ToString() is "Route" or "Html.Route" && model.GetConstantValue(call.ArgumentList.Arguments[0].Expression) is { HasValue: true, Value: string path }:
                        foreach (var rendered in call.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().Select(c => model.GetTypeInfo(c).Type).OfType<INamedTypeSymbol>().Where(IsOwnView))
                            (routes.TryGetValue(rendered.Name, out var known) ? known : routes[rendered.Name] = new(StringComparer.Ordinal)).Add(path);
                        break;
                    case BaseObjectCreationExpressionSyntax creation when model.GetTypeInfo(creation).Type is INamedTypeSymbol made:
                        // BrowserApp.Start(new App(), …)
                        if (IsOwnView(made)) { if (creation.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax start } && model.GetSymbolInfo(start).Symbol is IMethodSymbol { Name: "Start" or "Mount" or "Run" }) roots.Add(made.Name); }
                        // Un registro que guarda qué abrir: new Opcion("…", r => new Panel { … }).
                        else if (creation.ArgumentList is { } list && model.GetSymbolInfo(creation).Symbol is IMethodSymbol constructor && source.Declarations(made).Any())
                            for (var i = 0; i < list.Arguments.Count && i < constructor.Parameters.Length; i++)
                                if (constructor.Parameters[i] is { Type.TypeKind: TypeKind.Delegate } parameter && made.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault() is { } kept)
                                    (walker.Assigned.TryGetValue(kept.OriginalDefinition, out var saved) ? saved : walker.Assigned[kept.OriginalDefinition] = []).Add(list.Arguments[i].Expression);
                        break;
                }
        }

        var ordered = views.OrderBy(v => v.Key.ToDisplayString(), StringComparer.Ordinal).ToList();
        foreach (var (type, parts) in ordered)
            foreach (var body in parts.SelectMany(p => p.Members.OfType<MethodDeclarationSyntax>()).Where(m => m.Identifier.ValueText == "Build")) Visit(type, body, Context.Empty, []);
        CheckTemplates();
        CheckCode();
        ResolveComponents();

        var actions = new List<SurfaceAction>();
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in drafts)
        {
            var name = $"{d.View}/{d.Name}";
            var ordinal = used[name] = used.GetValueOrDefault(name) + 1;
            actions.Add(new(ordinal == 1 ? name : $"{name}#{ordinal}", d.View, d.Kind, d.Element, d.Event, Given(d.View, d.Label), d.Hint, d.Path, d.Binding, d.Required, d.Disabled, d.Context.Repeated, d.Context.Conditions,
                d.Handlers.Count == 0 ? SurfaceEffects.None : walker.Follow(d.Handlers).Effects, d.File, d.Line, d.Css ?? Selector(d.Drawn ?? d), d.Drawn?.View, Blocks(d) is { Count: > 0 } blocks ? blocks : null));
        }

        // A marker can enclose a component whose handler lives in .cs. Resolve it only
        // inside its declaring view, and reject stale/duplicate identifiers at analysis time.
        var byId = actions.Select((a, i) => (a.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        var marked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (file, markup) in markups)
        foreach (var element in markup.Root.Descendants().Where(Native))
        foreach (var attribute in new[] { "data-guide-for", "data-guide-scope" })
        {
            if (element.Attribute(attribute) is not { } marker) continue;
            bool scope = attribute == "data-guide-scope";
            foreach (var id in scope ? marker.Split(' ', StringSplitOptions.RemoveEmptyEntries) : new[] { marker })
            {
                if (!byId.TryGetValue(id, out int index) || !marked.Add(id) ||
                    actions[index].View != Path.GetFileNameWithoutExtension(file))
                    throw new InvalidOperationException($"Unknown or duplicate guide marker {id} in {file}.");
                var action = actions[index];
                if (!scope && Written(drafts[index]) != element)
                    throw new InvalidOperationException($"Guide marker {id} is not on its event element.");
                actions[index] = action with
                {
                    Selector = GuideCompiler.Marker(action, scope),
                    RepeatedOver = action.RepeatedOver.Count > 0 ? action.RepeatedOver :
                        repeatedViews.GetValueOrDefault(action.View) ?? action.RepeatedOver
                };
            }
        }

        // El botón que envía un formulario no llama a nada por sí mismo: hace lo que hace el formulario.
        for (var i = 0; i < actions.Count; i++)
            if (actions[i] is { Kind: "click", Event: "" } plain && plain.Effects == SurfaceEffects.None && actions.Where(a => a.Kind == "submit" && a.View == plain.View).Take(2).ToList() is [var form]) actions[i] = plain with { Effects = form.Effects, Binding = plain.Binding ?? form.Binding };

        var surfaces = new List<SurfaceView>();
        foreach (var (type, parts) in ordered)
        {
            var place = parts.OrderBy(p => p.SyntaxTree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)).First();
            var (file, line) = source.Place(place);
            var begins = parts.SelectMany(p => p.Members.OfType<MethodDeclarationSyntax>()).Where(m => m.Identifier.ValueText is "OnInit" && (m.Body is not null || m.ExpressionBody is not null)).Cast<SyntaxNode>();
            surfaces.Add(new(type.Name, source.Summary(type), [.. routes.GetValueOrDefault(type.Name) ?? []], walker.Follow(begins).Effects, [.. (shownIn.GetValueOrDefault(type.Name) ?? []).Order(StringComparer.Ordinal)], null, file, line, parts.Select(p => source.Place(p).Item1).Select(f => markups.GetValueOrDefault(f[..^Path.GetExtension(f).Length] + ".nwui")).OfType<Markup>().Distinct().SelectMany(m => m.Root.Descendants()).Any(e => Native(e) && !Beside(e))));
        }
        var reach = Reach(routes, roots, actions, surfaces);
        surfaces = [.. surfaces.Select(v => v with { Reach = reach.GetValueOrDefault(v.Name) })];
        gaps.AddRange(surfaces.Where(v => v.Reach is null).Select(v => new SurfaceGap(Mentioned(v.Name) ? "PantallaSinCamino" : "CodigoSinUso", v.Name, v.File, v.Line)));
        foreach (var (address, unused, file, line) in Addresses()) gaps.Add(new(unused ? "CodigoSinUso" : "LlamadaSinAccion", address, file, line));
        gaps.AddRange(walker.Gaps);
        gaps.AddRange(Scripts());
        return (surfaces, actions, [.. gaps.OrderBy(g => g.Kind, StringComparer.Ordinal).ThenBy(g => g.File, StringComparer.Ordinal).ThenBy(g => g.Line)]);
    }

    // ---- recorrido de lo que se dibuja --------------------------------------------------------------------------------

    private void Visit(INamedTypeSymbol view, SyntaxNode root, Context around, IReadOnlyList<SyntaxNode> path)
    {
        if (path.Contains(root) || path.Count > 8) return;
        var model = source.Model(root.SyntaxTree);
        foreach (var node in root.DescendantNodesAndSelf())
            switch (node)
            {
                case BaseObjectCreationExpressionSyntax creation when model.GetTypeInfo(creation).Type is INamedTypeSymbol type && IsComponent(type) && IsDrawn(creation, root, model):
                    Control(view, creation, type, Around(creation, root, around, model), model);
                    break;
                case InvocationExpressionSyntax call when model.GetSymbolInfo(call).Symbol is IMethodSymbol method:
                    if (method.ContainingType.ToDisplayString() is "NetWasm.UI.Html" or "NetWasm.UI.TemplateRuntime")
                    {
                        if (method.Name == "On" && call.ArgumentList.Arguments is [var name, var handler, ..]) Native(view, handler.Expression, model.GetConstantValue(name.Expression).Value as string, Around(call, root, around, model), model);
                        else if (method.Name == "Invoke" && call.ArgumentList.Arguments is [var row, ..]) Native(view, row.Expression, null, Around(call, root, around, model), model);
                        else if (method.Name is "Attr" or "Text" or "AttrStr" && call.ArgumentList.Arguments.LastOrDefault()?.Expression is { } value) Note(value, () => Around(call, root, around, model));
                    }
                    else if (Draws(method) && source.Declarations(method).ToList() is { Count: > 0 } bodies && IsDrawn(call, root, model))
                    {
                        // Un método que devuelve interfaz se recorre en cada sitio donde se llama, con sus argumentos.
                        var here = Around(call, root, around, model);
                        var bound = new Dictionary<ISymbol, string>(here.Bound, SymbolEqualityComparer.Default);
                        var target = (method.ReducedFrom ?? method).OriginalDefinition;
                        for (var i = 0; i < call.ArgumentList.Arguments.Count; i++)
                            if (target.Parameters.ElementAtOrDefault(i + (method.ReducedFrom is null ? 0 : 1)) is { } parameter) bound[parameter] = Say(call.ArgumentList.Arguments[i].Expression, model, here.Bound);
                        foreach (var body in bodies) Visit(view, body, here with { Bound = bound }, [.. path, root]);
                    }
                    break;
                // Interfaz guardada en una propiedad o un campo, o método pasado como valor.
                case SimpleNameSyntax name when (SyntaxNode)(name.Parent is MemberAccessExpressionSyntax whole && whole.Name == name ? (SyntaxNode)whole : name) is var used && !(used.Parent is InvocationExpressionSyntax invoked && invoked.Expression == used) && !(used.Parent is AssignmentExpressionSyntax set && set.Left == used)
                    && model.GetSymbolInfo(name).Symbol is { } symbol and (IMethodSymbol or IPropertySymbol or IFieldSymbol) && Draws(symbol) && IsDrawn(name, root, model):
                    foreach (var body in Definitions(symbol)) Visit(view, body, Around(name, root, around, model), [.. path, root]);
                    break;
            }
    }

    private readonly Dictionary<ISymbol, bool> draws = new(SymbolEqualityComparer.Default);

    /// <summary>Compone interfaz, aunque la devuelva dentro de otra cosa (una lista de pestañas, un registro).</summary>
    private bool Draws(ISymbol symbol)
    {
        symbol = symbol.OriginalDefinition;
        if (draws.TryGetValue(symbol, out var known)) return known;
        draws[symbol] = false;
        var type = symbol switch { IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction } m => m.ReturnType, IPropertySymbol p => p.Type, IFieldSymbol f => f.Type, _ => null };
        if (type is null || type.SpecialType is not SpecialType.None || type.Name is "Task" or "ValueTask" or "Signal" || symbol is IMethodSymbol { Name: "Build" or "Render" } && IsComponent(symbol.ContainingType)) return false;
        foreach (var body in Definitions(symbol))
        {
            var model = source.Model(body.SyntaxTree);
            if (body.DescendantNodesAndSelf().Any(n => n is BaseObjectCreationExpressionSyntax c && model.GetTypeInfo(c).Type is INamedTypeSymbol t && IsComponent(t) && IsDrawn(c, body, model)
                || n is SimpleNameSyntax s && model.GetSymbolInfo(s).Symbol is { } used and (IMethodSymbol or IPropertySymbol or IFieldSymbol) && !SymbolEqualityComparer.Default.Equals(used, symbol) && source.Declarations(used).Any() && Draws(used))) return draws[symbol] = true;
        }
        return false;
    }

    private IEnumerable<SyntaxNode> Definitions(ISymbol symbol) => source.Declarations(symbol).Concat((written.GetValueOrDefault(symbol.OriginalDefinition) ?? []).Select(Origin)).Distinct();

    /// <summary>"arbol = construido": lo que se guardó en la variable.</summary>
    private SyntaxNode Origin(SyntaxNode value) => value is IdentifierNameSyntax && source.Model(value.SyntaxTree).GetSymbolInfo(value).Symbol is ILocalSymbol { DeclaringSyntaxReferences: [var at] } && at.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var given } ? given : value;

    private void Note(SyntaxNode value, Func<Context> context)
    {
        if (Position(value) is { } at) (places.TryGetValue(at.File, out var list) ? list : places[at.File] = []).Add((at.Position, context()));
    }

    private void Control(INamedTypeSymbol view, BaseObjectCreationExpressionSyntax creation, INamedTypeSymbol type, Context context, SemanticModel model)
    {
        visited.Add(creation);
        var own = IsOwnView(type);
        if (own && context.Repeated.Count > 0) repeatedViews.TryAdd(type.Name, context.Repeated);
        if (own) (shownIn.TryGetValue(type.Name, out var where) ? where : shownIn[type.Name] = new(StringComparer.Ordinal)).Add(view.Name);
        var given = (creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>() ?? []).Select(a => (Name: a.Left.ToString(), Value: a.Right, Symbol: model.GetSymbolInfo(a.Left).Symbol as IPropertySymbol)).Where(a => a.Symbol is not null).ToList();
        var events = given.Where(a => IsEvent(a.Symbol!.Type)).ToList();
        var values = given.Where(a => !IsEvent(a.Symbol!.Type)).GroupBy(a => a.Name).ToDictionary(g => g.Key, g => Say(Unwrap(g.First().Value), model, context.Bound), StringComparer.Ordinal);
        if (own) (uses.TryGetValue(type.Name, out var seen) ? seen : uses[type.Name] = []).Add(values);
        var bound = given.FirstOrDefault(a => a.Name is "Value" or "Checked" or "ActiveId" or "Active" or "SelectedId" && a.Symbol!.Type.Name is "Signal" or "IWritableSignal");
        if (events.Count == 0 && bound.Value is null && !(IsInteractive(type) && !own)) return;

        var (file, line) = source.Place(creation is ObjectCreationExpressionSyntax { Type: var t } ? t : creation);
        var element = Element(creation is ObjectCreationExpressionSyntax { Type: var tag } ? tag : creation);
        var (label, hint, required, titles) = (context.Label, context.Hint, context.Required, context.Path);
        if (element is { } found)
        {
            covered.Add((found.File, found.Element.Start));
            (label, hint, required, titles) = Words(found.File, found.Element, context);
        }
        else
        {
            var field = creation.Ancestors().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault(a => model.GetTypeInfo(a).Type?.Name == "DnetFormField");
            label = Written(field, "Label", model, context) ?? Written(creation, "Label", model, context) ?? Written(creation, "Text", model, context) ?? Written(creation, "Title", model, context) ?? context.Label
                ?? Inner(creation) ?? (type.Name == "DnetSelect" ? null : Written(creation, "PlaceHolder", model, context)); // lo que pone una lista vacía cambia al elegir
        }
        var value = given.FirstOrDefault(a => a.Name is "Value" or "ActiveId" or "Active");
        var binding = value.Value is not null ? Say(value.Value, model, context.Bound) : events.Count > 0 ? Say(events[0].Value, model, context.Bound) : null;
        var disabled = creation.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(c => c.ArgumentList.Arguments is [{ Expression: LiteralExpressionSyntax { Token.ValueText: "disabled" } }, _, ..] && c.Ancestors().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault(a => model.GetTypeInfo(a).Type is INamedTypeSymbol n && IsComponent(n)) == creation)?.ArgumentList.Arguments[1].Expression
            ?? given.FirstOrDefault(a => a.Name is "Disabled" or "IsDisabled").Value;
        var off = disabled is null ? null : Say(disabled is LambdaExpressionSyntax { Body: ExpressionSyntax inner } ? inner : disabled, model, context.Bound);
        // Un componente propio con varios eventos ofrece varias cosas: cada una es una acción.
        var groups = own && events.Count > 0 ? events.Select(e => (IReadOnlyList<(string Name, ExpressionSyntax Value, IPropertySymbol? Symbol)>)[e]).ToList() : [events];
        if (type.Name == "BlgGrid") Table();
        // Una lista de marcar dibuja un interruptor por elemento: se señalan esos, no la caja entera. Sus textos son los del buscador y el aviso de vacío.
        if (type.Name == "PickList") label = null;
        foreach (var group in groups)
            drafts.Add(new(view.Name, Name(group.Select(e => e.Value).FirstOrDefault(), own && value.Value is null ? null : binding, label, type.Name, model), KindOf(type, own, group.Select(e => e.Name)), type.Name, string.Join(", ", group.Select(e => e.Name)), label, hint, titles,
                own && value.Value is null && group.Count > 0 ? Say(group[0].Value, model, context.Bound) : binding, required, off, context, [.. group.Select(e => (SyntaxNode)e.Value)], file, line)
            { Css = type.Name == "PickList" ? ".dnet-pick-list-item input" : null, Raised = own && group.Count > 0 ? (type.Name, group[0].Name) : null, Forwards = group.Count == 1 ? Forwarded(group[0].Value, model) : null, Given = values });

        // Una tabla ofrece más que pulsar una fila: marcar varias, para lo que se hace con las marcadas, y filtrar por columna.
        void Table()
        {
            if (events.FirstOrDefault(e => e.Name == "OnSelectionChanged") is { Value: { } marked } && !Fixed("CheckboxSelectionColumn", SyntaxKind.FalseLiteralExpression)) Part("SelectRows", "toggle", "OnSelectionChanged", ".blg-cell input[type=checkbox]", [marked]);
            if (type.TypeArguments is [var row] && Filtered(row) && !Fixed("SuppressFilterRow", SyntaxKind.TrueLiteralExpression)) Part("FilterRows", "text", "Filter", ".blg-filter-field input", []);
        }

        // Las opciones de la tabla lo dicen sin rodeos: no tiene casillas, o no tiene filtros.
        bool Fixed(string option, SyntaxKind literal) => given.FirstOrDefault(a => a.Name == "GridOptions").Value is { } options
            && Reached(options, 3).SelectMany(n => n.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()).Where(a => a.Left is IdentifierNameSyntax left && left.Identifier.ValueText == option).ToList() is { Count: > 0 } set && set.All(a => a.Right.IsKind(literal));

        void Part(string name, string kind, string raised, string css, IReadOnlyList<SyntaxNode> handlers) =>
            drafts.Add(new(view.Name, name, kind, type.Name, raised, null, null, titles, null, false, off, context, handlers, file, line) { Css = css });
    }

    /// <summary>La expresión y el código de lo que nombra, hasta <paramref name="depth"/> saltos.</summary>
    private IEnumerable<SyntaxNode> Reached(SyntaxNode from, int depth)
    {
        yield return from;
        if (depth == 0) yield break;
        var model = source.Model(from.SyntaxTree);
        foreach (var symbol in from.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Select(n => model.GetSymbolInfo(n).Symbol).Where(x => x is IPropertySymbol or IFieldSymbol or IMethodSymbol).Distinct(SymbolEqualityComparer.Default).ToList())
            foreach (var declaration in source.Declarations(symbol!))
                foreach (var node in Reached(declaration, depth - 1)) yield return node;
    }

    /// <summary>Alguna columna de las tablas de <paramref name="row"/> tiene su casilla de búsqueda.</summary>
    private bool Filtered(ITypeSymbol row) => source.Trees.Any(tree => tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "EnableSimpleFilter" } && a.Right.IsKind(SyntaxKind.TrueLiteralExpression)
        && a.Ancestors().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault() is { } column && source.Model(tree).GetTypeInfo(column).Type is INamedTypeSymbol { TypeArguments: [var of] } && SymbolEqualityComparer.Default.Equals(of, row)));

    private static ExpressionSyntax Unwrap(ExpressionSyntax value) => value is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ Expression: var inner }] } ? Strip(inner) : Strip(value);

    /// <summary>El evento de la propia pantalla que un control lanza sin hacer nada más: <c>OnClick="@OnAccept"</c>.</summary>
    private string? Forwarded(ExpressionSyntax handler, SemanticModel model)
    {
        var body = Strip(handler);
        if (body is ConditionalAccessExpressionSyntax { WhenNotNull: InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax } } maybe) body = maybe.Expression;
        if (body is InvocationExpressionSyntax call) body = call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Invoke" } direct ? direct.Expression : call.Expression;
        return model.GetSymbolInfo(body).Symbol is IPropertySymbol property && IsEvent(property.Type) && source.Declarations(property).Any() ? property.Name : null;
    }

    /// <summary>
    /// Sustituye "usa el panel con OnAccept" por el botón que ese panel dibuja, con el rótulo, la condición y el bloqueo que le da cada uso.
    /// </summary>
    private void ResolveComponents()
    {
        var byView = drafts.ToLookup(d => d.View, StringComparer.Ordinal);
        var used = drafts.Where(d => d.Raised is not null).Select(d => d.Raised!.Value).ToHashSet();
        var resolved = drafts.SelectMany(d => Expand(d, 0)).Where(d => d.Forwards is null || !used.Contains((d.View, d.Forwards)))
            // El mismo control dibujado desde dos sitios del mismo método, en las mismas condiciones, es uno.
            .DistinctBy(d => (d.View, d.File, d.Line, d.Kind, d.Event, d.Label, d.Binding, string.Join('|', d.Path), string.Join('|', d.Context.Conditions.Select(c => (c.Expression, c.Holds))), string.Join('|', d.Handlers.Select(h => h.SpanStart)))).ToList();
        drafts.Clear();
        // Intro en un formulario hace lo mismo que el botón que lo envía: se llama igual.
        foreach (var d in resolved)
            drafts.AddRange(PerUse(d.Kind == "submit" && d.Label is null && resolved.FirstOrDefault(o => o != d && o.View == d.View && o.Name == d.Name && o.Label is not null) is { } same ? d with { Label = same.Label, Disabled = d.Disabled ?? same.Disabled } : d));

        // Un campo propio al que cada pantalla le da su rótulo ("name", "lastName", "email") son varios campos.
        IEnumerable<Draft> PerUse(Draft d)
        {
            if (d.Label is null || Regex.Match(d.Label, @"^text\[(\w+)\]$") is not { Success: true } said || !Properties(d.View).Contains(said.Groups[1].Value)) return [d];
            var keys = uses.GetValueOrDefault(d.View, []).Select(u => u.GetValueOrDefault(said.Groups[1].Value)).ToList();
            if (keys.Count == 0 || keys.Any(k => k is not ['"', .., '"'])) return [d];
            return keys.Select(k => k![1..^1]).Distinct().Select(k => d with { Name = $"{d.Name}-{k}", Label = Markup.Readable($"text[\"{k}\"]", build.Texts) });
        }

        IEnumerable<Draft> Expand(Draft d, int depth)
        {
            if (d.Raised is not { } raised || depth > 4) return [d];
            var inside = byView[raised.Component].Where(i => i.Forwards == raised.Event).SelectMany(i => Expand(i, depth + 1)).ToList();
            // No se sigue el evento, pero si solo dibuja un control, es de esa clase: una lista, una casilla o una fecha.
            if (inside.Count == 0) return [d.Kind == "component" && byView[raised.Component].Select(i => (i.Kind, i.Element)).Distinct().ToList() is [var one] && one.Kind != "component" ? d with { Kind = one.Kind, Element = one.Element } : d];
            // "Rows > 0" con un número fijo, o sin dar "Rows", se sabe ya: el control de la otra rama no existe en este uso.
            return inside.Where(i => i.Context.Conditions.All(c => Known(c) != false)).Select(i => d with
            {
                Kind = i.Kind, Element = i.Element, Event = i.Event, Forwards = d.Forwards, Raised = null, Drawn = i.Drawn ?? i,
                Label = Fill(i.Label) ?? d.Label, Hint = Fill(i.Hint) ?? d.Hint, Disabled = Fill(i.Disabled) is { } off and not "false" ? off : d.Disabled, Required = d.Required || i.Required,
                Context = d.Context with { Repeated = [.. d.Context.Repeated, .. i.Context.Repeated.Select(r => Fill(r) ?? r)], Conditions = [.. d.Context.Conditions, .. i.Context.Conditions.Where(c => !Settled(c, byView[raised.Component], raised.Event) && Known(c) is null).Select(c => c with { Expression = Fill(c.Expression) ?? c.Expression })] },
            });

            bool? Known(SurfaceCondition c)
            {
                var compared = Regex.Match(c.Expression, @"^(\w+)(?:\.Value)? > (\d+)$");
                if (!compared.Success || !Numbers(raised.Component).Contains(compared.Groups[1].Value)) return null;
                return int.TryParse(d.Given.GetValueOrDefault(compared.Groups[1].Value, "0"), out var number) ? number > int.Parse(compared.Groups[2].Value) == c.Holds : null;
            }

            // "AcceptText.Value ?? «Aceptar»": lo que dio quien lo usa o, si no dio nada, lo de por defecto.
            string? Fill(string? said)
            {
                if (said is null) return null;
                var defaulted = Regex.Match(said, @"^(\w+)(?:\.Value)?\s*\?\?\s*(.+)$");
                if (defaulted.Success) return d.Given.TryGetValue(defaulted.Groups[1].Value, out var own) ? own : defaulted.Groups[2].Value is ['«', .. var text, '»'] ? text : defaulted.Groups[2].Value;
                var alone = Regex.Match(said, @"^(\w+)(?:\.Value)?$");
                if (alone.Success && Properties(raised.Component).Contains(alone.Groups[1].Value)) return d.Given.GetValueOrDefault(alone.Groups[1].Value);
                return Regex.Replace(said, @"(?<![\w.«])(\w+)(?:\.Value)?\b", m => d.Given.TryGetValue(m.Groups[1].Value, out var own) ? own : m.Value);
            }
        }

        // "OnAccept is not null" ya se cumple: quien lo usa le ha dado el evento.
        static bool Settled(SurfaceCondition c, IEnumerable<Draft> _, string raised) => Regex.IsMatch(c.Expression, $@"\b{raised}\b.*null") || !c.Holds && Regex.IsMatch(c.Expression, @"^\w+ (is not null|!= null)$");
    }

    private readonly HashSet<SyntaxNode> visited = [];
    private readonly Dictionary<string, List<IReadOnlyDictionary<string, string>>> uses = new(StringComparer.Ordinal);

    /// <summary>
    /// Lo mismo para lo escrito en C#: se cuentan en todo el código propio los controles con un evento o un valor, sin seguir ningún camino, y se denuncia el que el recorrido no visitó.
    /// </summary>
    private void CheckCode()
    {
        foreach (var tree in source.Trees.OrderBy(t => t.FilePath, StringComparer.Ordinal))
        {
            var model = source.Model(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                var missed = node switch
                {
                    BaseObjectCreationExpressionSyntax c when !visited.Contains(c) && model.GetTypeInfo(c).Type is INamedTypeSymbol type && IsComponent(type) && (IsInteractive(type)
                        || c.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().Any(a => model.GetSymbolInfo(a.Left).Symbol is IPropertySymbol p && IsEvent(p.Type)) == true) && !IsOwnView(type) => type.Name,
                    InvocationExpressionSyntax { ArgumentList.Arguments: [_, var handler, ..] } on when !visited.Contains(handler.Expression) && model.GetSymbolInfo(on).Symbol is IMethodSymbol { Name: "On", ContainingType: var owner } && owner.ToDisplayString() == "NetWasm.UI.Html" => $"evento {on.ArgumentList.Arguments[0]}",
                    _ => null,
                };
                if (missed is null) continue;
                var (file, line) = source.Place(node);
                var member = node.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
                gaps.Add(new("SinRecoger", $"{missed} en {(member as MethodDeclarationSyntax)?.Identifier.ValueText ?? member?.Kind().ToString()}", file, line));
            }
        }
    }

    // «Label» es aquí la propiedad del componente, no lo que se lee en la página.
    private string? Given(string view, string? label) => label is not null && Regex.IsMatch(label, @"^[A-Z]\w*$") && Properties(view).Contains(label) ? "this." + label : label;

    private readonly Dictionary<string, HashSet<string>> properties = new(StringComparer.Ordinal);

    private HashSet<string> Properties(string view) => properties.TryGetValue(view, out var known) ? known : properties[view] =
        [.. source.Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()).Where(t => t.Identifier.ValueText == view).SelectMany(t => t.Members.OfType<PropertyDeclarationSyntax>()).Select(p => p.Identifier.ValueText)];

    private readonly Dictionary<string, HashSet<string>> numbers = new(StringComparer.Ordinal);

    /// <summary>Las propiedades enteras de un componente que valen cero si quien lo usa no las da.</summary>
    private HashSet<string> Numbers(string view) => numbers.TryGetValue(view, out var known) ? known : numbers[view] =
        [.. source.Trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()).Where(t => t.Identifier.ValueText == view).SelectMany(t => t.Members.OfType<PropertyDeclarationSyntax>())
            .Where(p => p.Type.ToString() == "int" && p.Initializer is null && p.ExpressionBody is null).Select(p => p.Identifier.ValueText)];

    private void Native(INamedTypeSymbol view, ExpressionSyntax handler, string? name, Context context, SemanticModel model)
    {
        visited.Add(handler);
        var (file, line) = source.Place(handler);
        if (Element(handler) is not { } found) { gaps.Add(new("EventoSinPlantilla", name ?? handler.ToString(), file, line)); return; }
        covered.Add((found.File, found.Element.Start));
        name ??= found.Element.Attributes.Where(a => a.Value.Start <= found.Position && a.Key.StartsWith("@on", StringComparison.Ordinal)).OrderByDescending(a => a.Value.Start).Select(a => a.Key[3..].Split(':')[0]).FirstOrDefault() ?? "?";
        // Acompañan a soltar: no son algo que la persona haga aparte.
        if (name is "dragover" or "dragenter" or "dragleave") return;
        var (label, hint, required, titles) = Words(found.File, found.Element, context);
        var disabled = found.Element.Attribute("disabled") ?? found.Element.Attribute("disabled?");
        var kind = name switch { "submit" => "submit", "input" or "change" => InputKind(found.Element), "dragstart" => "drag", "drop" => "drop", "click" or "dblclick" => "click", _ when name.StartsWith("key", StringComparison.Ordinal) => "key", _ when name.StartsWith("pointer", StringComparison.Ordinal) => "pointer", _ => name };
        // El contenido de una zona donde se suelta no es su rótulo.
        if (kind == "submit") label = found.Element.Descendants().FirstOrDefault(e => e.Attribute("type") == "submit" || e.Attribute("Type")?.Contains("Submit", StringComparison.OrdinalIgnoreCase) == true) is { } send ? markups[found.File].LabelOf(send) : null;
        if (kind == "drop") label = found.Element.Attribute("aria-label") is { } zone ? markups[found.File].Readable(zone) : null;
        drafts.Add(new(view.Name, Name(handler, null, label, found.Element.Name, model), kind, found.Element.Name, name, label, hint, titles, Say(handler, model, context.Bound), required, disabled is null ? null : markups[found.File].Readable(disabled), context, [handler], file, line) { Forwards = Forwarded(handler, model) });
    }

    private static string InputKind(MarkupElement element) => element.Name == "select" ? "choose" : element.Attribute("type") switch { "checkbox" or "radio" => "toggle", "file" => "file", "date" or "time" or "datetime-local" => "date", _ => "text" };

    private static bool Native(MarkupElement element) => char.IsAsciiLetterLower(element.Name[0]) && element.Name != "template";

    // Un aviso junto al campo solo se dibuja a veces: por él no se reconoce la pantalla.
    private static bool Beside(MarkupElement element)
    {
        for (var e = element.Parent; e is not null; e = e.Parent) if (e.Name == "DnetFormField") return true;
        return false;
    }

    /// <summary>Clases fijas del control, para encontrarlo cuando su rótulo depende de los datos.</summary>
    private string? Selector(Draft draft)
    {
        if (Written(draft) is not { } element) return null;
        if (Fixed(element) is { } own) return own;
        // Un enlace sin clases propias se reconoce por lo que lo contiene.
        return Native(element) && element.Attribute("class") is null && element.Parent is { } parent && Fixed(parent) is { } around ? $"{around} > {element.Name}" : null;
    }

    /// <summary>Los bloques con clases fijas que lo contienen en su pantalla, de dentro afuera: distinguen dos controles que se llaman igual.</summary>
    private List<string> Blocks(Draft draft)
    {
        var blocks = new List<string>();
        for (var e = Written(draft)?.Parent; e is { Name.Length: > 0 }; e = e.Parent) if (Native(e) && Fixed(e) is { } block && !blocks.Contains(block)) blocks.Add(block);
        return blocks;
    }

    // La línea es la del evento, que en una etiqueta larga no es la primera.
    private MarkupElement? Written(Draft draft) => markups.TryGetValue(draft.File, out var markup) && templates.TryGetValue(draft.File, out var text)
        ? markup.Root.Descendants().Where(e => e.Name == draft.Tag && text.Lines.GetLineFromPosition(e.Start).LineNumber <= draft.Line - 1).MaxBy(e => e.Start) : null;

    private static string? Fixed(MarkupElement e) => e.Attribute("class") is { Length: > 0 } classes && StaticClasses().IsMatch(classes)
        ? (Native(e) ? e.Name : "") + "." + string.Join('.', classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) : null;

    [GeneratedRegex(@"^[\w\- ]+$")] private static partial Regex StaticClasses();

    private (string? Label, string? Hint, bool Required, IReadOnlyList<string> Path) Words(string file, MarkupElement element, Context context)
    {
        var markup = markups[file];
        MarkupElement? field = null;
        for (var e = element.Parent; e is not null; e = e.Parent) if (e.Name == "DnetFormField") { field = e; break; }
        var isInput = element.Name.StartsWith("DnetInput", StringComparison.Ordinal) || element.Name is "DnetSelect" or "DnetAutocomplete" or "DnetDatePicker" or "DnetTimePicker" or "input" or "select" or "textarea" || element.Name.StartsWith("render", StringComparison.Ordinal);
        var own = (element.Name == "DnetSelect" && element.Attribute("PlaceHolder") is { } empty && markup.LabelOf(element) == markup.Readable(empty) ? null : markup.LabelOf(element)) ?? (element.Name is "input" or "select" or "textarea" ? markup.FieldLabelOf(element) : null);
        var label = field is not null && isInput ? field.Attribute("Label") is { } l ? markup.Readable(l) : own : own ?? (field?.Attribute("Label") is { } f ? markup.Readable(f) : null) ?? context.Label;
        var hint = (field?.Descendants() ?? []).Select(d => d.Attribute("Hint")).FirstOrDefault(h => h is not null) ?? element.Attribute("Hint");
        return (Spelled(file, label), hint is null ? context.Hint : markup.Readable(hint), field?.Attribute("IsRequired")?.Contains("true", StringComparison.Ordinal) ?? context.Required, [.. context.Path.Concat(markup.PathOf(element)).Distinct()]);
    }

    /// <summary>Un rótulo que forma una función de una línea, <c>Caption("subir")</c>, con lo que esa función escribe.</summary>
    private string? Spelled(string file, string? label)
    {
        if (label is null || Regex.Match(label, @"^(\w+)\((""\w+"")\)$") is not { Success: true } call) return label;
        var body = source.Trees.Where(t => Path.GetFileNameWithoutExtension(t.FilePath) == Path.GetFileNameWithoutExtension(file)).SelectMany(t => t.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .FirstOrDefault(m => m.Identifier.ValueText == call.Groups[1].Value && m.ParameterList.Parameters.Count == 1 && m.ExpressionBody is not null);
        if (body is null) return label;
        var said = body.ExpressionBody!.Expression.ReplaceNodes(body.ExpressionBody.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == body.ParameterList.Parameters[0].Identifier.ValueText),
            (_, _) => SyntaxFactory.ParseExpression(call.Groups[2].Value));
        // El recorte de espacios no cambia lo que se lee.
        while (true)
            if (said is InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Trim", Expression: var trimmed } }) said = trimmed;
            else if (said is ParenthesizedExpressionSyntax { Expression: var inner }) said = inner;
            else return Markup.Readable(said.ToString(), build.Texts);
    }

    private Context Around(SyntaxNode node, SyntaxNode root, Context outer, SemanticModel model)
    {
        var (conditions, repeated) = (new List<SurfaceCondition>(), new List<string>());
        foreach (var ancestor in node.Ancestors().TakeWhile(a => a != root))
            switch (ancestor)
            {
                case InvocationExpressionSyntax call when model.GetSymbolInfo(call).Symbol is IMethodSymbol { ContainingType: var owner } method && owner.ToDisplayString() is "NetWasm.UI.Html" or "NetWasm.UI.TemplateRuntime" or "System.Linq.Enumerable":
                {
                    var index = call.ArgumentList.Arguments.IndexOf(a => a.Span.Contains(node.Span));
                    if (index < 0) break;
                    if (method.Name == "When" && index > 0) Add(call.ArgumentList.Arguments[0].Expression, index == 1);
                    else if (method.Name == "Chain" && index > 0)
                    {
                        // @if … else if … else: el primer argumento elige la rama.
                        var choice = Strip(call.ArgumentList.Arguments[0].Expression);
                        var chain = new List<SurfaceCondition>();
                        for (var branch = 1; choice is ConditionalExpressionSyntax c; branch++, choice = Strip(c.WhenFalse))
                        {
                            var test = Strip(c.Condition);
                            if (branch <= index) chain.Add(new(Say(test, model, outer.Bound), branch == index, Sources(test, model)));
                        }
                        // Se invierte al final junto con las demás.
                        conditions.AddRange(chain.AsEnumerable().Reverse());
                    }
                    else if (method.Name is "Each" or "Rows" or "For" or "Repeat" && index > 0) repeated.Add(Say(Strip(call.ArgumentList.Arguments[0].Expression), model, outer.Bound));
                    else if (method.Name is "Select" or "SelectMany" && call.Expression is MemberAccessExpressionSyntax { Expression: var items }) repeated.Add(Say(items, model, outer.Bound));
                    else if (method.Name == "Switch" && index > 0) conditions.Add(new(Say(Strip(call.ArgumentList.Arguments[0].Expression), model, outer.Bound), true, []));
                    break;
                }
                case ConditionalExpressionSyntax choice when !choice.Condition.Span.Contains(node.Span): Add(choice.Condition, choice.WhenTrue.Span.Contains(node.Span)); break;
                case IfStatementSyntax branch when !branch.Condition.Span.Contains(node.Span): Add(branch.Condition, branch.Statement.Span.Contains(node.Span)); break;
                case SwitchExpressionArmSyntax { Parent: SwitchExpressionSyntax sw } arm: conditions.Add(new($"{Say(sw.GoverningExpression, model, outer.Bound)} es {arm.Pattern}", true, Sources(sw.GoverningExpression, model))); break;
                case CommonForEachStatementSyntax loop: repeated.Add(Say(loop.Expression, model, outer.Bound)); break;
                case LambdaExpressionSyntax { Parent: AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "ItemContent" or "CellTemplateFn" or "CellTemplate" or "ListItemContent" } name } }: repeated.Add(name.Identifier.ValueText); break;
            }
        conditions.Reverse(); repeated.Reverse();
        var context = outer with { Conditions = [.. outer.Conditions, .. conditions], Repeated = [.. outer.Repeated, .. repeated] };
        // El sitio de la llamada da el rótulo a lo que dibuja un método aparte.
        if (node is InvocationExpressionSyntax or SimpleNameSyntax && Element(node) is { } found && found.Element is { } element)
        {
            var markup = markups[found.File];
            var field = element.Name == "DnetFormField" ? element : null;
            context = context with
            {
                Label = field?.Attribute("Label") is { } l ? markup.Readable(l) : context.Label, Required = field?.Attribute("IsRequired")?.Contains("true", StringComparison.Ordinal) ?? context.Required,
                Hint = field?.Descendants().Select(d => d.Attribute("Hint")).FirstOrDefault(h => h is not null) is { } h2 ? markup.Readable(h2) : context.Hint, Path = [.. outer.Path.Concat(markup.PathOf(element)).Distinct()],
            };
        }
        return context;

        void Add(ExpressionSyntax condition, bool holds)
        {
            condition = Strip(condition);
            conditions.Add(new(Say(condition, model, outer.Bound), holds, Sources(condition, model)));
        }
    }

    private static ExpressionSyntax Strip(ExpressionSyntax e) => e is LambdaExpressionSyntax { Body: ExpressionSyntax body } ? Strip(body) : e is ParenthesizedExpressionSyntax p ? Strip(p.Expression) : e;

    /// <summary>Valores que toma lo que consulta una condición: así se sabe si depende de un permiso o de un dato.</summary>
    private List<string> Sources(ExpressionSyntax condition, SemanticModel model)
    {
        var found = new List<string>();
        foreach (var symbol in condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(n => model.GetSymbolInfo(n).Symbol).OfType<ISymbol>().Distinct(SymbolEqualityComparer.Default))
        {
            if (symbol is IFieldSymbol or IPropertySymbol && assignments.TryGetValue(symbol.OriginalDefinition, out var values)) found.AddRange(values.Distinct().Where(v => v is not ("true" or "false" or "null")).Take(4).Select(v => $"{symbol.Name} = {v}"));
            foreach (var body in source.Declarations(symbol).Select(d => d switch { MethodDeclarationSyntax { ExpressionBody.Expression: var e } => e, PropertyDeclarationSyntax { ExpressionBody.Expression: var e } => e, _ => null }).OfType<ExpressionSyntax>()) found.Add($"{symbol.Name} ⇒ {Short(body.ToString())}");
        }
        return [.. found.Distinct().Take(8)];
    }

    // ---- textos y posiciones ----------------------------------------------------------------------------------------------

    private string Say(ExpressionSyntax expression, SemanticModel model, IReadOnlyDictionary<ISymbol, string> bound)
    {
        expression = expression is ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 0, Body: ExpressionSyntax body } ? body : expression;
        if (expression is IdentifierNameSyntax name && model.GetSymbolInfo(name).Symbol is IParameterSymbol parameter && bound.TryGetValue(parameter, out var given)) return given;
        return Short(expression.ToString());
    }

    private string Short(string code) { var said = Markup.Readable(code, build.Texts); return said.Length > 300 ? said[..300] + "…" : said; }

    private string? Written(BaseObjectCreationExpressionSyntax? creation, string property, SemanticModel model, Context context) =>
        creation?.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().FirstOrDefault(a => a.Left.ToString() == property)?.Right is { } value ? Say(value is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ Expression: var inner }] } ? inner : value, model, context.Bound) : null;

    /// <summary>Textos que muestra un control escrito en C#.</summary>
    private string? Inner(BaseObjectCreationExpressionSyntax creation)
    {
        var said = creation.DescendantNodes(n => n is not AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "PlaceHolder" } }).OfType<ElementAccessExpressionSyntax>().Select(e => Markup.Readable(e.ToString(), build.Texts)).Where(t => !t.Contains('[', StringComparison.Ordinal)).Distinct().Take(3).ToList();
        return said.Count == 0 ? null : string.Join(" · ", said);
    }

    private (string File, int Position)? Position(SyntaxNode node)
    {
        if (!node.SyntaxTree.FilePath.EndsWith(".nwui.g.cs", StringComparison.Ordinal)) return null;
        var mapped = node.SyntaxTree.GetMappedLineSpan(node.GetFirstToken().Span);
        if (!mapped.HasMappedPath || !build.Templates.TryGetValue(Path.GetFullPath(mapped.Path), out var template) || mapped.StartLinePosition.Line >= template.Text.Lines.Count) return null;
        return (template.RelativePath, Math.Min(template.Text.Lines[mapped.StartLinePosition.Line].Start + mapped.StartLinePosition.Character, template.Text.Length));
    }

    private (string File, int Position, MarkupElement Element)? Element(SyntaxNode node) =>
        Position(node) is { } at && markups[at.File].ElementAt(at.Position) is { } element ? (at.File, at.Position, element) : null;

    private static string Name(ExpressionSyntax? handler, string? binding, string? label, string element, SemanticModel model)
    {
        var called = handler switch
        {
            null => null,
            LambdaExpressionSyntax l => l.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(c => c.Expression switch { IdentifierNameSyntax i => i.Identifier.ValueText, MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText, _ => null }).FirstOrDefault(n => n is not null and not "Invoke")
                ?? l.DescendantNodes().OfType<AssignmentExpressionSyntax>().Select(a => a.Left.ToString().Split('.')[0]).FirstOrDefault(),
            _ => handler.ToString().Split('.')[^1],
        };
        var name = binding is not null && NameLike().IsMatch(binding) ? binding.EndsWith(".Value", StringComparison.Ordinal) ? binding[..^6] : binding : called ?? label ?? element;
        return Regex.Replace(name, @"[^\p{L}\p{Nd}.]+", "-").Trim('-') is { Length: > 0 } clean ? clean.Length > 60 ? clean[..60] : clean : element;
    }

    // ---- clases de control --------------------------------------------------------------------------------------------------

    private bool IsOwnView(INamedTypeSymbol type) => IsComponent(type) && source.Declarations(type).Any();

    private bool IsComponent(INamedTypeSymbol type)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType) if (SymbolEqualityComparer.Default.Equals(t, component)) return true;
        return false;
    }

    private static bool IsEvent(ITypeSymbol type) => type is INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } invoke } && (invoke.ReturnsVoid || invoke.ReturnType.Name is "Task" or "ValueTask")
        || type is INamedTypeSymbol { Name: "Nullable", TypeArguments: [var inner] } && IsEvent(inner) || type.Name is "EventHandler" or "UiEvent" or "Callback" or "EventCallback";

    private static bool IsInteractive(INamedTypeSymbol type) => type.Name.StartsWith("DnetInput", StringComparison.Ordinal) || type.Name is "DnetButton" or "DnetSelect" or "DnetAutocomplete" or "DnetSlideToggle" or "DnetDatePicker" or "DnetTimePicker" or "DnetPillTabs" or "BlgGrid" or "NavigationMenu" or "DesktopHeader" or "DesktopNavigationMenu";

    private static string KindOf(INamedTypeSymbol type, bool own, IEnumerable<string> events) => own ? "component" : type.Name switch
    {
        "DnetSelect" or "DnetAutocomplete" or "DnetPillTabs" => "choose", "DnetSlideToggle" or "DnetInputCheckbox" or "PickList" => "toggle", "DnetDatePicker" or "DnetTimePicker" => "date", "BlgGrid" => "grid",
        _ when type.Name.StartsWith("DnetInputFile", StringComparison.Ordinal) || events.Contains("OnFilesSelected") => "file", _ when type.Name.StartsWith("DnetInput", StringComparison.Ordinal) => "text", _ => "click",
    };

    /// <summary>Falso para lo que crea un handler: eso se abre después, no forma parte de la pantalla.</summary>
    private static bool IsDrawn(SyntaxNode node, SyntaxNode root, SemanticModel model) => !node.Ancestors().TakeWhile(a => a != root).Any(a => a is AnonymousFunctionExpressionSyntax lambda && model.GetSymbolInfo(lambda).Symbol is IMethodSymbol m && (m.ReturnsVoid || m.ReturnType.Name is "Task" or "ValueTask")
        && !(lambda.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } && model.GetSymbolInfo(call).Symbol is IMethodSymbol { ContainingType.Name: "TemplateRuntime", Name: not "Invoke" }));

    // ---- comprobaciones ------------------------------------------------------------------------------------------------------

    /// <summary>Cuenta en las plantillas todo lo accionable y recoge o denuncia lo que el recorrido no encontró.</summary>
    private void CheckTemplates()
    {
        foreach (var (file, markup) in markups.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            var template = build.Templates.Values.First(t => t.RelativePath == file);
            foreach (var element in markup.Root.Descendants().Where(e => !covered.Contains((file, e.Start))))
            {
                var acts = element.Attributes.Keys.FirstOrDefault(k => k.StartsWith("@on", StringComparison.Ordinal) && k is not ("@ondragover" or "@ondragenter" or "@ondragleave") || char.IsUpper(element.Name[0]) && OnEvent().IsMatch(k));
                var native = element.Name is "a" or "Link" && element.Attribute("href") is not null || element.Name is "select" or "textarea" or "summary" or "iframe" || element.Name is "input" or "button" or "form";
                if (element.Attributes.Keys.Any(k => k.StartsWith("@bind", StringComparison.Ordinal))) native = true;
                if (acts is null && !native) continue;
                var line = template.Text.Lines.GetLinePosition(element.Start).Line + 1;
                var view = Path.GetFileNameWithoutExtension(file);
                var context = places.GetValueOrDefault(file)?.Where(p => p.Position >= element.Start && p.Position < element.End).OrderBy(p => p.Position).Select(p => p.Context).FirstOrDefault();
                if (acts is null && context is null && element.Name is not ("a" or "Link")) context = Context.Empty;
                if (acts is not null || context is null && element.Name is not ("a" or "Link")) { gaps.Add(new("SinRecoger", $"<{element.Name}> {acts}", file, line)); continue; }
                var (label, hint, required, titles) = Words(file, element, context ?? Context.Empty);
                var link = element.Attribute("href");
                drafts.Add(new(view, Name(null, null, label, element.Name, null!), element.Name switch { "a" or "Link" => "link", "button" => "click", "form" => "submit", "iframe" => "embedded", _ => InputKind(element) }, element.Name, "", label, hint, titles, link is not null ? markup.Readable(link) : element.Attributes.Where(a => a.Key.StartsWith("@bind", StringComparison.Ordinal)).Select(a => markup.Readable(a.Value.Value)).FirstOrDefault(), required, element.Attribute("disabled"), context ?? Context.Empty, [], file, line));
                if (context is null) gaps.Add(new("CondicionDesconocida", $"<{element.Name}> {label}", file, line));
            }
        }
    }

    /// <summary>Direcciones del servidor escritas en el cliente a las que no llega ninguna acción ni apertura de pantalla.</summary>
    private IEnumerable<(string Address, bool Unused, string File, int Line)> Addresses()
    {
        foreach (var tree in source.Trees)
        {
            var model = source.Model(tree);
            foreach (var expression in tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>().Where(e => e is LiteralExpressionSyntax or InterpolatedStringExpressionSyntax && Regex.IsMatch(e.ToString(), """^\$?@?"/?api/""", RegexOptions.IgnoreCase)))
                if (!walker.ReachedAddresses.Any(r => r.SyntaxTree == tree && r.Span.Contains(expression.Span))) {
                    var (file, line) = source.Place(expression);
                    var member = expression.Ancestors().OfType<MemberDeclarationSyntax>().First();
                    yield return (expression.ToString().Trim('$', '"'), !Mentioned(member switch { MethodDeclarationSyntax m => m.Identifier.ValueText, FieldDeclarationSyntax f => f.Declaration.Variables[0].Identifier.ValueText, PropertyDeclarationSyntax p => p.Identifier.ValueText, _ => "" }), file, line);
                }
        }
    }

    private HashSet<string>? mentions;

    /// <summary>Falso si ningún código nombra ese miembro, aparte de declararlo: nadie puede llegar a él.</summary>
    private bool Mentioned(string name) => (mentions ??= [.. source.Trees.SelectMany(t => t.GetRoot().DescendantNodes(descendIntoTrivia: false)).OfType<SimpleNameSyntax>().Select(n => n.Identifier.ValueText)]).Contains(name);

    /// <summary>Gestos y teclas que atiende JavaScript: el compilador de C# no los ve.</summary>
    private IEnumerable<SurfaceGap> Scripts()
    {
        var project = Path.GetDirectoryName(build.Trees.First(t => !t.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)).FilePath)!;
        while (!Directory.EnumerateFiles(project, "*.csproj").Any()) project = Path.GetDirectoryName(project)!;
        foreach (var file in Directory.EnumerateFiles(project, "*.mjs").Order(StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                if (Listener().Match(lines[i]) is { Success: true } m) yield return new("GestoEnScript", $"{m.Groups[1].Value} en {m.Groups[2].Value}", Path.GetRelativePath(build.Root, file), i + 1);
        }
    }

    /// <summary>Camino más corto desde una ruta o desde el arranque hasta cada pantalla.</summary>
    private static Dictionary<string, List<string>> Reach(Dictionary<string, SortedSet<string>> routes, HashSet<string> roots, List<SurfaceAction> actions, List<SurfaceView> views, Dictionary<string, HashSet<string>> shownIn)
    {
        // Se añade después: que algo pueda abrirse solo no es la forma normal de llegar.
        var starts = views.ToDictionary(v => v.Name, v => v.Loads.Opens, StringComparer.Ordinal);
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var root in roots.Order(StringComparer.Ordinal)) Found(root, ["inicio"]);
        foreach (var (view, paths) in routes.OrderBy(r => r.Key, StringComparer.Ordinal)) Found(view, [$"ruta {paths.First()}"]);
        var shows = shownIn.SelectMany(s => s.Value.Select(p => (Parent: p, Child: s.Key))).ToLookup(p => p.Parent, p => p.Child, StringComparer.Ordinal);
        var byView = actions.ToLookup(a => a.View, StringComparer.Ordinal);
        Spread();
        for (var before = -1; before != found.Count;)
        {
            before = found.Count;
            foreach (var view in found.Keys.ToList()) foreach (var opened in starts.GetValueOrDefault(view) ?? []) Found(opened, [.. found[view], $"se abre al entrar en {view}"]);
            Spread();
        }
        return found;

        void Spread()
        {
            while (queue.TryDequeue(out var view))
            {
                foreach (var child in shows[view].Order(StringComparer.Ordinal)) Found(child, [.. found[view]]);
                // Primero lo que cada acción abre directamente; lo que abre de rebote, si no hay otra manera.
                foreach (var (opened, _, id) in byView[view].SelectMany(a => a.Effects.Opens.Select((o, i) => (Opened: o, Distance: i, a.Id))).OrderBy(o => o.Distance)) Found(opened, [.. found[view], id]);
            }
        }

        void Found(string view, List<string> path) { if (found.TryAdd(view, path)) queue.Enqueue(view); }
    }

    private Dictionary<string, List<string>> Reach(Dictionary<string, SortedSet<string>> routes, HashSet<string> roots, List<SurfaceAction> actions, List<SurfaceView> views) => Reach(routes, roots, actions, views, shownIn);

    [GeneratedRegex(@"^[\w.]+$")] private static partial Regex NameLike();
    [GeneratedRegex("^(?:On[A-Z]|[A-Za-z]*Changed$)")] private static partial Regex OnEvent();
    [GeneratedRegex("""([\w.?]+)\.addEventListener\(\s*["'](keydown|keyup|drop|paste|change|click|input|pointerdown|contextmenu|wheel)["']""")] private static partial Regex Listener();
}
