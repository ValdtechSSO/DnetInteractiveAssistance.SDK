using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FunctionalMap;

/// <summary>Explicación de una parte de la aplicación. La redacta un modelo o una persona a partir de la superficie; cada paso señala una acción que existe de verdad.</summary>
public sealed record GuideDocument
{
    public const int CurrentSchema = 1;
    public int SchemaVersion { get; init; } = CurrentSchema;
    public string Locale { get; init; } = "es-ES";
    public required string AppId { get; init; }
    /// <summary>Pantallas que explica: todas sus acciones tienen que aparecer.</summary>
    public required IReadOnlyList<string> Views { get; init; }
    public required IReadOnlyList<GuideTask> Tasks { get; init; }
    public IReadOnlyList<GuideTopic> Topics { get; init; } = [];
    /// <summary>Cómo se llama en el menú cada dirección donde empieza una tarea.</summary>
    public IReadOnlyDictionary<string, string> Places { get; init; } = new Dictionary<string, string>();
    /// <summary>Negativas y errores comunes a todas las tareas.</summary>
    public IReadOnlyList<GuideProblem> Problems { get; init; } = [];
    public IReadOnlyList<GuideOmission> Omitted { get; init; } = [];
}

/// <summary>Algo que una persona quiere conseguir, con los pasos para hacerlo.</summary>
/// <param name="Goal">Para qué sirve y cuándo conviene.</param>
/// <param name="Policy">Permiso que exige el servidor.</param>
/// <param name="Result">Qué ha cambiado al terminar y qué viene después.</param>
/// <param name="Area">De qué trata, para el usuario. Sin ella, el nombre en el menú de la pantalla donde empieza.</param>
public sealed record GuideTask(string Id, string Title, IReadOnlyList<string> Aliases, string Goal, IReadOnlyList<GuideStep> Steps, string Result, string? Policy = null, IReadOnlyList<GuideProblem>? Problems = null, string? Area = null);

/// <summary>Un paso.</summary>
/// <param name="Action">Acción de la superficie.</param>
/// <param name="Explain">Qué hacer y por qué.</param>
/// <param name="When">En qué caso existe este control. Sin él, el paso siempre hace falta; con él, se salta si el control no está.</param>
/// <param name="Disabled">Por qué puede estar desactivado y qué falta.</param>
/// <param name="Optional">El usuario puede pasar al siguiente sin hacerlo.</param>
/// <param name="RepeatFrom">Al usar este control se vuelve al paso con ese <paramref name="Id"/>: "añadir otro".</param>
/// <param name="Option">Opción concreta que hay que elegir en <paramref name="Action"/>: una pestaña o una entrada de una lista.</param>
/// <param name="DropOn">Zona donde se suelta lo que se arrastra desde <paramref name="Action"/>.</param>
public sealed record GuideStep(string Action, string Explain, string? Id = null, string? When = null, string? Disabled = null, bool Optional = false, string? RepeatFrom = null, string? DropOn = null, string? Option = null)
{
    /// <summary>Este paso también puede ser una entrada directa al procedimiento.</summary>
    public bool CanIntroduce { get; init; }
    /// <summary>Identificador de control independiente del rótulo extraído.</summary>
    public string? ControlId { get; init; }
    /// <summary>Identificador estable de la opción, separado de su traducción.</summary>
    public string? OptionId { get; init; }
}

/// <summary>Respuesta a una duda que no es un procedimiento: qué es algo, qué diferencia hay, por qué funciona así.</summary>
/// <param name="Area">De qué trata, como en las tareas.</param>
public sealed record GuideTopic(string Id, string Title, IReadOnlyList<string> Aliases, string Text, IReadOnlyList<string>? Actions = null, string? Area = null);

/// <summary>Mensaje de rechazo y cómo se resuelve.</summary>
/// <param name="Message">Parte del texto o del código que da la aplicación.</param>
public sealed record GuideProblem(string Message, string Explain);

/// <summary>Acción que no se explica, con el motivo.</summary>
public sealed record GuideOmission(string Action, string Reason);

/// <summary>Qué parte de lo que se puede hacer está explicada.</summary>
/// <param name="Errors">Afirmaciones que el código no respalda. Con alguna, la guía no se puede usar.</param>
/// <param name="Missing">Lo que existe y nadie explica.</param>
public sealed record GuideCoverage(int Actions, int Explained, int Omitted, int Refusals, int RefusalsExplained, IReadOnlyList<string> Errors, IReadOnlyList<string> Missing);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(GuideDocument))]
internal sealed partial class GuideJson : JsonSerializerContext;

public static class GuideSerializer
{
    public static GuideDocument Read(string json)
    {
        var guide = JsonSerializer.Deserialize(json, GuideJson.Default.GuideDocument) ?? throw new JsonException("Empty guide.");
        if (guide.SchemaVersion != GuideDocument.CurrentSchema) throw new JsonException($"Unsupported guide schema {guide.SchemaVersion}.");
        // El serializador generado deja a null lo que falta, aunque la propiedad tenga un valor inicial.
        return guide with { Topics = guide.Topics ?? [], Places = guide.Places ?? new Dictionary<string, string>(), Problems = guide.Problems ?? [], Omitted = guide.Omitted ?? [] };
    }
}

/// <summary>Contrasta una guía con la superficie: ni puede afirmar algo que no existe ni callar algo que existe.</summary>
public static partial class GuideChecker
{
    /// <param name="texts">Textos de la aplicación, para comprobar que las opciones existen.</param>
    public static GuideCoverage Check(GuideDocument guide, SurfaceDocument surface, IReadOnlyCollection<string>? texts = null)
        => CheckWithAccess(guide, surface, null, texts);

    /// <summary>El host puede exigir un permiso al abrir una guía, incluso si solo consulta datos.
    /// El llamador debe obtener esas reglas del host, nunca de la guía que se está comprobando.</summary>
    public static GuideCoverage CheckWithAccess(GuideDocument guide, SurfaceDocument surface,
        IReadOnlyDictionary<string, string>? hostPolicies, IReadOnlyCollection<string>? texts = null)
        => CheckWithAccess(guide, surface, hostPolicies, texts, null);

    /// <summary>El host puede resolver las llamadas de un componente compartido según el paso que lo abrió.
    /// Solo se admiten datos verificados fuera de la guía. Sin evidencia se mantienen las llamadas extraídas.</summary>
    public static GuideCoverage CheckWithAccess(GuideDocument guide, SurfaceDocument surface,
        IReadOnlyDictionary<string, string>? hostPolicies, IReadOnlyCollection<string>? texts,
        Func<GuideTask, int, IReadOnlyList<string>?>? resolveCalls)
    {
        var (errors, missing) = (new List<string>(), new List<string>());
        var actions = surface.Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var views = surface.Views.ToDictionary(v => v.Name, StringComparer.Ordinal);
        if (guide.AppId != surface.AppId) errors.Add($"La guía es de «{guide.AppId}» y la superficie de «{surface.AppId}».");
        foreach (var view in guide.Views.Where(v => !views.ContainsKey(v))) errors.Add($"No existe la pantalla {view}.");
        foreach (var (route, place) in guide.Places)
            if (!(surface.Links ?? new Dictionary<string, IReadOnlyList<string>>()).TryGetValue(route, out var labels)) missing.Add($"No se ha podido comprobar que {route} se llame «{place}» en el menú.");
            else if (!labels.Contains(place, StringComparer.Ordinal)) errors.Add($"{route} no se llama «{place}» en la aplicación, sino {string.Join(" o ", labels.Select(l => $"«{l}»"))}.");
        foreach (var id in guide.Tasks.Select(t => t.Id).Concat(guide.Topics.Select(t => t.Id)).GroupBy(i => i, StringComparer.Ordinal).Where(g => g.Count() > 1)) errors.Add($"Identificador repetido: {id.Key}.");

        var said = new HashSet<string>(StringComparer.Ordinal);
        var refusals = new HashSet<string>(StringComparer.Ordinal);
        var unexplained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var topic in guide.Topics) foreach (var action in topic.Actions ?? []) Known(action, topic.Id);
        foreach (var omission in guide.Omitted) Known(omission.Action, "omitidas");
        foreach (var task in guide.Tasks)
        {
            var at = new HashSet<string>(StringComparer.Ordinal);
            var openedBy = new Dictionary<string, SurfaceAction>(StringComparer.Ordinal);
            var policies = new HashSet<string>(StringComparer.Ordinal);
            var skippable = new HashSet<string>(StringComparer.Ordinal);
            if (task.Steps.Count == 0) errors.Add($"{task.Id}: no tiene pasos.");
            for (var i = 0; i < task.Steps.Count; i++)
            {
                var step = task.Steps[i];
                var where = $"{task.Id}, paso {i + 1}";
                if (!Known(step.Action, where)) continue;
                if (step.DropOn is { } zone && Known(zone, where) && actions[zone].Kind != "drop") errors.Add($"{where}: en {zone} no se puede soltar nada.");
                var action = actions[step.Action];
                if (step.Option is { } option && texts is not null && !texts.Contains(option)) errors.Add($"{where}: la aplicación no tiene ningún texto «{option}».");
                if (step.Option is not null && action.Element is ("DnetSelect" or "DnetAutocomplete" or "select")) errors.Add($"{where}: la lista de {step.Action} está plegada y sus opciones no se pueden señalar: dilo en el texto, sin «option».");
                // Se llega a la pantalla porque ya se está en ella, está dentro de otra visible o la abre un paso anterior.
                if (at.Count == 0) at.UnionWith(Inside(action.View));
                else if (!at.Contains(action.View)) errors.Add($"{where}: ningún paso anterior lleva a {action.View}.");
                // Lo que abre un paso que se puede saltar puede no estar: hay que decir cuándo aparece.
                if (skippable.Contains(action.View) && !step.Optional && step.When is null) errors.Add($"{where}: {action.View} solo se abre si se hace un paso opcional, y no se dice.");
                foreach (var tab in Tabs(action.View, openedBy))
                    if (!task.Steps.Take(i).Any(s => s.Action == tab.Id)) errors.Add($"{where}: {action.View} solo se ve al elegirla en {tab.Id}, y ningún paso anterior lo hace.");
                foreach (var page in surface.Views.Where(v => action.Effects.Navigates.Any(n => v.Routes.Any(r => GuideCompiler.SameRoute(r, n))))) at.UnionWith(Inside(page.Name));
                foreach (var opened in action.Effects.Opens)
                {
                    at.UnionWith(Inside(opened));
                    if (step.Optional && !openedBy.ContainsKey(opened)) skippable.Add(opened);
                    else if (!step.Optional) skippable.Remove(opened);
                    openedBy[opened] = action;
                }
                if (step.RepeatFrom is { } from && !task.Steps.Take(i + 1).Any(s => s.Id == from)) errors.Add($"{where}: vuelve a «{from}», que no es un paso anterior.");
                if (step.When is null && action.Conditions.Any(c => !Waiting().IsMatch(c.Expression))) errors.Add($"{where}: {step.Action} solo aparece si {string.Join(" y ", action.Conditions.Where(c => !Waiting().IsMatch(c.Expression)).Select(c => (c.Holds ? "" : "no ") + c.Expression))}, y no se dice.");
                if (step.Disabled is null && action.DisabledWhen is { } off && Reasons(off)) errors.Add($"{where}: {step.Action} se desactiva con {off}, y no se dice.");
                // Un panel compartido ("indica el motivo") llama a lo de todos sus usos: aquí solo cuenta el de quien lo abrió.
                var resolved = resolveCalls?.Invoke(task, i);
                var calls = Writes(resolved ?? action.Effects.Calls);
                if (resolved is null && openedBy.TryGetValue(action.View, out var opener) && Writes(opener.Effects.Calls).Where(o => calls.Any(c => Same(c, o))).ToList() is { Count: > 0 } own) calls = own;
                foreach (var call in calls)
                {
                    var candidates = surface.Endpoints.Where(e => string.Equals(e.Id, call, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (candidates.Count == 0) candidates = [.. surface.Endpoints.Where(e => Same(e.Id, call))];
                    if (candidates.Count > 1) missing.Add($"{where}: no se sabe cuál de estas operaciones hace {step.Action}: {string.Join(", ", candidates.Select(e => e.Id))}.");
                    if (candidates is not [var endpoint]) continue;
                    policies.UnionWith(endpoint.Policies);
                    if (task.Policy is null && endpoint.Policies.Any(p => p != "sesión iniciada")) errors.Add($"{where}: {endpoint.Id} exige {string.Join(", ", endpoint.Policies)}, y la tarea no lo dice.");
                    foreach (var refusal in endpoint.Refusals.Where(r => !Technical().IsMatch(r)))
                    {
                        refusals.Add($"{task.Id}|{refusal}");
                        if (!(task.Problems ?? []).Concat(guide.Problems).Any(p => refusal.Contains(p.Message, StringComparison.OrdinalIgnoreCase))) unexplained.Add($"{task.Id}: el servidor puede responder «{refusal}» ({endpoint.Id}).");
                    }
                }
            }
            // Una comprobación de lectura puede justificar el acceso sin convertirla en escritura.
            foreach (var call in task.Steps.SelectMany((step, index) => actions.TryGetValue(step.Action, out var a)
                ? resolveCalls?.Invoke(task, index) ?? a.Effects.Calls : Array.Empty<string>()).Where(c => c.StartsWith("GET ", StringComparison.Ordinal)).Distinct())
            {
                var read = surface.Endpoints.Where(e => string.Equals(e.Id, call, StringComparison.OrdinalIgnoreCase)).ToList();
                if (read is [var endpoint]) policies.UnionWith(endpoint.Policies);
            }
            if (hostPolicies != null && hostPolicies.TryGetValue(task.Id, out var gate))
            {
                if (task.Policy != gate) errors.Add($"{task.Id}: el acceso a la guía exige {gate}.");
                policies.Add(gate);
            }
            if (task.Policy is { } policy && !policies.Contains(policy)) errors.Add($"{task.Id}: ninguna de sus operaciones exige {policy}{(policies.Count > 0 ? ", sino " + string.Join(", ", policies.Order(StringComparer.Ordinal)) : "")}.");
        }
        var scope = guide.Views.SelectMany(v => surface.Actions.Where(a => a.View == v)).ToList();
        var omitted = guide.Omitted.Select(o => o.Action).ToHashSet(StringComparer.Ordinal);
        missing.AddRange(scope.Where(a => !said.Contains(a.Id)).Select(a => $"{a.Id} «{a.Label}»"));
        missing.AddRange(unexplained.Order(StringComparer.Ordinal));
        return new(scope.Count, scope.Count(a => said.Contains(a.Id) && !omitted.Contains(a.Id)), scope.Count(a => omitted.Contains(a.Id)), refusals.Count, refusals.Count - unexplained.Count, errors, missing);

        bool Known(string action, string where)
        {
            if (actions.ContainsKey(action)) { said.Add(action); return true; }
            errors.Add($"{where}: no existe la acción {action}.");
            return false;
        }

        // Las pestañas que hay que elegir para que una pantalla se dibuje dentro de otra.
        IEnumerable<SurfaceAction> Tabs(string view, Dictionary<string, SurfaceAction> openedBy)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<string>([view]);
            while (pending.TryDequeue(out var inner))
            {
                if (!seen.Add(inner) || openedBy.ContainsKey(inner)) continue;
                foreach (var outer in views.GetValueOrDefault(inner)?.ShownIn ?? [])
                {
                    pending.Enqueue(outer);
                    var drawn = surface.Actions.Where(a => a.View == outer && a.Kind == "component" && a.Element == inner).ToList();
                    foreach (var tab in surface.Actions.Where(a => a.View == outer && a.Kind == "choose" && a.Binding is not null))
                        if (drawn.Count > 0 && drawn.All(d => d.Conditions.Any(c => c.Holds && c.Expression.StartsWith(tab.Binding + ".Value ==", StringComparison.Ordinal)))) yield return tab;
                }
            }
        }

        // Una pantalla, las que contiene, las que la contienen y lo que se abre solo al entrar.
        HashSet<string> Inside(string view)
        {
            var found = new HashSet<string>(StringComparer.Ordinal) { view };
            var pending = new Queue<string>([view]);
            while (pending.TryDequeue(out var next))
                foreach (var other in surface.Views.Where(v => v.ShownIn.Contains(next)).Select(v => v.Name))
                    if (found.Add(other)) pending.Enqueue(other);
            for (var parents = new Queue<string>(views.GetValueOrDefault(view)?.ShownIn ?? []); parents.TryDequeue(out var parent);)
                if (found.Add(parent)) foreach (var up in views.GetValueOrDefault(parent)?.ShownIn ?? []) parents.Enqueue(up);
            // Si solo puede estar en un sitio, se ve también lo que tiene al lado.
            for (var only = views.GetValueOrDefault(view); only?.ShownIn is [var place]; only = views.GetValueOrDefault(place)) pending.Enqueue(place);
            while (pending.TryDequeue(out var next))
                foreach (var other in surface.Views.Where(v => v.ShownIn.Contains(next)).Select(v => v.Name))
                    if (found.Add(other)) pending.Enqueue(other);
            return found;
        }
    }

    // Que algo no se vea mientras carga no es una condición que haya que explicar.
    [GeneratedRegex(@"^\(?!?\w*[lL]oad(ed|ing)\w*\.Value\)?(\s*&&.*)?$")] private static partial Regex Waiting();
    // Fallos de programación y respuestas sin texto: a una persona solo le llegan como "algo ha ido mal".
    [GeneratedRegex(@"^((InvalidOperation|Argument\w*|Json|UnauthorizedAccess|)Exception\b|\w+Exception$|(Problem|BadRequest|Forbid|NotFound)$|BadRequest: https?://)")] private static partial Regex Technical();
    [GeneratedRegex(@"^\s*!?(saving|busy|loading|changing|sending|working)\.Value\s*$|^\s*(true|false)\s*$")] private static partial Regex Busy();

    // Una parte variable de la dirección ("{}") vale por cualquier otra.
    private static bool Same(string a, string b)
    {
        var (x, y) = (a.Split('/'), b.Split('/'));
        return x.Length == y.Length && x.Zip(y).All(p => p.First == "{}" || p.Second == "{}" || string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> Writes(IReadOnlyList<string> calls) => [.. calls.Where(c => !c.StartsWith("GET ", StringComparison.Ordinal))];

    private static bool Reasons(string expression) => expression.Split("||").Any(part => !Busy().IsMatch(part));
}
