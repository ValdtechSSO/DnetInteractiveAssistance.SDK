using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Core;

public sealed partial class SessionEngine
{
    // One id and one deduplication entry. Keep the reservation even between two asynchronous effects.
    private string? sequenceId;
    private bool sequenceCancelled;

    private async Task<CommandResult> RunSequenceAsync(AgentCommand envelope, SequencePayload plan)
    {
        if (Mode != AssistanceMode.Guided) return Reject(envelope, ErrorCode.UnsupportedMode);
        var started = time.GetTimestamp();
        var floor = registry.ActivationSequence;
        var steps = new List<SequenceStep>(SequencePayload.Count);
        sequenceId = envelope.CommandId;
        sequenceCancelled = false;
        try
        {
            for (int i = 0; i < SequencePayload.Count; i++)
            {
                var part = plan.Part(envelope, i);
                int remaining = envelope.TimeoutMs - (int)time.GetElapsedTime(started).TotalMilliseconds;
                CommandResult result;
                if (sequenceCancelled || IsTerminal || State == SessionState.Paused)
                    result = Result(part, CommandStatus.Cancelled, ErrorCode.UserInterrupted);
                else if (remaining <= 0)
                    result = Result(part, CommandStatus.TimedOut, ErrorCode.Timeout);
                else if (i > 0 && EarlyActivation(plan, floor))
                {
                    // The activation already satisfies the wait. Do not mount another
                    // effect or open a cancellable wait for an event already observed.
                    activationFloor = registry.ActivationSequence;
                    pointedAt = null;
                    visuals.Clear();
                    steps.Add(new(CommandNames.WaitForUser, CommandStatus.Succeeded));
                    return Result(envelope, CommandStatus.Succeeded, null,
                        new ResultData { Steps = [.. steps], Event = "activated", RouteId = registry.CurrentRoute });
                }
                else
                    result = await RunAsync(part with { TimeoutMs = Math.Min(remaining, part.TimeoutMs) }, plan, floor);

                steps.Add(new(part.Action, result.Status));
                if (result.Status != CommandStatus.Succeeded || part.Action == CommandNames.WaitForUser)
                {
                    if (result.Status != CommandStatus.Succeeded)
                    {
                        pointedAt = null;
                        visuals.Clear();
                    }
                    return result with { Result = new ResultData { Steps = [.. steps], Event = result.Result?.Event, RouteId = result.Result?.RouteId } };
                }
            }
            throw new InvalidOperationException("Missing terminal wait.");
        }
        finally
        {
            sequenceId = null;
            if (State is SessionState.Executing or SessionState.WaitingForUser) Set(SessionState.Ready);
        }
    }

    private bool EarlyActivation(SequencePayload plan, long floor) =>
        registry.ActivationSequence > floor && registry.ActivatedAfter(floor, actual =>
            plan.Condition.Activated is { } target && Matches(target, actual) ||
            plan.Condition.AnyActivated?.Any(wanted => Matches(wanted, actual)) == true);
}
