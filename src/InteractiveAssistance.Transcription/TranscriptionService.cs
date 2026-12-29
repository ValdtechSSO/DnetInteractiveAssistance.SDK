using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Collections.Immutable;
using System.Security.Cryptography;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Transcription;

/// <summary>Lista editorial de literales de una funcionalidad. General permite usarlos antes de una observación.</summary>
public sealed record ApprovedTerms(string Feature, bool General, ImmutableArray<string> Literals);

/// <summary>Política aprobada de la edición exacta. La aplicación puede omitir el contexto o los términos.</summary>
public sealed record TranscriptionVocabulary(ImmutableArray<ApprovedTerms> Terms, string? Context = null);

/// <summary>Servicio de instancia con cuota local o registro persistente por despliegue.</summary>
public sealed class TranscriptionService
{
    /// <summary>Límite del cuerpo de audio sin codificación adicional.</summary>
    public const int MaxBytes = 2097152;
    private readonly ISpeechToTextProvider provider;
    private readonly IDictationDecoder decoder;
    private readonly TranscriptionProfile? profile;
    private readonly TimeProvider clock;
    private readonly decimal budget;
    private readonly decimal price;
    private readonly MediaBudget? ledger;
    private readonly MediaGrant? grant;
    private decimal committed;
    private static readonly ConditionalWeakTable<MediaBudget, Capacity> SharedCapacity = new();
    private readonly Capacity capacity = new();
    private sealed class Capacity
    {
        internal readonly Dictionary<DictationId, Receipt> Receipts = [];
        internal readonly HashSet<(string Tenant, string User)> Active = [];
    }
    private sealed record Receipt(Guid Scope, DictationFormat Format, byte[] Digest, DateTimeOffset Expires);

    /// <summary>Vincula dictado real a una autorización de servidor. UnitUsd es la tarifa por minuto.</summary>
    public TranscriptionService(ISpeechToTextProvider provider, IDictationDecoder decoder, MediaBudget ledger,
        MediaGrant grant, TimeProvider? clock = null)
        : this(provider, grant.Model, decoder, grant.LimitUsd, grant.UnitUsd, clock)
    {
        if (grant.Use != MediaUse.Dictation || provider.Id != grant.Provider || profile is null ||
            (provider is OpenAITranscriber openai && !openai.Accepts(grant)) ||
            !profile.LanguageCodes.ContainsKey(grant.Locale) ||
            grant != ledger.Find(grant.TenantId, grant.AppId, grant.AppVersion, grant.Locale, MediaUse.Dictation))
            throw new InvalidOperationException("Missing dictation approval.");
        this.ledger = ledger;
        capacity = SharedCapacity.GetValue(ledger, static _ => new Capacity());
        this.grant = grant;
    }

    /// <summary>Solo el perfil seleccionado explícitamente. Cuota cero por defecto, sin sustitución ni reintentos.</summary>
    public TranscriptionService(ISpeechToTextProvider provider, string model, IDictationDecoder decoder,
        decimal budgetUsd = 0, decimal usdPerMinute = 0.0045m, TimeProvider? clock = null)
    {
        if (budgetUsd < 0) throw new ArgumentOutOfRangeException(nameof(budgetUsd));
        if (usdPerMinute <= 0) throw new ArgumentOutOfRangeException(nameof(usdPerMinute));
        this.provider = provider;
        this.decoder = decoder;
        profile = provider.Profiles.SingleOrDefault(p => p.Model == model);
        budget = budgetUsd;
        price = usdPerMinute;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Solo términos y contexto aprobados por el servidor para el despliegue y revisión recibidos.</summary>
    public Func<GuideDeployment, string, TranscriptionVocabulary?>? Vocabulary { get; init; }

    /// <summary>Coste estimado comprometido, incluidos intentos cancelados después de iniciar la llamada.</summary>
    public decimal CommittedUsd { get { lock (capacity) return ledger?.Committed(grant!) ?? committed; } }

    internal static decimal Quote(TimeSpan duration, decimal usdPerMinute) =>
        decimal.Ceiling(duration.Ticks / (decimal)TimeSpan.TicksPerSecond) * usdPerMinute / 60m;

    /// <summary>Plazo del perfil vigente para la superficie. Confirmar un borrador no consume otra cuota.</summary>
    public DateTimeOffset AuthorizedUntil(DictationAccess access)
    {
        if (ledger is null) return access.Expires;
        if (ledger.Find(access.Subject.TenantId, access.AppId, access.AppVersion, access.Locale, MediaUse.Dictation) != grant)
            return DateTimeOffset.MinValue;
        return ledger.ExpiresAt < access.Expires ? ledger.ExpiresAt : access.Expires;
    }

    /// <summary>Formatos disponibles para el idioma de la sesión. El permiso sigue siendo obligatorio.</summary>
    public ImmutableArray<DictationFormat> Formats(string locale) =>
        profile is { MaxLanguages: > 0 } && profile.LanguageCodes.ContainsKey(locale) &&
            (ledger is null ? budget > CommittedUsd : grant!.Locale == locale && ledger.Remaining(grant) > 0)
            ? profile.Formats : [];

    /// <summary>Procesa un clip con un permiso ya autorizado. Revalidar la petición HTTPS antes de entregar el resultado.</summary>
    public async Task<DictationResult> TranscribeAsync(DictationAccess access, DictationClip clip, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var outcome = MediaOutcome.Error;
        try
        {
            var result = await ProcessAsync(access, clip, ct);
            outcome = Outcome(result.Error);
            return result;
        }
        catch (OperationCanceledException) { outcome = MediaOutcome.Discarded; throw; }
        finally { MediaMetrics.Record(MediaUse.Dictation, outcome, Stopwatch.GetElapsedTime(start)); }
    }

    internal static MediaOutcome Outcome(DictationError error) => error switch
    {
        DictationError.None => MediaOutcome.Success,
        DictationError.Busy => MediaOutcome.Busy,
        DictationError.QuotaExceeded => MediaOutcome.Quota,
        DictationError.Timeout => MediaOutcome.Timeout,
        DictationError.Uncertain => MediaOutcome.Uncertain,
        DictationError.Unavailable or DictationError.InvalidResponse => MediaOutcome.Error,
        _ => MediaOutcome.Discarded
    };

    private async Task<DictationResult> ProcessAsync(DictationAccess access, DictationClip clip, CancellationToken ct)
    {
        var id = access.Id;
        var user = access.Subject;
        var actor = (user.TenantId, user.UserId);
        bool Live() => access.IsActive(clock.GetUtcNow()) && clock.GetUtcNow() < AuthorizedUntil(access);
        DictationResult Error(DictationError code) => DictationResult.Failure(id, code);
        ct.ThrowIfCancellationRequested();
        if (!Live()) return Error(DictationError.Unauthorized);
        if (profile is not { MaxLanguages: > 0 } || !profile.LanguageCodes.ContainsKey(access.Locale)) return Error(DictationError.Unavailable);
        if (clip.Audio.Length > MaxBytes) return Error(DictationError.LimitExceeded);
        if (clip.Audio.IsEmpty || !profile.Formats.Contains(clip.Format)) return Error(DictationError.InvalidClip);

        var digest = SHA256.HashData(clip.Audio.Span);
        lock (capacity)
        {
            var now = clock.GetUtcNow();
            foreach (var pair in capacity.Receipts)
                if (pair.Value.Expires <= now) capacity.Receipts.Remove(pair.Key);
            if (capacity.Receipts.TryGetValue(id, out var previous))
            {
                if (previous.Scope != access.Scope) return Error(DictationError.Unauthorized);
                return Error(previous.Format == clip.Format && digest.AsSpan().SequenceEqual(previous.Digest)
                    ? DictationError.Duplicate : DictationError.InvalidClip);
            }
            if (committed >= budget) return Error(DictationError.QuotaExceeded);
            if (capacity.Receipts.Count >= 4096 || capacity.Active.Count >= 4 || capacity.Active.Count(a => a.Tenant == actor.TenantId) >= 2 ||
                !capacity.Active.Add(actor)) return Error(DictationError.Busy);
            capacity.Receipts.Add(id, new(access.Scope, clip.Format, digest, access.Expires));
        }

        Task<DictationResult>? pending = null;
        try
        {
            var remaining = AuthorizedUntil(access) - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return Error(DictationError.Unauthorized);
            using var expiry = new CancellationTokenSource(remaining > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : remaining, clock);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, access.Revoked, expiry.Token);
            var token = lifetime.Token;
            var measurement = await decoder.MeasureAsync(clip, token);
            if (measurement.Duration <= TimeSpan.Zero) return Error(DictationError.InvalidClip);
            if (measurement.Duration > TimeSpan.FromSeconds(30)) return Error(DictationError.LimitExceeded);
            if (!measurement.HasSignal) return Error(DictationError.NoSpeech);
            var request = await BuildRequestAsync(access, clip, profile, token);
            var cost = Quote(measurement.Duration, price);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25), clock);
            using var dispatch = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            lock (capacity)
            {
                token.ThrowIfCancellationRequested();
                if (!Live()) return Error(DictationError.Unauthorized);
                if (ledger is not null)
                {
                    var status = ledger.Reserve(grant!, id.Value.ToString("N"), cost);
                    if (status != MediaReservation.Reserved) return Error(status switch
                    {
                        MediaReservation.Duplicate => DictationError.Duplicate,
                        MediaReservation.Exhausted => DictationError.QuotaExceeded,
                        _ => DictationError.Unauthorized
                    });
                }
                else
                {
                    if (cost > budget - committed) return Error(DictationError.QuotaExceeded);
                    committed += cost;
                }
            }

            dispatch.Token.ThrowIfCancellationRequested();
            if (!Live()) return Error(DictationError.Unauthorized);
            request.Reservation = grant;
            pending = provider.TranscribeAsync(request, dispatch.Token);
            var result = await pending.WaitAsync(dispatch.Token);
            dispatch.Token.ThrowIfCancellationRequested();
            if (!Live()) return Error(DictationError.Unauthorized);
            return result?.Id == id ? result : Error(DictationError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Error(Live() ? DictationError.Timeout : DictationError.Unauthorized);
        }
        catch (InvalidDataException) { return Error(DictationError.InvalidClip); }
        catch (System.ComponentModel.Win32Exception) { return Error(DictationError.Unavailable); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
        {
            return Error(DictationError.Uncertain);
        }
        finally
        {
            // Una cancelación no libera capacidad mientras el adaptador siga trabajando.
            if (pending is { IsCompleted: false }) _ = ReleaseAfterAsync(pending, actor);
            else lock (capacity) capacity.Active.Remove(actor);
        }
    }

    private async Task ReleaseAfterAsync(Task pending, (string Tenant, string User) actor)
    {
        await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (capacity) capacity.Active.Remove(actor);
    }

    private async Task<TranscriptionRequest> BuildRequestAsync(DictationAccess access, DictationClip clip,
        TranscriptionProfile selected, CancellationToken ct)
    {
        var terms = new List<string>();
        string? context = null;
        if (Vocabulary is not null &&
            await access.Surface.VocabularyAsync(access.Subject, access.AppId, access.AppVersion, access.Locale, ct) is { } catalog &&
            Vocabulary(catalog.Deployment, catalog.Revision) is { } approved)
        {
            if (approved.Context is { } prompt && TranscriptionRequest.Fits(prompt, Math.Min(500, selected.MaxContextLength)))
                context = prompt;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var feature in catalog.Names.OrderByDescending(f => f.Current))
            {
                foreach (var group in approved.Terms)
                {
                    if (group.Feature != feature.Feature || !(group.General || feature.Current)) continue;
                    foreach (var term in group.Literals)
                    {
                        if (terms.Count >= Math.Min(40, selected.MaxTerms)) break;
                        if (!TranscriptionRequest.Fits(term, Math.Min(64, selected.MaxTermLength)) ||
                            term.IndexOfAny(['<', '>', '\r', '\n']) >= 0 || term.Any(char.IsControl) ||
                            (term != feature.Title && !feature.Aliases.Contains(term, StringComparer.Ordinal))) continue;
                        if (seen.Add(term)) terms.Add(term);
                    }
                }
            }
        }
        return new(access.Id, selected, clip, [access.Locale], terms, context);
    }
}
