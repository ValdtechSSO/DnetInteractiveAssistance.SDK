using System.Net.WebSockets;
using System.Security.Cryptography;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;

namespace InteractiveAssistance.Host;

/// <summary>Objeto del servidor para una sola conexión de UI autenticada, nunca un identificador elegido por el agente.</summary>
public sealed partial class SemaTrailSurface
{
    /// <summary>Manifiesto opcional de la guía integrada. Si falta, se usa el catálogo original del host.</summary>
    public GuidePublication? Publication { get; init; }

    internal int Used;
    internal sealed record Binding(string User, string Tenant, string App, string Version, string Locale, CancellationToken Lifetime,
        GuideEdition? Edition, IReadOnlySet<string> Capabilities);
    private volatile Binding? guided;
    internal Binding? Guided
    {
        get => guided;
        set
        {
            guided = value;
            if (value is null) ClearExplanation();
        }
    }

    /// <summary>
    /// Comprueba la conexión Guided de esta superficie concreta. El servidor debe autenticar
    /// la petición, demostrar su vínculo con la pestaña y comprobar el permiso por separado.
    /// </summary>
    public bool MatchesGuidedSession(AuthorizedSession subject, string appId, string appVersion, string locale) =>
        Guided is { Lifetime.IsCancellationRequested: false } current &&
        current.User == subject.UserId && current.Tenant == subject.TenantId &&
        current.App == appId && current.Version == appVersion && current.Locale == locale;
}

/// <summary>Agente autenticado por el producto. La revocación cubre cambios de identidad, permisos y contexto.</summary>
public sealed record SemaTrailPrincipal(AuthorizedSession Subject, string AgentId, CancellationToken Revoked);

/// <summary>Petición de un solo uso para la interfaz de confianza. Solo permite observar y guiar las tareas indicadas.</summary>
public sealed record SemaTrailRequest(string Challenge, SemaTrailPrincipal Principal, string AppId, string BuildId, string MapVersion,
    IReadOnlySet<string> Features, TimeSpan Lifetime);

/// <summary>Confirmación del producto para la pestaña seleccionada. Cancelar Revoked al retirar consentimiento o perder la pestaña activa.</summary>
public sealed record SemaTrailApproval(string Challenge, SemaTrailSurface Surface, CancellationToken Revoked);

/// <summary>Correspondencia privada del mapa público autorizado para una superficie.</summary>
public sealed record PublicGuideVersion(GuideDeployment Deployment, string Snapshot, string TextRevision, string MapVersion);

/// <summary>Activación explícita de Guided para un catálogo público revisado y un build exacto en un entorno aislado.</summary>
public sealed record SemaTrailOptions(string AppId, string BuildId, string MapVersion, IReadOnlySet<string> Features,
    Func<SemaTrailPrincipal, bool> IsAuthorized, Func<SemaTrailRequest, CancellationToken, ValueTask<SemaTrailApproval?>> RequestConsent)
{
    /// <summary>Si hay manifiesto, consulta su versión pública antes y después del consentimiento.</summary>
    public Func<string, PublicGuideVersion?>? ResolvePublication { get; init; }
    /// <summary>Plazo para confirmar en la UI de confianza.</summary>
    public TimeSpan ConsentTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Duración total del vínculo, incluidas las pausas.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(2);
}

public sealed partial class AssistanceHost
{
    /// <summary>Oferta exclusiva del consumidor. No concede permisos.</summary>
    public const string ConsumerProtocol = "sematrail.consumer.v1";

    /// <summary>Sin configuración el host solo admite el rol original.</summary>
    public SemaTrailOptions? SemaTrail { get; init; }

    /// <summary>Comprobación antes del upgrade. El producto valida previamente credenciales, audiencia y origen.
    /// Devuelve cero si procede aceptar. Los roles deben autenticarse por separado.</summary>
    public int CheckUpgrade(IList<string> offers, bool authenticatedUi, SemaTrailPrincipal? consumer)
    {
        if (offers.Count > 1 || offers.Count == 1 && offers[0] != ConsumerProtocol) return 400;
        if (consumer is null && !authenticatedUi) return 401;
        if (offers.Count == 0) return authenticatedUi && consumer is null ? 0 : 403;
        return !authenticatedUi && consumer is not null && Authorized(consumer) ? 0 : 403;
    }

    private bool Authorized(SemaTrailPrincipal principal) =>
        SemaTrail is { } config && principal.Revoked.CanBeCanceled && !principal.Revoked.IsCancellationRequested &&
        !string.IsNullOrWhiteSpace(principal.Subject.UserId) && !string.IsNullOrWhiteSpace(principal.Subject.TenantId) &&
        ProtocolLimits.IsValidId(principal.AgentId) && ProtocolLimits.IsValidId(config.AppId) &&
        ProtocolLimits.IsValidId(config.BuildId) && ProtocolLimits.IsValidId(config.MapVersion) &&
        config.Lease.TotalMilliseconds is >= 1 and <= 3600000 && config.ConsentTimeout.TotalMilliseconds is >= 1 and <= 120000 &&
        config.Features.Count is > 0 and <= 100 && config.IsAuthorized(principal);

    /// <summary>Registra exclusivamente esta conexión autenticada como candidata a un vínculo. El cierre invalida la superficie.</summary>
    public Task RunSurfaceAsync(IMessageChannel channel, AuthorizedSession identity, SemaTrailSurface surface, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref surface.Used, 1) != 0) throw new InvalidOperationException("Surface already used.");
        return RunSessionAsync(channel, identity, surface, cancellationToken);
    }

    /// <summary>Atiende el rol externo ya autenticado en el WebSocket existente.</summary>
    public async Task RunConsumerAsync(WebSocket socket, SemaTrailPrincipal principal, CancellationToken cancellationToken = default)
    {
        await using var text = new WebSocketTextChannel(socket);
        if (socket.SubProtocol != ConsumerProtocol || !Authorized(principal))
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, null, cancellationToken);
            return;
        }
        var connection = new Consumer(this, principal, SemaTrail!, text);
        await connection.RunAsync(socket, cancellationToken);
    }

    private static string NewHandle() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private readonly Dictionary<(string, string, string), Queue<long>> attempts = [];

    private bool AllowRequest(SemaTrailPrincipal principal)
    {
        lock (gate)
        {
            var now = time.GetTimestamp();
            foreach (var pair in attempts.ToArray())
            {
                while (pair.Value.TryPeek(out var first) && time.GetElapsedTime(first, now) >= TimeSpan.FromMinutes(1)) pair.Value.Dequeue();
                if (pair.Value.Count == 0) attempts.Remove(pair.Key);
            }
            var key = (principal.Subject.TenantId, principal.Subject.UserId, principal.AgentId);
            if (!attempts.TryGetValue(key, out var recent))
            {
                if (attempts.Count >= 256) return false;
                attempts[key] = recent = new();
            }
            if (recent.Count >= 10) return false;
            recent.Enqueue(now);
            return true;
        }
    }
}
