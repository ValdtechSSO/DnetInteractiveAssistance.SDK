using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Narration;

/// <summary>Coordinador de un ámbito. Compartir la instancia entre todos los trabajos, sesiones y tareas de limpieza.</summary>
public sealed partial class NarrationPublisher
{
    private readonly NarrationGenerator generator;
    private readonly IClipRepository clips;
    private readonly IManifestStore? store;
    private readonly PublicationResources resources;
    private readonly GenerationPolicy policy;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim jobs = new(1, 1);
    private readonly Lock gate = new();
    private readonly Dictionary<NarrationManifest, int> sessions = [];
    private readonly Dictionary<Guid, DateTimeOffset> orphaned = [];
    private PublicationState state;
    private Dictionary<NarrationManifest, GuideEdition> guides = [];

    private NarrationPublisher(NarrationGenerator generator, GenerationPolicy policy, PublicationResources resources,
        IManifestStore? store, TimeProvider clock)
    {
        this.generator = generator;
        this.policy = policy;
        this.resources = resources;
        this.store = store;
        this.clock = clock;
        clips = generator.writer as IClipRepository ?? throw new ArgumentException("Managed clip repository required.");
        state = new(generator.scope, Guid.Empty, [], []);
    }

    /// <summary>Abre las ediciones persistidas sin consultar audio. El generador y el almacén deben pertenecer al mismo ámbito.</summary>
    public static async Task<NarrationPublisher> OpenAsync(NarrationGenerator generator, GenerationPolicy policy,
        PublicationResources? resources = null, IManifestStore? store = null, TimeProvider? clock = null, CancellationToken ct = default)
    {
        if (policy.Parallelism < 1 || policy.Retries is < 0 or > 5 || policy.QuotaBytes <= 0 ||
            (generator.Budget is not null && policy.Retries != 0))
            throw new ArgumentOutOfRangeException(nameof(policy));
        store ??= generator.writer as IManifestStore;
        var publisher = new NarrationPublisher(generator, policy, resources ?? new(), store, clock ?? TimeProvider.System);
        if (store is not null && await store.LoadAsync(generator.scope, ct) is { } saved)
        {
            if (saved.Scope != generator.scope) throw new InvalidDataException("Incorrect publication scope.");
            var resolve = publisher.resources.Resolve ?? throw new InvalidOperationException("Missing guide resolver.");
            foreach (var manifest in All(saved))
            {
                var guide = await resolve(manifest, ct);
                await publisher.ValidateGuideAsync(guide, manifest, false, ct);
                publisher.guides.Add(manifest, guide);
            }
            publisher.state = saved;
        }
        if (publisher.clips is DirectoryClipStore directory) directory.AttachPublisher(generator.scope);
        return publisher;
    }

    private static IEnumerable<NarrationManifest> All(PublicationState state) =>
        state.Builds.SelectMany(b => b.Current.Concat(b.Previous));

    /// <summary>Último estado confirmado. Se usa para condicionar reversiones y auditar la cobertura.</summary>
    public PublicationState State { get { lock (gate) return state; } }

    /// <summary>Resuelve la versión externa de este build sin conceder una sesión de consumidor.</summary>
    public PublicGuideVersion? PublicVersion(string tenant, string appVersion)
    {
        var current = State;
        if (tenant != current.Scope.TenantId) return null;
        var manifest = current.Builds.SingleOrDefault(b => b.AppVersion == appVersion)?.Current
            .SingleOrDefault(m => m.Deployment.Locale == "es-ES");
        return manifest?.PublicMapVersion is { } version ?
            new(manifest.Deployment, manifest.Snapshot, manifest.TextRevision, version) : null;
    }

    /// <summary>Selección de coste constante respecto al número de clips. La apertura no consulta el almacén.</summary>
    public GuidePublication Publication(GuideDeployment deployment) => new(deployment, (requested, ct) =>
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var manifest = state.Builds.SingleOrDefault(b => b.AppVersion == requested.AppVersion)?.Current
                .SingleOrDefault(m => m.Deployment == requested);
            if (manifest is null) return ValueTask.FromResult<GuideEdition?>(null);
            sessions[manifest] = sessions.GetValueOrDefault(manifest) + 1;
            return ValueTask.FromResult<GuideEdition?>(guides[manifest] with
            {
                MediaRevision = manifest.MediaRevision, Reservation = new Lease(this, manifest)
            });
        }
    });

    private sealed class Lease(NarrationPublisher owner, NarrationManifest manifest) : IAsyncDisposable
    {
        private bool disposed;
        internal NarrationManifest? Active { get { lock (owner.gate) return disposed ? null : manifest; } }
        public ValueTask DisposeAsync()
        {
            lock (owner.gate)
            {
                if (!disposed && --owner.sessions[manifest] == 0) owner.sessions.Remove(manifest);
                disposed = true;
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Resuelve una referencia privada en la reserva de la sesión, incluso después de una reversión.</summary>
    public static NarrationLink? ResolveLink(GuideAttempt attempt)
    {
        if (attempt.Edition.Reservation is not Lease { Active: { } active } || active.MediaRevision != attempt.Edition.MediaRevision)
            return null;
        var matches = active.Links.Where(l => l.Approval.FeatureId == attempt.Feature && l.Approval.StepId == attempt.Step &&
            l.Approval.Text == attempt.Text && l.Approval.Snapshot == active.Snapshot && l.Approval.Locale == active.Deployment.Locale)
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string SearchVersion(GuideEdition guide) => (guide.Profile ?? SearchProfile.For(guide.Deployment.Locale)).Version;

    private async Task ValidateGuideAsync(GuideEdition guide, NarrationManifest? manifest, bool controls, CancellationToken ct)
    {
        var d = guide.Deployment;
        if (d.TenantId != generator.scope.TenantId || d.AppId != generator.scope.AppId || string.IsNullOrWhiteSpace(d.AppVersion) ||
            string.IsNullOrWhiteSpace(guide.Revision) || guide.Reservation is not null || guide.Catalog is not { } catalog ||
            catalog.Locale != d.Locale || guide.Snapshot != catalog.Snapshot ||
            !await guide.Knowledge.IsAvailableAsync(d.AppId, d.AppVersion, ct))
            throw new InvalidOperationException("Guide is unavailable or incompatible.");
        if (store is not null) await store.ValidateAsync(guide, ct);

        if (manifest is not null && (manifest.Deployment != d || guide.Snapshot != manifest.Snapshot ||
            manifest.TextRevision != guide.Revision || manifest.SearchVersion != SearchVersion(guide) ||
            manifest.CatalogHash != Hash(catalog) || manifest.PublicMapVersion != guide.PublicMapVersion))
            throw new InvalidOperationException("Guide no longer matches the manifest.");

        if (guide.PublicMapVersion is { } version)
        {
            if (d.Locale != "es-ES" || !ProtocolLimits.IsValidId(version) ||
                state.PublicHistory.Any(v => v.MapVersion == version && v.Deployment.AppVersion == d.AppVersion &&
                    v != new PublicGuideVersion(d, guide.Snapshot, guide.Revision, version)))
                throw new InvalidOperationException("Invalid or reassigned public map version.");
            var listing = await guide.Knowledge.ListAsync(new(d.AppId, d.AppVersion, "", new HashSet<string>())
                { Locale = d.Locale, Profile = guide.Profile }, ct);
            if (!listing.Allowed.Concat(listing.Restricted).Any(AssistanceHost.CanProject))
                throw new InvalidOperationException("No compatible procedures for this public map.");
        }
        if (controls && d.ControlsRevision is { } expected)
        {
            var read = resources.ReadControls ?? throw new InvalidOperationException("Missing deployed controls reader.");
            var bytes = await read(d, ct);
            if (bytes.IsEmpty || Convert.ToHexStringLower(SHA256.HashData(bytes.Span)) != expected)
                throw new InvalidDataException("Deployed controls do not match this edition.");
        }
    }

    private async Task CommitAsync(Guid expected, ReleaseSet build, Dictionary<NarrationManifest, GuideEdition> incoming, CancellationToken ct)
    {
        if (expected != state.Revision) throw new InvalidOperationException("Stale publication.");
        var history = state.PublicHistory.ToBuilder();
        var nextGuides = new Dictionary<NarrationManifest, GuideEdition>();
        var next = state with
        {
            Revision = Guid.NewGuid(),
            Builds = [.. state.Builds.Where(b => b.AppVersion != build.AppVersion), build]
        };
        foreach (var manifest in All(next))
        {
            var guide = incoming.TryGetValue(manifest, out var supplied) ? supplied : guides[manifest];
            nextGuides[manifest] = guide;
            if (!build.Current.Contains(manifest)) continue;
            await ValidateGuideAsync(guide, manifest, true, ct);
            if (manifest.PublicMapVersion is { } version)
            {
                var entry = new PublicGuideVersion(manifest.Deployment, manifest.Snapshot, manifest.TextRevision, version);
                if (!history.Contains(entry)) history.Add(entry);
            }
        }
        next = next with { PublicHistory = history.ToImmutable() };
        ct.ThrowIfCancellationRequested();
        if (store is not null) await store.CommitAsync(expected, next, ct);
        lock (gate)
        {
            state = next;
            guides = nextGuides;
        }
        // Un objeto recuperado entre dos barridos vuelve a disfrutar del plazo de gracia completo.
        foreach (var asset in build.Current.SelectMany(m => m.Links))
            if (candidates.Remove(asset.Asset.Key, out var id)) orphaned.Remove(id);
    }

    /// <summary>Restaura la publicación anterior completa tras revalidar sus recursos.</summary>
    public async Task RollbackAsync(string appVersion, Guid expected, CancellationToken ct = default)
    {
        await jobs.WaitAsync(ct);
        try
        {
            var build = state.Builds.Single(b => b.AppVersion == appVersion);
            if (build.Previous.IsEmpty) throw new InvalidOperationException("No rollback release.");
            foreach (var manifest in build.Previous)
                foreach (var link in manifest.Links)
                {
                    var plan = generator.Prepare(guides[manifest].Catalog!, link.Approval);
                    var clip = await clips.ReadAsync(plan.Key, ct);
                    if (clip is null || clip.Info.Sha256 != link.Asset.Sha256 || !await generator.ReusableAsync(clip, plan, ct))
                        throw new InvalidDataException("Rollback asset unavailable.");
                }
            await CommitAsync(expected, build with { Current = build.Previous, Previous = build.Current }, [], ct);
        }
        finally { jobs.Release(); }
    }

    private readonly Dictionary<ClipKey, Guid> candidates = [];

    /// <summary>Simula por defecto. Un objeto debe seguir libre en otro barrido tras el plazo de gracia.</summary>
    public async Task<CleanupReport> CleanupAsync(bool apply = false, TimeSpan? grace = null, CancellationToken ct = default)
    {
        var delay = grace ?? TimeSpan.FromHours(24);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        await jobs.WaitAsync(ct);
        try
        {
            var inventory = await clips.ListAsync(state.Scope, ct);
            HashSet<ClipKey> live;
            lock (gate) live = All(state).Concat(sessions.Keys).SelectMany(m => m.Links).Select(l => l.Asset.Key).ToHashSet();
            foreach (var review in reviews) live.UnionWith(review.Results.Keys);
            int found = 0, removed = 0;
            long bytes = 0;
            var now = clock.GetUtcNow();
            foreach (var item in inventory)
            {
                if (live.Contains(item.Key) || item.References > 0)
                {
                    orphaned.Remove(item.Generation);
                    candidates.Remove(item.Key);
                    continue;
                }
                found++;
                bytes += item.ByteCount;
                candidates[item.Key] = item.Generation;
                if (orphaned.TryAdd(item.Generation, now) || !apply || now - orphaned[item.Generation] < delay) continue;
                if (await clips.TryRetireAsync(item, ct))
                {
                    removed++;
                    candidates.Remove(item.Key);
                    orphaned.Remove(item.Generation);
                }
            }
            return new(found, bytes, removed);
        }
        finally { jobs.Release(); }
    }
}
