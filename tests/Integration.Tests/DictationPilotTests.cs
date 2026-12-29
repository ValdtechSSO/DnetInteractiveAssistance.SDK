using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Transcription;
using Microsoft.Extensions.Time.Testing;

namespace Integration.Tests;

/// <summary>Sonda STT-0. La integración de prueba solo autoriza la preparación, nunca recibe audio.</summary>
public sealed class DictationPilotTests
{
    [Theory]
    [InlineData("es-ES")]
    [InlineData("en-US")]
    public void Https_dictation_is_independent_of_clip_access_and_needs_no_command(string locale) => UiThread.Run(async () =>
    {
        using var key = ECDsa.Create();
        using var cert = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        await using var f = new SemaTrailFixture(enabled: false, certificate: cert);
        const string origin = "https://app.example";
        const string permission = "dictation.submit";
        f.A.User = f.B.User = FakeApp.User(false, permission);
        var clock = new FakeTimeProvider();
        using var revoked = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Cada prueba se emite por el canal privado de A y solo sirve para esta sesión e idioma.
        var proofs = new System.Collections.Concurrent.ConcurrentDictionary<string, DictationAccess>();
        var attempt = DictationId.New();
        string Issue()
        {
            var proof = Guid.NewGuid().ToString("N");
            proofs[proof] = new(attempt, f.A.Surface, f.A.User, "fictional", FakeApp.Version, locale,
                clock.GetUtcNow().AddSeconds(30), revoked.Token);
            return proof;
        }

        f.MapProbe(async http =>
        {
            var request = http.Request;
            var tab = request.Headers.Authorization == f.A.Key ? f.A :
                request.Headers.Authorization == f.B.Key ? f.B : null;
            bool Allowed(DictationAccess access) => tab is not null && tab.User.Capabilities.Contains(permission) &&
                access.Matches(attempt, tab.Surface, tab.User, locale, clock.GetUtcNow());
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.StatusCode = 403;
            if (!request.IsHttps || request.Headers.Origin != origin || request.Headers["X-Operation"] != permission ||
                !proofs.TryGetValue(request.Headers["X-Proof"].ToString(), out var access) || !Allowed(access) ||
                !proofs.TryRemove(request.Headers["X-Proof"].ToString(), out _)) return;
            if (request.Headers["X-Delay"] == "1")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (Allowed(access)) http.Response.StatusCode = 204;
        });
        await f.StartAsync();
        using var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => cert.Equals(peer)
        }) { BaseAddress = new UriBuilder(f.Endpoint) { Scheme = "https" }.Uri, Timeout = TimeSpan.FromSeconds(6) };
        async Task<HttpStatusCode> Probe(string proof, string? credential = null, string operation = permission,
            string site = origin, bool delay = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/probe");
            request.Headers.Add("Authorization", credential ?? f.A.Key);
            request.Headers.Add("Origin", site);
            request.Headers.Add("X-Operation", operation);
            request.Headers.Add("X-Proof", proof);
            if (delay) request.Headers.Add("X-Delay", "1");
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await Probe(Issue()));
        await using var a = await f.ConnectAsync(f.A, locale: locale);
        await using var b = await f.ConnectAsync(f.B, locale: locale);
        var expired = Issue();
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(expired));
        var proof = Issue();
        var grant = proofs[proof];
        Assert.False(grant.Matches(DictationId.New(), f.A.Surface, f.A.User, locale, clock.GetUtcNow()));
        Assert.False(grant.Matches(attempt, f.A.Surface, f.A.User with { TenantId = "other" }, locale, clock.GetUtcNow()));
        Assert.False(grant.Matches(attempt, f.A.Surface, f.A.User, "fr-FR", clock.GetUtcNow()));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(proof, f.B.Key));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(proof, site: "https://other.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(proof, operation: "narration.read"));
        Assert.False(f.A.Surface.MatchesGuidedSession(f.A.User, "fictional", FakeApp.Version, locale == "es-ES" ? "en-US" : "es-ES"));
        var responses = await Task.WhenAll(Probe(proof), Probe(proof));
        Assert.Single(responses, status => status == HttpStatusCode.NoContent);
        Assert.Single(responses, status => status == HttpStatusCode.Forbidden);
        var pending = Probe(Issue(), delay: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await revoked.CancelAsync();
        release.SetResult();
        Assert.Equal(HttpStatusCode.Forbidden, await pending);
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(Issue()));

        foreach (var tab in new[] { f.A, f.B })
        {
            using var frame = JsonDocument.Parse(Assert.Single(tab.App.Wire));
            Assert.Equal("sessionStart", frame.RootElement.GetProperty("type").GetString());
            Assert.Equal(locale, frame.RootElement.GetProperty("body").GetProperty("locale").GetString());
            Assert.Empty(tab.App.Said);
            Assert.Empty(tab.App.Pointed);
        }
        Assert.Empty(f.Actions);
        Assert.Empty(f.Prompts);
    });
}
