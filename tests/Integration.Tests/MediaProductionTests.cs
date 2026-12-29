using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using InteractiveAssistance.Transcription;
using Microsoft.Extensions.Time.Testing;

namespace Integration.Tests;

public sealed partial class MediaProductionTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private static readonly MediaGrant Grant = new("t_1", "fictional", FakeApp.Version, "es-ES",
        MediaUse.Dictation, "openai", "gpt-transcribe", "v1", "global", "vault/reference", "data-1",
        "profile-1", new(2025, 12, 31), 0.006m, 1, []);
    private MediaPlan Plan(params MediaGrant[] grants) => new("qa", "test-period", "operator",
        clock.GetUtcNow(), clock.GetUtcNow().AddHours(1), 1, [.. grants]);

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(Mirror);
        File.Delete(Restored);
    }

    [Fact]
    public void Strict_server_configuration_rejects_unapproved_or_ambiguous_scopes()
    {
        var plan = Plan(Grant);
        var json = JsonSerializer.Serialize(plan);
        Assert.Equal("qa", MediaPlan.Read(Encoding.UTF8.GetBytes(json), "qa", clock.GetUtcNow()).Environment);
        Assert.Throws<JsonException>(() => MediaPlan.Read(Encoding.UTF8.GetBytes(
            json.Insert(1, "\"ApiKey\":\"never-here\",")), "qa", clock.GetUtcNow()));
        Assert.Throws<JsonException>(() => MediaPlan.Read(Encoding.UTF8.GetBytes(
            json.Insert(1, "\"Environment\":\"qa\",")), "qa", clock.GetUtcNow()));
        foreach (var invalid in new[] { Plan(), Plan(Grant, Grant), Plan(Grant with { Use = MediaUse.Evaluation }),
            Plan(Grant with { ProfileApproval = "" }), Plan(Grant with { DataApproval = "" }),
            Plan(Grant with { UnitUsd = 0 }), Plan(Grant with { CredentialRef = "" }),
            plan with { Environment = "live" }, plan with { GlobalLimitUsd = 0 },
            plan with { StartsAt = clock.GetUtcNow().AddDays(1) }, plan with { ExpiresAt = clock.GetUtcNow() } })
            Assert.Throws<InvalidDataException>(() => MediaBudget.Create(path, invalid, "qa", clock));
        Assert.False(File.Exists(path));
        Assert.Throws<FileNotFoundException>(() => MediaBudget.Open(path, plan, "qa", clock));
    }

    [Fact]
    public async Task Concurrent_reservations_cannot_overspend_and_reopening_preserves_unknown_charges()
    {
        var first = Grant with { LimitUsd = 0.6m };
        var other = Grant with { TenantId = "second" };
        var plan = Plan(first, other);
        var key = Guid.NewGuid().ToString("N");
        using (var budget = MediaBudget.Create(path, plan, "qa", clock))
        {
            Assert.Throws<IOException>(() => MediaBudget.Open(path, plan, "qa", clock));
            Assert.Equal(MediaReservation.Reserved, budget.Reserve(first, key, .2m));
            var jobs = Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
                budget.Reserve(first, Guid.NewGuid().ToString("N"), .1m)));
            Assert.Equal(4, (await Task.WhenAll(jobs)).Count(r => r == MediaReservation.Reserved));
            Assert.Equal(MediaReservation.Exhausted, budget.Reserve(other, Guid.NewGuid().ToString("N"), .41m));
            Assert.Equal(MediaReservation.Reserved, budget.Reserve(other, Guid.NewGuid().ToString("N"), .4m));
            Assert.Equal(6, budget.Pending);
        }
        Assert.Throws<InvalidDataException>(() => MediaBudget.Open(path, plan with { GlobalLimitUsd = 2 }, "qa", clock));
        using (var reopened = MediaBudget.Open(path, plan, "qa", clock))
        {
            Assert.Equal(1, reopened.CommittedUsd);
            Assert.Equal(MediaReservation.Duplicate, reopened.Reserve(first, key, .2m));
            Assert.False(reopened.Reconcile(first, key, .21m));
            Assert.True(reopened.Reconcile(first, key, .05m));
            Assert.False(reopened.Reconcile(first, key, .01m));
        }
        using (var last = MediaBudget.Open(path, plan, "qa", clock))
        {
            Assert.Equal(.85m, last.CommittedUsd);
            Assert.Equal(.15m, last.Remaining(first));
            Assert.Equal(5, last.Pending);
            clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(0, last.Remaining(other));
            Assert.Equal(MediaReservation.Denied, last.Reserve(other, Guid.NewGuid().ToString("N"), .1m));
        }
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => MediaBudget.Open(path, plan, "qa", new FakeTimeProvider(plan.StartsAt)));
    }

    private sealed class Decoder : IDictationDecoder, IClipDecoder
    {
        public Task<DecodedClip> DecodeAsync(ImmutableArray<byte> audio, CancellationToken ct) =>
            Task.FromResult(new DecodedClip("audio/mpeg", 24000, TimeSpan.FromSeconds(1)));
        public Task<DictationMeasurement> MeasureAsync(DictationClip clip, CancellationToken ct) =>
            Task.FromResult(new DictationMeasurement(TimeSpan.FromSeconds(10), true));
    }

    private sealed class Transport : HttpMessageHandler
    {
        public int Calls;
        public string Response = "{\"text\":\"Pregunta de prueba\"}";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("Bearer example", request.Headers.Authorization!.ToString());
            if (request.RequestUri!.Host == "texttospeech.googleapis.com")
            {
                Assert.Equal("/v1beta1/text:synthesize", request.RequestUri.AbsolutePath);
                Body = await request.Content!.ReadAsStringAsync(ct);
            }
            return new(Status) { Content = new StringContent(Response, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Verified_provider_does_not_resolve_missing_permissions_or_accept_unreserved_audio()
    {
        using var budget = MediaBudget.Create(path, Plan(Grant), "qa", clock);
        Assert.Throws<InvalidOperationException>(() => OpenAITranscriber.ForGrant(budget,
            Grant with { AppId = "different" }, _ => throw new Exception("Unexpected credential lookup.")));
        using var missing = OpenAITranscriber.ForGrant(budget, Grant, _ => null);
        Assert.Empty(missing.Profiles);
        using var provider = OpenAITranscriber.ForGrant(budget, Grant, _ => "example");
        var request = new TranscriptionRequest(DictationId.New(), OpenAITranscriber.CandidateProfile,
            new(DictationFormat.WebMOpus, new byte[] { 1, 2, 3 }), ["es-ES"]);
        Assert.Equal(DictationError.Unavailable, (await provider.TranscribeAsync(request, default)).Error);
        Assert.Equal(0, budget.CommittedUsd);
    }

    [Fact]
    public async Task Evaluation_pair_keeps_audio_context_and_language_constant_and_counts_only_actual_dispatches()
    {
        var handler = new Transport();
        using var provider = new OpenAITranscriber("example", true, handler);
        var profile = Assert.Single(provider.Profiles);
        var bytes = new byte[] { 1, 2, 3 };
        var clip = new DictationClip(DictationFormat.WebMOpus, bytes);
        Assert.Throws<ArgumentException>(() => new TranscriptionPair(profile, "es-ES", clip, []));
        var pair = new TranscriptionPair(profile, "es-ES", clip, ["CSV"], "Menús");
        Assert.Equal(new TranscriptionSample(profile, "es-ES", clip, context: "Menús").Fingerprint, pair.Plain.Fingerprint);
        Assert.Equal(new TranscriptionSample(profile, "es-ES", clip, ["CSV"], "Menús").Fingerprint, pair.Glossary.Fingerprint);
        bytes[1] = 4;
        Assert.NotEqual(new TranscriptionPair(profile, "es-ES", clip, ["CSV"], "Menús").AudioSha256, pair.AudioSha256);
        var grant = Grant with { Use = MediaUse.Evaluation, Inventory = [pair.Plain.Fingerprint, pair.Glossary.Fingerprint] };
        using var budget = MediaBudget.Create(path, Plan(grant), "qa", clock);
        var decoder = new Decoder();
        var first = await pair.Plain.EvaluateMeasuredAsync(provider, decoder, budget, grant);
        Assert.True(first.Dispatched);
        Assert.Equal(TimeSpan.FromSeconds(10), first.Duration);
        Assert.True(first.ServerTime >= first.DecodeTime + first.ProviderTime);
        Assert.Equal(.001m, first.ReservedUsd);
        var repeat = await pair.Plain.EvaluateMeasuredAsync(provider, decoder, budget, grant);
        Assert.False(repeat.Dispatched);
        Assert.Equal(DictationError.Duplicate, repeat.Result.Error);
        Assert.Equal(0, repeat.ReservedUsd);
        handler.Status = HttpStatusCode.BadGateway;
        var second = await pair.Glossary.EvaluateMeasuredAsync(provider, decoder, budget, grant);
        Assert.True(second.Dispatched);
        Assert.Equal(DictationError.Uncertain, second.Result.Error);
        Assert.Equal(.001m, second.ReservedUsd);
        Assert.Equal(first.ReservedUsd + second.ReservedUsd, budget.CommittedUsd);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Evaluation_is_bound_to_exact_audio_and_terms_and_does_not_authorize_a_live_service()
    {
        var handler = new Transport();
        using var provider = new OpenAITranscriber("example", true, handler);
        var profile = Assert.Single(provider.Profiles);
        var data = new byte[] { 1, 2, 3 };
        var clip = new DictationClip(DictationFormat.WebMOpus, data);
        var plain = new TranscriptionSample(profile, "es-ES", clip);
        var vocabulary = new TranscriptionSample(profile, "es-ES", clip, ["CSV"]);
        var changed = new TranscriptionSample(profile, "es-ES", clip, ["CSV"], "Otro contexto");
        data[1] = 8;
        var altered = new TranscriptionSample(profile, "es-ES", clip);
        var grant = Grant with { Use = MediaUse.Evaluation, Inventory = [plain.Fingerprint, vocabulary.Fingerprint] };
        using var budget = MediaBudget.Create(path, Plan(grant), "qa", clock);
        var decoder = new Decoder();
        Assert.Throws<InvalidOperationException>(() => new TranscriptionService(provider, decoder, budget, grant));
        foreach (var sample in new[] { changed, altered })
            Assert.Equal(DictationError.Unauthorized, (await sample.EvaluateAsync(provider, decoder, budget, grant)).Error);
        Assert.Equal(0, handler.Calls);
        Assert.Equal("Pregunta de prueba", (await plain.EvaluateAsync(provider, decoder, budget, grant)).Draft);
        handler.Status = HttpStatusCode.BadGateway;
        Assert.Equal(DictationError.Uncertain, (await vocabulary.EvaluateAsync(provider, decoder, budget, grant)).Error);
        Assert.Equal(DictationError.Duplicate, (await vocabulary.EvaluateAsync(provider, decoder, budget, grant)).Error);
        Assert.Equal(.002m, budget.CommittedUsd);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public void Dictation_does_not_repeat_a_paid_attempt_after_restart_or_use_an_expired_profile() => UiThread.Run(async () =>
    {
        await using var f = new SemaTrailFixture(enabled: false);
        await f.StartAsync();
        await using var session = await f.ConnectAsync(f.A);
        var handler = new Transport();
        using var provider = new OpenAITranscriber("example", true, handler);
        using var revoked = new CancellationTokenSource();
        var id = DictationId.New();
        var plan = Plan(Grant);
        var clip = new DictationClip(DictationFormat.WebMOpus, new byte[] { 1, 2, 3 });
        DictationAccess Issue() => new(id, f.A.Surface, f.A.User, "fictional", FakeApp.Version, "es-ES",
            clock.GetUtcNow().AddMinutes(1), revoked.Token);
        using (var budget = MediaBudget.Create(path, plan, "qa", clock))
        {
            var service = new TranscriptionService(provider, new Decoder(), budget, Grant, clock);
            Assert.Empty(service.Formats("en-US"));
            Assert.Equal("Pregunta de prueba", (await service.TranscribeAsync(Issue(), clip, default)).Draft);
            Assert.Equal(.001m, budget.CommittedUsd);
        }
        using var reopened = MediaBudget.Open(path, plan, "qa", clock);
        var second = new TranscriptionService(provider, new Decoder(), reopened, Grant, clock);
        Assert.Equal(DictationError.Duplicate, (await second.TranscribeAsync(Issue(), clip, default)).Error);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(second.Formats("es-ES"));
        Assert.Equal(DictationError.Unauthorized, (await second.TranscribeAsync(Issue(), clip, default)).Error);
        Assert.Equal(1, handler.Calls);
    });

    [Theory]
    [InlineData("es-ES", "A", "Pulse Nuevo.", true, 200)]
    [InlineData("en-US", "F", "Choose New.", false, 200)]
    [InlineData("es-ES", "A", "Pulse Nuevo.", false, 403)]
    [InlineData("en-US", "F", "Choose New.", false, 429)]
    [InlineData("es-ES", "A", "Pulse Nuevo.", false, 502)]
    public async Task Closed_lot_sends_only_approved_input_and_reuses_the_clip(string locale, string suffix,
        string text, bool marks, int status)
    {
        var scope = new NarrationScope(Grant.TenantId, Grant.AppId);
        var voice = new VoiceProfile("google", "Neural2", locale + "-Neural2-" + suffix, locale, "v1", 24000);
        var feature = FakeApp.Create with { Steps = [FakeApp.Create.Steps[1] with { Explanation = text }], Closing = null };
        var knowledge = new InMemoryKnowledge(scope.AppId, FakeApp.Version, [feature]);
        var catalog = GuideCatalog.Compile("snap", locale, [feature], (_, _) => true);
        var guide = new GuideEdition(new(scope.TenantId, scope.AppId, FakeApp.Version, locale, null),
            "snap", knowledge, new LexicalInterpreter(knowledge)) { Catalog = catalog };
        var approval = NarrationApproval.Step(scope, locale, catalog.Variants.Single(), voice);
        if (marks) approval = approval with { Policy = CuePolicy.Required, Cues = [new("begin", 0)] };
        var edition = new NarrationEdition(guide, [approval]);
        IClipDecoder decoder = new Decoder();
        var audio = new byte[] { 1, 2, 3 };
        if (status == 200 && OperatingSystem.IsMacOS() &&
            Environment.GetEnvironmentVariable("IA_STT_MAC_VOICES") == "true" &&
            Environment.GetEnvironmentVariable("IA_FFMPEG") is { Length: > 0 } ffmpeg)
        {
            audio = await TranscriptionServerTests.Generate("-i pipe:0 -ar 24000 -ac 1 -c:a libmp3lame -f mp3", locale, text);
            decoder = new FfmpegMp3Decoder(ffmpeg);
        }
        var transport = new Transport
        {
            Status = (HttpStatusCode)status,
            Response = JsonSerializer.Serialize(new { audioContent = audio,
                timepoints = marks ? new[] { new { markName = "begin", timeSeconds = .1 } } : [] })
        };
        using var google = new GoogleCloudSpeech(
            [new("Neural2", voice.Voice, locale, 24000, "audio/mpeg", 5000, true, true, true)],
            (reference, _) =>
            {
                Assert.Equal(Grant.CredentialRef, reference);
                return ValueTask.FromResult("example");
            }, transport);
        var memory = new MemoryClipStore();
        var dry = new NarrationGenerator(scope, [google], memory, new Decoder());
        var selection = dry.Prepare(catalog, approval);
        await Assert.ThrowsAsync<InvalidOperationException>(() => dry.GenerateAsync(selection));
        await Assert.ThrowsAsync<InvalidOperationException>(() => google.SynthesizeAsync(selection.Request, default));
        Assert.Equal(0, transport.Calls);
        var grant = Grant with { Locale = locale, Use = MediaUse.Narration, Provider = google.Id,
            Model = voice.Model, Inventory = [selection.Key.Fingerprint], UnitUsd = .00001m };
        using var budget = MediaBudget.Create(path, Plan(grant), "qa", clock);
        var generator = new NarrationGenerator(scope, [google], memory, decoder) { Budget = budget };
        var publisher = await NarrationPublisher.OpenAsync(generator, new(_ => 0));
        var batch = await publisher.SimulateAsync([edition]);
        Assert.Equal(selection.InputBytes * grant.UnitUsd, batch.MaxCost);
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.StageAsync(batch));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(batch, batch.MaxCost));
        Assert.Equal(0, transport.Calls);
        if (status != 200)
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => publisher.StageAsync(batch, batch.MaxCost));
            Assert.Equal((HttpStatusCode)status, failure.StatusCode);
            Assert.Empty(publisher.State.Builds);
            Assert.Equal(1, budget.Pending);
            var retry = await publisher.SimulateAsync([edition]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.StageAsync(retry, retry.MaxCost));
            Assert.Equal(0, retry.Calls);
            Assert.Equal(1, transport.Calls);
            return;
        }
        await using var review = await publisher.StageAsync(batch, batch.MaxCost);
        Assert.Empty(publisher.State.Builds);
        var item = Assert.Single(review.Items);
        var decisions = review.Import(locale, JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { item.Key, Decision = "Approved", Note = text } }), "test-reviewer", clock.GetUtcNow());
        await publisher.PublishReviewedAsync(review, decisions);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(batch.MaxCost, budget.CommittedUsd);
        using var doc = JsonDocument.Parse(transport.Body!);
        var body = doc.RootElement;
        Assert.Equal(voice.Voice, body.GetProperty("voice").GetProperty("name").GetString());
        Assert.Equal(selection.Request.Input, body.GetProperty("input").GetProperty(marks ? "ssml" : "text").GetString());
        Assert.Equal(marks ? 1 : 0, body.GetProperty("enableTimePointing").GetArrayLength());
        var repeat = await publisher.SimulateAsync([edition]);
        Assert.Equal(0, repeat.Missing);
        await using var reused = await publisher.StageAsync(repeat);
        await publisher.PublishReviewedAsync(reused, decisions);
        Assert.Equal(1, transport.Calls);
    }
}
