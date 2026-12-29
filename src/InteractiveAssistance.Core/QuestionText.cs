namespace InteractiveAssistance.Core;

/// <summary>Validación previa al envío, sin modificar la pregunta ni contar dos veces los pares sustitutos.</summary>
public static class QuestionText
{
    /// <summary>Devuelve el exceso de puntos de código. Cero con resultado falso significa texto vacío o Unicode inválido.</summary>
    public static bool Check(string? text, out int excess) => UnicodeText.Check(text, out excess);
}
