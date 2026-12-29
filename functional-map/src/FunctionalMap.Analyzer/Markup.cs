using System.Text;
using System.Text.RegularExpressions;

namespace FunctionalMap.Analyzer;

internal sealed class MarkupElement(string name, int start, MarkupElement? parent)
{
    public string Name => name;
    public int Start => start;
    public MarkupElement? Parent => parent;
    public int OpenEnd { get; set; }
    public int End { get; set; }
    public Dictionary<string, (int Start, string Value)> Attributes { get; } = new(StringComparer.Ordinal);
    public List<MarkupElement> Children { get; } = [];
    public IEnumerable<MarkupElement> Descendants() => Children.SelectMany(c => c.Descendants().Prepend(c));
    public string? Attribute(string key) => Attributes.TryGetValue(key, out var a) ? a.Value : null;
}

/// <summary>
/// Estructura de una plantilla <c>.nwui</c>: qué contiene a qué y qué textos lleva. Los significados salen siempre del compilador; aquí solo se
/// leen los rótulos, y sirve de recuento independiente de lo que hay escrito.
/// </summary>
internal sealed partial class Markup
{
    private static readonly HashSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];
    private readonly string text;
    private readonly IReadOnlyDictionary<string, string> texts;
    public MarkupElement Root { get; }

    public Markup(string text, IReadOnlyDictionary<string, string> texts)
    {
        (this.text, this.texts) = (text, texts);
        Root = new("", 0, null) { End = text.Length };
        var current = Root;
        for (var i = 0; i < text.Length;)
        {
            if (At(i, "@*")) { i = After("*@", i); continue; }
            if (At(i, "<!--")) { i = After("-->", i); continue; }
            if (text[i] == '@' && i + 1 < text.Length)
            {
                // "@(…)", "@{…}", "@if (…)", "@text[…]", "@nombre.Miembro(…)": el código no contiene marcado, salvo los bloques, que se recorren.
                i++;
                if (text[i] == '{') { i = Balanced(i); continue; }
                i = Expression(i);
                continue;
            }
            if (ElseIf().Match(text, i) is { Success: true } branch && branch.Index == i) { i = Balanced(i + branch.Length - 1); continue; }
            if (text[i] == '<' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    var close = text.IndexOf('>', i);
                    if (close < 0) break;
                    var name = text[(i + 2)..close].Trim();
                    for (var e = current; e.Parent is not null; e = e.Parent)
                        if (e.Name == name) { for (var c = current; c != e; c = c.Parent!) c.End = i; e.End = close + 1; current = e.Parent; break; }
                    i = close + 1;
                    continue;
                }
                if (char.IsAsciiLetter(text[i + 1])) { (i, current) = Open(i, current); continue; }
            }
            i++;
        }
        for (var e = current; e.Parent is not null; e = e.Parent) e.End = text.Length;
    }

    private (int, MarkupElement) Open(int start, MarkupElement parent)
    {
        var i = start + 1;
        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '-' or '.' or '_')) i++;
        var element = new MarkupElement(text[(start + 1)..i], start, parent);
        parent.Children.Add(element);
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (At(i, "/>")) { element.OpenEnd = element.End = i + 2; return (i + 2, parent); }
            if (text[i] == '>') { element.OpenEnd = i + 1; if (!Void.Contains(element.Name)) return (i + 1, element); element.End = i + 1; return (i + 1, parent); }
            var from = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('=' or '>') && !At(i, "/>")) i++;
            var key = text[from..i];
            if (i < text.Length && text[i] == '=')
            {
                i++;
                if (i < text.Length && text[i] is '"' or '\'')
                {
                    var (quote, open) = (text[i], ++i);
                    // Dentro de paréntesis o corchetes, una comilla es de una cadena de C#.
                    while (i < text.Length && text[i] != quote) i = text[i] is '(' or '[' or '{' ? Balanced(i) : i + 1;
                    element.Attributes[key] = (from, text[open..Math.Min(i, text.Length)]);
                    i++;
                }
            }
            else if (key.Length > 0) element.Attributes[key] = (from, "");
            else i++;
        }
        return (i, element);
    }

    private bool At(int i, string value) => string.CompareOrdinal(text, i, value, 0, value.Length) == 0;
    private int After(string value, int i) => text.IndexOf(value, i, StringComparison.Ordinal) is >= 0 and var end ? end + value.Length : text.Length;

    private int Expression(int i)
    {
        while (i < text.Length)
            if (text[i] is '(' or '[') { i = Balanced(i); if (i < text.Length && text[i] is not ('.' or '[' or '(' or '?')) return i; }
            else if (char.IsLetterOrDigit(text[i]) || text[i] == '_' || (text[i] is '.' or '?' or '!') && i + 1 < text.Length && (char.IsLetter(text[i + 1]) || text[i + 1] is '.' or '[')) i++;
            else if (text[i] == ' ' && i + 1 < text.Length && text[i + 1] == '(' && Statement().IsMatch(text[Math.Max(0, i - 8)..i])) i++;
            else return i;
        return i;
    }

    private int Balanced(int i)
    {
        var depth = 0;
        for (; i < text.Length; i++)
            switch (text[i])
            {
                case '(' or '[' or '{': depth++; break;
                case ')' or ']' or '}': if (--depth == 0) return i + 1; break;
                case '"': for (i++; i < text.Length && text[i] != '"'; i++) if (text[i] == '\\') i++; break;
                case '\'' when i + 2 < text.Length && (text[i + 2] == '\'' || text[i + 1] == '\\'): i = text.IndexOf('\'', i + 2); if (i < 0) return text.Length; break;
            }
        return text.Length;
    }

    public MarkupElement? ElementAt(int position)
    {
        var found = Root;
        while (found.Children.FirstOrDefault(c => position >= c.Start && position < c.End) is { } inner) found = inner;
        return found == Root ? null : found;
    }

    /// <summary>Rótulo de un control: lo que dice, o lo que lee un lector de pantalla.</summary>
    public string? LabelOf(MarkupElement element) =>
        First(element, "aria-label", "Label", "Text", "Title") ?? Content(element) ?? First(element, "title", "PlaceHolder", "Placeholder", "placeholder", "Tooltip");

    /// <summary>El <c>&lt;label&gt;</c> que lo envuelve o que lo nombra por su identificador.</summary>
    public string? FieldLabelOf(MarkupElement element)
    {
        for (var up = element.Parent; up is not null; up = up.Parent) if (up.Name == "label") return Content(up);
        return element.Attribute("id") is { Length: > 0 } id && Root.Descendants().FirstOrDefault(e => e.Name == "label" && e.Attribute("for") == id) is { } named ? Content(named) : null;
    }

    private string? First(MarkupElement element, params string[] names) => names.Select(n => element.Attribute(n)).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => Readable(v!)).FirstOrDefault(v => v.Length > 0);

    public string? Content(MarkupElement element)
    {
        if (element.OpenEnd >= element.End) return null;
        var close = text.LastIndexOf("</", Math.Max(element.End - 1, 0), StringComparison.Ordinal);
        var raw = text[element.OpenEnd..Math.Max(element.OpenEnd, close)];
        var parts = new List<string>();
        for (var i = 0; i < raw.Length;)
        {
            if (raw[i] == '<') { var end = SkipTag(raw, i); i = end; continue; }
            if (raw.AsSpan(i).StartsWith("@*")) { var end = raw.IndexOf("*@", i, StringComparison.Ordinal); i = end < 0 ? raw.Length : end + 2; continue; }
            if (raw[i] == '@' && Token().Match(raw, i) is { Success: true } token && token.Index == i) { parts.Add(Readable(token.Value)); i += token.Length; continue; }
            if (raw[i] == '@') { var s = new Markup(raw[i..], texts, 0); var end = i + s.probe; if (Statement().IsMatch(raw[i..Math.Min(raw.Length, i + 9)]) ) { i = end; continue; } parts.Add(Readable(raw[i..end])); i = Math.Max(end, i + 1); continue; }
            var next = raw.IndexOfAny(['<', '@'], i + 1); if (next < 0) next = raw.Length;
            var plain = raw[i..next].Trim(' ', '\n', '\r', '\t', '{', '}');
            if (plain.Length > 0 && !Otherwise().IsMatch(plain)) parts.Add(plain);
            i = next;
        }
        var joined = string.Join(' ', parts.Where(p => p.Length > 0));
        return joined.Length == 0 ? null : joined;
    }

    // Mide una expresión sin construir el árbol.
    private readonly int probe;
    private Markup(string text, IReadOnlyDictionary<string, string> texts, int _) { (this.text, this.texts, Root) = (text, texts, new("", 0, null)); probe = text.Length > 1 && text[1] == '{' ? Balanced(1) : Expression(1); }

    private static int SkipTag(string raw, int i)
    {
        var quote = '\0'; var depth = 0;
        for (; i < raw.Length; i++)
            if (raw[i] is '(' or '[') depth++; else if (raw[i] is ')' or ']') depth--;
            else if (depth <= 0 && raw[i] == '"') quote = quote == '\0' ? '"' : '\0';
            else if (raw[i] == '>' && quote == '\0' && depth <= 0) return i + 1;
        return raw.Length;
    }

    /// <summary>Títulos de los contenedores de un elemento, de fuera adentro.</summary>
    public IReadOnlyList<string> PathOf(MarkupElement element)
    {
        var path = new List<string>();
        for (var e = element.Parent; e is not null && e.Name.Length > 0; e = e.Parent)
        {
            var title = e.Name is "DnetFormField" ? null : e.Attribute("Title") is { Length: > 0 } t ? Readable(t)
                : e.Children.FirstOrDefault(c => c.Name is ['h', >= '1' and <= '6'] || c.Name is "legend" or "summary") is { } heading ? Content(heading) : null;
            if (title is not null && title != path.LastOrDefault()) path.Add(title);
        }
        path.Reverse();
        return path;
    }

    /// <summary>Expresión con los textos de la aplicación en lugar de sus claves.</summary>
    public string Readable(string value) => Readable(value, texts);

    public static string Readable(string value, IReadOnlyDictionary<string, string> texts)
    {
        value = Directives().Replace(value, "").Trim();
        if (value.StartsWith("@(", StringComparison.Ordinal) && value.EndsWith(')')) value = value[2..^1].Trim();
        value = value.TrimStart('@');
        // text[bloqueada ? "reanudar" : "empezar"]
        value = EitherKey().Replace(value, m => texts.TryGetValue(m.Groups[2].Value, out var yes) && texts.TryGetValue(m.Groups[3].Value, out var no) ? $"{m.Groups[1].Value} ? «{yes}» : «{no}»" : m.Value);
        // text[motivo switch { "a" => "enviar", _ => "decidir" }]
        value = SwitchKey().Replace(value, m => ArmKey().Matches(m.Groups[2].Value).Select(a => texts.GetValueOrDefault(a.Groups[1].Value)).ToList() is { Count: > 0 } arms && arms.All(a => a is not null) ? $"{m.Groups[1].Value} switch {string.Join(" | ", arms.Distinct().Select(a => $"«{a}»"))}" : m.Value);
        var whole = TextKey().Match(value);
        if (whole.Success && whole.Length == value.Length && texts.TryGetValue(whole.Groups[1].Value, out var only)) return only;
        var result = TextKey().Replace(value, m => texts.TryGetValue(m.Groups[1].Value, out var t) ? $"«{t}»" : m.Value);
        return Spaces().Replace(result, " ").Trim();
    }

    [GeneratedRegex("""\b\w+\[([^\[\]?]+?) \? "(\w+)" : "(\w+)"\]""")] private static partial Regex EitherKey();
    [GeneratedRegex("""\b\w+\[\s*([\w.()]+) switch \{((?:[^{}"]|"[^"]*")*)\}\s*\]""")] private static partial Regex SwitchKey();
    [GeneratedRegex("=>\\s*\"(\\w+)\"")] private static partial Regex ArmKey();
    [GeneratedRegex("""\b\w+\[\s*"([^"]+)"\s*(?:,(?:[^\[\]"]|"[^"]*"|\[[^\]]*\])*)?\]""")] private static partial Regex TextKey();
    [GeneratedRegex("""@\w+\["[^"]+"(?:,(?:[^\[\]"]|"[^"]*"|\[[^\]]*\])*)?\]""")] private static partial Regex Token();
    // El código generado intercala la línea de la plantilla de la que procede.
    [GeneratedRegex(@"^[ \t]*#line.*$", RegexOptions.Multiline)] private static partial Regex Directives();
    [GeneratedRegex(@"^else(\s+if\s*\(.*)?$", RegexOptions.Singleline)] private static partial Regex Otherwise();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\G(?:else\s+if|else if|case)\s*\(")] private static partial Regex ElseIf();
    [GeneratedRegex(@"\b(?:if|foreach|for|while|switch|render)$|^@(?:if|foreach|for|while|switch|render)\b")] private static partial Regex Statement();
}
