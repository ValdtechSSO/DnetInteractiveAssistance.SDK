using Wire = SemaTrail.Contracts;
using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using static InteractiveAssistance.Host.SemaTrailWire;

namespace InteractiveAssistance.Host;

public sealed partial class AssistanceHost
{
    /// <summary>Comprueba en la preparación del catálogo si un procedimiento admite la proyección pública Guided.</summary>
    public static bool CanProject(ProductFeature feature) => ProtocolLimits.IsValidId(feature.Id + ".guided") &&
        !feature.Adaptive && feature.Steps.Count is > 0 and <= 100 &&
        feature.Steps.Select(s => s.Id).Distinct().Count() == feature.Steps.Count &&
        feature.Steps.All(Consumer.Supported) && !string.IsNullOrWhiteSpace(feature.Title) && feature.Title.Length <= 256;

    private sealed partial class Consumer
    {
        private readonly Dictionary<string, ProductFeature> catalog = new(StringComparer.Ordinal);
        private readonly HashSet<Target> targets = [];
        private readonly HashSet<string> scopes = [];
        private readonly HashSet<(Target, string)> available = [];
        private UiSnapshot? snapshot;
        private ProductFeature? procedure;
        private int firstStep, index;

        private ProductKnowledgeQuery Query(string text) => new(config.AppId, config.BuildId, text, Effective.Capabilities)
            { Locale = config.ResolvePublication is null ? null : "es-ES", Profile = surface!.ProjectionProfile };

        private async Task<bool> LoadCatalogAsync(IReadOnlySet<string> approved)
        {
            var listing = await surface!.ProjectionKnowledge.ListAsync(Query(""), lifetime.Token);
            foreach (var feature in listing.Allowed)
            {
                if (!approved.Contains(feature.Id) || !CanProject(feature) ||
                    feature.RequiredCapability is { } right && !Effective.Capabilities.Contains(right))
                    continue;
                if (!catalog.TryAdd(feature.Id, feature)) return false;
                foreach (var step in feature.Steps)
                {
                    targets.Add(step.Target);
                    scopes.Add(step.Target.Scope);
                    if (step.Completion.ScopeActive is { } scope) scopes.Add(scope);
                }
            }
            return catalog.Count > 0 && targets.Count <= 100 && scopes.Count <= 100;
        }

        // La primera vertical expone solo procedimientos lineales con predicados verificables.
        public static bool Supported(ProcedureStep step)
        {
            var completion = step.Completion;
            return ProtocolLimits.IsValidId(step.Id) && ProtocolLimits.IsValidId(step.Target.Id) &&
                ProtocolLimits.IsValidId(step.Target.Scope) && (step.Target.Instance is null || ProtocolLimits.IsValidId(step.Target.Instance)) &&
                !string.IsNullOrWhiteSpace(step.Explanation) && step.Explanation.Length <= 2000 &&
                step.Condition is null && step.RepeatFrom is null && step.DropOn is null && !step.Optional &&
                completion.AnyActivated is null && completion.Enabled is null && completion.Visible is null &&
                completion.IsValid() && (completion.Activated is null || completion.Activated == step.Target);
        }

        private async Task FindAsync(Wire.FindFeaturesBody m)
        {
            var matches = m.Query is { } text
                ? (await surface!.ProjectionKnowledge.FindAsync(Query(text), lifetime.Token)).Features.Select(f => f.Id).Distinct()
                : catalog.Keys;
            var features = new List<Wire.Feature>();
            foreach (var key in matches)
            {
                if (!catalog.TryGetValue(key, out var feature)) continue;
                features.Add(new(key, feature.Title, Evidence(feature.Steps.Min(s => s.Status)), ProcedureId: key + ".guided"));
            }
            await ReplyAsync(new Wire.FeaturesBody(m.RequestId, handle!, config.MapVersion, [.. features], false));
        }

        private static string Evidence(EvidenceStatus value) => value switch
        {
            EvidenceStatus.Verified => "verified", EvidenceStatus.Declared => "declared", _ => "inferred"
        };

        // Solo se omite la navegación inicial si ya estamos en esa ruta. Nunca se deducen activaciones.
        private static int StartIndex(ProductFeature feature, UiSnapshot? state) =>
            feature.Steps.Count > 1 && feature.Steps[0].Completion.RouteActive is { } route && state?.RouteId == route ? 1 : 0;

        private Task ProcedureAsync(Wire.GetProcedureBody m)
        {
            if (m.MapVersion != config.MapVersion || !catalog.TryGetValue(m.FeatureId, out var feature) ||
                m.ProcedureId != feature.Id + ".guided") return ErrorAsync(m.RequestId, "NOT_FOUND");
            if (procedure is not null && procedure != feature) return ErrorAsync(m.RequestId, "BUSY");
            // La proyección queda fijada al elegir el procedimiento. Consultarlo no reinicia la ejecución.
            if (procedure is null) firstStep = index = StartIndex(feature, snapshot);
            procedure = feature;
            var steps = feature.Steps.Skip(firstStep).Select(step => new Wire.Step(step.Id, step.Target,
                step.Explanation, step.Completion, Evidence(step.Status)));
            return ReplyAsync(new Wire.ProcedureBody(m.RequestId, handle!, config.MapVersion, feature.Id, m.ProcedureId, [.. steps], false));
        }

        private static bool Available(UiElement element) => element.Visible && element.Enabled &&
            element.Operations.Contains(ElementOperation.Highlight);

        private async Task<string[]> OperationsAsync(UiSnapshot state, Target target, UiElement element)
        {
            if (!Available(element)) return [];
            var eligible = procedure is null ? catalog.Values.SelectMany(f => f.Steps.Skip(StartIndex(f, state)).Take(1)) : procedure.Steps.Skip(index).Take(1);
            var step = eligible.FirstOrDefault(s => s.Target == target);
            if (step is null || step.Completion.ScopeActive is { } scope && state.ActiveScopes.Contains(scope) ||
                step.Completion.RouteActive is { } route && state.RouteId == route) return [];
            var operations = new List<string>();
            foreach (var action in new[] { "highlight", "moveCursor", "explain", "waitForUser" })
            {
                if (!await surface!.AllowedAsync(this, state, action, target, Payload(step, action, 0), MaxTimeout, lifetime.Token)) continue;
                operations.Add(action);
                available.Add((target, action));
            }
            if (surface!.Sequences && operations.Count == SequencePayload.Count)
            {
                operations.Add(CommandNames.ExecuteSequence);
                available.Add((target, CommandNames.ExecuteSequence));
            }
            return [.. operations];
        }

        private async Task SnapshotAsync(string id, UiSnapshot? state)
        {
            snapshot = null;
            available.Clear();
            if (paused || state is null || state.Revision < revision || state.Revision > MaxCounter)
            {
                await ErrorAsync(id, "STALE_STATE");
                return;
            }
            var elements = new List<Wire.Element>();
            foreach (var element in state.Elements)
            {
                var target = new Target(element.Scope, element.Id, element.Instance);
                if (!targets.Contains(target)) continue;
                elements.Add(new(target, element.Role.ToString().ToLowerInvariant(), element.Visible, element.Enabled,
                    await OperationsAsync(state, target, element)));
            }
            if (!CanDispatch || !surface!.IsCurrent(state, this))
            {
                available.Clear();
                await ErrorAsync(id, "STALE_STATE");
                return;
            }
            snapshot = state;
            revision = state.Revision;
            var route = state.RouteId is { } idOnScreen && catalog.Values.Any(f => f.Steps.Any(s => s.Completion.RouteActive == idOnScreen))
                ? idOnScreen : null;
            await ReplyAsync(new Wire.UiSnapshotBody(id, handle!, revision, eventSeq,
                [.. state.ActiveScopes.Where(scopes.Contains).Distinct()], [.. elements], false, RouteId: route));
        }
    }
}
