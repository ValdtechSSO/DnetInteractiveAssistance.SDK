using System.Text.Json;
using System.Text.Json.Serialization;
using InteractiveAssistance.Agent;

namespace FunctionalMap;

/// <summary>Build exacto que describe un mapa. Dos mapas con distinta huella nunca se mezclan.</summary>
/// <param name="Fingerprint">Huella de fuentes, plantillas, código generado, símbolos de compilación y referencias.</param>
public sealed record BuildIdentity(string AppId, string AppVersion, string SourceRevision, string TargetFramework, string Fingerprint);

public enum NodeKind { View, Scope, Route, UiTarget, Handler, Endpoint, RegisteredAction }

public enum EdgeKind { Renders, Contains, ProvidesScope, BindsEvent, Calls, Constructs, NavigatesTo, OpensScope, CallsEndpoint, ExposesAction }

/// <summary>Certeza de una relación. Una llamada bajo una condición no afirma que la condición se cumpla.</summary>
public enum Certainty { Static, Conditional, Unresolved }

/// <summary>Procedencia de un hecho. La ubicación es evidencia de una revisión, no una identidad.</summary>
/// <param name="Quality">SourceCSharp, ExactToken, ExactRegion, Partial, Unmapped o Unsupported.</param>
public sealed record Evidence(string Id, string Extractor, string File, int Line, int Column, string FileSha256, string Quality);

public sealed record GraphNode(string Id, NodeKind Kind, string Name, IReadOnlyDictionary<string, string> Metadata, IReadOnlyList<string> Evidence);

public sealed record GraphEdge(string From, string To, EdgeKind Kind, Certainty Certainty, IReadOnlyList<string> Evidence);

public enum TagStatus
{
    /// <summary>Tiene identidad.</summary>
    AlreadyTagged,
    /// <summary>Se puede etiquetar con un cambio localizado.</summary>
    Taggable,
    /// <summary>Falta el ámbito de la pantalla o la ubicación no es inequívoca.</summary>
    NeedsReview,
    /// <summary>Se repite por elemento: necesita referencia de instancia.</summary>
    Dynamic,
    /// <summary>El componente aún no admite identidad.</summary>
    Unsupported,
}

/// <summary>Control relevante encontrado en el código, tenga o no identidad.</summary>
/// <param name="Anchor">Referencia técnica determinista. No depende de etiquetas, texto ni número de línea.</param>
public sealed record UiCandidate(string Anchor, string View, string? Scope, string Component, string? TargetId, string? ProposedId, string? Handler, TagStatus Status, string? Reason, string File, int Line, int Column);

/// <summary>Funcionalidad del catálogo con las evidencias de cada paso.</summary>
/// <param name="Interpretation">Textos que añadió un modelo, si se usó.</param>
public sealed record MapFeature(ProductFeature Feature, IReadOnlyDictionary<string, IReadOnlyList<string>> StepEvidence, FeatureInterpretation? Interpretation = null);

/// <summary>Procedencia de los textos redactados por un modelo. Nunca respalda un paso, un permiso ni un impacto.</summary>
/// <param name="Model">Modelo que respondió.</param>
/// <param name="PromptVersion">Versión de instrucciones y esquema.</param>
/// <param name="InputHash">Huella de todo lo que se le envió: si no cambia, se reutiliza la respuesta.</param>
/// <param name="Evidence">Nodos del mapa en los que se apoya.</param>
/// <param name="Uncertainties">Lo que el modelo no pudo deducir, para quien revisa.</param>
public sealed record FeatureInterpretation(string Model, string PromptVersion, string InputHash, string Description, IReadOnlyList<string> Aliases, IReadOnlyList<string> Evidence, IReadOnlyList<string> Uncertainties);

/// <summary>Resultado de recorrer un procedimiento en una aplicación aislada.</summary>
public sealed record VerificationRun(string FeatureId, string Scenario, DateTimeOffset At, bool Completed, IReadOnlyDictionary<string, bool> Steps, string? Problem);

/// <summary>Identifica el archivo exacto que acompaña a esta revisión de la guía.</summary>
public sealed record ControlManifest(string Locale, string Sha256);

/// <summary>Mapa completo de un build.</summary>
public sealed record MapDocument
{
    public const int CurrentSchema = 1;
    public int SchemaVersion { get; init; } = CurrentSchema;
    public ControlManifest? Controls { get; init; }
    public required BuildIdentity Build { get; init; }
    public required IReadOnlyList<Evidence> Evidence { get; init; }
    public required IReadOnlyList<GraphNode> Nodes { get; init; }
    public required IReadOnlyList<GraphEdge> Edges { get; init; }
    public required IReadOnlyList<UiCandidate> Inventory { get; init; }
    public required IReadOnlyList<MapFeature> Features { get; init; }
    public IReadOnlyList<VerificationRun> Verifications { get; init; } = [];
    /// <summary>Contradicciones que impiden publicar.</summary>
    public required IReadOnlyList<string> Problems { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(MapDocument))]
public sealed partial class MapJson : JsonSerializerContext;

public static class MapSerializer
{
    public static string Write(MapDocument map) => JsonSerializer.Serialize(map, MapJson.Default.MapDocument) + "\n";

    public static MapDocument Read(string json)
    {
        var map = JsonSerializer.Deserialize(json, MapJson.Default.MapDocument) ?? throw new JsonException("Empty map.");
        if (map.SchemaVersion != MapDocument.CurrentSchema) throw new JsonException($"Unsupported map schema {map.SchemaVersion}.");
        MapValidator.ThrowIfInvalid(map);
        return map;
    }
}

/// <summary>Integridad del mapa: nada puede referirse a algo que el análisis no encontró.</summary>
public static class MapValidator
{
    public static IReadOnlyList<string> Validate(MapDocument map)
    {
        var problems = new List<string>();
        var evidence = map.Evidence.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        foreach (var node in map.Nodes)
        {
            if (!nodes.TryAdd(node.Id, node)) problems.Add($"Duplicate node {node.Id}");
            if (node.Evidence.Count == 0 || !node.Evidence.All(evidence.Contains)) problems.Add($"Node {node.Id} has no valid evidence");
        }
        foreach (var edge in map.Edges)
            if (!nodes.ContainsKey(edge.From) || !nodes.ContainsKey(edge.To) || edge.Evidence.Count == 0 || !edge.Evidence.All(evidence.Contains))
                problems.Add($"Edge {edge.From} {edge.Kind} {edge.To} is not supported by the graph");
        foreach (var (feature, stepEvidence) in map.Features.Select(f => (f.Feature, f.StepEvidence)))
            foreach (var step in feature.Steps)
            {
                if (!nodes.ContainsKey(NodeIds.Target(step.Target.Scope, step.Target.Id))) problems.Add($"Step {feature.Id}/{step.Id} points at an unknown target");
                if (step.Completion.ScopeActive is { } scope && !nodes.ContainsKey(NodeIds.Scope(scope))) problems.Add($"Step {feature.Id}/{step.Id} expects an unknown scope");
                if (step.Completion.RouteActive is { } route && !nodes.Values.Any(n => n.Kind == NodeKind.Route && n.Metadata.GetValueOrDefault("routeId") == route)) problems.Add($"Step {feature.Id}/{step.Id} expects an unknown route");
                if (!stepEvidence.TryGetValue(step.Id, out var refs) || refs.Count == 0 || !refs.All(evidence.Contains)) problems.Add($"Step {feature.Id}/{step.Id} has no valid evidence");
                if (step.Status == EvidenceStatus.Verified && !map.Verifications.Any(v => v.FeatureId == feature.Id && v.Steps.GetValueOrDefault(step.Id))) problems.Add($"Step {feature.Id}/{step.Id} claims a verification that did not run");
            }
        foreach (var f in map.Features)
        {
            if (f.Feature.Description != f.Interpretation?.Description) problems.Add($"Feature {f.Feature.Id} has a description without provenance");
            if (f.Interpretation is { } i && (i.Evidence.Count == 0 || !i.Evidence.All(nodes.ContainsKey))) problems.Add($"Interpretation of {f.Feature.Id} is not supported by the graph");
        }
        if (map.Features.GroupBy(f => f.Feature.Id).Any(g => g.Count() > 1)) problems.Add("Duplicate feature id");
        return problems;
    }

    public static void ThrowIfInvalid(MapDocument map)
    {
        if (Validate(map) is { Count: > 0 } problems) throw new JsonException("Invalid map: " + string.Join("; ", problems.Take(5)));
    }
}

/// <summary>Formato de los identificadores de nodo.</summary>
public static class NodeIds
{
    public static string View(string type) => "view:" + type;
    public static string Scope(string scope) => "scope:" + scope;
    public static string Route(string path) => "route:" + path;
    public static string Target(string scope, string id) => $"target:{scope}/{id}";
    public static string Handler(string symbol) => "handler:" + symbol;
    public static string Endpoint(string verb, string path) => $"endpoint:{verb} {path}";
    public static string Action(string id) => "action:" + id;
}
