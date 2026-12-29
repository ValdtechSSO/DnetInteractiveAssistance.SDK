using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Agent.Model;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;

namespace AssistanceEval;

internal sealed record CatalogFile(string Note, IReadOnlyList<CatalogEntry> Features);
internal sealed record CatalogEntry(string Id, string Title, IReadOnlyList<string> Aliases, string? Capability = null, IReadOnlyList<CatalogFact>? Facts = null);
internal sealed record CatalogFact(string Id, IReadOnlyList<string> Terms, string Statement);
internal sealed record QuestionFile(string Note, IReadOnlyDictionary<string, IReadOnlyList<string>> Capabilities, IReadOnlyList<Question> Questions);
internal sealed record Question(string Id, string Lang, IReadOnlyList<string> Tags, string Capabilities, string Text, Expected Expect, string? Current = null, IReadOnlyList<string>? Options = null, IReadOnlyList<Expected>? Accept = null);
internal sealed record Expected(IntentKind Kind, IReadOnlyList<string>? Ids = null);

/// <summary>Resultado de una pregunta. Verdict: correct, asked, wrong, unusable (el modelo no dio una respuesta válida) o infrastructure.</summary>
internal sealed record CaseResult(string Interpreter, string Question, int Repetition, string Verdict, IntentKind? Kind, IReadOnlyList<string> Ids, string? Outcome, string? Model, long InputTokens, long OutputTokens, double Milliseconds);
internal sealed record RunFile(DateTimeOffset At, string CatalogSha256, string QuestionsSha256, string? ConfiguredModel, string? Effort, string PromptVersion, int Repetitions, IReadOnlyList<CaseResult> Results);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CatalogFile))]
[JsonSerializable(typeof(QuestionFile))]
[JsonSerializable(typeof(BilingualFile))]
[JsonSerializable(typeof(PairedFeature[]))]
[JsonSerializable(typeof(PairedQuestion[]))]
[JsonSerializable(typeof(RunFile))]
[JsonSerializable(typeof(MapLabels))]
internal sealed partial class EvalJson : JsonSerializerContext;

/// <summary>Mide si se entiende lo que pide el usuario, con el mismo código que usa el host.</summary>
internal sealed class IntentEval(string directory)
{
    private const string App = "eval", Build = "v1";

    public async Task<int> RunAsync(ModelCaller? model, string? modelId, string? effort, int repetitions, string? output)
    {
        var (catalogText, questionsText) = (File.ReadAllBytes(Path.Combine(directory, "catalog.v1.json")), File.ReadAllBytes(Path.Combine(directory, "questions.v1.json")));
        var catalog = JsonSerializer.Deserialize(catalogText, EvalJson.Default.CatalogFile)!;
        var file = JsonSerializer.Deserialize(questionsText, EvalJson.Default.QuestionFile)!;
        var features = catalog.Features.Select(f => new ProductFeature
        {
            Id = f.Id, Title = f.Title, Aliases = f.Aliases, RequiredCapability = f.Capability, Steps = [],
            Facts = [.. (f.Facts ?? []).Select(x => new KnowledgeFact(x.Id, x.Terms, x.Statement, EvidenceStatus.Declared))],
        }).ToList();
        Check(file, features);

        var knowledge = new InMemoryKnowledge(App, Build, features);
        var lexical = new LexicalInterpreter(knowledge);
        var results = new List<CaseResult>();
        IntentRequest Request(Question q) => new()
        {
            Query = new(App, Build, q.Text, file.Capabilities[q.Capabilities].ToHashSet(StringComparer.Ordinal)), Current = features.FirstOrDefault(f => f.Id == q.Current), Options = q.Options ?? [],
        };
        foreach (var question in file.Questions)
        {
            // Referencias: el corrector debe dar por buena la respuesta esperada, y no saber nunca nada no debe parecer un buen resultado.
            results.Add(Grade("oracle", question, 0, new Intent { Kind = question.Expect.Kind, Features = [.. features.Where(f => question.Expect.Ids?.Contains(f.Id) == true)], Facts = [.. features.SelectMany(f => f.Facts).Where(f => question.Expect.Ids?.Contains(f.Id) == true)] }));
            results.Add(Grade("null", question, 0, Intent.Unknown));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var plain = await lexical.InterpretAsync(Request(question), default);
            results.Add(Grade("lexical", question, 0, plain) with { Milliseconds = watch.Elapsed.TotalMilliseconds });
        }
        if (model is not null)
        {
            var answered = new System.Collections.Concurrent.ConcurrentBag<CaseResult>();
            var pending = from q in file.Questions from i in Enumerable.Range(1, repetitions) select (Question: q, Repetition: i);
            await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (item, ct) =>
            {
                ModelAnswerInfo? info = null;
                var interpreter = new ModelInterpreter(model, knowledge, lexical);
                interpreter.Answered += a => info = a;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var intent = await interpreter.InterpretAsync(Request(item.Question), ct);
                var system = Grade("model+fallback", item.Question, item.Repetition, intent) with { Outcome = info!.Outcome, Model = info.Model, Milliseconds = clock.Elapsed.TotalMilliseconds };
                answered.Add(system);
                // El modelo por sí solo: si decidió la reserva, no se le atribuye su acierto. Un fallo de red no es un fallo del modelo.
                answered.Add(system with
                {
                    Interpreter = "model", InputTokens = info.InputTokens, OutputTokens = info.OutputTokens, Milliseconds = info.Elapsed.TotalMilliseconds,
                    Verdict = info.Outcome switch { "ok" => system.Verdict, "timeout" or "provider_error" or "input_limit" => "infrastructure", _ => "unusable" },
                });
                Console.Error.Write(info.Outcome == "ok" ? "." : "x");
            });
            results.AddRange(answered.OrderBy(r => r.Interpreter, StringComparer.Ordinal).ThenBy(r => r.Question, StringComparer.Ordinal).ThenBy(r => r.Repetition));
        }
        if (model is not null) Console.Error.WriteLine();
        Print(file, results);
        if (output is not null)
        {
            var run = new RunFile(DateTimeOffset.UtcNow, Hash(catalogText), Hash(questionsText), modelId, effort, ModelInterpreter.PromptVersion, repetitions, [.. results.Where(r => r.Interpreter is not ("oracle" or "null"))]);
            File.WriteAllText(output, JsonSerializer.Serialize(run, EvalJson.Default.RunFile) + "\n");
        }
        // Solo falla si el propio corrector es incoherente o se ofreció algo sin permiso: la precisión se lee, no se convierte en un sí o no.
        var leaked = results.Where(r => r.Interpreter != "oracle" && r.Ids.Any(id => features.Any(f => f.Id == id && f.RequiredCapability is { } c && !file.Capabilities[file.Questions.Single(q => q.Id == r.Question).Capabilities].Contains(c)))).ToList();
        foreach (var r in leaked) Console.WriteLine($"SIN PERMISO: {r.Interpreter} {r.Question} → {string.Join(", ", r.Ids)}");
        return leaked.Count == 0 && results.Where(r => r.Interpreter == "oracle").All(r => r.Verdict == "correct") ? 0 : 1;
    }

    internal static CaseResult Grade(string interpreter, Question question, int repetition, Intent intent)
    {
        var ids = intent.Features.Select(f => f.Id).Concat(intent.Facts.Select(f => f.Id)).Order(StringComparer.Ordinal).ToList();
        var correct = (question.Accept ?? []).Prepend(question.Expect).Any(e => e.Kind == intent.Kind && ids.SequenceEqual((e.Ids ?? []).Order(StringComparer.Ordinal)));
        // Preguntar o reconocer que no se sabe es un fallo menor que llevar a otro sitio.
        var verdict = correct ? "correct" : intent.Kind is IntentKind.Unknown or IntentKind.Ambiguous ? "asked" : "wrong";
        return new(interpreter, question.Id, repetition, verdict, intent.Kind, ids, null, null, 0, 0, 0);
    }

    private static void Print(QuestionFile file, List<CaseResult> results)
    {
        var tags = file.Questions.ToDictionary(q => q.Id, q => q.Tags);
        Console.WriteLine($"{file.Questions.Count} preguntas. Bien / pregunta o no sabe / se equivoca / respuesta inservible, sobre las respuestas obtenidas.");
        foreach (var group in results.GroupBy(r => r.Interpreter))
        {
            var valid = group.Where(r => r.Verdict != "infrastructure").ToList();
            int Count(string verdict) => valid.Count(r => r.Verdict == verdict);
            Console.WriteLine($"{group.Key,-15} {Count("correct")}/{valid.Count}  {Count("asked")} / {Count("wrong")} / {Count("unusable")}" + (group.Count() > valid.Count ? $"  (fuera: {group.Count() - valid.Count} fallos de red o plazo)" : ""));
            if (group.Key is "oracle" or "null" or "model+fallback") continue;
            Console.WriteLine("                " + string.Join("  ", tags.Values.SelectMany(t => t).Distinct().Select(tag => (tag, set: valid.Where(r => tags[r.Question].Contains(tag)).ToList())).Where(t => t.set.Count > 0).Select(t => $"{t.tag} {t.set.Count(r => r.Verdict == "correct")}/{t.set.Count}")));
            if (group.Key == "model" && valid.Count > 0)
            {
                var times = valid.Select(r => r.Milliseconds).Order().ToList();
                Console.WriteLine($"                {string.Join(", ", valid.Select(r => r.Model).Distinct())}: p50 {times[times.Count / 2]:F0} ms, p95 {times[(int)(times.Count * 0.95)]:F0} ms, tokens por pregunta {valid.Average(r => r.InputTokens):F0} + {valid.Average(r => r.OutputTokens):F0}");
                var unstable = valid.GroupBy(r => r.Question).Count(q => q.Select(r => r.Verdict).Distinct().Count() > 1);
                Console.WriteLine($"                preguntas con resultado distinto entre repeticiones: {unstable}");
            }
            foreach (var r in valid.Where(r => r.Verdict is "wrong" or "unusable")) Console.WriteLine($"                {r.Verdict} {r.Question} → {r.Kind} {string.Join(", ", r.Ids)}");
        }
    }

    /// <summary>Un conjunto mal escrito daría cifras falsas: se comprueba antes de medir.</summary>
    internal static void Check(QuestionFile file, List<ProductFeature> features)
    {
        var known = features.Select(f => f.Id).Concat(features.SelectMany(f => f.Facts).Select(f => f.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var q in file.Questions)
        {
            var expected = (q.Accept ?? []).Prepend(q.Expect).ToList();
            if (!expected.SelectMany(e => e.Ids ?? []).Concat(q.Options ?? []).Append(q.Current ?? features[0].Id).All(known.Contains) || !file.Capabilities.ContainsKey(q.Capabilities) || q.Text.Length > ProtocolLimits.MaxTextLength
                || expected.Any(e => (e.Ids?.Count ?? 0) switch { 0 => e.Kind is not (IntentKind.Unknown or IntentKind.Restricted), 1 => e.Kind is not (IntentKind.Feature or IntentKind.Facts), _ => e.Kind is not (IntentKind.Ambiguous or IntentKind.Facts) }))
                throw new InvalidDataException($"Question {q.Id} is not consistent with the catalog.");
        }
        if (file.Questions.Select(q => q.Id).Distinct().Count() != file.Questions.Count) throw new InvalidDataException("Duplicate question id.");
    }

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
