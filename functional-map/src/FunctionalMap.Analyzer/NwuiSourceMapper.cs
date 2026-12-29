using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace FunctionalMap.Analyzer;

public enum MappingQuality { ExactToken, ExactRegion, Partial, Unmapped, Stale }

/// <summary>Correspondencia entre código generado y plantilla. Solo acredita una ubicación.</summary>
public sealed record SourceMapping(MappingQuality Quality, TemplateFile? Template, TextSpan Original, LinePosition Start, string? Reason)
{
    public bool IsExact => Quality is MappingQuality.ExactToken or MappingQuality.ExactRegion;
}

/// <summary>
/// Lleva un tramo de <c>.nwui.g.cs</c> a su plantilla mediante las directivas <c>#line</c> que interpreta el compilador. No analiza la
/// plantilla ni aproxima: si el texto no coincide, no hay correspondencia exacta.
/// </summary>
public sealed class NwuiSourceMapper(ExactBuild build)
{
    private readonly Dictionary<SyntaxTree, ImmutableArray<LineMapping>> segments = [];

    public SourceMapping Map(SyntaxTree tree, TextSpan span, bool isTagName = false)
    {
        static SourceMapping None(string reason, MappingQuality quality = MappingQuality.Unmapped) => new(quality, null, default, default, reason);

        var text = tree.GetText();
        if (span.IsEmpty || span.End > text.Length) return None("Invalid span");
        if (!segments.TryGetValue(tree, out var mappings)) segments[tree] = mappings = [.. tree.GetLineMappings()];
        var first = Segment(mappings, text.Lines.GetLinePosition(span.Start));
        if (first < 0) return None("No #line directive");
        if (first != Segment(mappings, text.Lines.GetLinePosition(span.End - 1))) return None("Crosses #line boundaries", MappingQuality.Partial);
        if (mappings[first].IsHidden) return None("Generated code without a source");

        var mapped = tree.GetMappedLineSpan(span);
        if (!mapped.IsValid || !mapped.HasMappedPath) return None("No mapped path");
        // Solo cuentan las plantillas que entraron en este build: ni rutas externas ni archivos con el mismo nombre.
        if (!build.Templates.TryGetValue(Path.GetFullPath(mapped.Path), out var template)) return None("Not a template of this build");
        if (!File.Exists(template.FullPath) || ExactBuild.Sha256(File.ReadAllBytes(template.FullPath)) != template.Sha256) return None("The template changed after the build", MappingQuality.Stale);

        var lines = template.Text.Lines;
        var (start, end) = (mapped.StartLinePosition, mapped.EndLinePosition);
        if (end < start || end.Line >= lines.Count || start.Character > lines[start.Line].Span.Length || end.Character > lines[end.Line].Span.Length) return None("Outside the template");
        var original = TextSpan.FromBounds(lines.GetPosition(start), lines.GetPosition(end));
        var exact = template.Text.ToString(original) == text.ToString(span) && (!isTagName || (original.Start > 0 && template.Text[original.Start - 1] == '<'));
        if (!exact) return new(MappingQuality.Partial, template, original, start, "The template text differs");
        var tokens = tree.GetRoot().DescendantTokens(span).Count(t => span.Contains(t.Span));
        return new(tokens == 1 ? MappingQuality.ExactToken : MappingQuality.ExactRegion, template, original, start, null);
    }

    private static int Segment(ImmutableArray<LineMapping> mappings, LinePosition position)
    {
        for (var i = 0; i < mappings.Length; i++)
            if (position >= mappings[i].Span.Start && position <= mappings[i].Span.End) return i;
        return -1;
    }
}
