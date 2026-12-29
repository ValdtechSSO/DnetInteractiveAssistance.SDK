using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Transcription;

/// <summary>Dos pasadas del mismo audio e idioma. La única diferencia es el vocabulario autorizado.</summary>
public sealed class TranscriptionPair
{
    /// <summary>Huella privada de los bytes comunes a ambas pasadas.</summary>
    public string AudioSha256 { get; }
    /// <summary>Control sin vocabulario.</summary>
    public TranscriptionSample Plain { get; }
    /// <summary>Petición con vocabulario y el mismo contexto que el control.</summary>
    public TranscriptionSample Glossary { get; }

    /// <summary>Prepara el par sin credenciales ni tráfico.</summary>
    public TranscriptionPair(TranscriptionProfile profile, string locale, DictationClip clip,
        IEnumerable<string> terms, string? context = null)
    {
        if (clip.Audio.Length > TranscriptionService.MaxBytes) throw new InvalidDataException("Oversized clip.");
        var snapshot = clip with { Audio = clip.Audio.ToArray() };
        Plain = new(profile, locale, snapshot, context: context);
        Glossary = new(profile, locale, snapshot, terms, context);
        if (Plain.Fingerprint == Glossary.Fingerprint) throw new ArgumentException("Missing vocabulary.", nameof(terms));
        AudioSha256 = Convert.ToHexStringLower(SHA256.HashData(snapshot.Audio.Span));
    }
}

/// <summary>Mediciones privadas del servidor. La reserva no es el coste facturado ni el total la latencia del cliente.</summary>
public sealed record TranscriptionObservation(DictationResult Result, TimeSpan Duration, TimeSpan DecodeTime,
    TimeSpan ProviderTime, TimeSpan ServerTime, bool Dispatched, decimal ReservedUsd);

/// <summary>Muestra de evaluación cerrada. La huella incluye audio, parámetros y vocabulario efectivos.</summary>
public sealed class TranscriptionSample
{
    private readonly TranscriptionRequest request;
    private readonly string locale;

    /// <summary>Clave para el inventario privado. No registrar el audio ni la frase de referencia.</summary>
    public string Fingerprint { get; }

    /// <summary>Prepara una copia del clip sin enviar datos al proveedor.</summary>
    public TranscriptionSample(TranscriptionProfile profile, string locale, DictationClip clip,
        IEnumerable<string>? terms = null, string? context = null)
    {
        if (clip.Audio.Length > TranscriptionService.MaxBytes) throw new InvalidDataException("Oversized clip.");
        this.locale = locale;
        request = new(DictationId.New(), profile, clip with { Audio = clip.Audio.ToArray() }, [locale], terms, context);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true));
        writer.Write("evaluation/1");
        writer.Write(profile.Model);
        writer.Write(locale);
        writer.Write(request.Languages.Single());
        writer.Write((int)clip.Format);
        writer.Write(SHA256.HashData(request.Clip.Audio.Span));
        writer.Write(context ?? "");
        foreach (var term in request.Terms) writer.Write(term);
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    /// <summary>Una sola evaluación autorizada. Nunca abre una sesión, interpreta el borrador ni envía una pregunta.</summary>
    public async Task<DictationResult> EvaluateAsync(ISpeechToTextProvider provider, IDictationDecoder decoder,
        MediaBudget budget, MediaGrant grant, CancellationToken ct = default) =>
        (await EvaluateMeasuredAsync(provider, decoder, budget, grant, ct)).Result;

    /// <summary>Mide una llamada sin reintentos, también cuando el proveedor rechaza la petición.</summary>
    public async Task<TranscriptionObservation> EvaluateMeasuredAsync(ISpeechToTextProvider provider, IDictationDecoder decoder,
        MediaBudget budget, MediaGrant grant, CancellationToken ct = default)
    {
        var start = Stopwatch.GetTimestamp();
        long? dispatch = null;
        TimeSpan duration = default, decodeTime = default;
        decimal reserved = 0;
        TranscriptionObservation Finish(DictationResult result)
        {
            long end = Stopwatch.GetTimestamp();
            MediaMetrics.Record(MediaUse.Evaluation, TranscriptionService.Outcome(result.Error), Stopwatch.GetElapsedTime(start, end));
            return new(result, duration, decodeTime, dispatch is { } sent ? Stopwatch.GetElapsedTime(sent, end) : default,
                Stopwatch.GetElapsedTime(start, end), dispatch.HasValue, reserved);
        }
        TranscriptionObservation Error(DictationError code) => Finish(DictationResult.Failure(request.Id, code));
        bool Live() => budget.Find(grant.TenantId, grant.AppId, grant.AppVersion, locale, MediaUse.Evaluation) == grant;
        ct.ThrowIfCancellationRequested();
        if (!Live() || grant.Provider != provider.Id || grant.Model != request.Profile.Model ||
            (provider is OpenAITranscriber openai && !openai.Accepts(grant)) ||
            !provider.Profiles.Any(p => ReferenceEquals(p, request.Profile)) || !grant.Inventory.Contains(Fingerprint))
            return Error(DictationError.Unauthorized);
        var decodeStart = Stopwatch.GetTimestamp();
        var measured = await decoder.MeasureAsync(request.Clip, ct);
        decodeTime = Stopwatch.GetElapsedTime(decodeStart);
        duration = measured.Duration;
        if (measured.Duration <= TimeSpan.Zero) return Error(DictationError.InvalidClip);
        if (measured.Duration > TimeSpan.FromSeconds(30)) return Error(DictationError.LimitExceeded);
        if (!measured.HasSignal) return Error(DictationError.NoSpeech);
        ct.ThrowIfCancellationRequested();
        var cost = TranscriptionService.Quote(measured.Duration, grant.UnitUsd);
        var reservation = budget.Reserve(grant, Fingerprint, cost);
        if (reservation != MediaReservation.Reserved) return Error(reservation switch
        {
            MediaReservation.Duplicate => DictationError.Duplicate,
            MediaReservation.Exhausted => DictationError.QuotaExceeded,
            _ => DictationError.Unauthorized
        });
        reserved = cost;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            if (!Live()) return Error(DictationError.Unauthorized);
            deadline.Token.ThrowIfCancellationRequested();
            request.Reservation = grant;
            dispatch = Stopwatch.GetTimestamp();
            var result = await provider.TranscribeAsync(request, deadline.Token).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!Live()) return Error(DictationError.Unauthorized);
            return result?.Id == request.Id ? Finish(result) : Error(DictationError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Error(DictationError.Timeout); }
        catch (Exception e) when (e is IOException or HttpRequestException or TimeoutException)
        {
            return Error(DictationError.Uncertain);
        }
    }
}
