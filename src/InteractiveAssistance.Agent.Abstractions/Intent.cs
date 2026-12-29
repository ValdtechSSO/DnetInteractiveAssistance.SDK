namespace InteractiveAssistance.Agent;

/// <summary>Qué se ha entendido de un texto del usuario.</summary>
public enum IntentKind
{
    /// <summary>Quiere usar una funcionalidad.</summary>
    Feature,
    /// <summary>Pregunta por datos de la funcionalidad en curso.</summary>
    Facts,
    /// <summary>Puede referirse a varias: hay que preguntarle.</summary>
    Ambiguous,
    /// <summary>Quiere algo para lo que no tiene capacidad. No se dice qué.</summary>
    Restricted,
    /// <summary>El catálogo no lo cubre.</summary>
    Unknown,
}

/// <summary>Interpretación de un texto. Solo contiene elementos del catálogo autorizado; ningún texto nuevo.</summary>
public sealed record Intent
{
    /// <summary>Tipo.</summary>
    public required IntentKind Kind { get; init; }
    /// <summary>Una funcionalidad, o las alternativas si es ambiguo.</summary>
    public IReadOnlyList<ProductFeature> Features { get; init; } = [];
    /// <summary>Datos que responden a la pregunta.</summary>
    public IReadOnlyList<KnowledgeFact> Facts { get; init; } = [];
    /// <summary>De qué sabe el catálogo, cuando no cubre lo que se pregunta. Lo rellena el host.</summary>
    public IReadOnlyList<string> Known { get; init; } = [];

    /// <summary>El catálogo no lo cubre.</summary>
    public static Intent Unknown { get; } = new() { Kind = IntentKind.Unknown };
    /// <summary>No tiene capacidad.</summary>
    public static Intent Restricted { get; } = new() { Kind = IntentKind.Restricted };
    /// <summary>Quiere usar una funcionalidad.</summary>
    public static Intent For(ProductFeature feature) => new() { Kind = IntentKind.Feature, Features = [feature] };
}

/// <summary>Texto que hay que interpretar, con su contexto. La aplicación, el build y las capacidades los fija el host.</summary>
public sealed record IntentRequest
{
    /// <summary>Texto no confiable y alcance de la sesión.</summary>
    public required ProductKnowledgeQuery Query { get; init; }
    /// <summary>Funcionalidad en curso, si el usuario pregunta a mitad de un procedimiento.</summary>
    public ProductFeature? Current { get; init; }
    /// <summary>Funcionalidades entre las que se le acaba de pedir que elija.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];
}

/// <summary>Entiende lo que pide el usuario. El host lo llama una vez por texto, no en cada paso.</summary>
public interface IIntentInterpreter
{
    /// <summary>Interpreta. No lanza por un fallo del proveedor: degrada.</summary>
    ValueTask<Intent> InterpretAsync(IntentRequest request, CancellationToken cancellationToken);
}
