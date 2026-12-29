using System.Collections.Immutable;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;

namespace Integration.Tests;

public sealed partial class NarrationPublicationTests
{
    private static readonly GenerationPolicy ReviewPolicy = new(_ => .01m)
    {
        RequireReview = true, RequiredLocales = ["es-ES", "en-US"]
    };

    private ImmutableArray<NarrationDecision> Decisions(NarrationReview review) =>
        [.. review.Items.Select(i => new NarrationDecision(i.Key, i.Asset is null ? "TextOnly" : "Approved",
            "Test fixture", "test-" + i.Locale, clock.GetUtcNow()))];

    [Fact]
    public async Task Review_is_per_reference_even_for_shared_audio_and_blocks_invalid_or_stale_decisions()
    {
        var p = await Open(policy: ReviewPolicy);
        var es = Edition("es", "Siguiente.", closing: "Siguiente.");
        var en = Edition("en", "Next.", "en-US", "Done.");
        var batch = await p.SimulateAsync([es, en]);
        Assert.Equal(new LocaleEstimate("es-ES", 0, 1, 1, .01m), batch.Estimates[0]);
        Assert.Equal(new LocaleEstimate("en-US", 0, 2, 2, .02m), batch.Estimates[1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishAsync(batch, 1));
        await using var review = await p.StageAsync(batch, batch.MaxCost);
        Assert.Empty(p.State.Builds);
        Assert.Equal(0, (await p.CleanupAsync(true, TimeSpan.Zero)).Candidates);
        Assert.Equal(3, batch.Calls);
        Assert.Equal(4, review.Items.Length);
        Assert.Equal(review.Items[0].Asset, review.Items[1].Asset);
        Assert.NotEqual(review.Items[0].Key, review.Items[1].Key);
        var decisions = Decisions(review);
        byte[] feedback = JsonSerializer.SerializeToUtf8Bytes(decisions.Take(2).Select(d =>
            new { d.Key, Decision = "Correct", Note = "Corregir la acción" }));
        Assert.Throws<InvalidOperationException>(() => review.Import("en-US", feedback, "speaker", clock.GetUtcNow()));
        var rejected = review.Import("es-ES", feedback, "speaker", clock.GetUtcNow());
        Assert.Equal("speaker", rejected[0].Reviewer);
        var report = review.Report(rejected.Concat(decisions.Skip(2)));
        Assert.Equal(2, report.Locales.Single(l => l.Deployment.Locale == "es-ES").Corrections);
        Assert.Equal(2, report.Locales.Single(l => l.Deployment.Locale == "en-US").Approved);
        Assert.Equal(batch.CommittedCost, report.Locales.Sum(l => l.CommittedCost));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishReviewedAsync(review, report.Decisions));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishReviewedAsync(review, decisions.Skip(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishReviewedAsync(review, decisions.Append(decisions[0])));
        Assert.Empty(p.State.Builds);

        var correction = Edition("new", "Continuar.", closing: "Siguiente.");
        var revised = await p.SimulateAsync([correction, en]);
        Assert.Single(revised.Estimates, e => e.Missing == 1 && e.Locale == "es-ES");
        Assert.Equal(.01m, revised.MaxCost);
        await using var ready = await p.StageAsync(revised, revised.MaxCost);
        Assert.Equal(1, revised.Calls);
        Assert.Equal(decisions[2].Key, ready.Items[2].Key);
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishReviewedAsync(ready, decisions));
        var active = await p.PublishReviewedAsync(ready, Decisions(ready));
        Assert.Equal(2, active.Builds.Single().Current.Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishReviewedAsync(review, decisions));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishReviewedAsync(ready, Decisions(ready)));
        await review.DisposeAsync();
        // El cierre de la edición corregida todavía usa el primer clip.
        Assert.Equal(0, (await p.CleanupAsync()).Candidates);
        var abandoned = await p.StageAsync(await p.SimulateAsync([Edition("discard", "Descartar."), en]), 1);
        Assert.Equal(0, (await p.CleanupAsync(true, TimeSpan.Zero)).Removed);
        await abandoned.DisposeAsync();
        Assert.Equal(1, (await p.CleanupAsync()).Candidates);
        Assert.Equal(1, (await p.CleanupAsync(true, TimeSpan.Zero)).Removed);
    }

    [Fact]
    public async Task Exclusions_require_written_reasons_and_dynamic_messages_never_trigger_synthesis()
    {
        var p = await Open(policy: new(_ => 0) { RequireReview = true });
        var edition = Edition("es", "Paso.", closing: "Fin.");
        var catalog = edition.Guide.Catalog! with { Unverified = [new("es", "feature", "unknown")] };
        edition = edition with { Guide = edition.Guide with { Catalog = catalog }, DynamicMessages = ["count"] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SimulateAsync([edition]));
        var batch = await p.SimulateAsync([edition with { Strict = false, Approvals = [edition.Approvals[0]] }]);
        await using var review = await p.StageAsync(batch);
        Assert.Equal(["step", "closing", "unverified", "dynamic"], review.Items.Select(i => i.Kind));
        Assert.Equal(1, batch.Calls);
        Assert.Null(review.Items[3].Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.ReadAsync(review.Items[1].Key));
        var decisions = Decisions(review);
        Assert.Equal(3, review.Report(decisions).Locales.Single().TextOnly);
        foreach (var incorrect in new[] { decisions[1] with { Decision = "Approved" }, decisions[1] with { Note = "" } })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                p.PublishReviewedAsync(review, decisions.SetItem(1, incorrect)));
        var state = await p.PublishReviewedAsync(review, decisions);
        Assert.Single(state.Builds.Single().Current.Single().Links);
    }

    [Fact]
    public async Task Private_review_covers_optional_steps_with_and_without_purpose_without_injecting_markup()
    {
        var feature = FakeApp.Create with
        {
            Adaptive = true, Description = "Propósito.",
            Steps = [FakeApp.Create.Steps[1] with { Explanation = "Usa </script><script>window.injected=true</script>.", Optional = true }]
        };
        var catalog = GuideCatalog.Compile("scope", "es-ES", [feature], (_, _) => true);
        var knowledge = new InMemoryKnowledge(Scope.AppId, FakeApp.Version, [feature]);
        var guide = new GuideEdition(Deployment, "scope", knowledge, new LexicalInterpreter(knowledge)) { Catalog = catalog };
        var voice = new VoiceProfile("test", "model", "voice", "es-ES", "v1", 24000);
        var edition = new NarrationEdition(guide,
            [.. catalog.Variants.Select(v => NarrationApproval.Step(Scope, "es-ES", v, voice))]);
        var p = await Open();
        await using var review = await p.StageAsync(await p.SimulateAsync([edition]));
        Assert.Equal(2, review.Items.Length);
        Assert.All(review.Items, i => Assert.True(i.Optional));
        Assert.Single(review.Items, i => i.WithPurpose);
        await review.ExportAsync("es-ES", folder);
        var html = await File.ReadAllTextAsync(Path.Combine(folder, "index.html"));
        Assert.DoesNotContain("</script><script>", html);
    }

    [Fact]
    public async Task Reopening_the_private_store_preserves_review_keys_and_rejects_modified_bytes()
    {
        var es = Edition("first", "Hola.");
        var en = Edition("other", "Hello.", "en-US");
        ImmutableArray<NarrationDecision> decisions;
        using (var files = new DirectoryClipStore(folder, Scope))
        {
            var p = await Open(files, policy: ReviewPolicy);
            await using var review = await p.StageAsync(await p.SimulateAsync([es, en]), 1);
            decisions = Decisions(review);
        }
        using var store = new DirectoryClipStore(folder, Scope);
        var recovered = await Open(store, policy: ReviewPolicy);
        var batch = await recovered.SimulateAsync([es, en]);
        Assert.Equal(0, batch.MaxCost);
        await using var resumed = await recovered.StageAsync(batch);
        Assert.Equal(decisions.Select(d => d.Key), resumed.Items.Select(i => i.Key));
        var file = Directory.GetFiles(folder, "*.clip", SearchOption.AllDirectories).First();
        await File.WriteAllTextAsync(file, "damaged");
        await Assert.ThrowsAsync<InvalidDataException>(() => recovered.PublishReviewedAsync(resumed, decisions));
        Assert.Empty(recovered.State.Builds);
    }

    [Fact]
    public void Reviewed_release_and_rollback_preserve_the_language_and_open_session() => UiThread.Run(async () =>
    {
        var p = await Open(policy: ReviewPolicy);
        async Task<PublicationState> Release(string rev, string phrase)
        {
            var batch = await p.SimulateAsync([Edition(rev, phrase), Edition("en", "Next.", "en-US")]);
            await using var review = await p.StageAsync(batch, batch.MaxCost);
            return await p.PublishReviewedAsync(review, Decisions(review));
        }
        var host = FakeApp.CreateHost();
        var publication = p.Publication(Deployment);
        await Release("v1", "Primera.");
        await using var first = new GuidePublicationTests.Tab(host, publication);
        Assert.True(await first.OpenAsync());
        var next = await Release("v2", "Segunda.");
        await using var second = new GuidePublicationTests.Tab(host, publication);
        Assert.True(await second.OpenAsync());
        await p.RollbackAsync(FakeApp.Version, next.Revision);
        await using var restored = new GuidePublicationTests.Tab(host, publication);
        Assert.True(await restored.OpenAsync());
        foreach (var tab in new[] { first, second, restored })
        {
            await tab.Client.AskAsync("Crear un cliente");
            await tab.App.Until(() => tab.App.Said.Count > 0);
        }
        Assert.Equal("Primera.", first.App.Said[0]);
        Assert.Equal("Segunda.", second.App.Said[0]);
        Assert.Equal("Primera.", restored.App.Said[0]);
        Assert.Equal(3, speech.Calls);
    });

    private sealed class LocalSpeech : ISpeechSynthesizer
    {
        public string Id => "lab";
        public IReadOnlyList<VoiceSupport> Voices { get; } =
        [
            new("local", "Mónica", "es-ES", 24000, "audio/mpeg", 5000, true, false, false),
            new("local", "Samantha", "en-US", 24000, "audio/mpeg", 5000, true, false, false)
        ];

        public async Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
        {
            var data = await TranscriptionServerTests.Generate("-i pipe:0 -ar 24000 -ac 1 -c:a libmp3lame -f mp3",
                request.Profile.Locale, request.Input);
            return new([.. data], []);
        }
    }

    [Fact]
    public async Task Private_review_export_is_separated_by_locale_and_does_not_activate_the_edition()
    {
        var output = Environment.GetEnvironmentVariable("IA_REVIEW_DEMO");
        var demo = !string.IsNullOrEmpty(output);
        var local = new LocalSpeech();
        var p = demo ? await NarrationPublisher.OpenAsync(new(Scope, [local], memory,
            new FfmpegMp3Decoder(Environment.GetEnvironmentVariable("IA_FFMPEG")!)), ReviewPolicy with { Quote = _ => 0 })
            : await Open(policy: ReviewPolicy);
        NarrationEdition Example(string locale, string phrase, string closing)
        {
            var edition = Edition("demo", phrase, locale, closing);
            var voice = local.Voices.Single(v => v.Locale == locale);
            return edition with
            {
                Approvals = demo ? [.. edition.Approvals.Select(a => a with
                    { Profile = new(local.Id, voice.Model, voice.Voice, locale, "demo", voice.SampleRateHz) })] : edition.Approvals,
                DynamicMessages = ["validation.message"]
            };
        }
        var es = Example("es-ES", "Pulsa «Nuevo cliente». No guardes el formulario todavía.", "Has completado los dos pasos.");
        var en = Example("en-US", "Select New customer. Do not save the form yet.", "You have completed both steps.");
        await using var review = await p.StageAsync(await p.SimulateAsync([es, en]), 1);
        foreach (var locale in new[] { "es-ES", "en-US" })
        {
            string target = Path.Combine(output ?? folder, locale);
            await review.ExportAsync(locale, target);
            var html = await File.ReadAllTextAsync(Path.Combine(target, "index.html"));
            Assert.DoesNotContain("/*INVENTORY*/", html);
            Assert.DoesNotContain(locale == "es-ES" ? "Select New customer" : "Nuevo cliente", html);
            Assert.Equal(2, Directory.GetFiles(target, "*.mp3").Length);
            await Assert.ThrowsAsync<IOException>(() => review.ExportAsync(locale, target));
        }
        Assert.Empty(p.State.Builds);
    }
}
