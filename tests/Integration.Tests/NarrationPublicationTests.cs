using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using Microsoft.Extensions.Time.Testing;

namespace Integration.Tests;

public sealed partial class NarrationPublicationTests : IDisposable
{
    private static readonly NarrationScope Scope = new("t_1", "fictional");
    private static readonly GuideDeployment Deployment = new(Scope.TenantId, Scope.AppId, FakeApp.Version, "es-ES", null);
    private readonly string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider clock = new();
    private readonly MemoryClipStore memory = new();
    private readonly Speech speech = new();

    private sealed class CaptureOrder : IGuidePlayback
    {
        public GuideOrder? Order;
        public readonly TaskCompletionSource<GuideOrder> Destination = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Explain(AgentCommand command, string text) => Order = new(command.SessionId, command.CommandId,
            command.Sequence, command.ExpectedRevision, command.Target);
        public void Move(AgentCommand command) => Destination.TrySetResult(new(command.SessionId, command.CommandId,
            command.Sequence, command.ExpectedRevision, command.Target));
        public void Interrupt() => Order = null;
    }

    [Fact]
    public void Drag_continuity_requires_the_exact_authorized_destination_order_and_persists_into_wait() => UiThread.Run(async () =>
    {
        var feature = FakeApp.Create with
        {
            Adaptive = true,
            Steps = [FakeApp.Create.Steps[1] with { Explanation = "Arrastra.", DropOn = FakeApp.Nav }]
        };
        var knowledge = new InMemoryKnowledge(Scope.AppId, FakeApp.Version, [feature]);
        var catalog = GuideCatalog.Compile("drag", "es-ES", [feature], (_, _) => true);
        var edition = new GuideEdition(Deployment, "drag", knowledge, new LexicalInterpreter(knowledge)) { Catalog = catalog };
        var approval = NarrationApproval.Step(Scope, "es-ES", Assert.Single(catalog.Variants),
            new("test", "model", "voice", "es-ES", "v1", 24000));
        var publisher = await Open();
        await Publish(publisher, new NarrationEdition(edition, [approval]));
        await using var tab = new GuidePublicationTests.Tab(FakeApp.CreateHost(), publisher.Publication(Deployment));
        var capture = new CaptureOrder();
        tab.Client.Engine.Playback = capture;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.Client.Engine.StateChanged += () =>
        {
            if (tab.Client.Engine.State == SessionState.WaitingForUser) waiting.TrySetResult();
        };
        Assert.True(await tab.OpenAsync());
        await tab.Client.AskAsync("crear un cliente");
        var movement = await capture.Destination.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var explanation = Assert.IsType<GuideOrder>(capture.Order);
        var who = FakeApp.User(false, "customers.write");
        var active = Assert.IsType<GuideAttempt>(tab.Surface.ExplanationFor(who, explanation));
        Assert.Equal(FakeApp.Open, active.Source);
        Assert.Equal(FakeApp.Nav, active.Destination);
        Assert.NotNull(active.Wait);
        Assert.Equal(active.Id, tab.Surface.ExplanationFor(who, movement, true)?.Id);
        Assert.Null(tab.Surface.ExplanationFor(who, movement with { Target = FakeApp.Open }, true));
        Assert.Null(tab.Surface.ExplanationFor(who, movement with { Sequence = movement.Sequence + 1 }, true));
        Assert.Null(tab.Surface.ExplanationFor(who, explanation, true));
        Assert.Single(tab.App.Said);
    });

    [Theory]
    [InlineData("es-ES", false)]
    [InlineData("es-ES", true)]
    [InlineData("en-US", false)]
    [InlineData("en-US", true)]
    public void Repeated_step_ids_resolve_only_the_current_feature_language_and_scope(string locale, bool second) => UiThread.Run(async () =>
    {
        var en = locale == "en-US";
        ProductFeature Feature(string id, string title, string text) => FakeApp.Create with
        {
            Id = id, Title = title, Aliases = [], Facts = [], RequiredCapability = "customers.write",
            Steps = [FakeApp.Create.Steps[1] with { Explanation = text }]
        };
        ProductFeature[] features =
        [
            Feature("a", en ? "Create customer" : "Crear cliente", en ? "Select New." : "Pulsa Nuevo."),
            Feature("b", en ? "Prepare order" : "Preparar pedido", en ? "Choose New." : "Elige Nuevo.")
        ];
        var deployment = Deployment with { Locale = locale };
        var catalog = GuideCatalog.Compile("dual", locale, features, (_, _) => true);
        var provider = new InMemoryKnowledge(Scope.AppId, FakeApp.Version, features);
        var guide = new GuideEdition(deployment, "dual", provider, new LexicalInterpreter(provider)) { Catalog = catalog };
        var voice = new VoiceProfile("test", "model", "voice", locale, "v1", 24000);
        var publisher = await Open();
        await Publish(publisher, new NarrationEdition(guide, [.. catalog.Variants.Select(v => NarrationApproval.Step(Scope, locale, v, voice))]));
        var expected = features[second ? 1 : 0];
        await using var tab = new GuidePublicationTests.Tab(FakeApp.CreateHost(), publisher.Publication(deployment), locale);
        var capture = new CaptureOrder();
        tab.Client.Engine.Playback = capture;
        Assert.True(await tab.OpenAsync());
        await tab.Client.AskAsync(expected.Title);
        await tab.App.Until(() => tab.App.Said.Count > 0);
        var order = Assert.IsType<GuideOrder>(capture.Order);
        var user = FakeApp.User(false, "customers.write");
        Assert.Null(tab.Surface.ExplanationFor(user with { TenantId = "other" }, order));
        Assert.Null(tab.Surface.ExplanationFor(FakeApp.User(), order));
        var attempt = Assert.IsType<GuideAttempt>(tab.Surface.ExplanationFor(user, order));
        var link = Assert.IsType<NarrationLink>(NarrationPublisher.ResolveLink(attempt));
        Assert.Equal(expected.Id, link.Approval.FeatureId);
        Assert.Equal("open", link.Approval.StepId);
        Assert.Equal(locale, link.Approval.Locale);
        Assert.Equal(expected.Steps[0].Explanation, link.Approval.Text);
        Assert.Equal(FakeApp.Open, attempt.Source);
        Assert.Null(NarrationPublisher.ResolveLink(attempt with { Feature = second ? "a" : "b" }));
    });

    [Fact]
    public void Https_delivery_requires_the_bound_order_and_live_surface_even_after_republication() => UiThread.Run(async () =>
    {
        using var key = ECDsa.Create();
        using var cert = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        var publisher = await Open();
        var release = await Publish(publisher, Edition("one", "Primera."));
        var link = Assert.Single(Assert.Single(Assert.Single(release.Builds).Current).Links);
        await using var f = new SemaTrailFixture(enabled: false, certificate: cert, publication: publisher.Publication(Deployment));
        using var revoked = new CancellationTokenSource();
        NarrationAccess Access(SemaTrailFixture.Tab tab) => new(tab.Surface, tab.User, clock.GetUtcNow().AddMinutes(5), revoked.Token);
        const string origin = "https://app.example";
        NarrationEndpoint NewEndpoint() => new(origin, memory, http => new(http.Request.Headers.Authorization == f.A.Key ?
            Access(f.A) : http.Request.Headers.Authorization == f.B.Key ? Access(f.B) : null), clock);
        var endpoint = NewEndpoint();
        f.MapProbe(http => endpoint.HandleAsync(http));
        await f.StartAsync();
        await using var a = await f.ConnectAsync(f.A);
        await using var b = await f.ConnectAsync(f.B);
        var capture = new CaptureOrder();
        a.Engine.Playback = capture;
        await a.AskAsync("crear un cliente");
        await f.A.App.Until(() => f.A.App.Said.Count > 0);
        var order = Assert.IsType<GuideOrder>(capture.Order);
        using var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => cert.Equals(peer)
        }) { BaseAddress = new UriBuilder(f.Endpoint) { Scheme = "https" }.Uri };
        async Task<HttpResponseMessage> Read(string token, string op, GuideOrder target, string? auth = null, string site = origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/probe") { Content = JsonContent.Create(target) };
            await request.Content.LoadIntoBufferAsync();
            request.Headers.Add("Authorization", auth ?? f.A.Key);
            request.Headers.Add("Origin", site);
            request.Headers.Add("X-IA-Operation", op);
            request.Headers.Add("X-IA-Proof", token);
            return await client.SendAsync(request);
        }
        var token = endpoint.IssueProof(Access(f.A));
        endpoint = NewEndpoint();
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order)).StatusCode);
        var original = f.A.User;
        token = endpoint.IssueProof(Access(f.A));
        foreach (var other in new[] { original with { UserId = "other" }, original with { TenantId = "other" },
            original with { Capabilities = new HashSet<string>(original.Capabilities) { "extra" } } })
        {
            f.A.User = other;
            Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order)).StatusCode);
        }
        f.A.User = original;
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order)).StatusCode);
        token = endpoint.IssueProof(Access(f.A));
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order, f.B.Key)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order, site: "https://else.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order with { Revision = order.Revision + 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order with { Target = FakeApp.Name })).StatusCode);
        await Publish(publisher, Edition("two", "Segunda."));
        await Publish(publisher, Edition("three", "Tercera."));
        using var received = await Read(token, "clip", order);
        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
        Assert.True(received.Headers.CacheControl!.NoStore);
        Assert.Equal(link.TextSha256, received.Headers.GetValues("X-IA-Text").Single());
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes("Primera.")), await received.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(token, "clip", order)).StatusCode);
        var grant = received.Headers.GetValues("X-IA-Grant").Single();
        Assert.Equal(HttpStatusCode.NoContent, (await Read(grant, "check", order)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(grant, "move", order)).StatusCode);
        await revoked.CancelAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(grant, "check", order)).StatusCode);
        f.A.App.Click(FakeApp.Open);
        Assert.Null(capture.Order);
        Assert.DoesNotContain(f.A.App.Wire, m => m.Contains(grant, StringComparison.Ordinal));
    });

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    private sealed class Speech : ISpeechSynthesizer, IClipDecoder
    {
        public int Calls;
        public int FailOn;
        public Task? PauseDecode;
        public string Id => "test";
        public IReadOnlyList<VoiceSupport> Voices => new[] { "es-ES", "en-US" }
            .Select(locale => new VoiceSupport("model", "voice", locale, 24000, "audio/mpeg", 5000, true, false, false)).ToArray();
        public Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) == FailOn) throw new TransientSynthesisException("interrupted");
            return Task.FromResult(new SpeechResult([.. SHA256.HashData(Encoding.UTF8.GetBytes(request.Input))], []));
        }
        public async Task<DecodedClip> DecodeAsync(ImmutableArray<byte> audio, CancellationToken ct)
        {
            if (PauseDecode is { } pause) await pause.WaitAsync(ct);
            return new DecodedClip("audio/mpeg", 24000, TimeSpan.FromSeconds(1));
        }
    }

    private Task<NarrationPublisher> Open(IClipRepository? archive = null, PublicationResources? resources = null, GenerationPolicy? policy = null) =>
        NarrationPublisher.OpenAsync(new(Scope, [speech], archive ?? memory, speech), policy ?? new(_ => 0, Parallelism: 1),
            resources, clock: clock);

    private static NarrationEdition Edition(string revision, string text, string locale = "es-ES", string? closing = null,
        string? mapVersion = null, string? controls = null)
    {
        var feature = FakeApp.Create with
        {
            Steps = [FakeApp.Create.Steps[1] with { Explanation = text }], Closing = closing,
            Aliases = ["nuevo cliente", "alta especial"]
        };
        var knowledge = new InMemoryKnowledge(Scope.AppId, FakeApp.Version, [feature]);
        var catalog = GuideCatalog.Compile(revision, locale, [feature], (_, _) => true);
        var guide = new GuideEdition(Deployment with { Locale = locale, ControlsRevision = controls }, revision,
            knowledge, new LexicalInterpreter(knowledge)) { Catalog = catalog, PublicMapVersion = mapVersion };
        var voice = new VoiceProfile("test", "model", "voice", locale, "v1", 24000);
        var first = NarrationApproval.Step(Scope, locale, catalog.Variants.Single(), voice);
        return new(guide, closing is null ? [first] : [first, NarrationApproval.Closing(Scope, catalog, feature.Id, voice)]);
    }

    private static async Task<PublicationState> Publish(NarrationPublisher publisher, params NarrationEdition[] editions) =>
        await publisher.PublishAsync(await publisher.SimulateAsync(editions));

    [Fact]
    public async Task Incremental_generation_groups_duplicates_and_only_changes_the_affected_language()
    {
        var p = await Open();
        var es = Edition("es", "Crear.", closing: "Crear.");
        var en = Edition("en", "Create.", "en-US");
        var first = await p.SimulateAsync([es, en]);
        Assert.Equal(0, speech.Calls);
        Assert.Equal(2, first.Missing);
        Assert.Equal(3, first.Coverage.Sum(c => c.Approved));
        var state = await p.PublishAsync(first);
        Assert.Equal(2, speech.Calls);
        var second = await p.SimulateAsync([en, es]);
        Assert.Equal(0, second.Missing);
        Assert.All(second.Variants, v => Assert.True(v.Reusable));
        Assert.Equal(state.Revision, (await p.PublishAsync(second)).Revision);
        Assert.Equal(0, second.Calls);
        var next = await p.SimulateAsync([Edition("es2", "Crear.", closing: "Fin."), en]);
        Assert.Equal(1, next.Missing);
        await p.PublishAsync(next);
        Assert.Equal(3, speech.Calls);
        var newVoice = en with { Approvals = [en.Approvals[0] with { Profile = en.Approvals[0].Profile with { Revision = "v2" } }] };
        await Publish(p, es, newVoice);
        Assert.Equal(4, speech.Calls);
        await Publish(p, es, en);
        Assert.Equal(4, speech.Calls);
    }

    [Fact]
    public async Task One_hundred_distinct_steps_in_two_languages_need_two_hundred_calls_only_once()
    {
        NarrationEdition Many(string locale)
        {
            var feature = FakeApp.Create with
            {
                Steps = [.. Enumerable.Range(1, 100).Select(i => FakeApp.Create.Steps[1] with
                    { Id = "step-" + i, Explanation = locale == "es-ES" ? $"Paso {i}." : $"Step {i}." })]
            };
            var catalog = GuideCatalog.Compile(locale, locale, [feature], (_, _) => true);
            var provider = new InMemoryKnowledge(Scope.AppId, FakeApp.Version, [feature]);
            var guide = new GuideEdition(Deployment with { Locale = locale }, locale, provider, new LexicalInterpreter(provider))
                { Catalog = catalog };
            var profile = new VoiceProfile("test", "model", "voice", locale, "1", 24000);
            return new(guide, [.. catalog.Variants.Select(v => NarrationApproval.Step(Scope, locale, v, profile))]);
        }
        var p = await Open(policy: new(_ => 0));
        var es = Many("es-ES");
        var en = Many("en-US");
        await Publish(p, es, en);
        Assert.Equal(200, speech.Calls);
        await Publish(p, es, en);
        Assert.Equal(200, speech.Calls);
    }

    [Fact]
    public async Task Required_locales_and_public_projection_are_checked_before_spending()
    {
        var p = await Open(policy: new(_ => 0) { RequiredLocales = ["es-ES", "en-US"] });
        var es = Edition("es", "Crear.");
        var en = Edition("en", "Create.", "en-US");
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SimulateAsync([es]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SimulateAsync([es, en with { Strict = false }]));
        var adaptive = new InMemoryKnowledge(Scope.AppId, FakeApp.Version, [FakeApp.Create with { Adaptive = true }]);
        var incompatible = es with { Guide = es.Guide with { PublicMapVersion = "v1", Knowledge = adaptive } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SimulateAsync([incompatible, en]));
        Assert.Equal(0, speech.Calls);
        await Publish(p, es, en);
        Assert.Equal(2, speech.Calls);
    }

    [Fact]
    public async Task Directory_has_one_coordinator_and_cleanup_waits_for_rollback_and_readers()
    {
        using var files = new DirectoryClipStore(folder, Scope);
        var publisher = await Open(files);
        Assert.Throws<IOException>(() => new DirectoryClipStore(folder, Scope));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(files));
        using var other = new DirectoryClipStore(folder, new(Scope.TenantId, "another-app"));
        var first = await Publish(publisher, Edition("one", "Uno."));
        var key = Assert.Single(Assert.Single(Assert.Single(first.Builds).Current).Links).Asset.Key;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await other.ReadAsync(key, default));
        await Publish(publisher, Edition("two", "Dos."));
        await Publish(publisher, Edition("three", "Tres."));
        Assert.Equal(1, (await publisher.CleanupAsync()).Candidates);
        clock.Advance(TimeSpan.FromDays(2));
        await using (await files.RetainAsync(key, default))
        {
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            speech.PauseDecode = resume.Task;
            var rollback = publisher.RollbackAsync(FakeApp.Version, publisher.State.Revision);
            var cleanup = publisher.CleanupAsync(true);
            Assert.False(rollback.IsCompleted);
            Assert.False(cleanup.IsCompleted);
            resume.SetResult();
            await rollback.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, (await cleanup).Removed);
            Assert.NotNull(await files.ReadAsync(key, default));
            Assert.Equal("two", Assert.Single(Assert.Single(publisher.State.Builds).Current).Snapshot);
        }
        Assert.Equal(1, (await publisher.CleanupAsync()).Candidates);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, (await publisher.CleanupAsync(true)).Removed);
        Assert.Equal(2, (await files.ListAsync(Scope, default)).Count);
    }

    [Fact]
    public async Task Cleanup_only_removes_abandoned_temporary_files_after_the_grace_period()
    {
        using (var files = new DirectoryClipStore(folder, Scope))
            await Publish(await Open(files), Edition("one", "Uno."));
        var root = Assert.Single(Directory.GetDirectories(folder));
        var abandoned = Path.Combine(root, new string('a', 64) + ".clip." + Guid.NewGuid().ToString("N") + ".tmp");
        var unrelated = Path.Combine(root, "unrelated.tmp");
        await File.WriteAllTextAsync(abandoned, "unpublished");
        await File.WriteAllTextAsync(unrelated, "private");
        using var reopened = new DirectoryClipStore(folder, Scope);
        var p = await Open(reopened, new((_, _) => new(Edition("one", "Uno.").Guide)));
        Assert.Equal(1, (await p.CleanupAsync()).Candidates);
        Assert.True(File.Exists(abandoned));
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, (await p.CleanupAsync(true)).Removed);
        Assert.False(File.Exists(abandoned));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task Strict_coverage_budget_and_quota_fail_before_the_first_call()
    {
        var p = await Open(policy: new(_ => 0.1m, QuotaBytes: 10, Retries: 1));
        var es = Edition("es", "Crear.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SimulateAsync([es with { Approvals = [] }]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SimulateAsync([es, es]));
        var batch = await p.SimulateAsync([es]);
        Assert.Equal(0.2m, batch.MaxCost);
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishAsync(batch, 0.1m));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishAsync(batch, 0.2m));
        var optional = await p.SimulateAsync([es with { Approvals = [], Strict = false }]);
        Assert.Null(Assert.Single(optional.Variants).Key);
        var text = await p.PublishAsync(optional);
        Assert.Null(Assert.Single(Assert.Single(text.Builds).Current).MediaRevision);
        Assert.Equal(0, speech.Calls);
    }

    [Fact]
    public async Task Only_transient_errors_retry_with_the_reserved_budget_and_progressive_delay()
    {
        var p = await Open(policy: new(_ => 0.1m, Retries: 1));
        var batch = await p.SimulateAsync([Edition("one", "Uno.")]);
        speech.FailOn = 1;
        var publishing = p.PublishAsync(batch, 0.2m);
        for (int i = 0; i < 100 && !publishing.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(10);
        }
        await publishing.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, batch.Calls);
        Assert.Equal(1, batch.Uncertain);
        Assert.Equal(0.2m, batch.CommittedCost);
    }

    [Fact]
    public async Task Stale_worker_cannot_duplicate_calls_or_replace_an_active_edition()
    {
        var p = await Open();
        var one = await p.SimulateAsync([Edition("a", "Pulsa.")]);
        var two = await p.SimulateAsync([Edition("a", "Pulsa.")]);
        var tasks = new[] { p.PublishAsync(one), p.PublishAsync(two) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.WhenAll(tasks));
        await Assert.Single(tasks, t => t.IsCompletedSuccessfully);
        Assert.Equal(1, speech.Calls);
        var outdated = p.State.Revision;
        await Publish(p, Edition("b", "Nuevo."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.RollbackAsync(FakeApp.Version, outdated));
        Assert.Equal("b", Assert.Single(Assert.Single(p.State.Builds).Current).Snapshot);
    }

    [Fact]
    public async Task Restart_resumes_only_incomplete_work_and_repairs_only_the_damaged_file()
    {
        var first = Edition("first", "Anterior.");
        var second = Edition("second", "Nuevo.", closing: "Termina.");
        using (var files = new DirectoryClipStore(folder, Scope))
        {
            var p = await Open(files);
            await Publish(p, first);
            speech.FailOn = 3;
            var batch = await p.SimulateAsync([second]);
            await Assert.ThrowsAsync<TransientSynthesisException>(() => p.PublishAsync(batch));
            Assert.Equal(1, batch.Uncertain);
            Assert.Equal("first", Assert.Single(Assert.Single(p.State.Builds).Current).Snapshot);
        }
        using var reopened = new DirectoryClipStore(folder, Scope);
        var recovered = await Open(reopened, new((m, _) => new(m.Snapshot == "first" ? first.Guide : second.Guide)));
        Assert.Equal("first", Assert.Single(Assert.Single(recovered.State.Builds).Current).Snapshot);
        var retry = await recovered.SimulateAsync([second]);
        Assert.Equal(1, retry.Missing);
        var updated = await recovered.PublishAsync(retry);
        Assert.Equal(4, speech.Calls);
        var links = Assert.Single(Assert.Single(updated.Builds).Current).Links;
        var file = Directory.GetFiles(folder, links[0].Asset.Key.Fingerprint + ".clip", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, "damaged");
        var repair = await recovered.SimulateAsync([second]);
        Assert.Equal(1, repair.Missing);
        Assert.Equal("damaged", await File.ReadAllTextAsync(file));
        await recovered.PublishAsync(repair);
        Assert.Equal(5, speech.Calls);
        Assert.Equal(links[0].Asset.Sha256, (await reopened.ReadAsync(links[0].Asset.Key, default))!.Info.Sha256);
        await recovered.RollbackAsync(FakeApp.Version, recovered.State.Revision);
        Assert.Equal("first", Assert.Single(Assert.Single(recovered.State.Builds).Current).Snapshot);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Changed_controls_between_simulation_and_activation_preserve_the_old_release()
    {
        byte[] deployed = [1, 2, 3];
        var hash = Convert.ToHexStringLower(SHA256.HashData(deployed));
        var p = await Open(resources: new(ReadControls: (_, _) => new(deployed)));
        var old = await Publish(p, Edition("previous", "Uno.", controls: hash));
        var next = await p.SimulateAsync([Edition("next", "Dos.", controls: hash)]);
        deployed = [4];
        await Assert.ThrowsAsync<InvalidDataException>(() => p.PublishAsync(next));
        Assert.Equal(old.Revision, p.State.Revision);
        await Assert.ThrowsAsync<InvalidDataException>(() => p.SimulateAsync([Edition("next", "Dos.", controls: hash)]));
    }

    [Fact]
    public void Open_sessions_pin_their_guide_and_assets_across_publication_rollback_and_cleanup() => UiThread.Run(async () =>
    {
        var p = await Open();
        var host = FakeApp.CreateHost();
        var publication = p.Publication(Deployment);
        await Publish(p, Edition("a", "Primera."));
        await using var old = new GuidePublicationTests.Tab(host, publication);
        Assert.True(await old.OpenAsync());
        var second = await Publish(p, Edition("b", "Segunda."));
        await using (var tab = new GuidePublicationTests.Tab(host, publication))
        {
            Assert.True(await tab.OpenAsync());
            await p.RollbackAsync(FakeApp.Version, second.Revision);
            await using var restored = new GuidePublicationTests.Tab(host, publication);
            Assert.True(await restored.OpenAsync());
            await Publish(p, Edition("c", "Tercera."));
            await Publish(p, Edition("d", "Cuarta."));
            await old.Client.AskAsync("Crear un cliente");
            await tab.Client.AskAsync("Crear un cliente");
            await restored.Client.AskAsync("Crear un cliente");
            await old.App.Until(() => old.App.Said.Count > 0);
            await tab.App.Until(() => tab.App.Said.Count > 0);
            await restored.App.Until(() => restored.App.Said.Count > 0);
            Assert.Equal("Primera.", old.App.Said[0]);
            Assert.Equal("Segunda.", tab.App.Said[0]);
            Assert.Equal("Primera.", restored.App.Said[0]);
            Assert.Equal(0, (await p.CleanupAsync()).Candidates);
        }
        Assert.Equal(1, (await p.CleanupAsync()).Candidates);
        Assert.Equal(0, (await p.CleanupAsync(true)).Removed);
        clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(1, (await p.CleanupAsync(true)).Removed);
        Assert.Equal(0, (await p.CleanupAsync(true)).Removed);
        Assert.Equal(3, (await memory.ListAsync(Scope, default)).Count);
    });

    [Fact]
    public async Task A_rescued_shared_clip_is_not_removed_by_an_old_sweep()
    {
        var p = await Open();
        var a = Edition("a", "Mismo.", closing: "Mismo.");
        await Publish(p, a);
        await Publish(p, Edition("b", "Otro."));
        await Publish(p, Edition("c", "Tercero."));
        Assert.Equal(1, (await p.CleanupAsync()).Candidates);
        clock.Advance(TimeSpan.FromDays(2));
        await Publish(p, a);
        Assert.Equal(0, (await p.CleanupAsync(true)).Removed);
        Assert.Equal(3, speech.Calls);
    }

    [Fact]
    public void The_external_consumer_keeps_the_approved_projection_after_the_publication_changes() => UiThread.Run(async () =>
    {
        var p = await Open();
        await Publish(p, Edition("a", "Primera.", mapVersion: "map-1"));
        await using var f = new SemaTrailFixture(publication: p.Publication(Deployment), resolve: tenant => p.PublicVersion(tenant, FakeApp.Version));
        await f.StartAsync();
        await using var tab = await f.ConnectAsync(f.A);
        await using var consumer = await f.ConsumerAsync();
        await consumer.GrantAsync();
        await Publish(p, Edition("b", "Segunda.", mapVersion: "map-2"));
        var result = await consumer.ExchangeAsync("findFeatures", "features", new() { ["query"] = "alta especial" });
        Assert.Equal("map-1", result["mapVersion"]!.GetValue<string>());
        Assert.Single(result["features"]!.AsArray());
        var procedure = await consumer.ExchangeAsync("getProcedure", "procedure", SemaTrailFixture.Peer.Reference());
        Assert.Contains("Primera.", procedure.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Sha256", procedure.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(p, Edition("c", "Cambio.", mapVersion: "map-1")));
    });

    [Fact]
    public void A_change_during_consent_denies_the_consumer_request() => UiThread.Run(async () =>
    {
        var p = await Open();
        await Publish(p, Edition("a", "Inicial.", mapVersion: "map-1"));
        await using var f = new SemaTrailFixture(publication: p.Publication(Deployment), resolve: tenant => p.PublicVersion(tenant, FakeApp.Version));
        f.Confirm = async (request, _) =>
        {
            await Publish(p, Edition("b", "Otra.", mapVersion: "map-2"));
            return new SemaTrailApproval(request.Challenge, f.A.Surface, f.Permission.Token);
        };
        await f.StartAsync();
        await using var tab = await f.ConnectAsync(f.A);
        await using var consumer = await f.ConsumerAsync();
        await consumer.PendingAsync();
        Assert.Equal("NOT_AUTHORIZED", (await consumer.ReadAsync("protocolError"))["error"]!.GetValue<string>());
    });
}
