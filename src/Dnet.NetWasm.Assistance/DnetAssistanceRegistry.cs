using Dnet.NetWasm.Infrastructure.Assistance;
using InteractiveAssistance.Browser;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using NetWasm.UI;
using NetWasm.UI.Dom;

namespace Dnet.NetWasm.Assistance;

/// <summary>Elemento real que se puede señalar: uno de NwUi o uno encontrado en la página. No sale de este ensamblado.</summary>
internal interface ISpot
{
    /// <summary>Tiene su lista de opciones desplegada.</summary>
    bool ListOpen { get; }
    /// <summary>Lo que identifica al elemento real.</summary>
    object Key { get; }
    Rect GetRect();
    void ScrollIntoView(string block);
    void Mark(bool on);
    void Focus();
}

/// <summary>Elemento de un control que se registró.</summary>
/// <param name="element">Elemento.</param>
/// <param name="listOpen">Tiene su lista de opciones desplegada.</param>
internal sealed class DnetElementHandle(Element element, Func<bool> listOpen) : IPageNodeHandle, ISpot
{
    // Con esta marca el CSS oculta el resaltado si un contenedor con scroll recorta el control (position-visibility).
    private const string Anchor = "data-ia-target";

    public bool Matches(IPageLocator page, int node)
    {
        if (page is not IPageNodeProbe probe) return false;
        var marker = "data-ia-probe-" + Guid.NewGuid().ToString("N");
        element.Call("setAttribute", marker, "");
        try { return probe.HasMarker(node, marker); }
        finally { element.Call("removeAttribute", marker); }
    }

    public bool ListOpen => listOpen();
    public object Key => element;
    public Rect GetRect() => element.GetRect();
    public void ScrollIntoView(string block) => element.ScrollIntoView(block);
    public void Focus() => element.FocusFirst();

    public void Mark(bool on)
    {
        if (on) element.Call("setAttribute", Anchor, "");
        else element.Call("removeAttribute", Anchor);
    }
}

/// <summary>Elemento encontrado en la página.</summary>
internal sealed class PageSpot(PageControlHandle handle) : ISpot
{
    public bool ListOpen => handle.Expanded;
    public object Key => handle;
    public void ScrollIntoView(string block) => handle.Page.Reveal(handle.Node, block);
    public void Mark(bool on) => handle.Mark(on);
    public void Focus() => handle.Page.Focus(handle.Node);

    public Rect GetRect()
    {
        var (x, y, width, height) = handle.Page.Measure(handle.Node);
        return new Rect(x, y, width, height);
    }
}

/// <summary>Traduce el contrato neutral de Dnet al registro del SDK. No guarda una segunda tabla ni conoce <c>OnClick</c>.</summary>
/// <param name="registry">Registro del SDK.</param>
/// <param name="isActive">Hay una sesión. Sin ella no se mide nada: el primer snapshot lee el estado.</param>
/// <param name="released">Un control se ha desmontado.</param>
/// <param name="refreshed">Se ha vuelto a leer el estado de todos.</param>
internal sealed class DnetAssistanceRegistry(SemanticRegistry registry, Func<bool> isActive, Action<Element> released, Action refreshed) : IDnetAssistanceRegistry
{
    private bool pending;

    public IDnetAssistanceLease Register(DnetAssistanceRegistration registration) => new Lease(this, registry.RegisterElement(new ElementRegistration
    {
        Target = new Target(registration.Scope, registration.Target.Id, registration.Target.Instance),
        Role = registration.Role switch { DnetAssistanceRole.TextBox => ElementRole.TextBox, DnetAssistanceRole.Link => ElementRole.Link, DnetAssistanceRole.Grid => ElementRole.Grid,
            DnetAssistanceRole.ComboBox => ElementRole.ComboBox, DnetAssistanceRole.TabList => ElementRole.Region, _ => ElementRole.Button },
        Handle = new DnetElementHandle(registration.Element, () => registration.Role == DnetAssistanceRole.ComboBox && registration.State().Expanded == true),
        Label = registration.Label(),
        ActionId = registration.Target.ActionId,
        RevealedBy = () => registration.RevealedBy() is { } by ? new Target(by.Scope, by.Id, by.Instance) : null,
        State = () =>
        {
            var state = registration.State();
            return new ElementState(state.Visible, state.Enabled, state.Expanded);
        },
    }), registration.Element);

    private void Released(Element element) => released(element);

    public IDisposable EnterScope(string scope) => registry.EnterScope(scope);

    /// <summary>
    /// Vuelve a leer todos los controles: abrir un menú cambia la visibilidad de otros que no avisan. Puede pedirse desde un efecto, donde
    /// NwUi no permite medir el DOM, así que se hace al terminar la actualización y una sola vez por ráfaga.
    /// </summary>
    public async void RefreshSoon()
    {
        if (pending || !isActive()) return;
        pending = true;
        await Task.Yield();
        pending = false;
        registry.Refresh();
        refreshed();
    }

    private sealed class Lease(DnetAssistanceRegistry owner, IElementLease inner, Element element) : IDnetAssistanceLease
    {
        public void NotifyChanged() => owner.RefreshSoon();

        public void NotifyActivated()
        {
            inner.NotifyActivated();
            owner.RefreshSoon();
        }

        public void Dispose()
        {
            owner.Released(element);
            inner.Dispose();
        }
    }
}
