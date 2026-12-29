using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;

namespace FunctionalMap.Analyzer;

/// <summary>
/// Agrupa el grafo en funcionalidades a partir de puntos de entrada: un control que abre una pantalla con campos o acciones. Es el
/// intérprete determinista; <see cref="FeatureInterpreter"/> solo añade textos, nunca objetivos ni relaciones.
/// </summary>
internal static class FeatureBuilder
{
    // Verbo del identificador → infinitivo del título y sinónimos con los que se pregunta.
    private static readonly Dictionary<string, (string Title, string[] Synonyms)> Verbs = new(StringComparer.Ordinal)
    {
        ["create"] = ("Crear", ["añadir", "dar alta", "nuevo", "registrar"]), ["add"] = ("Añadir", ["crear", "nuevo"]), ["edit"] = ("Editar", ["modificar", "cambiar"]), ["update"] = ("Actualizar", ["editar", "modificar"]),
        ["delete"] = ("Eliminar", ["borrar", "quitar"]), ["import"] = ("Importar", ["cargar", "subir"]), ["export"] = ("Exportar", ["descargar"]), ["search"] = ("Buscar", ["encontrar", "filtrar"]),
    };

    private static readonly HashSet<string> LabelNoise = new(StringComparer.OrdinalIgnoreCase) { "nuevo", "nueva", "añadir", "crear", "editar", "eliminar", "borrar", "importar", "exportar", "buscar", "un", "una", "el", "la" };

    /// <summary>Pantalla de un recorrido y el control que la abre.</summary>
    private sealed record Screen(TargetSite Opener, string Scope, List<TargetSite> Inside);

    public static IReadOnlyList<MapFeature> Build(Extraction x)
    {
        var features = new List<MapFeature>();
        var nodes = x.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var openings = x.Targets.SelectMany(t => Opens(x, t).Select(s => (Entry: t, Scope: s))).ToList();
        var dialogs = openings.Select(o => o.Scope).ToHashSet(StringComparer.Ordinal);
        var continued = new HashSet<string>(StringComparer.Ordinal);
        // Primero lo que se abre desde una pantalla normal: lo que se abre desde un diálogo suele ser su continuación.
        foreach (var (entry, opened) in openings.OrderBy(o => dialogs.Contains(o.Entry.Scope)))
        {
            if (continued.Contains(entry.Node)) continue;
            var screens = Follow(x, entry, opened);
            var id = SharedId(screens);
            if (id.Length == 0 || features.Any(f => f.Feature.Id == id)) continue;
            // Un control que se repite no se puede señalar sin elegir por el usuario: se señala la lista que lo contiene, si se sabe cuál es.
            var list = entry.Repeated ? x.Targets.Where(t => t.View == entry.View && t.Component == "BlgGrid").ToList() : [];
            if (entry.Repeated && list.Count != 1) continue;
            continued.UnionWith(screens.Skip(1).Select(s => s.Opener.Node));
            features.Add(Describe(x, nodes, id, screens, list.FirstOrDefault()));
        }
        return [.. features.OrderBy(f => f.Feature.Id, StringComparer.Ordinal)];
    }

    /// <summary>Pantallas que se abren una desde otra y comparten identificador.</summary>
    private static List<Screen> Follow(Extraction x, TargetSite entry, string opened)
    {
        List<TargetSite> Inside(string scope) => [.. x.Targets.Where(t => t.Scope == scope).OrderBy(t => t.Order)];
        var screens = new List<Screen> { new(entry, opened, Inside(opened)) };
        while (screens[^1].Inside.SelectMany(t => Opens(x, t).Select(s => new Screen(t, s, Inside(s))))
            .FirstOrDefault(next => screens.All(s => s.Scope != next.Scope) && next.Scope != entry.Scope && SharedId([.. screens, next]).Length > 0) is { } more) screens.Add(more);
        return screens;
    }

    private static IEnumerable<string> Opens(Extraction x, TargetSite target) => Reach(x, target.Node, EdgeKind.OpensScope).Select(id => id["scope:".Length..]).Where(s => s != target.Scope);

    // Una pantalla sin controles identificados cuenta por su propio nombre. Los de un subcomponente compartido no llevan el nombre de ninguna.
    private static string SharedId(IReadOnlyList<Screen> screens) => CommonPrefix([screens[0].Opener.Id, .. screens.SelectMany(s => s.Inside.Any(t => !t.Shared) ? s.Inside.Where(t => !t.Shared).Select(t => t.Id) : [s.Scope])]);

    private static MapFeature Describe(Extraction x, Dictionary<string, GraphNode> nodes, string id, List<Screen> screens, TargetSite? list)
    {
        var entry = screens[0].Opener;
        var steps = new List<ProcedureStep>();
        var support = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        void Add(string stepId, TargetSite target, string text, Condition completion, IEnumerable<string> evidence, string? sample = null)
        {
            steps.Add(new ProcedureStep { Id = stepId, Target = new Target(target.Scope, target.Id), Explanation = text, Completion = completion, SampleKey = sample, Status = EvidenceStatus.Declared });
            support[stepId] = [.. target.Evidence.Concat(evidence).Distinct(StringComparer.Ordinal)];
        }
        List<FactSite> Rules(string scope) => [.. x.Facts.Where(f => f.Scope == scope)];
        IEnumerable<string> Opening(string scope) => x.Edges.Where(e => e.Kind == EdgeKind.OpensScope && e.To == NodeIds.Scope(scope)).SelectMany(e => e.Evidence);
        bool Writes(TargetSite target) => Reach(x, target.Node, EdgeKind.CallsEndpoint).Any(e => !e.StartsWith("endpoint:GET ", StringComparison.Ordinal));

        TargetSite? navigation = null;

        // 1. Llegar a la pantalla: un control que navega a la ruta que la muestra, si esa pantalla comunica su ruta lógica.
        // Si no comunica una ruta lógica, haber llegado es que esté activa.
        if (x.Edges.FirstOrDefault(e => e.Kind == EdgeKind.Renders && e.To == entry.View) is { } route)
        {
            navigation = x.Targets.FirstOrDefault(t => t.View != entry.View && Reach(x, t.Node, EdgeKind.NavigatesTo).Contains(route.From));
            if (navigation is not null) Add("go", navigation, $"Abre «{Text(navigation)}».",
                nodes[entry.View].Metadata.GetValueOrDefault("routeId") is { } routeId ? new() { RouteActive = routeId } : new() { ScopeActive = entry.Scope }, route.Evidence);
        }

        // 2. Abrir la primera pantalla.
        if (list is null) Add("open", entry, $"Pulsa «{Text(entry)}».", new() { ScopeActive = screens[0].Scope }, Opening(screens[0].Scope));
        else Add("open", list, $"En «{Text(list)}», pulsa «{Text(entry)}» en la fila que quieras.", new() { ScopeActive = screens[0].Scope }, entry.Evidence.Concat(Opening(screens[0].Scope)));

        // 3. En cada pantalla, los campos en orden de aparición y el control que lleva a la siguiente, con las reglas que declara la pantalla.
        var review = new List<TargetSite>();
        for (var i = 0; i < screens.Count; i++)
        {
            foreach (var field in screens[i].Inside.Where(IsField))
            {
                var required = field.Field?.Required;
                // Un desplegable suele traer ya un valor, y un campo condicional puede no estar: esperar por ellos podría no terminar nunca.
                if (required == true && (field.Component == "DnetSelect" || field.Conditional)) { review.Add(field); continue; }
                var text = (field.Component is "DnetAutocomplete" ? $"Escribe en «{Text(field)}» y elige una opción de la lista." : $"Completa «{Text(field)}» y sal del campo.") + (required == true ? " Es obligatorio." : "");
                // Un campo que no consta como obligatorio no puede ser un paso que haya que esperar: se explica como dato, no bloquea.
                if (required == true) Add(StepId(field.Id), field, text, new() { Activated = new Target(field.Scope, field.Id) }, field.Field is { } f ? [f.Evidence] : [], x.SampleKeys.GetValueOrDefault((field.Scope, field.Id)));
            }
            if (i + 1 == screens.Count) break;
            var (next, rules) = (screens[i + 1], Rules(screens[i].Scope));
            Add(StepId(next.Opener.Id), next.Opener, string.Join(' ', rules.Select(r => r.Statement).Prepend($"Pulsa «{Text(next.Opener)}».")), new() { ScopeActive = next.Scope }, rules.Select(r => r.Evidence).Concat(Opening(next.Scope)));
        }

        // 4. El botón que envía los datos. Si su pantalla no tiene campos solo confirma lo anterior: la ayuda termina antes y decide el usuario.
        string? closing = null;
        var last = screens[^1];
        if (last.Inside.LastOrDefault(t => t.Component == "DnetButton" && Writes(t)) is { } submit)
        {
            if (last.Inside.Any(IsField)) Add("submit", submit, $"Revisa los datos{(review.Count == 0 ? "" : $", también {string.Join(", ", review.Select(r => $"«{Text(r)}»"))},")} y pulsa «{Text(submit)}» cuando quieras.", new() { Activated = new Target(submit.Scope, submit.Id) }, []);
            else
            {
                var saved = screens.Any(s => Writes(s.Opener)) ? "" : "Todavía no se ha guardado nada. ";
                closing = string.Join(' ', Rules(last.Scope).Select(r => r.Statement).Append($"{saved}Revísalo y, si estás conforme, pulsa tú «{Text(submit)}»: yo termino aquí."));
            }
        }

        var verb = id[(id.LastIndexOf('.') + 1)..];
        // "Nuevo" a secas no dice qué se crea: lo dice la pantalla desde la que se abre.
        string Noun(TargetSite? target) => target is null ? "" : string.Join(' ', Text(target).Split(' ').Where(w => !LabelNoise.Contains(w))).ToLowerInvariant();
        var noun = Noun(entry) is { Length: > 0 } own ? own : Noun(navigation);
        var (title, synonyms) = Verbs.TryGetValue(verb, out var known) && noun.Length > 0 ? ($"{known.Title} {noun}", known.Synonyms) : (Text(entry), []);
        return new MapFeature(new ProductFeature
        {
            Id = id, Title = title, Aliases = [.. synonyms.Select(s => $"{s} {noun}").Append(Text(entry)).Distinct(StringComparer.OrdinalIgnoreCase)], Steps = steps, Closing = closing,
            Facts =
            [
                .. screens.SelectMany(s => s.Inside).Where(t => t.Field is not null).Select(t => new KnowledgeFact(t.Id + ".required", [$"{t.Field!.Label} obligatorio", $"{t.Field.Label} necesario"],
                    t.Field.Required ? $"Sí, «{t.Field.Label}» es obligatorio." : $"El formulario no marca «{t.Field.Label}» como obligatorio.", EvidenceStatus.Declared)),
                .. screens.SelectMany(s => Rules(s.Scope)).Where(r => r.Terms.Count > 0).Select(r => new KnowledgeFact(r.Id, r.Terms, r.Statement, EvidenceStatus.Declared)),
            ],
        }, support);
    }

    private static bool IsField(TargetSite target) => target.Component.StartsWith("DnetInput", StringComparison.Ordinal) || target.Component is "DnetSelect" or "DnetAutocomplete" or "DnetDatePicker" or "DnetTimePicker";

    /// <summary>Destinos de un tipo de arista alcanzables desde un control por su handler y las llamadas propias.</summary>
    internal static HashSet<string> Reach(Extraction x, string from, EdgeKind kind)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal) { from };
        var pending = new Queue<string>(seen);
        while (pending.TryDequeue(out var current))
            foreach (var edge in x.Edges.Where(e => e.From == current))
            {
                if (edge.Kind == kind) found.Add(edge.To);
                if (edge.Kind is EdgeKind.BindsEvent or EdgeKind.Calls && seen.Add(edge.To)) pending.Enqueue(edge.To);
            }
        return found;
    }

    private static string Text(TargetSite target) => target.Label ?? target.Id;
    private static string StepId(string id) => id.Replace('.', '-');

    private static string CommonPrefix(IReadOnlyList<string> ids)
    {
        var parts = ids.Select(i => i.Split('.')).ToList();
        var shared = 0;
        while (parts.All(p => p.Length > shared + 1) && parts.All(p => p[shared] == parts[0][shared])) shared++;
        return string.Join('.', parts[0].Take(shared));
    }
}
