using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Browser;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Integration.Tests;

// Credenciales sintéticas de un solo proceso. El objeto de pestaña nunca se recibe por WebSocket.
internal sealed class SemaTrailFixture : IAsyncDisposable
{
    internal sealed class Tab
    {
        public SemaTrailSurface Surface { get; init; } = new();
        public FakeApp App { get; } = new();
        public AuthorizedSession User { get; set; } = FakeApp.User(false, "customers.write");
        public string Key { get; } = Guid.NewGuid().ToString("N");
    }

    private sealed class Policy(SemaTrailFixture fixture) : IAssistancePolicy
    {
        public ValueTask<ErrorCode?> EvaluateAsync(PolicyContext context, AgentCommand command, CancellationToken ct)
        {
            if (!context.IsDiscovery) fixture.Actions.Enqueue(command.Action);
            return new(fixture.Block || (!context.IsDiscovery && fixture.DeniedAction == command.Action) || context.Mode != AssistanceMode.Guided ? ErrorCode.NotAuthorized : null);
        }
    }

    private readonly WebApplication server;
    private readonly X509Certificate2? certificate;
    public Uri Endpoint => new(server.Urls.Single().Replace("http", "ws") + "/assistance");
    private readonly string credential = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource identity = new();
    public CancellationTokenSource Permission { get; } = new();
    public Tab A { get; } = new();
    public Tab B { get; } = new();
    public ConcurrentQueue<string> Actions { get; } = new();
    public ConcurrentQueue<SemaTrailRequest> Prompts { get; } = new();
    public string? DeniedAction { get; set; }
    public bool Block { get; set; }
    public bool Authorized { get; set; } = true;
    public Func<SemaTrailRequest, CancellationToken, ValueTask<SemaTrailApproval?>> Confirm { get; set; }
    public string ConsumerKey => credential;
    public void RevokeIdentity() => identity.Cancel();

    public SemaTrailFixture(bool enabled = true, TimeSpan? lease = null, TimeSpan? timeout = null, string version = FakeApp.Version,
        X509Certificate2? certificate = null, bool includeNavigation = false, GuidePublication? publication = null,
        Func<string, PublicGuideVersion?>? resolve = null)
    {
        if (publication is not null) A = new() { Surface = new() { Publication = publication } };
        Confirm = (request, _) => new(new SemaTrailApproval(request.Challenge, A.Surface, Permission.Token));
        var create = FakeApp.Create with { RequiredCapability = "customers.write", Steps = [.. FakeApp.Create.Steps.Skip(includeNavigation ? 0 : 1)] };
        var knowledge = new InMemoryKnowledge("fictional", FakeApp.Version, [create, FakeApp.Delete]);
        var host = new AssistanceHost(new ProcedureAgent(), knowledge, new LexicalInterpreter(knowledge), new Policy(this), new(), TimeProvider.System)
        {
            SemaTrail = enabled ? new SemaTrailOptions("fictional", version, "map-1", new HashSet<string> { create.Id, FakeApp.Delete.Id },
                p => Authorized && p.AgentId == "tester", (request, ct) =>
                {
                    Prompts.Enqueue(request);
                    return Confirm(request, ct);
                })
            {
                Lease = lease ?? TimeSpan.FromMinutes(1), ConsentTimeout = timeout ?? TimeSpan.FromSeconds(5), ResolvePublication = resolve
            } : null
        };
        var builder = WebApplication.CreateSlimBuilder();
        this.certificate = certificate;
        if (certificate is null) builder.WebHost.UseUrls("http://127.0.0.1:0");
        else builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        builder.Logging.ClearProviders();
        server = builder.Build();
        server.UseWebSockets();
        server.Map("/assistance", async (HttpContext http) =>
        {
            var key = http.Request.Headers.Authorization.ToString();
            var tab = key == A.Key ? A : key == B.Key ? B : null;
            var principal = key == "Bearer " + credential ? new SemaTrailPrincipal(FakeApp.User(false, "customers.write"), "tester", identity.Token) : null;
            if (!http.WebSockets.IsWebSocketRequest || http.Request.Headers.ContainsKey("Origin"))
            {
                http.Response.StatusCode = 403;
                return;
            }
            int error = host.CheckUpgrade(http.WebSockets.WebSocketRequestedProtocols, tab is not null, principal);
            if (error != 0) { http.Response.StatusCode = error; return; }
            if (tab is not null)
            {
                var socket = await http.WebSockets.AcceptWebSocketAsync();
                await host.RunSurfaceAsync(new WebSocketChannel(socket), tab.User, tab.Surface, http.RequestAborted);
            }
            else
            {
                var socket = await http.WebSockets.AcceptWebSocketAsync(AssistanceHost.ConsumerProtocol);
                await host.RunConsumerAsync(socket, principal!, http.RequestAborted);
            }
        });
    }

    public void MapProbe(RequestDelegate probe) => server.MapPost("/probe", probe);
    public Task StartAsync() => server.StartAsync();

    public async Task<ClientWebSocket> OpenAsync(string key, params string[] offers)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", key == credential ? "Bearer " + key : key);
        if (certificate is not null)
            socket.Options.RemoteCertificateValidationCallback = (_, peer, _, _) => certificate.Equals(peer);
        foreach (var protocol in offers) socket.Options.AddSubProtocol(protocol);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(Endpoint, timeout.Token);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    public async Task<AssistanceClient> ConnectAsync(Tab tab, bool stateAfterWait = true, string locale = "es-ES")
    {
        tab.App.Click(FakeApp.Nav);
        var client = tab.App.CreateClient(stateAfterWait: stateAfterWait, locale: locale);
        var socket = await OpenAsync(tab.Key);
        Assert.Null(socket.SubProtocol);
        Assert.True(await client.StartAsync(tab.App.Record(new WebSocketChannel(socket))));
        return client;
    }

    public async Task<Peer> ConsumerAsync() => new(await OpenAsync(credential, AssistanceHost.ConsumerProtocol));

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        identity.Dispose();
        Permission.Dispose();
    }

    internal sealed class Peer : IAsyncDisposable
    {
        private readonly WebSocketTextChannel channel;
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        private readonly IAsyncEnumerator<string> frames;
        private int request;
        public string? Handle { get; private set; }
        public List<string> Trace { get; } = [];
        public Peer(ClientWebSocket socket)
        {
            Assert.Equal(AssistanceHost.ConsumerProtocol, socket.SubProtocol);
            channel = new(socket);
            frames = channel.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        }

        public async Task<string> SendAsync(string type, JsonObject? body = null, string? id = null)
        {
            body ??= new();
            body["schemaVersion"] = "0.7.0";
            body["requestId"] = id ??= "r" + ++request;
            if (Handle is not null) body["sessionId"] ??= Handle;
            var json = new JsonObject { ["type"] = type, ["body"] = body }.ToJsonString();
            Trace.Add(json);
            await channel.SendAsync(json, timeout.Token);
            return id;
        }

        public async Task<JsonObject> ReadAsync(string expected)
        {
            do
            {
                Assert.True(await frames.MoveNextAsync(), "Closed before " + expected);
                Trace.Add(frames.Current);
            } while (expected != "stateChanged" && JsonNode.Parse(frames.Current)!["type"]!.GetValue<string>() == "stateChanged");
            var msg = JsonNode.Parse(frames.Current)!;
            Assert.Equal(expected, msg["type"]!.GetValue<string>());
            var body = msg["body"]!.AsObject();
            Assert.Equal("0.7.0", body["schemaVersion"]!.GetValue<string>());
            if (Handle is not null) Assert.Equal(Handle, body["sessionId"]!.GetValue<string>());
            return body;
        }

        public async Task ClosedAsync() => Assert.False(await frames.MoveNextAsync());

        public async Task<JsonObject> ExchangeAsync(string type, string expected, JsonObject? body = null, string? id = null)
        {
            var sent = await SendAsync(type, body, id);
            var response = await ReadAsync(expected);
            Assert.Equal(sent, response["requestId"]!.GetValue<string>());
            return response;
        }

        public static JsonObject Selection() => new() { ["version"] = "0.7.0", ["locale"] = "es-ES",
            ["profiles"] = new JsonArray("core", "observe", "catalog", "guided") };

        public async Task<string> PendingAsync()
        {
            var caps = await ExchangeAsync("describeCapabilities", "capabilities");
            Assert.Null(caps["appId"]);
            await ExchangeAsync("negotiate", "negotiated", Selection());
            var pending = await ExchangeAsync("requestSession", "sessionPending", new() { ["mode"] = "guided" });
            Assert.Null(pending["sessionId"]);
            return pending["requestId"]!.GetValue<string>();
        }

        public async Task GrantAsync()
        {
            var id = await PendingAsync();
            var ready = await ReadAsync("sessionReady");
            Assert.Equal(id, ready["requestId"]!.GetValue<string>());
            Assert.Equal("map-1", ready["mapVersion"]!.GetValue<string>());
            Handle = ready["sessionId"]!.GetValue<string>();
            Assert.Equal(32, Handle.Length);
        }

        public static JsonObject Reference() => new() { ["featureId"] = "customers.create", ["procedureId"] = "customers.create.guided", ["mapVersion"] = "map-1" };

        public async Task<long> DiscoverAsync()
        {
            var state = await ExchangeAsync("getUiState", "uiSnapshot");
            Assert.Single(state["elements"]!.AsArray());
            Assert.DoesNotContain("capabilities", state.ToJsonString());
            var features = await ExchangeAsync("findFeatures", "features", new() { ["query"] = "Añadir cliente" });
            Assert.Equal("customers.create", Assert.Single(features["features"]!.AsArray())!["featureId"]!.GetValue<string>());
            var procedure = await ExchangeAsync("getProcedure", "procedure", Reference());
            Assert.DoesNotContain("sample", procedure.ToJsonString());
            return state["revision"]!.GetValue<long>();
        }

        public static JsonObject Proposal(long revision, string action = "highlight")
        {
            var command = Reference();
            command.Remove("featureId");
            command["stepId"] = "open";
            command["target"] = new JsonObject { ["scope"] = "customers.list", ["id"] = "customers.create.open" };
            command["expectedRevision"] = revision;
            command["timeoutMs"] = 5000;
            command["action"] = action;
            if (action == "highlight") command["payload"] = new JsonObject { ["durationMs"] = 0 };
            if (action == "waitForUser") command["payload"] = new JsonObject { ["scopeActive"] = "customers.create.dialog" };
            return command;
        }

        public void Capture(string scenario, Tab a, Tab b)
        {
            if (Environment.GetEnvironmentVariable("SEMATRAIL_TRACE_DIR") is not { Length: > 0 } directory) return;
            Directory.CreateDirectory(directory);
            var commands = new Dictionary<string, string>();
            var records = Trace.Select(json =>
            {
                var msg = JsonNode.Parse(json)!;
                var type = msg["type"]!.GetValue<string>();
                var from = type is "describeCapabilities" or "negotiate" or "requestSession" or "findFeatures" or
                    "getProcedure" or "getUiState" or "getCommandResult" or "proposeCommand" or "stop" ? "consumer" : "host";
                var body = msg["body"]!.AsObject();
                if (body.ContainsKey("sessionId")) body["sessionId"] = "fixture";
                if (body["commandId"]?.GetValue<string>() is { } command)
                {
                    commands.TryAdd(command, "cmd" + (commands.Count + 1));
                    body["commandId"] = commands[command];
                }
                return new JsonObject { ["from"] = from, ["message"] = msg }.ToJsonString();
            });
            File.WriteAllLines(Path.Combine(directory, scenario + ".jsonl"), records);
            foreach (var (name, tab) in new[] { ("A", a), ("B", b) })
            {
                var events = tab.App.Wire.Select(line => JsonNode.Parse(line)!["type"]!.GetValue<string>());
                File.WriteAllLines(Path.Combine(directory, scenario + "-" + name + ".txt"),
                    events.Concat(tab.App.Pointed.Select(id => "highlight " + id)));
            }
        }

        public async Task StopAsync()
        {
            var end = await ExchangeAsync("stop", "sessionEnd");
            Assert.Equal("stopped", end["reason"]!.GetValue<string>());
            await ClosedAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await frames.DisposeAsync();
            await channel.DisposeAsync();
            timeout.Dispose();
        }
    }
}
