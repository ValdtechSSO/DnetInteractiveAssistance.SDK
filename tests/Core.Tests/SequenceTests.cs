using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Condition = SemaTrail.Contracts.Condition;
using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;

namespace Core.Tests;

public class SequenceTests
{
    private static AgentCommand Step(SessionHarness h, int budget = 5000) =>
        h.Command(CommandNames.ExecuteSequence, new SequencePayload(600, "Aquí", new Condition { Activated = SessionHarness.Open }, 1000),
            SessionHarness.Open, timeoutMs: budget);

    [Fact]
    public async Task One_order_runs_the_step_and_replay_does_not_repeat_effects()
    {
        var h = new SessionHarness();
        var step = Step(h);
        var task = h.Engine.ExecuteAsync(step);
        Assert.Equal(SessionState.WaitingForUser, h.Engine.State);
        Assert.Equal(["move", "highlight", "explain:Aquí"], h.Visuals.Log);
        Assert.Equal(ErrorCode.SequenceConflict, (await h.Engine.ExecuteAsync(step)).Error);
        h.Button.NotifyActivated();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CommandStatus.Succeeded, result.Status);
        Assert.Equal("activated", result.Result!.Event);
        Assert.Equal(["moveCursor", "highlight", "explain", "waitForUser"], result.Result.Steps!.Select(s => s.Action));
        Assert.All(result.Result.Steps!, step => Assert.Equal(CommandStatus.Succeeded, step.Status));
        Assert.Same(result, await h.Engine.ExecuteAsync(step));
        Assert.Equal(ErrorCode.SequenceConflict, (await h.Engine.ExecuteAsync(step with { TimeoutMs = 5010 })).Error);
        Assert.Equal(["move", "highlight", "explain:Aquí", "clear"], h.Visuals.Log);
        Assert.True(SemaTrailJson.TryDeserialize(SemaTrailJson.Serialize(result), out _, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_early_click_counts_once_even_if_the_control_disappears(bool duringMovement)
    {
        var h = new SessionHarness();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (duringMovement) h.Visuals.Movement = gate;
        else h.Visuals.Gate = gate;
        h.Button.NotifyActivated(); // An older activation cannot satisfy this attempt.
        var step = Step(h);
        var task = h.Engine.ExecuteAsync(step);
        Assert.False(task.IsCompleted);
        h.Button.NotifyActivated();
        h.Button.Dispose();
        gate.SetResult();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CommandStatus.Succeeded, result.Status);
        Assert.Equal("activated", result.Result!.Event);
        Assert.Equal(duringMovement ? 2 : 3, result.Result.Steps!.Length);
        Assert.Equal(CommandNames.WaitForUser, result.Result.Steps[^1].Action);
        Assert.DoesNotContain("explain:Aquí", h.Visuals.Log);
        Assert.True(SemaTrailJson.TryDeserialize(SemaTrailJson.Serialize(result), out _, out _));
    }

    [Theory]
    [InlineData("pause", CommandStatus.Cancelled, ErrorCode.UserInterrupted)]
    [InlineData("cancel", CommandStatus.Cancelled, ErrorCode.UserInterrupted)]
    [InlineData("timeout", CommandStatus.TimedOut, ErrorCode.Timeout)]
    [InlineData("stale", CommandStatus.Rejected, ErrorCode.StaleState)]
    public async Task An_interruption_reports_only_the_attempted_prefix(string action, CommandStatus expected, ErrorCode error)
    {
        var h = new SessionHarness(stateAfterWait: true);
        h.Visuals.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Engine.Snapshot();
        var step = Step(h);
        var task = h.Engine.ExecuteAsync(step);
        Assert.Equal(["move", "highlight"], h.Visuals.Log);
        Assert.False(h.Engine.Cancel("other"));
        switch (action)
        {
            case "pause": Assert.True(h.Engine.Pause()); break;
            case "cancel": Assert.True(h.Engine.Cancel(step.CommandId)); break;
            case "timeout": h.Time.Advance(TimeSpan.FromMilliseconds(1001)); break;
            case "stale": h.State = new(false, false); h.Visuals.Gate.SetResult(); break;
        }
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(result.State);
        Assert.Equal(expected, result.Status);
        Assert.Equal(error, result.Error);
        Assert.Equal(action == "stale" ? "explain" : "highlight", result.Result!.Steps![^1].Action);
        Assert.Equal(expected, result.Result.Steps[^1].Status);
        Assert.DoesNotContain("explain:Aquí", h.Visuals.Log);
        Assert.Equal(action == "pause" ? SessionState.Paused : SessionState.Ready, h.Engine.State);
        Assert.True(SemaTrailJson.TryDeserialize(SemaTrailJson.Serialize(result), out _, out _));
    }

    [Fact]
    public async Task The_overall_deadline_includes_time_spent_moving()
    {
        var h = new SessionHarness();
        h.Visuals.Movement = new();
        var task = h.Engine.ExecuteAsync(Step(h, budget: 1200));
        h.Time.Advance(TimeSpan.FromMilliseconds(800));
        h.Visuals.Movement.SetResult();
        Assert.Equal(SessionState.WaitingForUser, h.Engine.State);
        h.Time.Advance(TimeSpan.FromMilliseconds(401));
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CommandStatus.TimedOut, result.Status);
        Assert.Equal("waitForUser", result.Result!.Steps![^1].Action);
    }

    [Fact]
    public async Task A_skipped_step_preserves_skip_evidence()
    {
        var h = new SessionHarness();
        var task = h.Engine.ExecuteAsync(Step(h));
        Assert.True(h.Engine.SkipPointed());
        Assert.Equal(CommandStatus.Succeeded, (await task.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.True(Assert.Single(h.Engine.Snapshot().Activations!).Skipped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_retains_the_original_activation_and_skip_evidence(bool skip)
    {
        var h = new SessionHarness(stateAfterWait: true);
        var command = Step(h);
        var pending = h.Engine.ExecuteAsync(command);
        if (skip) Assert.True(h.Engine.SkipPointed());
        else h.Button.NotifyActivated();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        var state = Assert.IsType<UiSnapshot>(result.State);
        Assert.Equal(result.ObservedRevision, state.Revision);
        Assert.Equal(skip, Assert.Single(state.Activations!).Skipped);
        h.Button.NotifyActivated();
        var replay = await h.Engine.ExecuteAsync(command);
        Assert.Same(result, replay);
        Assert.Single(replay.State!.Activations!);
        Assert.True(h.Engine.Snapshot().Revision > replay.ObservedRevision);
    }

    [Fact]
    public async Task A_failed_observer_cannot_turn_a_confirmed_click_into_a_failure()
    {
        var h = new SessionHarness(stateAfterWait: true);
        var task = h.Engine.ExecuteAsync(Step(h));
        h.Registry.Refreshing += () => throw new InvalidOperationException("Failed observer");
        h.Button.NotifyActivated();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CommandStatus.Succeeded, result.Status);
        Assert.Equal("activated", result.Result!.Event);
        Assert.Null(result.State);
    }

    [Fact]
    public async Task A_page_change_completes_capture_without_advancing_the_fallback_timer()
    {
        var h = new SessionHarness(stateAfterWait: true, page: true);
        h.Visuals.Movement = new();
        var pending = h.Engine.ExecuteAsync(Step(h));
        h.Button.NotifyActivated();
        h.Visuals.Movement.SetResult();
        Assert.Equal(SessionState.Ready, h.Engine.State);
        Assert.False(pending.IsCompleted);
        using var scope = h.Registry.EnterScope("updated");
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("activated", result.Result!.Event);
        Assert.Contains("updated", result.State!.ActiveScopes);
        Assert.Equal(h.Registry.Revision, result.ObservedRevision);
    }

    [Fact]
    public async Task A_transient_button_change_waits_for_the_bounded_page_fallback()
    {
        var h = new SessionHarness(stateAfterWait: true, page: true);
        h.Visuals.Movement = new();
        var pending = h.Engine.ExecuteAsync(Step(h));
        h.Button.NotifyActivated();
        h.Visuals.Movement.SetResult();
        h.State = new(true, false);
        h.Button.NotifyChanged();
        h.Time.Advance(TimeSpan.FromMilliseconds(47));
        Assert.False(pending.IsCompleted);
        h.Time.Advance(TimeSpan.FromMilliseconds(1));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CommandStatus.Succeeded, result.Status);
        Assert.False(Assert.Single(result.State!.Elements).Enabled);
    }

    [Fact]
    public async Task A_pause_during_page_update_discards_the_snapshot_and_keeps_the_click()
    {
        var h = new SessionHarness(stateAfterWait: true, page: true);
        h.Visuals.Movement = new();
        var step = Step(h);
        var pending = h.Engine.ExecuteAsync(step);
        h.Button.NotifyActivated();
        h.Visuals.Movement.SetResult();
        Assert.Equal(SessionState.Ready, h.Engine.State);
        Assert.False(pending.IsCompleted);
        Assert.Equal(ErrorCode.SequenceConflict, (await h.Engine.ExecuteAsync(step)).Error);
        Assert.True(h.Engine.Pause());
        Assert.True(h.Engine.Resume());
        h.Time.Advance(TimeSpan.FromMilliseconds(100));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CommandStatus.Succeeded, result.Status);
        Assert.Null(result.State);
    }

    [Fact]
    public async Task A_partial_observation_is_omitted_without_losing_the_terminal_wait()
    {
        var h = new SessionHarness(stateAfterWait: true);
        var pending = h.Engine.ExecuteAsync(Step(h));
        for (int i = 0; i < 2; i++)
            h.Registry.RegisterElement(new ElementRegistration
            {
                Target = new(SessionHarness.Scope, "ambiguous"), Role = ElementRole.Button,
                Handle = new FakeHandle(), State = () => new(true, true)
            });
        h.Button.NotifyActivated();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(h.Engine.Snapshot().Partial);
        Assert.Null(result.State);
        Assert.Equal("activated", result.Result!.Event);
        Assert.Equal(CommandStatus.Succeeded, result.Status);
    }
}
