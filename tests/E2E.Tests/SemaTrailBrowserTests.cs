using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace E2E.Tests;

public sealed class SemaTrailBrowserTests : IAsyncLifetime
{
    private sealed class TrialFactAttribute : FactAttribute
    {
        public TrialFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("SEMATRAIL_TRIAL_SERVER") is null) Skip = "Ejecuta tests/run-sematrail-browser.sh";
        }
    }

    private static string Required(string key) => Environment.GetEnvironmentVariable(key) ?? throw new InvalidOperationException(key);
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string pem = Path.GetTempFileName();
    private Process? server;
    private IPlaywright? playwright;
    private IBrowser browser = null!;
    private string url = "";

    public async Task InitializeAsync()
    {
        try
        {
            var start = new ProcessStartInfo(Required("SEMATRAIL_TRIAL_SERVER")) { UseShellExecute = false, RedirectStandardOutput = true };
            start.Environment["SEMATRAIL_TRIAL_TOKEN"] = token;
            start.ArgumentList.Add("--ClientRoot");
            start.ArgumentList.Add(Required("IA_E2E_CLIENT"));
            start.ArgumentList.Add("--Map");
            start.ArgumentList.Add(Required("IA_E2E_MAP"));
            start.ArgumentList.Add("--PublicCert");
            start.ArgumentList.Add(pem);
            server = Process.Start(start)!;
            url = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) ?? "";
            Assert.StartsWith("https://127.0.0.1:", url);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync();
        }
        catch { await DisposeAsync(); throw; }
    }

    public async Task DisposeAsync()
    {
        if (server is { HasExited: false }) { server.Kill(); await server.WaitForExitAsync(); }
        server?.Dispose();
        File.Delete(pem);
        if (browser is not null) await browser.DisposeAsync();
        playwright?.Dispose();
    }

    private async Task<IBrowserContext> LoginAsync()
    {
        var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        context.SetDefaultTimeout(6000);
        await context.APIRequest.GetAsync(url + "/login/editor");
        return context;
    }

    private sealed class Tab(IBrowserContext context, IPage page) : SaasPage(context, page)
    {
        public readonly ConcurrentQueue<string> Commands = new();
        public int Writes;
        public async Task OpenAsync(string url)
        {
            Page.WebSocket += (_, socket) => socket.FrameReceived += (_, frame) =>
            {
                using var data = JsonDocument.Parse(frame.Text!);
                if (data.RootElement.GetProperty("type").GetString() != "agentCommand") return;
                var body = data.RootElement.GetProperty("body");
                var action = body.GetProperty("action").GetString()!;
                var id = body.TryGetProperty("target", out var target) ? target.GetProperty("id").GetString() : "";
                Commands.Enqueue((action + " " + id).TrimEnd());
            };
            Page.Request += (_, r) =>
            {
                if (r.Method == "POST" && r.Url == url + "/api/customers") Interlocked.Increment(ref Writes);
            };
            await Page.GotoAsync(url + "/customers");
            try { await this["#customer-new"].WaitForAsync(); }
            catch { AssertNoErrors(); throw; }
            await this[".ia-toggle"].ClickAsync();
        }

        public async Task CheckAsync()
        {
            var response = await Page.RunAndWaitForResponseAsync(() => this["button", "Consultar solicitud"].ClickAsync(),
                r => r.Url.EndsWith("/api/guide", StringComparison.Ordinal));
            Assert.Equal(200, response.Status);
            await response.FinishedAsync();
        }

        public async Task DecideAsync(bool approve = true)
        {
            for (int i = 0; i < 50 && !await this["button", "Autorizar aquí"].IsVisibleAsync(); i++)
            {
                await CheckAsync();
                await Task.Delay(50);
            }
            await this["button", approve ? "Autorizar aquí" : "Rechazar"].ClickAsync();
        }

        public async Task PointAsync(string text, string selector)
        {
            await HearsAsync(text, 5000);
            await this[".ia-next"].WaitForAsync();
            await AssertPointsAtAsync(selector);
        }

        public async Task CompleteAsync(string name)
        {
            await this["#customer-new"].ClickAsync();
            await PointAsync("Completa «Nombre»", "#customer-name");
            await Expect(this["#customer-name"]).ToHaveValueAsync("");
            await this["#customer-name"].FillAsync(name);
            await this["#customer-name"].PressAsync("Tab");
            await PointAsync("Revisa los datos", "#customer-save");
            Assert.Equal(0, Writes);
            await this["#customer-save"].ClickAsync();
            await this["#customer-list [role=gridcell]", name].WaitForAsync();
            Assert.Equal(1, Writes);
        }

        // Preserve the wire trace. Compare only the three effects covered by the historical guide.
        public string[] Guide() => Commands.SelectMany(command =>
            command.StartsWith("executeSequence ", StringComparison.Ordinal)
                ? new[] { "highlight " + command["executeSequence ".Length..], "explain " + command["executeSequence ".Length..], "waitForUser" }
                : new[] { command }).Where(c => c.StartsWith("highlight ", StringComparison.Ordinal) ||
                    c.StartsWith("explain ", StringComparison.Ordinal) || c == "waitForUser").ToArray();
    }

    private async Task<Tab> OpenAsync(IBrowserContext context)
    {
        var tab = new Tab(context, await context.NewPageAsync());
        await tab.OpenAsync(url);
        return tab;
    }

    private sealed class Agent : IDisposable
    {
        private readonly Process child;
        private readonly Task<string> output;
        private readonly ConcurrentQueue<string> observed = new();
        public int Received => observed.Count;
        public Agent(SemaTrailBrowserTests trial, bool checkRevocation = false)
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add("--import");
            start.ArgumentList.Add(new Uri(Required("SEMATRAIL_OBSERVER")).AbsoluteUri);
            start.ArgumentList.Add(Required("SEMATRAIL_TS_CLIENT"));
            start.ArgumentList.Add(trial.url.Replace("https://", "wss://", StringComparison.Ordinal) + "/assistance");
            start.Environment["NODE_EXTRA_CA_CERTS"] = trial.pem;
            start.Environment["SEMATRAIL_TOKEN"] = trial.token;
            start.Environment.Remove("SEMATRAIL_TEST_RECONNECT");
            if (checkRevocation) start.Environment["SEMATRAIL_TEST_RECONNECT"] = "1";
            child = Process.Start(start)!;
            child.ErrorDataReceived += (_, e) => { if (e.Data is "frame" or "leak" or "rejected getUiState" or "rejected proposeCommand") observed.Enqueue(e.Data); };
            child.BeginErrorReadLine();
            output = child.StandardOutput.ReadToEndAsync();
        }

        public async Task<string[]> EndAsync(params string[] outcomes)
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            var json = await output;
            using var result = JsonDocument.Parse(json);
            Assert.NotEmpty(observed);
            Assert.DoesNotContain("leak", observed);
            var outcome = result.RootElement.GetProperty("outcome").GetString();
            Assert.True(outcomes.Contains(outcome), json);
            if (outcome == "OBSERVED")
            {
                Assert.Equal(0, child.ExitCode);
                Assert.True(result.RootElement.GetProperty("stopped").GetBoolean());
            }
            return result.RootElement.GetProperty("trace").EnumerateArray().Select(e => e.GetString()!).ToArray();
        }

        public void AssertRevoked()
        {
            Assert.Contains("rejected getUiState", observed);
            Assert.Contains("rejected proposeCommand", observed);
        }

        public async Task CheckAsync(Func<Task> step)
        {
            try { await step(); }
            catch
            {
                if (child.HasExited) Assert.Fail(await output);
                throw;
            }
        }

        public void Dispose()
        {
            if (!child.HasExited) child.Kill();
            child.Dispose();
        }
    }

    private static Task TraceAsync(string name, IEnumerable<string> lines)
    {
        var directory = Directory.CreateDirectory(Required("SEMATRAIL_TRACE_DIR"));
        return File.WriteAllLinesAsync(Path.Combine(directory.FullName, name + ".txt"), lines);
    }

    [TrialFact]
    public async Task Widget_and_external_guide_are_equivalent_in_both_tab_orders()
    {
        await using var widgetContext = await LoginAsync();
        await using var widget = await OpenAsync(widgetContext);
        await widget.AskAsync("¿Cómo calculo la órbita lunar?");
        await widget.HearsAsync("Eso todavía no sé explicarlo");
        await widget.AskAsync("Crear cliente o importar clientes");
        await widget.HearsAsync("¿A cuál de estas te refieres");
        Assert.Empty(widget.Guide());
        await widget.AskAsync("¿Cómo creo un cliente?");
        await widget.PointAsync("Pulsa «Nuevo cliente»", "#customer-new");
        await widget.CompleteAsync("Sintético widget");
        await widget.HearsAsync("Has completado");
        await widget[".ia-stop"].ClickAsync();
        widget.AssertNoErrors();
        var reference = widget.Guide();
        Assert.Equal(9, reference.Length);
        Assert.Equal(3, widget.Commands.Count(c => c.StartsWith("executeSequence ", StringComparison.Ordinal)));
        await TraceAsync("widget", reference);
        foreach (var first in new[] { "A", "B" })
        {
            await using var context = await LoginAsync();
            await using var one = await OpenAsync(context);
            await one.CheckAsync();
            await using var two = await OpenAsync(context);
            await two.CheckAsync();
            var (a, b) = first == "A" ? (one, two) : (two, one);
            using var agent = new Agent(this);
            await agent.CheckAsync(async () =>
            {
                await a.DecideAsync();
                await a.PointAsync("Pulsa «Nuevo cliente»", "#customer-new");
                var before = agent.Received;
                Assert.True(before > 0);
                await b["#customer-new"].ClickAsync();
                await b["#customer-name"].FillAsync("PrivadoB654");
                await b["#customer-name"].PressAsync("Tab");
                await a.AssertPointsAtAsync("#customer-new");
                Assert.Equal(before, agent.Received);
                Assert.Equal(3, a.Guide().Length);
                await a.CompleteAsync("Sintético A" + first);
            });
            var trace = await agent.EndAsync("OBSERVED");
            await Expect(a[".ia-highlight"]).ToHaveCountAsync(0);
            await Expect(b[".ia-highlight"]).ToHaveCountAsync(0);
            await Expect(b["#customer-name"]).ToHaveValueAsync("PrivadoB654");
            Assert.Equal(0, b.Writes);
            Assert.Empty(b.Commands);
            Assert.Equal(reference, a.Guide());
            a.AssertNoErrors();
            b.AssertNoErrors();
            Assert.Equal(3, a.Commands.Count(c => c.StartsWith("executeSequence ", StringComparison.Ordinal)));
            await TraceAsync(first + "-first-A", a.Guide());
            await TraceAsync(first + "-first-wire", a.Commands);
            await TraceAsync(first + "-first-B", b.Commands);
            await TraceAsync(first + "-first-consumer", trace);
        }
    }

    [TrialFact]
    public async Task One_controller_and_no_implicit_reconnect_after_revocation()
    {
        await using var context = await LoginAsync();
        await using var a = await OpenAsync(context);
        await a.CheckAsync();
        await using var b = await OpenAsync(context);
        await b.CheckAsync();
        using var owner = new Agent(this, checkRevocation: true);
        await owner.CheckAsync(async () =>
        {
            await a.DecideAsync();
            await a.PointAsync("Pulsa «Nuevo cliente»", "#customer-new");
        });
        using (var contender = new Agent(this))
        {
            await a.DecideAsync();
            var denied = await contender.EndAsync("BUSY");
            Assert.DoesNotContain("< sessionReady", denied);
        }
        await a.AssertPointsAtAsync("#customer-new");
        await a["button", "Revocar guía"].ClickAsync();
        var trace = await owner.EndAsync("END_revoked");
        Assert.Equal("< sessionEnd", trace.Last());
        owner.AssertRevoked();
        await Expect(a[".ia-highlight"]).ToHaveCountAsync(0);
        await Expect(a[".ia-stop"]).ToHaveCountAsync(0);
        using var again = new Agent(this);
        await a.DecideAsync(approve: false);
        var rejected = await again.EndAsync("NOT_AUTHORIZED");
        Assert.DoesNotContain("< sessionReady", rejected);
        Assert.Equal(3, a.Guide().Length);
        Assert.Empty(b.Commands);
        await TraceAsync("revoked", trace);
        await TraceAsync("reconnect", rejected);
    }

    [TrialFact]
    public async Task Unknown_routes_do_not_serve_the_spa_to_api_clients()
    {
        await using var context = await LoginAsync();
        var response = await context.APIRequest.PostAsync(url + "/unknown-adapter");
        Assert.Contains(response.Status, new[] { 404, 405 });
        var stream = await context.APIRequest.GetAsync(url + "/unknown-adapter", new()
        {
            Headers = new Dictionary<string, string> { ["Accept"] = "text/event-stream" }
        });
        Assert.Equal(404, stream.Status);
    }

    [TrialFact]
    public async Task Consent_requires_editor_cookie_origin_and_the_reviewed_connection()
    {
        await using var context = await LoginAsync();
        await using var a = await OpenAsync(context);
        await a.CheckAsync();
        using var agent = new Agent(this);
        await a.DecideAsync();
        await a.PointAsync("Pulsa «Nuevo cliente»", "#customer-new");
        var tab = new Uri(Assert.Single(a.Sockets)).Query["?tab=".Length..];
        var denied = await context.APIRequest.PostAsync(url + "/api/guide", new()
        {
            DataObject = new { tab, decision = "revoke" },
            Headers = new Dictionary<string, string> { ["Origin"] = "https://other.invalid" }
        });
        Assert.Equal(403, denied.Status);
        await a.AssertPointsAtAsync("#customer-new");
        await context.APIRequest.GetAsync(url + "/login/reader");
        await agent.EndAsync("END_revoked");
        await Expect(a[".ia-highlight"]).ToHaveCountAsync(0);
        await using var reader = await OpenAsync(context);
        await Expect(reader[".guide-consent"]).ToHaveCountAsync(0);
        Assert.Empty(reader.Commands);
    }

    [TrialFact]
    public async Task Human_controls_override_the_guide_without_switching_tabs()
    {
        foreach (var action in new[] { "stop", "close", "pause", "widget" })
        {
            await using var context = await LoginAsync();
            await using var a = await OpenAsync(context);
            await a.CheckAsync();
            await using var b = await OpenAsync(context);
            await b.CheckAsync();
            using var agent = new Agent(this);
            await agent.CheckAsync(async () =>
            {
                await a.DecideAsync();
                await a.PointAsync("Pulsa «Nuevo cliente»", "#customer-new");
            });
            switch (action)
            {
                case "stop": await a[".ia-stop"].ClickAsync(); break;
                case "close": await a.Page.CloseAsync(); break;
                case "pause": await a[".ia-pause"].ClickAsync(); break;
                case "widget": await a.AskAsync("¿Cómo calculo la órbita lunar?"); break;
            }
            var trace = await agent.EndAsync(action switch
            {
                // La cancelación de la espera y la notificación de pausa pueden cruzarse.
                "pause" => ["INTERRUPTED", "USER_INTERRUPTED"],
                "widget" => ["END_revoked"],
                _ => ["END_disconnected"]
            });
            if (action == "widget") await a.HearsAsync("Eso todavía no sé explicarlo");
            if (action == "pause")
            {
                Assert.Contains("< sessionPaused", trace);
                await Expect(a[".ia-pause"]).ToHaveTextAsync("Reanudar");
            }
            if (action != "close") await Expect(a[".ia-highlight"]).ToHaveCountAsync(0);
            await Expect(b[".ia-highlight"]).ToHaveCountAsync(0);
            Assert.Empty(b.Commands);
            Assert.Equal(3, a.Guide().Length);
            await TraceAsync("interrupt-" + action, trace);
        }
    }
}
