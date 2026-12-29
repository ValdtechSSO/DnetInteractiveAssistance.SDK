using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;

namespace InteractiveAssistance.Agent;

/// <summary>Respaldo de una afirmación del catálogo.</summary>
public enum EvidenceStatus
{
    /// <summary>Deducida; puede ser incorrecta.</summary>
    Inferred,
    /// <summary>Declarada en el código del build.</summary>
    Declared,
    /// <summary>Observada en una prueba del build.</summary>
    Verified,
}

/// <summary>Paso de un procedimiento. No contiene coordenadas, selectores ni código.</summary>
public sealed record ProcedureStep
{
    /// <summary>Identificador dentro de la funcionalidad.</summary>
    public required string Id { get; init; }
    /// <summary>Control que hay que señalar.</summary>
    public required Target Target { get; init; }
    /// <summary>Explicación para el usuario.</summary>
    public required string Explanation { get; init; }
    /// <summary>Condición observable que demuestra que el paso terminó.</summary>
    public required Condition Completion { get; init; }
    /// <summary>Dato de ejemplo con el que se rellena el campo en una demostración.</summary>
    public string? SampleKey { get; init; }
    /// <summary>En qué caso existe el control. Con ella, un paso cuyo control no aparece se salta.</summary>
    public string? Condition { get; init; }
    /// <summary>Qué falta cuando el control está deshabilitado.</summary>
    public string? Blocked { get; init; }
    /// <summary>El usuario puede seguir sin hacerlo.</summary>
    public bool Optional { get; init; }
    /// <summary>Usar este control vuelve al paso con ese identificador: «añadir otro». Si es el mismo control, al siguiente, porque ese ya está hecho.</summary>
    public string? RepeatFrom { get; init; }
    /// <summary>Zona donde se suelta lo que se arrastra desde <see cref="Target"/>.</summary>
    public Target? DropOn { get; init; }
    /// <summary>Este paso también puede ser una entrada directa al procedimiento.</summary>
    public bool CanIntroduce { get; init; }
    /// <summary>Solo sirve para llegar a la pantalla donde empieza la tarea.</summary>
    public bool Approach { get; init; }
    /// <summary>Respaldo.</summary>
    public EvidenceStatus Status { get; init; }
}

/// <summary>Regla o dato concreto que puede responder a una pregunta incidental.</summary>
/// <param name="Id">Identificador.</param>
/// <param name="Terms">Términos por los que se busca.</param>
/// <param name="Statement">Texto para el usuario.</param>
/// <param name="Status">Respaldo.</param>
public sealed record KnowledgeFact(string Id, IReadOnlyList<string> Terms, string Statement, EvidenceStatus Status);

/// <summary>Funcionalidad de un build concreto.</summary>
public sealed record ProductFeature
{
    /// <summary>Identificador estable.</summary>
    public required string Id { get; init; }
    /// <summary>Nombre visible.</summary>
    public required string Title { get; init; }
    /// <summary>Qué hace, en una o dos frases. La redacta un modelo a partir del mapa y no está comprobada.</summary>
    public string? Description { get; init; }
    /// <summary>Otras formas de pedirla.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];
    /// <summary>Parte de la aplicación a la que pertenece, con el nombre que ve el usuario. Sirve para decirle de qué sabe la ayuda.</summary>
    public string? Area { get; init; }
    /// <summary>Capacidad que el host exige para ofrecerla.</summary>
    public string? RequiredCapability { get; init; }
    /// <summary>Los pasos admiten condiciones, repeticiones y opciones: el progreso se deduce de lo que usa el usuario. Sin pasos es una explicación.</summary>
    public bool Adaptive { get; init; }
    /// <summary>Pasos.</summary>
    public required IReadOnlyList<ProcedureStep> Steps { get; init; }
    /// <summary>Lo que se dice al terminar los pasos. Si falta, se confirma que se ha completado.</summary>
    public string? Closing { get; init; }
    /// <summary>Datos relacionados.</summary>
    public IReadOnlyList<KnowledgeFact> Facts { get; init; } = [];
}

/// <summary>Consulta ya acotada a una aplicación, un build y unas capacidades que fija el host.</summary>
public sealed record ProductKnowledgeQuery(string AppId, string AppVersion, string Text, IReadOnlySet<string> Capabilities)
{
    /// <summary>Idioma de la sesión cuando el host lo conoce.</summary>
    public string? Locale { get; init; }
    /// <summary>Reglas configuradas por la edición, con el perfil del idioma como alternativa.</summary>
    public SearchProfile? Profile { get; init; }
    /// <summary>Reglas comunes de consulta, búsqueda y desempate.</summary>
    public SearchProfile Search => Profile ?? SearchProfile.For(Locale);
}

/// <summary>Resultado de una consulta.</summary>
/// <param name="Features">Candidatas autorizadas, de mayor a menor coincidencia.</param>
/// <param name="RestrictedMatch">Coincide algo para lo que el usuario no tiene capacidad. No se dice qué.</param>
public sealed record ProductKnowledgeResult(IReadOnlyList<ProductFeature> Features, bool RestrictedMatch);

/// <summary>Contenido de un catálogo para unas capacidades.</summary>
/// <param name="Allowed">Funcionalidades que se pueden ofrecer.</param>
/// <param name="Restricted">Las que no. Sirven para reconocer la petición; no se muestran.</param>
public sealed record CatalogListing(IReadOnlyList<ProductFeature> Allowed, IReadOnlyList<ProductFeature> Restricted);

/// <summary>Conocimiento versionado del producto.</summary>
public interface IProductKnowledgeProvider
{
    /// <summary>Indica si hay catálogo publicado para ese build exacto.</summary>
    ValueTask<bool> IsAvailableAsync(string appId, string appVersion, CancellationToken cancellationToken);
    /// <summary>Todas las funcionalidades del build, separadas según las capacidades de la consulta. No usa el texto.</summary>
    ValueTask<CatalogListing> ListAsync(ProductKnowledgeQuery query, CancellationToken cancellationToken);
    /// <summary>Busca funcionalidades. Nunca mezcla builds.</summary>
    ValueTask<ProductKnowledgeResult> FindAsync(ProductKnowledgeQuery query, CancellationToken cancellationToken);
}
