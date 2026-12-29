namespace InteractiveAssistance.Agent;

/// <summary>Composición compartida por el compilador y la guía integrada. No incluye datos del usuario.</summary>
public static class GuideText
{
    /// <summary>Revisión de la composición de las variantes.</summary>
    public const string Version = "guide-text/1";

    /// <summary>Idioma de las plantillas. El piloto conserva las plantillas anteriores fuera del inglés.</summary>
    public static bool English(string locale) => locale.Equals("en", StringComparison.OrdinalIgnoreCase) || locale.StartsWith("en-", StringComparison.OrdinalIgnoreCase);

    /// <summary>Instrucción de entrada a una sección.</summary>
    public static string Menu(string locale, string place) => English(locale) ? $"Open “{place}” in the menu." : $"Abre «{place}» en el menú.";

    /// <summary>Compone el texto final con propósito y opción de saltar cuando proceda.</summary>
    public static string Compose(string locale, ProcedureStep step, string? purpose)
    {
        var prefix = string.IsNullOrWhiteSpace(purpose) ? "" : purpose + "\n\n";
        var suffix = !step.Optional ? "" : English(locale) ? " This is optional. Select Next to skip it." :
            " Es opcional: si no lo necesitas, pulsa «Siguiente».";
        return prefix + step.Explanation + suffix;
    }

    /// <summary>Valida puntos de código y contenido antes de publicar o enviar.</summary>
    public static bool Valid(string? text) => UnicodeText.Valid(text);

    /// <summary>Alternativa textual para una composición dinámica fuera de límite.</summary>
    public static string Unavailable(string locale) => English(locale) ?
        "I cannot show this instruction safely. Please check the screen before continuing." :
        "No puedo mostrar esta instrucción con seguridad. Revisa la pantalla antes de continuar.";
}

/// <summary>Procedencia dentro de un mapa inmutable. El identificador de paso solo es único dentro de la tarea.</summary>
public sealed record StepSource(string Snapshot, string FeatureId, string StepId);

/// <summary>La variante indica si incluye la introducción y el aviso opcional.</summary>
public sealed record TextVariant(StepSource Source, bool WithPurpose, bool Optional, string Text);

/// <summary>Inventario estático de una edición. Los pasos sin prueba de procedencia siguen siendo solo texto.</summary>
public sealed record GuideCatalog(string Snapshot, string Locale, IReadOnlyList<TextVariant> Variants, IReadOnlyList<StepSource> Unverified)
{
    /// <summary>Los cierres corresponden a una tarea, sin inventar un identificador de paso.</summary>
    public IReadOnlyDictionary<string, string> Closings { get; init; } = new Dictionary<string, string>();
    /// <summary>Revisión de las reglas que produjeron las frases.</summary>
    public string CompositionVersion { get; } = GuideText.Version;

    /// <summary>Solo coincide la frase íntegra de ese paso y esa edición. Un texto dinámico sin variante queda fuera.</summary>
    public TextVariant? Match(StepSource source, string visibleText) =>
        Variants.FirstOrDefault(v => v.Source == source && v.Text == visibleText);

    /// <summary>Genera solo las variantes respaldadas. No admite pasos duplicados o frases incompletas.</summary>
    public static GuideCatalog Compile(string snapshot, string locale, IEnumerable<ProductFeature> features,
        Func<ProductFeature, ProcedureStep, bool> verified)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        var variants = new List<TextVariant>();
        var missing = new List<StepSource>();
        var closings = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in features)
        {
            if (!ids.Add(feature.Id)) throw new InvalidOperationException($"Duplicate feature {feature.Id}.");
            if (feature.Closing is not null && !GuideText.Valid(feature.Closing)) throw new InvalidOperationException($"Invalid closing for {feature.Id}.");
            if (feature.Closing is { } closing) closings.Add(feature.Id, closing);
            var steps = new HashSet<string>(StringComparer.Ordinal);
            bool entrance = true;
            foreach (var step in feature.Steps)
            {
                if (!steps.Add(step.Id)) throw new InvalidOperationException($"Duplicate step {feature.Id}/{step.Id}.");
                var source = new StepSource(snapshot, feature.Id, step.Id);
                var supported = verified(feature, step);
                if (!supported) missing.Add(source);
                Add(null);
                if (feature.Adaptive && (entrance || step.CanIntroduce) && !string.IsNullOrWhiteSpace(feature.Description))
                    Add(feature.Description);
                entrance &= step.Approach;

                void Add(string? purpose)
                {
                    var text = feature.Adaptive ? GuideText.Compose(locale, step, purpose) : step.Explanation;
                    if (!GuideText.Valid(step.Explanation) || !GuideText.Valid(text))
                        throw new InvalidOperationException($"Invalid complete text for {feature.Id}/{step.Id} ({locale}).");
                    if (supported) variants.Add(new(source, purpose is not null, feature.Adaptive && step.Optional, text));
                }
            }
        }
        return new(snapshot, locale, variants.AsReadOnly(), missing.AsReadOnly()) { Closings = closings.AsReadOnly() };
    }
}
