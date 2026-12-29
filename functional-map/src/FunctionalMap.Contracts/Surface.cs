using System.Text.Json;
using System.Text.Json.Serialization;

namespace FunctionalMap;

/// <summary>Condición bajo la que existe un control.</summary>
/// <param name="Expression">Texto del código, con los textos de la aplicación ya resueltos.</param>
/// <param name="Holds">Falso si el control está en la rama contraria.</param>
/// <param name="Sources">De dónde sale lo que consulta la condición.</param>
public sealed record SurfaceCondition(string Expression, bool Holds, IReadOnlyList<string> Sources);

/// <summary>Lo que puede provocar un código, siguiendo todas sus llamadas propias. Es lo posible, no lo que ocurre siempre.</summary>
/// <param name="Calls">Llamadas al servidor: <c>PUT /api/pedidos/{}</c>.</param>
/// <param name="Opens">Pantallas o paneles que crea, del más directo al más indirecto.</param>
/// <param name="Messages">Textos que puede mostrar.</param>
public sealed record SurfaceEffects(IReadOnlyList<string> Calls, IReadOnlyList<string> Opens, IReadOnlyList<string> Navigates, IReadOnlyList<string> Messages)
{
    public static SurfaceEffects None { get; } = new([], [], [], []);
}

/// <summary>Algo que una persona puede hacer en una pantalla.</summary>
/// <param name="Id">Identidad legible dentro de este build.</param>
/// <param name="Kind">click, submit, text, choose, toggle, date, file, key, drag, drop, pointer, link, grid o component.</param>
/// <param name="Path">Títulos de las secciones que lo contienen, de fuera adentro.</param>
/// <param name="Binding">Valor que edita o handler que ejecuta.</param>
/// <param name="RepeatedOver">Colección de la que hay un control por elemento.</param>
/// <param name="Selector">Clases fijas con las que se dibuja, si las tiene.</param>
/// <param name="DrawnBy">Componente propio que lo dibuja, si no es la pantalla misma: el pie común de los paneles, por ejemplo.</param>
/// <param name="Blocks">Bloques con clases fijas que lo contienen, de dentro afuera.</param>
public sealed record SurfaceAction(string Id, string View, string Kind, string Element, string Event, string? Label, string? Hint, IReadOnlyList<string> Path, string? Binding, bool Required, string? DisabledWhen,
    IReadOnlyList<string> RepeatedOver, IReadOnlyList<SurfaceCondition> Conditions, SurfaceEffects Effects, string File, int Line, string? Selector = null, string? DrawnBy = null, IReadOnlyList<string>? Blocks = null);

/// <param name="Loads">Lo que hace la pantalla al abrirse, sin que nadie pulse nada.</param>
/// <param name="ShownIn">Pantallas que la dibujan dentro.</param>
/// <param name="Reach">Camino más corto desde una ruta de la aplicación, por acciones y pantallas.</param>
/// <param name="Marked">Dibuja elementos propios, así que en la página se sabe cuáles son suyos.</param>
public sealed record SurfaceView(string Name, string? Summary, IReadOnlyList<string> Routes, SurfaceEffects Loads, IReadOnlyList<string> ShownIn, IReadOnlyList<string>? Reach, string File, int Line, bool Marked = true);

/// <summary>Operación del servidor.</summary>
/// <param name="Policies">Autorizaciones que exige, propias y de sus grupos.</param>
/// <param name="Refusals">Excepciones y respuestas de error que puede dar, con sus códigos o textos.</param>
/// <param name="Writes">Tablas que puede modificar.</param>
public sealed record SurfaceEndpoint(string Id, IReadOnlyList<string> Policies, string? Summary, IReadOnlyList<string> Refusals, IReadOnlyList<string> Writes, IReadOnlyList<string> UsedBy, string File, int Line);

/// <summary>Lo que el servidor hace por su cuenta.</summary>
public sealed record SurfaceJob(string Name, string? Summary, IReadOnlyList<string> Writes, string File, int Line);

/// <summary>Algo que el análisis encontró y no supo explicar. Nunca se omite en silencio.</summary>
public sealed record SurfaceGap(string Kind, string Detail, string File, int Line);

/// <summary>Todo lo que se puede hacer en una aplicación, según su código.</summary>
public sealed record SurfaceDocument
{
    public const int CurrentSchema = 1;
    public int SchemaVersion { get; init; } = CurrentSchema;
    public required string AppId { get; init; }
    public required string SourceRevision { get; init; }
    public required string Fingerprint { get; init; }
    public required IReadOnlyList<SurfaceView> Views { get; init; }
    public required IReadOnlyList<SurfaceAction> Actions { get; init; }
    public required IReadOnlyList<SurfaceEndpoint> Endpoints { get; init; }
    public required IReadOnlyList<SurfaceJob> Jobs { get; init; }
    public required IReadOnlyList<SurfaceGap> Gaps { get; init; }
    /// <summary>Con qué rótulos enlaza la aplicación a cada una de sus direcciones, por ejemplo desde el menú.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Links { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(SurfaceDocument))]
public sealed partial class SurfaceJson : JsonSerializerContext;

public static class SurfaceSerializer
{
    // Los textos y expresiones se leen en revisiones: sin escapes para tildes ni comillas simples.
    private static readonly SurfaceJson Readable = new(new JsonSerializerOptions(SurfaceJson.Default.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static string Write(SurfaceDocument surface) => JsonSerializer.Serialize(surface, Readable.SurfaceDocument) + "\n";

    public static SurfaceDocument Read(string json)
    {
        var surface = JsonSerializer.Deserialize(json, SurfaceJson.Default.SurfaceDocument) ?? throw new JsonException("Empty surface.");
        return surface.SchemaVersion == SurfaceDocument.CurrentSchema ? surface : throw new JsonException($"Unsupported surface schema {surface.SchemaVersion}.");
    }
}
