using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transport;
using SemaTrail.Contracts.Runtime;
using Condition = SemaTrail.Contracts.Condition;

namespace Integration.Tests;

public class ObservationTests
{
    private const string Id = "s_observation";
    private static readonly UiSnapshot Screen = new()
    {
        SessionId = Id, Locale = "es-ES", AppVersion = FakeApp.Version, Revision = 7,
        ActiveScopes = ["app.shell"], Elements = [], Capabilities = []
    };

    private sealed class Script(params AgentDecision[] decisions) : IAssistanceAgent
    {
        private int index;
        public ValueTask<AgentDecision> NextAsync(AssistanceContext context, CancellationToken ct) =>
            new(index < decisions.Length ? decisions[index++] : new ConcludeDecision("Terminado", true));
    }

    private static readonly AgentDecision Move = new ProposeDecision(CommandNames.MoveCursor, FakeApp.Nav, new VisualPayload { DurationMs = 20 });
    private static readonly AgentDecision Highlight = new ProposeDecision(CommandNames.Highlight, FakeApp.Nav, new VisualPayload { DurationMs = 20 });
    private static readonly AgentDecision Explain = new ProposeDecision(CommandNames.Explain, null, new ExplainPayload { Text = "Aquí" });
    private static readonly AgentDecision Wait = new ProposeDecision(CommandNames.WaitForUser, null, new Condition { Activated = FakeApp.Nav });

    private sealed class Tab : IAsyncDisposable
    {
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        private readonly InProcessChannel ui;
        private readonly IAsyncEnumerator<ProtocolMessage> messages;
        private readonly Task run;

        public Tab(AssistanceHost host, bool demo = false)
        {
            (ui, var server) = InProcessChannel.CreatePair();
            run = host.RunAsync(server, FakeApp.User(demo), deadline.Token);
            messages = ui.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        }

        public ValueTask Send(ProtocolMessage message) => ui.SendAsync(message, deadline.Token);
        public ValueTask Ask() => Send(new UserMessage { SessionId = Id, Text = "Crear cliente" });
        public async Task Start(bool demo = false, bool stateAfterWait = false, bool ask = true)
        {
            await Send(new SessionStart
            {
                SessionId = Id, AppId = "fictional", AppVersion = FakeApp.Version, Locale = "es-ES",
                StateAfterWait = stateAfterWait, RequestedMode = demo ? AssistanceMode.Demonstration : AssistanceMode.Guided
            });
            Assert.True(await messages.MoveNextAsync());
            Assert.Equal(stateAfterWait && !demo, Assert.IsType<SessionReady>(messages.Current).StateAfterWait == true);
            Assert.Equal(!demo, Assert.IsType<SessionReady>(messages.Current).StateOnQuestion == true);
            if (ask) await Ask();
        }

        public async Task<AgentCommand> Next(string action, long revision = 7)
        {
            Assert.True(await messages.MoveNextAsync());
            var command = Assert.IsType<AgentCommand>(messages.Current);
            Assert.Equal(action, command.Action);
            Assert.Equal(action == CommandNames.GetUiState ? 0 : revision, command.ExpectedRevision);
            return command;
        }

        public ValueTask Finish(AgentCommand command, long revision = 7, ErrorCode? error = null) =>
            Send(new CommandResult
            {
                SessionId = Id, CommandId = command.CommandId, Sequence = command.Sequence, ObservedRevision = revision,
                Status = error switch { null => CommandStatus.Succeeded, ErrorCode.OutcomeUnknown => CommandStatus.OutcomeUnknown, _ => CommandStatus.Rejected },
                Error = error
            });

        public async Task Read(UiSnapshot screen)
        {
            var command = await Next(CommandNames.GetUiState);
            await Send(screen);
            await Finish(command, screen.Revision);
        }

        public async ValueTask DisposeAsync()
        {
            await ui.DisposeAsync();
            await messages.DisposeAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Dispose();
        }
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("stale")]
    [InlineData("language")]
    [InlineData("build")]
    [InlineData("resume")]
    [InlineData("demo")]
    [InlineData("resync")]
    public async Task Only_a_current_initial_observation_can_replace_the_first_read(string cause)
    {
        bool demo = cause == "demo";
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Move)), demo);
        await tab.Start(demo: demo, ask: false);
        var state = Screen;
        switch (cause)
        {
            case "stale": await tab.Send(new StateChanged { SessionId = Id, Revision = 8 }); break;
            case "language": state = state with { Locale = "en" }; break;
            case "build": state = state with { AppVersion = "another" }; break;
            case "resync": await tab.Send(Screen); break;
            case "resume":
                await tab.Send(new Pause { SessionId = Id });
                await tab.Send(new Resume { SessionId = Id });
                break;
        }
        await tab.Send(new UserMessage { SessionId = Id, Text = "Crear cliente", State = state });
        if (cause != "fresh") await tab.Read(Screen with { Revision = 8 });
        await tab.Next("moveCursor", cause == "fresh" ? 7 : 8);
    }

    [Fact]
    public async Task A_stable_step_reads_once_and_wait_always_refreshes_even_at_same_revision()
    {
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Move, Highlight, Explain, Wait)));
        await tab.Start();
        await tab.Read(Screen);
        await tab.Send(new StateChanged { SessionId = Id, Revision = 7 });
        await tab.Send(new StateChanged { SessionId = Id, Revision = 6 });
        foreach (var action in new[] { "moveCursor", "highlight", "explain", "waitForUser" })
            await tab.Finish(await tab.Next(action));
        await tab.Read(Screen with { Activations = [new(1, FakeApp.Nav, true)] });
        await tab.Next("explain");
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("intervention")]
    [InlineData("newerEvent")]
    [InlineData("newerResult")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("locale")]
    [InlineData("failed")]
    public async Task Invalidated_reads_cannot_restore_an_old_snapshot(string cause)
    {
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Move)));
        await tab.Start();
        var read = await tab.Next("getUiState");
        if (cause != "missing") await tab.Send(cause == "locale" ? Screen with { Locale = "en-US" } : Screen);
        switch (cause)
        {
            case "pause": await tab.Send(new Pause { SessionId = Id }); await tab.Send(new Resume { SessionId = Id }); break;
            case "intervention": await tab.Send(new UserIntervention { SessionId = Id, Revision = 8 }); await tab.Send(new Resume { SessionId = Id }); break;
            case "newerEvent": await tab.Send(new StateChanged { SessionId = Id, Revision = 8 }); break;
            case "duplicate": await tab.Send(Screen); break;
        }
        await tab.Finish(read, cause == "newerResult" ? 8 : 7, cause == "failed" ? ErrorCode.StaleState : null);
        await tab.Read(Screen with { Revision = 8 });
        await tab.Next("moveCursor", 8);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("stale")]
    [InlineData("changed")]
    [InlineData("observed")]
    public async Task A_partial_or_superseded_observation_is_not_reused(string reason)
    {
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Move, Highlight)));
        await tab.Start();
        await tab.Read(Screen with { Partial = reason == "partial" });
        var move = await tab.Next("moveCursor");
        if (reason == "changed") await tab.Send(new StateChanged { SessionId = Id, Revision = 8 });
        await tab.Finish(move, reason == "observed" ? 8 : 7, reason == "stale" ? ErrorCode.StaleState : null);
        await tab.Read(Screen with { Revision = 8 });
        await tab.Next("highlight", 8);
    }

    [Fact]
    public async Task A_stale_conclusion_is_replanned_instead_of_resending_the_same_text()
    {
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(new ConcludeDecision("Terminado", true), Move)));
        await tab.Start();
        await tab.Read(Screen);
        await tab.Finish(await tab.Next("explain"), 8, ErrorCode.StaleState);
        await tab.Read(Screen with { Revision = 8 });
        await tab.Next("moveCursor", 8);
    }

    [Fact]
    public async Task A_late_result_cannot_complete_a_different_read()
    {
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Move, Highlight)));
        await tab.Start();
        await tab.Read(Screen);
        var move = await tab.Next("moveCursor");
        await tab.Finish(move, 8, ErrorCode.StaleState);
        var refresh = await tab.Next("getUiState");
        await tab.Finish(move, 42);
        await tab.Send(Screen with { Revision = 8 });
        await tab.Finish(refresh, 8);
        await tab.Next("highlight", 8);
    }

    [Fact]
    public async Task Each_tab_reuses_only_its_own_observation_across_questions()
    {
        var host = FakeApp.CreateHost(agent: new Script());
        await using var a = new Tab(host);
        await using var b = new Tab(host);
        await a.Start();
        await a.Read(Screen);
        await a.Finish(await a.Next("explain"));
        await b.Start();
        await b.Read(Screen with { Revision = 42 });
        await b.Finish(await b.Next("explain", 42), 42);
        await a.Ask();
        await b.Ask();
        await a.Next("explain");
        await b.Next("explain", 42);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_operation_forces_observation_and_unknown_outcomes_stop_the_plan(bool unknown)
    {
        var operation = new ProposeDecision(CommandNames.InvokeAction, null, new InvokeActionPayload { ActionId = "customers.navigate" });
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(operation, Highlight)), demo: true);
        await tab.Start(demo: true);
        await tab.Read(Screen);
        await tab.Finish(await tab.Next("invokeAction"), error: unknown ? ErrorCode.OutcomeUnknown : null);
        await tab.Read(Screen);
        await tab.Next(unknown ? "explain" : "highlight");
    }

    private static CommandResult CompletedWait(AgentCommand wait, UiSnapshot? state) => new()
    {
        SessionId = Id, CommandId = wait.CommandId, Sequence = wait.Sequence, ObservedRevision = state?.Revision ?? 7,
        Status = CommandStatus.Succeeded, Result = new ResultData { Event = "activated" }, State = state
    };

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Negotiated_wait_replaces_the_observation_without_a_read(long revision)
    {
        var next = Screen with { Revision = revision, Activations = [new(1, FakeApp.Nav, true)] };
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Wait, Move)));
        await tab.Start(stateAfterWait: true);
        await tab.Read(Screen);
        var wait = await tab.Next("waitForUser");
        await tab.Send(new StateChanged { SessionId = Id, Revision = revision });
        await tab.Send(CompletedWait(wait, next));
        var move = await tab.Next("moveCursor", revision);
        await tab.Finish(move, revision);
        await tab.Next("explain", revision);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("notOffered")]
    [InlineData("noActivation")]
    [InlineData("differentControl")]
    [InlineData("pause")]
    [InlineData("intervention")]
    [InlineData("superseded")]
    [InlineData("resync")]
    [InlineData("locale")]
    [InlineData("build")]
    [InlineData("event")]
    [InlineData("late")]
    public async Task Unusable_wait_state_causes_one_read_without_repeating_the_wait(string cause)
    {
        await using var tab = new Tab(FakeApp.CreateHost(agent: new Script(Wait, Move)));
        await tab.Start(stateAfterWait: cause != "notOffered");
        await tab.Read(Screen);
        var wait = await tab.Next("waitForUser");
        var state = Screen with { Revision = 8, Activations = [new(1, FakeApp.Nav)] };
        var answer = CompletedWait(wait, state);
        switch (cause)
        {
            case "noActivation": answer = answer with { State = state with { Activations = null } }; break;
            case "differentControl": answer = answer with { State = state with { Activations = [new(1, FakeApp.Open)] } }; break;
            case "missing": answer = answer with { State = null }; break;
            case "locale": answer = answer with { State = state with { Locale = "en" } }; break;
            case "build": answer = answer with { State = state with { AppVersion = "another" } }; break;
            case "event": answer = answer with { Result = new ResultData { Event = "visible" } }; break;
            case "resync": await tab.Send(state); break;
            case "superseded": await tab.Send(new StateChanged { SessionId = Id, Revision = 9 }); break;
            case "intervention":
                await tab.Send(new UserIntervention { SessionId = Id, Revision = 8 });
                await tab.Send(new Resume { SessionId = Id });
                break;
            case "pause":
                await tab.Send(new Pause { SessionId = Id });
                await tab.Send(new Resume { SessionId = Id });
                break;
            case "late":
                await tab.Send(answer with { Sequence = wait.Sequence - 1 });
                await tab.Send(answer with { CommandId = "other" });
                answer = answer with { State = null };
                break;
        }
        await tab.Send(answer);
        await tab.Read(state with { Revision = 9 });
        await tab.Next("moveCursor", 9);
    }
}
