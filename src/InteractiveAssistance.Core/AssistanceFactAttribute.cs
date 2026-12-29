namespace InteractiveAssistance.Core;

/// <summary>
/// Regla que la aplicación declara junto a la pantalla que la cumple, para que la ayuda pueda explicarla. El generador del mapa la lee del
/// código de cada build; en ejecución no hace nada. Conviene pasar la misma constante que muestra la interfaz.
/// </summary>
/// <param name="id">Identificador estable.</param>
/// <param name="statement">Texto para el usuario. Nunca datos.</param>
/// <param name="terms">Formas de preguntar por ella.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class AssistanceFactAttribute(string id, string statement, params string[] terms) : Attribute
{
    /// <summary>Identificador estable.</summary>
    public string Id { get; } = id;
    /// <summary>Texto para el usuario.</summary>
    public string Statement { get; } = statement;
    /// <summary>Formas de preguntar por ella.</summary>
    public IReadOnlyList<string> Terms { get; } = terms;
}
