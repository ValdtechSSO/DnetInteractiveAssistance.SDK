using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Host;

internal sealed record GuideOrigin(ProductFeature Feature, string? Step);

/// <summary>Identidad de una orden ya autorizada. Nunca se amplía la trama de SemaTrail.</summary>
public sealed record GuideOrder(string Session, string Command, long Sequence, long Revision, Target? Target)
{
    internal static GuideOrder From(AgentCommand command) =>
        new(command.SessionId, command.CommandId, command.Sequence, command.ExpectedRevision, command.Target);
}

/// <summary>Procedencia privada de la explicación vigente y de sus posibles continuaciones.</summary>
public sealed record GuideAttempt(Guid Id, GuideEdition Edition, string Feature, string? Step, string? Capability,
    string Text, GuideOrder Explanation, Target? Source, Target? Destination)
{
    /// <summary>Movimiento autorizado hacia el destino del arrastre.</summary>
    public GuideOrder? Movement { get; init; }
    /// <summary>Espera individual autorizada para el mismo intento.</summary>
    public GuideOrder? Wait { get; init; }
}

public sealed partial class SemaTrailSurface
{
    private volatile GuideAttempt? current;

    /// <summary>Resuelve la asociación de esta conexión, con identidad y permisos actuales de la aplicación.</summary>
    public GuideAttempt? ExplanationFor(AuthorizedSession subject, GuideOrder order, bool movement = false)
    {
        if (current is not { } attempt || (movement ? attempt.Movement : attempt.Explanation) != order ||
            attempt.Capability is { } right && !subject.Capabilities.Contains(right)) return null;
        var d = attempt.Edition.Deployment;
        return MatchesGuidedSession(subject, d.AppId, d.AppVersion, d.Locale) ? attempt : null;
    }

    internal void ClearExplanation() => current = null;

    internal void AuthorizeExplanation(GuideEdition edition, AgentCommand command, CommandPayload payload, GuideOrigin? origin, UiSnapshot? state)
    {
        if (command.Action == CommandNames.GetUiState) return;
        var previous = current;
        if (Guided is null || state is not { Partial: false } || edition.Catalog is not { } catalog || origin is null)
        {
            current = null;
            return;
        }

        // Una instancia implícita solo se admite si el estado identifica un único elemento.
        Target? Resolve(Target? target)
        {
            if (target is null) return null;
            var found = state.Elements.Where(e => e.Scope == target.Scope && e.Id == target.Id &&
                (target.Instance is null || target.Instance == e.Instance)).Take(2).ToArray();
            return found.Length == 1 && found[0].Visible && found[0].Enabled ? target with { Instance = found[0].Instance } : null;
        }

        var feature = origin.Feature;
        var step = feature.Steps.FirstOrDefault(s => s.Id == origin.Step);
        var order = GuideOrder.From(command);
        if (previous is not null && previous.Step == origin.Step && previous.Feature == feature.Id && step is not null &&
            previous.Source == Resolve(step.Target) && previous.Destination == Resolve(step.DropOn))
        {
            if (command.Action == CommandNames.WaitForUser)
            {
                current = previous with { Wait = order };
                return;
            }
            if (command.Action == CommandNames.MoveCursor && previous.Movement is null && previous.Destination is not null &&
                step.DropOn == command.Target)
            {
                current = previous with { Movement = order };
                return;
            }
        }

        current = null;
        string? text = payload switch { ExplainPayload p => p.Text, SequencePayload p => p.Text, _ => null };
        if (text is null) return;
        var source = Resolve(step?.Target);
        var destination = Resolve(step?.DropOn);
        if (origin.Step is null)
        {
            if (command.Target is not null || !catalog.Closings.TryGetValue(feature.Id, out var closing) || closing != text) return;
        }
        else if (step is null || step.Target != command.Target || source is null || step.DropOn is not null && destination is null ||
            catalog.Match(new(edition.Snapshot, feature.Id, step.Id), text) is null) return;
        current = new(Guid.NewGuid(), edition, feature.Id, origin.Step, feature.RequiredCapability, text, order, source, destination);
    }
}
