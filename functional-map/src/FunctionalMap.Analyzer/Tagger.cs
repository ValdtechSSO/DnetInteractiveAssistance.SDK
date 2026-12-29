using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FunctionalMap.Analyzer;

/// <summary>Inserción localizada de una identidad en un archivo fuente.</summary>
public sealed record TagEdit(string File, int Line, int Column, string TargetId, string Insertion, int Offset, string ExpectedSha256);

/// <summary>
/// Añade <c>Assistance</c> a los controles etiquetables. Solo escribe fuentes originales, nunca código generado, y no toca
/// <c>OnClick</c>, textos ni acciones. Lo ya etiquetado no aparece como candidato, así que repetirlo no cambia nada.
/// </summary>
public static class Tagger
{
    public static IReadOnlyList<TagEdit> Plan(ExactBuild build, MapDocument map)
    {
        var used = map.Inventory.Where(c => c.TargetId is not null).Select(c => (c.Scope, c.TargetId!)).ToHashSet();
        var edits = new List<TagEdit>();
        foreach (var candidate in map.Inventory.Where(c => c.Status == TagStatus.Taggable))
        {
            // Dos controles con el mismo handler no pueden compartir identidad: el segundo usa su clave técnica.
            var id = used.Add((candidate.Scope, candidate.ProposedId!)) ? candidate.ProposedId! : candidate.Anchor;
            used.Add((candidate.Scope, id));
            var path = Path.Combine(build.Root, candidate.File);
            var text = File.ReadAllText(path);
            var offset = OffsetOf(text, candidate.Line, candidate.Column);
            var end = offset;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '.')) end++;
            if (text[offset..end].Split('.')[^1] is var name && name != candidate.Component && name != "new") continue; // la ubicación ya no corresponde
            var property = candidate.Component == "DesktopHeader" ? "MenuAssistance" : "Assistance";
            var sha = ExactBuild.Sha256(File.ReadAllBytes(path));
            if (path.EndsWith(".nwui", StringComparison.Ordinal))
                edits.Add(new TagEdit(candidate.File, candidate.Line, candidate.Column, id, $" {property}=\"@(new() {{ Id = \"{id}\" }})\"", end, sha));
            else if (CSharpSyntaxTree.ParseText(text).GetRoot().FindToken(offset).Parent?.AncestorsAndSelf().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault() is { Initializer: { } initializer })
                edits.Add(new TagEdit(candidate.File, candidate.Line, candidate.Column, id, $" {property} = new() {{ Id = \"{id}\" }}{(initializer.Expressions.Count > 0 ? "," : " ")}", initializer.OpenBraceToken.Span.End, sha));
        }
        return edits;
    }

    /// <summary>Escribe los cambios. Si un archivo cambió desde el análisis, no toca ninguno.</summary>
    public static void Apply(string root, IReadOnlyList<TagEdit> edits)
    {
        foreach (var edit in edits)
            if (ExactBuild.Sha256(File.ReadAllBytes(Path.Combine(root, edit.File))) != edit.ExpectedSha256) throw new InvalidOperationException($"{edit.File} changed after the analysis; nothing was written.");
        foreach (var file in edits.GroupBy(e => e.File))
        {
            var path = Path.Combine(root, file.Key);
            var bytes = File.ReadAllBytes(path);
            var bom = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble);
            var text = File.ReadAllText(path);
            foreach (var edit in file.OrderByDescending(e => e.Offset)) text = text.Insert(edit.Offset, edit.Insertion);
            File.WriteAllText(path, text, new System.Text.UTF8Encoding(bom));
        }
    }

    private static int OffsetOf(string text, int line, int column) => Microsoft.CodeAnalysis.Text.SourceText.From(text).Lines[line - 1].Start + column - 1;
}
