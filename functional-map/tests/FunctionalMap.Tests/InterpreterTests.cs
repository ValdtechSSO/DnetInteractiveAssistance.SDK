using System.Text.Json;
using FunctionalMap;
using FunctionalMap.Analyzer;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Agent.Model;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace FunctionalMapTests;

public class InterpreterTests
{
    private sealed class FakeModel(string answer) : IChatClient
    {
        public List<string> Inputs { get; } = [];
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Inputs.Add(messages.Last().Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)) { FinishReason = ChatFinishReason.Stop, ModelId = "served" });
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private const string Good = """{"description":"Da de alta un cliente con su nombre.","aliasesEs":["Crear cliente","dar de alta a un cliente nuevo","cliente","borrar cliente","incorporar cliente"],"aliasesEn":["add a customer"],"evidence":["N1","N2"],"uncertainties":["No consta quién puede guardar."]}""";

    private static MapDocument Map(string secondTitle = "Eliminar cliente")
    {
        static MapFeature Feature(string id, string title, string target, params string[] aliases) => new(new ProductFeature
        {
            Id = id, Title = title, Aliases = aliases,
            Steps = [new() { Id = "open", Target = new Target("list", target), Explanation = "Pulsa.", Completion = new() { Activated = new Target("list", target) }, Status = EvidenceStatus.Declared }],
        }, new Dictionary<string, IReadOnlyList<string>> { ["open"] = ["ev:Secret/Path.cs:1:1"] });
        static GraphNode Node(string id, NodeKind kind, string name) => new(id, kind, name, new Dictionary<string, string>(), ["ev:Secret/Path.cs:1:1"]);
        return new MapDocument
        {
            Build = new("app", "v1", "r1", "net10.0", "f"), Evidence = [new("ev:Secret/Path.cs:1:1", "x/1", "Secret/Path.cs", 1, 1, "00", "SourceCSharp")],
            Nodes = [Node("target:list/create", NodeKind.UiTarget, "create"), Node("handler:Save()", NodeKind.Handler, "Save"), Node("target:list/delete", NodeKind.UiTarget, "delete")],
            Edges = [new("target:list/create", "handler:Save()", EdgeKind.BindsEvent, Certainty.Conditional, ["ev:Secret/Path.cs:1:1"])],
            Inventory = [], Problems = [],
            Features = [Feature("customers.create", "Crear cliente", "create", "nuevo cliente"), Feature("customers.delete", secondTitle, "delete", "borrar cliente")],
        };
    }

    private static Task<(MapDocument Map, IReadOnlyList<InterpretationReport> Report)> Run(FakeModel model, MapDocument map, MapDocument? previous = null, int calls = 1, string id = "m") =>
        new FeatureInterpreter(new ModelCaller(model, null, NullLogger<ModelCaller>.Instance), id).RunAsync(map, previous, calls);

    [Fact]
    public async Task Texts_are_added_and_nothing_else_changes()
    {
        var model = new FakeModel(Good);
        var source = Map();
        var (map, report) = await Run(model, source);
        Assert.Equal(["ok", "limit"], report.Select(r => r.Outcome));
        var feature = map.Features[0];
        Assert.Equal("Da de alta un cliente con su nombre.", feature.Feature.Description);
        // Fuera: el título repetido, la palabra suelta y el alias que ya es de otra funcionalidad.
        Assert.Equal(["nuevo cliente", "dar de alta a un cliente nuevo", "incorporar cliente", "add a customer"], feature.Feature.Aliases);
        Assert.Equal(("served", 2), (feature.Interpretation!.Model, feature.Interpretation.Evidence.Count));
        Assert.Equal(source.Features[0].Feature.Steps, feature.Feature.Steps);
        Assert.Same(source.Features[1], map.Features[1]);
        Assert.DoesNotContain("Secret", model.Inputs[0]); // ni rutas ni fuentes
        Assert.Contains("Conditional", model.Inputs[0]);
        Assert.Equal(MapSerializer.Write(map), MapSerializer.Write(MapSerializer.Read(MapSerializer.Write(map))));
    }

    [Theory]
    [InlineData("N9", "Correcta.", "unknown_evidence")]
    [InlineData("target:list/create", "Correcta.", "unknown_evidence")]
    [InlineData("N1", "Entra en https://example.com", "invalid_description")]
    [InlineData("N1", "<b>Hola</b>", "invalid_description")]
    [InlineData("N1", " ", "invalid_description")]
    public async Task Unsupported_texts_leave_the_deterministic_feature(string evidence, string description, string rule)
    {
        var answer = $$"""{"description":{{JsonSerializer.Serialize(description)}},"aliasesEs":[],"aliasesEn":[],"evidence":["{{evidence}}"],"uncertainties":[]}""";
        var source = Map();
        var (map, report) = await Run(new FakeModel(answer), source);
        Assert.Equal(rule, report[0].Outcome);
        Assert.Same(source.Features[0], map.Features[0]);
        Assert.Equal("invalid_answer", (await Run(new FakeModel("""{"description":"x","status":"Verified"}"""), source)).Report[0].Outcome);
    }

    [Fact]
    public async Task Answers_are_reused_until_the_graph_or_the_model_change()
    {
        var answer = Good.Replace("\"N1\",\"N2\"", "\"N1\""); // el subgrafo de la segunda solo tiene un nodo
        var (first, _) = await Run(new FakeModel(answer), Map(), calls: 2);
        var model = new FakeModel(answer);
        Assert.Equal(["reused", "reused"], (await Run(model, Map(), first)).Report.Select(r => r.Outcome));
        Assert.Empty(model.Inputs);
        Assert.Equal("ok", (await Run(model, Map(), first, id: "other")).Report[0].Outcome);
        Assert.Equal("ok", (await Run(model, Map(secondTitle: "Archivar cliente"), first)).Report[0].Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(model, first));
    }

    [Fact]
    public void A_description_needs_provenance()
    {
        var map = Map();
        var forged = map with { Features = [map.Features[0] with { Feature = map.Features[0].Feature with { Description = "Escrita a mano." } }, map.Features[1]] };
        Assert.Contains(MapValidator.Validate(forged), p => p.Contains("without provenance", StringComparison.Ordinal));
    }
}
