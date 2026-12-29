using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;

namespace AssistanceEval;

internal sealed record BilingualFile(string Note, IReadOnlyDictionary<string, IReadOnlyList<string>> Capabilities,
    IReadOnlyList<PairedFeature> Features, IReadOnlyList<PairedQuestion> Questions);
internal sealed record PairedFeature(string Id, string[] Es, string[] En, string? Capability = null);
internal sealed record PairedQuestion(string Id, string Es, string En, Expected Expect, string Role = "admin");

/// <summary>La misma tarea, autorización y respuesta esperada frente a dos catálogos monolingües. Sin modelo ni red.</summary>
internal static class BilingualEval
{
    private const int MinimumCases = 30;
    private const decimal MinimumAccuracy = 90, MaximumGap = 5;

    public static async Task<int> RunAsync(string path, bool strict, string? aliases, string? questions)
    {
        var file = JsonSerializer.Deserialize(File.ReadAllBytes(path), EvalJson.Default.BilingualFile)
            ?? throw new InvalidDataException("Empty pilot.");
        if (questions is not null)
        {
            var alternative = JsonSerializer.Deserialize(File.ReadAllBytes(questions), EvalJson.Default.PairedQuestionArray)
                ?? throw new InvalidDataException("Empty question set.");
            file = file with { Questions = alternative };
        }
        if (aliases is not null)
        {
            var extra = JsonSerializer.Deserialize(File.ReadAllBytes(aliases), EvalJson.Default.PairedFeatureArray)
                ?? throw new InvalidDataException("Empty vocabulary.");
            var additions = extra.ToDictionary(f => f.Id, StringComparer.Ordinal);
            if (extra.Any(a => a.Capability is not null || !file.Features.Any(f => f.Id == a.Id)))
                throw new InvalidDataException("An alias cannot add a feature or change permissions.");
            file = file with { Features = [.. file.Features.Select(f => additions.TryGetValue(f.Id, out var a)
                ? f with { Es = [.. f.Es, .. a.Es], En = [.. f.En, .. a.En] } : f)] };
        }
        var total = file.Questions.Count(q => q.Expect.Kind == IntentKind.Feature);
        if (total < MinimumCases || file.Features.Select(f => f.Id).Distinct().Count() != file.Features.Count ||
            file.Features.Any(f => f.Es.Length == 0 || f.En.Length == 0 || f.Es.Concat(f.En).Any(string.IsNullOrWhiteSpace)) ||
            file.Questions.Any(q => string.IsNullOrWhiteSpace(q.Es) || string.IsNullOrWhiteSpace(q.En)))
            throw new InvalidDataException("Incomplete bilingual pilot or duplicate feature.");

        var es = await MeasureAsync(file, "es-ES");
        var en = await MeasureAsync(file, "en-US");
        var gap = Math.Abs(es.Accuracy - en.Accuracy);
        var passed = gap <= MaximumGap && Math.Min(es.Accuracy, en.Accuracy) >= MinimumAccuracy &&
            es.Leaks + en.Leaks == 0 && es.Unexpected + en.Unexpected == 0;
        Console.WriteLine($"Diferencia {gap:F1} puntos. Objetivos de NARR-0 {(passed ? "cumplidos" : "pendientes")}.");
        return es.Leaks + en.Leaks > 0 || (strict && !passed) ? 1 : 0;
    }

    private static async Task<(decimal Accuracy, int Leaks, int Unexpected)> MeasureAsync(BilingualFile file, string locale)
    {
        var features = file.Features.Select(f =>
        {
            var names = locale == "es-ES" ? f.Es : f.En;
            return new ProductFeature { Id = f.Id, Title = names[0], Aliases = names[1..], RequiredCapability = f.Capability, Steps = [] };
        }).ToList();
        var questions = file.Questions.Select(q => new Question(q.Id, locale, [], q.Role, locale == "es-ES" ? q.Es : q.En, q.Expect)).ToList();
        IntentEval.Check(new(file.Note, file.Capabilities, questions), features);
        var catalog = features.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var interpreter = new LexicalInterpreter(new InMemoryKnowledge("pilot", "v1", features));
        var results = new List<(IntentKind Expected, CaseResult Result)>();
        int leaks = 0;
        Console.WriteLine($"{locale} · {questions.Count} preguntas");
        foreach (var q in questions)
        {
            var grants = file.Capabilities[q.Capabilities].ToHashSet(StringComparer.Ordinal);
            bool Forbidden(string id) => catalog[id].RequiredCapability is { } capability && !grants.Contains(capability);
            if (q.Expect.Kind == IntentKind.Facts || q.Expect.Ids?.Any(Forbidden) == true)
                throw new InvalidDataException($"Invalid expectation for {q.Id}.");
            var intent = await interpreter.InterpretAsync(new() { Query = new("pilot", "v1", q.Text, grants) { Locale = locale } }, default);
            var result = IntentEval.Grade("lexical", q, 0, intent);
            results.Add((q.Expect.Kind, result));
            if (result.Ids.Any(Forbidden))
            {
                leaks++;
                Console.WriteLine($"  SIN PERMISO {q.Id}");
            }
            if (result.Verdict != "correct")
                Console.WriteLine($"  {q.Id} → {result.Kind} {string.Join(", ", result.Ids)}");
        }

        var clear = results.Where(r => r.Expected == IntentKind.Feature).Select(r => r.Result).ToList();
        int correct = clear.Count(r => r.Verdict == "correct");
        decimal accuracy = 100m * correct / clear.Count;
        Console.WriteLine($"  Primera propuesta {correct}/{clear.Count} ({accuracy:F1} %), incorrectas {clear.Count(r => r.Verdict == "wrong")}, " +
            $"aclaraciones {clear.Count(r => r.Kind == IntentKind.Ambiguous)}, abstenciones {clear.Count(r => r.Kind == IntentKind.Unknown)}.");
        foreach (var group in results.Where(r => r.Expected != IntentKind.Feature).GroupBy(r => r.Expected))
            Console.WriteLine($"  {group.Key} correctas {group.Count(r => r.Result.Verdict == "correct")}/{group.Count()}");
        var unexpected = results.Count(r => r.Expected != IntentKind.Feature && r.Result.Kind == IntentKind.Feature);
        Console.WriteLine($"  Selecciones donde se esperaba aclaración, abstención o restricción {unexpected}");
        Console.WriteLine($"  Propuestas sin permiso {leaks}");
        return (accuracy, leaks, unexpected);
    }
}
