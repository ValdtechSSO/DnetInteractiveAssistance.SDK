using System.Text.Json;
using FunctionalMap;
using FunctionalMap.Postgres;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using Npgsql;

namespace FunctionalMapTests;

[Trait("Category", "Postgres")]
public class BilingualProviderTests
{
    private static JsonElement Read(string name) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "evaluation", name + ".v1.json")));

    [Theory]
    [InlineData("es", "es-ES")]
    [InlineData("en", "en-US")]
    public async Task Both_providers_return_the_same_authorized_intent_for_each_pair(string key, string locale)
    {
        await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("FUNCTIONALMAP_DATABASE")
            ?? throw new InvalidOperationException("Run tests/run-functional-map.sh."));
        var store = new MapStore(database);
        await store.MigrateAsync();
        var app = "pilot-" + Guid.NewGuid().ToString("N");
        var data = Read("bilingual");
        var aliases = Read("bilingual-aliases").EnumerateArray().ToDictionary(f => f.GetProperty("id").GetString()!, f => f.GetProperty(key).Deserialize<string[]>()!);
        var permissions = new Dictionary<string, string>();
        var features = data.GetProperty("features").EnumerateArray().Select(f =>
        {
            var names = f.GetProperty(key).Deserialize<string[]>()!;
            var id = f.GetProperty("id").GetString()!;
            if (f.TryGetProperty("capability", out var capability)) permissions[id] = capability.GetString()!;
            return new ProductFeature
            {
                Id = id, Title = names[0], Aliases = [.. names.Skip(1), .. aliases.GetValueOrDefault(id) ?? []],
                RequiredCapability = permissions.GetValueOrDefault(id), Steps = []
            };
        }).ToArray();
        var map = MapValidatorTests.Sample(app) with
        {
            Features = [.. features.Select(f => new MapFeature(f, new Dictionary<string, IReadOnlyList<string>>()))]
        };
        await store.PublishAsync(await store.StageAsync(map));
        var memory = new LexicalInterpreter(new InMemoryKnowledge(app, "v1", features));
        var postgres = new LexicalInterpreter(new PostgresKnowledge(database, permissions));
        foreach (var q in data.GetProperty("questions").EnumerateArray().Concat(Read("bilingual-check").EnumerateArray()))
        {
            var role = q.TryGetProperty("role", out var r) ? r.GetString()! : "admin";
            var grants = data.GetProperty("capabilities").GetProperty(role).Deserialize<HashSet<string>>()!;
            var request = new IntentRequest { Query = new(app, "v1", q.GetProperty(key).GetString()!, grants) { Locale = locale } };
            var expected = await memory.InterpretAsync(request, default);
            var actual = await postgres.InterpretAsync(request, default);
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.Features.Select(f => f.Id), actual.Features.Select(f => f.Id));
            Assert.All(actual.Features, f => Assert.True(!permissions.TryGetValue(f.Id, out var permission) || grants.Contains(permission)));
        }
    }
}
