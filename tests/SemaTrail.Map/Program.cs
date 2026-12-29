using FunctionalMap;
using FunctionalMap.Analyzer;
using FictionalSaas;

const string project = "samples/fictional-saas/Client/FictionalSaas.Client.csproj";
var build = await ExactBuild.LoadAsync(project, Directory.GetCurrentDirectory());
var map = MapGenerator.Generate(build, BuildInfo.AppId, BuildInfo.AppVersion, args.Single());
var checks = RoslynCorroborator.Check(map, build);
if (checks.Count == 0 || checks.Any(check => !check.Confirmed))
    throw new InvalidOperationException("The sample map must have verified named event bindings.");
Directory.CreateDirectory("artifacts");
File.WriteAllText("artifacts/map.json", MapSerializer.Write(map));
Console.WriteLine($"Map {map.Build.Fingerprint} ({map.Features.Count} features)");
