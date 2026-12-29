using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Narration;

/// <summary>Una referencia editorial. Dos pasos que comparten audio conservan claves de revisión distintas.</summary>
public sealed record NarrationReviewItem(string Key, string Locale, string Kind, string FeatureId, string? StepId,
    bool WithPurpose, bool Optional, string? Text, ClipInfo? Asset);

/// <summary>Dictamen por referencia. La integración autentica al revisor de cada idioma.</summary>
public sealed record NarrationDecision(string Key, string Decision, string Note, string Reviewer, DateTimeOffset ReviewedAt);

/// <summary>Balance de la revisión. El coste comprometido incluye intentos potencialmente facturables.</summary>
public sealed record NarrationReviewSummary(GuideDeployment Deployment, string Snapshot, string Revision,
    string CatalogHash, bool Strict, LocaleCoverage Coverage, LocaleEstimate Estimate, decimal CommittedCost,
    int Approved, int TextOnly, int Corrections);

/// <summary>Expediente privado para archivar junto con la revisión de publicación resultante.</summary>
public sealed record NarrationReviewReport(Guid BaseRevision, ImmutableArray<NarrationReviewSummary> Locales,
    ImmutableArray<NarrationReviewItem> Items, ImmutableArray<NarrationDecision> Decisions);

/// <summary>Edición privada pendiente de escucha. Mantener abierta mientras se necesiten los objetos de revisión.</summary>
public sealed class NarrationReview : IAsyncDisposable
{
    internal NarrationBatch Batch { get; }
    internal IReadOnlyDictionary<ClipKey, ClipInfo> Results { get; }
    internal Dictionary<string, PreparedNarration> AudioPlans { get; }

    /// <summary>Inventario completo con cierres, variantes y exclusiones explícitas.</summary>
    public ImmutableArray<NarrationReviewItem> Items { get; }

    internal NarrationReview(NarrationBatch batch, IReadOnlyDictionary<ClipKey, ClipInfo> results)
    {
        Batch = batch;
        Results = results;
        var items = ImmutableArray.CreateBuilder<NarrationReviewItem>();
        var index = batch.Variants.ToDictionary(v => (v.Locale, v.FeatureId, v.StepId, v.WithPurpose, v.Optional));
        foreach (var edition in batch.Editions)
        {
            var guide = edition.Guide;
            var catalog = guide.Catalog!;
            var locale = catalog.Locale;
            foreach (var v in catalog.Variants)
                Add("step", v.Source.FeatureId, v.Source.StepId, v.WithPurpose, v.Optional, v.Text);
            foreach (var closing in catalog.Closings)
                Add("closing", closing.Key, null, false, false, closing.Value);
            foreach (var source in catalog.Unverified)
                Add("unverified", source.FeatureId, source.StepId, false, false, null);
            foreach (var id in edition.DynamicMessages)
                Add("dynamic", id, null, false, false, null);

            void Add(string kind, string feature, string? step, bool purpose, bool optional, string? text)
            {
                ClipInfo? asset = null;
                if ((kind is "step" or "closing") && index[(locale, feature, step, purpose, optional)].Key is { } key)
                    asset = results[key];
                var item = new NarrationReviewItem("", locale, kind, feature, step, purpose, optional, text, asset);
                var identity = NarrationPublisher.Hash(new
                {
                    Schema = "review/1", guide.Deployment, guide.Snapshot, guide.Revision, catalog.CompositionVersion, item
                });
                items.Add(item with { Key = identity });
            }
        }
        Items = items.ToImmutable();
        if (Items.DistinctBy(x => x.Key).Count() != Items.Length)
            throw new InvalidOperationException("Duplicate review items.");
        var plans = batch.Selections.DistinctBy(p => p.Key).ToDictionary(p => p.Key);
        AudioPlans = Items.Where(i => i.Asset is not null).ToDictionary(i => i.Key, i => plans[i.Asset!.Key]);
    }

    /// <summary>Recoge todas las decisiones, incluidas las correcciones que impiden activar el lote.</summary>
    public NarrationReviewReport Report(IEnumerable<NarrationDecision> decisions)
    {
        var answers = decisions.ToImmutableArray();
        Validate(Items, answers, false);
        var byKey = answers.ToDictionary(d => d.Key);
        var summaries = Batch.Editions.Select(e =>
        {
            var guide = e.Guide;
            var locale = guide.Deployment.Locale;
            var votes = Items.Where(i => i.Locale == locale).Select(i => byKey[i.Key].Decision).ToArray();
            return new NarrationReviewSummary(guide.Deployment, guide.Snapshot, guide.Revision,
                Batch.CatalogHashes[locale], e.Strict, Batch.Coverage.Single(c => c.Locale == locale),
                Batch.Estimates.Single(c => c.Locale == locale), Batch.CommittedByLocale.GetValueOrDefault(locale),
                votes.Count(v => v == "Approved"), votes.Count(v => v == "TextOnly"), votes.Count(v => v == "Correct"));
        });
        return new(Batch.Expected, [.. summaries], Items, answers);
    }

    /// <summary>Lee exclusivamente el audio privado de esta referencia y verifica los bytes de la escucha.</summary>
    public Task<StoredClip> ReadAsync(string key, CancellationToken ct = default) =>
        Batch.Owner.ReadReviewAsync(this, key, ct);

    private sealed record Answer(string Key, string Decision, string Note);

    /// <summary>Importa una hoja de un idioma. Identidad y fecha proceden del servidor, nunca del formulario.</summary>
    public ImmutableArray<NarrationDecision> Import(string locale, ReadOnlySpan<byte> json, string reviewer, DateTimeOffset received)
    {
        var answers = JsonSerializer.Deserialize<Answer[]>(json, new JsonSerializerOptions
        {
            AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 4
        });
        if (answers is null || answers.Length == 0 || answers.Any(a => a is null))
            throw new InvalidDataException("Empty review.");
        var decisions = answers.Select(a => new NarrationDecision(a.Key, a.Decision, a.Note, reviewer, received)).ToImmutableArray();
        Validate(Items.Where(i => i.Locale == locale), decisions, false);
        return decisions;
    }

    internal static void Validate(IEnumerable<NarrationReviewItem> items, IEnumerable<NarrationDecision> decisions, bool publish)
    {
        var remaining = items.ToDictionary(i => i.Key);
        foreach (var decision in decisions)
        {
            if (decision is null || string.IsNullOrEmpty(decision.Key) || !remaining.Remove(decision.Key, out var item) ||
                string.IsNullOrWhiteSpace(decision.Reviewer) || decision.ReviewedAt == default ||
                string.IsNullOrWhiteSpace(decision.Note) || decision.Note.Length > 2000 ||
                (decision.Decision != (item.Asset is null ? "TextOnly" : "Approved") &&
                    (publish || decision.Decision != "Correct")))
                throw new InvalidOperationException("Invalid, duplicate, stale or unresolved review.");
        }
        if (remaining.Count != 0) throw new InvalidOperationException("Incomplete review.");
    }

    /// <summary>Exporta una copia privada para un idioma. El operador elimina la carpeta al terminar la revisión.</summary>
    public async Task ExportAsync(string locale, string privateDirectory, CancellationToken ct = default)
    {
        var items = Items.Where(i => i.Locale == locale).ToArray();
        if (items.Length == 0) throw new InvalidOperationException("Missing locale in review.");
        var folder = Path.GetFullPath(privateDirectory);
        if (Directory.Exists(folder)) throw new IOException("Use a new private review directory.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var row in items.Where(i => i.Asset is not null).DistinctBy(i => i.Asset!.Sha256))
        {
            var clip = await ReadAsync(row.Key, ct);
            await WriteAsync(row.Asset!.Sha256 + ".mp3", clip.Audio.AsMemory());
        }
        var assembly = typeof(NarrationReview).Assembly;
        using var resource = assembly.GetManifestResourceStream("NarrationReview.html")
            ?? throw new InvalidOperationException("Missing review template.");
        using var reader = new StreamReader(resource);
        var template = await reader.ReadToEndAsync(ct);
        var guide = Batch.Editions.Single(e => e.Guide.Deployment.Locale == locale).Guide;
        var inventory = JsonSerializer.Serialize(new
        {
            Locale = locale, guide.Deployment.AppId, guide.Deployment.AppVersion, guide.Revision,
            Estimate = Batch.Estimates.Single(e => e.Locale == locale), Items = items
        });
        await WriteAsync("index.html", System.Text.Encoding.UTF8.GetBytes(template.Replace("/*INVENTORY*/", inventory)));

        async Task WriteAsync(string name, ReadOnlyMemory<byte> data)
        {
            await using var target = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await target.WriteAsync(data, ct);
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => Batch.Owner.CloseReviewAsync(this);
}
