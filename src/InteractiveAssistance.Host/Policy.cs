using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Host;

/// <summary>Identidad verificada por la autenticación del producto. Nunca procede de un mensaje del cliente.</summary>
/// <param name="UserId">Usuario.</param>
/// <param name="TenantId">Tenant.</param>
/// <param name="Capabilities">Capacidades de negocio vigentes.</param>
/// <param name="DemonstrationAllowed">El servidor certifica que este entorno o tenant está aislado.</param>
public sealed record AuthorizedSession(string UserId, string TenantId, IReadOnlySet<string> Capabilities, bool DemonstrationAllowed = false);

/// <summary>Acción que el servidor reconoce, con su propia clasificación.</summary>
/// <param name="Impact">Efecto. Prevalece sobre el que declare el cliente.</param>
/// <param name="RequiredCapability">Capacidad exigida.</param>
public sealed record HostAction(ActionImpact Impact, string? RequiredCapability = null);

/// <summary>Condiciones de una sesión al evaluar un comando.</summary>
public sealed record PolicyContext(AuthorizedSession Session, AssistanceMode Mode, UiSnapshot Snapshot)
{
    /// <summary>Consulta de disponibilidad sin despacho. La propuesta real se evalúa de nuevo.</summary>
    public bool IsDiscovery { get; init; }
}

/// <summary>Autoriza cada comando antes de enviarlo.</summary>
public interface IAssistancePolicy
{
    /// <summary>Motivo de la denegación, o <see langword="null"/> si se autoriza.</summary>
    ValueTask<ErrorCode?> EvaluateAsync(PolicyContext context, AgentCommand command, CancellationToken cancellationToken);
}

/// <summary>Política por lista de permitidos: lo que no figura se deniega.</summary>
/// <param name="actions">Acciones de negocio reconocidas, por identificador.</param>
/// <param name="activations">Acción que corresponde a cada objetivo activable. El cliente no puede elegirla.</param>
/// <param name="routes">Rutas permitidas y la capacidad que exigen.</param>
public sealed class AllowlistPolicy(IReadOnlyDictionary<string, HostAction> actions, IReadOnlyDictionary<Target, string> activations,
    IReadOnlyDictionary<string, string?> routes) : IAssistancePolicy
{
    /// <inheritdoc />
    public ValueTask<ErrorCode?> EvaluateAsync(PolicyContext context, AgentCommand command, CancellationToken cancellationToken) => new(Evaluate(context, command));

    private ErrorCode? Evaluate(PolicyContext context, AgentCommand command)
    {
        if (!SemaTrailJson.TryGetPayload(command, out var payload)) return ErrorCode.InvalidMessage;
        if (!ModePolicy.IsOperational(command.Action)) return null;
        if (context.Mode == AssistanceMode.Demonstration && !context.Session.DemonstrationAllowed) return ErrorCode.NotAuthorized;

        var (impact, capability, known) = payload switch
        {
            NavigatePayload p => (ActionImpact.Navigation, routes.GetValueOrDefault(p.RouteId), routes.ContainsKey(p.RouteId)),
            FillFieldPayload => (ActionImpact.LocalEdit, null, true),
            InvokeActionPayload p => Lookup(p.ActionId),
            // Se ignora la instancia: la autorización es de la función, no de la fila.
            _ => activations.TryGetValue(command.Target! with { Instance = null }, out var id) ? Lookup(id) : (ActionImpact.Sensitive, null, false),
        };
        if (ModePolicy.Evaluate(context.Mode, command.Action, impact) is { } denied) return denied;
        if (!known) return ErrorCode.ActionNotRegistered;
        return capability is null || context.Session.Capabilities.Contains(capability) ? null : ErrorCode.NotAuthorized;
    }

    private (ActionImpact, string?, bool) Lookup(string id) =>
        actions.TryGetValue(id, out var action) ? (action.Impact, action.RequiredCapability, true) : (ActionImpact.Sensitive, null, false);
}
