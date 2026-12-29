using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using InteractiveAssistance.Transcription;
using InteractiveAssistance.Transport;
using Microsoft.Extensions.FileProviders;
using static Catalog;

if (args is ["--quote-marin" or "--stage-marin" or "--preview-marin", ..])
{
    try { await VoicePilot.RunAsync(args); }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Voice pilot stopped ({ex.GetType().Name}). Check the inventory, budget and private logs. No retry.");
        Environment.ExitCode = 1;
    }
    return;
}

// Laboratorio de un solo usuario, accesible exclusivamente por loopback. El ejecutor posee la credencial efímera.
if (args.Length != 3 || args[1] is not ("full" or "voice" or "dictation" or "both" or "openai-once") ||
    Environment.GetEnvironmentVariable("IA_REFERENCE_LOGIN") is not { Length: 64 } login)
    throw new InvalidOperationException("Run the isolated media reference with the package consumer.");
var voice = args[1] is "voice" or "both";
var live = args[1] == "openai-once";
var dictation = live || args[1] is "dictation" or "both";
var submitted = 0;
var ffmpeg = Environment.GetEnvironmentVariable("IA_FFMPEG")!;
var clips = new MemoryClipStore();
var publisher = voice ? await PublishAsync(args[2], ffmpeg, clips) : null;
using var budget = live ? OpenAiBudget(args[2]) : dictation ? Budget(args[2]) : null;
var approved = live ? Scripts.Single(s => budget!.Find(Tenant, Catalog.App, Build, s.Locale, MediaUse.Dictation) != null) : null;
using var transcriber = approved is null ? null : OpenAITranscriber.ForGrant(budget!,
    budget!.Find(Tenant, Catalog.App, Build, approved.Locale, MediaUse.Dictation)!, ResolveKey);
if (live && transcriber!.Profiles.Count == 0) throw new InvalidOperationException("Missing transcription credential.");
var guides = Scripts.Select(Edition).ToDictionary(e => e.Deployment.Locale);
var policy = new AllowlistPolicy(new Dictionary<string, HostAction>(), new Dictionary<SemaTrail.Contracts.Target, string>(),
    new Dictionary<string, string?>());
var fallback = new InMemoryKnowledge(Catalog.App, Build, []);
var host = new AssistanceHost(new ProcedureAgent(), fallback, new LexicalInterpreter(fallback), policy, new(), TimeProvider.System);

using var key = RSA.Create(2048);
var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var names = new SubjectAlternativeNameBuilder();
names.AddIpAddress(IPAddress.Loopback);
certificateRequest.CertificateExtensions.Add(names.Build());
using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(35));
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
await using var app = builder.Build();
var session = Secret();
const string cookie = "__Host-reference";
var identity = new AuthorizedSession("tester", Tenant, new HashSet<string> { "guide" });
var tabs = new ConcurrentDictionary<Guid, Tab>();
var expires = DateTimeOffset.UtcNow.AddMinutes(30);
static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
string origin = "";
app.UseWebSockets();
app.UseRouting();
app.Use(async (http, next) =>
{
    if (!http.Request.IsHttps || $"https://{http.Request.Host}" != origin || DateTimeOffset.UtcNow >= expires)
    {
        http.Response.StatusCode = 403;
        return;
    }
    http.Response.Headers.CacheControl = "private, no-store";
    if (http.Request.Path == "/login" && HttpMethods.IsPost(http.Request.Method) &&
        http.Request.Headers.Authorization == "Bearer " + login)
    {
        http.Response.Cookies.Append(cookie, session, new() { Secure = true, HttpOnly = true, Path = "/",
            SameSite = SameSiteMode.Strict, Expires = expires });
        http.Response.StatusCode = 204;
        return;
    }
    if (http.Request.Cookies[cookie] != session) { http.Response.StatusCode = 401; return; }
    if ((HttpMethods.IsPost(http.Request.Method) || http.WebSockets.IsWebSocketRequest) && http.Request.Headers.Origin != origin)
    {
        http.Response.StatusCode = 403;
        return;
    }
    await next();
});
using var files = new PhysicalFileProvider(Path.GetFullPath(args[0]));
var types = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
types.Mappings[".type-symbols"] = "application/octet-stream";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = types, FileProvider = files, OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "private, max-age=300"
});
app.MapGet("/app.mjs", () => Results.File(Path.Join(AppContext.BaseDirectory, "reference.mjs"), "text/javascript"));
app.MapPost("/bind/{locale}", (string locale) =>
{
    if (approved is not null && locale != approved.Locale) return Results.StatusCode(403);
    foreach (var (route, pending) in tabs)
        if (pending.BindUntil <= DateTimeOffset.UtcNow && Interlocked.CompareExchange(ref pending.Used, 1, 0) == 0)
            tabs.TryRemove(route, out _);
    if (!guides.TryGetValue(locale, out var guide) || tabs.Count >= 128) return Results.StatusCode(403);
    var id = Guid.NewGuid();
    var publication = publisher?.Publication(guide.Deployment) ?? new(guide.Deployment, (_, _) => new(guide));
    var tab = new Tab(new() { Publication = publication }, locale, Secret());
    tabs[id] = tab;
    return Results.Json(new { id, tab.Binding, voice, dictation, user = identity.UserId, tenant = Tenant, appId = Catalog.App, appVersion = Build });
});

var routes = app.MapGroup("/tab/{id:guid}");
Tab? Current(HttpContext http)
{
    if (!Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id) || !tabs.TryGetValue(id, out var tab) ||
        !tab.Surface.MatchesGuidedSession(identity, Catalog.App, Build, tab.Locale)) return null;
    return tab;
}

routes.Map("/assistance", async (Guid id, HttpContext http) =>
{
    if (!http.WebSockets.IsWebSocketRequest || host.CheckUpgrade(http.WebSockets.WebSocketRequestedProtocols, true, null) != 0 ||
        !tabs.TryGetValue(id, out var tab) || tab.BindUntil <= DateTimeOffset.UtcNow || Interlocked.Exchange(ref tab.Used, 1) != 0)
    {
        http.Response.StatusCode = 403;
        return;
    }
    try
    {
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, tab.Connection.Token);
        lifetime.CancelAfter(expires - DateTimeOffset.UtcNow);
        await host.RunSurfaceAsync(new WebSocketChannel(socket), identity, tab.Surface, lifetime.Token);
    }
    finally
    {
        tabs.TryRemove(id, out _);
        tab.Close();
    }
});

// Los dos permisos son independientes. El selector de ruta nunca basta para emitir una prueba.
Tab? Bound(HttpContext http) => Current(http) is { } tab && http.Request.Headers["X-Reference-Binding"] == tab.Binding ? tab : null;
NarrationEndpoint? reader = null;
var writers = new Dictionary<string, DictationEndpoint>();
if (voice)
{
    routes.MapPost("/voice-proof", (HttpContext http) =>
        Bound(http) is { Voice.IsCancellationRequested: false } tab
            ? Results.Text(reader!.IssueProof(new(tab.Surface, identity, expires, tab.Voice.Token))) : Results.StatusCode(403));
    routes.MapPost("/voice", (RequestDelegate)(http => reader!.HandleAsync(http)));
}
if (dictation)
{
    routes.MapPost("/dictation-proof", (HttpContext http) =>
    {
        if (Bound(http) is not { Dictation.IsCancellationRequested: false } tab ||
            http.Request.Headers["X-Locale"] != tab.Locale ||
            !Guid.TryParseExact(http.Request.Headers["X-IA-Attempt"], "N", out var attempt)) return Results.StatusCode(403);
        var proof = writers[tab.Locale].IssueProof(new(new(attempt), tab.Surface, identity, Catalog.App, Build,
            tab.Locale, expires, tab.Dictation.Token));
        return proof is null ? Results.StatusCode(403) : Results.Text(proof);
    });
    routes.MapPost("/dictation", (RequestDelegate)(async http =>
    {
        if (Current(http) is not { } tab) { http.Response.StatusCode = 403; return; }
        // El límite es global para toda la prueba, incluidas otras pestañas y fallos del proveedor.
        if (live && http.Request.Headers["X-IA-Operation"] == "submit" && Interlocked.Exchange(ref submitted, 1) != 0)
        {
            http.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
        await writers[tab.Locale].HandleAsync(http);
    }));
}
// Solo para el ensayo. Simula la retirada de un permiso por el servidor, sin poder concederlo de nuevo.
routes.MapPost("/withdraw/{feature}", (HttpContext http, string feature) =>
{
    if (Bound(http) is not { } tab) return Results.StatusCode(403);
    switch (feature)
    {
        case "voice": tab.Voice.Cancel(); break;
        case "dictation": tab.Dictation.Cancel(); break;
        case "connection": tab.Close(); break;
        default: return Results.NotFound();
    }
    return Results.NoContent();
});

await app.StartAsync();
origin = app.Urls.Single();
if (voice) reader = new(origin, clips, http => new(Current(http) is { Voice.IsCancellationRequested: false } tab
    ? new NarrationAccess(tab.Surface, identity, expires, tab.Voice.Token) : null));
if (budget is not null)
{
    var decoder = new FfmpegDictationDecoder(ffmpeg, Environment.GetEnvironmentVariable("IA_FFPROBE")!);
    foreach (var script in Scripts)
    {
        if (approved is not null && script != approved) continue;
        var grant = budget.Find(Tenant, Catalog.App, Build, script.Locale, MediaUse.Dictation)!;
        ISpeechToTextProvider provider = live ? transcriber! : new Draft(script);
        writers[script.Locale] = new(origin, new(provider, decoder, budget, grant),
            http => new(Current(http) is { Dictation.IsCancellationRequested: false } tab && tab.Locale == script.Locale
                ? new DictationPrincipal(tab.Surface, identity) : null));
    }
}
var pin = Convert.ToBase64String(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
Console.WriteLine($"{origin} {pin}");
await app.WaitForShutdownAsync();

internal sealed record Tab(SemaTrailSurface Surface, string Locale, string Binding)
{
    public DateTimeOffset BindUntil { get; } = DateTimeOffset.UtcNow.AddMinutes(2);
    public int Used;
    public CancellationTokenSource Voice { get; } = new();
    public CancellationTokenSource Dictation { get; } = new();
    public CancellationTokenSource Connection { get; } = new();
    public void Close() { Voice.Cancel(); Dictation.Cancel(); Connection.Cancel(); }
}
