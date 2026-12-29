using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Core;

/// <summary>Referencia local y opaca a un elemento. Solo la entiende el adaptador que la creó; no se serializa.</summary>
public interface IElementHandle;

/// <summary>Estado seguro de un elemento. No existe ningún campo para el valor introducido.</summary>
public readonly record struct ElementState(bool Visible, bool Enabled, bool? Expanded = null, bool? Required = null, bool? Invalid = null, bool? Selected = null);

/// <summary>Resultado que comunica el código de la aplicación.</summary>
public enum ActionOutcome
{
    /// <summary>La aplicación comprobó el efecto.</summary>
    Succeeded,
    /// <summary>La aplicación sabe que no hubo efecto.</summary>
    Failed,
    /// <summary>No se puede saber.</summary>
    Unknown,
}

/// <summary>Descripción de un elemento montado.</summary>
public sealed class ElementRegistration
{
    /// <summary>Identidad semántica.</summary>
    public required Target Target { get; init; }
    /// <summary>Papel accesible.</summary>
    public required ElementRole Role { get; init; }
    /// <summary>Referencia que usa la capa visual.</summary>
    public required IElementHandle Handle { get; init; }
    /// <summary>Lee el estado actual; se llama justo antes de actuar.</summary>
    public required Func<ElementState> State { get; init; }
    /// <summary>Control que muestra este elemento mientras está oculto, si se conoce.</summary>
    public Func<Target?>? RevealedBy { get; init; }
    /// <summary>Etiqueta de metadatos, nunca texto dinámico con datos del usuario.</summary>
    public string? Label { get; init; }
    /// <summary>Acción que representa. Por sí sola no autoriza nada: debe existir la acción registrada.</summary>
    public string? ActionId { get; init; }
}

/// <summary>Acción que la aplicación declara de forma explícita.</summary>
public sealed class ActionRegistration
{
    /// <summary>Identificador estable.</summary>
    public required string Id { get; init; }
    /// <summary>Pantalla o diálogo donde es válida.</summary>
    public required string Scope { get; init; }
    /// <summary>Efecto, clasificado por la aplicación.</summary>
    public required ActionImpact Impact { get; init; }
    /// <summary>Código de confianza de la aplicación.</summary>
    public required Func<CancellationToken, ValueTask<ActionOutcome>> Handler { get; init; }
}

/// <summary>Ruta lógica que la aplicación permite solicitar.</summary>
public sealed class RouteRegistration
{
    /// <summary>Identificador estable.</summary>
    public required string Id { get; init; }
    /// <summary>Solicita la navegación al router de la aplicación, que conserva sus guards.</summary>
    public required Action Navigate { get; init; }
}

/// <summary>Registro vivo de un elemento. Al liberarlo, su referencia deja de poder resolverse.</summary>
public interface IElementLease : IDisposable
{
    /// <summary>El componente avisa de un posible cambio; solo cuenta si el estado seguro es distinto.</summary>
    void NotifyChanged();
    /// <summary>El usuario activó el elemento de verdad. Se llama antes que el callback de la aplicación, que puede desmontarlo.</summary>
    void NotifyActivated();
}
