using NetWasm.UI.Dom;

namespace Dnet.NetWasm.Assistance;

/// <summary>Dónde se coloca el panel.</summary>
internal enum PanelPlacement
{
    Bottom,
    Top,
    /// <summary>Solo el último mensaje y los controles, abajo.</summary>
    CompactBottom,
    /// <summary>Solo el último mensaje y los controles, arriba.</summary>
    CompactTop,
}

/// <summary>
/// Sitio elegido por el usuario. Se mide desde el borde más cercano, arriba o abajo, para que el panel crezca hacia el centro.
/// </summary>
/// <param name="X">Distancia al borde izquierdo.</param>
/// <param name="Edge">Distancia al borde superior o al inferior.</param>
/// <param name="FromBottom">Se mide desde abajo.</param>
internal readonly record struct PanelSpot(double X, double Edge, bool FromBottom);

internal readonly record struct AutomaticPanel(double X, PanelPlacement Placement);

/// <summary>
/// Elige el sitio donde el panel no tapa lo señalado. Usa los tamaños máximos de <c>assistance.css</c>, así que no hay que medir el panel ni
/// cambia de sitio cuando crece la conversación.
/// </summary>
internal static class PanelLayout
{
    private const double RingMargin = 10, Edge = 10;

    // En una ventana baja, o con mucho zoom, el mensaje largo se desplaza dentro del panel: importa más que quepa el control.
    private static double Compact(Rect view) => view.Height <= 400 ? 118 : 150;

    public static AutomaticPanel Choose(Rect? target, Rect view, Rect toggle = default)
    {
        var narrow = view.Width < 600;
        var (side, below, above, width) = narrow ? (10d, 66d, 10d, view.Width - 20) : (20d, 76d, 20d, 360d);
        // El botón conserva su caja aunque quede oculto al abrir. Respeta el margen real del tema.
        var onLeft = toggle.Width > 0 && toggle.X + toggle.Width / 2 < view.Width / 2;
        var anchor = narrow || toggle.Width <= 0 ? view.Width - side - width :
            Math.Clamp(onLeft ? toggle.X : toggle.X + toggle.Width - width, 0, view.Width - width);
        if (target is not { } t) return new(anchor, PanelPlacement.Bottom);
        // La regla de altura baja va después en el CSS y prevalece.
        var height = view.Height <= 400 ? view.Height - 76 : narrow ? view.Height * 0.4 : Math.Min(480, view.Height - 110);
        bool Blocked(double left, double top, double size) => Covers(new(left, top, false), width, size, view, t);

        var bottom = view.Height - below - height;
        if (!Blocked(anchor, bottom, height)) return new(anchor, PanelPlacement.Bottom);
        if (!Blocked(anchor, above, height)) return new(anchor, PanelPlacement.Top);
        // Antes de reducir la conversación, intenta conservarla entera en el otro lado.
        if (!narrow)
        {
            var other = onLeft ? view.Width - side - width : side;
            if (!Blocked(other, bottom, height)) return new(other, PanelPlacement.Bottom);
            if (!Blocked(other, above, height)) return new(other, PanelPlacement.Top);
        }
        var compact = Compact(view);
        return new(anchor, Blocked(anchor, view.Height - 10 - compact, compact) && !Blocked(anchor, 10, compact)
            ? PanelPlacement.CompactTop : PanelPlacement.CompactBottom);
    }

    /// <summary>El sitio de un panel que está ahora en esa zona.</summary>
    public static PanelSpot Spot(Rect panel, Rect view) => panel.Y + panel.Height / 2 > view.Height / 2
        ? new(panel.X, view.Height - panel.Y - panel.Height, true) : new(panel.X, panel.Y, false);

    /// <summary>Ajusta el sitio para que el panel quede entero en la ventana. El elegido no se pierde: si la ventana crece, vuelve a él.</summary>
    public static PanelSpot Fit(PanelSpot spot, double width, double height, Rect view) => spot with
    {
        X = Math.Max(Edge, Math.Min(spot.X, view.Width - width - Edge)),
        Edge = Math.Max(Edge, Math.Min(spot.Edge, view.Height - height - Edge)),
    };

    /// <summary>En ese sitio, el panel taparía el control.</summary>
    public static bool Covers(PanelSpot spot, double width, double height, Rect view, Rect t)
    {
        var top = spot.FromBottom ? view.Height - spot.Edge - height : spot.Edge;
        return t.X - RingMargin < spot.X + width && t.X + t.Width + RingMargin > spot.X && t.Y - RingMargin < top + height && t.Y + t.Height + RingMargin > top;
    }

    /// <summary>La esquina siguiente a la más cercana, en el sentido de las agujas del reloj. Si el panel ocupa todo el ancho, solo cambia de arriba abajo.</summary>
    public static PanelSpot NextCorner(PanelSpot spot, double width, double height, Rect view)
    {
        double left = Edge, right = Math.Max(Edge, view.Width - width - Edge);
        PanelSpot[] corners = [new(left, Edge, true), new(left, Edge, false), new(right, Edge, false), new(right, Edge, true)];
        var nearest = Array.FindIndex(corners, c => c.FromBottom == spot.FromBottom && c.X == (spot.X - left <= right - spot.X ? left : right));
        var next = corners[(nearest + 1) % 4];
        return next == corners[nearest] ? corners[(nearest + 2) % 4] : next;
    }

    /// <summary>El control se ve entero junto al panel compacto. Si no, conviene desplazarlo al principio de su contenedor.</summary>
    public static bool Fits(Rect t, Rect view, Rect toggle) => t.Y + t.Height + RingMargin <= view.Height - 10 - Compact(view) || t.Y - RingMargin >= 10 + Compact(view) || Choose(t, view, toggle).Placement is PanelPlacement.Bottom or PanelPlacement.Top;
}
