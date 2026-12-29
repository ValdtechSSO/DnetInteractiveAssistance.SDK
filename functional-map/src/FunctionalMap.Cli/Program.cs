using FunctionalMap;
using FunctionalMap.Analyzer;
using FunctionalMap.Cli;
using FunctionalMap.Postgres;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Agent.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

const string Usage = """
    functionalmap analyze     --project <csproj> --repo <raíz> --app <id> --version <build> --revision <commit> --out <mapa.json> [--texts <recursos.resx>]
    functionalmap surface     --project <csproj> --repo <raíz> --app <id> --revision <commit> --out <superficie.json> [--server <csproj>] [--texts <recursos.resx>]
                              todo lo que se puede hacer en la interfaz y lo que el servidor permite, sin IA y sin modificar nada
    functionalmap guide       --surface <superficie.json> --guide <guia.json> [--texts <recursos.resx>] [--targets <controles.json>] [--map <mapa.json> --out <mapa.json>]
                              comprueba que una guía solo afirma lo que existe y lista lo que queda sin explicar; genera los controles
                              que la aplicación debe encontrar en su página y añade las tareas al mapa
    functionalmap audit       --map <mapa.json> [--require-tags]
    functionalmap tag         --project <csproj> --repo <raíz> [--texts <recursos.resx>] [--apply]
    functionalmap corroborate --map <mapa.json> --project <csproj> --repo <raíz> [--texts <recursos.resx>]
    functionalmap interpret   --map <mapa.json> --out <mapa.json> [--previous <mapa ya interpretado>] [--max-calls 200]
                              llama a un modelo de pago: usa LlmProviderConfig de las variables de entorno o de --settings <appsettings>
    functionalmap verify      --map <mapa.json> --url <inicio de sesión en un entorno aislado> --scenario <nombre> --out <mapa.json> [--upload <archivo que se elige cuando la aplicación pide uno>]
    functionalmap publish     --map <mapa.json> [--replace]     usa la variable FUNCTIONALMAP_DATABASE
    """;
if (args.Length == 0) { Console.Error.WriteLine(Usage); return 2; }
string Required(string name) => Optional(name) ?? throw new ArgumentException($"Missing --{name}.");
string? Optional(string name) => Array.IndexOf(args, "--" + name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
bool Flag(string name) => args.Contains("--" + name);
MapDocument Load() => MapSerializer.Read(File.ReadAllText(Required("map")));

try
{
    switch (args[0])
    {
        case "analyze":
        {
            var map = await MapGenerator.GenerateAsync(Required("project"), Required("repo"), Required("app"), Required("version"), Required("revision"), Optional("texts"));
            File.WriteAllText(Required("out"), MapSerializer.Write(map));
            Console.WriteLine($"{map.Nodes.Count} nodos, {map.Edges.Count} relaciones, {map.Features.Count} funcionalidades, huella {map.Build.Fingerprint[..12]}");
            foreach (var problem in map.Problems) Console.WriteLine("Problema: " + problem);
            return 0;
        }
        case "surface":
        {
            var surface = await SurfaceGenerator.GenerateAsync(Required("project"), Required("repo"), Required("app"), Required("revision"), Optional("server"), Optional("texts"));
            File.WriteAllText(Required("out"), SurfaceSerializer.Write(surface));
            Console.WriteLine($"{surface.Views.Count} pantallas, {surface.Actions.Count} acciones, {surface.Endpoints.Count} operaciones del servidor ({surface.Endpoints.Count(e => e.UsedBy.Count > 0)} usadas), {surface.Jobs.Count} tareas automáticas");
            foreach (var group in surface.Gaps.GroupBy(g => g.Kind)) Console.WriteLine($"Pendiente {group.Key}: {group.Count()}");
            return 0;
        }
        case "guide":
        {
            var (guide, surface) = (GuideSerializer.Read(File.ReadAllText(Required("guide"))), SurfaceSerializer.Read(File.ReadAllText(Required("surface"))));
            var texts = Optional("texts") is { } resources ? ExactBuild.ReadTexts(Path.GetFullPath(resources)).Values.ToHashSet(StringComparer.Ordinal) : null;
            var coverage = GuideChecker.Check(guide, surface, texts);
            foreach (var error in coverage.Errors) Console.WriteLine("Error: " + error);
            foreach (var gap in coverage.Missing) Console.WriteLine("Sin explicar: " + gap);
            Console.WriteLine($"{coverage.Explained} de {coverage.Actions} acciones explicadas, {coverage.Omitted} omitidas con motivo; {coverage.RefusalsExplained} de {coverage.Refusals} negativas del servidor explicadas");
            if (coverage.Errors.Count > 0) return 1;
            var compiled = GuideCompiler.Compile(guide, surface);
            foreach (var control in compiled.Unreachable) Console.WriteLine("No se distingue en la página: " + control);
            if (Optional("targets") is { } targets) File.WriteAllText(targets, compiled.WriteTargets());
            if (Optional("map") is not null)
            {
                var whole = compiled.AddTo(Load());
                MapValidator.ThrowIfInvalid(whole);
                File.WriteAllText(Required("out"), MapSerializer.Write(whole));
            }
            return coverage.Missing.Count + compiled.Unreachable.Count == 0 ? 0 : 1;
        }
        case "audit":
        {
            var map = Load();
            foreach (var group in map.Inventory.GroupBy(c => c.Status).OrderBy(g => g.Key)) Console.WriteLine($"{group.Key}: {group.Count()}");
            var pending = map.Inventory.Where(c => c.Status is TagStatus.Taggable or TagStatus.NeedsReview or TagStatus.Dynamic).ToList();
            foreach (var c in pending) Console.WriteLine($"{c.File}:{c.Line}:{c.Column} {c.Component} {c.Status}{(c.Reason is null ? "" : ": " + c.Reason)}{(c.ProposedId is null ? "" : $" → {c.ProposedId}")}");
            foreach (var problem in map.Problems) Console.WriteLine("Problema: " + problem);
            return map.Problems.Count > 0 || (Flag("require-tags") && pending.Count > 0) ? 1 : 0;
        }
        case "tag":
        {
            var build = await ExactBuild.LoadAsync(Required("project"), Required("repo"), texts: Optional("texts"));
            var edits = Tagger.Plan(build, MapGenerator.Generate(build, "tagging", "local", "local"));
            foreach (var e in edits) Console.WriteLine($"{e.File}:{e.Line}:{e.Column} +{e.Insertion}");
            if (Flag("apply")) Tagger.Apply(build.Root, edits);
            Console.WriteLine($"{edits.Count} cambios {(Flag("apply") ? "aplicados" : "propuestos (sin --apply no se escribe nada)")}");
            return 0;
        }
        case "corroborate":
        {
            var map = Load();
            var build = await ExactBuild.LoadAsync(Required("project"), Required("repo"), texts: Optional("texts"));
            var results = RoslynCorroborator.Check(map, build);
            if (results.Count == 0) Console.Error.WriteLine("No hay enlaces a métodos con nombre que comprobar.");
            foreach (var r in results) Console.WriteLine($"{(r.Confirmed ? "Confirmado" : "DISCREPANCIA")}: {r.Target} → {r.Handler} ({r.Detail})");
            return results.Count > 0 && results.All(r => r.Confirmed) ? 0 : 1;
        }
        case "interpret":
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(Optional("settings") ?? "samples/fictional-saas/Server/appsettings.Development.json"), optional: true).AddEnvironmentVariables().Build();
            string? Setting(string name) => configuration[name];
            var model = OpenAIModel.TryCreate(Setting, NullLoggerFactory.Instance) ?? throw new ArgumentException("Set LlmProviderConfig:ApiKey and LlmProviderConfig:InferenceModels:Intent:ModelId.");
            var previous = Optional("previous") is { } file && File.Exists(file) ? MapSerializer.Read(File.ReadAllText(file)) : null;
            var (map, report) = await new FeatureInterpreter(model, Setting(OpenAIModel.ModelSetting)!).RunAsync(Load(), previous, int.Parse(Optional("max-calls") ?? "200"));
            File.WriteAllText(Required("out"), MapSerializer.Write(map));
            foreach (var r in report)
            {
                Console.WriteLine($"{r.FeatureId}: {r.Outcome}{(r.InputTokens > 0 ? $" ({r.InputTokens} + {r.OutputTokens} tokens)" : "")}");
                foreach (var doubt in map.Features.Single(f => f.Feature.Id == r.FeatureId).Interpretation?.Uncertainties ?? []) Console.WriteLine("  Revisar: " + doubt);
            }
            return 0;
        }
        case "verify":
        {
            var map = Load();
            var runs = new List<VerificationRun>();
            foreach (var feature in map.Features) runs.Add(await Verifier.RunAsync(feature.Feature, new Uri(Required("url")), Required("scenario"), Optional("upload")));
            var verified = map with
            {
                Verifications = [.. map.Verifications.Where(v => runs.All(r => r.FeatureId != v.FeatureId)), .. runs],
                Features = [.. map.Features.Select(f => f with { Feature = f.Feature with { Steps = [.. f.Feature.Steps.Select(s => runs.Single(r => r.FeatureId == f.Feature.Id).Steps[s.Id] ? s with { Status = EvidenceStatus.Verified } : s)] } })],
            };
            File.WriteAllText(Required("out"), MapSerializer.Write(verified));
            foreach (var run in runs) Console.WriteLine($"{run.FeatureId}: {run.Steps.Count(s => s.Value)}/{run.Steps.Count} pasos observados{(run.Problem is null ? "" : " — " + run.Problem)}");
            return runs.All(r => r.Completed) ? 0 : 1;
        }
        case "publish":
        {
            await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("FUNCTIONALMAP_DATABASE") ?? throw new ArgumentException("Set FUNCTIONALMAP_DATABASE."));
            var store = new MapStore(database);
            await store.MigrateAsync();
            var id = await store.StageAsync(Load());
            await store.PublishAsync(id, Flag("replace"));
            Console.WriteLine($"Publicado {id}");
            return 0;
        }
        default: Console.Error.WriteLine(Usage); return 2;
    }
}
catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or IOException or NpgsqlException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}
