using System.Diagnostics;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InteractiveAssistance.Host;
using Microsoft.AspNetCore.Http;

namespace InteractiveAssistance.Narration;

/// <summary>Autorización actual de lectura comprobada por la aplicación para una pestaña concreta.</summary>
public sealed record NarrationAccess(SemaTrailSurface Surface, AuthorizedSession Subject, DateTimeOffset Expires,
    CancellationToken Revoked);

/// <summary>Controlador POST de lectura privada. Registrar una instancia por origen permitido con MapPost.</summary>
public sealed class NarrationEndpoint
{
    private sealed record Ticket(NarrationAccess Access, DateTimeOffset Expires, Guid? Attempt);
    private readonly ConcurrentDictionary<string, Ticket> tickets = new(StringComparer.Ordinal);
    private readonly string origin;
    private readonly IClipReader reader;
    private readonly Func<HttpContext, ValueTask<NarrationAccess?>> authorize;
    private readonly TimeProvider clock;

    /// <summary>La aplicación determina el sujeto y la conexión exacta en cada petición, sin confiar en el cuerpo.</summary>
    public NarrationEndpoint(string origin, IClipReader reader, Func<HttpContext, ValueTask<NarrationAccess?>> authorize,
        TimeProvider? clock = null)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.GetLeftPart(UriPartial.Authority) != origin || uri.UserInfo.Length != 0)
            throw new ArgumentException("Expected an exact HTTPS origin.", nameof(origin));
        this.origin = origin;
        this.reader = reader;
        this.authorize = authorize;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Para el canal privado de la aplicación. Nunca enviar la prueba por SemaTrail ni incluirla en una URL.</summary>
    public string IssueProof(NarrationAccess access)
    {
        if (!Active(access)) throw new InvalidOperationException("Inactive access.");
        foreach (var item in tickets)
            if (!Live(item.Value)) tickets.TryRemove(item.Key, out _);
        var subject = access.Subject with { Capabilities = access.Subject.Capabilities.ToHashSet(StringComparer.Ordinal) };
        return Issue(access with { Subject = subject }, TimeSpan.FromSeconds(30), null);
    }

    private bool Active(NarrationAccess access) => access.Revoked.CanBeCanceled && !access.Revoked.IsCancellationRequested &&
        access.Expires > clock.GetUtcNow();
    private bool Live(Ticket ticket) => ticket.Expires > clock.GetUtcNow() && Active(ticket.Access);

    private string Issue(NarrationAccess access, TimeSpan duration, Guid? attempt)
    {
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var end = clock.GetUtcNow() + duration;
        tickets[key] = new(access, end < access.Expires ? end : access.Expires, attempt);
        return key;
    }

    private static bool Same(NarrationAccess a, NarrationAccess b) => a.Surface == b.Surface &&
        a.Subject.TenantId == b.Subject.TenantId && a.Subject.UserId == b.Subject.UserId &&
        b.Subject.Capabilities.SetEquals(a.Subject.Capabilities);

    /// <summary>Atiende clip, confirmación previa, supervisión y continuidad. El cuerpo solo identifica una orden.</summary>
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
            if (operation == "clip")
                MediaMetrics.RecordDelivery(MediaUse.Narration, status, Stopwatch.GetElapsedTime(start));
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
            request.ContentLength is not (> 0 and <= 4096) || !request.HasJsonContentType() ||
            operation is not ("clip" or "check" or "watch" or "move") ||
            !tickets.TryGetValue(key, out var ticket) || !Live(ticket) || (operation == "clip") != (ticket.Attempt is null)) return;
        var access = await authorize(http);
        if (access is null || !Same(access, ticket.Access) || !Active(access)) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, ticket.Access.Revoked, access.Revoked);
        var ct = lifetime.Token;
        try
        {
            var order = await request.ReadFromJsonAsync<GuideOrder>(ct);
            if (order is null || access.Surface.ExplanationFor(access.Subject, order, operation == "move") is not { } attempt ||
                ticket.Attempt is { } id && id != attempt.Id) return;
            if (operation == "clip" && !tickets.TryRemove(key, out _)) return;
            if (operation == "watch")
            {
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(150), clock, ct);
                    if (!Live(ticket) || access.Surface.ExplanationFor(access.Subject, order)?.Id != attempt.Id) return;
                }
            }

            NarrationLink? link = null;
            StoredClip? clip = null;
            if (operation == "clip")
            {
                link = NarrationPublisher.ResolveLink(attempt);
                if (link is null || link.Asset.Profile.Format != "audio/mpeg" || link.Asset.ByteCount is <= 0 or > 262144 ||
                    link.TextSha256 != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(attempt.Text)))) return;
                clip = await reader.ReadAsync(link.Asset.Key, ct);
                if (clip is null || clip.Audio.Length != link.Asset.ByteCount ||
                    clip.Info with { Marks = link.Asset.Marks } != link.Asset || !clip.Info.Marks.SequenceEqual(link.Asset.Marks) ||
                    Convert.ToHexStringLower(SHA256.HashData(clip.Audio.AsSpan())) != link.Asset.Sha256) return;
            }

            var final = await authorize(http);
            if (final is null || !Active(final) || !Same(final, ticket.Access) || !Live(ticket) || !Active(access) ||
                final.Surface.ExplanationFor(final.Subject, order, operation == "move")?.Id != attempt.Id) return;
            ct.ThrowIfCancellationRequested();
            response.Headers["X-IA-Attempt"] = attempt.Id.ToString("N");
            if (clip is null || link is null)
            {
                response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            var grant = Issue(ticket.Access, TimeSpan.FromMinutes(2), attempt.Id);
            if (!tickets.TryGetValue(grant, out var granted) || !Live(granted)) return;
            response.Headers["X-IA-Grant"] = grant;
            var until = new[] { granted.Expires, access.Expires, final.Expires }.Min();
            response.Headers["X-IA-Remaining"] = ((long)(until - clock.GetUtcNow()).TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            response.Headers["X-IA-Text"] = link.TextSha256;
            response.Headers["X-IA-Profile"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clip.Info.Profile.Revision)));
            response.Headers["X-IA-Sha256"] = clip.Info.Sha256;
            response.Headers["X-IA-Duration"] = clip.Info.Duration.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!clip.Info.Marks.IsEmpty)
                response.Headers["X-IA-Marks"] = JsonSerializer.Serialize(clip.Info.Marks, JsonSerializerOptions.Web);
            response.ContentType = "audio/mpeg";
            response.ContentLength = clip.Audio.Length;
            response.StatusCode = StatusCodes.Status200OK;
            await response.Body.WriteAsync(clip.Audio.AsMemory(), ct);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or InvalidDataException)
        {
            if (response.HasStarted) http.Abort();
            else response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }
}
