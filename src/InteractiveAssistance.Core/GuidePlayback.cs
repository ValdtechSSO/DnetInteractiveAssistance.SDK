using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Core;

/// <summary>Observador local opcional de efectos ya aceptados. Ningún efecto espera al audio.</summary>
public interface IGuidePlayback
{
    /// <summary>La visual ha recibido el texto. El observador aún debe comprobar el renderizado.</summary>
    void Explain(AgentCommand command, string text);
    /// <summary>Posible movimiento al segundo extremo de un arrastre.</summary>
    void Move(AgentCommand command);
    /// <summary>Invalida el intento, incluidas las respuestas pendientes.</summary>
    void Interrupt();
}

public sealed partial class SessionEngine
{
    /// <summary>Salida opcional de narraciones para Guided.</summary>
    public IGuidePlayback? Playback { get; set; }
    private ElementRegistration? source;
    private ElementRegistration? destination;
    private string? spokenRoute;
    private string? spokenCommand;

    private void OnActivation(Target _) => InterruptPlayback();

    private void CheckTargets()
    {
        bool Missing(ElementRegistration? element) => element is not null &&
            (registry.Resolve(element.Target, out var current) is not null || !ReferenceEquals(current, element) || !registry.IsVisible(element.Target));
        if (registry.CurrentRoute != spokenRoute || Missing(source) || Missing(destination)) InterruptPlayback();
    }

    /// <summary>La superficie puede cancelar el audio inmediatamente, antes del siguiente mensaje.</summary>
    public void InterruptPlayback()
    {
        if (spokenCommand is null) return;
        spokenCommand = null;
        source = destination = null;
        registry.Activated -= OnActivation;
        registry.Changed -= CheckTargets;
        try { Playback?.Interrupt(); }
        catch (Exception) { /* Los medios no alteran el resultado de una orden. */ }
    }

    private void Presented(AgentCommand command, ElementRegistration? element, string text)
    {
        if (Playback is null || Mode != AssistanceMode.Guided || IsTerminal || State == SessionState.Paused) return;
        InterruptPlayback();
        if (command.Target is { } target && pointedAt == target &&
            registry.ActivatedAfter(activationFloor, actual => Matches(target, actual))) return;
        spokenRoute = registry.CurrentRoute;
        source = element;
        spokenCommand = command.CommandId;
        registry.Activated += OnActivation;
        registry.Changed += CheckTargets;
        try { Playback.Explain(command, text); }
        catch (Exception) { InterruptPlayback(); }
    }

    private void ContinueMovement(AgentCommand command, ElementRegistration element)
    {
        if (spokenCommand is null) return;
        if (source is null || destination is not null) { InterruptPlayback(); return; }
        destination = element;
        try { Playback?.Move(command); }
        catch (Exception) { InterruptPlayback(); }
    }
}
