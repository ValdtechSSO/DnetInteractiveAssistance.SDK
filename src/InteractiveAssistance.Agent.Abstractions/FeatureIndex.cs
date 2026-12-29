using System.Collections.Concurrent;

namespace InteractiveAssistance.Agent;

/// <summary>Índice por edición. Se comparte explícitamente entre revisiones del mismo ámbito para reutilizar alias sin cambios.</summary>
public sealed class FeatureIndex
{
    private readonly ConcurrentDictionary<(SearchProfile Profile, string Alias), Lazy<string[]>> terms = new();

    /// <summary>Número de entradas de catálogo indexadas. Nunca se almacenan consultas.</summary>
    public int Count => terms.Count;

    /// <summary>Filtra por ámbito y permiso en cada consulta, incluso si se reutilizaron términos.</summary>
    public ProductKnowledgeResult Find(ProductKnowledgeQuery query, IEnumerable<ProductFeature> features)
    {
        var profile = query.Search;
        var given = profile.Stems(profile.Affirmative(query.Text)).ToHashSet(StringComparer.Ordinal);
        if (given.Count == 0) return new([], false);
        double Score(string alias) => profile.Coverage(given, terms.GetOrAdd((profile, alias),
            static key => new(() => key.Profile.Stems(key.Alias))).Value);
        var matches = features.Select(f => (Feature: f, Score: f.Aliases.Append(f.Title).Max(Score)))
            .Where(m => m.Score >= 0.6).OrderByDescending(m => m.Score).ThenBy(m => m.Feature.Id, StringComparer.Ordinal)
            .Select(m => m.Feature).ToList();
        var allowed = matches.Where(f => f.RequiredCapability is null || query.Capabilities.Contains(f.RequiredCapability)).ToList();
        return new(allowed, allowed.Count == 0 && matches.Count > 0);
    }
}
