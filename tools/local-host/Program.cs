using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FunctionalMap;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Agent.Jev;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transport;
using Microsoft.Extensions.FileProviders;

// Servidor de asistencia para probar en local la integración de una app sin tocar la suya:
//   dotnet run --project tools/local-host -- --Map mapa.json --Origin http://localhost:4897 --urls http://127.0.0.1:5310
// No identifica a nadie: solo explica (ninguna acción ni ruta permitida) y solo escucha en este equipo.
// Sin --AllCapabilities true no ofrece las tareas que exigen un permiso; con él las explica todas, sin comprobar quién pregunta.
// Con --Product <carpeta> sirve además la ayuda ya compilada (--Widget, artifacts/widget si falta: tools/build-widget.sh). La página del producto solo carga
// http://127.0.0.1:5310/help.mjs. En la carpeta están controls.json (de la guía) y, si se quiere, help.json ({"texts": {…}}) y theme.css. Se leen en cada
// visita: para cambiar un texto o un color basta con recargar la página.
// Con --Settings <archivo sin versionar> que tenga Jev:ApiKey, entiende las preguntas con Jev: lo que se escribe y los textos de la guía salen a ese servicio.
var builder = WebApplication.CreateSlimBuilder(args);
if (builder.Configuration["Settings"] is { } settings) builder.Configuration.AddJsonFile(Path.GetFullPath(settings), optional: false);
var map = MapSerializer.Read(File.ReadAllText(builder.Configuration["Map"] ?? throw new ArgumentException("Falta --Map.")));
var origin = builder.Configuration["Origin"] ?? throw new ArgumentException("Falta --Origin: la dirección de la app.");
var knowledge = new InMemoryKnowledge(map.Build.AppId, map.Build.AppVersion, [.. map.Features.Select(f => f.Feature)]);
var capabilities = builder.Configuration["AllCapabilities"] == "true" ? map.Features.Select(f => f.Feature.RequiredCapability).OfType<string>().ToHashSet() : [];
using var http = new HttpClient();
using var logs = LoggerFactory.Create(l => l.AddConfiguration(builder.Configuration.GetSection("Logging")).AddSimpleConsole());
IIntentInterpreter interpreter = new LexicalInterpreter(knowledge);
interpreter = JevInterpreter.TryCreate(key => builder.Configuration[key], http, knowledge, interpreter, logs.CreateLogger<JevInterpreter>()) ?? interpreter;
var host = new AssistanceHost(new ProcedureAgent(), knowledge, interpreter, new AllowlistPolicy(new Dictionary<string, HostAction>(), new Dictionary<SemaTrail.Contracts.Target, string>(), new Dictionary<string, string?>()), new HostLimits(), TimeProvider.System);
builder.WebHost.ConfigureKestrel(o => o.ConfigureEndpointDefaults(e =>
{
    if (e.IPEndPoint is not { } point || !IPAddress.IsLoopback(point.Address)) throw new InvalidOperationException("Este servidor solo puede escuchar en 127.0.0.1.");
}));
var app = builder.Build();
app.UseWebSockets();
var editions = new Dictionary<string, GuideEdition>(StringComparer.Ordinal);
var manifest = new JsonObject();
if (builder.Configuration["Product"] is { } product)
{
    var folder = Path.GetFullPath(product);
    var widget = Path.GetFullPath(builder.Configuration["Widget"] ?? "artifacts/widget");
    if (!File.Exists(Path.Combine(widget, "help.mjs"))) throw new ArgumentException($"No está la ayuda compilada en {widget}: tools/build-widget.sh.");
    // Las ediciones locales quedan fijadas al arrancar, incluso si se sobrescribe el directorio.
    foreach (var locale in (builder.Configuration["Locales"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(locale, @"^[A-Za-z0-9-]+$")) throw new ArgumentException("Invalid locale.");
        var directory = Path.Combine(folder, locale);
        var json = File.ReadAllBytes(Path.Combine(directory, "map.json"));
        var localized = MapSerializer.Read(System.Text.Encoding.UTF8.GetString(json));
        if (localized.Build != map.Build || localized.Controls is not { } controls || controls.Locale != locale)
            throw new InvalidOperationException($"Incompatible guide for {locale}.");
        MapValidator.ThrowIfInvalid(localized);
        var revision = Convert.ToHexStringLower(SHA256.HashData(json));
        var deployment = new GuideDeployment("local", map.Build.AppId, map.Build.AppVersion, locale, controls.Sha256);
        var provider = new InMemoryKnowledge(map.Build.AppId, map.Build.AppVersion, [.. localized.Features.Select(f => f.Feature)]);
        editions.Add(revision, new(deployment, revision, provider, new LexicalInterpreter(provider))
        {
            Catalog = GuideCatalogCompiler.Compile(localized, revision, locale)
        });
        var path = $"controls/{Uri.EscapeDataString(map.Build.AppId)}/{Uri.EscapeDataString(map.Build.AppVersion)}/{controls.Sha256}/{locale}/controls.json";
        var file = Path.Combine(directory, "controls.json");
        var data = File.Exists(file) ? File.ReadAllBytes(file) : null;
        if (data is not null && Convert.ToHexStringLower(SHA256.HashData(data)) == controls.Sha256)
            app.MapGet("/" + path, () => Results.Bytes(data, "application/json"));
        var labels = Path.Combine(directory, "help.json");
        manifest.Add(locale, new JsonObject
        {
            ["revision"] = revision, ["path"] = path,
            ["integrity"] = "sha256-" + Convert.ToBase64String(Convert.FromHexString(controls.Sha256)),
            ["texts"] = File.Exists(labels) ? JsonNode.Parse(File.ReadAllText(labels))?["texts"]?.DeepClone() : null
        });
    }
    // La página es de otra dirección: solo la del producto puede leer esto.
    app.Use((http, next) =>
    {
        http.Response.Headers.AccessControlAllowOrigin = origin;
        http.Response.Headers.CacheControl = "no-cache";
        return next(http);
    });
    app.MapGet("/help.json", () =>
    {
        var file = Path.Combine(folder, "help.json");
        var help = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))!.AsObject() : [];
        return Results.Text(new JsonObject { ["appId"] = map.Build.AppId, ["appVersion"] = map.Build.AppVersion, ["texts"] = help["texts"]?.DeepClone(), ["editions"] = manifest.Count == 0 ? null : manifest.DeepClone() }.ToJsonString(), "application/json");
    });
    if (editions.Count == 0) app.MapGet("/controls.json", () => Results.File(Path.Combine(folder, "controls.json"), "application/json"));
    app.MapGet("/theme.css", () => Results.Text(Path.Combine(folder, "theme.css") is var theme && File.Exists(theme) ? File.ReadAllText(theme) : "", "text/css"));
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(widget), ServeUnknownFileTypes = true });
}
app.Map("/assistance", async (HttpContext http) =>
{
    if (!http.WebSockets.IsWebSocketRequest || http.Request.Headers.Origin != origin)
    {
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    var channel = new WebSocketChannel(await http.WebSockets.AcceptWebSocketAsync());
    var user = new AuthorizedSession("local", "local", capabilities);
    if (editions.Count == 0) await host.RunAsync(channel, user, http.RequestAborted);
    else
    {
        var edition = editions.GetValueOrDefault(http.Request.Query["edition"].ToString());
        var deployment = edition?.Deployment ?? new("local", map.Build.AppId, map.Build.AppVersion, "", null);
        var surface = new SemaTrailSurface { Publication = new(deployment, (_, _) => new(edition)) };
        await host.RunSurfaceAsync(channel, user, surface, http.RequestAborted);
    }
});
app.Run();
