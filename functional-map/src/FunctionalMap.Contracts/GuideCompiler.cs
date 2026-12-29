using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace FunctionalMap;

/// <summary>Cómo encuentra la aplicación un control en su propia página. Se publica con ella; el servidor de ayuda solo conoce el identificador.</summary>
/// <param name="View">Pantalla que lo dibuja, si se puede reconocer.</param>
/// <param name="Names">Rótulos posibles; «{}» vale por cualquier texto.</param>
/// <param name="Css">Clases fijas, cuando el rótulo depende de los datos.</param>
/// <param name="Path">Títulos de las secciones que lo contienen.</param>
/// <param name="By">Componente propio que lo dibuja dentro de la pantalla.</param>
/// <param name="Not">Rótulos de los demás controles de su tipo en el mismo sitio, para reconocer por descarte el que no tiene uno fijo.</param>
/// <param name="NotCss">Lo mismo con los que se reconocen por sus clases.</param>
/// <param name="Form">Formulario que hace lo mismo al pulsar Intro.</param>
/// <param name="Strict">Hay otro con el mismo rótulo en la misma pantalla que la guía no usa: sin su sección alrededor no es este.</param>
public sealed record GuideTarget(string Scope, string Id, string Kind, string? Label, string? View, IReadOnlyList<string>? Names, string? Css, IReadOnlyList<string>? Path, string? By = null, IReadOnlyList<string>? Not = null, string? NotCss = null, string? Form = null, bool Strict = false)
{
    public bool Repeated { get; init; }
}

public sealed record GuideTargets(IReadOnlyList<GuideTarget> Targets);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(GuideTargets))]
internal sealed partial class GuideTargetsJson : JsonSerializerContext;

/// <summary>Resultado de compilar una guía.</summary>
/// <param name="Unreachable">Controles que ni por su rótulo ni por su aspecto se podrían distinguir en la página.</param>
/// <param name="Nodes">Los controles que nombra, con el código que los respalda.</param>
public sealed record CompiledGuide(IReadOnlyList<MapFeature> Features, GuideTargets Targets, IReadOnlyList<string> Unreachable, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<Evidence> Evidence, string SourceRevision)
{
    public string Locale { get; init; } = "es-ES";

    /// <summary>El mapa con estas tareas, en lugar de las que tuviera con el mismo identificador. Los dos tienen que ser del mismo código.</summary>
    public MapDocument AddTo(MapDocument map)
    {
        if (map.Build.SourceRevision != SourceRevision) throw new InvalidOperationException($"The guide was checked against {SourceRevision} and the map is of {map.Build.SourceRevision}.");
        var (features, nodes, evidence) = (Features.Select(f => f.Feature.Id).ToHashSet(StringComparer.Ordinal), Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal), Evidence.Select(e => e.Id).ToHashSet(StringComparer.Ordinal));
        return map with
        {
            Controls = new(Locale, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(WriteTargets())))),
            Features = [.. map.Features.Where(f => !features.Contains(f.Feature.Id)), .. Features], Nodes = [.. map.Nodes.Where(n => !nodes.Contains(n.Id)), .. Nodes],
            Evidence = [.. map.Evidence.Where(e => !evidence.Contains(e.Id)), .. Evidence],
        };
    }

    public string WriteTargets() => JsonSerializer.Serialize(Targets, new GuideTargetsJson(new JsonSerializerOptions(GuideTargetsJson.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).GuideTargets) + "\n";
}

/// <summary>Convierte una guía comprobada en tareas que el agente sabe seguir y en la lista de controles que la aplicación debe encontrar.</summary>
public static partial class GuideCompiler
{
    /// <summary>Ámbito de lo que está siempre a la vista, como el menú.</summary>
    public const string AppScope = "app";

    /// <summary>Selector de un marcador explícito de la plantilla, directo o en el contenedor de un componente.</summary>
    public static string Marker(SurfaceAction action, bool scope)
    {
        if (action.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && !"./_-#".Contains(c)))
            throw new InvalidOperationException($"Invalid marker ID {action.Id}.");
        if (!scope) return $"[data-guide-for='{action.Id}']";
        var child = action.Kind switch
        {
            "grid" => ":is([role=grid], [role=treegrid], table)",
            "toggle" => action.Element == "BlgGrid" ? ".blg-cell input[type=checkbox]" : "input[type=checkbox]",
            "text" when action.Element == "DnetInputNumber" => "input[type=number]",
            "choose" when action.Element == "DnetSelect" => ".dnet-plain-select",
            "click" when action.Element == "DnetButton" => "button",
            "click" when action.Element == "button" && action.Selector is { } selector && selector.StartsWith("button.", StringComparison.Ordinal) => selector,
            _ => throw new InvalidOperationException($"Unsupported marker scope {action.Id}.")
        };
        return $"[data-guide-scope~='{action.Id}'] {child}";
    }

    public static CompiledGuide Compile(GuideDocument guide, SurfaceDocument surface)
    {
        var actions = surface.Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var views = surface.Views.ToDictionary(v => v.Name, StringComparer.Ordinal);
        var targets = new Dictionary<Target, GuideTarget>();
        var bindings = new Dictionary<Target, (string Action, string? Option)>();
        var (nodes, evidence) = (new Dictionary<string, GraphNode>(StringComparer.Ordinal), new Dictionary<string, Evidence>(StringComparer.Ordinal));
        var unreachable = new SortedSet<string>(StringComparer.Ordinal);
        var common = guide.Problems.Select((p, i) => Fact($"comun-{i + 1}", p)).ToList();

        var features = guide.Tasks.Select(task =>
        {
            var steps = new List<ProcedureStep>();
            var repeated = new HashSet<int>();
            for (var end = 0; end < task.Steps.Count; end++)
                if (task.Steps[end].RepeatFrom is { } from)
                    for (int j = end; j >= 0; j--)
                    {
                        repeated.Add(j);
                        if (task.Steps[j].Id == from) break;
                    }
            string? place = null;
            if (Entrance(actions[task.Steps[0].Action].View) is { } route && guide.Places.TryGetValue(route, out place))
                steps.Add(new ProcedureStep { Id = "menu", Target = Menu(route), Explanation = GuideText.Menu(guide.Locale, place), Approach = true, Completion = new() { Activated = Menu(route) }, Status = EvidenceStatus.Declared });
            steps.AddRange(task.Steps.Select((s, i) =>
            {
                var target = Target(s.Action, s.Option, s.ControlId, s.OptionId);
                if (repeated.Contains(i)) targets[target] = targets[target] with { Repeated = true };
                return new ProcedureStep
                {
                    Id = s.Id ?? $"p{i + 1}", Target = target, Explanation = s.Explain, Completion = new() { Activated = target }, Condition = s.When, Blocked = s.Disabled, Optional = s.Optional,
                    CanIntroduce = s.CanIntroduce, RepeatFrom = s.RepeatFrom, DropOn = s.DropOn is { } zone ? Target(zone, null) : null, Status = EvidenceStatus.Declared,
                };
            }));
            return Feature(surface, new ProductFeature
            {
                Id = task.Id, Title = task.Title, Aliases = task.Aliases, Description = task.Goal, RequiredCapability = task.Policy, Area = task.Area ?? place, Closing = task.Result, Adaptive = true, Steps = steps,
                Facts = [.. (task.Problems ?? []).Select((p, i) => Fact($"{task.Id}-{i + 1}", p)), .. common],
            }, nodes);
        }).Concat(guide.Topics.Select(t => Feature(surface, new ProductFeature { Id = t.Id, Title = t.Title, Aliases = t.Aliases, Area = t.Area, Closing = t.Text, Adaptive = true, Steps = [] }, nodes))).ToList();
        _ = GuideCatalog.Compile(surface.Fingerprint, guide.Locale, features.Select(f => f.Feature), (_, _) => false);
        return new(features, new([.. targets.Values.OrderBy(t => t.Scope, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal)]), [.. unreachable], [.. nodes.Values], [.. evidence.Values], surface.SourceRevision) { Locale = guide.Locale };

        // El código que respalda el control. La superficie guarda una huella del build entero, no de cada archivo.
        void Support(Target target, string name, string file, int line)
        {
            var id = $"surface:{file}:{line}";
            evidence.TryAdd(id, new Evidence(id, "FunctionalMap.Surface", file, line, 0, surface.Fingerprint, "SourceCSharp"));
            nodes.TryAdd(NodeIds.Target(target.Scope, target.Id), new GraphNode(NodeIds.Target(target.Scope, target.Id), NodeKind.UiTarget, name, new Dictionary<string, string>(), [id]));
        }

        Target Target(string id, string? option, string? controlId = null, string? optionId = null)
        {
            var action = actions[id];
            var view = views[action.View];
            if (optionId is not null && option is null || optionId is not null && !ProtocolLimits.IsValidId(optionId) ||
                controlId is not null && !ProtocolLimits.IsValidId(controlId))
                throw new InvalidOperationException($"Invalid stable identifier for {id}.");
            var key = controlId ?? Safe(id[(action.View.Length + 1)..]);
            var target = new Target(Safe(action.View), key + (option is null ? "" : "--" + (optionId ?? Safe(option))));
            if (!ProtocolLimits.IsValidId(target.Id)) throw new InvalidOperationException($"Invalid target {target.Id}.");
            if (bindings.TryGetValue(target, out var previous))
            {
                if (previous != (id, option)) throw new InvalidOperationException($"Ambiguous target {target.Scope}/{target.Id}.");
                return target;
            }
            bindings.Add(target, (id, option));
            Support(target, id, action.File, action.Line);
            // A source marker identifies the element even when two handlers share its label,
            // or when the component renders through a slot in another view.
            if (option is null && action.Selector is { } marker && marker.StartsWith("[data-guide-", StringComparison.Ordinal))
            {
                var scope = marker.StartsWith("[data-guide-scope~=", StringComparison.Ordinal);
                var element = action;
                if (scope && action.Element == "button")
                {
                    var child = marker[(marker.LastIndexOf(' ') + 1)..];
                    if (child.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._-".Contains(c)))
                        throw new InvalidOperationException($"Invalid button marker for {id}.");
                    element = action with { Selector = child };
                }
                if (marker != Marker(element, scope)) throw new InvalidOperationException($"Invalid marker for {id}.");
                targets[target] = new(target.Scope, target.Id, action.Kind, action.Label, null, null, marker, null)
                    { Repeated = action.RepeatedOver.Count > 0 || action.Element == "BlgGrid" && action.Kind == "toggle" };
                return target;
            }
            var names = option is not null ? [Free(option) + "{}"] : Names(action.Label);
            var css = action.Element == "DnetTree" ? "[role=tree] .dnet-tree-parent-node" : names is null || action.Kind is "drag" or "drop" ? action.Selector : null;
            var kind = option is not null ? "click" : action.Kind;
            // Otro que se llama igual, o que tampoco tiene rótulo fijo, en la misma pantalla: los separa el bloque que contiene a cada uno.
            var twins = option is not null || kind is "drag" or "drop" or "grid" ? [] : surface.Actions.Where(a => a.Id != id && a.View == action.View && a.DrawnBy == action.DrawnBy && Alike(a.Kind, kind) && Clash(a)).ToList();
            var apart = twins.Select(a => Own(action, a)).OfType<string>().FirstOrDefault();
            var away = twins.Select(a => Own(a, action) is { } block && !Covers(block, action) ? block + " *" : Tag(a) is { } other && other != Tag(action) ? other : null).OfType<string>().Distinct().ToList();
            var separated = twins.Where(a => Own(action, a) is not null || Own(a, action) is not null || Tag(a) is { } other && other != Tag(action)).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (apart is not null) css = $"{apart} :is({css ?? Tag(action) ?? Drawn(kind)})";
            else if (css is null && separated.Count > 0) css = Tag(action);
            if (names is not null && twins.Any(a => !separated.Contains(a.Id) && !Apart(action, a))) unreachable.Add(id);
            // Sin rótulo fijo ni aspecto propio se reconoce por descarte: tiene que ser el único así en su sección.
            var beside = names is null && (css is null || separated.Count > 0) ? surface.Actions.Where(a => a.Id != id && !separated.Contains(a.Id) && a.View == action.View && a.DrawnBy == action.DrawnBy && Look(a.Kind) == Look(kind)).ToList() : [];
            if (beside.Any(a => Names(a.Label) is null && a.Selector is null && a.Path.SequenceEqual(action.Path)) || (!view.Marked && names is null)) unreachable.Add(id);
            // Otra lista con el mismo aspecto, en el mismo sitio y a la vista al mismo tiempo.
            if (names is null && css is not null && kind is not ("drag" or "drop") && surface.Actions.Any(a => a.Id != id && !separated.Contains(a.Id) && a.View == action.View && a.DrawnBy == action.DrawnBy && Look(a.Kind) == Look(kind) && Names(a.Label) is null && a.Selector == action.Selector && a.Path.SequenceEqual(action.Path) && !Apart(action, a))) unreachable.Add(id);
            var fields = names is null && css is null && Field(kind) ? surface.Actions.Where(a => a.Id != id && a.View == action.View && a.DrawnBy == action.DrawnBy && Field(a.Kind)) : [];
            var others = beside.Concat(fields).SelectMany(a => Names(a.Label) ?? []).Distinct().Order(StringComparer.Ordinal).ToList();
            var path = action.Path.Where(p => !IsCode(p)).ToList();
            targets[target] = new(target.Scope, target.Id, kind, option ?? (names is [var only] && Called(only) is { } called ? called : null), view.Marked ? action.View : null, names, css, path.Count > 0 ? path : null,
                action.DrawnBy is { } by && views.TryGetValue(by, out var owner) && owner.Marked ? by : null, others.Count > 0 ? others : null,
                string.Join(", ", beside.Where(a => Names(a.Label) is null && a.Selector is not null && a.Selector != action.Selector).Select(a => a.Selector!).Concat(away).Distinct()) is { Length: > 0 } looks ? looks : null,
                kind == "click" && Call(action.Binding) is { } call ? surface.Actions.Where(a => a.Kind == "submit" && a.View == action.View && Call(a.Binding) == call).Select(a => a.Selector ?? "form").FirstOrDefault() : null,
                option is null && names is not null && path.Count > 0 && surface.Actions.Any(a => a.Id != id && a.View == action.View && a.DrawnBy == action.DrawnBy && Look(a.Kind) == Look(kind) && !Apart(action, a) && Names(a.Label)?.Intersect(names).Any() == true && !a.Path.Intersect(path).Any()));
            return target;

            bool Clash(SurfaceAction a) => (names, Names(a.Label)) switch
            {
                (null, null) => a.Selector == action.Selector, ({ } mine, { } theirs) => mine.Intersect(theirs).Any() && a.Path.Where(p => !IsCode(p)).SequenceEqual(action.Path.Where(p => !IsCode(p))), _ => false,
            };
        }

        Target Menu(string route)
        {
            var target = new Target(AppScope, "menu" + Safe(route.Replace('/', '.')).Insert(0, "."));
            if (surface.Views.FirstOrDefault(v => v.Routes.Contains(route)) is { } page) Support(target, route, page.File, page.Line);
            targets[target] = new(target.Scope, target.Id, "link", guide.Places[route], null, null, $"a[href$=\"/{route.Trim('/')}\" i], a[href=\"{route.Trim('/')}\" i]", null);
            return target;
        }

        // Dirección sin datos desde la que se ve esa pantalla.
        string? Entrance(string view)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<string>([view]);
            while (pending.TryDequeue(out var name))
            {
                if (!seen.Add(name) || !views.TryGetValue(name, out var v)) continue;
                if (v.Routes.FirstOrDefault(r => !r.Contains('{')) is { } route) return route;
                foreach (var outer in v.ShownIn) pending.Enqueue(outer);
            }
            return null;
        }
    }

    // El texto lo redactó alguien, persona o modelo, sobre este código: se dice de dónde sale, como en las demás interpretaciones.
    private static MapFeature Feature(SurfaceDocument surface, ProductFeature feature, IReadOnlyDictionary<string, GraphNode> nodes)
    {
        GraphNode Node(ProcedureStep step) => nodes[NodeIds.Target(step.Target.Scope, step.Target.Id)];
        return new(feature, feature.Steps.ToDictionary(s => s.Id, s => Node(s).Evidence, StringComparer.Ordinal),
            feature.Description is { } said ? new("guide", $"guide-{GuideDocument.CurrentSchema}", surface.Fingerprint, said, feature.Aliases, [.. feature.Steps.Select(s => Node(s).Id).Distinct()], []) : null);
    }
    private static KnowledgeFact Fact(string id, GuideProblem p) => new(id, [p.Message], p.Explain, EvidenceStatus.Declared);

    /// <summary>Rótulos fijos de un control, o <see langword="null"/> si dependen de los datos.</summary>
    public static IReadOnlyList<string>? Names(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        if (Alternatives().Match(label) is { Success: true } either) return [Free(either.Groups[1].Value), Free(either.Groups[2].Value)];
        if (Woven().Match(label) is { Success: true } woven)
        {
            // $"{«Editar»}: {Title()}": lo escrito entre comillas es fijo aunque vaya en un hueco.
            var body = woven.Groups[1].Value;
            string Fixed(int branch) => Free(Hole().Replace(body, h => Alternatives().Match(h.Value[1..^1]) is { Success: true } two ? two.Groups[branch].Value : Written().Match(h.Value[1..^1]) is { Success: true } one ? one.Groups[1].Value + one.Groups[2].Value : "{}"));
            string[] said = [.. new[] { Fixed(1), Fixed(2) }.Distinct()];
            return said.All(n => n.Replace("{}", "", StringComparison.Ordinal).Any(char.IsLetter)) ? said : null;
        }
        if (Switched().Match(label) is { Success: true } many) return [.. many.Groups[1].Captures.Select(c => Free(c.Value))];
        // «Nota» y al lado un número que sale del código.
        if (Counted().Match(label) is { Success: true } counted && !IsCode(counted.Groups[1].Value)) return [Free(counted.Groups[1].Value) + "{}"];
        if (!IsCode(label)) return [Free(label)];
        // «Añadir fila» + " · " + bloque: lo fijo se reconoce y lo demás puede ser cualquier texto.
        var parts = label.Split(" + ").Select(p => Written().Match(p) is { Success: true } fixedText ? Free(fixedText.Groups[1].Value + fixedText.Groups[2].Value) : "{}").ToList();
        return parts.Count > 1 && (parts[0].Any(char.IsLetter) || parts[^1] != "{}" && parts[^1].Count(char.IsLetter) > 1) ? [string.Concat(parts)] : null;
    }

    internal static bool SameRoute(string route, string address)
    {
        var (a, b) = (Hole().Replace(route, "{}").Trim('/').Split('/'), Hole().Replace(address.Split('?')[0], "{}").Trim('/').Split('/'));
        return a.Length == b.Length && a.Zip(b).All(p => p.First == "{}" || p.Second == "{}" || string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));
    }

    // El rótulo sin la parte que depende de los datos, si va al final: «Editar: {}» se nombra «Editar».
    private static string? Called(string name) => name.EndsWith("{}", StringComparison.Ordinal) ? name[..^2].TrimEnd(' ', ':', '·', '(') is { Length: > 1 } said && !said.Contains("{}", StringComparison.Ordinal) ? said : null : name.Contains("{}", StringComparison.Ordinal) ? null : name;
    // «ul.lista» también es «ul.lista.notas»: descartarlo descartaría el propio control.
    private static bool Covers(string block, SurfaceAction action) => action.Blocks?.Any(b => block.Split('.').All(b.Split('.').Contains)) == true;
    // El bloque más pequeño que contiene al primero y no al segundo.
    private static string? Own(SurfaceAction one, SurfaceAction other) => one.Blocks?.FirstOrDefault(b => other.Blocks?.Contains(b) != true);
    // Nunca se ven a la vez: uno pide lo contrario que el otro, u otra pestaña.
    private static bool Apart(SurfaceAction one, SurfaceAction other) => one.Conditions.Any(a => other.Conditions.Any(b => a.Expression == b.Expression ? a.Holds != b.Holds : a.Holds && b.Holds && a.Expression.Split(" == ") is [var x, _] && b.Expression.Split(" == ") is [var y, _] && x == y));
    private static bool Alike(string a, string b) => Look(a) == Look(b) || Field(a) && Field(b);
    // La etiqueta con la que la biblioteca dibuja cada campo.
    private static string? Tag(SurfaceAction a) => a.Element switch
    {
        "DnetInputTextArea" or "textarea" => "textarea", "DnetInputText" => "input:not([role=combobox], [type=checkbox], [type=radio], [type=number])", "DnetInputNumber" => "input[type=number]", "DnetTimePicker" => "input[role=combobox][inputmode=numeric]",
        "DnetSelect" => ".dnet-plain-select", "input" => null, _ => a.Kind == "date" ? "input[role=combobox]:not([inputmode=numeric])" : null,
    };
    private static string Drawn(string kind) => Look(kind) switch { "click" => "button, a, [role=button]", "text" => "input, textarea", "toggle" => "input, [role=switch]", _ => "input, textarea, select, button, [role=combobox]" };

    // Un enlace y un botón se confunden a la vista; un campo y una casilla, no.
    private static string Look(string kind) => kind == "link" ? "click" : kind;
    // Un campo también puede desplegar una lista o un calendario.
    private static bool Field(string kind) => kind is "text" or "choose" or "date";

    // «_ = SaveAsync()» y «SaveAsync» llaman a lo mismo.
    private static string? Call(string? binding) => binding is null ? null : Discarded().Replace(binding, "").Replace("()", "", StringComparison.Ordinal).Trim();

    private static string Free(string text) => Hole().Replace(text, "{}");
    private static bool IsCode(string text) => Code().IsMatch(text);

    /// <summary>Identificador admitido por el protocolo.</summary>
    private static string Safe(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' ? c : '-');
        return builder.ToString().Trim('.', '_', '-');
    }

    [GeneratedRegex("""^\$"(.*)"$""")] private static partial Regex Woven();
    [GeneratedRegex(@"^([^«»""()]*\p{L}) (?:[A-Za-z_]\w*(?:\.\w+)+|[A-Z][a-z]+(?:[A-Z][a-z]+)+)$")] private static partial Regex Counted();
    [GeneratedRegex(@"^\s*_\s*=\s*")] private static partial Regex Discarded();
    [GeneratedRegex(@"\{[^}]*\}")] private static partial Regex Hole();
    [GeneratedRegex(@"\w!?\.\w|\w\(|\w\[| \?\?? | \+ |==|=>|^@|^[A-Za-z]*[a-z][A-Z]\w*$")] private static partial Regex Code();
    [GeneratedRegex(@"^(?:«([^»]*)»|""([^""]*)"")$")] private static partial Regex Written();
    [GeneratedRegex(@"^\S+ switch (?:«([^»]+)»(?: \| )?)+$")] private static partial Regex Switched();
    [GeneratedRegex(@"\? «([^»]+)» : «([^»]+)»$")] private static partial Regex Alternatives();
}
