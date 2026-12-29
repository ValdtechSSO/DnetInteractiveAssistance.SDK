using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using Sender = SemaTrail.Contracts.Sender;
using System.Net.WebSockets;
using System.Text;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Integration.Tests;

public class HostTests
{
    [Fact]
    public async Task Surface_channel_checks_local_authority_before_writing_to_the_socket()
    {
        using var socket = new ClientWebSocket();
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebSocketChannel(socket, Sender.Consumer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebSocketChannel(socket, Sender.Host));
        await using var controller = new WebSocketChannel(socket, Sender.Controller);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () =>
            await controller.SendAsync(new Pause { SessionId = "demo" }));
    }

    [Fact]
    public async Task First_message_must_open_the_session()
    {
        var (client, host) = InProcessChannel.CreatePair();
        var running = FakeApp.CreateHost().RunAsync(host, FakeApp.User());
        await client.SendAsync(new UserMessage { SessionId = "s_1", Text = "hola" });
        var end = Assert.IsType<SessionEnd>(await First(client));
        Assert.Equal(ErrorCode.InvalidMessage, end.Error);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Another_session_id_closes_the_channel()
    {
        var (client, host) = InProcessChannel.CreatePair();
        var running = FakeApp.CreateHost().RunAsync(host, FakeApp.User());
        await client.SendAsync(new SessionStart { SessionId = "s_1", AppId = "fictional", AppVersion = FakeApp.Version, Locale = "es" });
        await using var messages = client.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await messages.MoveNextAsync());
        Assert.IsType<SessionReady>(messages.Current);
        await client.SendAsync(new UserMessage { SessionId = "s_2", Text = "hola" });
        Assert.True(await messages.MoveNextAsync());
        Assert.Equal(ErrorCode.SessionExpired, Assert.IsType<SessionEnd>(messages.Current).Error);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Sessions_expire()
    {
        var (client, host) = InProcessChannel.CreatePair();
        var running = FakeApp.CreateHost(new() { MaxSession = TimeSpan.FromMilliseconds(50) }).RunAsync(host, FakeApp.User());
        await client.SendAsync(new SessionStart { SessionId = "s_1", AppId = "fictional", AppVersion = FakeApp.Version, Locale = "es" });
        ProtocolMessage? last = null;
        await foreach (var m in client.ReadAllAsync()) last = m;
        Assert.Equal(ErrorCode.SessionExpired, Assert.IsType<SessionEnd>(last).Error);
        await running;
    }

    private static async Task<ProtocolMessage> First(IMessageChannel channel)
    {
        await foreach (var m in channel.ReadAllAsync()) return m;
        throw new InvalidOperationException();
    }

    private static async Task<(WebApplication App, Uri Uri)> Serve()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets();
        app.Map("/assistance", async (HttpContext http) =>
        {
            // Sustituye a la autenticación del producto: sin identidad no hay sesión.
            if (http.Request.Headers["X-Test-User"].Count == 0) { http.Response.StatusCode = 401; return; }
            await FakeApp.CreateHost().RunAsync(new WebSocketChannel(await http.WebSockets.AcceptWebSocketAsync()), FakeApp.User(), http.RequestAborted);
        });
        await app.StartAsync();
        return (app, new Uri(app.Urls.Single().Replace("http", "ws") + "/assistance"));
    }

    [Fact]
    public async Task Full_flow_over_a_real_web_socket()
    {
        var (server, uri) = await Serve();
        await using var _ = server;
        var app = new FakeApp();
        UiThread.Run(async () =>
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("X-Test-User", "u_1");
            await socket.ConnectAsync(uri, default);
            await using var client = app.CreateClient();
            Assert.True(await client.StartAsync(new WebSocketChannel(socket)));
            await client.AskAsync("crear un cliente");
            await app.Until(() => app.Said.Contains("Abre Clientes."));
            app.Click(FakeApp.Nav);
            await app.Until(() => app.Said.Contains("Pulsa Nuevo cliente."));
        });
    }

    [Fact]
    public async Task Unauthenticated_connection_is_refused()
    {
        var (server, uri) = await Serve();
        await using var _ = server;
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(uri, default));
    }

    [Fact]
    public async Task Unified_handshake_reassembles_fragments_and_rejects_unnegotiated_extensions()
    {
        var (server, uri) = await Serve();
        await using var _ = server;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // El controlador rechaza los formatos anteriores antes de empezar la sesión.
        const string start = """
            {"type":"sessionStart","body":{"schemaVersion":"0.7.0","sessionId":"s_fixture","appId":"fictional","appVersion":"build-1","locale":"es","requestedMode":"guided"}}
            """;
        foreach (var (json, error) in new (string, ErrorCode?)[]
        {
            (start.Replace("\"0.7.0\"", "\"0.1.0\""), ErrorCode.VersionMismatch),
            (start.Replace("\"body\":{", "\"body\":{\"profiles\":[\"guided\"],"), ErrorCode.InvalidMessage),
            (start.Replace("0.7.0", "1.0"), ErrorCode.VersionMismatch),
            (start.Replace("0.7.0", "0.3.0"), ErrorCode.VersionMismatch),
            (start.Replace("0.7.0", "0.4.0"), ErrorCode.VersionMismatch),
            (start.Replace("0.7.0", "0.6.0"), ErrorCode.VersionMismatch),
            (start.Replace("0.7.0", "0.5.0"), ErrorCode.VersionMismatch),
            (start, null)
        })
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("X-Test-User", "u_1");
            await socket.ConnectAsync(uri, limit.Token);
            await using var channel = new WebSocketChannel(socket);
            var bytes = Encoding.UTF8.GetBytes(json);
            await socket.SendAsync(bytes.AsMemory(0, 5), WebSocketMessageType.Text, false, limit.Token);
            await socket.SendAsync(bytes.AsMemory(5), WebSocketMessageType.Text, true, limit.Token);
            await using var messages = channel.ReadAllAsync(limit.Token).GetAsyncEnumerator();
            Assert.True(await messages.MoveNextAsync());
            if (error is null)
                Assert.True(messages.Current is SessionReady { SessionId: "s_fixture", KnowledgeAvailable: true });
            else
                Assert.Equal(error, Assert.IsType<SessionEnd>(messages.Current).Error);
        }
    }

    [Fact]
    public async Task Garbage_and_oversized_frames_close_the_session()
    {
        var (server, uri) = await Serve();
        await using var _ = server;
        foreach (var payload in new[] { "{no", new string('x', ProtocolLimits.MaxMessageBytes + 1) })
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("X-Test-User", "u_1");
            await socket.ConnectAsync(uri, default);
            await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, default);
            await using var channel = new WebSocketChannel(socket);
            Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<SessionEnd>(await First(channel)).Error);
        }
    }

    [Fact]
    public async Task Losing_the_connection_leaves_the_app_usable()
    {
        var (server, uri) = await Serve();
        var app = new FakeApp();
        UiThread.Run(async () =>
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("X-Test-User", "u_1");
            await socket.ConnectAsync(uri, default);
            await using var client = app.CreateClient();
            Assert.True(await client.StartAsync(app.Record(new WebSocketChannel(socket))));
            var ended = new TaskCompletionSource();
            client.Engine.StateChanged += () => { if (client.Engine.IsTerminal) ended.TrySetResult(); };
            socket.Abort();
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SessionState.Failed, client.Engine.State);
            app.Click(FakeApp.Nav);
            Assert.Equal("customers.list", app.Registry.CurrentRoute);
            // Una nueva conexión abre otra sesión. No se repiten ni preguntas ni comandos antiguos.
            using var next = new ClientWebSocket();
            next.Options.SetRequestHeader("X-Test-User", "u_1");
            await next.ConnectAsync(uri, default);
            await using var restarted = app.CreateClient();
            Assert.True(await restarted.StartAsync(app.Record(new WebSocketChannel(next))));
            var starts = app.Wire.Select(json =>
            {
                Assert.True(SemaTrailJson.TryDeserialize(json, out var message, out _));
                return message;
            }).OfType<SessionStart>().ToArray();
            Assert.Equal(2, starts.Length);
            Assert.NotEqual(starts[0].SessionId, starts[1].SessionId);
            await restarted.AskAsync("crear un cliente");
            await app.Until(() => app.Said.Contains("Pulsa Nuevo cliente."));
        });
        await server.DisposeAsync();
    }
}
