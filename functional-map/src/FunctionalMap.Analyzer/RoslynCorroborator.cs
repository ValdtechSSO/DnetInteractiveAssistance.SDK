using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FunctionalMap.Analyzer;

/// <summary>Resultado de contrastar un enlace de evento con el compilador.</summary>
public sealed record Corroboration(string Target, string Handler, bool Confirmed, string Detail);

/// <summary>Comprueba las referencias a métodos con nombre sin volver a generar el grafo ni modificarlo.</summary>
public static class RoslynCorroborator
{
    private readonly record struct Reference(string Handler, string File, int Line, int Column, string Sha256);

    public static IReadOnlyList<Corroboration> Check(MapDocument map, ExactBuild build, CancellationToken ct = default)
    {
        if (map.Build.Fingerprint != build.Fingerprint || map.Build.TargetFramework != build.TargetFramework)
            throw new InvalidOperationException("El mapa corresponde a otra compilación. Revisa el proyecto, los recursos y la revisión del código.");

        var bindings = map.Edges.Where(e => e.Kind == EdgeKind.BindsEvent && !e.To.Contains(".lambda-", StringComparison.Ordinal)).ToList();
        if (bindings.Count == 0) return [];
        var evidence = map.Evidence.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var references = FindReferences(build, bindings, ct);
        var results = new List<Corroboration>();
        foreach (var edge in bindings)
        {
            ct.ThrowIfCancellationRequested();
            var missing = new List<string>();
            foreach (var id in edge.Evidence)
                if (!evidence.TryGetValue(id, out var site) ||
                    !references.Contains(new(edge.To, site.File, site.Line, site.Column, site.FileSha256)))
                    missing.Add(id);
            var confirmed = edge.Evidence.Count > 0 && missing.Count == 0;
            var detail = edge.Evidence.Count == 0 ? "sin evidencia" : string.Join(", ", confirmed ? edge.Evidence : missing);
            var handler = edge.To.StartsWith("handler:", StringComparison.Ordinal) ? edge.To["handler:".Length..] : edge.To;
            results.Add(new(edge.From, handler, confirmed, detail));
        }
        return results;
    }

    // El extractor usa IOperation. Aquí se resuelve de forma independiente la conversión del grupo de
    // métodos a delegado, para distinguir sobrecargas, llamadas ordinarias y métodos locales.
    private static HashSet<Reference> FindReferences(ExactBuild build, List<GraphEdge> bindings, CancellationToken ct)
    {
        var names = bindings.Select(e => e.To.Split('(')[0].Split('.')[^1]).ToHashSet(StringComparer.Ordinal);
        var mapper = new NwuiSourceMapper(build);
        var references = new HashSet<Reference>();
        foreach (var tree in build.Trees)
        {
            ct.ThrowIfCancellationRequested();
            var model = build.Compilation.GetSemanticModel(tree);
            string? hash = null;
            foreach (var name in tree.GetRoot(ct).DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (!names.Contains(name.Identifier.ValueText)) continue;
                ExpressionSyntax expression = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access : name;
                while (expression.Parent is ParenthesizedExpressionSyntax parent) expression = parent;
                var conversion = model.GetConversion(expression, ct);
                if (!conversion.IsMethodGroup || conversion.MethodSymbol is not { } method) continue;
                var handler = NodeIds.Handler(UiExtractor.HandlerName(method));
                if (tree.FilePath.EndsWith(".nwui.g.cs", StringComparison.Ordinal))
                {
                    var mapping = mapper.Map(tree, expression.Span);
                    if (mapping.IsExact && mapping.Template is { } template)
                        references.Add(new(handler, template.RelativePath, mapping.Start.Line + 1, mapping.Start.Character + 1, template.Sha256));
                }
                else
                {
                    var start = tree.GetLineSpan(expression.Span, ct).StartLinePosition;
                    hash ??= ExactBuild.Sha256(File.ReadAllBytes(tree.FilePath));
                    references.Add(new(handler, Path.GetRelativePath(build.Root, tree.FilePath), start.Line + 1, start.Character + 1, hash));
                }
            }
        }
        return references;
    }
}
