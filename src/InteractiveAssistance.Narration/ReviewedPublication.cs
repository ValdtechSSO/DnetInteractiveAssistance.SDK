namespace InteractiveAssistance.Narration;

public sealed partial class NarrationPublisher
{
    // Serializado por jobs junto con la publicación y la limpieza. Nunca se mantiene el semáforo durante la escucha.
    private readonly HashSet<NarrationReview> reviews = [];

    /// <summary>Genera solo las diferencias y reserva la edición sin hacerla visible a las sesiones.</summary>
    public async Task<NarrationReview> StageAsync(NarrationBatch batch, decimal budget = 0, CancellationToken ct = default)
    {
        await jobs.WaitAsync(ct);
        try
        {
            var results = await PrepareBatchAsync(batch, budget, ct);
            VerifyCatalogs(batch);
            var review = new NarrationReview(batch, results);
            reviews.Add(review);
            return review;
        }
        finally { jobs.Release(); }
    }

    private static void VerifyCatalogs(NarrationBatch batch)
    {
        foreach (var edition in batch.Editions)
            if (batch.CatalogHashes[edition.Guide.Deployment.Locale] != Hash(edition.Guide.Catalog!))
                throw new InvalidOperationException("Catalog changed since simulation.");
    }

    private void CheckReview(NarrationReview review)
    {
        if (!reviews.Contains(review) || review.Batch.Expected != state.Revision)
            throw new InvalidOperationException("Closed, foreign or stale review.");
    }

    internal async Task<StoredClip> ReadReviewAsync(NarrationReview review, string key, CancellationToken ct)
    {
        await jobs.WaitAsync(ct);
        try
        {
            CheckReview(review);
            if (!review.AudioPlans.TryGetValue(key, out var plan))
                throw new InvalidOperationException("No clip for this item.");
            return await VerifiedClipAsync(plan, review.Results[plan.Key], ct);
        }
        finally { jobs.Release(); }
    }

    private async Task<StoredClip> VerifiedClipAsync(PreparedNarration plan, ClipInfo asset, CancellationToken ct)
    {
        var stored = await ExistingAsync(plan, ct);
        if (stored is null || Hash(stored.Info) != Hash(asset))
            throw new InvalidDataException("Review clip missing or changed.");
        return stored;
    }

    /// <summary>Activa todas las regiones en una operación sin sintetizar. Exige evidencia por cada referencia.</summary>
    public async Task<PublicationState> PublishReviewedAsync(NarrationReview review,
        IEnumerable<NarrationDecision> decisions, CancellationToken ct = default)
    {
        NarrationReview.Validate(review.Items, decisions, true);
        await jobs.WaitAsync(ct);
        try
        {
            CheckReview(review);
            VerifyCatalogs(review.Batch);
            foreach (var plan in Unique(review.Batch.Selections))
                await VerifiedClipAsync(plan, review.Results[plan.Key], ct);
            var state = await ActivateAsync(review.Batch, review.Results, ct);
            reviews.Remove(review);
            return state;
        }
        finally { jobs.Release(); }
    }

    internal async ValueTask CloseReviewAsync(NarrationReview review)
    {
        await jobs.WaitAsync();
        try { reviews.Remove(review); }
        finally { jobs.Release(); }
    }
}
