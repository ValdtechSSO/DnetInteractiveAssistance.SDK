using System.Collections.Immutable;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Narration;

/// <summary>Inventario completo de una edición regional. El modo opcional permite omitir variantes sin aprobar.</summary>
public sealed record NarrationEdition(GuideEdition Guide, ImmutableArray<NarrationApproval> Approvals, bool Strict = true)
{
    /// <summary>Identificadores de mensajes dinámicos fuera del catálogo. Nunca incluir sus valores.</summary>
    public ImmutableArray<string> DynamicMessages { get; init; } = [];
}

/// <summary>Correspondencia privada de una variante con el activo comprobado. No incluye datos de sesión.</summary>
public sealed record NarrationLink(NarrationApproval Approval, string TextSha256, ClipInfo Asset);

/// <summary>Selección inmutable por mapa, catálogo y ámbito. Se persiste fuera de la interfaz pública.</summary>
public sealed record NarrationManifest(GuideDeployment Deployment, string Snapshot, string TextRevision,
    string CatalogHash, string SearchVersion, string? PublicMapVersion, string? MediaRevision, ImmutableArray<NarrationLink> Links);

/// <summary>Un cambio atómico de todas las regiones de un build. Conserva una edición para reversión.</summary>
public sealed record ReleaseSet(string AppVersion, ImmutableArray<NarrationManifest> Current, ImmutableArray<NarrationManifest> Previous);

/// <summary>Estado privado del ámbito. La revisión evita que un trabajo atrasado sustituya una publicación posterior.</summary>
public sealed record PublicationState(NarrationScope Scope, Guid Revision, ImmutableArray<ReleaseSet> Builds,
    ImmutableArray<PublicGuideVersion> PublicHistory);

/// <summary>Persistencia opcional del manifiesto. El adaptador compara y sustituye la revisión en una sola operación.</summary>
public interface IManifestStore
{
    /// <summary>Comprueba el vínculo al origen antes de aceptar una edición preparada.</summary>
    ValueTask ValidateAsync(GuideEdition edition, CancellationToken ct) => ValueTask.CompletedTask;
    /// <summary>Lee el estado de todos los builds del ámbito, o null en la primera apertura.</summary>
    ValueTask<PublicationState?> LoadAsync(NarrationScope scope, CancellationToken ct);
    /// <summary>Falla sin escribir si la revisión esperada (Guid.Empty al crear) ya no está activa.</summary>
    ValueTask CommitAsync(Guid expected, PublicationState state, CancellationToken ct);
}

/// <summary>Recursos de la aplicación para validar la versión realmente desplegada y reconstruir ediciones tras un reinicio.</summary>
public sealed record PublicationResources(
    Func<NarrationManifest, CancellationToken, ValueTask<GuideEdition>>? Resolve = null,
    Func<GuideDeployment, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>? ReadControls = null);

/// <summary>Coste máximo por petición para el proveedor elegido y límites del lote.</summary>
public sealed record GenerationPolicy(Func<SpeechRequest, decimal> Quote, long QuotaBytes = 64 * 1024 * 1024,
    int Parallelism = 2, int Retries = 0)
{
    /// <summary>Idiomas que deben aparecer juntos y con cobertura completa en cada publicación de este ámbito.</summary>
    public ImmutableHashSet<string> RequiredLocales { get; init; } = [];
    /// <summary>Exigir revisión incluso sin presupuesto persistente. Siempre obligatoria con MediaBudget.</summary>
    public bool RequireReview { get; init; }
}

/// <summary>Fallo transitorio indicado expresamente por el adaptador de síntesis.</summary>
public sealed class TransientSynthesisException(string message) : IOException(message);

/// <summary>Cobertura por idioma. Los pasos sin evidencia no cuentan como variantes aprobadas.</summary>
public sealed record LocaleCoverage(string Locale, int Static, int Approved, int Unverified);

/// <summary>Estimación por idioma. Una huella compartida entre variantes se contabiliza una sola vez.</summary>
public sealed record LocaleEstimate(string Locale, int Reusable, int Missing, int MaxAttempts, decimal MaxCost);

/// <summary>Resultado de la simulación para una frase estática. Una clave ausente indica falta de aprobación.</summary>
public sealed record VariantCoverage(string Locale, string FeatureId, string? StepId, bool WithPurpose, bool Optional,
    ClipKey? Key, bool Reusable);

/// <summary>Simulación inmutable previa al gasto. Las llamadas y el coste incluyen la reserva para reintentos.</summary>
public sealed class NarrationBatch
{
    internal NarrationBatch(NarrationPublisher owner, Guid expected, ImmutableArray<NarrationEdition> editions,
        ImmutableArray<PreparedNarration> selections, ImmutableArray<LocaleCoverage> coverage,
        ImmutableDictionary<ClipKey, decimal> pending, int attempts)
    {
        Owner = owner;
        Expected = expected;
        Editions = editions;
        CatalogHashes = editions.ToImmutableDictionary(e => e.Guide.Deployment.Locale, e => NarrationPublisher.Hash(e.Guide.Catalog!));
        Selections = selections;
        Coverage = coverage;
        Pending = pending;
        var index = selections.ToDictionary(p => (p.Approval.Locale, p.Approval.FeatureId, p.Approval.StepId,
            p.Approval.WithPurpose, p.Approval.Optional));
        var variants = ImmutableArray.CreateBuilder<VariantCoverage>();
        foreach (var edition in editions)
        {
            var catalog = edition.Guide.Catalog!;
            foreach (var v in catalog.Variants) Include(v.Source.FeatureId, v.Source.StepId, v.WithPurpose, v.Optional);
            foreach (var id in catalog.Closings.Keys) Include(id, null, false, false);

            void Include(string feature, string? step, bool purpose, bool optional)
            {
                var key = index.GetValueOrDefault((catalog.Locale, feature, step, purpose, optional))?.Key;
                variants.Add(new(catalog.Locale, feature, step, purpose, optional, key, key is not null && !pending.ContainsKey(key)));
            }
        }
        Variants = variants.ToImmutable();
        Estimates = [.. coverage.Select(c =>
        {
            var keys = selections.Where(s => s.Approval.Locale == c.Locale).Select(s => s.Key).Distinct().ToArray();
            var missing = keys.Where(pending.ContainsKey).ToArray();
            return new LocaleEstimate(c.Locale, keys.Length - missing.Length, missing.Length,
                checked(missing.Length * attempts), missing.Sum(k => pending[k]) * attempts);
        })];
        MaxAttempts = checked(pending.Count * attempts);
        MaxCost = pending.Values.Sum() * attempts;
    }

    internal NarrationPublisher Owner { get; }
    internal Guid Expected { get; }
    internal ImmutableArray<NarrationEdition> Editions { get; }
    internal ImmutableDictionary<string, string> CatalogHashes { get; }
    internal ImmutableArray<PreparedNarration> Selections { get; }
    internal ImmutableDictionary<ClipKey, decimal> Pending { get; }
    internal Dictionary<string, decimal> CommittedByLocale { get; } = [];
    /// <summary>Inventario evaluado.</summary>
    public ImmutableArray<LocaleCoverage> Coverage { get; }
    /// <summary>Distribución del coste máximo antes de autorizar llamadas.</summary>
    public ImmutableArray<LocaleEstimate> Estimates { get; }
    /// <summary>Permite revisar exclusiones y reutilizaciones sin registrar los textos.</summary>
    public ImmutableArray<VariantCoverage> Variants { get; }
    /// <summary>Huellas distintas que faltan o requieren reparación.</summary>
    public int Missing => Pending.Count;
    /// <summary>Máximo de peticiones con los reintentos configurados.</summary>
    public int MaxAttempts { get; }
    /// <summary>Techo de coste cotizado por el adaptador.</summary>
    public decimal MaxCost { get; }
    /// <summary>Importe reservado por llamadas iniciadas, incluidas las de cobro incierto.</summary>
    public decimal CommittedCost { get; internal set; }
    /// <summary>Intentos iniciados incluso si se interrumpe el lote.</summary>
    public int Calls { get; internal set; }
    /// <summary>Intentos sin confirmación de publicación, con coste potencial.</summary>
    public int Uncertain { get; internal set; }
    internal bool Started { get; set; }
}

/// <summary>Resultado de una simulación o retirada de activos sin referencias.</summary>
public sealed record CleanupReport(int Candidates, long CandidateBytes, int Removed);
