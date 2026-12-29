using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transport;
using SemaTrail.Contracts.Runtime;

namespace Integration.Tests;

public class GuidedSurfaceTests
{
    [Fact]
    public void Transferring_ownership_invalidates_only_that_tab() => UiThread.Run(async () =>
    {
        await using var f = new SemaTrailFixture();
        await f.StartAsync();
        await using var a = await f.ConnectAsync(f.A);
        await using var b = await f.ConnectAsync(f.B);
        static bool Matches(SemaTrailFixture.Tab tab) =>
            tab.Surface.MatchesGuidedSession(tab.User, "fictional", FakeApp.Version, "es-ES");
        Assert.True(Matches(f.A));
        await using var consumer = await f.ConsumerAsync();
        await consumer.GrantAsync();
        Assert.False(Matches(f.A));
        Assert.True(Matches(f.B));
        await consumer.StopAsync();
        Assert.False(Matches(f.A));
    });

    [Fact]
    public void The_first_https_request_is_bound_to_one_tab_without_an_external_consumer() => UiThread.Run(async () =>
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        await using var f = new SemaTrailFixture(enabled: false, certificate: cert);
        // Solo una sonda de vinculación. Las claves de pestaña simulan la autenticación
        // de la aplicación. La prueba de un solo uso se ha expedido para A.
        var proof = Guid.NewGuid().ToString("N");
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);
        int consumed = 0;
        const string origin = "https://app.example";
        f.MapProbe(async http =>
        {
            var headers = http.Request.Headers;
            if (!http.Request.IsHttps || headers.Origin != origin || headers.Authorization != f.A.Key ||
                headers["X-Proof"] != proof || DateTimeOffset.UtcNow >= expires ||
                !f.A.Surface.MatchesGuidedSession(f.A.User, "fictional", FakeApp.Version, "es-ES") ||
                Interlocked.Exchange(ref consumed, 1) != 0)
            {
                http.Response.StatusCode = 403;
                return;
            }
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.Body.WriteAsync(new byte[] { 1, 2, 3 });
        });
        await f.StartAsync();
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => cert.Equals(peer)
        }) { BaseAddress = new UriBuilder(f.Endpoint) { Scheme = "https" }.Uri, Timeout = TimeSpan.FromSeconds(5) };
        async Task<HttpStatusCode> Probe(string tab, string token, string site = origin)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/probe");
            message.Headers.Add("Authorization", tab);
            message.Headers.Add("Origin", site);
            message.Headers.Add("X-Proof", token);
            using var response = await http.SendAsync(message);
            if (response.IsSuccessStatusCode)
                Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await Probe(f.A.Key, proof));
        await using var a = await f.ConnectAsync(f.A);
        await using var b = await f.ConnectAsync(f.B);
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(f.B.Key, proof));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(f.A.Key, proof, "https://other.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(f.A.Key, "wrong"));
        Assert.False(f.A.Surface.MatchesGuidedSession(f.A.User with { TenantId = "other" }, "fictional", FakeApp.Version, "es-ES"));
        Assert.False(f.A.Surface.MatchesGuidedSession(f.A.User, "fictional", FakeApp.Version, "en-US"));
        Assert.Equal(HttpStatusCode.OK, await Probe(f.A.Key, proof));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe(f.A.Key, proof));
        Assert.Empty(f.Actions);
    });

    [Fact]
    public async Task Binding_precedes_ready_and_is_removed_if_sending_ready_fails()
    {
        var surface = new SemaTrailSurface();
        var user = FakeApp.User();
        bool Bound() => surface.MatchesGuidedSession(user, "fictional", FakeApp.Version, "es-ES");
        var (ui, server) = InProcessChannel.CreatePair();
        await using var client = ui;
        await client.SendAsync(new SessionStart
        {
            SessionId = "s_test", AppId = "fictional", AppVersion = FakeApp.Version,
            Locale = "es-ES", RequestedMode = AssistanceMode.Guided
        });
        var channel = new BrokenChannel(server, Bound);
        await FakeApp.CreateHost().RunSurfaceAsync(channel, user, surface);
        Assert.True(channel.WasBound);
        Assert.False(Bound());
    }

    private sealed class BrokenChannel(IMessageChannel inner, Func<bool> bound) : IMessageChannel
    {
        public bool WasBound { get; private set; }
        public ValueTask SendAsync(ProtocolMessage message, CancellationToken cancellationToken)
        {
            Assert.IsType<SessionReady>(message);
            WasBound = bound();
            throw new IOException();
        }
        public IAsyncEnumerable<ProtocolMessage> ReadAllAsync(CancellationToken cancellationToken) => inner.ReadAllAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
