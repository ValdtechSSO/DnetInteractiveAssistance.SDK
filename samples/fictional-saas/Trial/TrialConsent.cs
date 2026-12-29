using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FunctionalMap;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transport;

namespace FictionalSaas.Server;

internal sealed record GuideDecision(string Tab, string Decision, string? Challenge);
internal sealed record GuideReply(string? Challenge, string Message);

// Banco local de un solo editor ficticio. Ninguna identidad o concesión se persiste.
internal sealed class TrialConsent
{
    private sealed class Tab(string login)
    {
        public string Login { get; } = login;
        public SemaTrailSurface Surface { get; } = new();
        public CancellationTokenSource Withdrawal { get; } = new();
        public string? Reviewed { get; set; }
    }

    private sealed record Pending(string Challenge)
    {
        public TaskCompletionSource<SemaTrailApproval?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Tab> tabs = [];
    private readonly string bearer;
    private Pending? pending;
    public InMemoryKnowledge Knowledge { get; }
    public SemaTrailOptions Options { get; }

    public TrialConsent(WebApplicationBuilder builder)
    {
        if (Environment.GetEnvironmentVariable("SEMATRAIL_TRIAL_TOKEN") is not { Length: >= 43 } token)
            throw new InvalidOperationException("Falta la credencial efímera.");
        bearer = "Bearer " + token;
        var map = MapSerializer.Read(File.ReadAllText(builder.Configuration["Map"]!));
        if (map.Build.AppId != BuildInfo.AppId || map.Build.AppVersion != BuildInfo.AppVersion)
            throw new InvalidOperationException("Mapa incompatible.");
        Knowledge = Catalog.FromMap(map);
        Options = new(BuildInfo.AppId, BuildInfo.AppVersion, map.Build.Fingerprint, new HashSet<string> { "customers.create" },
            p => p.AgentId == "local-trial" && p.Subject is { UserId: "editor", TenantId: "tenant-a" }, RequestAsync);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(30));
        File.WriteAllText(builder.Configuration["PublicCert"]!, cert.ExportCertificatePem());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(server =>
            server.Listen(IPAddress.Loopback, 0, endpoint => { endpoint.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1; endpoint.UseHttps(cert); }));
    }

    public Claim Login(ClaimsPrincipal previous)
    {
        lock (gate)
        {
            foreach (var tab in tabs.Values.Where(t => t.Login == previous.FindFirstValue("login")))
                tab.Withdrawal.Cancel();
        }
        return new("login", Guid.NewGuid().ToString("N"));
    }

    private static bool Editor(ClaimsPrincipal user) => user.HasClaim(ClaimTypes.NameIdentifier, "editor")
        && user.HasClaim("tenant", "tenant-a") && user.HasClaim("capability", "customers.write");

    public SessionDto Session(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return new(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!, http.User.HasClaim("tenant", "sandbox"),
            Editor(http.User) ? Guid.NewGuid().ToString("N") : null);
    }

    private async ValueTask<SemaTrailApproval?> RequestAsync(SemaTrailRequest request, CancellationToken ct)
    {
        var current = new Pending(request.Challenge);
        lock (gate)
        {
            if (pending is not null) return null;
            pending = current;
        }
        try { return await current.Answer.Task.WaitAsync(ct); }
        finally { lock (gate) if (pending == current) pending = null; }
    }

    private static bool SameOrigin(HttpContext http) => http.Request.IsHttps && http.Request.Host.Host == "127.0.0.1"
        && http.Request.Headers.Origin == $"https://{http.Request.Host}" && !http.Request.Headers.ContainsKey("Authorization");

    public IResult Decide(HttpContext http, GuideDecision decision)
    {
        if (!SameOrigin(http) || !Editor(http.User)) return Results.StatusCode(403);
        lock (gate)
        {
            if (decision.Tab is null || !tabs.TryGetValue(decision.Tab, out var tab) ||
                tab.Login != http.User.FindFirstValue("login") || tab.Withdrawal.IsCancellationRequested)
                return Results.Ok(new GuideReply(null, "La sesión ya no está activa."));
            if (decision.Decision == "revoke")
            {
                tab.Withdrawal.Cancel();
                return Results.Ok(new GuideReply(null, "Guía revocada."));
            }
            if (pending is not { } current || current.Answer.Task.IsCompleted)
                return Results.Ok(new GuideReply(null, "Sin solicitudes pendientes."));
            if (decision.Decision == "check")
            {
                tab.Reviewed = current.Challenge;
                return Results.Ok(new GuideReply(tab.Reviewed, ""));
            }
            if (decision.Challenge != current.Challenge || tab.Reviewed != current.Challenge ||
                decision.Decision is not ("approve" or "deny")) return Results.StatusCode(409);
            bool allow = decision.Decision == "approve";
            current.Answer.TrySetResult(allow ? new(current.Challenge, tab.Surface, tab.Withdrawal.Token) : null);
            return Results.Ok(new GuideReply(null, allow ? "Se envió la autorización." : "Solicitud rechazada."));
        }
    }

    public async Task ConnectAsync(HttpContext http, AssistanceHost host, Func<ClaimsPrincipal, AuthorizedSession> identify)
    {
        if (!http.WebSockets.IsWebSocketRequest || !http.Request.IsHttps || http.Request.Host.Host != "127.0.0.1")
        {
            http.Response.StatusCode = 403;
            return;
        }
        var headers = http.Request.Headers;
        var ui = http.User.Identity?.IsAuthenticated == true && SameOrigin(http);
        var agent = !headers.ContainsKey("Origin") && !headers.ContainsKey("Cookie") && !http.Request.QueryString.HasValue &&
            headers.Authorization == bearer ? new SemaTrailPrincipal(new AuthorizedSession("editor", "tenant-a",
                new HashSet<string> { "customers.read", "customers.write" }), "local-trial", http.RequestAborted) : null;
        var refusal = host.CheckUpgrade(http.WebSockets.WebSocketRequestedProtocols, ui, agent);
        if (refusal != 0) { http.Response.StatusCode = refusal; return; }
        if (agent is not null)
        {
            await host.RunConsumerAsync(await http.WebSockets.AcceptWebSocketAsync(AssistanceHost.ConsumerProtocol), agent, http.RequestAborted);
            return;
        }
        var id = http.Request.Query["tab"].ToString();
        if (!Editor(http.User) || !Guid.TryParseExact(id, "N", out _))
        {
            await host.RunAsync(new WebSocketChannel(await http.WebSockets.AcceptWebSocketAsync()), identify(http.User), http.RequestAborted);
            return;
        }
        var tab = new Tab(http.User.FindFirstValue("login")!);
        lock (gate)
            if (!tabs.TryAdd(id, tab)) { http.Response.StatusCode = 409; return; }
        try
        {
            var channel = new WebSocketChannel(await http.WebSockets.AcceptWebSocketAsync());
            await host.RunSurfaceAsync(channel, identify(http.User), tab.Surface, http.RequestAborted);
        }
        finally
        {
            lock (gate) tabs.Remove(id);
            tab.Withdrawal.Cancel();
            tab.Withdrawal.Dispose();
        }
    }
}
