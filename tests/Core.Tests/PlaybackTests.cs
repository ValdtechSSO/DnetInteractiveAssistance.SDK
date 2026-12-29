using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Condition = SemaTrail.Contracts.Condition;
using Target = SemaTrail.Contracts.Target;

namespace Core.Tests;

public sealed class PlaybackTests
{
    private sealed class Output : IGuidePlayback
    {
        public int Starts;
        public int Moves;
        public bool Active;
        public void Explain(AgentCommand order, string text) { Starts++; Active = true; }
        public void Move(AgentCommand order) => Moves++;
        public void Interrupt() => Active = false;
    }

    private static AgentCommand Sequence(SessionHarness h) => h.Command(CommandNames.ExecuteSequence,
        new SequencePayload(500, "Aquí", new Condition { AnyActivated = [SessionHarness.Open] }, 1000), SessionHarness.Open);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skip_or_disappearance_silences_a_sequence_immediately_and_duplicates_do_nothing(bool skip)
    {
        var h = new SessionHarness();
        var output = new Output();
        h.Engine.Playback = output;
        var command = Sequence(h);
        var pending = h.Engine.ExecuteAsync(command);
        Assert.True(output.Active);
        if (skip) Assert.True(h.Engine.SkipPointed());
        else h.Button.Dispose();
        Assert.False(output.Active);
        var result = await pending;
        Assert.Equal(skip ? "activated" : "gone", result.Result!.Event);
        Assert.Same(result, await h.Engine.ExecuteAsync(command));
        Assert.Equal(1, output.Starts);
        Assert.Equal(0, output.Moves);
        Assert.Equal(0, h.Writes);
    }

    [Fact]
    public async Task Early_click_and_highlight_failure_have_no_voice()
    {
        var h = new SessionHarness();
        var output = new Output();
        h.Engine.Playback = output;
        h.Visuals.Gate = new();
        var pending = h.Engine.ExecuteAsync(Sequence(h));
        h.Button.NotifyActivated();
        h.Visuals.Gate.SetResult();
        Assert.Equal("activated", (await pending).Result!.Event);
        h.Visuals.Visible = false;
        Assert.Equal(CommandStatus.Failed, (await h.Engine.ExecuteAsync(Sequence(h))).Status);
        Assert.Equal(0, output.Starts);
    }

    [Fact]
    public async Task Individual_drag_preserves_the_voice_across_observation_and_wait_until_an_endpoint_is_lost()
    {
        var h = new SessionHarness();
        var output = new Output();
        h.Engine.Playback = output;
        var drop = new Target(SessionHarness.Scope, "drop", "instance1");
        using var target = h.Registry.RegisterElement(new ElementRegistration
        {
            Target = drop, Role = ElementRole.Button, Handle = new FakeHandle(), State = () => new(true, true)
        });
        h.Registry.Refresh();
        await h.Engine.ExecuteAsync(h.Highlight());
        await h.Engine.ExecuteAsync(h.Command(CommandNames.Explain, new ExplainPayload { Text = "Arrastra" }, SessionHarness.Open));
        await h.Engine.ExecuteAsync(h.Command(CommandNames.GetUiState));
        await h.Engine.ExecuteAsync(h.Command(CommandNames.MoveCursor, new VisualPayload { DurationMs = 100 }, drop));
        var wait = h.Engine.ExecuteAsync(h.Command(CommandNames.WaitForUser, new Condition { AnyActivated = [drop] }));
        Assert.True(output.Active);
        Assert.Equal(1, output.Moves);
        Assert.Equal(1, output.Starts);
        target.Dispose();
        Assert.False(output.Active);
        Assert.Equal("gone", (await wait).Result!.Event);
    }
}
