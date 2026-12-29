using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json.Serialization;
using FictionalSaas;
using FictionalSaas.Server;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transport;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.FileProviders;
#if !SEMATRAIL_TRIAL
using InteractiveAssistance.Agent.Model;
#endif

// Servidor del SaaS ficticio. Las identidades son inventadas y no hay contraseñas: no usar como modelo de autenticación.
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJson.Default));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
#if SEMATRAIL_TRIAL
var trial = new TrialConsent(builder);
var knowledge = trial.Knowledge;
builder.Services.AddSingleton(new AssistanceHost(new ProcedureAgent(), knowledge, new LexicalInterpreter(knowledge),
    Catalog.Policy, new HostLimits(), TimeProvider.System) { SemaTrail = trial.Options });
#else
var knowledge = Catalog.Load(builder.Configuration);
builder.Services.AddSingleton(services =>
{
    // Con clave y modelo configurados interpreta un modelo de IA; sin ellos, o si falla, el léxico.
    IIntentInterpreter interpreter = new LexicalInterpreter(knowledge);
    if (OpenAIModel.TryCreate(key => builder.Configuration[key], services.GetRequiredService<ILoggerFactory>()) is { } model) interpreter = new ModelInterpreter(model, knowledge, interpreter);
    return new AssistanceHost(new ProcedureAgent(), knowledge, interpreter, Catalog.Policy, new HostLimits(), TimeProvider.System);
});
#endif
var app = builder.Build();
var host = app.Services.GetRequiredService<AssistanceHost>();
var customers = new ConcurrentDictionary<string, ConcurrentQueue<CustomerDto>>();
var users = new Dictionary<string, (string Tenant, string[] Capabilities)>
{
    ["editor"] = ("tenant-a", ["customers.read", "customers.write"]),
    ["reader"] = ("tenant-a", ["customers.read"]),
    ["demo"] = ("sandbox", ["customers.read", "customers.write"]), // tenant aislado: única identidad que admite demostraciones
};

// blob: lo necesita el cargador de módulos de NetWasm; no se permite script en línea ni eval.
app.Use((context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self' blob: 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
    return next();
});
app.UseAuthentication();
app.UseAuthorization();
app.UseWebSockets();

app.MapGet("/login/{user}", async (string user, HttpContext http) =>
{
    if (!users.TryGetValue(user, out var profile)) return Results.NotFound();
    var claims = profile.Capabilities.Select(c => new Claim("capability", c)).Append(new Claim(ClaimTypes.NameIdentifier, user)).Append(new Claim("tenant", profile.Tenant));
#if SEMATRAIL_TRIAL
    claims = claims.Append(trial.Login(http.User));
#endif
    await http.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Redirect("/");
});

var api = app.MapGroup("/api").RequireAuthorization();
#if SEMATRAIL_TRIAL
api.MapGet("/session", (HttpContext http) => trial.Session(http));
api.MapPost("/guide", (HttpContext http, GuideDecision decision) => trial.Decide(http, decision));
app.Map("/assistance", (HttpContext http) => trial.ConnectAsync(http, host, Identify));
#else
api.MapGet("/session", (ClaimsPrincipal user) => new SessionDto(user.FindFirstValue(ClaimTypes.NameIdentifier)!, user.FindFirstValue("tenant") == "sandbox"));
#endif
api.MapGet("/customers", (ClaimsPrincipal user) => Store(user).Reverse().ToArray()); // los más recientes primero
api.MapPost("/customers", (CustomerDto customer, ClaimsPrincipal user) =>
{
    if (!user.HasClaim("capability", "customers.write")) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (string.IsNullOrWhiteSpace(customer.Name)) return Results.BadRequest();
    Store(user).Enqueue(customer with { Id = Guid.NewGuid().ToString("N") });
    return Results.StatusCode(StatusCodes.Status201Created);
});

api.MapPost("/customers/import", (CustomerDto[] rows, ClaimsPrincipal user) =>
{
    // Repite las comprobaciones de la vista previa: el navegador no decide.
    if (!user.HasClaim("capability", "customers.write")) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (rows.Length is 0 or > 500 || rows.Any(r => string.IsNullOrWhiteSpace(r.Name) || r.Email?.Contains('@') == false)) return Results.BadRequest();
    foreach (var row in rows.Reverse()) Store(user).Enqueue(row with { Id = Guid.NewGuid().ToString("N") });
    return Results.NoContent();
});

#if !SEMATRAIL_TRIAL
app.Map("/assistance", async (HttpContext http) =>
{
    // Un WebSocket no está sujeto a CORS: sin esta comprobación, otra web podría usar la cookie del usuario.
    if (!http.WebSockets.IsWebSocketRequest || http.Request.Headers.Origin != $"{http.Request.Scheme}://{http.Request.Host}")
    {
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    // Este despliegue solo autentica el widget. Nunca degradar una oferta externa al rol de UI.
    var refusal = host.CheckUpgrade(http.WebSockets.WebSocketRequestedProtocols, authenticatedUi: true, consumer: null);
    if (refusal != 0) { http.Response.StatusCode = refusal; return; }
    await host.RunAsync(new WebSocketChannel(await http.WebSockets.AcceptWebSocketAsync()), Identify(http.User), http.RequestAborted);
}).RequireAuthorization();
#endif

if (app.Configuration["ClientRoot"] is { Length: > 0 } root)
{
    var files = new PhysicalFileProvider(Path.GetFullPath(root));
    var types = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
    types.Mappings[".mjs"] = "text/javascript";
    types.Mappings[".type-symbols"] = "application/octet-stream";
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files, ContentTypeProvider = types });
    app.MapFallback(async context =>
    {
        // Only a page navigation can fall back to the SPA shell.
        var request = context.Request;
        if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) ||
            !request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(files.GetFileInfo("index.html"));
    });
}
#if SEMATRAIL_TRIAL
await app.StartAsync();
Console.WriteLine(app.Urls.Single());
await app.WaitForShutdownAsync();
#else
app.Run();
#endif

static AuthorizedSession Identify(ClaimsPrincipal user) => new(user.FindFirstValue(ClaimTypes.NameIdentifier)!, user.FindFirstValue("tenant")!,
    user.FindAll("capability").Select(c => c.Value).ToHashSet(StringComparer.Ordinal), DemonstrationAllowed: user.FindFirstValue("tenant") == "sandbox");
ConcurrentQueue<CustomerDto> Store(ClaimsPrincipal user) => customers.GetOrAdd(user.FindFirstValue("tenant")!, _ => new([.. Enumerable.Range(1, 400).Reverse().Select(i => new CustomerDto($"Cliente ficticio {i:000}", $"cliente{i:000}@example.com", $"c-{i}")), new CustomerDto("Acme Ficticia", null, "c-0")]));

internal sealed record CustomerDto(string Name, string? Email, string? Id = null);
#if SEMATRAIL_TRIAL
internal sealed record SessionDto(string User, bool Demonstration, string? Tab);
[JsonSerializable(typeof(GuideDecision))]
[JsonSerializable(typeof(GuideReply))]
#else
internal sealed record SessionDto(string User, bool Demonstration);
#endif

[JsonSerializable(typeof(CustomerDto[]))]
[JsonSerializable(typeof(CustomerDto))]
[JsonSerializable(typeof(SessionDto))]
internal sealed partial class ServerJson : JsonSerializerContext;
