using System.Net.WebSockets;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;

namespace Integration.Tests;

public sealed partial class MediaProductionTests
{
    // Emula el transporte. Fragmenta los mensajes JSON igual que una conexión de red.
    private sealed class RealtimeSocket(params object[] events) : WebSocket
    {
        private readonly Queue<byte[]> queue = new(events.Select(e => JsonSerializer.SerializeToUtf8Bytes(e)));
        private int offset;
        public List<JsonElement> Sent { get; } = [];
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => WebSocketState.Open;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? text, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? text, CancellationToken ct) => Task.CompletedTask;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            Sent.Add(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan()));
            return Task.CompletedTask;
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!queue.TryPeek(out var bytes)) return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            var length = Math.Min(37, bytes.Length - offset);
            bytes.AsSpan(offset, length).CopyTo(buffer.AsSpan());
            offset += length;
            if (offset == bytes.Length) { queue.Dequeue(); offset = 0; }
            return Task.FromResult(new WebSocketReceiveResult(length, WebSocketMessageType.Text, offset == 0));
        }
    }

    private static object Updated => new { type = "session.updated" };
    private static object Created => new { type = "response.created", response = new { id = "r1" } };
    private static object Chunk(string delta, string id = "r1") => new { type = "response.output_audio.delta", response_id = id, delta };
    private static object AudioDone => new { type = "response.output_audio.done", response_id = "r1" };
    private static object Completed(string status = "completed") => new
    {
        type = "response.done", response = new { id = "r1", status, usage = new { input_tokens = 120,
            output_tokens = 95, output_token_details = new { audio_tokens = 83 } } }
    };

    [Theory]
    [InlineData("error")]
    [InlineData("truncated")]
    [InlineData("wrong-id")]
    [InlineData("invalid-base64")]
    [InlineData("no-audio")]
    [InlineData("late-delta")]
    [InlineData("incomplete")]
    [InlineData("duplicate-session")]
    public async Task Realtime_rejects_invalid_streams_without_retry_or_sensitive_errors(string failure)
    {
        object[] events = failure switch
        {
            "error" => [new { type = "error", error = new { message = "SECRET" } }],
            "truncated" => [Updated, Created, Chunk("AAAA")],
            "wrong-id" => [Updated, Created, Chunk("AAAA", "r2")],
            "invalid-base64" => [Updated, Created, Chunk("???")],
            "no-audio" => [Updated, Created, AudioDone, Completed()],
            "late-delta" => [Updated, Created, Chunk("AAAAAA=="), AudioDone, Chunk("AAAA"), Completed()],
            "incomplete" => [Updated, Created, Chunk("AAAAAA=="), AudioDone, Completed("incomplete")],
            _ => [Updated, Updated]
        };
        var connection = new RealtimeSocket(events);
        int calls = 0;
        var provider = new OpenAIRealtimeSpeech(["es-ES"], Path.GetFullPath("unused"), (_, _) => ValueTask.FromResult("SECRET"),
            (_, _) => { calls++; return Task.FromResult<WebSocket>(connection); });
        var request = new SpeechRequest(OpenAIRealtimeSpeech.Profile("es-ES"), "PRIVATE", false, [])
            { CredentialRef = "test", CanDispatch = () => true };
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => provider.SynthesizeAsync(request, default));
        Assert.DoesNotContain("SECRET", ex.ToString());
        Assert.DoesNotContain("PRIVATE", ex.ToString());
        Assert.Equal(1, calls);
        Assert.InRange(connection.Sent.Count, 1, 2);
    }

    [Theory]
    [InlineData("es-ES", "No pulses Eliminar.")]
    [InlineData("en-US", "Do not select Delete.")]
    public async Task Marin_requires_an_approved_clip_converts_pcm_and_reuses_the_review(string locale, string text)
    {
        var scope = new NarrationScope(Grant.TenantId, Grant.AppId);
        var feature = FakeApp.Create with { Steps = [FakeApp.Create.Steps[1] with { Explanation = text }], Closing = null };
        var knowledge = new InMemoryKnowledge(scope.AppId, FakeApp.Version, [feature]);
        var catalog = GuideCatalog.Compile("snap", locale, [feature], (_, _) => true);
        var guide = new GuideEdition(new(scope.TenantId, scope.AppId, FakeApp.Version, locale, null),
            "snap", knowledge, new LexicalInterpreter(knowledge)) { Catalog = catalog };
        var voice = OpenAIRealtimeSpeech.Profile(locale);
        var approval = NarrationApproval.Step(scope, locale, catalog.Variants.Single(), voice);
        var edition = new NarrationEdition(guide, [approval]);
        string pcm = Convert.ToBase64String(Enumerable.Range(0, 4800)
            .SelectMany(i => BitConverter.GetBytes((short)(8000 * Math.Sin(i * 0.1)))).ToArray());
        var transcripts = new List<(string Input, string Transcript)>();
        var socket = new RealtimeSocket(Updated, Created, Chunk(pcm), Chunk(pcm), AudioDone,
            new { type = "response.output_audio_transcript.done", response_id = "r1", transcript = "Marin" },
            new { type = "response.output_audio_transcript.done", response_id = "other", transcript = "unrelated" }, Completed());
        int calls = 0;
        var usage = new List<RealtimeSpeechUsage>();
        string? executable = Environment.GetEnvironmentVariable("IA_FFMPEG");
        var ffmpeg = executable ?? Path.GetFullPath("unused");
        var provider = new OpenAIRealtimeSpeech([locale], ffmpeg, (_, _) => ValueTask.FromResult("SECRET"),
            (_, _) => { calls++; return Task.FromResult<WebSocket>(socket); })
            { OnUsage = usage.Add, OnTranscript = (input, transcript) => transcripts.Add((input, transcript)) };
        var decoder = new FfmpegMp3Decoder(ffmpeg);
        var clips = new MemoryClipStore();
        var dry = new NarrationGenerator(scope, [provider], clips, decoder);
        var job = dry.Prepare(catalog, approval);
        await Assert.ThrowsAsync<InvalidOperationException>(() => dry.GenerateAsync(job));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SynthesizeAsync(job.Request, default));
        Assert.Throws<InvalidOperationException>(() => dry.Prepare(catalog, approval with { Profile = voice with { Voice = "other" } }));
        Assert.Throws<InvalidOperationException>(() => dry.Prepare(catalog, approval with { Profile = voice with { Revision = "old" } }));
        var grant = Grant with { Locale = locale, Use = MediaUse.Narration, Provider = provider.Id, Model = voice.Model,
            Revision = voice.Revision, Inventory = [job.Key.Fingerprint], UnitUsd = OpenAIRealtimeSpeech.ReservationUsd };
        using (var low = MediaBudget.Create(Mirror, Plan(grant with { UnitUsd = 0.00001m }), "qa", clock))
        {
            var publisher = await NarrationPublisher.OpenAsync(new(scope, [provider], clips, decoder) { Budget = low }, new(_ => 0));
            await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.SimulateAsync([edition]));
        }
        using var ledger = MediaBudget.Create(path, Plan(grant), "qa", clock);
        var live = new NarrationGenerator(scope, [provider], clips, decoder) { Budget = ledger };
        var p = await NarrationPublisher.OpenAsync(live, new(_ => 0));
        var batch = await p.SimulateAsync([edition]);
        Assert.Equal(0.09m, batch.MaxCost);
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.PublishAsync(batch, batch.MaxCost));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.StageAsync(batch));
        Assert.Equal(0, calls);
        if (executable == null) return;
        await using var review = await p.StageAsync(batch, batch.MaxCost);
        Assert.Empty(p.State.Builds);
        var item = Assert.Single(review.Items);
        Assert.Equal(24000, item.Asset!.Profile.SampleRateHz);
        Assert.Equal("audio/mpeg", item.Asset.Profile.Format);
        Assert.Equal(0.09m, ledger.CommittedUsd);
        Assert.Equal(new RealtimeSpeechUsage(locale, 120, 12, 83), Assert.Single(usage));
        Assert.Equal((text, "Marin"), Assert.Single(transcripts));
        Assert.Equal(2, socket.Sent.Count);
        var session = socket.Sent[0].GetProperty("session");
        Assert.Equal("marin", session.GetProperty("audio").GetProperty("output").GetProperty("voice").GetString());
        Assert.Contains("verbatim", session.GetProperty("instructions").GetString());
        Assert.Equal(512, session.GetProperty("max_output_tokens").GetInt32());
        var request = socket.Sent[1].GetProperty("response");
        Assert.Equal("none", request.GetProperty("conversation").GetString());
        Assert.Equal(text, request.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString());
        var repeat = await p.SimulateAsync([edition]);
        Assert.Equal(0, repeat.MaxCost);
        Assert.Equal(1, calls);
    }
}
