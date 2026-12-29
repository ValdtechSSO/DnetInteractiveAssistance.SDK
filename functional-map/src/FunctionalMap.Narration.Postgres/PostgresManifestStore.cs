using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using Npgsql;

namespace FunctionalMap.Postgres;

/// <summary>Manifiesto independiente de fm_published. Una transacción sustituye las selecciones de todos los idiomas.</summary>
public sealed class PostgresManifestStore(NpgsqlDataSource database) : IManifestStore
{
    /// <summary>Activa las tablas opcionales después de migrar el mapa funcional.</summary>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        using var resource = new StreamReader(typeof(PostgresManifestStore).Assembly.GetManifestResourceStream("narration.sql")!);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7203116); " + await resource.ReadToEndAsync(ct), connection);
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Prepara una edición con su propio intérprete antes de activar el snapshot.</summary>
    public async ValueTask<GuideEdition> PrepareAsync(Guid snapshot, GuideDeployment deployment, string textRevision,
        IReadOnlyDictionary<string, string> capabilities, Func<IProductKnowledgeProvider, IIntentInterpreter> interpreter,
        string? publicVersion = null, CancellationToken ct = default)
    {
        var pinned = await new PostgresKnowledge(database, capabilities).PinAsync(snapshot, deployment.AppId, deployment.AppVersion,
            deployment.Locale, deployment.ControlsRevision, ct);
        var catalog = await new MapStore(database).CompileCatalogAsync(snapshot, deployment.Locale, ct);
        return new(deployment, textRevision, pinned, interpreter(pinned))
        {
            Snapshot = catalog.Snapshot, Catalog = catalog, PublicMapVersion = publicVersion
        };
    }

    /// <inheritdoc/>
    public async ValueTask ValidateAsync(GuideEdition edition, CancellationToken ct)
    {
        if (edition.Knowledge is not PostgresKnowledge { Snapshot: Guid snapshot } provider || snapshot.ToString("D") != edition.Snapshot ||
            provider.ControlsRevision != edition.Deployment.ControlsRevision || provider.PinnedLocale != edition.Deployment.Locale)
            throw new InvalidOperationException("A pinned PostgreSQL provider is required.");
        var catalog = await new MapStore(database).CompileCatalogAsync(snapshot, edition.Deployment.Locale, ct);
        if (JsonSerializer.Serialize(catalog) != JsonSerializer.Serialize(edition.Catalog))
            throw new InvalidOperationException("Catalog does not match the stored snapshot.");
    }

    /// <inheritdoc/>
    public async ValueTask<PublicationState?> LoadAsync(NarrationScope scope, CancellationToken ct)
    {
        await using var command = database.CreateCommand(
            "SELECT document::text FROM fm_narration_manifests WHERE tenant_id = $1 AND app_id = $2");
        command.Parameters.Add(new() { Value = scope.TenantId });
        command.Parameters.Add(new() { Value = scope.AppId });
        return await command.ExecuteScalarAsync(ct) is string json
            ? JsonSerializer.Deserialize<PublicationState>(json) ?? throw new InvalidDataException("Empty manifest.") : null;
    }

    /// <inheritdoc/>
    public async ValueTask CommitAsync(Guid expected, PublicationState state, CancellationToken ct)
    {
        var scope = state.Scope;
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var sql = expected == Guid.Empty
            ? "INSERT INTO fm_narration_manifests VALUES ($1,$2,$3,$4::jsonb) ON CONFLICT DO NOTHING"
            : "UPDATE fm_narration_manifests SET revision=$3, document=$4::jsonb WHERE tenant_id=$1 AND app_id=$2 AND revision=$5";
        await using var change = new NpgsqlCommand(sql, connection);
        change.Parameters.Add(new() { Value = scope.TenantId });
        change.Parameters.Add(new() { Value = scope.AppId });
        change.Parameters.Add(new() { Value = state.Revision });
        change.Parameters.Add(new() { Value = JsonSerializer.Serialize(state) });
        if (expected != Guid.Empty) change.Parameters.Add(new() { Value = expected });
        if (await change.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Stale PostgreSQL publication.");

        await using var batch = new NpgsqlBatch(connection, tx);
        void Add(string statement, params object?[] values)
        {
            var command = new NpgsqlBatchCommand(statement);
            foreach (var value in values) command.Parameters.Add(new() { Value = value ?? DBNull.Value });
            batch.BatchCommands.Add(command);
        }

        Add("DELETE FROM fm_guide_editions WHERE tenant_id=$1 AND app_id=$2", scope.TenantId, scope.AppId);
        Add("DELETE FROM fm_audio_assets WHERE tenant_id=$1 AND app_id=$2", scope.TenantId, scope.AppId);
        var assets = new HashSet<ClipKey>();
        foreach (var build in state.Builds)
        foreach (var current in new[] { true, false })
        foreach (var manifest in current ? build.Current : build.Previous)
        {
            var id = Guid.NewGuid();
            var d = manifest.Deployment;
            var snapshot = Guid.Parse(manifest.Snapshot);
            if (d.TenantId != scope.TenantId || d.AppId != scope.AppId || d.AppVersion != build.AppVersion)
                throw new InvalidDataException("Wrong deployment.");
            Add("INSERT INTO fm_guide_editions VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",
                id, scope.TenantId, scope.AppId, build.AppVersion, d.Locale, snapshot, manifest.TextRevision,
                d.ControlsRevision, manifest.PublicMapVersion, manifest.MediaRevision, current);
            foreach (var link in manifest.Links)
            {
                var asset = link.Asset;
                var selection = link.Approval;
                if (asset.Key.Scope != scope || selection.Scope != scope || selection.Snapshot != manifest.Snapshot ||
                    selection.Locale != d.Locale) throw new InvalidDataException("Invalid narration scope.");
                if (assets.Add(asset.Key))
                    Add("INSERT INTO fm_audio_assets VALUES ($1,$2,$3,$4::jsonb)", scope.TenantId, scope.AppId,
                        asset.Key.Fingerprint, JsonSerializer.Serialize(asset));
                Add("INSERT INTO fm_step_narrations VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10::jsonb,$11)",
                    id, scope.TenantId, scope.AppId, snapshot, selection.FeatureId, selection.StepId, selection.WithPurpose,
                    selection.Optional, link.TextSha256, JsonSerializer.Serialize(selection), asset.Key.Fingerprint);
            }
        }
        await batch.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
