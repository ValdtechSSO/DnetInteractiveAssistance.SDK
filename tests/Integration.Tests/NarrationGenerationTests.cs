using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Xml.Linq;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Narration;

namespace Integration.Tests;

public sealed class NarrationGenerationTests
{
    private static readonly NarrationScope Scope = new("tenant", "app");
    private static readonly VoiceProfile Voice = new("primary", "model", "voice", "es-ES", "1", 48000);
    private static readonly VoiceSupport Support = new("model", "voice", "es-ES", 48000, "audio/mpeg", 5000,
        true, true, true, 0.5, 2, -5, 5);
    private static readonly DecodedClip Valid = new("audio/mpeg", 48000, TimeSpan.FromSeconds(1));
    private const string Phrase = "😀 <mark name=\"evil\"/> & abrir";
    private static readonly StepSource Source = new("map", "task", "step");
    private static readonly TextVariant Variant = new(Source, false, false, Phrase);
    private static readonly GuideCatalog Catalog = new("map", "es-ES", [Variant], [])
        { Closings = new Dictionary<string, string> { ["task"] = "Fin." } };
    private static readonly NarrationApproval Simple = NarrationApproval.Step(Scope, "es-ES", Variant, Voice);
    private static readonly NarrationApproval Marked = Simple with
        { Policy = CuePolicy.Required, Cues = [new("first", 0), new("second", 2)] };
    private static readonly ImmutableArray<Timepoint> Points = [new("first", 0), new("second", 0.5)];

    private sealed class Provider : ISpeechSynthesizer
    {
        public string Id => "primary";
        public IReadOnlyList<VoiceSupport> Voices { get; set; } = [Support];
        public readonly List<SpeechRequest> Calls = [];
        public SpeechResult Result = new([1, 2, 3], Points);
        public Func<CancellationToken, Task<SpeechResult>>? Respond;
        public Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Respond?.Invoke(ct) ?? Task.FromResult(Result);
        }
    }

    private sealed class EnglishProvider : ISpeechSynthesizer
    {
        public string Id => "secondary";
        public IReadOnlyList<VoiceSupport> Voices => [Support with { Voice = "en", Locale = "en-US", Ssml = false, Timepoints = false }];
        public Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
        {
            Assert.Equal("Done.", request.Input);
            Assert.False(request.IsSsml);
            return Task.FromResult(new SpeechResult([4, 5], []));
        }
    }

    private sealed class Decoder : IClipDecoder
    {
        public DecodedClip Observed = Valid;
        public Task<DecodedClip> DecodeAsync(ImmutableArray<byte> audio, CancellationToken ct) => Task.FromResult(Observed);
    }

    private sealed class AlternateWriter(bool corrupt = false) : IClipWriter
    {
        public StoredClip? Visible;
        public bool Disposed;

        public ValueTask<IStagedClip> StageAsync(ClipKey key, ImmutableArray<byte> audio, CancellationToken ct) =>
            ValueTask.FromResult<IStagedClip>(new Stage(this, key, corrupt ? [9, 9, 9] : audio));

        private sealed class Stage(AlternateWriter owner, ClipKey key, ImmutableArray<byte> bytes) : IStagedClip
        {
            public ValueTask<ImmutableArray<byte>> ReadAsync(CancellationToken ct) => ValueTask.FromResult(bytes);

            public ValueTask PublishAsync(ClipInfo info, CancellationToken ct)
            {
                Assert.Equal(key, info.Key);
                Assert.Null(owner.Visible);
                owner.Visible = new(info, bytes);
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                owner.Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    private readonly MemoryClipStore store = new();
    private readonly Provider provider = new();
    private readonly Decoder decoder = new();
    private NarrationGenerator Engine(IClipWriter? writer = null, NarrationScope? scope = null) =>
        new(scope ?? Scope, [provider, new EnglishProvider()], writer ?? store, decoder);

    [Theory]
    [InlineData("es-ES", "Alta.", "Escribe el nombre.", " Es opcional: si no lo necesitas, pulsa «Siguiente».")]
    [InlineData("en-US", "Create.", "Enter the name.", " This is optional. Select Next to skip it.")]
    public async Task Compiled_optional_step_and_repeat_use_the_whole_approved_phrase(
        string locale, string purpose, string instruction, string suffix)
    {
        var feature = FakeApp.Create with
        {
            Adaptive = true, Description = purpose,
            Steps = [FakeApp.Create.Steps[0] with { Explanation = instruction, Optional = true }]
        };
        var catalog = GuideCatalog.Compile("map", locale, [feature], (_, _) => true);
        provider.Voices = [Support with { Locale = locale }];
        var engine = Engine();
        var plans = catalog.Variants.Select(v => engine.Prepare(catalog,
            NarrationApproval.Step(Scope, locale, v, Voice with { Locale = locale }))).ToArray();
        Assert.Empty(provider.Calls);
        var intro = Assert.Single(plans, p => p.Approval.WithPurpose);
        var repeat = Assert.Single(plans, p => !p.Approval.WithPurpose);
        Assert.NotEqual(intro.Key, repeat.Key);
        await engine.GenerateAsync(intro);
        await engine.GenerateAsync(repeat);
        Assert.Equal(new[] { purpose + "\n\n" + instruction + suffix, instruction + suffix },
            provider.Calls.Select(r => r.Input));
    }

    [Fact]
    public async Task The_same_engine_swaps_synthesizer_and_private_writer_independently()
    {
        var english = Catalog with { Locale = "en-US", Closings = new Dictionary<string, string> { ["task"] = "Done." } };
        var closing = NarrationApproval.Closing(Scope, english, "task", Voice with
            { Provider = "secondary", Voice = "en", Locale = "en-US" });
        var alternate = new AlternateWriter();
        var engine = Engine(alternate);
        var plan = engine.Prepare(english, closing);
        Assert.Null(alternate.Visible);
        var info = await engine.GenerateAsync(plan);
        Assert.True(alternate.Disposed);
        Assert.Equal(info, alternate.Visible!.Info);
        Assert.Equal(new byte[] { 4, 5 }, alternate.Visible.Audio.ToArray());
        Assert.Empty(provider.Calls);
        Assert.Null(await store.ReadAsync(info.Key, default));

        var other = Engine();
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.GenerateAsync(plan));
        var again = await other.GenerateAsync(other.Prepare(english, closing));
        Assert.Equal(info.Key, again.Key);
        Assert.Equal(info.Sha256, again.Sha256);
        Assert.NotNull(await store.ReadAsync(info.Key, default));
        await other.GenerateAsync(other.Prepare(Catalog, Simple));
        Assert.Equal(Phrase, Assert.Single(provider.Calls).Input);
    }

    [Fact]
    public void Only_exact_approved_variants_from_this_catalog_scope_and_language_are_eligible()
    {
        var engine = Engine();
        foreach (var invalid in new[]
        {
            Simple with { Text = Phrase + " Ada" }, Simple with { Text = "abrir" }, Simple with { WithPurpose = true },
            Simple with { Optional = true }, Simple with { FeatureId = "other" }, Simple with { StepId = "other" },
            Simple with { Scope = new("other", Scope.AppId) }, Simple with { Scope = new(Scope.TenantId, "other") },
            Simple with { Snapshot = "old" }, Simple with { Locale = "en-US" }, Simple with { StepId = null },
            Simple with { StepId = null, Text = "Fin.", Optional = true }
        }) Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, invalid));
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog with { Unverified = [Source] }, Simple));
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public void Voice_limits_and_explicit_regional_approval_are_checked_before_synthesis()
    {
        var engine = Engine();
        foreach (var invalid in new[]
        {
            Voice with { Provider = "missing" }, Voice with { Model = "other" }, Voice with { Voice = "other" },
            Voice with { Format = "audio/wav" }, Voice with { SampleRateHz = 0 }, Voice with { SampleRateHz = 8000 },
            Voice with { Pitch = double.NaN }, Voice with { Rate = double.PositiveInfinity }, Voice with { Rate = 3 },
            Voice with { Revision = " " }, Voice with { Pitch = -10 }
        }) Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Simple with { Profile = invalid }));
        var regional = Simple with { Profile = Voice with { Locale = "es-MX" } };
        provider.Voices = [Support with { Locale = "es-MX" }];
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, regional));
        engine.Prepare(Catalog, regional with { AllowRegionalVoice = true });
        provider.Voices = [Support with { Locale = "en-US" }];
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Simple with
            { Profile = Voice with { Locale = "en-US" }, AllowRegionalVoice = true }));
        provider.Voices = [Support with { Timepoints = false }];
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Marked));
        provider.Voices = [Support with { Ssml = false }];
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Marked with { Policy = CuePolicy.Optional }));
        provider.Voices = [Support with { PlainText = false }];
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Simple));
        Assert.Throws<ArgumentException>(() => new NarrationGenerator(Scope, [provider, provider], store, decoder));
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Markup_uses_scalar_offsets_escapes_catalog_content_and_counts_all_utf8_bytes()
    {
        var engine = Engine();
        var plan = engine.Prepare(Catalog, Marked);
        Assert.Empty(provider.Calls);
        var info = await engine.GenerateAsync(plan);
        var sent = Assert.Single(provider.Calls);
        Assert.True(sent.IsSsml);
        var root = XElement.Parse(sent.Input);
        Assert.Equal("speak", root.Name.LocalName);
        Assert.Equal(Phrase, root.Value);
        Assert.Equal(new[] { "first", "second" }, root.Descendants().Select(x => (string?)x.Attribute("name")));
        Assert.Equal("😀 ", Assert.IsType<XText>(root.Nodes().ElementAt(1)).Value);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(sent.Input), plan.InputBytes);
        Assert.Equal(Points, info.Marks);
        provider.Voices = [Support with { MaxInputBytes = plan.InputBytes - 1 }];
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Marked));
        provider.Voices = [Support with { MaxInputBytes = plan.InputBytes }];
        engine.Prepare(Catalog, Marked);
        provider.Voices = [Support with { MaxInputBytes = 9999 }];
        var text = string.Concat(Enumerable.Repeat("😀", 1250));
        engine.Prepare(Catalog with { Variants = [Variant with { Text = text }] }, Simple with { Text = text });
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog with { Variants = [Variant with { Text = text + "x" }] },
            Simple with { Text = text + "x" }));
        Assert.Single(provider.Calls);
    }

    [Fact]
    public void Invalid_cue_identifiers_order_and_offsets_never_reach_a_provider()
    {
        var engine = Engine();
        foreach (var cue in new Cue[] { new("first", 3), new("x", -1), new("x", 0), new("x", 200), new("x\"/>", 1) })
            Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Marked with { Cues = [new("first", 0), cue] }));
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Marked with { Cues = [] }));
        Assert.Throws<InvalidOperationException>(() => engine.Prepare(Catalog, Marked with { Policy = CuePolicy.None }));
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Invalid_timepoints_drop_the_whole_optional_track_or_reject_a_required_clip_without_retry()
    {
        ImmutableArray<Timepoint>[] invalid =
        [
            default, [], [new("first", 0)], [new("first", 0), new("first", 0.1)],
            [new("second", 0), new("first", 0.1)], [new("first", 0), new("unknown", 0.1)],
            [new("first", -1), new("second", 0.5)], [new("first", 0), new("second", 1)],
            [new("first", 0.5), new("second", 0.4)], [new("first", 0.5), new("second", 0.5)],
            [new("first", double.NaN), new("second", 0.1)], [new("first", 0), new("second", double.PositiveInfinity)]
        ];
        foreach (var marks in invalid)
        {
            provider.Result = new([1], marks);
            var alternate = new AlternateWriter();
            var engine = Engine(alternate);
            await Assert.ThrowsAsync<InvalidDataException>(() => engine.GenerateAsync(engine.Prepare(Catalog, Marked)));
            Assert.True(alternate.Disposed);
            Assert.Null(alternate.Visible);
            var info = await engine.GenerateAsync(engine.Prepare(Catalog, Marked with { Policy = CuePolicy.Optional }));
            Assert.Empty(info.Marks);
            Assert.Equal(info, alternate.Visible!.Info);
        }
        Assert.Equal(2 * invalid.Length, provider.Calls.Count);
    }

    [Fact]
    public void Editorial_and_synthesis_fingerprints_are_independent_and_scoped()
    {
        var engine = Engine();
        var key = engine.Prepare(Catalog, Simple).Key;
        string Editorial(string revision) => NarrationFingerprint.Editorial(Scope, "Open", "menu", ["Open"], "g", "es-ES", revision);
        Assert.NotEqual(Editorial("1"), Editorial("2"));
        var next = Source with { Snapshot = "next", FeatureId = "other", StepId = "intro" };
        var variant = Variant with { Source = next };
        var updated = Catalog with { Snapshot = "next", Variants = [variant] };
        var approved = NarrationApproval.Step(Scope, "es-ES", variant, Voice with { Pitch = -0d, Rate = 1, Format = "audio/mpeg" });
        Assert.Equal(key, engine.Prepare(updated, approved).Key);
        Assert.NotEqual(key, engine.Prepare(Catalog, Marked).Key);
        Assert.NotEqual(engine.Prepare(Catalog, Marked).Key,
            engine.Prepare(Catalog, Marked with { Cues = [new("first", 1), new("second", 2)] }).Key);
        foreach (var changed in new[] { Voice with { Revision = "2" }, Voice with { Rate = 1.1 },
                     Voice with { Pitch = 0.1 }, Voice with { Pronunciation = "v2" } })
            Assert.NotEqual(key, engine.Prepare(Catalog, Simple with { Profile = changed }).Key);
        foreach (var other in new NarrationScope[] { new("other", "app"), new("tenant", "other") })
            Assert.NotEqual(key.Fingerprint, Engine(scope: other).Prepare(Catalog, Simple with { Scope = other }).Key.Fingerprint);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Corrupt_staging_empty_oversize_or_incompatible_audio_is_never_published()
    {
        var alternate = new AlternateWriter(corrupt: true);
        var engine = Engine(alternate);
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.GenerateAsync(engine.Prepare(Catalog, Simple)));
        Assert.True(alternate.Disposed);
        Assert.Null(alternate.Visible);

        engine = Engine();
        var plan = engine.Prepare(Catalog, Simple);
        foreach (var bad in new[] { Valid with { Format = "audio/wav" }, Valid with { SampleRateHz = 16000 },
                     Valid with { Duration = TimeSpan.Zero }, Valid with { Duration = TimeSpan.FromSeconds(-1) } })
        {
            decoder.Observed = bad;
            await Assert.ThrowsAsync<InvalidDataException>(() => engine.GenerateAsync(plan));
        }
        decoder.Observed = Valid;
        provider.Result = new([], []);
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.GenerateAsync(plan));
        provider.Result = new(ImmutableArray.Create(new byte[256 * 1024 + 1]), []);
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.GenerateAsync(plan));
        Assert.Null(await store.ReadAsync(plan.Key, default));
    }

    [Fact]
    public async Task Cancellation_and_provider_failures_are_not_retried_or_replaced()
    {
        var engine = Engine();
        var plan = engine.Prepare(Catalog, Simple);
        using var cancel = new CancellationTokenSource();
        provider.Respond = _ => { cancel.Cancel(); return Task.FromResult(provider.Result); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.GenerateAsync(plan, cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.GenerateAsync(plan, cancel.Token));
        Assert.Single(provider.Calls);
        provider.Respond = _ => throw new IOException("provider offline");
        await Assert.ThrowsAsync<IOException>(() => engine.GenerateAsync(plan));
        Assert.Equal(2, provider.Calls.Count);
        Assert.Null(await store.ReadAsync(plan.Key, default));
    }

    [Fact]
    public async Task Two_prepared_objects_cannot_overwrite_each_other()
    {
        var key = Engine().Prepare(Catalog, Simple).Key;
        var first = ImmutableArray.Create<byte>(1);
        var second = ImmutableArray.Create<byte>(2);
        ClipInfo Info(ImmutableArray<byte> bytes) => new(key, Voice, bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan())), Valid.Duration, []);
        await using var a = await store.StageAsync(key, first, default);
        await using var b = await store.StageAsync(key, second, default);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await a.PublishAsync(Info(second), default));
        Assert.Null(await store.ReadAsync(key, default));
        await b.PublishAsync(Info(second), default);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await a.PublishAsync(Info(first), default));
        Assert.Equal(second, (await store.ReadAsync(key, default))!.Audio);
    }

    [Fact]
    public async Task Publication_is_immutable_and_retirement_rechecks_references_and_generation()
    {
        var engine = Engine();
        var plan = engine.Prepare(Catalog, Marked);
        await using (var pending = await store.StageAsync(plan.Key, provider.Result.Audio, default))
            Assert.Null(await store.ReadAsync(plan.Key, default));

        var first = await engine.GenerateAsync(plan);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(new byte[] { 1, 2, 3 })), first.Sha256);
        await engine.GenerateAsync(plan);
        provider.Result = new([1, 2, 3], [new("first", 0), new("second", 0.7)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.GenerateAsync(plan));
        provider.Result = new([2], Points);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.GenerateAsync(plan));
        Assert.Equal(first, (await store.ReadAsync(plan.Key, default))!.Info);
        var other = new NarrationScope("different", "app");
        Assert.Null(await store.ReadAsync(plan.Key with { Scope = other }, default));
        Assert.Empty(await store.ListAsync(other, default));

        var item = Assert.Single(await store.ListAsync(Scope, default));
        await using (await store.RetainAsync(plan.Key, default))
        {
            Assert.Equal(1, Assert.Single(await store.ListAsync(Scope, default)).References);
            Assert.False(await store.TryRetireAsync(item, default));
        }
        Assert.True(await store.TryRetireAsync(item, default));
        Assert.Null(await store.ReadAsync(plan.Key, default));
        await engine.GenerateAsync(plan);
        Assert.False(await store.TryRetireAsync(item, default));
        Assert.NotNull(await store.ReadAsync(plan.Key, default));
    }

    // Ocho tramas MPEG-1 Layer III mono a 48 kHz y 32 kb/s. Todos los coeficientes son cero.
    private static ImmutableArray<byte> Silence()
    {
        var bytes = new byte[8 * 96];
        for (int i = 0; i < bytes.Length; i += 96)
            new byte[] { 0xff, 0xfb, 0x14, 0xc0 }.CopyTo(bytes, i);
        return ImmutableArray.Create(bytes);
    }

    [Fact]
    public async Task Truncated_or_wrong_layer_audio_is_rejected_before_launching_the_decoder()
    {
        var mp3 = new FfmpegMp3Decoder(Path.GetFullPath("no-executable"));
        await Assert.ThrowsAsync<InvalidDataException>(() => mp3.DecodeAsync(Silence().RemoveAt(767), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => mp3.DecodeAsync(Silence().SetItem(1, 0xfd), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => mp3.DecodeAsync([1, 2, 3], default));
    }

    private sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IA_FFMPEG"))) Skip = "Set IA_FFMPEG to the FFmpeg executable.";
        }
    }

    [FfmpegFact]
    public async Task Real_mp3_decoding_measures_duration_and_rate_from_the_staged_object()
    {
        provider.Result = new(Silence(), []);
        var mp3 = new FfmpegMp3Decoder(Environment.GetEnvironmentVariable("IA_FFMPEG")!);
        var engine = new NarrationGenerator(Scope, [provider], store, mp3);
        var plan = engine.Prepare(Catalog, Simple);
        var info = await engine.GenerateAsync(plan);
        Assert.Equal(TimeSpan.FromMilliseconds(192), info.Duration);
        Assert.Equal(768, info.ByteCount);
        Assert.Empty(info.Marks);
        Assert.Equal(provider.Result.Audio, (await store.ReadAsync(info.Key, default))!.Audio);
    }
}
