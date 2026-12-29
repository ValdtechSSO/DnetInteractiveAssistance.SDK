using InteractiveAssistance.Browser;
using InteractiveAssistance.Core;
using NetWasm.UI;
using NetWasm.UI.Dom;
using NetWasm.UI.Reactive;

namespace Dnet.NetWasm.Assistance;

/// <summary>
/// Estado de la capa visual. La animación la hace CSS: C# fija el destino una vez y no interviene en cada fotograma.
/// </summary>
internal sealed class DnetAssistanceVisuals : ISequenceVisuals
{
    private ISpot? highlighted;
    private ISpot? pointed;
    private const int FrameMs = 40;
    private ISpot? marked;
    private (double X, double Y)? lastCursor;
    private int version;
    private bool aligning;
    private int settled;
    private long movement;
    private bool moving;
    internal bool ImmediateGuidance { get; set; } = true;

    internal static int Duration(double dx, double dy, int maximum)
    {
        double distanceSquared = dx * dx + dy * dy;
        int ms = distanceSquared switch
        {
            < 1 => 0,
            <= 64 * 64 => 80,
            <= 200 * 200 => 120,
            <= 500 * 500 => 180,
            _ => 250
        };
        return Math.Min(ms, maximum);
    }

    /// <summary>Zona resaltada, relativa a la ventana.</summary>
    public Signal<Rect?> Highlight { get; } = new(null);
    /// <summary>El control resaltado tiene su lista de opciones desplegada: el panel se aparta para no taparla.</summary>
    public Signal<bool> ListOpen { get; } = new(false);
    /// <summary>Punto al que se dirige el cursor virtual.</summary>
    public Signal<(double X, double Y)?> Cursor { get; } = new(null);
    /// <summary>Duración de la animación en curso.</summary>
    public Signal<int> CursorMs { get; } = new(0);
    /// <summary>Correcciones del desplazamiento que añade el navegador a un elemento anclado.</summary>
    public Signal<(double X, double Y)> RingShift { get; } = new((0, 0));
    /// <inheritdoc cref="RingShift" />
    public Signal<(double X, double Y)> CursorShift { get; } = new((0, 0));
    /// <summary>Elementos dibujados, para comprobar dónde han quedado.</summary>
    public Func<(Element? Ring, Element? Cursor)> Drawn { get; set; } = () => (null, null);
    /// <summary>Margen del anillo alrededor del control.</summary>
    public const double Margin = 6;
    /// <summary>Tamaño de la ventana en la última medición.</summary>
    public Rect Viewport { get; private set; }
    internal Signal<Rect> ToggleBounds { get; } = new(default);
    /// <summary>Hay algo que recolocar si cambia la disposición de la página.</summary>
    public bool IsTracking => highlighted is not null || pointed is not null;
    /// <summary>Hay un control resaltado al que se puede llevar el foco.</summary>
    public bool CanFocus => highlighted is not null;
    /// <summary>Texto que se añade a la conversación.</summary>
    public event Action<string>? Explained;

    public ValueTask<bool> HighlightAsync(IElementHandle element, TimeSpan duration, CancellationToken cancellationToken)
    {
        var target = Spot(element);
        if (!TryReveal(target, out var rect)) return new(false);
        var current = ++version;
        highlighted = target;
        Mark(target);
        UpdateList();
        Scheduler.Batch(() => Highlight.Value = rect);
        AlignSoon();
        if (duration > TimeSpan.Zero) _ = ExpireAsync(current, duration);
        return new(true);
    }

    public ValueTask<bool> MoveCursorAsync(IElementHandle element, TimeSpan duration, CancellationToken cancellationToken) =>
        MoveAsync(element, duration, false, cancellationToken);

    public ValueTask<bool> StartCursorAsync(IElementHandle element, TimeSpan maximum, CancellationToken cancellationToken) =>
        MoveAsync(element, maximum, ImmediateGuidance, cancellationToken);

    private async ValueTask<bool> MoveAsync(IElementHandle element, TimeSpan duration, bool immediate, CancellationToken cancellationToken)
    {
        var target = Spot(element);
        if (!TryReveal(target, out var rect)) return false;
        var origin = Cursor.Peek() ?? lastCursor ?? (Viewport.Width - 60, Viewport.Height - 40);
        var token = ++movement;
        if (Cursor.Peek() is null)
        {
            // Primero aparece donde se quedó, o en la esquina del panel, para que se vea de dónde sale.
            Scheduler.Batch(() => { CursorMs.Value = 0; Cursor.Value = origin; });
            // Medir fija el punto de partida de la transición CSS. Solo hay que
            // esperar si el componente todavía no ha montado el cursor.
            if (Drawn().Cursor?.GetRect() is not { Width: > 0 })
            {
                if (immediate)
                {
                    // Ceder el turno al montaje y fijar el origen CSS antes de cambiar el destino.
                    await Task.Delay(1, cancellationToken);
                    if (Drawn().Cursor?.GetRect() is not { Width: > 0 })
                        await Task.Delay(16, cancellationToken);
                }
                else await Task.Delay(FrameMs, cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (token != movement || !TryMeasure(target, out rect)) return false;
        var destination = Tip(rect);
        int ms = (int)duration.TotalMilliseconds;
        if (immediate) ms = Duration(destination.Item1 - origin.Item1, destination.Item2 - origin.Item2, ms);
        pointed = target;
        Mark(target);
        Scheduler.Batch(() =>
        {
            CursorMs.Value = ms;
            Cursor.Value = lastCursor = destination;
        });
        moving = ms > 0;
        if (immediate)
        {
            if (moving) _ = FinishTransitionAsync(token, ms);
            else AlignSoon();
            return true;
        }
        try { await Task.Delay(duration, cancellationToken); }
        finally { if (token == movement) moving = false; }
        AlignSoon();
        return TryMeasure(target, out _);
    }

    // CSS dibuja el movimiento. Una transición anterior nunca recoloca una guía nueva.
    private async Task FinishTransitionAsync(long token, int ms)
    {
        await Task.Delay(ms);
        if (token != movement || pointed is null) return;
        moving = false;
        AlignSoon();
    }

    /// <summary>Vuelve a mirar si la lista del control resaltado está desplegada.</summary>
    public void UpdateList()
    {
        var isOpen = highlighted is { ListOpen: true };
        Scheduler.Batch(() => ListOpen.Value = isOpen);
    }

    public ValueTask ExplainAsync(string text, IElementHandle? near, CancellationToken cancellationToken)
    {
        Explained?.Invoke(text);
        return default;
    }

    public void Clear()
    {
        version++;
        movement++;
        moving = false;
        (highlighted, pointed) = (null, null);
        Mark(null);
        Scheduler.Batch(() =>
        {
            // Los elementos se vuelven a crear la próxima vez, con otra compensación.
            Highlight.Value = null;
            ListOpen.Value = false;
            Cursor.Value = null;
            RingShift.Value = CursorShift.Value = (0, 0);
        });
    }

    /// <summary>
    /// El control se desmonta. Hay que soltarlo aquí: NwUi reutiliza los identificadores de los nodos, así que medir después un elemento
    /// desmontado puede devolver el sitio de otro, por ejemplo el mismo botón de otra fila.
    /// </summary>
    public void Release(object element)
    {
        if (Is(marked)) marked = null; // sin tocar el DOM: el nodo ya no es suyo
        if (!Is(highlighted) && !Is(pointed)) return;
        if (Is(highlighted)) highlighted = null;
        if (Is(pointed)) { movement++; moving = false; pointed = null; }
        HideReleasedSoon();

        bool Is(ISpot? spot) => spot is not null && ReferenceEquals(spot.Key, element);
    }

    private static ISpot Spot(IElementHandle handle) => handle is PageControlHandle found ? new PageSpot(found) : (DnetElementHandle)handle;

    // Se llama durante la limpieza de un componente: la capa visual se actualiza al terminar.
    private async void HideReleasedSoon()
    {
        await Task.Yield();
        Scheduler.Batch(() =>
        {
            if (highlighted is null) (Highlight.Value, RingShift.Value, ListOpen.Value) = (null, (0, 0), false);
            if (pointed is null) (Cursor.Value, CursorShift.Value) = (null, (0, 0));
        });
    }

    /// <summary>El usuario pide ir al control: es la única vez que se mueve el foco.</summary>
    public void FocusHighlighted() => highlighted?.Focus();

    /// <summary>La página se desplazó, cambió de tamaño o terminó una animación.</summary>
    public void Reposition()
    {
        Scheduler.Batch(() =>
        {
            ListOpen.Value = highlighted is { ListOpen: true };
            if (highlighted is not null) Highlight.Value = TryMeasure(highlighted, out var h) ? h : null;
            if (pointed is null) return;
            (double, double)? tip = TryMeasure(pointed, out var p) ? Tip(p) : null;
            if (tip == Cursor.Peek()) return;
            movement++;
            moving = false;
            CursorMs.Value = 0; // sigue al elemento sin animar
            Cursor.Value = tip;
        });
        AlignSoon();
    }

    // La compensación depende del navegador y del scroll que hubiera al crear el elemento, y se aplica al pintar. En vez de predecirla, se
    // mide después del siguiente fotograma y se corrige. En un equipo cargado ese fotograma puede llegar tarde: se vuelve a comprobar, cada vez
    // con más pausa, hasta que siga en su sitio más de un segundo.
    private async void AlignSoon()
    {
        settled = 0;
        if (aligning) return;
        aligning = true;
        try
        {
            for (var i = 0; settled < 5 && i < 100; i++)
            {
                await Task.Delay(FrameMs << settled);
                if (!IsTracking) return;
                var (ring, cursor) = Drawn();
                var placed = ring is null || Highlight.Peek() is not { } r || Correct(ring, r.X - Margin, r.Y - Margin, RingShift);
                placed &= cursor is null || moving || Cursor.Peek() is not { } c || Correct(cursor, c.X, c.Y, CursorShift);
                settled = placed ? settled + 1 : 0;
            }
        }
        finally { aligning = false; }
    }

    /// <returns><see langword="true"/> si ya estaba en su sitio.</returns>
    private bool Correct(Element drawn, double x, double y, Signal<(double X, double Y)> shift)
    {
        var actual = drawn.GetRect();
        if (actual.Width <= 0) return true; // no está dibujado
        var (dx, dy) = (actual.X - x, actual.Y - y);
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return true;
        Scheduler.Batch(() =>
        {
            if (shift == CursorShift) CursorMs.Value = 0;
            shift.Value = (shift.Peek().X - dx, shift.Peek().Y - dy);
        });
        return false;
    }

    private async Task ExpireAsync(int expected, TimeSpan duration)
    {
        await Task.Delay(duration);
        if (expected != version) return;
        highlighted = null;
        Scheduler.Batch(() => (Highlight.Value, ListOpen.Value) = (null, false));
    }

    // En el centro suele haber sitio para el panel; en una ventana baja se sube al principio.
    private bool TryReveal(ISpot target, out Rect rect)
    {
        target.ScrollIntoView("center");
        if (!TryMeasure(target, out rect)) return false;
        if (PanelLayout.Fits(rect, Viewport, ToggleBounds.Peek())) return true;
        target.ScrollIntoView("start");
        return TryMeasure(target, out rect);
    }

    private void Mark(ISpot? target)
    {
        if (ReferenceEquals(marked, target)) return;
        marked?.Mark(false);
        marked = target;
        target?.Mark(true);
    }

    private bool TryMeasure(ISpot element, out Rect rect)
    {
        rect = element.GetRect();
        Viewport = Html.Viewport();
        return rect.Width > 0 && rect.Height > 0;
    }

    // La punta queda en la esquina inferior derecha del control para no tapar su texto.
    private static (double, double) Tip(Rect r) => (r.X + r.Width * 0.75, r.Y + r.Height * 0.65);
}
