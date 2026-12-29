using System.Collections.Concurrent;
using System.Collections.Immutable;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Narration;

public sealed partial class NarrationPublisher
{
    private static IEnumerable<PreparedNarration> Unique(ImmutableArray<PreparedNarration> selections) =>
        selections.GroupBy(p => p.Key).Select(g => g.FirstOrDefault(p => p.Approval.Policy == CuePolicy.Required) ?? g.First());

    private async Task<StoredClip?> ExistingAsync(PreparedNarration plan, CancellationToken ct)
    {
        try
        {
            var clip = await clips.ReadAsync(plan.Key, ct);
            if (clip is not null && await generator.ReusableAsync(clip, plan, ct)) return clip;
        }
        catch (InvalidDataException) { /* La simulación incluye la reparación sin modificar el original. */ }
        return null;
    }

    /// <summary>Comprueba todas las regiones de un build, descuenta activos válidos y cotiza solo las huellas pendientes.</summary>
    public async Task<NarrationBatch> SimulateAsync(IEnumerable<NarrationEdition> editions, CancellationToken ct = default)
    {
        var items = editions.ToImmutableArray();
        if (items.IsEmpty || items.Select(e => e.Guide.Deployment.AppVersion).Distinct().Count() != 1 ||
            items.Select(e => e.Guide.Deployment.Locale).Distinct().Count() != items.Length)
            throw new InvalidOperationException("Expected one build and distinct locales.");
        if (!policy.RequiredLocales.IsSubsetOf(items.Where(e => e.Strict).Select(e => e.Guide.Deployment.Locale)))
            throw new InvalidOperationException("Missing mandatory locale.");
        await jobs.WaitAsync(ct);
        try
        {
            var selected = ImmutableArray.CreateBuilder<PreparedNarration>();
            var coverage = ImmutableArray.CreateBuilder<LocaleCoverage>();
            foreach (var item in items)
            {
                await ValidateGuideAsync(item.Guide, null, true, ct);
                var catalog = item.Guide.Catalog!;
                if (item.DynamicMessages.IsDefault || item.DynamicMessages.Any(string.IsNullOrWhiteSpace) ||
                    item.DynamicMessages.Distinct(StringComparer.Ordinal).Count() != item.DynamicMessages.Length)
                    throw new InvalidOperationException("Invalid dynamic message inventory.");
                int total = catalog.Variants.Count + catalog.Closings.Count;
                if (item.Strict && (item.Approvals.Length != total || catalog.Unverified.Count > 0))
                    throw new InvalidOperationException("Incomplete mandatory coverage.");
                if (item.Approvals.DistinctBy(a => (a.FeatureId, a.StepId, a.WithPurpose, a.Optional)).Count() != item.Approvals.Length)
                    throw new InvalidOperationException("Duplicate selection.");
                coverage.Add(new(catalog.Locale, total, item.Approvals.Length, catalog.Unverified.Count));
                foreach (var approval in item.Approvals)
                    selected.Add(generator.Prepare(catalog, approval, item.Guide.Deployment.AppVersion));
            }
            var selections = selected.ToImmutable();
            var pending = ImmutableDictionary.CreateBuilder<ClipKey, decimal>();
            foreach (var plan in Unique(selections))
            {
                if (await ExistingAsync(plan, ct) is not null) continue;
                var quote = generator.Budget is null ? policy.Quote(plan.Request) : generator.AuthorizedQuote(plan).Cost;
                if (quote < 0) throw new InvalidOperationException("Invalid quote.");
                pending.Add(plan.Key, quote);
            }
            return new(this, state.Revision, items, selections, coverage.ToImmutable(), pending.ToImmutable(), policy.Retries + 1);
        }
        finally { jobs.Release(); }
    }

    /// <summary>Ejecuta una simulación autorizada una sola vez. Un fallo conserva la edición activa y los objetos ya verificados.</summary>
    public async Task<PublicationState> PublishAsync(NarrationBatch batch, decimal budget = 0, CancellationToken ct = default)
    {
        if (policy.RequireReview || generator.Budget is not null || batch.Selections.Any(s => s.Provider is GoogleCloudSpeech or OpenAIRealtimeSpeech))
            throw new InvalidOperationException("Stage and review this edition before publication.");
        await jobs.WaitAsync(ct);
        try
        {
            var results = await PrepareBatchAsync(batch, budget, ct);
            return await ActivateAsync(batch, results, ct);
        }
        finally { jobs.Release(); }
    }

    private async Task<IReadOnlyDictionary<ClipKey, ClipInfo>> PrepareBatchAsync(NarrationBatch batch, decimal budget,
        CancellationToken ct)
    {
        if (batch.Owner != this || budget < batch.MaxCost) throw new InvalidOperationException("Wrong publisher or insufficient budget.");
        if (batch.Started || state.Revision != batch.Expected) throw new InvalidOperationException("Re-simulate stale or consumed batch.");
        VerifyCatalogs(batch);
        foreach (var item in batch.Editions) await ValidateGuideAsync(item.Guide, null, true, ct);
        batch.Started = true;
        var inventory = (await clips.ListAsync(state.Scope, ct)).ToDictionary(i => i.Key);
        var results = new ConcurrentDictionary<ClipKey, ClipInfo>();
        var missing = new List<PreparedNarration>();
        foreach (var plan in Unique(batch.Selections))
        {
            if (await ExistingAsync(plan, ct) is { } stored) results[plan.Key] = stored.Info;
            else if (batch.Pending.ContainsKey(plan.Key)) missing.Add(plan);
            else throw new InvalidOperationException("An asset changed after simulation.");
        }
        long used = inventory.Values.Sum(i => (long)i.ByteCount);
        long reserve = missing.Sum(p => (long)generator.maxClipBytes - (inventory.GetValueOrDefault(p.Key)?.ByteCount ?? 0));
        if (used + reserve > policy.QuotaBytes && missing.Count > 0)
            throw new InvalidOperationException("Insufficient storage quota.");

        await Parallel.ForEachAsync(missing, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = policy.Parallelism },
            async (plan, token) =>
            {
                results[plan.Key] = await GenerateWithRetryAsync(batch, plan, token);
            });
        return results;
    }

    private async Task<PublicationState> ActivateAsync(NarrationBatch batch, IReadOnlyDictionary<ClipKey, ClipInfo> results,
        CancellationToken ct)
    {
        var current = ImmutableArray.CreateBuilder<NarrationManifest>();
        var incoming = new Dictionary<NarrationManifest, GuideEdition>();
        foreach (var edition in batch.Editions.OrderBy(e => e.Guide.Deployment.Locale, StringComparer.Ordinal))
        {
            var guide = edition.Guide;
            var links = batch.Selections.Where(p => p.Approval.Locale == guide.Deployment.Locale)
                .OrderBy(p => p.Approval.FeatureId, StringComparer.Ordinal).ThenBy(p => p.Approval.StepId, StringComparer.Ordinal)
                .ThenBy(p => p.Approval.WithPurpose).Select(p => new NarrationLink(p.Approval, p.TextSha256, results[p.Key]))
                .ToImmutableArray();
            var manifest = new NarrationManifest(guide.Deployment, guide.Snapshot, guide.Revision, batch.CatalogHashes[guide.Deployment.Locale],
                SearchVersion(guide), guide.PublicMapVersion, links.IsEmpty ? null : Hash(links), links);
            current.Add(manifest);
            incoming.Add(manifest, guide);
        }
        var appVersion = current[0].Deployment.AppVersion;
        var previous = state.Builds.SingleOrDefault(b => b.AppVersion == appVersion)?.Current ?? [];
        var updated = current.ToImmutable();
        if (Hash(updated) == Hash(previous)) return state;
        await CommitAsync(batch.Expected, new(appVersion, updated, previous), incoming, ct);
        return state;
    }

    private async Task<ClipInfo> GenerateWithRetryAsync(NarrationBatch batch, PreparedNarration plan, CancellationToken ct)
    {
        void OnReserved()
        {
            lock (gate)
            {
                batch.Calls++;
                batch.Uncertain++;
                batch.CommittedCost += batch.Pending[plan.Key];
                var locale = plan.Approval.Locale;
                batch.CommittedByLocale[locale] = batch.CommittedByLocale.GetValueOrDefault(locale) + batch.Pending[plan.Key];
            }
        }
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = await generator.GenerateAsync(plan, OnReserved, ct);
                lock (gate) batch.Uncertain--;
                return info;
            }
            catch (TransientSynthesisException) when (attempt < policy.Retries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 << attempt), clock, ct);
            }
        }
    }
}
