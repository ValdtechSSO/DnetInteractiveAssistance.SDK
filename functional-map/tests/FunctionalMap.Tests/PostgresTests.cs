using FunctionalMap.Postgres;
using InteractiveAssistance.Agent;
using Npgsql;

namespace FunctionalMapTests;

/// <summary>Necesita FUNCTIONALMAP_DATABASE; tests/run-functional-map.sh arranca un PostgreSQL temporal.</summary>
[Trait("Category", "Postgres")]
public class PostgresTests
{
    private static readonly HashSet<string> Writer = ["customers.write"];
    private readonly NpgsqlDataSource database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("FUNCTIONALMAP_DATABASE") ?? throw new InvalidOperationException("Run tests/run-functional-map.sh."));
    private readonly string app = "app-" + Guid.NewGuid().ToString("N")[..8];
    private MapStore Store => new(database);
    private PostgresKnowledge Knowledge => new(database, new Dictionary<string, string> { ["customers.create"] = "customers.write" });

    private async Task<Guid> PublishAsync(string version = "v1", string fingerprint = "f1", string title = "Crear cliente", bool replace = false)
    {
        await Store.MigrateAsync();
        var id = await Store.StageAsync(MapValidatorTests.Sample(app, version, fingerprint, title));
        await Store.PublishAsync(id, replace);
        return id;
    }

    private Task<ProductKnowledgeResult> Find(string text, string version = "v1", HashSet<string>? capabilities = null) => Knowledge.FindAsync(new(app, version, text, capabilities ?? Writer), default).AsTask();

    [Fact]
    public async Task Editorial_publication_is_atomic_and_rejects_a_stale_pointer()
    {
        var first = await PublishAsync();
        var next = await Store.StageAsync(MapValidatorTests.Sample(app, title: "Nuevo cliente"));
        await using var connection = await database.OpenConnectionAsync();
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => MapStore.PublishInTransactionAsync(tx, next, null));
            await MapStore.PublishInTransactionAsync(tx, next, first);
            await tx.RollbackAsync();
        }
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await MapStore.PublishInTransactionAsync(tx, next, first);
            await tx.CommitAsync();
        }
        await using var stale = await connection.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => MapStore.PublishInTransactionAsync(stale, first, first));
        await MapStore.PublishInTransactionAsync(stale, first, next);
        await stale.CommitAsync();
        Assert.Equal("Crear cliente", Assert.Single((await Find("crear cliente")).Features).Title);
    }

    [Fact]
    public async Task Catalog_uses_the_requested_snapshot_even_if_another_is_published()
    {
        var old = await PublishAsync();
        var staged = await Store.StageAsync(MapValidatorTests.Sample(app, title: "Otro título"));
        var catalog = await Store.CompileCatalogAsync(staged, "es-ES");
        Assert.Empty(catalog.Unverified);
        Assert.Equal(new StepSource(staged.ToString("D"), "customers.create", "open"), Assert.Single(catalog.Variants).Source);
        Assert.NotEqual(old.ToString("D"), catalog.Snapshot);
        Assert.Equal("Crear cliente", Assert.Single((await Find("crear cliente")).Features).Title);
    }

    [Fact]
    public async Task Regional_search_respects_negations_and_permissions()
    {
        await PublishAsync(title: "Create a customer");
        var query = new ProductKnowledgeQuery(app, "v1", "create customers", Writer) { Locale = "en-US" };
        Assert.Single((await Knowledge.FindAsync(query, default)).Features);
        Assert.Empty((await Knowledge.FindAsync(query with { Text = "never create customers" }, default)).Features);
        Assert.True((await Knowledge.FindAsync(query with { Capabilities = new HashSet<string>() }, default)).RestrictedMatch);
    }

    [Theory]
    [InlineData("¿Cómo creo un cliente?", true)]
    [InlineData("AÑADO clientes", true)]
    [InlineData("borrar cliente", false)]
    [InlineData("¿Cuánto cuesta?", false)]
    [InlineData("", false)]
    [InlineData("'; DROP TABLE fm_nodes; --", false)]
    public async Task Lexical_search(string question, bool found)
    {
        await PublishAsync();
        Assert.Equal(found, (await Find(question)).Features.Count == 1);
    }

    [Fact]
    public async Task Builds_and_apps_never_mix()
    {
        await PublishAsync();
        Assert.True(await Knowledge.IsAvailableAsync(app, "v1", default));
        Assert.False(await Knowledge.IsAvailableAsync(app, "v2", default));
        Assert.Empty((await Find("crear cliente", "v2")).Features);
        Assert.Empty((await Knowledge.FindAsync(new("other", "v1", "crear cliente", Writer), default)).Features);
        await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = database.CreateCommand("INSERT INTO fm_published SELECT 'intruder', app_version, snapshot_id FROM fm_published WHERE app_id = $1");
            command.Parameters.Add(new() { Value = app });
            await command.ExecuteNonQueryAsync();
        });
    }

    [Fact]
    public async Task Missing_capability_only_reveals_that_there_is_a_restriction()
    {
        await PublishAsync();
        var result = await Find("crear cliente", capabilities: []);
        Assert.Empty(result.Features);
        Assert.True(result.RestrictedMatch);
    }

    [Fact]
    public async Task Listing_separates_by_capability_and_never_mixes_builds()
    {
        await PublishAsync();
        async Task<(int Allowed, int Restricted)> List(string version, HashSet<string> capabilities)
        {
            var listing = await Knowledge.ListAsync(new(app, version, "", capabilities), default);
            return (listing.Allowed.Count, listing.Restricted.Count);
        }
        Assert.Equal((1, 0), await List("v1", Writer));
        Assert.Equal((0, 1), await List("v1", []));
        Assert.Equal((0, 0), await List("v2", Writer));
    }

    [Fact]
    public async Task Staging_is_invisible_and_publishing_replaces_atomically()
    {
        await PublishAsync();
        await Store.StageAsync(MapValidatorTests.Sample(app, title: "Otro título"));
        Assert.Equal("Crear cliente", (await Find("añadir cliente")).Features[0].Title);
        await PublishAsync(title: "Otro título");
        Assert.Equal("Otro título", (await Find("añadir cliente")).Features[0].Title);
        await using var count = database.CreateCommand("SELECT count(*) FROM fm_snapshots WHERE app_id = $1 AND status = 'published'");
        count.Parameters.Add(new() { Value = app });
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Another_build_or_a_map_with_problems_does_not_replace_the_published_one()
    {
        await PublishAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(fingerprint: "f2", title: "Intruso"));
        var broken = await Store.StageAsync(MapValidatorTests.Sample(app) with { Problems = ["Duplicate target"] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.PublishAsync(broken));
        Assert.Equal("Crear cliente", (await Find("crear cliente")).Features[0].Title);
        await PublishAsync(fingerprint: "f2", title: "Sustituto", replace: true);
        Assert.Equal("Sustituto", (await Find("añadir cliente")).Features[0].Title);
    }
}
