namespace InteractiveAssistance.Core;

/// <summary>Capa visual del host. Nunca activa el elemento que señala.</summary>
public interface IAssistanceVisuals
{
    /// <summary>Resalta y desplaza a la vista. Termina cuando el resaltado se muestra; devuelve si el elemento quedó visible. Con duración cero permanece hasta otro resaltado o <see cref="Clear"/>.</summary>
    ValueTask<bool> HighlightAsync(IElementHandle element, TimeSpan duration, CancellationToken cancellationToken);
    /// <summary>Lleva el cursor virtual hasta el elemento y termina al llegar.</summary>
    ValueTask<bool> MoveCursorAsync(IElementHandle element, TimeSpan duration, CancellationToken cancellationToken);
    /// <summary>Muestra texto plano, opcionalmente junto a un elemento.</summary>
    ValueTask ExplainAsync(string text, IElementHandle? near, CancellationToken cancellationToken);
    /// <summary>Retira cursor, resaltado y explicación, y libera sus observadores.</summary>
    void Clear();
}

/// <summary>Presentación de secuencias que puede instalar una transición sin esperar a que termine.</summary>
public interface ISequenceVisuals : IAssistanceVisuals
{
    /// <summary>Devuelve si el destino es visible al iniciar el movimiento. Clear debe interrumpir la transición.</summary>
    ValueTask<bool> StartCursorAsync(IElementHandle element, TimeSpan maximum, CancellationToken cancellationToken);
}
