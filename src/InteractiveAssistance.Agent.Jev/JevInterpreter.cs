using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace InteractiveAssistance.Agent.Jev;

internal sealed record JevState(string Question, string? TaskInProgress);
internal sealed record JevQuestion(string Instructions, IReadOnlyDictionary<string, string> Criteria) { public string Type { get; } = "choice"; }
internal sealed record JevRequest(string Model, JevState State, IReadOnlyDictionary<string, JevQuestion> Questions);
internal sealed record JevAnswer(IReadOnlyDictionary<string, double> Probabilities);
internal sealed record JevUsage([property: JsonPropertyName("input_tokens")] int InputTokens);
internal sealed record JevResponse(IReadOnlyDictionary<string, JevAnswer> Answers, JevUsage? Usage);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JevRequest))]
[JsonSerializable(typeof(JevResponse))]
internal sealed partial class JevJson : JsonSerializerContext;

/// <summary>
/// Interpreta con Jev, un clasificador que reparte una probabilidad entre opciones cerradas y no escribe texto. En una llamada se le pregunta de qué
/// parte de la aplicación se habla y qué tarea es en cada parte; si duda, en una segunda compara entre sí las candidatas. Nunca ve identificadores ni qué
/// tareas están restringidas. Una frase de la guía no necesita llamada, y si Jev no responde bien a tiempo decide el intérprete de reserva.
/// </summary>
public sealed partial class JevInterpreter : IIntentInterpreter
{
    /// <summary>Clave del proveedor. En producción, desde un almacén de secretos.</summary>
    public const string ApiKeySetting = "Jev:ApiKey";
    /// <summary>Modelo. Los umbrales están medidos con el de por defecto: otra versión puntúa distinto.</summary>
    public const string ModelSetting = "Jev:Model";
    /// <summary>Dirección del servicio.</summary>
    public const string EndpointSetting = "Jev:Endpoint";
    /// <summary>Modelo por defecto. Es una versión fija para que las puntuaciones no cambien solas.</summary>
    public const string DefaultModel = "jev-1.16.0";

    /// <summary>Desde esta probabilidad se responde sin preguntar. Recalibrar el umbral con el catálogo de cada aplicación.</summary>
    private const double Sure = 0.80;
    /// <summary>Con menos, una tercera alternativa solo estorba.</summary>
    private const double WorthOffering = 0.05;
    private const int MaxOptions = 3;
    /// <summary>Candidatas de cada tipo que pasan a la segunda pregunta.</summary>
    private const int Finalists = 6;
    private const string None = "none";
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);

    private const string PartQuestion = "Which part of the application help covers the user question?";
    private const string TaskQuestion = "Which task of the application help answers the user question? Judge by the action and the object, not by shared words.";
    private const string ReplyQuestion = "The help has just asked the user which of these tasks they mean. Which one does the user choose?";
    private const string FactQuestion = "The user is in the middle of a task. Which of these known facts about it directly answers the user question?";
    private const string SomethingElse = "None of these: the question asks for something else.";

    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly string key;
    private readonly string model;
    private readonly IProductKnowledgeProvider knowledge;
    private readonly IIntentInterpreter fallback;
    private readonly ILogger<JevInterpreter> log;

    private JevInterpreter(HttpClient http, Uri endpoint, string key, string model, IProductKnowledgeProvider knowledge, IIntentInterpreter fallback, ILogger<JevInterpreter> log) =>
        (this.http, this.endpoint, this.key, this.model, this.knowledge, this.fallback, this.log) = (http, endpoint, key, model, knowledge, fallback, log);

    /// <summary>Crea el intérprete, o devuelve <see langword="null"/> si no hay clave: entonces se usa el de reserva.</summary>
    /// <param name="setting">Lee un valor de configuración.</param>
    /// <param name="http">Cliente HTTP, que se conserva mientras viva el intérprete.</param>
    /// <param name="knowledge">Catálogo.</param>
    /// <param name="fallback">Intérprete sin red.</param>
    /// <param name="log">Registro, sin preguntas ni respuestas.</param>
    public static JevInterpreter? TryCreate(Func<string, string?> setting, HttpClient http, IProductKnowledgeProvider knowledge, IIntentInterpreter fallback, ILogger<JevInterpreter> log) =>
        setting(ApiKeySetting) is not { Length: > 0 } key ? null
            : new(http, new Uri(setting(EndpointSetting) is { Length: > 0 } e ? e : "https://api.typesafe.ai/v1/systemone"), key, setting(ModelSetting) is { Length: > 0 } m ? m : DefaultModel, knowledge, fallback, log);

    /// <inheritdoc />
    public async ValueTask<Intent> InterpretAsync(IntentRequest request, CancellationToken cancellationToken)
    {
        // Lo que se resuelve con certeza por las palabras: un mensaje de la aplicación o una frase de la guía tal cual.
        var byWords = await fallback.InterpretAsync(request, cancellationToken);
        if (byWords.Kind == IntentKind.Facts || byWords is { Kind: IntentKind.Feature, Features: [var named] } && named.Aliases.Append(named.Title).Any(p => request.Query.Search.Same(request.Query.Text, p))) return byWords;

        // Se envía lo mismo tenga o no permiso el usuario; el permiso se aplica a la respuesta.
        var listing = await knowledge.ListAsync(request.Query, cancellationToken);
        var restricted = listing.Restricted.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var features = listing.Allowed.Concat(listing.Restricted).OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
        if (features.Count == 0) return byWords;
        var parts = features.Select((f, i) => (Key: $"F{i}", Feature: f)).GroupBy(f => f.Feature.Area).OrderBy(g => g.Key, StringComparer.Ordinal).Select((g, i) => (Key: $"C{i}", Area: g.Key ?? "Other", Tasks: g.ToList())).ToList();
        var offered = request.Options.Select(id => features.Find(f => f.Id == id)).OfType<ProductFeature>().ToList();
        var facts = request.Current?.Facts ?? [];

        var questions = new Dictionary<string, JevQuestion>(StringComparer.Ordinal);
        void Ask(string id, string text, IEnumerable<(string Key, string Text)> options) => questions[id] = new(text, options.Append((None, SomethingElse)).ToDictionary(o => o.Item1, o => o.Item2, StringComparer.Ordinal));
        if (parts.Count > 1) Ask("part", PartQuestion, parts.Select(p => (p.Key, $"{p.Area}: {string.Join("; ", p.Tasks.Select(t => t.Feature.Title))}")));
        foreach (var part in parts) Ask(part.Key, TaskQuestion, part.Tasks.Select(t => (t.Key, Describe(t.Feature))));
        if (offered.Count > 0) Ask("reply", ReplyQuestion, offered.Select((f, i) => ($"O{i}", $"Option {i + 1}: {f.Title}")));
        if (facts.Count > 0) Ask("fact", FactQuestion, facts.Select((f, i) => ($"D{i}", f.Statement)));

        if (await SendAsync(new(model, new(request.Query.Text, request.Current?.Title), questions), cancellationToken) is not { } answers) return byWords;

        // La respuesta a lo que se acaba de preguntar y los datos de la tarea en curso van antes que un objetivo nuevo.
        if (offered.Count > 0 && Certain(answers["reply"]) is { } reply) return Allowed([offered[int.Parse(reply.AsSpan(1))]]);
        if (facts.Count > 0 && Certain(answers["fact"]) is { } fact) return new Intent { Kind = IntentKind.Facts, Facts = [facts[int.Parse(fact.AsSpan(1))]] };

        double Weight(string part) => parts.Count > 1 ? answers["part"].Probabilities[part] : 1;
        var nothing = (parts.Count > 1 ? Weight(None) : 0) + parts.Sum(p => Weight(p.Key) * answers[p.Key].Probabilities[None]);
        var scored = parts.SelectMany(p => p.Tasks.Select(t => (t.Feature, Within: answers[p.Key].Probabilities[t.Key], Probability: Weight(p.Key) * answers[p.Key].Probabilities[t.Key]))).OrderByDescending(t => t.Probability).ToList();
        if (scored[0].Probability >= Sure) return Allowed([scored[0].Feature]);

        // En la duda se comparan entre sí solo las candidatas: las más probables y las que destacan en su parte, aunque la parte pareciera otra.
        if (parts.Count > 1)
        {
            var finalists = scored.Take(Finalists).Concat(scored.OrderByDescending(t => t.Within).Take(Finalists)).Select(t => t.Feature).Distinct().ToList();
            questions.Clear();
            Ask("task", TaskQuestion, finalists.Select((f, i) => ($"F{i}", $"{f.Area}: {Describe(f)}")));
            if (await SendAsync(new(model, new(request.Query.Text, request.Current?.Title), questions), cancellationToken) is { } last)
            {
                nothing = last["task"].Probabilities[None];
                scored = [.. finalists.Select((f, i) => (f, 0d, last["task"].Probabilities[$"F{i}"])).OrderByDescending(t => t.Item3)];
            }
        }
        var ranked = scored.Take(MaxOptions).ToList();
        if (nothing >= ranked[0].Probability) return Intent.Unknown;
        return Allowed(ranked[0].Probability >= Sure ? [ranked[0].Feature] : [.. ranked.Where((t, i) => i < 2 || t.Probability >= WorthOffering).Select(t => t.Feature)]);

        Intent Allowed(IReadOnlyList<ProductFeature> chosen)
        {
            if (restricted.Contains(chosen[0].Id)) return Intent.Restricted;
            // Nombrar una restringida revelaría que existe.
            var open = chosen.Where(f => !restricted.Contains(f.Id)).ToList();
            return open.Count == 1 ? Intent.For(open[0]) : new Intent { Kind = IntentKind.Ambiguous, Features = open };
        }
    }

    private static string Describe(ProductFeature feature) =>
        $"{feature.Title}.{(feature.Description is { } d ? $" {d}" : "")}{(feature.Aliases.Count > 0 ? $" Also asked as: {string.Join("; ", feature.Aliases)}" : "")}";

    private static string? Certain(JevAnswer answer) => answer.Probabilities.MaxBy(p => p.Value) is { Value: >= Sure, Key: not None } best ? best.Key : null;

    /// <summary>Pregunta. Devuelve <see langword="null"/> si no hay una respuesta completa a tiempo; solo lanza si cancela quien llama.</summary>
    private async Task<IReadOnlyDictionary<string, JevAnswer>?> SendAsync(JevRequest request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        string failure;
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request, JevJson.Default.JevRequest)) };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(message, timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                var answer = JsonSerializer.Deserialize(await response.Content.ReadAsByteArrayAsync(timeout.Token), JevJson.Default.JevResponse);
                if (answer is not null && request.Questions.All(q => answer.Answers.TryGetValue(q.Key, out var a) && Complete(q.Value, a)))
                {
                    Understood(Stopwatch.GetElapsedTime(started).TotalMilliseconds, answer.Usage?.InputTokens ?? 0);
                    return answer.Answers;
                }
                failure = "invalid_answer";
            }
            else failure = $"http_{(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { failure = "timeout"; }
        catch (JsonException) { failure = "invalid_answer"; }
        catch (HttpRequestException) { failure = "provider_error"; }
        Failed(failure);
        return null;
    }

    /// <summary>Exactamente las opciones enviadas, cada una con su probabilidad.</summary>
    private static bool Complete(JevQuestion question, JevAnswer answer) =>
        answer.Probabilities.Count == question.Criteria.Count && answer.Probabilities.All(p => question.Criteria.ContainsKey(p.Key) && p.Value is >= 0 and <= 1);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Jev respondió en {Milliseconds:F0} ms con {InputTokens} tokens.")]
    private partial void Understood(double milliseconds, int inputTokens);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Jev no respondió ({Outcome}); la pregunta se entiende por las palabras.")]
    private partial void Failed(string outcome);
}
