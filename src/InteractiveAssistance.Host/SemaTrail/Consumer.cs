using System.Net.WebSockets;
using Wire = SemaTrail.Contracts;
using System.Threading.Channels;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;
using static InteractiveAssistance.Host.SemaTrailWire;

namespace InteractiveAssistance.Host;

public sealed partial class AssistanceHost
{
    // Un lector y un único escritor de respuestas. La espera del runtime nunca bloquea Stop.
    private sealed partial class Consumer(AssistanceHost host, SemaTrailPrincipal principal, SemaTrailOptions config, WebSocketTextChannel channel)
    {
        private readonly Channel<object> inbox = Channel.CreateBounded<object>(32);
        private readonly CancellationTokenSource lifetime = new();
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<string> ids = [];
        private string[]? profiles;
        private bool described, paused, personPaused;
        private string? handle, reason;
        private Session? surface;
        private SemaTrailApproval? approval;
        private long started, eventSeq, revision;
        private ITimer? timer;
        private CancellationTokenRegistration withdrawal;
        private WebSocketCloseStatus closeStatus = WebSocketCloseStatus.NormalClosure;

        public Task Released => released.Task;
        public AuthorizedSession Effective { get; private set; } = null!;
        public bool CanDispatch => !paused && !personPaused && Live;
        public bool CancelRequested => current?.CancelRequested == true;
        private bool Expired => handle is not null && host.time.GetElapsedTime(started) >= config.Lease;
        private bool Live => !lifetime.IsCancellationRequested && host.Authorized(principal) && !Expired &&
            approval?.Revoked.IsCancellationRequested != true && (surface is null ||
            Effective.Capabilities.SetEquals(surface.Intersect(principal.Subject).Capabilities));

        public void Revoke(string why)
        {
            if (Interlocked.CompareExchange(ref reason, why, null) is null) _ = lifetime.CancelAsync();
        }

        public void Notify(object item)
        {
            if (!inbox.Writer.TryWrite(item)) Revoke("contextChanged");
        }

        private async Task ReadAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var text in channel.ReadAllAsync(ct))
                {
                    if (!inbox.Writer.TryWrite(Parse(text))) { closeStatus = WebSocketCloseStatus.PolicyViolation; break; }
                }
            }
            catch (ProtocolViolationException e) { closeStatus = e.CloseStatus; }
            catch (Exception e) when (TransportClosed(e)) { }
            finally { Revoke("peerClosed"); }
        }

        private static bool TransportClosed(Exception e) =>
            e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException;

        public async Task RunAsync(WebSocket socket, CancellationToken ct)
        {
            using var disconnect = ct.Register(() => Revoke("disconnected"));
            using var revoked = principal.Revoked.Register(() => Revoke("revoked"));
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var reader = ReadAsync(reading.Token);
            timer = host.time.CreateTimer(_ => Revoke("expired"), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
            string? stop = null;
            try
            {
                while (Live)
                {
                    var item = await inbox.Reader.ReadAsync(lifetime.Token);
                    if (!Live) break;
                    switch (item)
                    {
                        case Wire.ConsumerRequest m when handle is not null && (m is not Wire.SessionRequest session || session.SessionId != handle):
                            closeStatus = WebSocketCloseStatus.PolicyViolation;
                            Revoke("revoked");
                            break;
                        case Wire.StopBody m when handle is not null:
                            stop = m.RequestId;
                            Revoke("stopped");
                            break;
                        case Wire.ConsumerRequest m:
                            await RequestAsync(m);
                            break;
                        case Completed result:
                            await CompleteAsync(result);
                            break;
                        case StateChanged change when change.Revision > revision && change.Revision <= MaxCounter:
                            revision = change.Revision;
                            snapshot = null;
                            await ReplyAsync(new Wire.StateChangedBody(handle!, ++eventSeq, revision));
                            break;
                        case Pause or UserIntervention:
                            personPaused = true;
                            if (!paused) await PauseAsync(null);
                            break;
                        case Resume:
                            personPaused = false;
                            if (paused) await ResumeAsync(null);
                            break;
                    }
                }
            }
            catch (Exception e) when (TransportClosed(e) || e is ProtocolViolationException)
            {
                Revoke("disconnected");
            }
            finally
            {
                Revoke(Expired ? "expired" : "revoked");
                timer.Dispose();
                withdrawal.Dispose();
                if (surface is not null)
                {
                    try
                    {
                        await surface.ClearAsync(this);
                        if (work is not null) await work;
                    }
                    catch (Exception e) when (TransportClosed(e)) { }
                    finally { surface.Release(this); released.TrySetResult(); }
                }
                try
                {
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        if (handle is not null && reason != "peerClosed" && socket.State == WebSocketState.Open)
                            await channel.SendAsync(Encode(new Wire.SessionEndBody(handle, ++eventSeq, revision, reason!, stop)), timeout.Token);
                        await socket.CloseOutputAsync(closeStatus, null, timeout.Token);
                        await reader.WaitAsync(timeout.Token);
                    }
                }
                catch (Exception e) when (TransportClosed(e)) { }
                finally
                {
                    await reading.CancelAsync();
                    await reader;
                    lifetime.Dispose();
                }
            }
        }

        private async Task ReplyAsync(Wire.MessageBody message)
        {
            if (!Live) { Revoke(Expired ? "expired" : "revoked"); return; }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            await channel.SendAsync(Encode(message), limit.Token);
        }

        private Task ErrorAsync(string id, string error) =>
            ReplyAsync(new Wire.ProtocolErrorBody(id, error, error is "STALE_STATE" or "BUSY", true, handle));

        private async Task RequestAsync(Wire.ConsumerRequest m)
        {
            if (!ids.Add(m.RequestId))
            {
                if (m is Wire.ProposeCommandBody proposal && commands.TryGetValue(m.RequestId, out var previous) &&
                    proposal == previous.Request)
                    await ReportAsync(previous, m.RequestId);
                else await ErrorAsync(m.RequestId, "COMMAND_CONFLICT");
                return;
            }
            if (ids.Count > 256) { Revoke("expired"); return; }
            if (handle is null) { await EstablishAsync(m); return; }
            switch (m)
            {
                case Wire.PauseBody when !paused: await PauseAsync(m.RequestId); return;
                case Wire.ResumeBody when paused && !personPaused: await ResumeAsync(m.RequestId); return;
                case Wire.PauseBody or Wire.ResumeBody when !personPaused:
                    await ErrorAsync(m.RequestId, "INVALID_MESSAGE");
                    return;
                case Wire.GetCommandResultBody query:
                    var record = commands.Values.FirstOrDefault(c => c.Id == query.CommandId);
                    if (record is null) await ErrorAsync(m.RequestId, "NOT_FOUND");
                    else await ReportAsync(record, m.RequestId);
                    return;
                case Wire.CancelBody cancellation when !paused:
                    if (current is null || current.Id != cancellation.CommandId) { await ErrorAsync(m.RequestId, "NOT_FOUND"); return; }
                    current.CancelRequested = true;
                    await surface!.ClearAsync(this);
                    await ReplyAsync(new Wire.CancelAcceptedBody(m.RequestId, handle, current.Id));
                    return;
            }
            if (paused) { await ErrorAsync(m.RequestId, "NOT_AUTHORIZED"); return; }
            if (work is not null) { await ErrorAsync(m.RequestId, "BUSY"); return; }
            switch (m)
            {
                // Single-page projection. A foreign cursor never becomes an unfiltered query.
                case Wire.GetUiStateBody { Cursor: not null }: await ErrorAsync(m.RequestId, "STALE_STATE"); break;
                case Wire.FindFeaturesBody { Cursor: not null } or Wire.GetProcedureBody { Cursor: not null }:
                    await ErrorAsync(m.RequestId, "NOT_FOUND");
                    break;
                case Wire.GetUiStateBody: work = ExecuteAsync(m.RequestId, null); break;
                case Wire.FindFeaturesBody find: await FindAsync(find); break;
                case Wire.GetProcedureBody get: await ProcedureAsync(get); break;
                case Wire.ProposeCommandBody command: await ProposeAsync(command); break;
                default: await ErrorAsync(m.RequestId, "INVALID_MESSAGE"); break;
            }
        }

        private async Task PauseAsync(string? id)
        {
            if (current is not null) current.CancelRequested = true;
            paused = true;
            snapshot = null;
            await surface!.ClearAsync(this);
            await ReplyAsync(new Wire.SessionPausedBody(handle!, ++eventSeq, revision, id));
        }

        private Task ResumeAsync(string? id)
        {
            paused = false;
            snapshot = null;
            return ReplyAsync(new Wire.SessionResumedBody(handle!, ++eventSeq, revision, id));
        }

        private async Task EstablishAsync(Wire.ConsumerRequest m)
        {
            switch (m)
            {
                case Wire.DescribeCapabilitiesBody when !described:
                    described = true;
                    await ReplyAsync(new Wire.CapabilitiesBody(m.RequestId, [SemaTrailWire.Version], Profiles, ["guided"], ["es-ES"],
                        new(Wire.SemaTrailJson.MaxMessageBytes, 100, MaxTimeout, 32, 60)));
                    return;
                case Wire.NegotiateBody selection when described && profiles is null:
                    if (selection.Version != SemaTrailWire.Version)
                    {
                        await ErrorAsync(m.RequestId, "VERSION_MISMATCH");
                        closeStatus = WebSocketCloseStatus.ProtocolError;
                        Revoke("revoked");
                        return;
                    }
                    if (!Profiles.ToHashSet().SetEquals(selection.Profiles)) { await ErrorAsync(m.RequestId, "UNSUPPORTED_PROFILE"); return; }
                    if (selection.Locale != "es-ES") break;
                    profiles = selection.Profiles;
                    await ReplyAsync(new Wire.NegotiatedBody(m.RequestId, SemaTrailWire.Version, profiles, "es-ES"));
                    return;
                case Wire.RequestSessionBody request when profiles is not null:
                    if (request.Mode != "guided") { await ErrorAsync(m.RequestId, "UNSUPPORTED_MODE"); return; }
                    await RequestConsentAsync(m.RequestId);
                    return;
            }
            await ErrorAsync(m.RequestId, "INVALID_MESSAGE");
        }

        private async Task RequestConsentAsync(string id)
        {
            if (!host.AllowRequest(principal)) { await ErrorAsync(id, "RATE_LIMITED"); Revoke("revoked"); return; }
            var tenant = principal.Subject.TenantId;
            var expected = config.ResolvePublication?.Invoke(tenant);
            if (config.ResolvePublication is not null && (expected is null || expected.MapVersion != config.MapVersion ||
                expected.Deployment.TenantId != tenant || expected.Deployment.AppId != config.AppId ||
                expected.Deployment.AppVersion != config.BuildId || expected.Deployment.Locale != "es-ES"))
            {
                await ErrorAsync(id, "NOT_AUTHORIZED");
                Revoke("revoked");
                return;
            }
            timer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var request = new SemaTrailRequest(NewHandle(), principal, config.AppId, config.BuildId, config.MapVersion,
                config.Features.ToHashSet(StringComparer.Ordinal), config.Lease);
            await ReplyAsync(new Wire.SessionPendingBody(id, (int)config.ConsentTimeout.TotalMilliseconds));
            using var expiry = new CancellationTokenSource(config.ConsentTimeout, host.time);
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, expiry.Token);
            SemaTrailApproval? response = null;
            try { response = await config.RequestConsent(request, pending.Token).AsTask().WaitAsync(pending.Token); }
            catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
            string? error = expiry.IsCancellationRequested ? "TIMEOUT" : "NOT_AUTHORIZED";
            if (!pending.IsCancellationRequested && response is not null && response.Challenge == request.Challenge &&
                response.Revoked.CanBeCanceled && !response.Revoked.IsCancellationRequested && Live &&
                (expected is null ? await host.knowledge.IsAvailableAsync(config.AppId, config.BuildId, lifetime.Token)
                    : config.ResolvePublication!(tenant) == expected))
            {
                lock (host.gate)
                {
                    var candidate = host.sessions.SingleOrDefault(s => s.IsSurface(response.Surface));
                    if (candidate is not null && !pending.IsCancellationRequested)
                    {
                        error = candidate.Bind(this, principal, config, expected);
                        if (error is null) surface = candidate;
                    }
                }
            }
            if (error is not null)
            {
                await ErrorAsync(id, error);
                Revoke("revoked");
                return;
            }
            approval = response!;
            withdrawal = approval.Revoked.Register(() => Revoke("revoked"));
            Effective = surface!.Intersect(principal.Subject);
            started = host.time.GetTimestamp();
            timer.Change(config.Lease, Timeout.InfiniteTimeSpan);
            if (!await LoadCatalogAsync(request.Features) || config.ResolvePublication?.Invoke(tenant) != expected)
            { await ErrorAsync(id, "NOT_AUTHORIZED"); Revoke("revoked"); return; }
            handle = NewHandle();
            await ReplyAsync(new Wire.SessionReadyBody(id, handle, config.AppId, config.BuildId, config.MapVersion,
                "guided", profiles!, "es-ES", Math.Max(1, (int)(config.Lease - host.time.GetElapsedTime(started)).TotalMilliseconds), 0));
        }
    }
}
