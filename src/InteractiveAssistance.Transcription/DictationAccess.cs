using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Transcription;

/// <summary>
/// Vínculo privado del servidor tras validar la prueba HTTPS de la superficie y el permiso de dictado.
/// No serializar ni aceptar del cliente. La aplicación cancela Revoked si cambia la autorización.
/// </summary>
public sealed class DictationAccess(DictationId id, SemaTrailSurface surface, AuthorizedSession subject,
    string appId, string appVersion, string locale, DateTimeOffset expires, CancellationToken revoked)
{
    /// <summary>Correlación autorizada por el servidor.</summary>
    public DictationId Id => id;
    /// <summary>Idioma fijado en la apertura.</summary>
    public string Locale => locale;
    internal SemaTrailSurface Surface => surface;
    internal Guid Scope { get; } = Guid.NewGuid();
    internal AuthorizedSession Subject { get; } = subject with { Capabilities = subject.Capabilities.ToHashSet(StringComparer.Ordinal) };
    internal string AppId => appId;
    internal string AppVersion => appVersion;

    /// <summary>Comprueba el ámbito original antes de emitir la prueba privada o procesar el clip.</summary>
    public bool IsActive(DateTimeOffset now) => Matches(id, surface, subject, locale, now);

    /// <summary>Plazo máximo, acotado también por la conexión y la autorización de origen.</summary>
    public DateTimeOffset Expires => expires;
    /// <summary>Permite cancelar trabajo en curso al retirarse la autorización.</summary>
    public CancellationToken Revoked => revoked;

    /// <summary>
    /// Comprobar al iniciar y antes de responder, tras volver a autorizar la petición HTTPS.
    /// La identidad y la superficie actuales deben proceder de la aplicación autenticada.
    /// </summary>
    public bool Matches(DictationId attempt, SemaTrailSurface current, AuthorizedSession user,
        string sessionLocale, DateTimeOffset now) =>
        id != default && id == attempt && ReferenceEquals(surface, current) &&
        user.UserId == subject.UserId && user.TenantId == subject.TenantId &&
        Subject.Capabilities.SetEquals(user.Capabilities) &&
        revoked.CanBeCanceled && !revoked.IsCancellationRequested && now < expires &&
        sessionLocale == locale && current.MatchesGuidedSession(user, appId, appVersion, locale);
}
