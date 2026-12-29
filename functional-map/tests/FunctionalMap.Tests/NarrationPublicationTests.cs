using System.Collections.Immutable;
using FunctionalMap.Postgres;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using Npgsql;

namespace FunctionalMapTests;

[Trait("Category", "Postgres")]
public sealed class NarrationPublicationTests
{
    private sealed class Speech : ISpeechSynthesizer, IClipDecoder
    {
        public int Calls;
        public string Id => "test";
        public IReadOnlyList<VoiceSupport> Voices => [new("m", "v", "es-ES", 24000, "audio/mpeg", 5000, true, false, false)];
        public Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new SpeechResult([1, 2, 3], []));
        }
        public Task<DecodedClip> DecodeAsync(ImmutableArray<byte> audio, CancellationToken ct) =>
            Task.FromResult(new DecodedClip("audio/mpeg", 24000, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Publication_is_scoped_atomic_and_independent_of_the_legacy_pointer()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("FUNCTIONALMAP_DATABASE")
            ?? throw new InvalidOperationException("Run tests/run-functional-map.sh."));
        var maps = new MapStore(db);
        await maps.MigrateAsync();
        var storage = new PostgresManifestStore(db);
        await storage.MigrateAsync();
        var app = Guid.NewGuid().ToString("N");
        var scope = new NarrationScope("tenant", app);
        var deployment = new GuideDeployment(scope.TenantId, app, "v1", "es-ES", null);
        var first = await maps.StageAsync(MapValidatorTests.Sample(app));
        var second = await maps.StageAsync(MapValidatorTests.Sample(app, title: "Registrar persona"));
        var permissions = new Dictionary<string, string> { ["customers.create"] = "create" };
        var speech = new Speech();
        var clips = new MemoryClipStore();
        var generator = new NarrationGenerator(scope, [speech], clips, speech);
        ValueTask<GuideEdition> Resolve(Guid id, string revision) =>
            storage.PrepareAsync(id, deployment, revision, permissions, k => new LexicalInterpreter(k));
        var resources = new PublicationResources((m, _) => Resolve(Guid.Parse(m.Snapshot), m.TextRevision));
        Task<NarrationPublisher> Open() => NarrationPublisher.OpenAsync(generator, new(_ => 0), resources, storage);
        var pub = await Open();
        var old = await Resolve(first, "one");
        var next = await Resolve(second, "two");
        NarrationEdition Edition(GuideEdition guide) => new(guide, [NarrationApproval.Step(scope, "es-ES",
            Assert.Single(guide.Catalog!.Variants), new("test", "m", "v", "es-ES", "1", 24000))]);
        var v1 = await pub.PublishAsync(await pub.SimulateAsync([Edition(old)]));
        await maps.PublishAsync(second);
        var q = new ProductKnowledgeQuery(app, "v1", "crear cliente", new HashSet<string> { "create" }) { Locale = "es-ES" };
        Assert.True(await old.Knowledge.IsAvailableAsync(app, "v1", default));
        Assert.False(await old.Knowledge.IsAvailableAsync(app, "v2", default));
        Assert.Equal("Crear cliente", Assert.Single((await old.Knowledge.FindAsync(q, default)).Features).Title);
        Assert.True((await old.Knowledge.FindAsync(q with { Capabilities = new HashSet<string>() }, default)).RestrictedMatch);
        Assert.Empty((await old.Knowledge.ListAsync(q with { Locale = "en-US" }, default)).Allowed);
        var v2 = await pub.PublishAsync(await pub.SimulateAsync([Edition(next)]));
        Assert.Equal(1, speech.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await storage.CommitAsync(v1.Revision, v1, default));
        Assert.Null(await storage.LoadAsync(new("other", app), default));
        Assert.Equal(v2.Revision, (await storage.LoadAsync(scope, default))!.Revision);
        await using var counts = db.CreateCommand("""
            SELECT (SELECT count(*) FROM fm_audio_assets WHERE app_id=$1),
                   (SELECT count(*) FROM fm_step_narrations WHERE app_id=$1),
                   (SELECT count(*) FROM fm_guide_editions WHERE app_id=$1)
            """);
        counts.Parameters.Add(new() { Value = app });
        await using (var reader = await counts.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt64(0));
            Assert.Equal(2, reader.GetInt64(1));
            Assert.Equal(2, reader.GetInt64(2));
        }
        var reopened = await Open();
        await reopened.RollbackAsync("v1", v2.Revision);
        var active = Assert.Single(Assert.Single((await storage.LoadAsync(scope, default))!.Builds).Current);
        Assert.Equal(first.ToString("D"), active.Snapshot);
        Assert.Equal("Registrar persona", Assert.Single((await next.Knowledge.ListAsync(q, default)).Allowed).Title);
        Assert.Equal("Registrar persona", Assert.Single((await new PostgresKnowledge(db, permissions).ListAsync(q, default)).Allowed).Title);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pub.SimulateAsync([Edition(old with { Snapshot = second.ToString("D") })]));
    }
}
