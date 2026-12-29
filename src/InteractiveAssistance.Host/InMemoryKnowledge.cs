using InteractiveAssistance.Agent;

namespace InteractiveAssistance.Host;

/// <summary>Catálogo en memoria por aplicación y build exactos. Sirve para pruebas y para el catálogo ya cargado.</summary>
public sealed class InMemoryKnowledge(string appId, string appVersion, IReadOnlyList<ProductFeature> features) : IProductKnowledgeProvider
{
    /// <summary>Permite reutilizar entradas de búsqueda entre ediciones del mismo ámbito.</summary>
    public FeatureIndex Index { get; init; } = new();

    /// <inheritdoc />
    public ValueTask<bool> IsAvailableAsync(string app, string version, CancellationToken cancellationToken) => new(app == appId && version == appVersion);

    /// <inheritdoc />
    public ValueTask<CatalogListing> ListAsync(ProductKnowledgeQuery query, CancellationToken cancellationToken)
    {
        if (query.AppId != appId || query.AppVersion != appVersion) return new(new CatalogListing([], []));
        var groups = features.ToLookup(f => f.RequiredCapability is null || query.Capabilities.Contains(f.RequiredCapability));
        return new(new CatalogListing([.. groups[true]], [.. groups[false]]));
    }

    /// <inheritdoc />
    public ValueTask<ProductKnowledgeResult> FindAsync(ProductKnowledgeQuery query, CancellationToken cancellationToken)
    {
        if (query.AppId != appId || query.AppVersion != appVersion) return new(new ProductKnowledgeResult([], false));
        return new(Index.Find(query, features));
    }
}
