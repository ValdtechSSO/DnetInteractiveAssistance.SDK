using System.Text.Json;
using FunctionalMap;
using InteractiveAssistance.Agent;

namespace AssistanceEval;

internal sealed record MapLabels(string Note, IReadOnlyList<string> Targets, IReadOnlyList<EffectLabel> Effects, IReadOnlyList<FeatureLabel> Features);
internal sealed record EffectLabel(string Target, string Effect, Certainty Certainty, string? Why = null);
internal sealed record FeatureLabel(string Id, IReadOnlyList<string> Steps);

/// <summary>Compara un mapa generado con lo que una persona etiquetó leyendo el código.</summary>
internal static class MapEval
{
    private static readonly HashSet<EdgeKind> Effects = [EdgeKind.NavigatesTo, EdgeKind.OpensScope, EdgeKind.CallsEndpoint, EdgeKind.ExposesAction];

    public static int Run(string labelsFile, string mapFile)
    {
        var labels = JsonSerializer.Deserialize(File.ReadAllText(labelsFile), EvalJson.Default.MapLabels)!;
        var map = MapSerializer.Read(File.ReadAllText(mapFile));
        const string Prefix = "target:";
        var targets = map.Nodes.Where(n => n.Kind == NodeKind.UiTarget).Select(n => n.Id[Prefix.Length..]).ToList();
        var wrong = Compare("Controles", labels.Targets, targets);

        var found = targets.SelectMany(t => Reach(map, Prefix + t).Select(e => (Target: t, Effect: e.Key, Certainty: e.Value))).ToList();
        wrong += Compare("Efectos", labels.Effects.Select(e => $"{e.Target} → {e.Effect}"), found.Select(e => $"{e.Target} → {e.Effect}"));
        foreach (var label in labels.Effects)
            if (found.FirstOrDefault(f => f.Target == label.Target && f.Effect == label.Effect) is { Target: not null } match && match.Certainty != label.Certainty)
            {
                if (match.Certainty < label.Certainty) wrong++;
                Console.WriteLine($"  Certeza distinta: {label.Target} → {label.Effect}: {match.Certainty}, y debería ser {label.Certainty}");
            }
        Console.WriteLine($"Relaciones sin resolver: {map.Edges.Count(e => e.Certainty == Certainty.Unresolved)}/{map.Edges.Count}. Condicionales: {map.Edges.Count(e => e.Certainty == Certainty.Conditional)}/{map.Edges.Count}.");

        wrong += Compare("Funcionalidades", labels.Features.Select(f => f.Id), map.Features.Select(f => f.Feature.Id));
        foreach (var label in labels.Features)
            if (map.Features.FirstOrDefault(f => f.Feature.Id == label.Id) is { } feature)
            {
                var steps = feature.Feature.Steps;
                var unsupported = steps.Count(s => !feature.StepEvidence.TryGetValue(s.Id, out var e) || e.Count == 0);
                var same = label.Steps.SequenceEqual(steps.Select(s => $"{s.Target.Scope}/{s.Target.Id}"));
                Console.WriteLine($"{label.Id}: pasos {(same ? "completos y en orden" : "DISTINTOS de los etiquetados")}. Observados en una prueba: {steps.Count(s => s.Status == EvidenceStatus.Verified)}/{steps.Count}. Solo declarados: {steps.Count(s => s.Status == EvidenceStatus.Declared)}. Sin evidencia: {unsupported}.");
                if (!same || unsupported > 0) wrong++;
            }
        // Que falte algo es cobertura; afirmar algo falso, o como seguro lo que es condicional, es un error.
        return wrong == 0 ? 0 : 1;
    }

    /// <summary>Devuelve cuántas cosas afirma el mapa que no son ciertas.</summary>
    private static int Compare(string name, IEnumerable<string> expected, IEnumerable<string> found)
    {
        var (e, f) = (expected.ToHashSet(StringComparer.Ordinal), found.ToHashSet(StringComparer.Ordinal));
        Console.WriteLine($"{name}: encuentra {e.Intersect(f).Count()}/{e.Count}; de lo que da, {f.Intersect(e).Count()}/{f.Count} es correcto.");
        foreach (var x in e.Except(f)) Console.WriteLine("  Falta: " + x);
        foreach (var x in f.Except(e)) Console.WriteLine("  Sobra: " + x);
        return f.Except(e).Count();
    }

    /// <summary>Efectos alcanzables y la peor certeza del mejor camino.</summary>
    private static Dictionary<string, Certainty> Reach(MapDocument map, string target)
    {
        var effects = new Dictionary<string, Certainty>(StringComparer.Ordinal);
        var best = new Dictionary<string, Certainty>(StringComparer.Ordinal) { [target] = Certainty.Static };
        var pending = new Queue<string>([target]);
        while (pending.TryDequeue(out var current))
            foreach (var edge in map.Edges.Where(e => e.From == current))
            {
                var certainty = (Certainty)Math.Max((int)best[current], (int)edge.Certainty);
                if (Effects.Contains(edge.Kind)) effects[edge.To] = effects.TryGetValue(edge.To, out var known) && known < certainty ? known : certainty;
                else if (edge.Kind is EdgeKind.BindsEvent or EdgeKind.Calls && (!best.TryGetValue(edge.To, out var before) || certainty < before))
                {
                    best[edge.To] = certainty;
                    pending.Enqueue(edge.To);
                }
            }
        return effects;
    }
}
