using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Text.Json;
using System.Text.Json.Nodes;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;
using InteractiveAssistance.ProtocolFixtures;

namespace Protocol.Tests;

public class ProtocolTests
{
    public static TheoryData<string> ValidNames => new(Fixtures.Valid.Select(f => f.Name));
    public static TheoryData<string> InvalidNames => new(Fixtures.Invalid.Select(f => f.Name));

    [Theory, MemberData(nameof(ValidNames))]
    public void Valid_fixture_round_trips_without_loss(string name)
    {
        var json = Fixtures.Valid.Single(f => f.Name == name).Json;
        Assert.True(SemaTrailJson.TryDeserialize(json, out var message, out _));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(SemaTrailJson.Serialize(message))));
    }

    [Theory, MemberData(nameof(InvalidNames))]
    public void Invalid_fixture_is_rejected_with_its_code(string name)
    {
        var (_, json, expected) = Fixtures.Invalid.Single(f => f.Name == name);
        Assert.False(SemaTrailJson.TryDeserialize(json, out var message, out var error));
        Assert.Null(message);
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Every_message_type_has_a_valid_fixture() =>
        Assert.Equal(SemaTrailJson.MessageTypes.Order(), Fixtures.Valid.Select(f => (string)JsonNode.Parse(f.Json)!["type"]!).Distinct().Order());

    [Theory]
    [InlineData("guided", 58)]
    [InlineData("clarification", 21)]
    public void Recorded_legacy_sessions_preserve_the_wire_and_command_lifecycle(string name, int commands)
    {
        var path = Path.Combine(FindRoot(), "tests/Protocol.Fixtures/legacy-1.0", name + ".jsonl");
        AgentCommand? pending = null;
        var acknowledged = false;
        var snapshot = false;
        var sequence = 0;
        var messages = new List<ProtocolMessage>();
        foreach (var line in File.ReadLines(path))
        {
            using var record = JsonDocument.Parse(line);
            var wire = record.RootElement.GetProperty("message").GetRawText().Replace("\"schemaVersion\":\"1.0\"", "\"schemaVersion\":\"0.7.0\"");
            Assert.True(SemaTrailJson.TryDeserialize(wire, out var message, out _));
            Assert.Equal("s_fixture", message.SessionId);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(wire), JsonNode.Parse(SemaTrailJson.Serialize(message))));
            Assert.Equal(message is SessionReady or AgentCommand or Cancel ? "host" : "client",
                record.RootElement.GetProperty("from").GetString());
            messages.Add(message);
            switch (message)
            {
                case AgentCommand command:
                    Assert.Null(pending);
                    Assert.Equal(++sequence, command.Sequence);
                    Assert.False(ModePolicy.IsOperational(command.Action));
                    pending = command;
                    acknowledged = snapshot = false;
                    break;
                case CommandAcknowledged ack:
                    Assert.NotNull(pending);
                    Assert.False(acknowledged);
                    Assert.Equal((pending.CommandId, pending.Sequence), (ack.CommandId, ack.Sequence));
                    acknowledged = true;
                    break;
                case UiSnapshot:
                    Assert.True(acknowledged);
                    Assert.Equal(CommandNames.GetUiState, pending?.Action);
                    snapshot = true;
                    break;
                case CommandResult result:
                    Assert.NotNull(pending);
                    Assert.True(acknowledged);
                    Assert.Equal((pending.CommandId, pending.Sequence), (result.CommandId, result.Sequence));
                    Assert.Equal(pending.Action == CommandNames.GetUiState && result.Status == CommandStatus.Succeeded, snapshot);
                    pending = null;
                    break;
            }
        }
        Assert.IsType<SessionStart>(messages[0]);
        Assert.Equal(AssistanceMode.Guided, Assert.IsType<SessionReady>(messages[1]).Mode);
        Assert.IsType<SessionEnd>(messages[^1]);
        Assert.Null(pending);
        Assert.Equal(commands, sequence);
    }

    [Fact]
    public void Every_command_yields_a_typed_payload()
    {
        var target = new Target("s", "t");
        (string, Target?, CommandPayload)[] cases =
        [
            (CommandNames.GetUiState, null, new EmptyPayload()), (CommandNames.GetAvailableActions, null, new EmptyPayload()),
            (CommandNames.Navigate, null, new NavigatePayload { RouteId = "r" }), (CommandNames.Highlight, target, new VisualPayload { DurationMs = 1 }),
            (CommandNames.MoveCursor, target, new VisualPayload { DurationMs = 1 }), (CommandNames.Explain, target, new ExplainPayload { Text = "x" }),
            (CommandNames.WaitForUser, null, new Condition { ScopeActive = "s" }), (CommandNames.Activate, target, new EmptyPayload()),
            (CommandNames.FillField, target, new FillFieldPayload { SampleKey = "k" }), (CommandNames.InvokeAction, null, new InvokeActionPayload { ActionId = "a" }),
            (CommandNames.ExecuteSequence, target, new SequencePayload(600, "Aquí", new Condition { Activated = target }, 5000)),
            (CommandNames.Stop, null, new EmptyPayload()),
        ];
        Assert.Equal(CommandNames.All.Order(), cases.Select(c => c.Item1).Order());
        foreach (var (action, t, payload) in cases)
        {
            var command = new AgentCommand { SessionId = "s", CommandId = "c", Sequence = 1, Action = action, Target = t, Payload = SemaTrailJson.WritePayload(payload), TimeoutMs = 1 };
            Assert.True(SemaTrailJson.TryGetPayload(command, out var read), action);
            Assert.Equal(payload, read);
        }
    }

    [Fact]
    public void Runtime_and_consumer_share_the_contract_but_reject_each_others_frames()
    {
        Assert.Same(typeof(Target).Assembly, typeof(AgentCommand).Assembly);
        Assert.Same(typeof(Condition).Assembly, typeof(SemaTrailJson).Assembly);
        Assert.Equal("SemaTrail.Contracts", typeof(ProtocolMessage).Assembly.GetName().Name);
        var runtime = SemaTrailJson.Serialize(new Pause { SessionId = "s" });
        Assert.Throws<JsonException>(() => SemaTrail.Contracts.SemaTrailJson.Read(runtime, SemaTrail.Contracts.Sender.Consumer));
        var external = SemaTrail.Contracts.SemaTrailJson.Write(
            new SemaTrail.Contracts.PauseBody("r", "s"), SemaTrail.Contracts.Sender.Consumer);
        Assert.False(SemaTrailJson.TryDeserialize(external, out _, out _));
    }

    [Fact]
    public void All_wait_predicates_survive_the_UI_channel_without_relaxing_the_policy()
    {
        var t = new Target("list", "new", "row");
        Condition[] cases = [new(Activated: t), new(Visible: t), new(Enabled: t),
            new(ScopeActive: "list"), new(RouteActive: "list"), new(AnyActivated: [t])];
        foreach (var condition in cases)
        {
            var command = new AgentCommand
            {
                SessionId = "s", CommandId = "c", Sequence = 1, Action = CommandNames.WaitForUser,
                TimeoutMs = 1, Payload = SemaTrailJson.WritePayload(condition)
            };
            Assert.True(SemaTrailJson.TryDeserialize(SemaTrailJson.Serialize(command), out var frame, out _));
            Assert.True(SemaTrailJson.TryGetPayload(Assert.IsType<AgentCommand>(frame), out var payload));
            Assert.True(Assert.IsType<Condition>(payload).IsValid());
            Assert.True(JsonElement.DeepEquals(Assert.IsType<JsonElement>(command.Payload), Assert.IsType<JsonElement>(SemaTrailJson.WritePayload(payload))));
            Assert.False((condition with { Activated = t, Visible = t }).IsValid());
        }
    }

    [Fact]
    public void Simultaneous_sessions_never_share_serialized_content()
    {
        Parallel.For(0, 192, i =>
        {
            var text = i % 2 == 0 ? new string('ñ', 1200) : "Hola";
            var input = new UserMessage { SessionId = $"s{i}", Text = $"{i} {text}" };
            var json = SemaTrailJson.Serialize(input);
            Assert.True(SemaTrailJson.TryDeserialize(json, out var output, out _));
            Assert.Equal(input, Assert.IsType<UserMessage>(output));
        });
    }

    [Fact]
    public void Serialize_refuses_an_invalid_message() =>
        Assert.Throws<ArgumentException>(() => SemaTrailJson.Serialize(new Pause { SessionId = "no válido" }));

    [Theory]
    [InlineData("customers.import.open", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData(".a", false)]
    [InlineData("a.", false)]
    [InlineData("a b", false)]
    [InlineData("a/b", false)]
    [InlineData("ñ", false)]
    [InlineData("javascript:alert", false)]
    public void Id_rules(string id, bool valid) => Assert.Equal(valid, ProtocolLimits.IsValidId(id));

    [Theory]
    [InlineData("1.0")]
    [InlineData("0.3.0")]
    [InlineData("0.4.0")]
    [InlineData("0.5.0")]
    [InlineData("0.6.0")]
    public void Old_versions_are_never_negotiated_by_fallback(string version)
    {
        var old = SemaTrailJson.Serialize(new Pause { SessionId = "s" }).Replace(SemaTrailJson.Version, version);
        foreach (var role in Enum.GetValues<SemaTrail.Contracts.Sender>())
            Assert.Throws<JsonException>(() => SemaTrailJson.Read(old, role));
    }

    [Fact]
    public void Every_surface_message_uses_the_same_entry_point_and_version_as_the_consumer()
    {
        foreach (var (_, json) in Fixtures.Valid)
        {
            var frame = JsonElement.Parse(json);
            Assert.Equal(SemaTrailJson.Version, frame.GetProperty("body").GetProperty("schemaVersion").GetString());
            var role = frame.GetProperty("type").GetString() is "sessionReady" or "cancel" or "agentCommand" or "resyncRequired"
                ? SemaTrail.Contracts.Sender.Controller : SemaTrail.Contracts.Sender.Surface;
            var parsed = SemaTrailJson.Read(json, role);
            Assert.True(JsonElement.DeepEquals(frame, JsonElement.Parse(SemaTrailJson.Write(parsed.Body, role))));
            Assert.Throws<JsonException>(() => SemaTrailJson.Read(json, SemaTrail.Contracts.Sender.Consumer));
            Assert.Throws<JsonException>(() => SemaTrailJson.Read(json, SemaTrail.Contracts.Sender.Host));
        }
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "global.json"))) directory = directory.Parent;
        return directory.FullName;
    }

    [Fact]
    public void An_oversized_observation_is_omitted_before_sending_the_result()
    {
        var fixture = Fixtures.Valid.Single(x => x.Name == "wait-state");
        Assert.True(SemaTrailJson.TryDeserialize(fixture.Json, out var message, out _));
        var result = Assert.IsType<CommandResult>(message);
        var label = new string('a', ProtocolLimits.MaxTextLength);
        var large = result with { State = result.State! with
        {
            Elements = Enumerable.Range(0, 150).Select(i => new UiElement
            {
                Id = "item" + i, Scope = "list", Label = label, Role = ElementRole.Button,
                Visible = true, Enabled = true, Operations = [], Impact = ActionImpact.Visual
            }).ToArray()
        } };
        var wire = SemaTrailJson.Serialize(large);
        Assert.True(SemaTrailJson.TryDeserialize(wire, out var decoded, out _));
        var sent = Assert.IsType<CommandResult>(decoded);
        Assert.Null(sent.State);
        Assert.Equal("activated", sent.Result!.Event);
        Assert.Equal(CommandStatus.Succeeded, sent.Status);
        Assert.Equal(result.CommandId, sent.CommandId);
        Assert.Throws<ArgumentException>(() => SemaTrailJson.Serialize(large.State!));
        var question = new UserMessage { SessionId = result.SessionId, State = large.State, Text = "Ayuda" };
        Assert.True(SemaTrailJson.TryDeserialize(SemaTrailJson.Serialize(question), out var frame, out _));
        var received = Assert.IsType<UserMessage>(frame);
        Assert.Equal(question.Text, received.Text);
        Assert.Null(received.State);
    }
}
