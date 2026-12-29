using System.Collections.Immutable;
using InteractiveAssistance.Dictation;

namespace InteractiveAssistance.Transcription;

/// <summary>
/// Perfil de servidor aprobado. LanguageCodes traduce cada variante autorizada al código del adaptador.
/// Cero en un máximo desactiva esa opción. Un perfil de detección automática permite omitir los idiomas.
/// </summary>
public sealed record TranscriptionProfile(string Model, ImmutableArray<DictationFormat> Formats,
    ImmutableDictionary<string, string> LanguageCodes, int MaxLanguages, bool AllowsDetection,
    int MaxTerms = 0, int MaxTermLength = 0, int MaxContextLength = 0);

/// <summary>Petición efectiva al adaptador. No contiene identidad, permiso, observación ni acceso al catálogo.</summary>
public sealed class TranscriptionRequest
{
    internal InteractiveAssistance.Host.MediaGrant? Reservation { get; set; }
    /// <summary>Correlación local. No usar como credencial del proveedor.</summary>
    public DictationId Id { get; }
    /// <summary>Perfil seleccionado por el servidor.</summary>
    public TranscriptionProfile Profile { get; }
    /// <summary>Contenido efímero previamente validado por el Host.</summary>
    public DictationClip Clip { get; }
    /// <summary>Códigos efectivos ordenados sin duplicados. Vacío significa detección autorizada.</summary>
    public ImmutableArray<string> Languages { get; }
    /// <summary>Vocabulario literal aprobado para la edición y el ámbito vigentes.</summary>
    public ImmutableArray<string> Terms { get; }
    /// <summary>Contexto lingüístico breve aprobado para la sesión. Null indica omisión.</summary>
    public string? Context { get; }

    /// <summary>
    /// Valida la selección ya autorizada por el Host. No amplía permisos, recorta texto ni cambia de perfil.
    /// Los límites de términos y contexto se expresan en puntos de código.
    /// </summary>
    public TranscriptionRequest(DictationId id, TranscriptionProfile profile, DictationClip clip,
        IEnumerable<string> locales, IEnumerable<string>? terms = null, string? context = null)
    {
        if (id == default) throw new ArgumentException("Missing attempt.", nameof(id));
        if (string.IsNullOrWhiteSpace(profile.Model) || profile.MaxLanguages < 0 || profile.MaxTerms < 0 ||
            profile.MaxTermLength < 0 || profile.MaxContextLength < 0)
            throw new ArgumentException("Invalid profile.", nameof(profile));
        if (clip.Audio.IsEmpty || !Enum.IsDefined(clip.Format) || profile.Formats.IsDefaultOrEmpty ||
            !profile.Formats.Contains(clip.Format))
            throw new ArgumentException("Unsupported clip.", nameof(clip));

        Languages = [.. locales.Select(locale =>
            profile.LanguageCodes.TryGetValue(locale, out var code) && !string.IsNullOrWhiteSpace(code)
                ? code : throw new ArgumentException("Unsupported locale.", nameof(locales)))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (Languages.Length > profile.MaxLanguages || (Languages.IsEmpty && !profile.AllowsDetection))
            throw new ArgumentException("Unsupported language selection.", nameof(locales));

        Terms = [.. (terms ?? []).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (Terms.Length > profile.MaxTerms || Terms.Any(t => !Fits(t, profile.MaxTermLength) ||
            t.IndexOfAny(['<', '>', '\r', '\n']) >= 0))
            throw new ArgumentException("Invalid vocabulary.", nameof(terms));
        if (context is not null && !Fits(context, profile.MaxContextLength))
            throw new ArgumentException("Invalid context.", nameof(context));
        (Id, Profile, Clip, Context) = (id, profile, clip, context);
    }

    internal static bool Fits(string text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (--limit < 0 || System.Text.Rune.DecodeFromUtf16(remaining, out _, out int length)
                != System.Buffers.OperationStatus.Done) return false;
            remaining = remaining[length..];
        }
        return true;
    }
}

/// <summary>Adaptador exclusivo del servidor. La configuración y las credenciales se resuelven localmente.</summary>
public interface ISpeechToTextProvider
{
    /// <summary>Identificador estable del proveedor.</summary>
    string Id { get; }
    /// <summary>Solo perfiles habilitados y verificados para esta cuenta.</summary>
    IReadOnlyList<TranscriptionProfile> Profiles { get; }
    /// <summary>Una sola llamada cancelable. Devuelve texto final o error, sin parciales ni reintentos.</summary>
    Task<DictationResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct);
}
