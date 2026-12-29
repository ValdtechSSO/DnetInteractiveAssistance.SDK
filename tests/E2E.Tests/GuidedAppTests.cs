using System.Net;
using System.Text.Json;
using Microsoft.Playwright;

namespace E2E.Tests;

/// <summary>La ayuda, cargada aparte, guía por una app que no lleva nada de ella. Lo prepara tests/run-guide.sh; sin él, no hay nada que probar.</summary>
public sealed class GuidedAppTests : IAsyncLifetime
{
    private static readonly string? Client = Environment.GetEnvironmentVariable("IA_GUIDE_CLIENT");
    private static readonly string Locale = Environment.GetEnvironmentVariable("IA_GUIDE_LOCALE") ?? "es-ES";
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> starts = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> media = new();
    private IPlaywright playwright = null!;
    private IBrowser browser = null!;
    private IPage page = null!;
    private readonly List<string> errors = [];
    private readonly HttpListener files = new();

    public async Task InitializeAsync()
    {
        if (Client is null) return;
        playwright = await Playwright.CreateAsync();
        browser = await playwright[Environment.GetEnvironmentVariable("IA_E2E_BROWSER") ?? "chromium"].LaunchAsync();
        page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1400, Height = 1000 } });
        var ended = new HashSet<string>(StringComparer.Ordinal);
        page.WebSocket += (_, socket) => socket.FrameSent += (_, frame) =>
        {
            using var message = JsonDocument.Parse(frame.Text!);
            var type = message.RootElement.GetProperty("type").GetString();
            if (type == "sessionEnd") ended.Add(socket.Url);
            if (type == "sessionStart")
            {
                ended.Remove(socket.Url);
                starts.Enqueue(message.RootElement.GetProperty("body").GetProperty("locale").GetString()!);
            }
        };
        page.Request += (_, request) =>
        {
            if (request.ResourceType == "media" || Path.GetExtension(new Uri(request.Url).AbsolutePath).ToLowerInvariant() is ".mp3" or ".wav" or ".ogg" or ".m4a" or ".opus")
                media.Enqueue(request.Url);
        };
        page.SetDefaultTimeout(8_000);
        page.PageError += (_, e) => errors.Add(e);
        page.Console += (_, m) =>
        {
            if (m.Type != "error") return;
            // WebKit en macOS puede avisar al cerrar (SaasFixture). Exigir sessionEnd de esa URL.
            if (browser.BrowserType.Name == "webkit" && m.Text.EndsWith("Socket is not connected", StringComparison.Ordinal) &&
                ended.Any(url => m.Text.StartsWith($"WebSocket connection to '{url}'", StringComparison.Ordinal))) return;
            errors.Add(m.Text);
        };
        // Un servidor de verdad: el navegador no deja que una página simulada se conecte a este equipo.
        files.Prefixes.Add("http://localhost:4899/");
        files.Start();
        _ = ServeAsync();
        await page.GotoAsync("http://localhost:4899/?ayuda=" + Uri.EscapeDataString(Environment.GetEnvironmentVariable("IA_GUIDE_SERVER")!));
    }

    private async Task ServeAsync()
    {
        while (files.IsListening)
        {
            HttpListenerContext http;
            try { http = await files.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
            var path = http.Request.Url!.AbsolutePath;
            var file = Path.Combine(Client!, path.TrimStart('/'));
            if (!File.Exists(file)) file = Path.Combine(Client!, "index.html");
            http.Response.ContentType = Path.GetExtension(file) switch { ".mjs" or ".js" => "text/javascript", ".wasm" => "application/wasm", ".css" => "text/css", ".html" => "text/html; charset=utf-8", ".json" => "application/json", _ => "application/octet-stream" };
            try
            {
                if (Locale == "en-US" && Path.GetFileName(file) == "index.html")
                {
                    var html = (await File.ReadAllTextAsync(file)).Replace("lang=\"es-ES\"", "lang=\"en-US\"", StringComparison.Ordinal);
                    await http.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(html));
                }
                else await http.Response.OutputStream.WriteAsync(await File.ReadAllBytesAsync(file));
                http.Response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or IOException) { }
        }
    }

    public async Task DisposeAsync()
    {
        if (Client is null) return;
        files.Close();
        await browser.DisposeAsync();
        playwright.Dispose();
    }

    private async Task Hears(string text)
    {
        try { await page.WaitForFunctionAsync("t => [...document.querySelectorAll('.ia-log .ia-agent')].at(-1)?.textContent.includes(t)", text); }
        catch (TimeoutException) { Assert.Fail($"No dijo «{text}». Conversación:\n{string.Join("\n", await page.Locator(".ia-log p").AllInnerTextsAsync())}\nEstado: {await page.Locator(".ia-status").InnerTextAsync()}\nErrores: {string.Join(" | ", errors)}"); }
    }

    // El resaltado rodea al control que se nombra.
    private async Task Points(string selector) => await page.WaitForFunctionAsync("""
        s => { const r = document.querySelector(".ia-highlight")?.getBoundingClientRect(), t = [...document.querySelectorAll(s)].at(-1)?.getBoundingClientRect();
               return r && t && r.width > 0 && Math.abs(r.x + r.width / 2 - t.x - t.width / 2) < 6 && Math.abs(r.y + r.height / 2 - t.y - t.height / 2) < 6; }
        """, selector);

    private async Task Fill(string selector, string value) { await page.Locator(selector).Last.FillAsync(value); await page.Locator(selector).Last.PressAsync("Tab"); }

    // HTTPS y la prueba de enlace se verifican con Kestrel en Integration.Tests.
    // Aquí se simula la respuesta de medios para ejercitar el DOM y el decodificador reales.
    private async Task VoiceAsync(string setup = "")
    {
        await page.EvaluateAsync("""
            () => {
              const v = window.voiceTest = { requests: [], played: [], usage: [], marks: [], proof: 0, revoked: false };
              const own = Symbol.for("interactiveassistance.narration");
              const capture = { blocked:false, subscribe(cancel) { this.cancel = cancel; return () => this.cancel = null; } };
              v.capture = capture;
              window[own] = {appId:"guided", appVersion:"1", user:"u", tenant:"t", endpoint:"https://media.example/voice",
                capture, onUsage: e => v.usage.push(e), onMark: name => v.marks.push(name),
                proof: async () => { v.proof++; return "one-use"; },
                preferences: {read: async () => null, write: async (_,p) => v.saved=p} };
              const fetch = window.fetch.bind(window);
              const digest = async data => Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", data)),
                  n => n.toString(16).padStart(2,"0")).join("");
              const start = AudioBufferSourceNode.prototype.start;
              AudioBufferSourceNode.prototype.start = function(...args) {
                v.played.push({text:document.querySelector(".ia-agent:last-child").textContent, rate:this.playbackRate.value});
                return start.apply(this,args);
              };
              window.fetch = async (url, opts) => {
                if (url !== window[own].endpoint) return fetch(url, opts);
                const op = opts.headers["X-IA-Operation"];
                v.requests.push(op);
                const headers = {"X-IA-Attempt":"attempt"};
                if (op === "watch") await new Promise(resolve => setTimeout(resolve,150));
                if (op !== "clip") return new Response(null, {status:v.revoked ? 403 : 204,headers});
                opts.signal.addEventListener("abort", () => v.aborted = true);
                if (v.hold) await new Promise(resolve => v.release = resolve);
                const frames = v.long ? 160 : 8;
                const audio = v.clip ? Uint8Array.from(atob(v.clip), c => c.charCodeAt(0)) : new Uint8Array(frames*96);
                if (!v.clip) for (let i=0; i<audio.length; i+=96) audio.set([255,251,20,192], i);
                const text = v.expected ?? document.querySelector(".ia-agent:last-child").textContent;
                Object.assign(headers, {"content-length": String(audio.length), "content-type":"audio/mpeg",
                  "X-IA-Remaining":"100000", "X-IA-Grant":"grant", "X-IA-Duration":String(v.duration ?? frames*24),
                  "X-IA-Marks": JSON.stringify([{ name: 'first', seconds: 0.02 }]),
                  "X-IA-Sha256":await digest(audio), "X-IA-Text":await digest(new TextEncoder().encode(text))});
                return new Response(audio, {headers});
              };
            }
            """);
        if (setup.Length > 0) await page.EvaluateAsync("() => { " + setup + " }");
        await page.ClickAsync(".ia-toggle");
        await page.WaitForSelectorAsync(".ia-speak");
    }

    [Fact]
    public async Task Localized_voice_matches_the_visible_instruction_in_a_narrow_viewport()
    {
        if (Client is null) return;
        var en = Locale == "en-US";
        var expected = en ? "Open the Templates tab." : "Abre la pestaña «Plantillas».";
        await page.SetViewportSizeAsync(390, 844);
        await VoiceAsync();
        if (Environment.GetEnvironmentVariable("IA_GUIDE_SPEECH") is { } folder)
        {
            var file = Path.Combine(folder, en ? "en.mp3" : "es.mp3");
            var clip = Convert.ToBase64String(await File.ReadAllBytesAsync(file));
            var duration = double.Parse(await File.ReadAllTextAsync(file + ".duration"), System.Globalization.CultureInfo.InvariantCulture);
            await page.EvaluateAsync("data => Object.assign(voiceTest, data)", new { clip, duration });
        }
        await page.EvaluateAsync("value => { voiceTest.expected = value; }", expected);
        await page.FillAsync(".ia-input", en ? "create a process" : "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears(en ? "Open “Processes”" : "Abre «Procesos»");
        await page.FocusAsync(".ia-speak");
        await page.Keyboard.PressAsync("Enter");
        await page.ClickAsync("nav a:last-child");
        await Hears(expected);
        await page.WaitForFunctionAsync("() => voiceTest.usage.some(e => e.event === 'ended')");
        Assert.Equal(expected, await page.EvaluateAsync<string>("voiceTest.played[0].text"));
        Assert.Equal(Locale, await page.EvaluateAsync<string>("voiceTest.usage.find(e => e.event === 'started').locale"));
        Assert.True(await page.Locator(".ia-speak").IsVisibleAsync());
        Assert.Single(starts);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Voice_requires_an_explicit_choice_and_replay_only_revalidates_current_audio()
    {
        if (Client is null) return;
        await VoiceAsync();
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        Assert.Equal(0, await page.EvaluateAsync<int>("voiceTest.proof"));
        await page.ClickAsync(".ia-speak");
        await page.ClickAsync(".ia-speed");
        await page.ClickAsync(".ia-volume");
        Assert.Equal(0, await page.EvaluateAsync<int>("voiceTest.proof"));
        await page.ClickAsync("nav a:last-child");
        await Hears("Abre la pestaña");
        await page.WaitForFunctionAsync("() => voiceTest.played.length === 1");
        Assert.Equal(1.25, await page.EvaluateAsync<double>("voiceTest.played[0].rate"));
        Assert.Equal(75, await page.EvaluateAsync<int>("voiceTest.saved.volume"));
        await page.FocusAsync(".ia-repeat");
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForFunctionAsync("() => voiceTest.played.length === 2");
        Assert.Equal(1, await page.EvaluateAsync<int>("voiceTest.proof"));
        await page.ClickAsync(".ia-close");
        await page.ClickAsync(".ia-toggle");
        Assert.Equal(2, await page.EvaluateAsync<int>("voiceTest.played.length"));
        await page.ClickAsync(".ia-speak");
        Assert.Equal("polite", await page.GetAttributeAsync(".ia-log", "aria-live"));
        Assert.Single(starts);
    }

    [Theory]
    [InlineData("mute")]
    [InlineData("capture")]
    [InlineData("close")]
    [InlineData("revoked")]
    public async Task Late_voice_cannot_start_after_interruption(string reason)
    {
        if (Client is null) return;
        await VoiceAsync();
        await page.EvaluateAsync("voiceTest.hold = true");
        await page.ClickAsync(".ia-speak");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        await page.WaitForFunctionAsync("() => !!voiceTest.release");
        await page.WaitForSelectorAsync(".ia-next");
        if (reason == "capture") await page.EvaluateAsync("voiceTest.capture.blocked=true;voiceTest.capture.cancel()");
        else if (reason == "revoked") await page.EvaluateAsync("voiceTest.revoked=true");
        else await page.ClickAsync(reason == "close" ? ".ia-close" : ".ia-speak");
        await page.EvaluateAsync("voiceTest.release()");
        if (reason == "revoked") await page.WaitForFunctionAsync("() => voiceTest.requests.includes('check')");
        else Assert.True(await page.EvaluateAsync<bool>("voiceTest.aborted"));
        if (reason == "close") await page.ClickAsync(".ia-toggle");
        await page.ClickAsync(".ia-next");
        Assert.Equal(0, await page.EvaluateAsync<int>("voiceTest.played.length"));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("failure")]
    [InlineData("muted")]
    public async Task Unavailable_or_disabled_preferences_prevent_even_a_proof_request(string preference)
    {
        if (Client is null) return;
        await VoiceAsync("window[Symbol.for('interactiveassistance.narration')].preferences.read = " + (preference switch
        {
            "pending" => "() => new Promise(resolve => voiceTest.restore = resolve)",
            "failure" => "async () => { throw Error('unavailable'); }",
            _ => "async () => ({enabled:false, volume:75, speed:100})"
        }));
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        await page.ClickAsync(".ia-close");
        await page.ClickAsync(".ia-toggle");
        await page.ClickAsync("nav a:last-child");
        await Hears("Abre la pestaña");
        await page.WaitForFunctionAsync("() => voiceTest.usage.filter(e => e.reason === 'disabled').length === 2");
        Assert.Equal(0, await page.EvaluateAsync<int>("voiceTest.proof"));
        Assert.Equal(0, await page.EvaluateAsync<int>("voiceTest.requests.length"));
        Assert.Empty(media);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Locale_switch_cancels_the_old_download_or_source_and_uses_the_new_edition(bool loading)
    {
        if (Client is null) return;
        await VoiceAsync("voiceTest.long=true; voiceTest.hold=" + (loading ? "true" : "false"));
        await page.ClickAsync(".ia-speak");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await page.WaitForFunctionAsync(loading ? "() => !!voiceTest.release" : "() => voiceTest.marks.includes('first')");
        await page.EvaluateAsync("document.documentElement.lang = 'en-US'");
        await page.WaitForFunctionAsync("() => voiceTest.aborted && document.querySelector('.ia-input')?.placeholder === 'What do you want to do?'");
        await page.EvaluateAsync("voiceTest.hold=false; voiceTest.release?.()");
        await page.ClickAsync(".ia-speak");
        await page.FillAsync(".ia-input", "create a process");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Open “Processes”");
        await page.WaitForFunctionAsync("() => voiceTest.usage.some(e => e.locale === 'en-US' && e.event === 'started')");
        Assert.Equal(loading ? 1 : 2, await page.EvaluateAsync<int>("voiceTest.played.length"));
        Assert.Equal(loading ? "skipped" : "interrupted", await page.EvaluateAsync<string>("voiceTest.usage.filter(e => e.locale === 'es-ES').at(-1).event"));
        Assert.DoesNotContain("Procesos", await page.InnerTextAsync(".ia-log"), StringComparison.Ordinal);
        Assert.Equal(["es-ES", "en-US"], starts.ToArray());
        Assert.True(errors.Count == 0, string.Join(" | ", errors));
    }

    [Fact]
    public async Task Successive_steps_release_previous_buffers_and_a_recording_blocks_manual_replay()
    {
        if (Client is null) return;
        await VoiceAsync("voiceTest.long=true");
        await page.ClickAsync(".ia-speak");
        async Task Playing(int count, string phrase)
        {
            await Hears(phrase);
            await page.WaitForFunctionAsync("n => voiceTest.played.length === n", count);
            Assert.Contains(phrase, await page.EvaluateAsync<string>("voiceTest.played.at(-1).text"), StringComparison.Ordinal);
        }
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Playing(1, "Abre «Procesos»");
        await page.ClickAsync("nav a:last-child");
        await Playing(2, "Abre la pestaña");
        await page.ClickAsync("text=Plantillas");
        await Playing(3, "Pulsa «Nuevo proceso»");
        await page.ClickAsync("button:has-text('Nuevo proceso')");
        await Playing(4, "Escribe el nombre");
        await Fill(".frame section:first-of-type input:not([type=checkbox])", "Alta");
        await Playing(5, "Marca «Urgente»");
        await page.ClickAsync("label:has-text('Urgente')");
        await Playing(6, "Explica por qué es urgente");
        Assert.Equal(6, await page.EvaluateAsync<int>("voiceTest.proof"));
        await page.EvaluateAsync("voiceTest.capture.blocked=true; voiceTest.capture.cancel()");
        await page.ClickAsync(".ia-repeat");
        Assert.Equal(6, await page.EvaluateAsync<int>("voiceTest.proof"));
        Assert.Equal(6, await page.EvaluateAsync<int>("voiceTest.usage.filter(e => e.event === 'interrupted').length"));
        await page.EvaluateAsync("voiceTest.capture.blocked=false");
        Assert.Equal(6, await page.EvaluateAsync<int>("voiceTest.played.length"));
        await page.ClickAsync(".ia-repeat");
        await page.WaitForFunctionAsync("() => voiceTest.played.length === 7");
        Assert.Equal(7, await page.EvaluateAsync<int>("voiceTest.proof"));
        await page.ClickAsync(".ia-stop");
        await page.WaitForFunctionAsync("() => !voiceTest.capture.cancel");
        Assert.Single(starts);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Without_a_recorder_completion_and_replay_are_counted_without_private_data()
    {
        if (Client is null) return;
        await VoiceAsync("delete window[Symbol.for('interactiveassistance.narration')].capture");
        await page.ClickAsync(".ia-speak");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await page.WaitForFunctionAsync("() => voiceTest.usage.some(e => e.event === 'ended')");
        await page.ClickAsync(".ia-repeat");
        await page.WaitForFunctionAsync("() => voiceTest.usage.some(e => e.event === 'ended' && e.manual)");
        await page.ClickAsync(".ia-speak");
        await page.WaitForFunctionAsync("() => voiceTest.usage.some(e => e.event === 'muted')");
        Assert.Equal(new[] { "candidate", "eligible", "started", "ended", "started", "ended", "muted" },
            await page.EvaluateAsync<string[]>("voiceTest.usage.map(e => e.event)"));
        Assert.Equal(1, await page.EvaluateAsync<int>("voiceTest.proof"));
        Assert.True(await page.EvaluateAsync<bool>("voiceTest.usage.every(e => Object.keys(e).sort().join() === 'app,bytes,cached,event,locale,manual,ms,profile,reason,sequence')"));
        Assert.Equal(2, await page.EvaluateAsync<int>("voiceTest.marks.length"));
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Enter_during_composition_and_pasting_an_overlong_draft_do_not_submit()
    {
        if (Client is null) return;
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.Locator(".ia-input").EvaluateAsync("""
            input => {
              input.dispatchEvent(new CompositionEvent('compositionstart', { bubbles:true }));
              input.dispatchEvent(new KeyboardEvent('keydown', { bubbles:true, key:'Enter', isComposing:true }));
              input.dispatchEvent(new CompositionEvent('compositionend', { bubbles:true }));
              input.value = 'a'.repeat(2000) + '😀';
              input.dispatchEvent(new InputEvent('input', { bubbles:true, inputType:'insertFromPaste', data:input.value }));
            }
            """);
        await page.ClickAsync(".ia-send");
        await page.WaitForSelectorAsync(".ia-validation");
        Assert.Equal(new string('a', 2000) + "😀", await page.InputValueAsync(".ia-input"));
        Assert.Empty(await page.Locator(".ia-user").AllTextContentsAsync());
        Assert.Empty(starts);
    }

    [Fact]
    public async Task An_edit_made_during_open_survives_the_previous_submission()
    {
        if (Client is null) return;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync("**/controls.json", async route =>
        {
            blocked.TrySetResult();
            await release.Task;
            await route.ContinueAsync();
        });
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await page.FillAsync(".ia-input", "texto posterior");
        }
        finally { release.TrySetResult(); }
        await Hears("Abre «Procesos»");
        Assert.Equal("texto posterior", await page.InputValueAsync(".ia-input"));
        Assert.Single(await page.Locator(".ia-user").AllTextContentsAsync());
    }

    [Fact]
    public async Task A_late_locator_cannot_replace_the_new_language()
    {
        if (Client is null) return;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync("**/es-ES/controls.json", async route =>
        {
            blocked.TrySetResult();
            await release.Task;
            await route.ContinueAsync();
            delivered.TrySetResult();
        });
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await page.EvaluateAsync("document.documentElement.lang = 'en-US'");
            await page.WaitForFunctionAsync("() => document.querySelector('.ia-input')?.placeholder === 'What do you want to do?'");
            await page.FillAsync(".ia-input", "active processes");
            await page.PressAsync(".ia-input", "Enter");
            await Hears("These processes are running now");
        }
        finally { release.TrySetResult(); }
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await page.FillAsync(".ia-input", "active processes");
        await page.PressAsync(".ia-input", "Enter");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.ia-agent').length === 2");
        Assert.Equal("en-US", Assert.Single(starts));
        Assert.DoesNotContain("crear proceso", await page.InnerTextAsync(".ia-log"), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(media);
    }

    [Fact]
    public async Task Indistinguishable_menu_entries_do_not_point_to_an_arbitrary_node()
    {
        if (Client is null) return;
        await page.Locator("nav a:last-child").EvaluateAsync("link => link.after(link.cloneNode(true))");
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        Assert.Empty(await page.Locator(".ia-highlight:visible").AllAsync());
        Assert.Empty(media);
    }

    [Fact]
    public async Task Overlong_input_stays_editable_without_opening_a_session()
    {
        if (Client is null) return;
        await page.ClickAsync(".ia-toggle");
        var text = new string('a', 1997) + "😀 no";
        await page.FillAsync(".ia-input", text);
        await page.PressAsync(".ia-input", "Enter");
        await page.ClickAsync(".ia-send");
        Assert.Contains("1", await page.InnerTextAsync(".ia-validation"), StringComparison.Ordinal);
        Assert.Equal(text, await page.InputValueAsync(".ia-input"));
        Assert.Empty(starts);
        Assert.Empty(await page.Locator(".ia-user").AllTextContentsAsync());
        await page.FillAsync(".ia-input", "crear un proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        Assert.Empty(await page.InputValueAsync(".ia-input"));
        Assert.Single(starts);
    }

    [Fact]
    public async Task Live_language_change_replaces_the_session_and_does_not_repeat_the_question()
    {
        if (Client is null) return;
        await page.EvaluateAsync("document.documentElement.lang = 'en-US'");
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "active processes");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("These processes are running now");
        await page.FillAsync(".ia-input", "old draft");
        await page.EvaluateAsync("document.documentElement.lang = 'es-ES'");
        await page.WaitForFunctionAsync("() => document.querySelector('.ia-input')?.value === ''");
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        await Points("nav a[href='/procesos']");
        Assert.Equal(["en-US", "es-ES"], starts.ToArray());
        Assert.Single(await page.Locator(".ia-user").AllTextContentsAsync());
        Assert.Empty(media);
        Assert.True(errors.Count == 0, string.Join(" | ", errors));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(200)]
    public async Task Missing_or_replaced_controls_allow_text_but_cannot_point(int status)
    {
        if (Client is null) return;
        int requests = 0;
        await page.RouteAsync("**/controls.json", route =>
        {
            requests++;
            return route.FulfillAsync(new() { Status = status, ContentType = "application/json",
                Body = """{"targets":[{"scope":"app","id":"menu.procesos","kind":"link","css":"nav a"}]}""" });
        });
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "procesos activos");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Los que están en marcha");
        Assert.Equal(1, requests);
        await page.FillAsync(".ia-input", "crear proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Abre «Procesos»");
        Assert.Empty(await page.Locator(".ia-highlight:visible").AllAsync());
        Assert.Empty(media);
    }

    [Fact]
    public async Task A_complex_task_is_followed_to_the_end_without_a_single_registered_control()
    {
        if (Client is null) return;
        string Local(string es, string en) => Locale == "en-US" ? en : es;
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", Local("¿cómo creo un proceso?", "How do I create a process?"));
        await page.PressAsync(".ia-input", "Enter");
        await Hears(Local("Abre «Procesos» en el menú.", "Open “Processes” in the menu."));
        await Points("nav a[href='/procesos']");
        await page.ClickAsync("nav a[href='/procesos']");
        await Hears(Local("Abre la pestaña «Plantillas».", "Open the Templates tab."));
        await page.ClickAsync(Local("text=Plantillas", "text=Templates"));
        await Hears(Local("Pulsa «Nuevo proceso».", "Select New process."));
        await page.ClickAsync(Local("button:has-text('Nuevo proceso')", "button:has-text('New process')"));
        await Hears(Local("Escribe el nombre del proceso.", "Enter a name for the process."));
        await Points(".frame section:first-of-type input[type=text], .frame section:first-of-type input:not([type])");
        await Fill(".frame section:first-of-type input:not([type=checkbox])", "Alta de cliente");
        await Hears(Local("Marca «Urgente»", "Select Urgent if this process should take priority. This is optional. Select Next to skip it."));
        await page.ClickAsync(Local("label:has-text('Urgente')", "label:has-text('Urgent')"));
        await Hears(Local("Explica por qué es urgente.", "Explain why it is urgent.")); // solo existe al marcarlo
        await Fill(".frame section:first-of-type input:not([type=checkbox])", "Plazo");
        await Hears(Local("Elige el equipo que lo usará.", "Choose the team that will use it."));
        Assert.Equal(0, await page.Locator(".ia-away").CountAsync());
        await page.ClickAsync(".frame [role=combobox]");
        await page.WaitForSelectorAsync(".ia-panel.ia-away", new() { State = WaitForSelectorState.Attached }); // no tapa las opciones
        await page.ClickAsync(Local("[role=option]:has-text('Bajas')", "[role=option]:has-text('Offboarding')"));
        await page.WaitForSelectorAsync(".ia-panel:not(.ia-away)");
        await Hears(Local("Pulsa «Añadir paso».", "Select Add step."));
        await page.ClickAsync(Local("button:has-text('Añadir paso')", "button:has-text('Add step')"));
        await Hears(Local("Escribe qué se hace en ese paso.", "Describe what happens in this step."));
        await Fill(".step input", "Pedir datos");
        await Hears(Local("por cada paso más", "for each additional step"));
        await page.ClickAsync(Local("button:has-text('Añadir paso')", "button:has-text('Add step')"));
        await Hears(Local("Escribe qué se hace en ese paso.", "Describe what happens in this step.")); // la repetición vuelve, y señala la fila nueva
        await Points(".step input");
        await Fill(".step input", "Firmar");
        await Hears(Local("por cada paso más", "for each additional step"));
        await page.ClickAsync(".ia-next");
        await Hears(Local("arrastra un paso", "drag it to the drop area"));
        await page.Locator(".step").Last.DragToAsync(page.Locator(".first"), new() { SourcePosition = new() { X = 3, Y = 3 } });
        await Hears(Local("Pulsa «Guardar».", "Select Save."));
        await Points(".frame footer button:last-child");
        await page.ClickAsync(".frame footer button:last-child");
        await Hears(Local("El proceso aparece en la lista.", "The process appears in the list."));
        Assert.Equal("Alta de cliente: Firmar > Pedir datos", await page.InnerTextAsync("#saved"));
        Assert.Equal(Locale, Assert.Single(starts));
        Assert.Empty(media);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task The_help_is_another_application_that_arrives_when_someone_opens_it()
    {
        if (Client is null) return;
        var asked = new List<string>();
        page.Request += (_, r) => { if (r.Url.EndsWith(".wasm", StringComparison.Ordinal)) asked.Add(new Uri(r.Url).AbsolutePath); };
        await page.WaitForSelectorAsync(".ia-toggle");
        Assert.DoesNotContain(Directory.EnumerateFiles(Client, "*", SearchOption.AllDirectories), f => Path.GetRelativePath(Client, f).Contains("Assistance", StringComparison.Ordinal));
        var before = await page.EvaluateHandleAsync("() => globalThis[Symbol.for('nwui.binding')]");
        await page.ClickAsync("nav a[href='/procesos']");
        await page.ClickAsync("text=Plantillas");
        Assert.Empty(asked);
        await page.ClickAsync(".ia-toggle");
        await page.WaitForSelectorAsync("#ia-panel");
        Assert.Equal("Ayuda de prueba", await page.InnerTextAsync(".ia-heading strong")); // textos y colores salen de la carpeta del producto
        Assert.Equal("rgb(1, 2, 3)", await page.EvaluateAsync<string>("() => getComputedStyle(document.querySelector('.ia-root')).getPropertyValue('--ia-accent')"));
        Assert.Contains(asked, a => a.EndsWith("Widget.wasm", StringComparison.Ordinal));
        Assert.True(await page.EvaluateAsync<bool>("b => globalThis[Symbol.for('nwui.binding')] === b", before)); // el producto conserva lo suyo
        Assert.Equal(1, await page.Locator(".ia-toggle").CountAsync());
        Assert.Empty(errors);
    }

    [Fact]
    public async Task An_explanation_does_not_interrupt_and_a_step_can_be_skipped()
    {
        if (Client is null) return;
        await page.ClickAsync("nav a[href='/procesos']");
        await page.ClickAsync("text=Plantillas");
        await page.ClickAsync(".ia-toggle");
        await page.FillAsync(".ia-input", "crear un proceso");
        await page.PressAsync(".ia-input", "Enter");
        await Hears("Pulsa «Nuevo proceso»."); // la pestaña ya estaba abierta
        await page.ClickAsync("button:has-text('Nuevo proceso')");
        await Hears("Escribe el nombre del proceso.");
        await page.FillAsync(".ia-input", "¿qué son los procesos activos?");
        await page.PressAsync(".ia-input", "Enter");
        await page.Locator(".ia-agent", new() { HasText = "Los que están en marcha" }).WaitForAsync();
        await Hears("Escribe el nombre del proceso.");
        foreach (var next in new[] { "Marca «Urgente»", "Elige el equipo que lo usará.", "Pulsa «Añadir paso»" })
        {
            await page.ClickAsync(".ia-next");
            await Hears(next);
        }
        Assert.Empty(errors);
    }
}
