using InteractiveAssistance.Agent;

namespace FunctionalMap;

/// <summary>Vincula una variante con el paso y su evidencia dentro de la revisión suministrada por el almacén.</summary>
public static class GuideCatalogCompiler
{
    public static GuideCatalog Compile(MapDocument map, string snapshot, string locale, IReadOnlySet<(string Feature, string Step, string Node)>? stored = null)
    {
        if (map.Controls is { } controls && controls.Locale != locale)
            throw new InvalidOperationException("The selected guide belongs to another locale.");
        var features = map.Features.ToDictionary(f => f.Feature.Id, StringComparer.Ordinal);
        var evidence = map.Evidence.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var targets = map.Nodes.Where(n => n.Kind == NodeKind.UiTarget).ToDictionary(n => n.Id, StringComparer.Ordinal);
        return GuideCatalog.Compile(snapshot, locale, map.Features.Select(f => f.Feature), (feature, step) =>
            (stored is null || stored.Contains((feature.Id, step.Id, NodeIds.Target(step.Target.Scope, step.Target.Id)))) &&
            features[feature.Id].StepEvidence.TryGetValue(step.Id, out var refs) && refs.Count > 0 && refs.All(evidence.Contains) &&
            targets.TryGetValue(NodeIds.Target(step.Target.Scope, step.Target.Id), out var node) && node.Evidence.Any(evidence.Contains));
    }
}
