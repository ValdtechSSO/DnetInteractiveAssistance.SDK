using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace InteractiveAssistance.Agent;

/// <summary>Reglas inmutables de un índice. La aplicación puede aportar segmentación, raíces y tratamiento de negaciones propios.</summary>
public sealed class SearchProfile(string version, Func<string, IReadOnlyList<string>> tokenize,
    Func<string, string> stem, Func<string, string> affirmative)
{
    /// <summary>Identifica idioma y versión de las reglas. Las funciones deben permanecer estables durante su vigencia.</summary>
    public string Version { get; } = version;

    /// <summary>En catálogos de acciones se exige el término inicial para no confundir tareas con un objeto común.</summary>
    public bool RequireFirstTerm { get; init; }

    /// <summary>Parte afirmativa que puede activar una guía. Una negación sin alternativa exige abstención.</summary>
    public string Affirmative(string text) => affirmative(text);

    /// <summary>Palabras normalizadas en el orden de aparición.</summary>
    public IReadOnlyList<string> Words(string text) => tokenize(text);

    /// <summary>Raíces distintas del índice o la consulta.</summary>
    public string[] Stems(string text) => [.. Words(text).Select(stem).Distinct(StringComparer.Ordinal)];

    /// <summary>Proporción de raíces de la etiqueta cubiertas por la consulta.</summary>
    public double Score(string question, string phrase) => Coverage(Stems(question).ToHashSet(StringComparer.Ordinal), Stems(phrase));

    /// <summary>La consulta ya está normalizada y la etiqueta ya está indexada.</summary>
    public double Coverage(IReadOnlySet<string> given, IReadOnlyList<string> wanted) =>
        wanted.Count == 0 || (RequireFirstTerm && !given.Contains(wanted[0])) ? 0 : (double)wanted.Count(given.Contains) / wanted.Count;

    /// <summary>Equivalencia léxica, antes de reducir a raíces.</summary>
    public bool Same(string question, string phrase) => Words(question).SequenceEqual(Words(phrase), StringComparer.Ordinal);

    /// <summary>Reglas del piloto. Sin idioma se conserva el índice histórico. Para otros idiomas solo se segmenta y se normaliza Unicode.</summary>
    public static SearchProfile For(string? locale) => locale?.Split('-')[0].ToLowerInvariant() switch
    {
        null => Legacy,
        "en" => English,
        "es" => Spanish,
        _ => Basic
    };

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex SpanishNegation = new(@"\b(no|nunca|jamas|jamás|sin|ni|tampoco)\b", Options);
    private static readonly Regex EnglishNegation = new(@"\b(no|not|never|without|neither|nor)\b|n['’]t\b", Options);
    private static readonly Regex SpanishAlternative = new(@"\b(pero|sino)\b|[,;.]\s*(quiero|necesito|prefiero)\b", Options);
    private static readonly Regex EnglishAlternative = new(@"\b(but|instead)\b|[,;.]\s*i\s+(want|need|prefer)\b", Options);

    private static readonly SearchProfile Legacy = new("legacy/1", TextMatch.Words, TextMatch.Stem, s => s);
    private static readonly SearchProfile Basic = new("basic/1", s => Split(s, false, []), s => s, s => s);
    private static readonly HashSet<string> EsStop = ["a","al","como","con","de","del","el","en","es","la","las","lo","los","me","mi","para","por","puedo","que","quiero","se","si","un","una","y"];
    private static readonly HashSet<string> EnStop = ["a","how","do","i","the","an","to","is","it","can","my","of","are"];
    private static readonly SearchProfile Spanish = new("es/2", s => Split(s, true, EsStop), TextMatch.Stem,
        s => Positive(s, SpanishNegation, SpanishAlternative)) { RequireFirstTerm = true };
    private static readonly SearchProfile English = new("en/2", s => Split(s, false, EnStop), EnglishStem,
        s => Positive(s, EnglishNegation, EnglishAlternative)) { RequireFirstTerm = true };

    private static IReadOnlyList<string> Split(string text, bool accents, HashSet<string> stop)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(accents ? NormalizationForm.FormD : NormalizationForm.FormC).EnumerateRunes())
        {
            if (accents && Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(Rune.IsLetterOrDigit(rune) ? Rune.ToLowerInvariant(rune).ToString() : " ");
        }
        return [.. builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !stop.Contains(w)).Distinct(StringComparer.Ordinal)];
    }

    private static string EnglishStem(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.EndsWith("sses", StringComparison.Ordinal) || word.EndsWith("ches", StringComparison.Ordinal) ||
            word.EndsWith("xes", StringComparison.Ordinal) || word.EndsWith("shes", StringComparison.Ordinal)) return word[..^2];
        return word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) &&
            !word.EndsWith("us", StringComparison.Ordinal) && !word.EndsWith("is", StringComparison.Ordinal) ? word[..^1] : word;
    }

    private static string Positive(string text, Regex negative, Regex alternative)
    {
        var negation = negative.Match(text);
        if (!negation.Success) return text;
        var change = alternative.Match(text, negation.Index + negation.Length);
        if (change.Success)
        {
            var rest = text[(change.Index + change.Length)..];
            return negative.IsMatch(rest) ? "" : rest;
        }
        // «Exportar clientes sin borrar facturas» conserva solo la primera cláusula.
        return negation.Value.Equals("sin", StringComparison.OrdinalIgnoreCase) ||
            negation.Value.Equals("without", StringComparison.OrdinalIgnoreCase) ? text[..negation.Index] : "";
    }
}
