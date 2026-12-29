using System.Collections.Immutable;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using InteractiveAssistance.Transcription;

internal sealed record Script(string Locale, string Question, string Title, string Step, string Draft, string Voice);

internal static class Catalog
{
    internal const string App = "minimal", Build = "1", Tenant = "reference";
    internal static readonly Script[] Scripts = JsonSerializer.Deserialize<Script[]>(
        File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "guide.json")))!;

    internal static GuideEdition Edition(Script script)
    {
        var target = new SemaTrail.Contracts.Target("minimal.home", "minimal.press");
        var feature = new ProductFeature
        {
            Id = "press", Title = script.Title, Aliases = [script.Question], RequiredCapability = "guide",
            Steps = [new() { Id = "button", Target = target, Explanation = script.Step,
                Completion = new() { Activated = target }, Status = EvidenceStatus.Verified }]
        };
        var knowledge = new InMemoryKnowledge(App, Build, [feature]);
        return new(new(Tenant, App, Build, script.Locale, null), "reference-1", knowledge, new LexicalInterpreter(knowledge))
        {
            Catalog = GuideCatalog.Compile("reference-1", script.Locale, [feature], (_, step) => step.Target == target)
        };
    }

    internal static async Task<NarrationPublisher> PublishAsync(string directory, string ffmpeg, MemoryClipStore store)
    {
        var scope = new NarrationScope(Tenant, App);
        var local = new LocalVoice(directory);
        var generator = new NarrationGenerator(scope, [local], store, new FfmpegMp3Decoder(ffmpeg));
        var publisher = await NarrationPublisher.OpenAsync(generator, new(_ => 0));
        var editions = Scripts.Select(script =>
        {
            var guide = Edition(script);
            var profile = new VoiceProfile("local", "sample", local.Voices.Single(v => v.Locale == script.Locale).Voice, script.Locale, "1", 24000);
            return new NarrationEdition(guide, [NarrationApproval.Step(scope, script.Locale,
                guide.Catalog!.Variants.Single(), profile)]);
        });
        await publisher.PublishAsync(await publisher.SimulateAsync(editions));
        return publisher;
    }

    // Los archivos privados se preparan antes de iniciar Kestrel y solo para estas frases.
    private sealed class LocalVoice(string directory) : ISpeechSynthesizer
    {
        public string Id => "local";
        public IReadOnlyList<VoiceSupport> Voices { get; } = Scripts.Select(s =>
            new VoiceSupport("sample", File.Exists(Path.Join(directory, "marin.txt")) ? "marin" : s.Voice, s.Locale, 24000, "audio/mpeg", 5000, true, false, false)).ToArray();
        public async Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
        {
            var script = Scripts.Single(s => s.Locale == request.Profile.Locale && s.Step == request.Input);
            var bytes = await File.ReadAllBytesAsync(Path.Join(directory, script.Locale + ".mp3"), ct);
            return new([.. bytes], []);
        }
    }

    internal static MediaBudget Budget(string directory)
    {
        var now = DateTimeOffset.UtcNow;
        var grants = Scripts.Select(s => new MediaGrant(Tenant, App, Build, s.Locale, MediaUse.Dictation,
            "local", "sample", "1", "loopback", "unused", "synthetic", "fixture", DateOnly.FromDateTime(now.UtcDateTime),
            .01m, 1, []));
        var period = new MediaPlan("local", "test", "runner", now, now.AddMinutes(30), 1, [.. grants]);
        // El ejecutor proporciona un directorio nuevo por ensayo. No se repone un período existente.
        return MediaBudget.CreateMirrored(Path.Join(directory, "primary"), Path.Join(directory, "mirror"), period, "local");
    }

    // Uso único. Nunca se busca una credencial en las cuatro modalidades automáticas.
    internal static MediaBudget OpenAiBudget(string directory)
    {
        var plan = MediaPlan.Read(File.ReadAllBytes(Path.Join(directory, "approval.json")), "reference-once", DateTimeOffset.UtcNow);
        if (plan.GlobalLimitUsd > .01m || plan.Grants is not [{ Use: MediaUse.Dictation, CredentialRef: "development" }] ||
            plan.Grants[0].UnitUsd < .0045m)
            throw new InvalidDataException("Invalid reference approval.");
        return MediaBudget.CreateMirrored(Path.Join(directory, "primary"), Path.Join(directory, "mirror"), plan, "reference-once");
    }

    internal static string? ResolveKey(string reference)
    {
        if (reference != "development" || Environment.GetEnvironmentVariable("IA_REFERENCE_SETTINGS") is not { } settings)
            return null;
        using var config = JsonDocument.Parse(File.ReadAllBytes(settings));
        return config.RootElement.GetProperty("LlmProviderConfig").GetProperty("ApiKey").GetString();
    }

    // Solo mide el transporte. No reconoce palabras ni envía grabaciones a la nube.
    internal sealed class Draft(Script script) : ISpeechToTextProvider
    {
        public string Id => "local";
        public IReadOnlyList<TranscriptionProfile> Profiles { get; } = [new("sample",
            [DictationFormat.WebMOpus, DictationFormat.Mp4Aac],
            ImmutableDictionary<string, string>.Empty.Add(script.Locale, script.Locale), 1, false)];
        public Task<DictationResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(DictationResult.Final(request.Id, script.Draft));
        }
    }
}
