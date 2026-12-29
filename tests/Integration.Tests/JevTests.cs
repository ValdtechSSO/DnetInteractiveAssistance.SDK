using System.Net;
using System.Text;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Agent.Jev;
using InteractiveAssistance.Host;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integration.Tests;

/// <summary>Jev reparte probabilidades entre las tareas del catálogo; con dudas se pregunta y sin respuesta deciden las palabras.</summary>
public sealed class JevTests
{
    /// <summary>Responde a cada pregunta con la opción cuyo texto contenga una de las claves y su probabilidad; el resto va a «ninguna».</summary>
    private sealed class FakeJev(params (string Text, double Probability)[] likes) : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public string? Body { get; init; }
        public bool Hangs { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer clave-de-prueba", request.Headers.Authorization!.ToString());
            Sent.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (Hangs) await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            var answers = JsonDocument.Parse(Sent[^1]).RootElement.GetProperty("questions").EnumerateObject().ToDictionary(q => q.Name, q =>
            {
                var given = q.Value.GetProperty("criteria").EnumerateObject().ToDictionary(c => c.Name, c => likes.Where(l => c.Name != "none" && c.Value.GetString()!.Contains(l.Text)).Sum(l => l.Probability));
                given["none"] = 1 - given.Values.Sum();
                return new { type = "choice", probabilities = given };
            });
            return new(Status) { Content = new StringContent(Body ?? JsonSerializer.Serialize(new { answers, usage = new { input_tokens = 10 } }), Encoding.UTF8, "application/json") };
        }
    }

    private static readonly InMemoryKnowledge Knowledge = new("fictional", FakeApp.Version, [FakeApp.Create, FakeApp.Delete]);

    private static JevInterpreter Interpreter(FakeJev jev, IProductKnowledgeProvider? knowledge = null) =>
        JevInterpreter.TryCreate(s => s == JevInterpreter.ApiKeySetting ? "clave-de-prueba" : null, new HttpClient(jev), knowledge ?? Knowledge, new LexicalInterpreter(knowledge ?? Knowledge), NullLogger<JevInterpreter>.Instance)!;

    private static IntentRequest Ask(string text, params string[] capabilities) => new() { Query = new ProductKnowledgeQuery("fictional", FakeApp.Version, text, capabilities.ToHashSet()) };

    [Fact]
    public void Without_a_key_there_is_no_interpreter() =>
        Assert.Null(JevInterpreter.TryCreate(_ => null, new HttpClient(), Knowledge, new LexicalInterpreter(Knowledge), NullLogger<JevInterpreter>.Instance));

    [Fact]
    public async Task It_understands_what_words_do_not_match()
    {
        var intent = await Interpreter(new(("Crear un cliente", 0.95))).InterpretAsync(Ask("I need to onboard a new account"), default);
        Assert.Equal(("customers.create", IntentKind.Feature), (Assert.Single(intent.Features).Id, intent.Kind));
    }

    [Fact]
    public async Task A_phrase_of_the_catalog_needs_no_call()
    {
        var jev = new FakeJev();
        Assert.Equal("customers.create", Assert.Single((await Interpreter(jev).InterpretAsync(Ask("¿Cómo CREAR un cliente?"), default)).Features).Id);
        Assert.Empty(jev.Sent);
    }

    [Fact]
    public async Task When_in_doubt_it_offers_the_most_likely_tasks()
    {
        var intent = await Interpreter(new(("Crear un cliente", 0.55), ("Eliminar un cliente", 0.30))).InterpretAsync(Ask("lo de Acme", "customers.delete"), default);
        Assert.Equal(IntentKind.Ambiguous, intent.Kind);
        Assert.Equal(["customers.create", "customers.delete"], intent.Features.Select(f => f.Id));
    }

    [Fact]
    public async Task If_nothing_fits_it_says_so() =>
        Assert.Equal(IntentKind.Unknown, (await Interpreter(new(("Crear un cliente", 0.3))).InterpretAsync(Ask("qué tiempo hace"), default)).Kind);

    [Fact]
    public async Task It_never_sees_identifiers_or_which_tasks_are_restricted()
    {
        var jev = new FakeJev(("Eliminar un cliente", 0.9));
        Assert.Equal(IntentKind.Restricted, (await Interpreter(jev).InterpretAsync(Ask("quitar a Acme"), default)).Kind);
        Assert.Equal(IntentKind.Feature, (await Interpreter(jev).InterpretAsync(Ask("quitar a Acme", "customers.delete"), default)).Kind);
        Assert.Equal(jev.Sent[0], jev.Sent[1]);
        Assert.DoesNotContain("customers.", jev.Sent[0]);
    }

    [Fact]
    public async Task A_doubt_never_names_a_restricted_task()
    {
        var intent = await Interpreter(new(("Crear un cliente", 0.55), ("Eliminar un cliente", 0.30))).InterpretAsync(Ask("lo de Acme"), default);
        Assert.Equal("customers.create", Assert.Single(intent.Features).Id);
    }

    [Fact]
    public async Task The_part_of_the_application_weighs_on_each_task()
    {
        // La misma tarea en dos partes: gana la de la parte que Jev ve más probable.
        var knowledge = new InMemoryKnowledge("fictional", FakeApp.Version, [FakeApp.Create with { Id = "a", Area = "Ventas" }, FakeApp.Create with { Id = "b", Area = "Compras" }]);
        var jev = new FakeJev(("Ventas:", 0.9), ("Compras:", 0.1), ("Crear un cliente.", 1));
        var intent = await Interpreter(jev, knowledge).InterpretAsync(Ask("onboard an account"), default);
        Assert.Equal(("a", IntentKind.Feature), (Assert.Single(intent.Features).Id, intent.Kind));
        Assert.Single(jev.Sent);
    }

    [Fact]
    public async Task In_doubt_between_parts_the_finalists_are_compared_with_each_other()
    {
        var knowledge = new InMemoryKnowledge("fictional", FakeApp.Version, [FakeApp.Create with { Area = "Ventas" }, FakeApp.Create with { Id = "b", Title = "Borrar un pedido", Area = "Compras" }]);
        var jev = new FakeJev(("Ventas:", 0.5), ("Crear un cliente.", 0.45));
        var intent = await Interpreter(jev, knowledge).InterpretAsync(Ask("onboard an account"), default);
        Assert.Equal((FakeApp.Create.Id, IntentKind.Feature), (Assert.Single(intent.Features).Id, intent.Kind));
        Assert.Equal(2, jev.Sent.Count);
        Assert.Contains("Compras: Borrar un pedido.", jev.Sent[1]);
        Assert.DoesNotContain("part", JsonDocument.Parse(jev.Sent[1]).RootElement.GetProperty("questions").EnumerateObject().Select(q => q.Name));
    }

    [Fact]
    public async Task The_reply_to_a_doubt_is_one_of_the_offered_tasks()
    {
        var request = Ask("la segunda", "customers.delete") with { Options = ["customers.create", "customers.delete"] };
        Assert.Equal("customers.delete", Assert.Single((await Interpreter(new(("Option 2:", 0.95))).InterpretAsync(request, default)).Features).Id);
    }

    [Fact]
    public async Task During_a_task_its_facts_come_first()
    {
        var fact = FakeApp.Create.Facts[0];
        var intent = await Interpreter(new((fact.Statement, 0.9))).InterpretAsync(Ask("onboard?") with { Current = FakeApp.Create }, default);
        Assert.Equal((IntentKind.Facts, fact.Statement), (intent.Kind, intent.Facts.FirstOrDefault()?.Statement));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, null)]
    [InlineData(HttpStatusCode.OK, "no es JSON")]
    [InlineData(HttpStatusCode.OK, """{"answers":{}}""")]
    [InlineData(HttpStatusCode.OK, """{"answers":{"C0":{"probabilities":{"F9":1}}}}""")]
    public async Task Without_a_complete_answer_words_decide(HttpStatusCode status, string? body)
    {
        var intent = await Interpreter(new() { Status = status, Body = body }).InterpretAsync(Ask("ayuda para crear un cliente nuevo"), default);
        Assert.Equal("customers.create", Assert.Single(intent.Features).Id);
    }

    [Fact]
    public async Task It_does_not_wait_for_ever()
    {
        var intent = await Interpreter(new() { Hangs = true }).InterpretAsync(Ask("ayuda para crear un cliente nuevo"), default).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("customers.create", Assert.Single(intent.Features).Id);
        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Interpreter(new() { Hangs = true }).InterpretAsync(Ask("ayuda para crear un cliente nuevo"), stop.Token));
    }
}
