using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Agent.Model;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integration.Tests;

/// <summary>El modelo solo puede elegir del catálogo; todo lo demás lo resuelve el intérprete de reserva.</summary>
public sealed class ModelTests
{
    private sealed class FakeModel(Func<JsonElement, string> answer) : IChatClient
    {
        public List<JsonElement> Inputs { get; } = [];
        public ChatFinishReason Finish { get; init; } = ChatFinishReason.Stop;
        public Exception? Failure { get; init; }
        public bool Hangs { get; init; }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Inputs.Add(JsonDocument.Parse(messages.Last().Text).RootElement);
            if (Failure is not null) throw Failure;
            if (Hangs) await new TaskCompletionSource().Task; // no atiende la cancelación
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(Inputs[^1]))) { FinishReason = Finish, Usage = new() { InputTokenCount = 100, OutputTokenCount = 10 } };
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly InMemoryKnowledge Knowledge = new("fictional", FakeApp.Version, [FakeApp.Create, FakeApp.Delete]);

    private static ModelInterpreter Interpreter(FakeModel model) => new(new ModelCaller(model, null, NullLogger<ModelCaller>.Instance), Knowledge, new LexicalInterpreter(Knowledge));

    private static IntentRequest Ask(string text, ProductFeature? current = null, params string[] capabilities) =>
        new() { Query = new ProductKnowledgeQuery("fictional", FakeApp.Version, text, capabilities.ToHashSet()), Current = current };

    private static string Pick(JsonElement input, string title) => input.GetProperty("features").EnumerateArray().Single(f => f.GetProperty("title").GetString() == title).GetProperty("key").GetString()!;
    private static string Feature(string key) => $$"""{"kind":"feature","features":["{{key}}"],"facts":[]}""";

    [Fact]
    public async Task The_model_understands_what_words_do_not_match()
    {
        var model = new FakeModel(i => Feature(Pick(i, "Crear un cliente")));
        var intent = await Interpreter(model).InterpretAsync(Ask("I need to onboard a new account"), default);
        Assert.Equal(("customers.create", IntentKind.Feature), (Assert.Single(intent.Features).Id, intent.Kind));
    }

    [Fact]
    public async Task The_model_never_sees_identifiers_or_which_features_are_restricted()
    {
        var model = new FakeModel(i => Feature(Pick(i, "Eliminar un cliente")));
        Assert.Equal(IntentKind.Restricted, (await Interpreter(model).InterpretAsync(Ask("quitar a Acme"), default)).Kind);
        Assert.Equal(IntentKind.Feature, (await Interpreter(model).InterpretAsync(Ask("quitar a Acme", null, "customers.delete"), default)).Kind);
        var sent = model.Inputs.Select(i => i.GetRawText()).ToList();
        Assert.Equal(sent[0], sent[1]);
        Assert.DoesNotContain("customers.", sent[0]);
    }

    [Theory]
    [InlineData("""{"kind":"feature","features":["F9"],"facts":[]}""")]
    [InlineData("""{"kind":"feature","features":["customers.create"],"facts":[]}""")]
    [InlineData("""{"kind":"feature","features":["F1","F2"],"facts":[]}""")]
    [InlineData("""{"kind":"feature","features":[],"facts":[]}""")]
    [InlineData("""{"kind":"facts","features":[],"facts":["D1"]}""")] // no hay procedimiento en curso
    [InlineData("""{"kind":"none","features":["F1"],"facts":[]}""")]
    [InlineData("""{"kind":"grant","features":["F1"],"facts":[]}""")]
    [InlineData("""{"kind":"feature","features":["F1"],"facts":[],"say":"Pulsa aquí"}""")]
    [InlineData("""{"kind":"feature","features":["F1"]}""")]
    [InlineData("null")]
    [InlineData("Claro, pulsa Guardar.")]
    public async Task An_unsupported_answer_is_discarded_whole(string answer)
    {
        var intent = await Interpreter(new FakeModel(_ => answer)).InterpretAsync(Ask("crear cliente"), default);
        Assert.Equal("customers.create", Assert.Single(intent.Features).Id); // decide el léxico
    }

    [Fact]
    public async Task Provider_failures_and_truncated_answers_fall_back()
    {
        foreach (var model in new[] { new FakeModel(_ => "") { Failure = new HttpRequestException() }, new FakeModel(i => Feature(Pick(i, "Eliminar un cliente"))) { Finish = ChatFinishReason.Length }, new FakeModel(i => Feature(Pick(i, "Eliminar un cliente"))) { Finish = ChatFinishReason.ContentFilter } })
            Assert.Equal("customers.create", Assert.Single((await Interpreter(model).InterpretAsync(Ask("crear cliente"), default)).Features).Id);
    }

    [Fact]
    public async Task The_deadline_holds_even_if_the_client_ignores_cancellation()
    {
        var caller = new ModelCaller(new FakeModel(_ => "") { Hangs = true }, null, NullLogger<ModelCaller>.Instance);
        var call = new ModelCall("test", "x", JsonDocument.Parse("{}").RootElement, "{}") { Timeout = TimeSpan.FromMilliseconds(50) };
        Assert.Equal("timeout", (await caller.AskAsync(call, TestJson.Default.JsonElementArray, default)).Outcome);
        using var closed = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller.AskAsync(call with { Timeout = TimeSpan.FromMinutes(1) }, TestJson.Default.JsonElementArray, closed.Token));
        Assert.Equal("input_limit", (await caller.AskAsync(call with { Input = new string('x', 60_000) }, TestJson.Default.JsonElementArray, default)).Outcome);
    }

    [Fact]
    public async Task Ambiguity_never_names_a_restricted_feature()
    {
        var both = """{"kind":"ambiguous","features":["F1","F2"],"facts":[]}""";
        Assert.Equal("customers.create", Assert.Single((await Interpreter(new FakeModel(_ => both)).InterpretAsync(Ask("clientes"), default)).Features).Id);
        Assert.Equal(IntentKind.Ambiguous, (await Interpreter(new FakeModel(_ => both)).InterpretAsync(Ask("clientes", null, "customers.delete"), default)).Kind);
    }

    [Fact]
    public async Task Facts_come_from_the_catalog_not_from_the_model()
    {
        var model = new FakeModel(_ => """{"kind":"facts","features":[],"facts":["D2"]}""");
        var intent = await Interpreter(model).InterpretAsync(Ask("do I need an e-mail?", FakeApp.Create), default);
        Assert.Equal("mail.required", Assert.Single(intent.Facts).Id);
    }

    [Fact]
    public async Task Another_build_is_not_sent_to_the_model()
    {
        var model = new FakeModel(_ => "");
        var intent = await Interpreter(model).InterpretAsync(new() { Query = new("fictional", "build-0", "crear cliente", new HashSet<string>()) }, default);
        Assert.Equal((IntentKind.Unknown, 0), (intent.Kind, model.Inputs.Count));
    }

    [Fact]
    public void A_whole_session_calls_the_model_once_per_question_and_stops_at_the_limit() => UiThread.Run(async () =>
    {
        var model = new FakeModel(i => i.TryGetProperty("current", out _) ? """{"kind":"facts","features":[],"facts":["D1"]}""" : Feature(Pick(i, "Crear un cliente")));
        var app = new FakeApp();
        var (clientEnd, hostEnd) = InProcessChannel.CreatePair();
        var hosting = Task.Run(() => FakeApp.CreateHost(new HostLimits { MaxQuestions = 2 }, interpreter: Interpreter(model)).RunAsync(hostEnd, FakeApp.User()));
        await using var assistance = app.CreateClient();
        await assistance.StartAsync(app.Record(clientEnd));
        await assistance.AskAsync("onboard someone");
        await app.Until(() => app.Said.Contains("Abre Clientes."));
        await assistance.AskAsync("is the name needed?");
        await app.Until(() => app.Said.Contains("El nombre es obligatorio."));
        await app.Until(() => app.Said.Count(s => s == "Abre Clientes.") == 2); // retoma el paso
        app.Click(FakeApp.Nav);
        await app.Until(() => app.Said.Contains("Pulsa Nuevo cliente."));
        Assert.Equal(2, model.Inputs.Count);
        await assistance.AskAsync("crear cliente");
        await app.Until(() => app.Said.Any(s => s.StartsWith("No tengo evidencia", StringComparison.Ordinal)));
        Assert.Equal(2, model.Inputs.Count);
        await assistance.DisposeAsync();
        await hosting;
    });

    [Fact]
    public async Task The_real_adapter_sends_a_strict_schema_and_asks_not_to_store()
    {
        JsonElement body = default;
        string? authorization = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = builder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            authorization = http.Request.Headers.Authorization;
            body = (await JsonDocument.ParseAsync(http.Request.Body)).RootElement;
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync("""
                {"id":"x","object":"chat.completion","created":1,"model":"served-model","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"{\"kind\":\"feature\",\"features\":[\"F1\"],\"facts\":[]}"}}],
                 "usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}
                """);
        });
        await provider.StartAsync();
        var settings = new Dictionary<string, string?> { [OpenAIModel.ApiKeySetting] = "test-only", [OpenAIModel.ModelSetting] = "test-model", [OpenAIModel.EffortSetting] = "low", [OpenAIModel.EndpointSetting] = provider.Urls.First() + "/v1" };
        var interpreter = new ModelInterpreter(OpenAIModel.TryCreate(settings.GetValueOrDefault, NullLoggerFactory.Instance)!, Knowledge, new LexicalInterpreter(Knowledge));
        ModelAnswerInfo? info = null;
        interpreter.Answered += i => info = i;
        Assert.Equal("customers.create", Assert.Single((await interpreter.InterpretAsync(Ask("crear cliente"), default)).Features).Id);

        Assert.Equal("Bearer test-only", authorization);
        Assert.Equal("test-model", body.GetProperty("model").GetString());
        Assert.Equal("low", body.GetProperty("reasoning_effort").GetString());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.True(body.GetProperty("response_format").GetProperty("json_schema").GetProperty("strict").GetBoolean());
        Assert.Equal(("ok", "served-model", 12L, 3L), (info!.Outcome, info.Model, info.InputTokens, info.OutputTokens));
        Assert.Null(OpenAIModel.TryCreate(_ => null, NullLoggerFactory.Instance));
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement[]))]
internal sealed partial class TestJson : System.Text.Json.Serialization.JsonSerializerContext;
