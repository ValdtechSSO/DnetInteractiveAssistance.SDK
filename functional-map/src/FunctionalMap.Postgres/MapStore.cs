using System.Data;
using System.Text.Json;
using InteractiveAssistance.Agent;
using Npgsql;
using NpgsqlTypes;

namespace FunctionalMap.Postgres;

/// <summary>Guarda mapas como snapshots inmutables y publica uno por build de forma atómica.</summary>
public sealed class MapStore(NpgsqlDataSource database)
{
    /// <summary>Aplica las migraciones pendientes. Es seguro llamarlo desde varios procesos a la vez.</summary>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(7203114)", ct);
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS fm_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())", ct);
        foreach (var name in typeof(MapStore).Assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            await using (var known = new NpgsqlCommand("SELECT 1 FROM fm_migrations WHERE name = $1", connection) { Parameters = { new() { Value = name } } })
                if (await known.ExecuteScalarAsync(ct) is not null) continue;
            using var reader = new StreamReader(typeof(MapStore).Assembly.GetManifestResourceStream(name)!);
            await ExecuteAsync(connection, await reader.ReadToEndAsync(ct), ct);
            await using var record = new NpgsqlCommand("INSERT INTO fm_migrations (name) VALUES ($1)", connection) { Parameters = { new() { Value = name } } };
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>Guarda un mapa sin publicarlo.</summary>
    public async Task<Guid> StageAsync(MapDocument map, CancellationToken ct = default)
    {
        MapValidator.ThrowIfInvalid(map);
        var id = Guid.CreateVersion7();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var batch = new NpgsqlBatch(connection, transaction);
        void Add(string sql, params ReadOnlySpan<object> values)
        {
            var command = new NpgsqlBatchCommand(sql);
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            foreach (var value in values)
                command.Parameters.Add(value switch
                {
                    Json json => new NpgsqlParameter<string> { TypedValue = json.Text, NpgsqlDbType = NpgsqlDbType.Jsonb },
                    int number => new NpgsqlParameter<int> { TypedValue = number },
                    string[] array => new NpgsqlParameter<string[]> { TypedValue = array },
                    _ => new NpgsqlParameter<string> { TypedValue = (string)value },
                });
            batch.BatchCommands.Add(command);
        }

        var b = map.Build;
        Add("INSERT INTO fm_snapshots (snapshot_id, app_id, app_version, fingerprint, source_revision, schema_version, status, document) VALUES ($1,$2,$3,$4,$5,$6,'staged',$7)",
            b.AppId, b.AppVersion, b.Fingerprint, b.SourceRevision, map.SchemaVersion, new Json(MapSerializer.Write(map)));
        foreach (var e in map.Evidence) Add("INSERT INTO fm_evidence VALUES ($1,$2,$3,$4,$5,$6,$7,$8)", e.Id, e.Extractor, e.File, e.Line, e.Column, e.FileSha256, e.Quality);
        foreach (var n in map.Nodes)
        {
            Add("INSERT INTO fm_nodes VALUES ($1,$2,$3,$4,$5)", n.Id, n.Kind.ToString(), n.Name, new Json(Metadata(n.Metadata)));
            foreach (var e in n.Evidence) Add("INSERT INTO fm_node_evidence VALUES ($1,$2,$3)", n.Id, e);
        }
        foreach (var e in map.Edges) Add("INSERT INTO fm_edges VALUES ($1,$2,$3,$4,$5)", e.From, e.To, e.Kind.ToString(), e.Certainty.ToString());
        foreach (var (feature, support) in map.Features.Select(f => (f.Feature, f.StepEvidence)))
        {
            Add("INSERT INTO fm_features VALUES ($1,$2,$3)", feature.Id, feature.Title);
            foreach (var alias in feature.Aliases.Append(feature.Title).Distinct(StringComparer.Ordinal)) Add("INSERT INTO fm_feature_aliases VALUES ($1,$2,$3,$4)", feature.Id, alias, TextMatch.Stems(alias).ToArray());
            foreach (var (step, i) in feature.Steps.Select((s, i) => (s, i)))
            {
                Add("INSERT INTO fm_steps VALUES ($1,$2,$3,$4,$5,$6)", feature.Id, i, step.Id, NodeIds.Target(step.Target.Scope, step.Target.Id), step.Status.ToString());
                foreach (var e in support[step.Id]) Add("INSERT INTO fm_step_evidence VALUES ($1,$2,$3,$4)", feature.Id, step.Id, e);
            }
        }
        await batch.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    /// <summary>
    /// Convierte un snapshot en el vigente de su build. Rechaza mapas con contradicciones y mapas de otra huella para una versión ya publicada,
    /// salvo que se pida sustituirla.
    /// </summary>
    public async Task PublishAsync(Guid snapshot, bool replaceDifferentBuild = false, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PublishCoreAsync(connection, snapshot, replaceDifferentBuild, false, null, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Actualiza el mapa dentro de la transacción del editor. Un valor previo nulo exige
    /// que todavía no haya publicación. El editor confirma o revierte la transacción completa.</summary>
    public static Task PublishInTransactionAsync(NpgsqlTransaction transaction, Guid snapshot,
        Guid? expectedPrevious, CancellationToken ct = default)
    {
        var connection = transaction.Connection ?? throw new InvalidOperationException("An active transaction is required.");
        return PublishCoreAsync(connection, snapshot, false, true, expectedPrevious, ct);
    }

    private static async Task PublishCoreAsync(NpgsqlConnection connection, Guid snapshot, bool replaceDifferentBuild,
        bool comparePrevious, Guid? expectedPrevious, CancellationToken ct)
    {
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(7203115)", ct);
        var map = await ReadAsync(connection, "SELECT document::text FROM fm_snapshots WHERE snapshot_id = $1", ct, snapshot) ?? throw new InvalidOperationException("Unknown snapshot.");
        if (map.Problems.Count > 0) throw new InvalidOperationException("The map has unresolved problems: " + map.Problems[0]);
        if (comparePrevious)
        {
            await using var pointer = new NpgsqlCommand("SELECT snapshot_id FROM fm_published WHERE app_id=$1 AND app_version=$2 FOR UPDATE", connection);
            pointer.Parameters.AddWithValue(map.Build.AppId);
            pointer.Parameters.AddWithValue(map.Build.AppVersion);
            if ((Guid?)await pointer.ExecuteScalarAsync(ct) != expectedPrevious)
                throw new InvalidOperationException("The published map changed. Review the current edition before publishing.");
        }
        var current = await ReadAsync(connection, "SELECT s.document::text FROM fm_published p JOIN fm_snapshots s USING (snapshot_id) WHERE p.app_id = $1 AND p.app_version = $2", ct, map.Build.AppId, map.Build.AppVersion);
        if (current is not null && current.Build.Fingerprint != map.Build.Fingerprint && !replaceDifferentBuild)
            throw new InvalidOperationException($"{map.Build.AppVersion} is already published for a different build.");
        await RunAsync(connection, "UPDATE fm_snapshots SET status = 'superseded' WHERE status = 'published' AND app_id = $1 AND app_version = $2", ct, map.Build.AppId, map.Build.AppVersion);
        await RunAsync(connection, "UPDATE fm_snapshots SET status = 'published' WHERE snapshot_id = $1", ct, snapshot);
        await RunAsync(connection, "INSERT INTO fm_published VALUES ($1,$2,$3) ON CONFLICT (app_id, app_version) DO UPDATE SET snapshot_id = excluded.snapshot_id", ct, map.Build.AppId, map.Build.AppVersion, snapshot);
    }

    /// <summary>Comprueba el origen de cada paso del snapshot solicitado, incluso antes de su publicación.</summary>
    public async Task<GuideCatalog> CompileCatalogAsync(Guid snapshot, string locale, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var map = await ReadAsync(connection, "SELECT document::text FROM fm_snapshots WHERE snapshot_id = $1", ct, snapshot)
            ?? throw new InvalidOperationException("Unknown snapshot.");
        await using var command = new NpgsqlCommand("SELECT feature_id, step_id, target_node FROM fm_steps WHERE snapshot_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = snapshot });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var keys = new HashSet<(string, string, string)>();
        while (await reader.ReadAsync(ct)) keys.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return GuideCatalogCompiler.Compile(map, snapshot.ToString("D"), locale, keys);
    }

    private static string Metadata(IReadOnlyDictionary<string, string> metadata)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in metadata) writer.WriteString(key, value);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private sealed record Json(string Text);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<MapDocument?> ReadAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        return await command.ExecuteScalarAsync(ct) is string json ? MapSerializer.Read(json) : null;
    }
}
