using InteractiveAssistance.Agent;
using Npgsql;

namespace FunctionalMap.Postgres;

/// <summary>
/// Conocimiento publicado para el host. Consulta solo el build de la sesión; las capacidades que exige cada funcionalidad las aporta el
/// producto, no el análisis. No expone rutas de archivo ni evidencias.
/// </summary>
/// <param name="requiredCapabilities">Capacidad exigida por identificador de funcionalidad.</param>
public sealed class PostgresKnowledge(NpgsqlDataSource database, IReadOnlyDictionary<string, string> requiredCapabilities) : IProductKnowledgeProvider
{
    private sealed record CachedMap(Guid Snapshot, MapDocument Document);
    private volatile CachedMap? last;
    private readonly CachedMap? pinned;
    private readonly FeatureIndex localized = new();
    private const double Threshold = 0.6;
    private const int MaxCandidates = 5;

    private PostgresKnowledge(NpgsqlDataSource database, IReadOnlyDictionary<string, string> capabilities, CachedMap snapshot)
        : this(database, capabilities) => pinned = snapshot;

    /// <summary>Carga una sola revisión ya preparada, aun sin publicar. Reevalúa los permisos en cada consulta.</summary>
    public async Task<PostgresKnowledge> PinAsync(Guid snapshot, string appId, string appVersion, string locale,
        string? controlsRevision, CancellationToken ct = default)
    {
        await using var command = database.CreateCommand("""
            SELECT document::text FROM fm_snapshots WHERE snapshot_id = $1 AND app_id = $2 AND app_version = $3
            """);
        command.Parameters.Add(new() { Value = snapshot });
        command.Parameters.Add(new() { Value = appId });
        command.Parameters.Add(new() { Value = appVersion });
        if (await command.ExecuteScalarAsync(ct) is not string json) throw new InvalidOperationException("Unknown build or snapshot.");
        var map = MapSerializer.Read(json);
        MapValidator.ThrowIfInvalid(map);
        if (map.Problems.Count != 0 || map.Controls?.Sha256 != controlsRevision ||
            map.Controls is { } controls && controls.Locale != locale)
            throw new InvalidOperationException("Incompatible map or controls.");
        return new(database, requiredCapabilities, new(snapshot, map)) { PinnedLocale = locale };
    }

    /// <summary>Referencia inmutable, o null en la ruta histórica que consulta fm_published.</summary>
    public Guid? Snapshot => pinned?.Snapshot;
    /// <summary>Revisión de los controles de la edición fijada, si emplea localizadores.</summary>
    public string? ControlsRevision => pinned?.Document.Controls?.Sha256;
    /// <summary>Idioma fijado en la preparación de la edición.</summary>
    public string? PinnedLocale { get; private init; }

    public async ValueTask<bool> IsAvailableAsync(string appId, string appVersion, CancellationToken cancellationToken)
    {
        if (pinned is { Document.Build: var build }) return build.AppId == appId && build.AppVersion == appVersion;
        await using var command = database.CreateCommand("SELECT EXISTS (SELECT 1 FROM fm_published WHERE app_id = $1 AND app_version = $2)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = appId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = appVersion });
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async ValueTask<CatalogListing> ListAsync(ProductKnowledgeQuery query, CancellationToken cancellationToken)
    {
        if (pinned is not null)
        {
            if (query.Locale is not null && query.Locale != PinnedLocale ||
                !await IsAvailableAsync(query.AppId, query.AppVersion, cancellationToken)) return new([], []);
            return List(pinned.Document, query);
        }
        // Se comprueba la publicación en cada petición. Un acierto evita transferir el documento entero.
        var previous = last;
        await using var command = database.CreateCommand("""
            SELECT p.snapshot_id, CASE WHEN p.snapshot_id IS DISTINCT FROM $3 THEN s.document::text END
            FROM fm_published p JOIN fm_snapshots s USING (snapshot_id)
            WHERE p.app_id = $1 AND p.app_version = $2
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = query.AppId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = query.AppVersion });
        command.Parameters.Add(new NpgsqlParameter<Guid?> { TypedValue = previous?.Snapshot, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new CatalogListing([], []);
        var snapshot = reader.GetGuid(0);
        if (previous?.Snapshot != snapshot) last = previous = new(snapshot, MapSerializer.Read(reader.GetString(1)));
        return List(previous.Document, query);
    }

    private CatalogListing List(MapDocument map, ProductKnowledgeQuery query)
    {
        if (query.Locale is not null && map.Controls is { } controls && query.Locale != controls.Locale) return new([], []);
        var groups = map.Features.Select(f => f.Feature with { RequiredCapability = requiredCapabilities.GetValueOrDefault(f.Feature.Id) })
            .ToLookup(f => f.RequiredCapability is null || query.Capabilities.Contains(f.RequiredCapability));
        return new CatalogListing([.. groups[true]], [.. groups[false]]);
    }

    public async ValueTask<ProductKnowledgeResult> FindAsync(ProductKnowledgeQuery query, CancellationToken cancellationToken)
    {
        // El índice histórico GIN pertenece al perfil anterior. No mezclar sus raíces con reglas regionales.
        if (pinned is not null || query.Locale is not null || query.Profile is not null)
        {
            if (pinned is not null && query.Locale is null) query = query with { Locale = PinnedLocale };
            var catalog = await ListAsync(query, cancellationToken);
            return localized.Find(query, catalog.Allowed.Concat(catalog.Restricted));
        }
        // Proporción de palabras del alias presentes en la pregunta; el índice GIN descarta los alias sin ninguna en común.
        await using var command = database.CreateCommand("""
            WITH ranked AS (
                SELECT a.feature_id, max((SELECT count(*) FROM unnest(a.words) w WHERE w = ANY ($3))::float8 / cardinality(a.words)) AS score
                FROM fm_published p JOIN fm_feature_aliases a USING (snapshot_id)
                WHERE p.app_id = $1 AND p.app_version = $2 AND a.words && $3
                GROUP BY a.feature_id)
            SELECT r.feature_id, s.document::text
            FROM ranked r JOIN fm_published p ON p.app_id = $1 AND p.app_version = $2 JOIN fm_snapshots s USING (snapshot_id)
            WHERE r.score >= $4 ORDER BY r.score DESC, r.feature_id LIMIT $5
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = query.AppId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = query.AppVersion });
        command.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = [.. TextMatch.Stems(query.Text)] });
        command.Parameters.Add(new NpgsqlParameter<double> { TypedValue = Threshold });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaxCandidates });

        var allowed = new List<ProductFeature>();
        var restricted = false;
        MapDocument? map = null;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetString(0);
            map ??= MapSerializer.Read(reader.GetString(1));
            var capability = requiredCapabilities.GetValueOrDefault(id);
            if (capability is not null && !query.Capabilities.Contains(capability)) { restricted = true; continue; }
            allowed.Add(map.Features.Single(f => f.Feature.Id == id).Feature with { RequiredCapability = capability });
        }
        return new ProductKnowledgeResult(allowed, restricted && allowed.Count == 0);
    }
}
