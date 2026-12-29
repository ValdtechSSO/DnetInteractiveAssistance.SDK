using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transcription;

namespace Integration.Tests;

public sealed partial class MediaProductionTests
{
    private string Mirror => path + ".mirror";
    private string Restored => path + ".restored";
    private static string Operation() => Guid.NewGuid().ToString("N");

    [Fact]
    public void Recovery_rejects_complete_but_stale_records_and_never_promotes_one_copy_alone()
    {
        var plan = Plan(Grant);
        var first = Operation();
        var second = Operation();
        string checkpoint;
        using (var budget = MediaBudget.CreateMirrored(path, Mirror, plan, "qa", clock))
        {
            Assert.Throws<IOException>(() => MediaBudget.OpenMirrored(Mirror, path, plan, "qa", clock));
            Assert.Equal(MediaReservation.Reserved, budget.Reserve(Grant, first, .7m));
        }
        var stale = File.ReadAllBytes(path);
        using (var budget = MediaBudget.OpenMirrored(path, Mirror, plan, "qa", clock))
        {
            Assert.Equal(MediaReservation.Duplicate, budget.Reserve(Grant, first.ToUpperInvariant(), .7m));
            Assert.True(budget.Reconcile(Grant, first, .1m));
            Assert.Equal(MediaReservation.Reserved, budget.Reserve(Grant, second, .5m));
            checkpoint = budget.Checkpoint();
        }
        Assert.Throws<InvalidDataException>(() => MediaBudget.Open(Mirror, plan, "qa", clock));
        File.WriteAllBytes(path, stale);
        Assert.Throws<InvalidDataException>(() => MediaBudget.OpenMirrored(path, Mirror, plan, "qa", clock));
        File.WriteAllBytes(Restored, stale);
        Assert.Throws<InvalidDataException>(() => MediaBudget.OpenMirrored(path, Restored, plan, "qa", clock, checkpoint));
        File.Delete(Restored);
        Assert.Throws<InvalidDataException>(() => MediaBudget.RestoreCopy(path, Restored, checkpoint));
        Assert.False(File.Exists(Restored));
        Assert.Throws<FileNotFoundException>(() => MediaBudget.OpenMirrored(Mirror, Restored, plan, "qa", clock));
        MediaBudget.RestoreCopy(Mirror, Restored, checkpoint);
        Assert.Throws<IOException>(() => MediaBudget.RestoreCopy(Mirror, Restored, checkpoint));
        using (var restored = MediaBudget.OpenMirrored(Restored, Mirror, plan, "qa", clock, checkpoint))
        {
            Assert.Equal(.6m, restored.CommittedUsd);
            Assert.Equal(1, restored.Pending);
            Assert.Equal(MediaReservation.Duplicate, restored.Reserve(Grant, second, .5m));
            Assert.Equal(MediaReservation.Exhausted, restored.Reserve(Grant, Operation(), .41m));
            Assert.True(restored.Reconcile(Grant, second, 0));
        }
        Assert.Equal(File.ReadAllBytes(Restored), File.ReadAllBytes(Mirror));
    }

    [Fact]
    public void Losing_a_volume_blocks_further_dispatch_and_partial_writes_are_never_replayed()
    {
        var plan = Plan(Grant);
        using (var budget = MediaBudget.CreateMirrored(path, Mirror, plan, "qa", clock))
        {
            Assert.Equal(MediaReservation.Reserved, budget.Reserve(Grant, Operation(), .1m));
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(Mirror);
                Assert.Throws<InvalidDataException>(() => budget.Reserve(Grant, Operation(), .2m));
                Assert.Equal(0, budget.Remaining(Grant));
                Assert.Equal(MediaReservation.Denied, budget.Reserve(Grant, Operation(), .3m));
            }
        }
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^1]);
        File.WriteAllBytes(Mirror, bytes[..^1]);
        Assert.Throws<EndOfStreamException>(() => MediaBudget.OpenMirrored(path, Mirror, plan, "qa", clock));
    }

    [Fact]
    public void Expired_period_allows_settlement_once_without_renewing_permissions()
    {
        var plan = Plan(Grant);
        var id = Operation();
        using (var budget = MediaBudget.CreateMirrored(path, Mirror, plan, "qa", clock))
            Assert.Equal(MediaReservation.Reserved, budget.Reserve(Grant, id, .25m));
        clock.Advance(TimeSpan.FromHours(1));
        var json = JsonSerializer.SerializeToUtf8Bytes(plan);
        Assert.Throws<InvalidDataException>(() => MediaPlan.Read(json, "qa", clock.GetUtcNow()));
        Assert.Throws<InvalidDataException>(() => MediaBudget.OpenMirrored(path, Mirror, plan, "qa", clock));
        var expired = MediaPlan.ReadForReconciliation(json, "qa", clock.GetUtcNow());
        var grant = Assert.Single(expired.Grants);
        using (var budget = MediaBudget.OpenForReconciliation(path, expired, "qa", clock, Mirror))
        {
            Assert.Null(budget.Find(grant.TenantId, grant.AppId, grant.AppVersion, grant.Locale, grant.Use));
            Assert.Equal(MediaReservation.Denied, budget.Reserve(grant, Operation(), .1m));
            Assert.True(budget.Reconcile(grant, id.ToUpperInvariant(), .05m));
        }
        using var closed = MediaBudget.OpenForReconciliation(path, expired, "qa", clock, Mirror);
        Assert.False(closed.Reconcile(grant, id, 0));
        Assert.Equal(.05m, closed.CommittedUsd);
        Assert.Equal(0, closed.Pending);
        Assert.Equal(0, closed.Remaining(grant));
    }

    private sealed class ControlledTransport : HttpMessageHandler
    {
        public readonly List<string?> Keys = [];
        public Func<Task<HttpResponseMessage>> Respond = () => Task.FromResult(Success());
        public static HttpResponseMessage Success() => new(HttpStatusCode.OK)
            { Content = new StringContent("{\"text\":\"private draft\"}", Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Keys.Add(message.Headers.Authorization?.Parameter);
            return Respond();
        }
    }

    [Fact]
    public void One_budget_bounds_concurrent_dispatches_across_tenants_and_service_instances() => UiThread.Run(async () =>
    {
        await using var a = new SemaTrailFixture(enabled: false);
        await using var b = new SemaTrailFixture(enabled: false);
        await using var c = new SemaTrailFixture(enabled: false);
        var second = Grant with { TenantId = "t_2" };
        var third = Grant with { TenantId = "t_3" };
        a.B.User = a.B.User with { UserId = "two" };
        b.A.User = b.A.User with { UserId = "three" };
        b.B.User = b.B.User with { TenantId = second.TenantId };
        c.A.User = c.A.User with { TenantId = second.TenantId, UserId = "two" };
        c.B.User = c.B.User with { TenantId = third.TenantId };
        await Task.WhenAll(a.StartAsync(), b.StartAsync(), c.StartAsync());
        await using var aa = await a.ConnectAsync(a.A);
        await using var ab = await a.ConnectAsync(a.B);
        await using var ba = await b.ConnectAsync(b.A);
        await using var bb = await b.ConnectAsync(b.B);
        await using var ca = await c.ConnectAsync(c.A);
        await using var cb = await c.ConnectAsync(c.B);
        using var revoked = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ControlledTransport { Respond = async () =>
        {
            await release.Task;
            return ControlledTransport.Success();
        } };
        using var provider = new OpenAITranscriber("example", true, handler);
        using var budget = MediaBudget.CreateMirrored(path, Mirror, Plan(Grant, second, third), "qa", clock);
        var clip = new DictationClip(DictationFormat.WebMOpus, new byte[] { 1, 2, 3 });
        Task<DictationResult> Send(SemaTrailFixture.Tab tab, MediaGrant grant)
        {
            var service = new TranscriptionService(provider, new Decoder(), budget, grant, clock);
            return service.TranscribeAsync(new(DictationId.New(), tab.Surface, tab.User, grant.AppId, grant.AppVersion,
                grant.Locale, clock.GetUtcNow().AddMinutes(1), revoked.Token), clip, default);
        }
        var first = Send(a.A, Grant);
        var next = Send(a.B, Grant);
        Assert.Equal(DictationError.Busy, (await Send(b.A, Grant).WaitAsync(TimeSpan.FromSeconds(2))).Error);
        var another = Send(b.B, second);
        var last = Send(c.A, second);
        Assert.Equal(DictationError.Busy, (await Send(c.B, third).WaitAsync(TimeSpan.FromSeconds(2))).Error);
        Assert.Equal(4, handler.Keys.Count);
        Assert.Equal(.004m, budget.CommittedUsd);
        release.SetResult();
        Assert.All(await Task.WhenAll(first, next, another, last), result => Assert.Equal(DictationError.None, result.Error));
        Assert.Equal(DictationError.None, (await Send(c.B, third)).Error);
        Assert.Equal(.005m, budget.CommittedUsd);
    });

    [Fact]
    public void Rotation_network_failure_and_late_results_keep_reservations_and_emit_only_closed_categories() => UiThread.Run(async () =>
    {
        var signals = new ConcurrentQueue<(string Name, string Labels)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == MediaMetrics.MeterName) observer.EnableMeasurementEvents(instrument);
        };
        void Collect<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
            signals.Enqueue((instrument.Name, string.Join(",", tags.ToArray().Select(t => t.Key + "=" + t.Value))));
        listener.SetMeasurementEventCallback<long>(Collect);
        listener.SetMeasurementEventCallback<double>(Collect);
        listener.Start();

        await using var f = new SemaTrailFixture(enabled: false);
        await f.StartAsync();
        await using var session = await f.ConnectAsync(f.A);
        using var revoked = new CancellationTokenSource();
        DictationAccess Issue() => new(DictationId.New(), f.A.Surface, f.A.User, Grant.AppId, Grant.AppVersion,
            Grant.Locale, clock.GetUtcNow().AddMinutes(2), revoked.Token);
        var plan = Plan(Grant);
        using var budget = MediaBudget.CreateMirrored(path, Mirror, plan, "qa", clock);
        var handler = new ControlledTransport();
        string? key = "test-first";
        using var provider = OpenAITranscriber.ForGrant(budget, Grant,
            _ => key ?? throw new IOException("private vault details"), handler);
        var service = new TranscriptionService(provider, new Decoder(), budget, Grant, clock);
        var other = new TranscriptionService(provider, new Decoder(), budget, Grant, clock);
        var clip = new DictationClip(DictationFormat.WebMOpus, new byte[] { 1, 2, 3 });
        Task<DictationResult> Send() => service.TranscribeAsync(Issue(), clip, default);
        Assert.Equal("private draft", (await Send()).Draft);
        key = "test-rotated";
        Assert.Equal("private draft", (await Send()).Draft);
        key = null;
        Assert.Equal(DictationError.Unavailable, (await Send()).Error);
        key = "bad\r\nheader";
        Assert.Equal(DictationError.Unavailable, (await Send()).Error);
        Assert.Equal(["test-first", "test-rotated"], handler.Keys);
        key = "test-rotated";
        handler.Respond = () => throw new HttpRequestException("private network details");
        var failed = Issue();
        Assert.Equal(DictationError.Uncertain, (await service.TranscribeAsync(failed, clip, default)).Error);
        Assert.Equal(DictationError.Duplicate, (await other.TranscribeAsync(failed, clip, default)).Error);

        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Respond = () => late.Task;
        var pending = Send();
        for (int i = 0; i < 32; i++)
            Assert.Equal(DictationError.Busy, (await other.TranscribeAsync(Issue(), clip, default)).Error);
        clock.Advance(TimeSpan.FromSeconds(25));
        var timeout = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(timeout.Draft);
        Assert.Equal(DictationError.Timeout, timeout.Error);
        Assert.Equal(DictationError.Busy, (await Send()).Error);
        late.SetResult(ControlledTransport.Success());
        Assert.Equal(4, handler.Keys.Count);
        Assert.Equal(6, budget.Pending);
        Assert.Equal(MediaReservation.Exhausted, budget.Reserve(Grant, Operation(), 1));
        Assert.Throws<IOException>(() => MediaBudget.OpenMirrored(path, Mirror, plan, "qa", clock));
        Assert.True(budget.Reconcile(Grant, failed.Id.Value.ToString("N"), 0));
        Assert.Equal(.005m, budget.CommittedUsd);

        var observed = signals.ToArray();
        foreach (var reason in new[] { "Busy", "Timeout", "Uncertain", "Quota", "Ledger", "Error" })
            Assert.Contains(("ia.media.alerts", "reason=" + reason), observed);
        Assert.Contains(("ia.media.duration", "use=Dictation,outcome=Discarded"), observed);
        Assert.Contains(("ia.media.budget.operations", "use=Dictation,action=settle,outcome=Reserved"), observed);
        Assert.Contains(("ia.media.budget.change", "use=Dictation"), observed);
        Assert.Contains(("ia.media.budget.remaining", "use=Dictation"), observed);
        Assert.All(observed, signal => Assert.Matches(
            @"^(reason=(Busy|Timeout|Uncertain|Quota|Ledger|Error|Settlement)|use=(Dictation|Evaluation|Narration)(,action=(reserve|settle))?(,outcome=(Success|Discarded|Busy|Quota|Timeout|Error|Uncertain|Reserved|Duplicate|Denied|Exhausted))?)$",
            signal.Labels));
    });
}
