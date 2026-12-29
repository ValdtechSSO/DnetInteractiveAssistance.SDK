using System.Globalization;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Browser;

/// <summary>Control que la guía puede nombrar en esta aplicación.</summary>
/// <param name="Target">Identidad semántica.</param>
/// <param name="Kind">Tipo de control.</param>
/// <param name="Label">Rótulo de los textos de la aplicación.</param>
public sealed record PageTarget(Target Target, string Kind, string? Label);

/// <summary>Control presente en la página.</summary>
/// <param name="Index">Posición en <see cref="IPageLocator.Targets"/>.</param>
/// <param name="Node">Nodo del que se ha leído; cambia si la aplicación lo vuelve a crear.</param>
/// <param name="State">Estado.</param>
public readonly record struct PageControl(int Index, int Node, ElementState State);

/// <summary>Acceso de solo lectura a los controles reales de la página, sin que la aplicación los registre.</summary>
public interface IPageLocator : IDisposable
{
    /// <summary>Controles que se saben buscar.</summary>
    IReadOnlyList<PageTarget> Targets { get; }
    /// <summary>Los que están ahora en la página.</summary>
    IReadOnlyList<PageControl> Scan();
    /// <summary>Espera al siguiente aviso: el control que el usuario ha usado, -1 si ha cambiado la página o <see langword="null"/> al cerrar.</summary>
    Task<int?> NextAsync();
    /// <summary>Posición en la ventana; vacía si ya no está.</summary>
    (double X, double Y, double Width, double Height) Measure(int node);
    /// <summary>Desplaza la página hasta el control.</summary>
    void Reveal(int node, string block);
    /// <summary>Marca el control para que el resaltado pueda anclarse a él.</summary>
    void Mark(int node, bool on);
    /// <summary>Lleva el foco al control, a petición del usuario.</summary>
    void Focus(int node);
}

/// <summary>Comprobación opcional del nodo real de una inscripción directa.</summary>
public interface IPageNodeHandle : IElementHandle
{
    /// <summary>Solo true si la identidad del nodo queda demostrada.</summary>
    bool Matches(IPageLocator page, int node);
}

/// <summary>Comparación local con una marca temporal de un control registrado.</summary>
public interface IPageNodeProbe
{
    /// <summary>Verifica la marca en el nodo concreto durante el cotejo.</summary>
    bool HasMarker(int node, string marker);
}

/// <summary>Referencia a un control encontrado en la página.</summary>
public sealed class PageControlHandle(IPageLocator page, int node) : IElementHandle
{
    private bool marked;

    /// <summary>Nodo. Cambia si la aplicación vuelve a crear el control.</summary>
    public int Node { get; private set; } = node;
    /// <summary>Página.</summary>
    public IPageLocator Page { get; } = page;
    /// <summary>Tiene su lista desplegada.</summary>
    public bool Expanded { get; internal set; }

    /// <summary>Marca o desmarca el control.</summary>
    public void Mark(bool on)
    {
        marked = on;
        Page.Mark(Node, on);
    }

    internal bool MoveTo(int next)
    {
        if (Node == next) return false;
        Node = next;
        if (marked) Page.Mark(next, true);
        return true;
    }
}

/// <summary>Mantiene en el registro los controles que hay en la página en cada momento, y los retira al terminar la sesión.</summary>
public sealed class PageControls : IDisposable
{
    private sealed class Entry(PageControlHandle handle, ElementState state)
    {
        public PageControlHandle Handle { get; } = handle;
        public ElementState State { get; set; } = state;
        public IElementLease? Lease { get; set; }
    }

    private readonly SemanticRegistry registry;
    private readonly IPageLocator page;
    private readonly Action<PageControlHandle> released;
    private readonly Action moved;
    private readonly Dictionary<int, Entry> present = [];
    // El render puede retirar el nodo antes de entregar el aviso de su último gesto.
    private readonly HashSet<int> pageSources = [];
    private readonly Dictionary<string, IDisposable> scopes = new(StringComparer.Ordinal);
    private bool disposed;

    /// <summary>Empieza a observar.</summary>
    /// <param name="registry">Registro donde aparecen.</param>
    /// <param name="page">Página.</param>
    /// <param name="released">Un control ha desaparecido.</param>
    /// <param name="moved">Un control sigue en la página, pero en otro elemento, o ha abierto o cerrado su lista.</param>
    public PageControls(SemanticRegistry registry, IPageLocator page, Action<PageControlHandle> released, Action moved)
    {
        (this.registry, this.page, this.released, this.moved) = (registry, page, released, moved);
        registry.Refreshing += Synchronize;
        _ = ListenAsync();
    }

    private async Task ListenAsync()
    {
        while (await page.NextAsync() is { } used)
        {
            if (disposed) return;
            // Se anota antes de releer: el control puede haber desaparecido al usarlo.
            if (pageSources.Contains(used))
            {
                var target = page.Targets[used].Target;
                if (!registry.Handles(target).Any(handle => handle is not PageControlHandle))
                    registry.NotifyActivated(target);
                if (!present.ContainsKey(used)) pageSources.Remove(used);
            }
            registry.Refresh();
        }
    }

    private void Synchronize()
    {
        if (disposed) return;
        var now = page.Scan().Where(control =>
        {
            var target = page.Targets[control.Index].Target;
            // Solo el registro directo producirá activaciones si se ha probado que es el mismo nodo.
            var direct = registry.Handles(target).Where(handle => handle is not PageControlHandle).ToList();
            if (direct.Count == 0) pageSources.Add(control.Index);
            else pageSources.Remove(control.Index);
            return !direct.OfType<IPageNodeHandle>().Any(handle => handle.Matches(page, control.Node));
        }).ToDictionary(c => c.Index);
        foreach (var (index, entry) in present.ToList())
            if (!now.ContainsKey(index))
            {
                present.Remove(index);
                released(entry.Handle);
                entry.Lease!.Dispose();
            }
        var elsewhere = false;
        foreach (var control in now.Values)
            if (present.TryGetValue(control.Index, out var entry))
            {
                var open = control.State.Expanded == true;
                elsewhere |= entry.Handle.Expanded != open; // el panel se aparta de la lista desplegada
                (entry.State, entry.Handle.Expanded) = (control.State, open);
                elsewhere |= entry.Handle.MoveTo(control.Node);
            }
            else Add(control);
        if (elsewhere) moved();
        var active = present.Keys.Select(i => page.Targets[i].Target.Scope).ToHashSet(StringComparer.Ordinal);
        foreach (var scope in active.Where(s => !scopes.ContainsKey(s))) scopes[scope] = registry.EnterScope(scope);
        foreach (var scope in scopes.Keys.Where(s => !active.Contains(s)).ToList())
        {
            scopes.Remove(scope, out var lease);
            lease!.Dispose();
        }
    }

    private void Add(PageControl control)
    {
        var target = page.Targets[control.Index];
        var entry = new Entry(new PageControlHandle(page, control.Node) { Expanded = control.State.Expanded == true }, control.State);
        present[control.Index] = entry;
        entry.Lease = registry.RegisterElement(new ElementRegistration
        {
            Target = target.Target, Label = target.Label, Handle = entry.Handle, State = () => entry.State,
            Role = target.Kind switch { "text" or "date" => ElementRole.TextBox, "choose" => ElementRole.ComboBox, "link" => ElementRole.Link, "grid" => ElementRole.Grid, "drop" => ElementRole.Region, _ => ElementRole.Button },
        });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        registry.Refreshing -= Synchronize;
        foreach (var entry in present.Values)
        {
            released(entry.Handle);
            entry.Lease!.Dispose();
        }
        foreach (var scope in scopes.Values) scope.Dispose();
        page.Dispose();
    }
}

/// <summary>Formato de texto con el que la página entrega sus controles.</summary>
public static class PageFormat
{
    /// <summary>Lee la lista de controles conocidos.</summary>
    public static IReadOnlyList<PageTarget> Targets(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t'))
        .Select(p => new PageTarget(new Target(p[0], p[1]), p[2], p[3].Length == 0 ? null : p[3]))];

    /// <summary>Lee los controles presentes.</summary>
    public static IReadOnlyList<PageControl> Controls(string text) => [.. text.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(','))
        .Select(p => new PageControl(Number(p[0]), Number(p[1]), new ElementState(p[2] == "1", p[3] == "1", Flag(p[4]), Selected: Flag(p[5]))))];

    /// <summary>Lee una posición.</summary>
    public static (double, double, double, double) Box(string text)
    {
        var p = Array.ConvertAll(text.Split(','), v => double.Parse(v, CultureInfo.InvariantCulture));
        return (p[0], p[1], p[2], p[3]);
    }

    private static int Number(string value) => int.Parse(value, CultureInfo.InvariantCulture);
    private static bool? Flag(string value) => value switch { "1" => true, "0" => false, _ => null };
}
