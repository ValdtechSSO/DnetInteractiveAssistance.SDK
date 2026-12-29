using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Playwright;

namespace E2E.Tests;

/// <summary>Servidor y navegador reales, compartidos por las pruebas. Cada prueba usa un contexto de navegador propio.</summary>
public sealed class SaasFixture : IAsyncLifetime
{
    private Process server = null!;
    private IPlaywright playwright = null!;
    public IBrowser Browser { get; private set; } = null!;
    public string Url { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var root = Environment.GetEnvironmentVariable("IA_E2E_CLIENT") ?? throw new InvalidOperationException("Ejecuta tests/run-e2e.sh.");
        using (var listener = new TcpListener(IPAddress.Loopback, 0)) { listener.Start(); Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"; }
        server = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("IA_E2E_SERVER")!, $"--urls {Url} --ClientRoot \"{root}\" --Logging:LogLevel:Default=Warning{(Environment.GetEnvironmentVariable("IA_E2E_MAP") is { Length: > 0 } map ? $" --Map \"{map}\"" : "")}") { UseShellExecute = false })!;
        using var http = new HttpClient();
        for (var i = 0; ; i++)
        {
            try { await http.GetAsync(Url); break; }
            catch (HttpRequestException) when (i < 100) { await Task.Delay(50); }
        }
        playwright = await Playwright.CreateAsync();
        var type = playwright[Environment.GetEnvironmentVariable("IA_E2E_BROWSER") ?? "chromium"];
        try { Browser = await type.LaunchAsync(new() { Timeout = 20_000 }); }
        catch
        {
            server.Kill(); // xUnit no llama a DisposeAsync si la inicialización falla
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        playwright.Dispose();
        server.Kill();
        await server.WaitForExitAsync();
    }
}

/// <summary>Página de un usuario ficticio, con los mensajes enviados y los errores de consola.</summary>
public class SaasPage : IAsyncDisposable
{
    private readonly IBrowserContext context;
    public IPage Page { get; }
    public List<string> Sent { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> Sockets { get; } = [];

    internal SaasPage(IBrowserContext context, IPage page)
    {
        (this.context, Page) = (context, page);
        page.WebSocket += (_, socket) =>
        {
            Sockets.Add(socket.Url);
            socket.FrameSent += (_, frame) => { lock (Sent) Sent.Add(frame.Text ?? ""); };
        };
        // WebKit en macOS avisa así de una conexión que la página ya había cerrado; no afecta al funcionamiento.
        var closing = context.Browser!.BrowserType.Name == "webkit" ? "Socket is not connected" : null;
        page.Console += (_, message) => { if (message.Type == "error" && (closing is null || !message.Text.EndsWith(closing, StringComparison.Ordinal))) Errors.Add(message.Text); };
        page.PageError += (_, error) => Errors.Add(error);
    }

    public static async Task<SaasPage> OpenAsync(SaasFixture saas, string user, BrowserNewContextOptions? options = null)
    {
        var context = await saas.Browser.NewContextAsync(options);
        context.SetDefaultTimeout(10_000);
        var saasPage = new SaasPage(context, await context.NewPageAsync());
        await saasPage.Page.GotoAsync($"{saas.Url}/login/{user}");
        try { await saasPage.Page.Locator(".ia-toggle").WaitForAsync(new() { Timeout = 5_000 }); }
        catch (TimeoutException) { Assert.Fail("La aplicación no arrancó: " + string.Join(" | ", saasPage.Errors)); }
        return saasPage;
    }

    /// <summary>Entradas del menú real de AdminLayout.</summary>
    public const string Group = "nav > ul > li > .dnet-tree-cmp-link:has-text('Ventas')";
    public const string Customers = ".width-child > li > .dnet-tree-cmp-link:has(a[href='/customers'])";

    public async Task OpenCustomersAsync()
    {
        if (await this[".dnet-header .dnet-menu-button"].IsVisibleAsync()) await this[".dnet-header .dnet-menu-button"].ClickAsync();
        await this[Group].ClickAsync();
        await this[Customers].ClickAsync();
        await this["#customer-new"].WaitForAsync();
    }

    public ILocator this[string selector] => Page.Locator(selector);
    public ILocator this[string selector, string text] => Page.Locator(selector, new() { HasText = text });
    public void AssertNoErrors() => Assert.True(Errors.Count == 0, string.Join(" | ", Errors));
    public ILocator Said(string text) => Page.Locator(".ia-agent", new() { HasText = text });

    /// <summary>Espera un mensaje del asistente. Si no llega, muestra la conversación y los errores.</summary>
    public async Task HearsAsync(string text, int timeout = 8_000)
    {
        try { await Said(text).First.WaitForAsync(new() { Timeout = timeout }); }
        catch (TimeoutException)
        {
            Assert.Fail($"No dijo «{text}». Estado: {await this[".ia-status"].InnerTextAsync()}. Conversación: [{string.Join(" | ", await this[".ia-log p"].AllInnerTextsAsync())}]. Errores: [{string.Join(" | ", Errors)}]");
        }
    }

    public async Task AskAsync(string text)
    {
        if (await this[".ia-panel"].CountAsync() == 0) await this[".ia-toggle"].ClickAsync();
        await this[".ia-input"].FillAsync(text);
        await this[".ia-input"].PressAsync("Enter");
    }

    /// <summary>El resaltado rodea de verdad al elemento.</summary>
    private IPage? reader;

    public async Task AssertPointsAtAsync(string selector)
    {
        await this[".ia-highlight"].WaitForAsync();
        for (var i = 0; ; i++)
        {
            var target = (await this[selector].BoundingBoxAsync())!;
            var ring = await this[".ia-highlight"].BoundingBoxAsync();
            if (ring is not null && ring.X <= target.X && ring.Y <= target.Y && ring.X + ring.Width >= target.X + target.Width && ring.Y + ring.Height >= target.Y + target.Height
                && ring.Width < target.Width + 30 && ring.Height < target.Height + 30 && await IsDrawnAsync(ring)) return;
            if (i == 40) Assert.Fail($"El resaltado ({ring?.X},{ring?.Y} {ring?.Width}x{ring?.Height}) no rodea a {selector} ({target.X},{target.Y} {target.Width}x{target.Height}).");
            await Task.Delay(50);
        }
    }

    // La posición que da el navegador puede no ser la que dibuja: se busca el color del borde en una captura.
    private async Task<bool> IsDrawnAsync(LocatorBoundingBoxResult ring)
    {
        var color = await this[".ia-highlight"].EvaluateAsync<string>("e => getComputedStyle(e).borderTopColor");
        var image = Convert.ToBase64String(await Page.ScreenshotAsync(new() { Scale = ScreenshotScale.Css }));
        reader ??= await context.Browser!.NewPageAsync(); // en su propio contexto: no toca la página que se prueba
        return await reader.EvaluateAsync<bool>("""
            async ([image, color, x, y, w, h]) => {
                const i = new Image(); i.src = "data:image/png;base64," + image; await i.decode();
                const g = Object.assign(document.createElement("canvas"), { width: i.width, height: i.height }).getContext("2d"); g.drawImage(i, 0, 0);
                const wanted = color.match(/\d+/g).slice(0, 3).map(Number);
                const sides = [[x + 1.5, y + h / 2], [x + w - 1.5, y + h / 2], [x + w / 2, y + 1.5], [x + w / 2, y + h - 1.5]];
                return sides.filter(([a, b]) => { const p = g.getImageData(a, b, 1, 1).data; return wanted.every((c, k) => Math.abs(c - p[k]) < 30); }).length >= 2;
            }
            """, new object[] { image, color, (double)ring.X, (double)ring.Y, (double)ring.Width, (double)ring.Height });
    }

    public async ValueTask DisposeAsync()
    {
        if (reader is not null) await reader.CloseAsync();
        await context.DisposeAsync();
    }
}
