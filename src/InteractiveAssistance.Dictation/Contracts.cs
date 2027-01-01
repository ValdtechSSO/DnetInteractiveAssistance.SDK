using System.Collections.Immutable;

namespace InteractiveAssistance.Dictation;

/// <summary>Correlación opaca de un intento. No es una credencial ni identifica una sesión.</summary>
public readonly record struct DictationId(Guid Value)
{
    /// <summary>Generar una vez por pulsación, también al regrabar.</summary>
    public static DictationId New() => new(Guid.NewGuid());
}

/// <summary>Combinación negociada. El servidor comprueba contenedor y pista antes de transcribir.</summary>
public enum DictationFormat
{
    /// <summary>WebM con audio Opus.</summary>
    WebMOpus = 1,
    /// <summary>MP4 con audio AAC.</summary>
    Mp4Aac
}

/// <summary>Un clip terminado y transitorio. El llamante mantiene los bytes hasta concluir la operación.</summary>
public sealed record DictationClip(DictationFormat Format, ReadOnlyMemory<byte> Audio);

/// <summary>Errores localizables sin cuerpos, texto del proveedor ni instrucciones de reintento.</summary>
public enum DictationError
{
    /// <summary>Solo para un borrador válido.</summary>
    None,
    /// <summary>Sin permiso vigente para este contexto.</summary>
    Unauthorized,
    /// <summary>Formato no negociado, contenido dañado o vacío.</summary>
    InvalidClip,
    /// <summary>Duración o tamaño excesivo.</summary>
    LimitExceeded,
    /// <summary>Silencio, texto vacío o detección incierta.</summary>
    NoSpeech,
    /// <summary>El mismo intento ya se utilizó.</summary>
    Duplicate,
    /// <summary>Servicio ocupado.</summary>
    Busy,
    /// <summary>Presupuesto agotado.</summary>
    QuotaExceeded,
    /// <summary>Plazo agotado.</summary>
    Timeout,
    /// <summary>Servicio o perfil sin disponibilidad.</summary>
    Unavailable,
    /// <summary>Respuesta inválida o no correlacionada.</summary>
    InvalidResponse,
    /// <summary>No se conoce el resultado de una llamada potencialmente facturable.</summary>
    Uncertain
}

/// <summary>Único resultado final. El texto es un borrador completo, sin autoridad para ejecutar acciones.</summary>
public sealed class DictationResult
{
    private DictationResult(DictationId id, string? draft, DictationError error)
    {
        if (id == default) throw new ArgumentException("Missing attempt.", nameof(id));
        (Id, Draft, Error) = (id, draft, error);
    }

    /// <summary>Intento al que corresponde la respuesta.</summary>
    public DictationId Id { get; }
    /// <summary>Texto plano para editar, incluso si supera el límite de una pregunta.</summary>
    public string? Draft { get; }
    /// <summary>Motivo de rechazo cuando no hay borrador.</summary>
    public DictationError Error { get; }

    /// <summary>Conserva el contenido íntegro y rechaza Unicode inválido, sin sustituir ni recortar.</summary>
    public static DictationResult Final(DictationId id, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Failure(id, DictationError.NoSpeech);
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return Failure(id, DictationError.InvalidResponse);
            i++;
        }
        return new(id, text, DictationError.None);
    }

    /// <summary>Un error no puede transportar un borrador parcial.</summary>
    public static DictationResult Failure(DictationId id, DictationError error) =>
        error != DictationError.None && Enum.IsDefined(error)
            ? new(id, null, error) : throw new ArgumentOutOfRangeException(nameof(error));
}

/// <summary>Dictado local o por canal privado HTTPS. Solo se solicita tras abrir Guided y por acción expresa.</summary>
public interface IDictationService
{
    /// <summary>Prepara un intento local o valida la prueba de enlace remota. Devuelve null si se deniega.</summary>
    Task<IDictationPermission?> AuthorizeAsync(DictationId id, string locale, CancellationToken ct);
}

/// <summary>Permiso exclusivo de dictado de una conexión. Mantener la supervisión hasta terminar la revisión.</summary>
public interface IDictationPermission : IAsyncDisposable
{
    /// <summary>Intento autorizado.</summary>
    DictationId Id { get; }
    /// <summary>Idioma de sesión confirmado por el servidor.</summary>
    string Locale { get; }
    /// <summary>Formatos que admite el servicio, en orden de preferencia.</summary>
    ImmutableArray<DictationFormat> Formats { get; }
    /// <summary>Caducidad máxima del permiso.</summary>
    DateTimeOffset Expires { get; }
    /// <summary>Se cancela también al perder la conexión o la supervisión.</summary>
    CancellationToken Revoked { get; }
    /// <summary>Transcribe un clip terminado. Sin reintentos, órdenes ni mensajes de sesión.</summary>
    Task<DictationResult> TranscribeAsync(DictationClip clip, CancellationToken ct);
}
