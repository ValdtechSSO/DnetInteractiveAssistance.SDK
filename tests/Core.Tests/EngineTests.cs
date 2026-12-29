using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;

namespace Core.Tests;

public class EngineTests
{
    private static void AssertResult(CommandResult result, CommandStatus status, ErrorCode? error)
    {
        Assert.Equal((status, error), (result.Status, result.Error));
        Assert.NotEmpty(SemaTrailJson.Serialize(result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Silent_changes_are_detected_before_visual_or_operational_effects(bool operational)
    {
        var h = new SessionHarness(AssistanceMode.Demonstration);
        var before = h.Engine.Snapshot();
        var command = operational ? h.Activate() : h.Highlight();
        h.State = new(true, false);
        Assert.Equal(before.Revision, h.Registry.Revision);

        AssertResult(await h.Engine.ExecuteAsync(command), CommandStatus.Rejected, ErrorCode.StaleState);
        Assert.True(h.Registry.Revision > before.Revision);
        Assert.Empty(h.Visuals.Log);
        Assert.Equal(0, h.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Activation_advances_the_observation_even_without_a_visual_change(bool skipped)
    {
        var h = new SessionHarness();
        var before = h.Engine.Snapshot();
        h.Registry.NotifyActivated(SessionHarness.Open, skipped);
        var after = h.Engine.Snapshot();
        Assert.True(after.Revision > before.Revision);
        Assert.Equal(new UiActivation(1, SessionHarness.Open, skipped), Assert.Single(after.Activations!));
    }

    [Fact]
    public async Task Guided_highlights_and_never_acts()
    {
        var h = new SessionHarness();
        AssertResult(await h.Engine.ExecuteAsync(h.Highlight()), CommandStatus.Succeeded, null);
        AssertResult(await h.Engine.ExecuteAsync(h.Activate()), CommandStatus.Rejected, ErrorCode.UnsupportedMode);
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.InvokeAction, new InvokeActionPayload { ActionId = "customers.create.open" })), CommandStatus.Rejected, ErrorCode.UnsupportedMode);
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.Navigate, new NavigatePayload { RouteId = "x" })), CommandStatus.Rejected, ErrorCode.UnsupportedMode);
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.FillField, new FillFieldPayload { SampleKey = "x" }, SessionHarness.Open)), CommandStatus.Rejected, ErrorCode.UnsupportedMode);
        Assert.Equal(0, h.Writes);
        Assert.Equal(["highlight"], h.Visuals.Log);
    }

    [Fact]
    public async Task Demonstration_runs_registered_actions_only()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration);
        AssertResult(await h.Engine.ExecuteAsync(h.Activate()), CommandStatus.Succeeded, null);
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.InvokeAction, new InvokeActionPayload { ActionId = "customers.delete" })), CommandStatus.Rejected, ErrorCode.ActionNotRegistered);
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.FillField, new FillFieldPayload { SampleKey = "x" }, SessionHarness.Open)), CommandStatus.Rejected, ErrorCode.ActionNotRegistered);
        Assert.Equal(1, h.Writes);
    }

    [Fact]
    public async Task A_marked_button_without_a_registered_action_cannot_be_activated()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration);
        h.Registry.RegisterElement(new ElementRegistration { Target = new(SessionHarness.Scope, "other"), Role = ElementRole.Button, Handle = new FakeHandle(), State = () => new(true, true), ActionId = "other.run" });
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.Activate, target: new(SessionHarness.Scope, "other"))), CommandStatus.Rejected, ErrorCode.ActionNotRegistered);
    }

    [Fact]
    public async Task Sensitive_actions_stay_blocked_in_demonstration()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration, ActionImpact.Sensitive);
        AssertResult(await h.Engine.ExecuteAsync(h.Activate()), CommandStatus.Rejected, ErrorCode.NotAuthorized);
        Assert.Equal(0, h.Writes);
    }

    [Theory]
    [InlineData(false, true, ErrorCode.TargetNotVisible)]
    [InlineData(true, false, ErrorCode.TargetDisabled)]
    public async Task State_is_checked_right_before_acting(bool visible, bool enabled, ErrorCode expected)
    {
        var h = new SessionHarness(AssistanceMode.Demonstration) { State = new(visible, enabled) }; // cambia sin que el componente avise
        AssertResult(await h.Engine.ExecuteAsync(h.Activate()), CommandStatus.Rejected, expected);
        Assert.Equal(0, h.Writes);
    }

    [Fact]
    public async Task A_stale_revision_is_refused_but_reading_state_is_not()
    {
        var h = new SessionHarness();
        var stale = h.Highlight();
        h.Registry.SetRoute("customers");
        AssertResult(await h.Engine.ExecuteAsync(stale), CommandStatus.Rejected, ErrorCode.StaleState);
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.GetUiState, revision: 0)), CommandStatus.Succeeded, null);
        Assert.Empty(h.Visuals.Log);
    }

    [Fact]
    public async Task Waiting_accepts_an_older_revision_because_the_awaited_click_may_have_changed_it()
    {
        var h = new SessionHarness();
        await h.Engine.ExecuteAsync(h.Highlight());
        var wait = h.Command(CommandNames.WaitForUser, new Condition { Activated = SessionHarness.Open });
        h.Button.NotifyActivated();
        h.Button.Dispose();
        AssertResult(await h.Engine.ExecuteAsync(wait), CommandStatus.Succeeded, null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Waiting_for_a_control_that_leaves_without_a_click_ends_at_once(bool beforeWaiting)
    {
        var h = new SessionHarness();
        if (beforeWaiting) h.Button.Dispose();
        var waiting = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { Activated = SessionHarness.Open }));
        h.Button.Dispose();
        AssertResult(await waiting, CommandStatus.Failed, ErrorCode.TargetNotFound);
    }

    [Fact]
    public async Task A_resent_command_returns_its_result_without_repeating_the_write()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration, ActionImpact.BusinessWrite);
        var command = h.Activate();
        var first = await h.Engine.ExecuteAsync(command);
        Assert.Equal(first, await h.Engine.ExecuteAsync(command));
        Assert.Equal(1, h.Writes);
        AssertResult(await h.Engine.ExecuteAsync(command with { TimeoutMs = 5 }), CommandStatus.Rejected, ErrorCode.SequenceConflict);
        AssertResult(await h.Engine.ExecuteAsync(command with { CommandId = "c_other" }), CommandStatus.Rejected, ErrorCode.SequenceConflict);
        Assert.Equal(1, h.Writes);
    }

    [Fact]
    public async Task Only_one_command_runs_at_a_time()
    {
        var h = new SessionHarness();
        h.Visuals.Gate = new();
        var running = h.Engine.ExecuteAsync(h.Highlight());
        Assert.Equal(SessionState.Executing, h.Engine.State);
        AssertResult(await h.Engine.ExecuteAsync(h.Highlight()), CommandStatus.Rejected, ErrorCode.SequenceConflict);
        h.Visuals.Gate.SetResult();
        AssertResult(await running, CommandStatus.Succeeded, null);
        Assert.Equal(SessionState.Ready, h.Engine.State);
    }

    [Fact]
    public async Task Timeout_on_a_visual_command_is_reported_as_such()
    {
        var h = new SessionHarness();
        h.Visuals.Gate = new();
        var running = h.Engine.ExecuteAsync(h.Highlight());
        h.Time.Advance(TimeSpan.FromSeconds(2));
        AssertResult(await running, CommandStatus.TimedOut, ErrorCode.Timeout);
    }

    [Fact]
    public async Task A_write_that_does_not_answer_or_throws_has_an_unknown_outcome()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration, ActionImpact.BusinessWrite);
        h.Handler = _ => new(new TaskCompletionSource<ActionOutcome>().Task); // ignora la cancelación
        var running = h.Engine.ExecuteAsync(h.Activate());
        h.Time.Advance(TimeSpan.FromSeconds(2));
        AssertResult(await running, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown);
        h.Handler = _ => throw new InvalidOperationException("detalle interno");
        AssertResult(await h.Engine.ExecuteAsync(h.Activate()), CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown);
    }

    [Fact]
    public async Task Unmounting_the_target_aborts_the_highlight()
    {
        var h = new SessionHarness();
        h.Visuals.Gate = new();
        var running = h.Engine.ExecuteAsync(h.Highlight());
        h.Button.Dispose();
        AssertResult(await running, CommandStatus.Failed, ErrorCode.TargetNotFound);
    }

    [Fact]
    public async Task Waiting_ends_with_the_real_activation_of_that_target()
    {
        var h = new SessionHarness();
        var other = h.Registry.RegisterElement(new ElementRegistration { Target = new(SessionHarness.Scope, "other"), Role = ElementRole.Button, Handle = new FakeHandle(), State = () => new(true, true) });
        var waiting = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { Activated = SessionHarness.Open }));
        Assert.Equal(SessionState.WaitingForUser, h.Engine.State);
        other.NotifyActivated();
        Assert.False(waiting.IsCompleted);
        h.Button.NotifyActivated();
        var result = await waiting;
        AssertResult(result, CommandStatus.Succeeded, null);
        Assert.Equal("activated", result.Result!.Event);
    }

    [Fact]
    public async Task A_click_made_while_reading_the_explanation_is_not_lost()
    {
        var h = new SessionHarness();
        h.Button.NotifyActivated(); // antes de señalarlo no cuenta
        await h.Engine.ExecuteAsync(h.Highlight());
        h.Button.NotifyActivated();
        await h.Engine.ExecuteAsync(h.Command(CommandNames.Explain, new ExplainPayload { Text = "Pulsa aquí." }));
        var wait = new Condition { Activated = SessionHarness.Open };
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, wait)), CommandStatus.Succeeded, null);
        Assert.False(h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, wait)).IsCompleted); // un clic satisface una sola espera
    }

    [Fact]
    public async Task An_allowed_later_target_activated_during_explanation_counts_once()
    {
        var h = new SessionHarness();
        var later = new Target(SessionHarness.Scope, "later");
        var wait = new Condition { AnyActivated = [SessionHarness.Open, later] };
        await h.Engine.ExecuteAsync(h.Highlight());
        await h.Engine.ExecuteAsync(h.Command(CommandNames.Explain, new ExplainPayload { Text = "Pulsa aquí." }));
        h.Registry.NotifyActivated(later);
        var first = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, wait));
        h.Time.Advance(TimeSpan.FromSeconds(2));
        AssertResult(await first, CommandStatus.Succeeded, null);
        var next = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, wait));
        Assert.False(next.IsCompleted);
        h.Engine.Cancel();
        AssertResult(await next, CommandStatus.Cancelled, ErrorCode.UserInterrupted);
    }

    [Fact]
    public async Task Global_cancel_clears_the_highlight_and_discards_early_activations()
    {
        var h = new SessionHarness();
        await h.Engine.ExecuteAsync(h.Highlight());
        h.Button.NotifyActivated();
        h.Engine.Cancel();
        Assert.Equal("clear", h.Visuals.Log.Last());
        var wait = new Condition { AnyActivated = [SessionHarness.Open] };
        var next = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, wait));
        Assert.False(next.IsCompleted);
        h.Button.NotifyActivated();
        AssertResult(await next, CommandStatus.Succeeded, null);
    }

    [Fact]
    public async Task Waiting_for_visibility_ends_when_a_refresh_sees_it()
    {
        var h = new SessionHarness { State = new(false, true) };
        var waiting = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { Visible = SessionHarness.Open }));
        h.Registry.Refresh();
        Assert.False(waiting.IsCompleted);
        h.State = new(true, true);
        h.Registry.Refresh();
        Assert.Equal("visible", (await waiting).Result!.Event);
    }

    [Fact]
    public async Task A_wait_that_expired_does_not_touch_what_is_pointed_at_later()
    {
        var h = new SessionHarness { State = new(false, true) };
        var waiting = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { Visible = SessionHarness.Open }));
        h.Time.Advance(TimeSpan.FromSeconds(2));
        AssertResult(await waiting, CommandStatus.TimedOut, ErrorCode.Timeout);
        AssertResult(await h.Engine.ExecuteAsync(h.Highlight()), CommandStatus.Succeeded, null);
        h.State = new(true, true); // ahora se cumple lo que esperaba
        h.Registry.Refresh();
        await Task.Delay(20);
        Assert.Equal(["highlight"], h.Visuals.Log);
    }

    [Fact]
    public async Task A_control_that_appears_already_visible_ends_the_wait()
    {
        var h = new SessionHarness();
        var late = new Target(SessionHarness.Scope, "late");
        var waiting = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { Visible = late }));
        h.Registry.RegisterElement(new ElementRegistration { Target = late, Role = ElementRole.TextBox, Handle = new FakeHandle(), State = () => new(true, true) });
        var revision = h.Registry.Revision;
        h.Registry.Refresh();
        AssertResult(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), CommandStatus.Succeeded, null);
        Assert.Equal(revision, h.Registry.Revision); // leerlo por primera vez no es un cambio
    }

    [Fact]
    public async Task Navigation_succeeds_only_when_the_route_is_observed()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration);
        var honest = true;
        h.Registry.RegisterRoute(new RouteRegistration { Id = "customers", Navigate = () => { if (honest) h.Registry.SetRoute("customers"); } });
        AssertResult(await h.Engine.ExecuteAsync(h.Command(CommandNames.Navigate, new NavigatePayload { RouteId = "customers" })), CommandStatus.Succeeded, null);
        h.Registry.SetRoute("home");
        honest = false; // un guard de la aplicación impide navegar
        var running = h.Engine.ExecuteAsync(h.Command(CommandNames.Navigate, new NavigatePayload { RouteId = "customers" }));
        h.Time.Advance(TimeSpan.FromSeconds(2));
        AssertResult(await running, CommandStatus.TimedOut, ErrorCode.Timeout);
    }

    [Fact]
    public async Task Pause_cancels_clears_and_blocks_until_resumed()
    {
        var h = new SessionHarness();
        var waiting = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { ScopeActive = "dialog" }));
        Assert.True(h.Engine.Pause());
        AssertResult(await waiting, CommandStatus.Cancelled, ErrorCode.UserInterrupted);
        Assert.Equal(SessionState.Paused, h.Engine.State);
        Assert.Equal(["clear"], h.Visuals.Log);
        AssertResult(await h.Engine.ExecuteAsync(h.Highlight()), CommandStatus.Rejected, ErrorCode.UserInterrupted);
        Assert.True(h.Engine.Resume());
        AssertResult(await h.Engine.ExecuteAsync(h.Highlight()), CommandStatus.Succeeded, null);
    }

    [Fact]
    public async Task Unexpected_interaction_pauses_a_demonstration_but_not_a_guide()
    {
        var guided = new SessionHarness();
        guided.Visuals.Gate = new();
        _ = guided.Engine.ExecuteAsync(guided.Highlight());
        Assert.False(guided.Engine.UserIntervened());

        var demo = new SessionHarness(AssistanceMode.Demonstration);
        demo.Visuals.Gate = new();
        var running = demo.Engine.ExecuteAsync(demo.Highlight());
        Assert.True(demo.Engine.UserIntervened());
        AssertResult(await running, CommandStatus.Cancelled, ErrorCode.UserInterrupted);
    }

    [Fact]
    public async Task Ending_releases_everything_and_late_commands_do_not_run()
    {
        var h = new SessionHarness(AssistanceMode.Demonstration);
        h.Engine.End(SessionState.Cancelled);
        AssertResult(await h.Engine.ExecuteAsync(h.Activate()), CommandStatus.Rejected, ErrorCode.SessionExpired);
        Assert.Equal(0, h.Writes);
        Assert.Equal(["clear"], h.Visuals.Log);
        h.Engine.Connect("s_2", "build-1", "es-ES");
        h.Engine.Ready(AssistanceMode.Guided);
        AssertResult(await h.Engine.ExecuteAsync(h.Highlight()), CommandStatus.Rejected, ErrorCode.SessionExpired); // sesión anterior
    }
}
