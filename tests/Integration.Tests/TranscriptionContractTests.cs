using System.Collections.Immutable;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Transcription;
using Microsoft.Extensions.Time.Testing;

namespace Integration.Tests;

public sealed class TranscriptionContractTests
{
    private static readonly DictationClip Clip = new(DictationFormat.WebMOpus, new byte[] { 1, 2 });
    private static readonly TranscriptionProfile Profile = new("test", [DictationFormat.WebMOpus],
        new Dictionary<string, string> { ["es-ES"] = "es", ["es-MX"] = "es", ["en-US"] = "en" }
            .ToImmutableDictionary(), 2, true, 2, 8, 10);

    [Fact]
    public void Profile_maps_authorized_locales_and_keeps_context_separate_from_terms()
    {
        var terms = new[] { "CSV", "csv", "Guardar" };
        var request = new TranscriptionRequest(DictationId.New(), Profile, Clip,
            ["es-ES", "es-MX", "en-US"], terms, "Menús");
        terms[0] = "changed";
        Assert.Equal<string>(["es", "en"], request.Languages);
        Assert.Equal<string>(["CSV", "Guardar"], request.Terms);
        Assert.Equal("Menús", request.Context);
        var single = Profile with { MaxLanguages = 1, AllowsDetection = false, MaxTerms = 0, MaxContextLength = 0 };
        TranscriptionRequest Create(string[] locales, string[]? vocabulary = null, string? context = null) =>
            new(DictationId.New(), single, Clip, locales, vocabulary, context);
        var basic = Create(["en-US"]);
        Assert.Equal("en", Assert.Single(basic.Languages));
        Assert.Empty(basic.Terms);
        Assert.Null(basic.Context);
        Assert.Throws<ArgumentException>(() => Create([]));
        Assert.Throws<ArgumentException>(() => Create(["fr-FR"]));
        Assert.Throws<ArgumentException>(() => Create(["es-ES", "en-US"]));
        Assert.Throws<ArgumentException>(() => Create(["en-US"], ["CSV"]));
        Assert.Throws<ArgumentException>(() => Create(["en-US"], context: "Help"));
        Assert.Empty(new TranscriptionRequest(DictationId.New(), Profile, Clip, []).Languages);
    }

    [Theory]
    [InlineData("x<")]
    [InlineData(">")]
    [InlineData("a\rb")]
    [InlineData("a\nb")]
    [InlineData(" ")]
    [InlineData("123456789")]
    public void Invalid_terms_are_rejected_before_provider_dispatch(string value)
    {
        Assert.Throws<ArgumentException>(() =>
            new TranscriptionRequest(DictationId.New(), Profile, Clip, ["es-ES"], [value]));
    }

    [Fact]
    public void Bounds_count_scalars_and_preserve_the_entire_draft_for_review()
    {
        var id = DictationId.New();
        var request = new TranscriptionRequest(id, Profile, Clip, ["es-ES"], ["1234567📄"], "123456789📄");
        Assert.Equal("1234567📄", Assert.Single(request.Terms));
        Assert.Throws<ArgumentException>(() => new TranscriptionRequest(id, Profile, Clip, ["es-ES"],
            context: "123456789📄X"));
        Assert.Throws<ArgumentException>(() => new TranscriptionRequest(id, Profile, Clip, ["es-ES"],
            ["a", "b", "c"]));
        Assert.Throws<ArgumentException>(() => new TranscriptionRequest(id, Profile, Clip, ["es-ES"], ["\ud800"]));
        var text = new string('x', 1997) + "📄 no";
        var result = DictationResult.Final(id, text);
        Assert.Equal(text, result.Draft);
        Assert.DoesNotContain(text, result.ToString());
        Assert.Equal(DictationError.NoSpeech, DictationResult.Final(id, "  ").Error);
        Assert.Equal(DictationError.InvalidResponse, DictationResult.Final(id, "a\ud800").Error);
        Assert.Throws<ArgumentException>(() => DictationResult.Final(default, "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => DictationResult.Failure(id, DictationError.None));
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("context")]
    [InlineData("expired")]
    [InlineData("closed")]
    [InlineData("other-attempt")]
    [InlineData("uncertain")]
    [InlineData("ok")]
    public async Task One_upload_and_no_stale_draft_even_if_provider_ignores_cancellation(string outcome)
    {
        using var context = new CancellationTokenSource();
        using var revoked = new CancellationTokenSource();
        var clock = new FakeTimeProvider();
        var provider = new DelayedProvider();
        var service = new Service(clock, revoked.Token, provider);
        await using var attempt = await DictationAttempt.PrepareAsync(_ => Task.FromResult(true),
            service, "es-ES", context.Token, clock);
        Assert.NotNull(attempt);
        var pending = attempt.TranscribeAsync(Clip);
        Assert.Equal(DictationError.Duplicate, (await attempt.TranscribeAsync(Clip)).Error);
        var request = Assert.Single(provider.Requests);
        Assert.Equal(attempt.Id, request.Id);
        Assert.Equal("es", Assert.Single(request.Languages));
        Assert.Empty(request.Terms);
        Assert.Equal(Clip, request.Clip);
        switch (outcome)
        {
            case "revoked": revoked.Cancel(); break;
            case "context": context.Cancel(); break;
            case "expired": clock.Advance(TimeSpan.FromMinutes(1)); break;
            case "closed": await attempt.DisposeAsync(); break;
        }
        provider.Reply.SetResult(outcome == "uncertain"
            ? DictationResult.Failure(request.Id, DictationError.Uncertain)
            : DictationResult.Final(outcome == "other-attempt" ? DictationId.New() : request.Id, "No eliminar"));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(attempt.Id, result.Id);
        Assert.Equal(outcome switch
        {
            "ok" => DictationError.None,
            "other-attempt" => DictationError.InvalidResponse,
            "uncertain" => DictationError.Uncertain,
            _ => DictationError.Unauthorized
        }, result.Error);
        Assert.Equal(outcome == "ok" ? "No eliminar" : null, result.Draft);
        Assert.Equal(!attempt.IsCurrent, provider.Token.IsCancellationRequested);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Missing_session_supervision_or_supported_format_prevents_provider_access()
    {
        var clock = new FakeTimeProvider();
        var provider = new DelayedProvider();
        using var revoked = new CancellationTokenSource();
        var service = new Service(clock, revoked.Token, provider);
        Task<DictationAttempt?> Prepare(bool ready, IDictationService client) =>
            DictationAttempt.PrepareAsync(_ => Task.FromResult(ready), client, "en-US", default, clock);
        Assert.Null(await Prepare(false, service));
        Assert.Equal(default, service.Id);
        var unmonitored = new Service(clock, default, provider);
        Assert.Null(await Prepare(true, unmonitored));
        Assert.True(unmonitored.Disposed);
        await using var attempt = await Prepare(true, service);
        Assert.NotNull(attempt);
        var result = await attempt.TranscribeAsync(Clip with { Format = DictationFormat.Mp4Aac });
        Assert.Equal(DictationError.InvalidClip, result.Error);
        Assert.Empty(provider.Requests);
    }

    [Theory]
    [InlineData("locale")]
    [InlineData("attempt")]
    [InlineData("expired")]
    [InlineData("cancelled")]
    public async Task Unusable_permissions_are_disposed_before_capture(string reason)
    {
        var clock = new FakeTimeProvider();
        using var revoked = new CancellationTokenSource();
        using var context = new CancellationTokenSource();
        var provider = new DelayedProvider();
        var permission = new Service(clock, revoked.Token, provider);
        var service = new LateGrant(async (id, locale) =>
        {
            if (reason == "expired") clock.Advance(TimeSpan.FromMinutes(1));
            if (reason == "cancelled") context.Cancel();
            return await permission.AuthorizeAsync(reason == "attempt" ? DictationId.New() : id,
                reason == "locale" ? "es-ES" : locale, default);
        });
        var preparing = DictationAttempt.PrepareAsync(_ => Task.FromResult(true), service, "en-US", context.Token, clock);
        if (reason == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
        else Assert.Null(await preparing);
        Assert.True(permission.Disposed);
        Assert.Empty(provider.Requests);
    }

    private sealed class LateGrant(Func<DictationId, string, Task<IDictationPermission?>> issue) : IDictationService
    {
        public Task<IDictationPermission?> AuthorizeAsync(DictationId id, string locale, CancellationToken ct) =>
            issue(id, locale);
    }

    private sealed class DelayedProvider : ISpeechToTextProvider
    {
        public string Id => "simulated";
        public IReadOnlyList<TranscriptionProfile> Profiles => [Profile];
        public List<TranscriptionRequest> Requests { get; } = [];
        public CancellationToken Token { get; private set; }
        public TaskCompletionSource<DictationResult> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DictationResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            Token = ct;
            return Reply.Task;
        }
    }

    // Servicio de un solo intento en memoria. El audio de prueba es un marcador sin contenido real.
    private sealed class Service(TimeProvider clock, CancellationToken revoked, ISpeechToTextProvider provider)
        : IDictationService, IDictationPermission
    {
        public DictationId Id { get; private set; }
        public string Locale { get; private set; } = "";
        public ImmutableArray<DictationFormat> Formats => Profile.Formats;
        public DateTimeOffset Expires { get; } = clock.GetUtcNow().AddMinutes(1);
        public CancellationToken Revoked => revoked;
        public bool Disposed { get; private set; }
        public Task<IDictationPermission?> AuthorizeAsync(DictationId id, string locale, CancellationToken ct)
        {
            (Id, Locale) = (id, locale);
            return Task.FromResult<IDictationPermission?>(this);
        }
        public Task<DictationResult> TranscribeAsync(DictationClip clip, CancellationToken ct) =>
            provider.TranscribeAsync(new(Id, provider.Profiles.Single(), clip, [Locale]), ct);
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }
}
