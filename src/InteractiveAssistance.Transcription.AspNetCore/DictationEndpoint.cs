using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;
using Microsoft.AspNetCore.Http;

namespace InteractiveAssistance.Transcription;

/// <summary>Superficie y usuario para los que la aplicación acaba de autorizar dictado.</summary>
public sealed record DictationPrincipal(SemaTrailSurface Surface, AuthorizedSession Subject);

/// <summary>Registrar una única instancia por origen con MapPost. No registrar cabeceras privadas ni cuerpos.</summary>
public sealed class DictationEndpoint
{
    private sealed record Ticket(DictationAccess Access, DateTimeOffset Expires, bool Granted);
    private readonly Dictionary<string, Ticket> tickets = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim uploads = new(4);
    private readonly TranscriptionService service;
    private readonly Func<HttpContext, ValueTask<DictationPrincipal?>> authorize;
    private readonly string origin;
    private readonly TimeProvider clock;

    /// <summary>authorize comprueba identidad, pestaña y permiso de dictado independientemente de la lectura de narraciones.</summary>
    public DictationEndpoint(string origin, TranscriptionService service,
        Func<HttpContext, ValueTask<DictationPrincipal?>> authorize, TimeProvider? clock = null)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.GetLeftPart(UriPartial.Authority) != origin || uri.UserInfo.Length != 0)
            throw new ArgumentException("Expected an exact HTTPS origin.", nameof(origin));
        this.origin = origin;
        this.service = service;
        this.authorize = authorize;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Emitir una prueba de enlace para una sola apertura desde el canal privado de la aplicación.</summary>
    public string? IssueProof(DictationAccess access)
    {
        if (!access.IsActive(clock.GetUtcNow()) ||
            service.Formats(access.Locale).IsEmpty) return null;
        lock (tickets)
        {
            var now = clock.GetUtcNow();
            foreach (var item in tickets)
                if (item.Value.Expires <= now || item.Value.Access.Revoked.IsCancellationRequested) tickets.Remove(item.Key);
            var until = service.AuthorizedUntil(access);
            if (tickets.Count >= 4096 || until <= now || tickets.Values.Any(t => t.Access.Id == access.Id)) return null;
            var proof = Secret();
            tickets.Add(proof, new(access, Min(until, now.AddSeconds(30)), false));
            return proof;
        }
    }

    private static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>Operaciones authorize, watch, check y submit. Solo submit acepta un cuerpo binario de tamaño acotado.</summary>
    public async Task HandleAsync(HttpContext http)
    {
        var start = Stopwatch.GetTimestamp();
        var operation = http.Request.Headers["X-IA-Operation"].ToString();
        int status = StatusCodes.Status500InternalServerError;
        try
        {
            await HandleCoreAsync(http, operation);
            status = http.RequestAborted.IsCancellationRequested ? StatusCodes.Status403Forbidden : http.Response.StatusCode;
        }
        finally
        {
            if (operation == "submit")
                MediaMetrics.RecordDelivery(MediaUse.Dictation, status, Stopwatch.GetElapsedTime(start));
        }
    }

    private async Task HandleCoreAsync(HttpContext http, string operation)
    {
        var request = http.Request;
        var response = http.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.StatusCode = StatusCodes.Status403Forbidden;
        var key = request.Headers["X-IA-Proof"].ToString();
        if (!request.IsHttps || !HttpMethods.IsPost(request.Method) || request.Headers.Origin != origin ||
            operation is not ("authorize" or "watch" or "check" or "submit") || key.Length != 64 ||
            !Guid.TryParseExact(request.Headers["X-IA-Attempt"], "N", out var attempt) ||
            request.Headers.ContainsKey("Content-Encoding") || request.Headers.ContainsKey("Transfer-Encoding") ||
            (operation == "submit" ? request.ContentLength is not (> 0 and <= TranscriptionService.MaxBytes)
                : request.ContentLength is > 0)) return;

        Ticket? ticket;
        lock (tickets) tickets.TryGetValue(key, out ticket);
        if (ticket is null || ticket.Granted != (operation != "authorize")) return;
        var access = ticket.Access;
        async ValueTask<bool> Allowed()
        {
            var user = await authorize(http);
            var now = clock.GetUtcNow();
            return user is not null && now < ticket.Expires && now < service.AuthorizedUntil(access) &&
                access.Matches(new(attempt), user.Surface, user.Subject, access.Locale, now);
        }
        if (!await Allowed()) return;
        var remaining = ticket.Expires - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return;
        using var expiry = new CancellationTokenSource(remaining, clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, expiry.Token, access.Revoked);
        var ct = lifetime.Token;
        try
        {
            if (operation == "authorize")
            {
                var formats = service.Formats(access.Locale);
                if (formats.IsEmpty || !await Allowed()) return;
                var grant = Secret();
                var now = clock.GetUtcNow();
                var until = Min(service.AuthorizedUntil(access), now.AddMinutes(2));
                if (until <= now) return;
                lock (tickets)
                {
                    if (!tickets.Remove(key)) return;
                    tickets.Add(grant, new(access, until, true));
                }
                response.Headers["X-IA-Grant"] = grant;
                response.Headers["X-IA-Remaining"] = ((long)(until - clock.GetUtcNow()).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
                response.Headers["X-IA-Formats"] = string.Join(",", formats);
                response.Headers["X-IA-Locale"] = access.Locale;
            }
            else if (operation == "check")
            {
                // Allowed ya ha validado la superficie y el intento. No recibe el borrador ni llama al proveedor.
                response.Headers["X-IA-Locale"] = access.Locale;
            }
            else if (operation == "watch")
            {
                await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
                if (!await Allowed()) return;
            }
            else
            {
                var format = request.ContentType switch
                {
                    "audio/webm" => DictationFormat.WebMOpus,
                    "audio/mp4" => DictationFormat.Mp4Aac,
                    _ => default
                };
                if (format == default) { response.StatusCode = 415; return; }
                if (!uploads.Wait(0)) { response.StatusCode = 429; return; }
                DictationResult result;
                try
                {
                    var bytes = new byte[request.ContentLength!.Value];
                    try
                    {
                        await request.Body.ReadExactlyAsync(bytes, ct);
                        if (!await Allowed()) return;
                        result = await service.TranscribeAsync(access, new(format, bytes), ct);
                    }
                    finally { Array.Clear(bytes); }
                }
                finally { uploads.Release(); }
                if (!await Allowed()) return;
                if (result.Error != DictationError.None)
                {
                    response.Headers["X-IA-Error"] = result.Error.ToString();
                    response.StatusCode = result.Error switch
                    {
                        DictationError.Unauthorized => 403,
                        DictationError.Duplicate => 409,
                        DictationError.LimitExceeded => 413,
                        DictationError.InvalidClip or DictationError.NoSpeech => 422,
                        DictationError.Busy or DictationError.QuotaExceeded => 429,
                        DictationError.Timeout => 504,
                        _ => 503
                    };
                    return;
                }
                response.Headers["X-IA-Attempt"] = attempt.ToString("N");
                response.StatusCode = StatusCodes.Status200OK;
                response.ContentType = "text/plain; charset=utf-8";
                await response.WriteAsync(result.Draft!, ct);
                return;
            }
            ct.ThrowIfCancellationRequested();
            response.Headers["X-IA-Attempt"] = attempt.ToString("N");
            response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            if (response.HasStarted) http.Abort();
            else response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }
}
