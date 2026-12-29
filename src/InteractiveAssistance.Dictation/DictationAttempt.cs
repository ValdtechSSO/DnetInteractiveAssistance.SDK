using System.Collections.Immutable;

namespace InteractiveAssistance.Dictation;

/// <summary>Una apertura, un permiso y a lo sumo un clip. No tiene acceso al intérprete ni al historial.</summary>
public sealed class DictationAttempt : IAsyncDisposable
{
    private readonly IDictationPermission permission;
    private readonly CancellationTokenSource expiration;
    private readonly CancellationTokenSource lifetime;
    private readonly TimeProvider clock;
    private readonly DateTimeOffset expires;
    private int submitted;
    private int disposed;

    private DictationAttempt(IDictationPermission permission, TimeSpan remaining, TimeProvider clock, CancellationToken ct)
    {
        this.permission = permission;
        this.clock = clock;
        Id = permission.Id;
        Formats = permission.Formats;
        expires = permission.Expires;
        expiration = new(remaining, clock);
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, expiration.Token, permission.Revoked);
        Invalidated = lifetime.Token;
    }

    /// <summary>Identificador que debe utilizar también la reserva.</summary>
    public DictationId Id { get; }
    /// <summary>Formatos autorizados, sujetos a disponibilidad del dispositivo.</summary>
    public ImmutableArray<DictationFormat> Formats { get; }
    /// <summary>Al cancelarse, cerrar la captura y descartar cualquier borrador aunque ya se esté editando.</summary>
    public CancellationToken Invalidated { get; }
    /// <summary>Comprobar de nuevo antes de usar el dispositivo o presentar el resultado.</summary>
    public bool IsCurrent => !Invalidated.IsCancellationRequested && clock.GetUtcNow() < expires;

    /// <summary>
    /// ensureGuided comparte la apertura y confirma el modo concedido. El token cubre el intento entero,
    /// incluidos cambios de sesión, idioma y contexto. La denegación deja disponible la entrada escrita.
    /// </summary>
    public static async Task<DictationAttempt?> PrepareAsync(Func<CancellationToken, Task<bool>> ensureGuided,
        IDictationService service, string locale, CancellationToken ct, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        ct.ThrowIfCancellationRequested();
        if (!await ensureGuided(ct)) return null;
        ct.ThrowIfCancellationRequested();
        var id = DictationId.New();
        var grant = await service.AuthorizeAsync(id, locale, ct);
        if (grant is null) return null;
        clock ??= TimeProvider.System;
        var remaining = grant.Expires - clock.GetUtcNow();
        if (ct.IsCancellationRequested || grant.Id != id || grant.Locale != locale ||
            remaining <= TimeSpan.Zero || remaining.TotalMilliseconds > uint.MaxValue - 1 ||
            !grant.Revoked.CanBeCanceled || grant.Revoked.IsCancellationRequested ||
            grant.Formats.IsDefaultOrEmpty || grant.Formats.Any(f => !Enum.IsDefined(f)))
        {
            await grant.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        return new(grant, remaining, clock, ct);
    }

    /// <summary>Tras cerrar los canales, obtiene solo un borrador. Descarta respuestas tardías o ajenas.</summary>
    public async Task<DictationResult> TranscribeAsync(DictationClip clip)
    {
        if (!IsCurrent) return DictationResult.Failure(Id, DictationError.Unauthorized);
        if (Interlocked.Exchange(ref submitted, 1) != 0)
            return DictationResult.Failure(Id, DictationError.Duplicate);
        if (clip.Audio.IsEmpty || !Formats.Contains(clip.Format))
            return DictationResult.Failure(Id, DictationError.InvalidClip);

        DictationResult result;
        try
        {
            result = await permission.TranscribeAsync(clip, Invalidated);
        }
        catch (OperationCanceledException) when (Invalidated.IsCancellationRequested)
        {
            return DictationResult.Failure(Id, DictationError.Unauthorized);
        }
        if (!IsCurrent) return DictationResult.Failure(Id, DictationError.Unauthorized);
        return result?.Id == Id ? result : DictationResult.Failure(Id, DictationError.InvalidResponse);
    }

    /// <summary>Termina también la supervisión del permiso.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); }
        finally
        {
            lifetime.Dispose();
            expiration.Dispose();
            await permission.DisposeAsync();
        }
    }
}
