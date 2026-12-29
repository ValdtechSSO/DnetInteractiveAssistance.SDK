using Microsoft.Playwright;

namespace E2E.Tests;

/// <summary>Búsqueda de controles en una página con el marcado de DnetNetWasmUI, sin la aplicación.</summary>
public sealed class PageLocatorTests : IAsyncLifetime
{
    // Un listado con pestañas y tabla, un editor con dos secciones y dos paneles abiertos que comparten el mismo pie.
    private const string Html = """
        <!DOCTYPE html><title>Prueba</title><main>
          <section data-ia-view="List">
            <div role="tablist"><button role="tab" aria-selected="true"><span>Activos</span><span>3</span></button><button role="tab" aria-selected="false"><span>Plantillas</span><span>12</span></button></div>
            <button class="row main" id="r1">Uno</button><button class="row main" id="r2">Dos</button><button id="other" aria-pressed="true">Filtro</button>
            <div role="grid" id="grid"><div role="row"><div role="columnheader" id="head">Título</div></div><div role="row"><div role="gridcell" id="cell">Caso A</div></div></div>
          </section>
          <div><section data-ia-view="Mapping"><div class="plain" role="combobox" aria-label="Destino" tabindex="0" id="target">Destino</div></section><b data-ia-view="Icon"><button id="cross"></button></b><section data-ia-view="Sheet"><button id="log">Historial</button><p data-ia-view="Answer">Sí</p></section></div>
          <article><header><h2 data-ia-view="Clients">Clientes</h2></header><div data-ia-view="Shell"><div role="grid" id="people"><div role="row"><div role="gridcell">Ana</div></div></div></div></article>
          <a href="/Procesos" id="menu">Procesos</a>
          <ul role="tree" data-ia-view="Tree"><li role="treeitem"><div class="node" id="branch"><button id="unfold"></button><label><input type="checkbox" id="tick"></label><div id="leaf">Rama</div></div></li></ul>
        </main>
        <div class="cdk-overlay-container">
          <div class="cdk-overlay-pane" id="p1"><div class="side-panel" data-ia-view="Frame"><h2 data-ia-view="Frame">Editor</h2>
            <form data-ia-view="Editor">
              <section data-ia-view="Editor"><h3 data-ia-view="Editor">Datos</h3><div class="field"><label>Clave *</label><div><input id="key"></div></div>
                <div class="field"><label>Tipo</label><div role="combobox" aria-expanded="false" id="kind" tabindex="0">Tarea</div></div></section>
              <section data-ia-view="Editor"><h3 data-ia-view="Editor">Pasos</h3><div id="steps"><div class="field"><label>Clave</label><div><input id="step1"></div></div></div>
                <label><input type="checkbox" id="flag"><span>Obligatorio</span></label>
                <div draggable="true" id="card">Paso <input id="incard"></div><div id="zone" class="zone">Suelta aquí</div></section>
            </form>
            <footer data-ia-view="Frame"><button id="cancel1" data-x>Cancelar</button><button id="ok1" disabled>Guardar</button></footer></div></div>
          <div class="cdk-overlay-pane" id="p2"><div class="side-panel" data-ia-view="Frame"><form data-ia-view="Reason"><div class="field"><label>Motivo</label><textarea id="why"></textarea></div><button type="button" id="inner">Aprobar</button></form>
            <footer data-ia-view="Frame"><button id="cancel2">Cancelar</button><button id="ok2">Aprobar</button></footer></div></div>
        </div>
        <div class="ia-root"><button id="own">Aprobar</button></div>
        """;

    private const string Targets = """
        {"targets":[
          {"scope":"List","id":"tab","kind":"click","view":"List","names":["Plantillas{}"]},
          {"scope":"List","id":"row","kind":"click","view":"List","css":"button.row.main"},
          {"scope":"List","id":"filter","kind":"click","view":"List","not":["Activos{}","Plantillas{}"],"notCss":"button.row.main"},
          {"scope":"List","id":"grid","kind":"grid","view":"List"},
          {"scope":"app","id":"menu","kind":"link","css":"a[href=\"/procesos\" i]"},
          {"scope":"Editor","id":"key","kind":"text","view":"Editor","names":["Clave"],"path":["Datos"]},
          {"scope":"Editor","id":"step","kind":"text","view":"Editor","names":["Clave"],"path":["Pasos"]},
          {"scope":"Editor","id":"kind","kind":"choose","view":"Editor","names":["Tipo"],"path":["Datos"]},
          {"scope":"Editor","id":"flag","kind":"toggle","view":"Editor","names":["Obligatorio"]},
          {"scope":"Editor","id":"card","kind":"drag","view":"Editor"},
          {"scope":"Editor","id":"zone","kind":"drop","view":"Editor","css":".zone"},
          {"scope":"Editor","id":"save","kind":"click","view":"Editor","by":"Frame","names":["Guardar"]},
          {"scope":"Reason","id":"save","kind":"click","view":"Reason","by":"Frame","not":["Cancelar"],"form":"form"},
          {"scope":"Reason","id":"approve","kind":"click","view":"Reason","names":["Aprobar"]},
          {"scope":"Mapping","id":"target","kind":"choose","view":"Mapping","names":["Destino"]},
          {"scope":"Answer","id":"quote","kind":"click","view":"Answer","not":["Descartar"]},
          {"scope":"Answer","id":"choose","kind":"choose","view":"Answer","css":".plain"},
          {"scope":"Sheet","id":"log","kind":"click","view":"Sheet","names":["Historial"]},
          {"scope":"Editor","id":"quit","kind":"click","view":"Editor","by":"Frame","names":["Cancelar"],"path":["Datos"],"strict":true},
          {"scope":"Tree","id":"pick","kind":"click","view":"Tree","css":"[role=tree] .node"},
          {"scope":"Clients","id":"grid","kind":"grid","view":"Clients"},
          {"scope":"Gone","id":"x","kind":"click","view":"Gone","names":["Aprobar"]}
        ]}
        """;

    private IPlaywright playwright = null!;
    private IBrowser browser = null!;
    private IPage page = null!;

    public async Task InitializeAsync()
    {
        playwright = await Playwright.CreateAsync();
        browser = await playwright[Environment.GetEnvironmentVariable("IA_E2E_BROWSER") ?? "chromium"].LaunchAsync();
        page = await browser.NewPageAsync();
        page.SetDefaultTimeout(5_000);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "interop/browser-bridge/page.mjs"))) root = root.Parent;
        await page.RouteAsync("**/*", r => r.FulfillAsync(r.Request.Url.EndsWith(".mjs", StringComparison.Ordinal) ? new() { ContentType = "text/javascript", Path = Path.Combine(root.FullName, "interop/browser-bridge/page.mjs") }
            : r.Request.Url.EndsWith(".json", StringComparison.Ordinal) ? new() { ContentType = "application/json", Body = Targets } : new() { ContentType = "text/html; charset=utf-8", Body = Html }));
        await page.GotoAsync("http://app.test/");
        await page.EvaluateAsync("""
            async () => {
                window.m = await import("/page.mjs"); window.p = await m.open("/targets.json"); window.used = []; window.changes = 0;
                window.names = m.names(p).split("\n").map(l => l.split("\t").slice(0, 2).join("."));
                window.found = () => Object.fromEntries(m.scan(p).split(";").filter(Boolean).map(l => l.split(",")).map(([i, n, ...s]) => [names[i], [p.nodes.get(+n).id || p.nodes.get(+n).textContent, ...s].join(" ")]));
                (async () => { for (let x; (x = await m.next(p)) !== "";) if (x === "changed") changes++; else used.push(names[x]); })();
            }
            """);
    }

    public async Task DisposeAsync()
    {
        await browser.DisposeAsync();
        playwright.Dispose();
    }

    private async Task<Dictionary<string, string>> Found() => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(await page.EvaluateAsync<string>("() => JSON.stringify(found())"))!;
    private async Task<string[]> Used(Func<Task> gesture)
    {
        await page.EvaluateAsync("() => { used.length = 0; }");
        await gesture();
        await page.WaitForTimeoutAsync(60);
        return await page.EvaluateAsync<string[]>("() => used");
    }

    [Fact]
    public async Task Removing_a_review_button_does_not_refresh_the_application_but_removing_a_real_control_does()
    {
        Assert.False(await page.EvaluateAsync<bool>("""
            async () => {
                const button = document.querySelector("#own");
                button.setAttribute("aria-disabled", "true");
                button.remove();
                await Promise.resolve();
                return !!p.timer;
            }
            """));
        await page.EvaluateAsync("() => document.querySelector('#other').remove()");
        await page.WaitForFunctionAsync("() => changes === 1");
        Assert.DoesNotContain("List.filter", (await Found()).Keys);
    }

    [Fact]
    public async Task Each_control_is_told_apart_from_the_others_that_look_like_it()
    {
        var found = await Found();
        Assert.Equal(new Dictionary<string, string>
        {
            ["List.tab"] = "Plantillas12 1 1 -1 0", ["List.row"] = "r1 1 1 -1 -1", ["List.filter"] = "other 1 1 -1 -1", ["List.grid"] = "grid 1 1 -1 -1", ["app.menu"] = "menu 1 1 -1 -1",
            ["Editor.key"] = "key 1 1 -1 -1", ["Editor.step"] = "step1 1 1 -1 -1", ["Editor.kind"] = "kind 1 1 0 -1", ["Editor.flag"] = "flag 1 1 -1 -1", ["Editor.card"] = "card 1 1 -1 -1",
            ["Editor.zone"] = "zone 1 1 -1 -1", ["Editor.save"] = "ok1 1 0 -1 -1", ["Reason.save"] = "ok2 1 1 -1 -1", ["Reason.approve"] = "inner 1 1 -1 -1", ["Mapping.target"] = "target 1 1 -1 -1", ["Tree.pick"] = "branch 1 1 -1 -1", ["Clients.grid"] = "people 1 1 -1 -1", ["Sheet.log"] = "log 1 1 -1 -1",
        }.OrderBy(p => p.Key), found.OrderBy(p => p.Key));
    }

    [Fact]
    public async Task Only_a_real_use_counts_and_the_value_never_leaves_the_page()
    {
        Assert.Equal(["List.grid"], await Used(() => page.ClickAsync("#cell")));
        Assert.Empty(await Used(() => page.ClickAsync("#head"))); // ordenar no es abrir
        Assert.Equal(["List.row"], await Used(() => page.ClickAsync("#r2")));
        Assert.Empty(await Used(() => page.ClickAsync("#key"))); // entrar en el campo no es rellenarlo
        Assert.Equal(["Editor.key"], await Used(async () => { await page.FillAsync("#key", "secreto"); await page.PressAsync("#key", "Tab"); }));
        Assert.Empty(await Used(async () => { await page.FillAsync("#incard", "x"); await page.PressAsync("#incard", "Tab"); })); // escribir dentro de una tarjeta no es arrastrarla
        Assert.Equal(["Editor.flag"], await Used(() => page.ClickAsync("text=Obligatorio")));
        Assert.Empty(await Used(() => page.ClickAsync("#kind"))); // desplegar no es elegir
        await page.EvaluateAsync("""() => { document.querySelector("#kind").setAttribute("aria-expanded", "true"); document.querySelector(".cdk-overlay-container").insertAdjacentHTML("beforeend", '<div class="cdk-overlay-pane"><div role="listbox"><div role="option" id="opt">Fin</div></div></div>'); }""");
        Assert.Equal(["Editor.kind"], await Used(() => page.ClickAsync("#opt")));
        Assert.Equal(["Editor.zone"], await Used(() => page.EvaluateAsync("""() => document.querySelector("#zone").dispatchEvent(new DragEvent("drop", { bubbles: true, cancelable: true }))""")));
        Assert.Equal(["Reason.save"], await Used(() => page.ClickAsync("#ok2")));
        Assert.Equal(["Reason.approve"], await Used(() => page.ClickAsync("#inner")));
        Assert.Empty(await Used(() => page.EvaluateAsync("""() => document.querySelector("#unfold").click()"""))); // desplegar una rama no es elegirla
        Assert.Equal(["Tree.pick"], await Used(() => page.EvaluateAsync("""() => document.querySelector("#leaf").click()""")));
        Assert.Equal(["Tree.pick"], await Used(() => page.EvaluateAsync("""() => document.querySelector("#tick").click()""")));
        Assert.Empty(await Used(() => page.ClickAsync("#own"))); // el propio panel de ayuda
        Assert.Empty(await Used(() => page.ClickAsync("#cancel2")));
    }

    [Fact]
    public async Task A_new_row_is_the_one_to_fill_and_later_the_one_last_used()
    {
        await Found();
        await page.EvaluateAsync("""() => document.querySelector("#steps").insertAdjacentHTML("beforeend", '<div class="field"><label>Clave</label><div><input id="step2"></div></div>')""");
        Assert.StartsWith("step2 ", (await Found())["Editor.step"], StringComparison.Ordinal);
        Assert.Equal(["Editor.step"], await Used(async () => { await page.FillAsync("#step1", "x"); await page.PressAsync("#step1", "Tab"); }));
    }

    [Fact]
    public async Task Sending_a_form_with_the_keyboard_counts_once()
    {
        await page.EvaluateAsync("""() => document.querySelectorAll("form").forEach(f => f.addEventListener("submit", e => e.preventDefault()))""");
        Assert.Equal(["Reason.save"], await Used(() => page.EvaluateAsync("""() => document.querySelector("[data-ia-view=Reason]").requestSubmit()""")));
        await page.EvaluateAsync("() => { document.querySelector('#ok2').disabled = true; }");
        Assert.Empty(await Used(() => page.EvaluateAsync("""() => document.querySelector("[data-ia-view=Reason]").requestSubmit()"""))); // con el botón apagado no se envía nada
    }

    [Fact]
    public async Task A_button_that_is_put_on_and_off_is_not_a_chosen_tab()
    {
        await page.EvaluateAsync("() => document.querySelector('#r1').setAttribute('aria-pressed', 'true')");
        Assert.EndsWith(" -1", (await Found())["List.row"], StringComparison.Ordinal); // la primera de una lista no es la que quiere el usuario
        await page.EvaluateAsync("() => { document.querySelector('#r2').remove(); document.querySelector('#other').removeAttribute('aria-pressed'); }");
        Assert.EndsWith(" -1", (await Found())["List.row"], StringComparison.Ordinal);
        await page.EvaluateAsync("() => document.querySelector('#log').setAttribute('aria-pressed', 'true')");
        Assert.EndsWith(" 1", (await Found())["Sheet.log"], StringComparison.Ordinal); // con un rótulo fijo, ya está puesto
    }

    [Fact]
    public async Task What_a_button_is_called_goes_before_what_clarifies_it()
    {
        // «Historial» es otro control; aquí solo aclara a «Plantillas 3».
        await page.EvaluateAsync("""() => document.querySelector("#log").insertAdjacentHTML("beforebegin", '<button id="extra" aria-label="Borrar: Nota" title="Historial"></button>')""");
        Assert.StartsWith("log ", (await Found())["Sheet.log"], StringComparison.Ordinal);
        await page.EvaluateAsync("() => document.querySelector('#log').remove()");
        Assert.StartsWith("extra ", (await Found())["Sheet.log"], StringComparison.Ordinal); // sin nada mejor, vale
    }

    [Fact]
    public async Task The_same_name_in_another_section_is_not_it()
    {
        Assert.DoesNotContain("Editor.quit", (await Found()).Keys);
        await page.EvaluateAsync("""() => document.querySelector("#key").insertAdjacentHTML("afterend", '<button id="quit" data-ia-view="Frame">Cancelar</button>')""");
        Assert.StartsWith("quit ", (await Found())["Editor.quit"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_is_dragged_goes_to_another_zone()
    {
        await page.EvaluateAsync("""() => { const zone = document.querySelector("#zone"); zone.append(document.querySelector("#card")); zone.insertAdjacentHTML("afterend", '<div id="zone2" class="zone">Aquí</div>'); }""");
        Assert.StartsWith("zone2 ", (await Found())["Editor.zone"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Of_several_alike_the_one_that_can_be_used_goes_first()
    {
        await page.EvaluateAsync("() => document.querySelector('#r1').disabled = true");
        Assert.StartsWith("r2 ", (await Found())["List.row"], StringComparison.Ordinal);
        await page.EvaluateAsync("() => document.querySelector('#r2').disabled = true");
        Assert.StartsWith("r1 ", (await Found())["List.row"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_field_does_not_pass_for_its_namesake_in_another_section()
    {
        await page.EvaluateAsync("""() => document.querySelector("#steps").replaceChildren()""");
        var found = await Found();
        Assert.StartsWith("key ", found["Editor.key"], StringComparison.Ordinal);
        Assert.DoesNotContain("Editor.step", found.Keys);
    }

    [Fact]
    public async Task A_field_with_suggestions_counts_when_its_list_closes()
    {
        // Como un autocompletado: apretar sobre una sugerencia le quita el foco al campo antes de soltar el botón.
        await page.EvaluateAsync("""
            () => {
                const key = document.querySelector("#key");
                key.setAttribute("role", "combobox"); key.setAttribute("aria-expanded", "false");
                key.addEventListener("focus", () => key.setAttribute("aria-expanded", "true"));
                document.body.insertAdjacentHTML("beforeend", '<div class="cdk-overlay-pane" id="list" style="position:fixed;left:0;top:0;width:200px;height:60px;background:white" tabindex="0">España</div>');
                document.querySelector("#list").addEventListener("click", () => { key.value = "España"; key.setAttribute("aria-expanded", "false"); });
            }
            """);
        await page.FocusAsync("#key");
        await page.Keyboard.TypeAsync("Espa");
        await page.Mouse.MoveAsync(20, 20);
        Assert.Empty(await Used(async () => { await page.Mouse.DownAsync(); await page.WaitForTimeoutAsync(300); }));
        Assert.Equal(["Editor.key"], await Used(async () => { await page.Mouse.UpAsync(); await page.WaitForTimeoutAsync(300); }));
        // Sin teclear nada, elegir también cuenta; y cerrar sin elegir, no.
        await page.EvaluateAsync("""() => { document.querySelector("#key").value = "Francia"; }""");
        Assert.Equal(["Editor.key"], await Used(async () => { await page.FocusAsync("#key"); await page.WaitForTimeoutAsync(300); await page.Mouse.ClickAsync(20, 20); await page.WaitForTimeoutAsync(300); }));
        Assert.Empty(await Used(async () => { await page.FocusAsync("#key"); await page.WaitForTimeoutAsync(300); await page.EvaluateAsync("""() => document.querySelector("#key").setAttribute("aria-expanded", "false")"""); await page.WaitForTimeoutAsync(300); }));
    }

    [Fact]
    public async Task A_change_in_the_page_is_announced_without_asking()
    {
        await Found();
        // Al abrir la lista también se pulsa: esa lectura no se puede quedar con el cambio.
        await page.EvaluateAsync("""() => { const list = document.querySelector("#kind"); list.setAttribute("aria-expanded", "true"); list.click(); }""");
        await page.WaitForFunctionAsync("() => changes === 1");
        // Lo que no toca a ningún control no despierta a nadie.
        await page.EvaluateAsync("""() => document.querySelector("#zone").append("texto")""");
        await page.WaitForTimeoutAsync(300);
        Assert.Equal(1, await page.EvaluateAsync<int>("() => changes"));
    }

    [Fact]
    public async Task What_another_panel_covers_cannot_be_used()
    {
        await page.EvaluateAsync("""() => { document.querySelector("#p1").style.cssText = "position:fixed;inset:0 0 0 60%;background:white"; document.querySelector("#p2").style.cssText = "position:fixed;inset:0 0 0 50%;background:white"; }""");
        var found = await Found();
        Assert.StartsWith("key 0", found["Editor.key"], StringComparison.Ordinal);
        Assert.StartsWith("ok2 1", found["Reason.save"], StringComparison.Ordinal);
        Assert.StartsWith("r1 1", found["List.row"], StringComparison.Ordinal); // al lado, sin tapar
        // Una lista desplegada encima no es otra pantalla.
        await page.EvaluateAsync("""() => document.querySelector(".cdk-overlay-container").insertAdjacentHTML("beforeend", '<div class="cdk-overlay-pane" style="position:fixed;inset:0;background:white"><div role="listbox">Fin</div></div>')""");
        Assert.StartsWith("ok2 1", (await Found())["Reason.save"], StringComparison.Ordinal);
        await page.EvaluateAsync("""() => document.querySelector("#p2").remove()""");
        Assert.StartsWith("key 1", (await Found())["Editor.key"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_closed_panel_disappears_and_nothing_is_left_behind()
    {
        await page.EvaluateAsync("""() => document.querySelector("#p2").remove()""");
        var found = await Found();
        Assert.DoesNotContain("Reason.save", found.Keys);
        Assert.DoesNotContain("Reason.approve", found.Keys);
        await page.EvaluateAsync("""() => { const [l] = m.scan(p).split(";"); m.mark(p, +l.split(",")[1], true); m.mark(p, 0, false); m.close(p); }""");
        Assert.Equal(0, await page.Locator("[data-ia-target]").CountAsync());
        Assert.Empty(await Used(() => page.ClickAsync("#r1")));
    }
}
