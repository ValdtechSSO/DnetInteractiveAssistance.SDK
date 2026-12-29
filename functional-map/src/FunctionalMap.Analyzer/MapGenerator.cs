namespace FunctionalMap.Analyzer;

/// <summary>Genera el mapa de un build. Con las mismas entradas produce exactamente el mismo resultado.</summary>
public static class MapGenerator
{
    public static async Task<MapDocument> GenerateAsync(string projectPath, string repositoryRoot, string appId, string appVersion, string sourceRevision, string? texts = null, CancellationToken ct = default) =>
        Generate(await ExactBuild.LoadAsync(projectPath, repositoryRoot, texts: texts, ct: ct), appId, appVersion, sourceRevision);

    public static MapDocument Generate(ExactBuild build, string appId, string appVersion, string sourceRevision)
    {
        var x = new UiExtractor(build).Run();
        var map = new MapDocument
        {
            Build = new BuildIdentity(appId, appVersion, sourceRevision, build.TargetFramework, build.Fingerprint),
            Evidence = x.Evidence, Nodes = x.Nodes, Edges = x.Edges, Inventory = x.Inventory, Problems = x.Problems, Features = FeatureBuilder.Build(x),
        };
        MapValidator.ThrowIfInvalid(map);
        return map;
    }
}
