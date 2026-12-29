using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Host;

/// <summary>Despliegue verificado por la aplicación para una conexión. Sin archivo de controles, la revisión es nula.</summary>
public sealed record GuideDeployment(string TenantId, string AppId, string AppVersion, string Locale, string? ControlsRevision);

/// <summary>Edición inmutable. El proveedor y su intérprete deben leer exclusivamente esta revisión.</summary>
public sealed record GuideEdition(GuideDeployment Deployment, string Revision, IProductKnowledgeProvider Knowledge, IIntentInterpreter Interpreter)
{
    /// <summary>Mapa de origen cuando la revisión editorial difiere de su identificador.</summary>
    public string Snapshot { get; init; } = Revision;
    /// <summary>Inventario opcional para ediciones que identifican los pasos de origen.</summary>
    public GuideCatalog? Catalog { get; init; }
    /// <summary>Reglas lingüísticas de esta publicación. No dependen del perfil de voz.</summary>
    public SearchProfile? Profile { get; init; }
    /// <summary>Revisión privada de medios fijada con la guía, si se publicó.</summary>
    public string? MediaRevision { get; init; }
    /// <summary>Versión pública revisada para esta edición. Ausente si la proyección no está habilitada.</summary>
    public string? PublicMapVersion { get; init; }
    /// <summary>Reserva exclusiva de esta apertura. El host la libera también si falla sessionReady.</summary>
    public IAsyncDisposable? Reservation { get; init; }
}

/// <summary>
/// Selección opcional para la guía integrada. La aplicación aporta el despliegue de la conexión
/// autenticada y resuelve la edición compatible al recibir sessionStart, sin modificar la trama.
/// </summary>
public sealed class GuidePublication(GuideDeployment deployment,
    Func<GuideDeployment, CancellationToken, ValueTask<GuideEdition?>> resolve)
{
    internal async ValueTask<GuideEdition?> SelectAsync(AuthorizedSession subject, SessionStart start, CancellationToken ct)
    {
        if (deployment.TenantId != subject.TenantId || deployment.AppId != start.AppId ||
            deployment.AppVersion != start.AppVersion || deployment.Locale != start.Locale)
            return null;

        var edition = await resolve(deployment, ct);
        if (edition is not { Knowledge: not null, Interpreter: not null } || edition.Deployment != deployment ||
            string.IsNullOrWhiteSpace(edition.Revision) || edition.Catalog is { } catalog &&
            (catalog.Locale != deployment.Locale || catalog.Snapshot != edition.Snapshot))
        {
            if (edition?.Reservation is { } reservation) await reservation.DisposeAsync();
            return null;
        }
        return edition;
    }
}
