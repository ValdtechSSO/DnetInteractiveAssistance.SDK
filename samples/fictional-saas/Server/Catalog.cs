using FunctionalMap;
using FunctionalMap.Postgres;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Npgsql;

namespace FictionalSaas.Server;

/// <summary>Lo que decide el producto y no se deduce del código: qué capacidad exige cada función y qué acciones admite el servidor.</summary>
internal static class Catalog
{
    private static readonly Target Open = new("customers.list", "customers.create.open");
    private static readonly Target Save = new("customers.create.dialog", "customers.create.save");

    private static readonly Dictionary<string, string> RequiredCapabilities = new() { ["customers.create"] = "customers.write", ["customers.import"] = "customers.write" };

    /// <summary>Catálogo generado desde el código: publicado en PostgreSQL, o un archivo para desarrollo. Sin ninguno no hay conocimiento.</summary>
    public static IProductKnowledgeProvider Load(IConfiguration configuration)
    {
        // Una elección explícita (variable o archivo) gana a la conexión de appsettings.
        var file = configuration["Map"];
        var database = configuration["FUNCTIONALMAP_DATABASE"] is { Length: > 0 } explicitly ? explicitly : string.IsNullOrEmpty(file) ? configuration.GetConnectionString("DefaultConnection") : null;
        if (!string.IsNullOrEmpty(database)) return new PostgresKnowledge(NpgsqlDataSource.Create(database), RequiredCapabilities);
        if (string.IsNullOrEmpty(file)) return new InMemoryKnowledge(BuildInfo.AppId, "none", []);
        return FromMap(MapSerializer.Read(File.ReadAllText(file)));
    }

    public static InMemoryKnowledge FromMap(MapDocument map)
    {
        return new InMemoryKnowledge(map.Build.AppId, map.Build.AppVersion, [.. map.Features.Select(f => f.Feature with { RequiredCapability = RequiredCapabilities.GetValueOrDefault(f.Feature.Id) })]);
    }

    public static AllowlistPolicy Policy { get; } = new(
        new Dictionary<string, HostAction>
        {
            ["customers.create.open"] = new(ActionImpact.Navigation),
            ["customers.create.demo-save"] = new(ActionImpact.BusinessWrite, "customers.write"),
        },
        new Dictionary<Target, string> { [Open] = "customers.create.open", [Save] = "customers.create.demo-save" },
        new Dictionary<string, string?> { ["customers.list"] = null });
}
