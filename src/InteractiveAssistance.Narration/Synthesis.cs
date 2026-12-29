using System.Collections.Immutable;
using InteractiveAssistance.Agent;

namespace InteractiveAssistance.Narration;

/// <summary>Frontera de reutilización de activos. Se obtiene del trabajo autorizado en el servidor.</summary>
public sealed record NarrationScope(string TenantId, string AppId);

/// <summary>Perfil efectivo. Pitch se expresa en semitonos y Rate es un multiplicador.</summary>
public sealed record VoiceProfile(string Provider, string Model, string Voice, string Locale, string Revision,
    int SampleRateHz, string Format = "audio/mpeg", double Rate = 1, double Pitch = 0, string Pronunciation = "default");

/// <summary>Una combinación admitida por una voz concreta. El adaptador publica solo combinaciones disponibles.</summary>
public sealed record VoiceSupport(string Model, string Voice, string Locale, int SampleRateHz,
    string Format, int MaxInputBytes, bool PlainText, bool Ssml, bool Timepoints,
    double MinRate = 1, double MaxRate = 1, double MinPitch = 0, double MaxPitch = 0);

/// <summary>Tratamiento de los puntos temporales devueltos por el proveedor.</summary>
public enum CuePolicy
{
    /// <summary>Solo texto plano.</summary>
    None,
    /// <summary>Descartar la pista completa si faltan marcas o son inválidas.</summary>
    Optional,
    /// <summary>Excluir el activo si la pista es incompleta o inválida.</summary>
    Required
}

/// <summary>Marca antes del valor escalar indicado, contando desde cero en la frase visible.</summary>
public sealed record Cue(string Name, int Offset);

/// <summary>Pista visual secundaria, en segundos desde el comienzo del clip.</summary>
public sealed record Timepoint(string Name, double Seconds);

/// <summary>Selección editorial explícita del servidor. Se debe conservar con el ámbito y el perfil aprobados.</summary>
public sealed record NarrationApproval(NarrationScope Scope, string Locale, string Snapshot, string FeatureId,
    string? StepId, bool WithPurpose, bool Optional, string Text, VoiceProfile Profile)
{
    /// <summary>Autoriza esta voz de otra región de la misma lengua exclusivamente para esta selección.</summary>
    public bool AllowRegionalVoice { get; init; }

    /// <summary>Política ante marcas ausentes o erróneas.</summary>
    public CuePolicy Policy { get; init; }

    /// <summary>Posiciones autorizadas en orden de lectura.</summary>
    public ImmutableArray<Cue> Cues { get; init; } = [];

    /// <summary>Aprueba una variante completa del inventario de la edición.</summary>
    public static NarrationApproval Step(NarrationScope scope, string locale, TextVariant variant, VoiceProfile profile) =>
        new(scope, locale, variant.Source.Snapshot, variant.Source.FeatureId, variant.Source.StepId,
            variant.WithPurpose, variant.Optional, variant.Text, profile);

    /// <summary>Aprueba un cierre editorial, sin asignarle un paso ficticio.</summary>
    public static NarrationApproval Closing(NarrationScope scope, GuideCatalog catalog, string featureId, VoiceProfile profile) =>
        new(scope, catalog.Locale, catalog.Snapshot, featureId, null, false, false, catalog.Closings[featureId], profile);
}

/// <summary>Petición efectiva al sintetizador. El adaptador envía Input sin interpolar ni añadir etiquetas.</summary>
public sealed record SpeechRequest(VoiceProfile Profile, string Input, bool IsSsml, ImmutableArray<string> Marks)
{
    // Solo la copia entregada al adaptador después de reservar puede autorizar una llamada facturable.
    internal Func<bool>? CanDispatch { get; init; }
    internal string? CredentialRef { get; init; }
}

/// <summary>Respuesta de una única síntesis. Los bytes aún requieren verificación independiente.</summary>
public sealed record SpeechResult(ImmutableArray<byte> Audio, ImmutableArray<Timepoint> Marks);

/// <summary>Adaptador de servidor, con credenciales propias y sin acceso a las referencias de almacenamiento.</summary>
public interface ISpeechSynthesizer
{
    /// <summary>Identificador estable de proveedor.</summary>
    string Id { get; }
    /// <summary>Voces, formatos, modos de entrada y límites efectivos.</summary>
    IReadOnlyList<VoiceSupport> Voices { get; }
    /// <summary>Una llamada sin reintentos ni sustitución automática de perfil.</summary>
    Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct);
}

/// <summary>Propiedades observadas al decodificar el objeto preparado.</summary>
public sealed record DecodedClip(string Format, int SampleRateHz, TimeSpan Duration);

/// <summary>Decodificación independiente del sintetizador. Debe fallar ante datos dañados o incompletos.</summary>
public interface IClipDecoder
{
    /// <summary>Decodifica el contenido completo. No infiere la duración a partir del texto.</summary>
    Task<DecodedClip> DecodeAsync(ImmutableArray<byte> audio, CancellationToken ct);
}
