using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using SemaTrail.Contracts.Runtime;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace E2E.Tests;

// Una clase por grupo: xUnit las ejecuta en paralelo, cada una con su servidor y su navegador.
public class GuidedTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guidance_is_readable_while_the_cursor_moves_and_respects_reduced_motion(bool reduced)
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.Page.EmulateMediaAsync(new() { ReducedMotion = reduced ? ReducedMotion.Reduce : ReducedMotion.NoPreference });
        await p.Page.EvaluateAsync("""
            () => {
                window.stepEvidence = {};
                new MutationObserver(() => {
                    const cursor = document.querySelector('.ia-cursor');
                    if (!cursor || !document.querySelector('.ia-highlight') ||
                        !document.querySelector('.ia-log')?.innerText.includes('Primero abre «Ventas»') ||
                        window.stepEvidence.visible) return;
                    window.stepEvidence = {visible:true, duration:getComputedStyle(cursor).transitionDuration,
                        moving:cursor.getAnimations().some(a => a.transitionProperty === 'transform')};
                }).observe(document.body, {subtree:true, childList:true, characterData:true, attributes:true});
            }
            """);
        await p.AskAsync("¿Cómo creo un cliente?");
        await p.HearsAsync("Primero abre «Ventas»");
        await p.Page.WaitForFunctionAsync("() => window.stepEvidence.visible");
        Assert.Equal(!reduced, await p.Page.EvaluateAsync<bool>("window.stepEvidence.moving"));
        Assert.Equal(reduced, await p.Page.EvaluateAsync<bool>("window.stepEvidence.duration === '0s'"));
        await p.AssertPointsAtAsync(SaasPage.Group);
        await p[".ia-stop"].ClickAsync();
        await Expect(p[".ia-cursor"]).ToHaveCountAsync(0);
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
        p.AssertNoErrors();
    }

    [Fact]
    public async Task Guided_flow_points_at_real_controls_and_only_the_user_acts()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        Assert.Empty(p.Sockets); // no hay red de asistencia hasta que se pregunta
        var trace = new LegacyTrace(p.Page);
        await p.Page.EvaluateAsync("""
            () => document.addEventListener('transitionrun', e => {
                if (e.target.matches('.ia-cursor') && e.propertyName === 'transform') window.cursorMoved = true;
            })
            """);
        await p.AskAsync("¿Cómo creo un cliente?");
        await p.HearsAsync("Primero abre «Ventas»");
        await p.Page.WaitForFunctionAsync("() => matchMedia('(prefers-reduced-motion: reduce)').matches || window.cursorMoved === true");
        await p.AssertPointsAtAsync(SaasPage.Group);
        await p[SaasPage.Group].ClickAsync();
        await p.HearsAsync("Abre «Clientes»");
        await p.AssertPointsAtAsync(SaasPage.Customers);
        Assert.EndsWith("/", p.Page.Url);

        await p[SaasPage.Customers].ClickAsync();
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await p.AssertPointsAtAsync("#customer-new");
        await p["#customer-new"].ClickAsync();
        await p.HearsAsync("Completa «Nombre»");
        await p.AssertPointsAtAsync("#customer-name");

        await p.AskAsync("¿Es obligatorio el correo?");
        await p.HearsAsync("no marca «Correo» como obligatorio");
        await Expect(p.Said("Completa «Nombre»")).ToHaveCountAsync(2); // retoma el mismo paso

        await p["#customer-name"].FillAsync("Persona Inventada");
        await p["#customer-name"].PressAsync("Tab");
        await p.HearsAsync("pulsa «Guardar»");
        await p.AssertPointsAtAsync("#customer-save");
        await Expect(p["#customer-list [role=gridcell]", "Persona Inventada"]).ToHaveCountAsync(0);
        await p["#customer-save"].ClickAsync();
        await p.HearsAsync("Has completado «Crear cliente».");
        await Expect(p["#customer-list [role=gridcell]", "Persona Inventada"]).ToHaveCountAsync(1);

        Assert.Single(p.Sockets);
        Assert.NotEmpty(p.Sent);
        Assert.DoesNotContain(p.Sent, m => m.Contains("Inventada", StringComparison.Ordinal));
        await p[".ia-stop"].ClickAsync();
        var messages = await trace.ReadAsync("guided");
        Assert.NotNull(messages.OfType<UserMessage>().First().State);
        Assert.All(messages.OfType<UserMessage>().Skip(1), m => Assert.Null(m.State));
        Assert.Contains(messages, m => m is UiSnapshot { Activations.Count: > 0 } or CommandResult { State.Activations.Count: > 0 });
        Assert.Contains(messages, m => m is CommandResult { Status: CommandStatus.Succeeded, Result.Event: "scopeActive" });
        p.AssertNoErrors();
    }

    [Fact]
    public async Task Unknown_and_ambiguous_requests_do_not_point_until_the_user_chooses()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        var trace = new LegacyTrace(p.Page);
        await p.AskAsync("¿Cómo calculo la órbita lunar?");
        await p.HearsAsync("Eso todavía no sé explicarlo");
        await p.AskAsync("Crear cliente o importar clientes");
        await p.HearsAsync("¿A cuál de estas te refieres");
        await p.AskAsync("Crear");
        await p.HearsAsync("Primero abre «Ventas»");
        await p.AssertPointsAtAsync(SaasPage.Group);
        await p[".ia-pause"].ClickAsync();
        await Expect(p[".ia-pause"]).ToHaveTextAsync("Reanudar");
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
        await p[".ia-pause"].ClickAsync();
        await p.AssertPointsAtAsync(SaasPage.Group);
        await p[".ia-stop"].ClickAsync();

        Assert.Single(p.Sockets);
        var messages = await trace.ReadAsync("clarification");
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
        await Expect(p[".ia-cursor"]).ToHaveCountAsync(0);
        var choice = Array.FindIndex(messages, m => m is UserMessage { Text: "Crear" });
        Assert.True(choice > 0);
        Assert.All(messages.Take(choice).OfType<AgentCommand>(), c =>
        {
            Assert.Contains(c.Action, new[] { CommandNames.GetUiState, CommandNames.Explain });
            Assert.Null(c.Target);
        });
        Assert.Contains(messages.Skip(choice), m => m is AgentCommand { Action: CommandNames.Highlight or CommandNames.ExecuteSequence });
        Assert.Contains(messages, m => m is Pause);
        Assert.Contains(messages, m => m is Resume);
        p.AssertNoErrors();
    }

    [Theory]
    [InlineData(390, 760)]
    [InlineData(1280, 800)]
    public async Task The_ring_follows_scroll_and_resize(int width, int height)
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor", new() { ViewportSize = new() { Width = width, Height = height }, ReducedMotion = ReducedMotion.Reduce });
        await p.OpenCustomersAsync();
        await p.AskAsync("nuevo cliente");
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await p.Page.EvaluateAsync("document.querySelector('.dnet-desktop-content').scrollTop = 60");
        await p.AssertPointsAtAsync("#customer-new");
        await p.Page.EvaluateAsync("document.querySelector('.page').style.cssText = 'width:2400px;padding-left:200px'; document.querySelector('.dnet-desktop-content').scrollLeft = 120"); // también en horizontal
        await p.AssertPointsAtAsync("#customer-new");
        await p.Page.EvaluateAsync("document.querySelector('.page').style.cssText = ''; document.querySelector('.dnet-desktop-content').scrollLeft = 0");
        await p.Page.SetViewportSizeAsync(width - 40, height - 60);
        await p.AssertPointsAtAsync("#customer-new");
        await p["#customer-new"].ClickAsync(); // el resaltado no intercepta el puntero
        await p.HearsAsync("Completa «Nombre»");
    }
}

public class DemonstrationTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    [Fact]
    public async Task Demonstration_creates_sample_data_only_in_the_sandbox()
    {
        await using var p = await SaasPage.OpenAsync(saas, "demo");
        const string Count = "fetch('/api/customers').then(r => r.json()).then(c => c.filter(x => x.name === 'Cliente de prueba').length)";
        var before = await p.Page.EvaluateAsync<int>(Count);
        await p.AskAsync("crear un cliente");
        await p.HearsAsync("Has completado «Crear cliente».", 15_000);
        await Expect(p["#customer-list [role=gridcell]", "Cliente de prueba"]).ToHaveCountAsync(before + 1); // una sola escritura, visible en la lista
        await using var other = await SaasPage.OpenAsync(saas, "editor");
        await other.OpenCustomersAsync();
        await Expect(other["#customer-list [role=gridcell]", "Acme Ficticia"]).ToHaveCountAsync(1);
        await Expect(other["#customer-list [role=gridcell]", "Cliente de prueba"]).ToHaveCountAsync(0);
        p.AssertNoErrors();
    }

    [Fact]
    public async Task Touching_the_page_during_a_demonstration_pauses_it()
    {
        await using var p = await SaasPage.OpenAsync(saas, "demo");
        await p.AskAsync("crear un cliente");
        await p[".ia-cursor"].WaitForAsync();
        await p.Page.Mouse.ClickAsync(420, 500);
        await Expect(p[".ia-pause"]).ToHaveTextAsync("Reanudar");
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
        await p[".ia-pause"].ClickAsync();
        await p.HearsAsync("Has completado", 15_000);
    }
}

public class BoundaryTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    [Fact]
    public async Task Unknown_api_routes_do_not_fall_back_to_the_app()
    {
        using var http = new HttpClient();
        var uri = saas.Url + "/unknown-adapter";
        using var post = await http.PostAsync(uri, null);
        Assert.Contains((int)post.StatusCode, new[] { 404, 405 });
        http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        using var stream = await http.GetAsync(uri);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, stream.StatusCode);
    }

    [Fact]
    public async Task The_backend_still_decides_and_the_assistant_does_not_offer_what_is_restricted()
    {
        await using var p = await SaasPage.OpenAsync(saas, "reader");
        await p.AskAsync("¿Cómo creo un cliente?");
        await p.HearsAsync("No tienes permiso para esa operación");
        await p.OpenCustomersAsync();
        await p["#customer-new"].ClickAsync();
        await p["#customer-name"].FillAsync("X");
        await p["#customer-save"].ClickAsync();
        await Expect(p["#customer-error"]).ToHaveTextAsync("No tienes permiso para crear clientes.");
    }

    [Fact]
    public async Task Stop_and_escape_remove_the_help_and_leave_the_app_working()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        foreach (var escape in new[] { false, true })
        {
            await p.AskAsync("nuevo cliente");
            await p[".ia-highlight"].WaitForAsync();
            if (escape) await p[".ia-input"].PressAsync("Escape");
            else await p[".ia-stop"].ClickAsync();
            await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
            await Expect(p[".ia-cursor"]).ToHaveCountAsync(0);
            await Expect(p[".ia-stop"]).ToHaveCountAsync(0);
        }
        await p.OpenCustomersAsync();
        await Expect(p["#customer-new"]).ToBeVisibleAsync();
        Assert.Equal(2, p.Sockets.Count);
        p.AssertNoErrors();
    }

    [Fact]
    public async Task A_socket_from_another_origin_or_without_identity_is_refused()
    {
        var uri = new Uri(saas.Url.Replace("http", "ws") + "/assistance");
        using var anonymous = new System.Net.WebSockets.ClientWebSocket();
        anonymous.Options.SetRequestHeader("Origin", saas.Url);
        await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(() => anonymous.ConnectAsync(uri, default));

        var cookies = new System.Net.CookieContainer();
        using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies });
        await http.GetAsync(saas.Url + "/login/editor");
        foreach (var (origin, accepted) in new[] { ("https://example.com", false), (saas.Url, true) })
        {
            using var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.Cookies = cookies;
            socket.Options.SetRequestHeader("Origin", origin);
            if (accepted) await socket.ConnectAsync(uri, default);
            else await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(() => socket.ConnectAsync(uri, default));
        }
    }
}

public class ResponsiveTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    [Fact]
    public async Task On_a_phone_the_menu_is_opened_level_by_level()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor", new() { ViewportSize = new() { Width = 390, Height = 760 }, HasTouch = true });
        await p.AskAsync("nuevo cliente");
        await p.HearsAsync("Primero abre «Abrir menú de navegación»");
        await p.AssertPointsAtAsync(".dnet-header .dnet-menu-button");
        await p[".dnet-header .dnet-menu-button"].TapAsync();
        await p.HearsAsync("Primero abre «Ventas»");
        await p.AssertPointsAtAsync(SaasPage.Group);
        await p[SaasPage.Group].TapAsync();
        await p.HearsAsync("Abre «Clientes»");
        await p.AssertPointsAtAsync(SaasPage.Customers);
        await p[SaasPage.Customers].TapAsync();
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await p.AssertPointsAtAsync("#customer-new");
        await Expect(p.Said("Pulsa «Nuevo cliente»")).ToBeInViewportAsync(); // la conversación baja sola hasta el paso actual
        await Expect(p[".ia-toggle"]).ToBeHiddenAsync(); // con el panel abierto no tapa nada
        p.AssertNoErrors();
    }

    [Fact]
    public async Task In_the_minified_menu_hovering_shows_the_entry()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p[".desktop-minify-menu"].ClickAsync();
        await p.AskAsync("nuevo cliente");
        await p.HearsAsync("Primero abre «Ventas»");
        await p["nav > ul > li:nth-child(2)"].HoverAsync();
        await p.HearsAsync("Abre «Clientes»");
        await p.AssertPointsAtAsync(SaasPage.Customers);
        await p[SaasPage.Customers].ClickAsync();
        await p.HearsAsync("Pulsa «Nuevo cliente»");
    }

    [Fact]
    public async Task The_ring_is_not_painted_over_other_content_when_the_control_scrolls_out()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p.AskAsync("nuevo cliente");
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await p.AssertPointsAtAsync("#customer-new");
        Assert.True(await RingIsPaintedAsync(p));
        // El control sale por arriba de su contenedor y queda, en coordenadas, sobre la cabecera.
        await p.Page.EvaluateAsync("const c = document.querySelector('.dnet-desktop-content'), t = document.querySelector('#customer-new'); c.scrollTop += t.getBoundingClientRect().bottom - c.getBoundingClientRect().top + 8");
        await p.Page.WaitForTimeoutAsync(200);
        Assert.False(await RingIsPaintedAsync(p));
        await p.Page.EvaluateAsync("document.querySelector('.dnet-desktop-content').scrollTop = 0");
        await p.AssertPointsAtAsync("#customer-new");
        Assert.True(await RingIsPaintedAsync(p));
    }

    // Una captura no cambia al ocultar el anillo si no estaba pintado.
    private static async Task<bool> RingIsPaintedAsync(SaasPage p)
    {
        // Con opacity y no con display: quitar el elemento reinicia la compensación de scroll del navegador y lo mueve.
        const string Opacity = "d => document.querySelectorAll('.ia-highlight, .ia-cursor').forEach(e => e.style.opacity = d)";
        // Solo su zona: el resto de la página puede variar un nivel de color entre dos capturas iguales.
        var ring = (await p[".ia-highlight"].BoundingBoxAsync())!;
        var clip = new PageScreenshotOptions { Clip = new() { X = Math.Max(0, ring.X - 6), Y = Math.Max(0, ring.Y - 6), Width = ring.Width + 12, Height = ring.Height + 12 } };
        var with = await p.Page.ScreenshotAsync(clip);
        await p.Page.EvaluateAsync(Opacity, "0");
        var without = await p.Page.ScreenshotAsync(clip);
        await p.Page.EvaluateAsync(Opacity, "");
        return !with.AsSpan().SequenceEqual(without);
    }

    // El zoom del navegador reduce la ventana en píxeles CSS y aumenta la densidad.
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task With_browser_zoom_the_flow_stays_usable(int zoom)
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor", new() { ViewportSize = new() { Width = 1280 / zoom, Height = 1024 / zoom }, DeviceScaleFactor = zoom });
        await p.Page.EvaluateAsync("history.pushState(null, '', '/customers'); dispatchEvent(new PopStateEvent('popstate'))");
        await p["#customer-new"].WaitForAsync();
        await p.AskAsync("nuevo cliente");
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await p.AssertPointsAtAsync("#customer-new");
        await p["#customer-new"].ClickAsync(); // Playwright falla si el panel lo tapa
        await p.HearsAsync("Completa «Nombre»");
        await p.AssertPointsAtAsync("#customer-name");
        await p["#customer-name"].ClickAsync();
        // Compacto, los botones caben enteros: el panel recorta lo que sobresale.
        Assert.True(await p.Page.EvaluateAsync<bool>("document.querySelector('.ia-stop').getBoundingClientRect().bottom < document.querySelector('.ia-panel').getBoundingClientRect().bottom"), "Botones recortados");
        Assert.True(await p.Page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), "Desplazamiento horizontal");
    }
}

public class MovablePanelTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    private static async Task<(float X, float Y, float Right, float Bottom)> PanelAsync(SaasPage p)
    {
        var b = (await p[".ia-panel"].BoundingBoxAsync())!;
        return (b.X, b.Y, b.X + b.Width, b.Y + b.Height);
    }

    private static async Task DragAsync(SaasPage p, float dx, float dy, string from = ".ia-grip strong")
    {
        var grip = (await p[from].BoundingBoxAsync())!;
        var (x, y) = (grip.X + 10, grip.Y + grip.Height / 2);
        await p.Page.Mouse.MoveAsync(x, y);
        await p.Page.Mouse.DownAsync();
        await p.Page.Mouse.MoveAsync(x + dx, y + dy, new() { Steps = 8 });
        await p.Page.Mouse.UpAsync();
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string message)
    {
        for (var i = 0; !await condition(); i++)
        {
            if (i == 60) Assert.Fail(message);
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task The_panel_stays_where_the_user_drops_it_and_never_leaves_the_window()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p[".ia-toggle"].ClickAsync();
        await p[".ia-input"].FillAsync("sin enviar");
        var before = await PanelAsync(p);
        await DragAsync(p, -300, -120);
        var after = await PanelAsync(p);
        Assert.Equal((before.X - 300, before.Y - 120), (after.X, after.Y), new Near());
        Assert.Equal("sin enviar", await p[".ia-input"].InputValueAsync());

        await DragAsync(p, -3000, -3000); // el puntero sale de la ventana
        var corner = await PanelAsync(p);
        Assert.Equal((10f, 10f), (corner.X, corner.Y), new Near());
        await DragAsync(p, 500, 100); // no arrastra la distancia sobrante
        Assert.Equal((510f, 110f), ((await PanelAsync(p)).X, (await PanelAsync(p)).Y), new Near());

        await p.Page.SetViewportSizeAsync(700, 720);
        await UntilAsync(async () => (await PanelAsync(p)).Right <= 700, "Se sale de la ventana al estrecharla.");
        await p.Page.SetViewportSizeAsync(1280, 720);
        await UntilAsync(async () => Math.Abs((await PanelAsync(p)).X - 510) < 2, "No vuelve a su sitio al ensancharla.");

        // Al soltarlo sobre el botón de mover, el clic que envía el navegador no lo manda a una esquina; el siguiente sí.
        await DragAsync(p, 0, 40, ".ia-move");
        Assert.Equal((510f, 150f), ((await PanelAsync(p)).X, (await PanelAsync(p)).Y), new Near());
        await DragAsync(p, 0, -40, ".ia-move");

        // Cerrar y abrir conserva el sitio; el botón devuelve el automático.
        await p[".ia-close"].ClickAsync();
        await p[".ia-toggle"].ClickAsync();
        Assert.Equal(510, (await PanelAsync(p)).X, 2f);
        await p[".ia-auto"].ClickAsync();
        Assert.Equal(before.X, (await PanelAsync(p)).X, 2f);
        await Expect(p[".ia-auto"]).ToHaveCountAsync(0);
        p.AssertNoErrors();
    }

    [Fact]
    public async Task It_steps_aside_only_while_it_would_cover_the_control()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p.AskAsync("nuevo cliente");
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await p.AssertPointsAtAsync("#customer-new");
        var (panel, control) = (await PanelAsync(p), (await p["#customer-new"].BoundingBoxAsync())!);
        await DragAsync(p, control.X - panel.X - 20, control.Y - panel.Y - 60); // lo suelta encima
        async Task<bool> Clear() => await PanelAsync(p) is var b && (b.X > control.X + control.Width || b.Right < control.X || b.Y > control.Y + control.Height || b.Bottom < control.Y);
        await UntilAsync(Clear, "El panel tapa el control.");
        await p["#customer-new"].ClickAsync(); // Playwright falla si algo lo tapa
        await p.HearsAsync("Completa «Nombre»");
        await p.AssertPointsAtAsync("#customer-name");
        await p[".ia-stop"].ClickAsync();
        await UntilAsync(async () => Math.Abs((await PanelAsync(p)).X - Math.Max(10, control.X - 20)) < 2, "No vuelve al sitio elegido.");
        p.AssertNoErrors();
    }

    [Fact]
    public async Task With_the_keyboard_it_goes_from_corner_to_corner()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p[".ia-toggle"].ClickAsync();
        await p[".ia-move"].FocusAsync();
        var view = p.Page.ViewportSize!;
        foreach (var (left, top) in new[] { (true, false), (true, true), (false, true), (false, false) })
        {
            await p.Page.Keyboard.PressAsync("Enter");
            await UntilAsync(async () => await PanelAsync(p) is var b && Math.Abs(left ? b.X - 10 : view.Width - 10 - b.Right) < 2 && Math.Abs(top ? b.Y - 10 : view.Height - 10 - b.Bottom) < 2, $"No llega a la esquina ({left}, {top}).");
        }
        await p.Page.Keyboard.PressAsync(saas.Browser.BrowserType.Name == "webkit" ? "Alt+Tab" : "Tab");
        await Expect(p[".ia-auto"]).ToBeFocusedAsync();
        await p.Page.Keyboard.PressAsync("Enter");
        await Expect(p[".ia-move"]).ToBeFocusedAsync(); // el botón pulsado desaparece y el foco no se pierde
        p.AssertNoErrors();
    }

    [Fact]
    public async Task On_a_phone_a_finger_moves_it_without_scrolling_the_page()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor", new() { ViewportSize = new() { Width = 390, Height = 760 }, HasTouch = true });
        await p[".ia-toggle"].TapAsync();
        var before = await PanelAsync(p);
        if (p.Page.Context.Browser!.BrowserType.Name == "chromium")
        {
            // Un toque real: si el navegador lo toma como desplazamiento, lo cancela.
            var grip = (await p[".ia-grip strong"].BoundingBoxAsync())!;
            var cdp = await p.Page.Context.NewCDPSessionAsync(p.Page);
            Task Touch(string type, params object[] points) => cdp.SendAsync("Input.dispatchTouchEvent", new() { ["type"] = type, ["touchPoints"] = points });
            var (x, y) = (Math.Round(grip.X + 10d), Math.Round(grip.Y + 10d));
            await Touch("touchStart", new { x, y });
            for (var i = 1; i <= 10; i++) await Touch("touchMove", new { x = x + 2 * i, y = y - 20 * i });
            await Touch("touchEnd");
        }
        else await DragAsync(p, 20, -200);
        var after = await PanelAsync(p);
        Assert.Equal((10f, before.Y - 200), (after.X, after.Y), new Near()); // ocupa el ancho: solo sube y baja
        p.AssertNoErrors();
    }

    private sealed class Near : IEqualityComparer<(float, float)>
    {
        public bool Equals((float, float) a, (float, float) b) => Math.Abs(a.Item1 - b.Item1) < 2 && Math.Abs(a.Item2 - b.Item2) < 2;
        public int GetHashCode((float, float) v) => 0;
    }
}

public class AccessibilityTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    [Theory]
    [InlineData(ColorScheme.Light)]
    [InlineData(ColorScheme.Dark)]
    public async Task The_panel_has_no_axe_violations(ColorScheme scheme)
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor", new() { ColorScheme = scheme });
        await p.OpenCustomersAsync();
        await p.AskAsync("nuevo cliente");
        await p[".ia-goto"].WaitForAsync();
        var result = await p.Page.RunAxe(new AxeRunContext { Include = [new AxeSelector(".ia-root")] });
        Assert.True(result.Violations.Length == 0, string.Join("\n", result.Violations.Select(v => $"{v.Id}: {v.Help} {string.Join(" | ", v.Nodes.Select(n => n.Html))}")));
        Assert.NotEmpty(result.Passes);
    }

    [Fact]
    public async Task Assistive_technology_gets_names_roles_and_announcements()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p.AskAsync("nuevo cliente");
        await p[".ia-goto"].WaitForAsync();
        await Expect(p[".ia-root"]).ToMatchAriaSnapshotAsync("""
            - region "Ayuda":
              - strong: Ayuda
              - status: Esperando a que completes el paso
              - button "Mover a otra esquina o arrastrar"
              - button "Cerrar"
              - log "Ayuda":
                - paragraph: "Tú: nuevo cliente"
                - paragraph: Pulsa «Nuevo cliente».
              - textbox "¿Qué quieres hacer?"
              - button "Preguntar"
              - button "Ir al control"
              - button "Pausar"
              - button "Detener"
              - paragraph: La ayuda puede equivocarse.
            """);
    }

    [Fact]
    public async Task The_whole_flow_works_with_the_keyboard_and_focus_is_never_stolen()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p[".ia-toggle"].FocusAsync();
        await p.Page.Keyboard.PressAsync("Enter");
        await Expect(p[".ia-input"]).ToBeFocusedAsync();
        await p.Page.Keyboard.TypeAsync("nuevo cliente");
        await p.Page.Keyboard.PressAsync("Enter");
        await p.HearsAsync("Pulsa «Nuevo cliente»");
        await Expect(p[".ia-input"]).ToBeFocusedAsync(); // señalar y explicar no mueve el foco
        // Safari solo recorre los botones con Opción+Tab, salvo que el usuario cambie el ajuste.
        var next = saas.Browser.BrowserType.Name == "webkit" ? "Alt+Tab" : "Tab";
        await p.Page.Keyboard.PressAsync(next);
        await p.Page.Keyboard.PressAsync(next);
        await Expect(p[".ia-goto"]).ToBeFocusedAsync();
        await p.Page.Keyboard.PressAsync("Enter");
        await Expect(p["#customer-new"]).ToBeFocusedAsync();
        await p.Page.Keyboard.PressAsync("Enter");
        await p.HearsAsync("Completa «Nombre»");
        await p[".ia-goto"].FocusAsync();
        await p.Page.Keyboard.PressAsync("Enter");
        await Expect(p["#customer-name"]).ToBeFocusedAsync();
        await p.Page.Keyboard.TypeAsync("Persona de teclado");
        await p.Page.Keyboard.PressAsync("Tab");
        await p.HearsAsync("pulsa «Guardar»");

        await p[".ia-close"].FocusAsync();
        await p.Page.Keyboard.PressAsync("Enter");
        await Expect(p[".ia-toggle"]).ToBeFocusedAsync();
    }
}
