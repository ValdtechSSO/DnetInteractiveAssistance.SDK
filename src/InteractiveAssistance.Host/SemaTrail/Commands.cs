using InteractiveAssistance.Transport;
using Wire = SemaTrail.Contracts;
using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using static InteractiveAssistance.Host.SemaTrailWire;

namespace InteractiveAssistance.Host;

public sealed partial class AssistanceHost
{
    private sealed partial class Consumer
    {
        private sealed record Attempt(Wire.ProposeCommandBody Request, int Sequence, ProcedureStep Step, string Action, CommandPayload Payload, UiSnapshot State)
        {
            public string Id { get; } = NewHandle();
            public volatile bool CancelRequested;
            public Wire.CommandResultBody? Outcome { get; set; }
        }

        private sealed record Completed(string RequestId, UiSnapshot? Observation, CommandResult? Result);
        private readonly Dictionary<string, Attempt> commands = [];
        private Attempt? current;
        private Task? work;
        private int MaxTimeout => (int)Math.Clamp(Math.Min(host.limits.CommandTimeout.TotalMilliseconds,
            host.limits.UserTimeout.TotalMilliseconds), 1, ProtocolLimits.MaxTimeoutMs);

        private static CommandPayload Payload(ProcedureStep step, string action, int duration) => action switch
        {
            "highlight" or "moveCursor" => new VisualPayload { DurationMs = duration },
            "explain" => new ExplainPayload { Text = step.Explanation },
            "waitForUser" => step.Completion,
            "executeSequence" => new SequencePayload(600, step.Explanation, step.Completion, ProtocolLimits.MaxTimeoutMs),
            _ => throw new ProtocolViolationException(ErrorCode.InvalidMessage)
        };

        private async Task ProposeAsync(Wire.ProposeCommandBody m)
        {
            if (commands.Count >= host.limits.MaxDecisions) { await ErrorAsync(m.RequestId, "RATE_LIMITED"); return; }
            if (procedure is null || index >= procedure.Steps.Count || m.MapVersion != config.MapVersion ||
                m.ProcedureId != procedure.Id + ".guided") { await ErrorAsync(m.RequestId, "NOT_AUTHORIZED"); return; }
            var step = procedure.Steps[index];
            if (m.StepId != step.Id || m.Target != step.Target)
            {
                await ErrorAsync(m.RequestId, "NOT_AUTHORIZED");
                return;
            }
            if (snapshot is not { } state || state.Revision != m.ExpectedRevision)
            {
                await ErrorAsync(m.RequestId, "STALE_STATE");
                return;
            }
            var action = m.Action;
            if (!available.Contains((step.Target, action))) { await ErrorAsync(m.RequestId, "NOT_AUTHORIZED"); return; }
            if (m.TimeoutMs > MaxTimeout ||
                action == "waitForUser" && m.Payload?.Matches(step.Completion) != true)
            {
                await ErrorAsync(m.RequestId, "INVALID_MESSAGE");
                return;
            }
            var duration = m.Payload?.DurationMs ?? 0;
            var payload = Payload(step, action, duration);
            current = new(m, commands.Count + 1, step, action, payload, state);
            commands.Add(m.RequestId, current);
            await ReportAsync(current, m.RequestId);
            work = ExecuteAsync(m.RequestId, current);
        }

        private Task ReportAsync(Attempt attempt, string requestId) =>
            ReplyAsync(attempt.Outcome is { } result ? result with { RequestId = requestId } :
                new Wire.CommandAcknowledgedBody(requestId, handle!, attempt.Id, attempt.Sequence));

        private async Task ExecuteAsync(string requestId, Attempt? command)
        {
            try
            {
                CommandResult? result = null;
                if (command is not null)
                    result = await surface!.DispatchAsync(this, command.Action, command.Step.Target, command.Payload, command.State,
                        command.Request.TimeoutMs, lifetime.Token);
                UiSnapshot? observed = null;
                if (command is null || command.Action is ("waitForUser" or "executeSequence") && result?.Status == CommandStatus.Succeeded)
                    observed = await surface!.ReadStateAsync(this, lifetime.Token);
                Notify(new Completed(requestId, observed, result));
            }
            catch (Exception e) when (TransportClosed(e) || e is ProtocolViolationException)
            {
                Revoke("contextChanged");
            }
        }

        private static string? Confirm(Attempt attempt, CommandResult result, UiSnapshot? state)
        {
            if (state is null || state.Revision < result.ObservedRevision) return null;
            var condition = attempt.Step.Completion;
            var evidence = result.Result?.Event;
            if (condition.ScopeActive is { } scope && state.ActiveScopes.Contains(scope) && evidence == "scopeActive") return evidence;
            if (condition.RouteActive is { } route && state.RouteId == route && evidence == "routeActive") return evidence;
            var before = attempt.State.Activations?.LastOrDefault()?.Sequence ?? 0;
            if (condition.Activated is { } target && evidence == "activated" &&
                state.Activations?.Any(a => a.Sequence > before && !a.Skipped && a.Target == target) == true) return evidence;
            return null;
        }

        private async Task CompleteAsync(Completed done)
        {
            work = null;
            if (current is not { } attempt) { await SnapshotAsync(done.RequestId, done.Observation); return; }
            current = null;
            var result = done.Result!;
            if (result.ObservedRevision > MaxCounter) { Revoke("contextChanged"); return; }
            revision = Math.Max(revision, result.ObservedRevision);
            if (snapshot?.Revision != revision) snapshot = null;
            Wire.Result? proof = null;
            string? error = null;
            var status = result.Status;
            if (status == CommandStatus.Succeeded)
            {
                proof = attempt.Action switch
                {
                    "highlight" or "moveCursor" when result.Result?.TargetVisible == true => new(TargetVisible: true),
                    "explain" => new(Explained: true),
                    "waitForUser" or "executeSequence" when !paused && Confirm(attempt, result, done.Observation) is { } evidence =>
                        new(Event: evidence),
                    _ => null
                };
                if (proof is null) status = CommandStatus.OutcomeUnknown;
                else if (attempt.Action is "waitForUser" or "executeSequence") { index++; snapshot = null; }
            }
            var statusName = new CommandStatusConverter().Map.Single(p => p.Value == status).Name;
            if (status != CommandStatus.Succeeded)
            {
                surface!.Invalidate();
                error = status switch
                {
                    CommandStatus.TimedOut => "TIMEOUT", CommandStatus.Cancelled => "USER_INTERRUPTED",
                    CommandStatus.OutcomeUnknown => "OUTCOME_UNKNOWN",
                    _ when result.Error is ErrorCode.Timeout or ErrorCode.UserInterrupted or ErrorCode.OutcomeUnknown => "ACTION_FAILED",
                    _ => new ErrorCodeConverter().Map.Single(p => p.Value == result.Error).Name
                };
                snapshot = null;
            }
            attempt.Outcome = new(done.RequestId, handle!, attempt.Id, attempt.Sequence, revision, statusName, proof, error);
            await ReportAsync(attempt, done.RequestId);
        }
    }
}
