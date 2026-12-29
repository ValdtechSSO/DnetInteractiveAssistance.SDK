using System.Globalization;
using System.Text;

namespace InteractiveAssistance.Agent;

/// <summary>Coincidencia léxica sin embeddings: minúsculas, sin acentos y por la raíz de cada palabra.</summary>
public static class TextMatch
{
    private static readonly HashSet<string> Stop = ["a", "al", "como", "con", "de", "del", "el", "en", "es", "la", "las", "lo", "los", "me", "mi", "para", "por",
        "puedo", "que", "quiero", "se", "si", "un", "una", "y", "how", "do", "i", "the", "an", "to", "is", "it", "can", "my", "of"];

    /// <summary>Palabras significativas normalizadas.</summary>
    public static IReadOnlyList<string> Words(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return [.. builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Stop.Contains(w)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Raíces de las palabras significativas, para indexar y consultar con la misma normalización.</summary>
    public static IReadOnlyList<string> Stems(string text) => [.. Words(text).Select(Stem).Distinct(StringComparer.Ordinal)];

    /// <summary>Si dicen lo mismo palabra por palabra, sin contar acentos, mayúsculas ni palabras vacías.</summary>
    public static bool Same(string question, string phrase) => Words(question).SequenceEqual(Words(phrase), StringComparer.Ordinal);

    /// <summary>Proporción de palabras de <paramref name="phrase"/> presentes en <paramref name="question"/>, de 0 a 1.</summary>
    public static double Score(string question, string phrase)
    {
        var wanted = Words(phrase);
        if (wanted.Count == 0) return 0;
        var given = Words(question).Select(Stem).ToHashSet(StringComparer.Ordinal);
        return (double)wanted.Count(w => given.Contains(Stem(w))) / wanted.Count;
    }

    // Raíz aproximada: "creo", "crear" y "creado" -> "cre"; "clientes" -> "client". Basta para el español y no pretende ser un lematizador.
    internal static string Stem(string word)
    {
        foreach (var suffix in Suffixes)
            if (word.Length - suffix.Length >= 3 && word.EndsWith(suffix, StringComparison.Ordinal)) return word[..^suffix.Length];
        return word;
    }

    // De más larga a más corta: gana la primera que deja al menos tres letras.
    private static readonly string[] Suffixes = ["iendo", "ando", "amos", "emos", "imos", "ados", "idos", "adas", "idas", "ado", "ido", "ada", "ida",
        "ar", "er", "ir", "es", "as", "os", "an", "en", "o", "a", "e", "s"];
}
