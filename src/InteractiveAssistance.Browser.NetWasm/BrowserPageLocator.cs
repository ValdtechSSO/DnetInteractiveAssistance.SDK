using System.Runtime.InteropServices.JavaScript;
using InteractiveAssistance.Core;

namespace InteractiveAssistance.Browser.NetWasm;

/// <summary>Busca en la página los controles que describe el archivo de objetivos publicado con la aplicación.</summary>
public sealed class BrowserPageLocator : IPageLocator, IPageNodeProbe
{
    private readonly JSObject page;

    private BrowserPageLocator(JSObject page) => (this.page, Targets) = (page, PageFormat.Targets(Js.Names(page)));

    /// <summary>Descarga el archivo, del mismo origen que la aplicación, y empieza a observar. Lanza <see cref="IOException"/> si no puede.</summary>
    public static ValueTask<IPageLocator> OpenAsync(string address, CancellationToken cancellationToken = default) =>
        address.Contains("//", StringComparison.Ordinal) ? throw new ArgumentException("The targets file must come from the app itself.", nameof(address)) : LoadAsync(address, cancellationToken);

    /// <summary>
    /// Lo mismo, con una dirección completa. Es para la ayuda que se sirve aparte: el archivo debe venir del mismo servidor del que la página ya ha
    /// cargado la ayuda, y de ningún otro.
    /// </summary>
    public static ValueTask<IPageLocator> OpenAsync(Uri address, CancellationToken cancellationToken = default) => LoadAsync(address.AbsoluteUri, cancellationToken);

    private static async ValueTask<IPageLocator> LoadAsync(string address, CancellationToken cancellationToken)
    {
        try { return new BrowserPageLocator(await BrowserOpening.OpenAsync(address, url => Js.Open(url), value => Js.Close(value), cancellationToken)); }
        catch (JSException) { throw new IOException("The targets file could not be loaded."); }
    }

    /// <inheritdoc />
    public IReadOnlyList<PageTarget> Targets { get; }
    /// <inheritdoc />
    public IReadOnlyList<PageControl> Scan() => PageFormat.Controls(Js.Scan(page));
    /// <inheritdoc />
    public async Task<int?> NextAsync() => await Js.Next(page) switch { "" => null, "changed" => -1, var index => int.Parse(index, System.Globalization.CultureInfo.InvariantCulture) };
    /// <inheritdoc />
    public (double X, double Y, double Width, double Height) Measure(int node) => PageFormat.Box(Js.Rect(page, node));
    /// <inheritdoc />
    public void Reveal(int node, string block) => Js.Reveal(page, node, block);
    /// <inheritdoc />
    public void Mark(int node, bool on) => Js.Mark(page, node, on);
    /// <inheritdoc />
    public bool HasMarker(int node, string marker) => Js.HasMarker(page, node, marker);
    /// <inheritdoc />
    public void Focus(int node) => Js.Focus(page, node);
    /// <inheritdoc />
    public void Dispose() => Js.Close(page);

    private static class Js
    {
        private const string Module = "interactiveassistance.page";

        [JSImport("open", Module)] public static extern Task<JSObject> Open(string url);
        [JSImport("names", Module)] public static extern string Names(JSObject page);
        [JSImport("scan", Module)] public static extern string Scan(JSObject page);
        [JSImport("next", Module)] public static extern Task<string> Next(JSObject page);
        [JSImport("rect", Module)] public static extern string Rect(JSObject page, int node);
        [JSImport("reveal", Module)] public static extern void Reveal(JSObject page, int node, string block);
        [JSImport("mark", Module)] public static extern void Mark(JSObject page, int node, bool on);
        [JSImport("hasMarker", Module)] public static extern bool HasMarker(JSObject page, int node, string marker);
        [JSImport("focus", Module)] public static extern void Focus(JSObject page, int node);
        [JSImport("close", Module)] public static extern void Close(JSObject page);
    }
}
