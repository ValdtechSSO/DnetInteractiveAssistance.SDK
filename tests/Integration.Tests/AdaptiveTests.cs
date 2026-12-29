using InteractiveAssistance.Agent;
using InteractiveAssistance.Browser;
using InteractiveAssistance.Core;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using InteractiveAssistance.Transport;

namespace Integration.Tests;

/// <summary>Tareas con condiciones, opciones, repeticiones y arrastrar, sobre controles que la aplicación no ha registrado.</summary>
public class AdaptiveTests
{
    /// <summary>Página ficticia: se sabe qué controles hay, y avisa cuando el usuario usa uno.</summary>
    private sealed class FakePage(params string[] ids) : IPageLocator, IAssistanceVisuals
    {
        private sealed class Control { public int Node; public bool Enabled = true, Visible = true; public bool? Selected, Expanded; }
        private readonly Dictionary<int, Control> present = [];
        private readonly Queue<int> queue = new();
        private TaskCompletionSource<int?>? waiting;
        private TaskCompletionSource signal = new();
        private int nodes;

        public IReadOnlyList<PageTarget> Targets { get; } = [.. ids.Select(i => new PageTarget(At(i), i.EndsWith("zone", StringComparison.Ordinal) ? "drop" : "click", i))];
        public List<string> Said { get; } = [];
        public List<string> Pointed { get; } = [];
        public List<string> Cursor { get; } = [];
        public int Marks { get; private set; }

        public static Target At(string id) => new(id.Split('.')[0], id.Split('.')[1]);
        public IReadOnlyList<PageControl> Scan() => [.. present.Select(p => new PageControl(p.Key, p.Value.Node, new ElementState(p.Value.Visible, p.Value.Enabled, p.Value.Expanded, Selected: p.Value.Selected)))];
        public void Show(params string[] shown) { foreach (var id in shown) present[Array.IndexOf(ids, id)] = new() { Node = ++nodes }; Push(-1); }
        public void Hide(params string[] hidden) { foreach (var id in hidden) present.Remove(Array.IndexOf(ids, id)); Push(-1); }
        public void Set(string id, bool enabled = true, bool? selected = null, bool? expanded = null) { var c = present[Array.IndexOf(ids, id)]; (c.Enabled, c.Selected, c.Expanded) = (enabled, selected, expanded); Push(-1); }
        public void Cover(string id, bool covered) { present[Array.IndexOf(ids, id)].Visible = !covered; Push(-1); }
        public void Use(string id) => Push(Array.IndexOf(ids, id));

        private void Push(int item) { if (waiting is { } w) { waiting = null; w.SetResult(item); } else queue.Enqueue(item); }
        public Task<int?> NextAsync() => queue.TryDequeue(out var item) ? Task.FromResult<int?>(item) : (waiting = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        public (double X, double Y, double Width, double Height) Measure(int node) => (0, 0, 1, 1);
        public void Reveal(int node, string block) { }
        public void Mark(int node, bool on) => Marks++;
        public void Focus(int node) { }
        public void Dispose() => waiting?.TrySetResult(null);

        private string Name(IElementHandle handle) => ids[present.Single(p => p.Value.Node == ((PageControlHandle)handle).Node).Key];
        private void Signal() { var s = signal; signal = new(TaskCreationOptions.RunContinuationsAsynchronously); s.TrySetResult(); }
        ValueTask<bool> IAssistanceVisuals.HighlightAsync(IElementHandle e, TimeSpan d, CancellationToken ct) { Pointed.Add(Name(e)); Signal(); return new(true); }
        ValueTask<bool> IAssistanceVisuals.MoveCursorAsync(IElementHandle e, TimeSpan d, CancellationToken ct) { Cursor.Add(Name(e)); Signal(); return new(true); }
        ValueTask IAssistanceVisuals.ExplainAsync(string text, IElementHandle? near, CancellationToken ct) { Said.Add(text); Signal(); return default; }
        void IAssistanceVisuals.Clear() { }

        public async Task Until(Func<bool> condition)
        {
            while (!condition())
                try { await signal.Task.WaitAsync(TimeSpan.FromSeconds(12)); }
                catch (TimeoutException) { Assert.Fail($"Sin progreso.\nDicho: {string.Join("\n  ", Said)}\nSeñalado: {string.Join(", ", Pointed)}"); }
        }

        public Task Told(string text) => Until(() => Said.Count > 0 && Said[^1].Contains(text, StringComparison.Ordinal));
    }

    private static ProcedureStep Step(string id, string target, string text, string? when = null, bool optional = false, string? repeat = null, string? drop = null, string? blocked = null, bool approach = false) => new()
    {
        Id = id, Target = FakePage.At(target), Explanation = text, Completion = new() { Activated = FakePage.At(target) }, Condition = when, Optional = optional, RepeatFrom = repeat,
        DropOn = drop is null ? null : FakePage.At(drop), Blocked = blocked, Approach = approach, Status = EvidenceStatus.Declared,
    };

    private sealed class DirectNode(int node) : IPageNodeHandle
    {
        public bool Matches(IPageLocator page, int candidate) => candidate == node;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_mixed_control_requires_node_identity_and_has_only_one_activation(bool same) => UiThread.Run(async () =>
    {
        var registry = new SemanticRegistry();
        var target = FakePage.At("form.save");
        var page = new FakePage("form.save");
        using var scope = registry.EnterScope("form");
        using var direct = registry.RegisterElement(new ElementRegistration
        {
            Target = target, Handle = new DirectNode(same ? 1 : 2), Role = ElementRole.Button, State = () => new(true, true)
        });
        page.Show("form.save");
        using var controls = new PageControls(registry, page, _ => { }, () => { });
        var before = registry.Snapshot("session", "build", "en-US");
        Assert.Equal(!same, before.Partial);
        if (same)
        {
            Assert.Single(before.Elements);
            Assert.Null(registry.Resolve(target, out var registration));
            Assert.IsType<DirectNode>(registration!.Handle);
        }
        else
        {
            Assert.Empty(before.Elements);
            Assert.Equal(ErrorCode.TargetAmbiguous, registry.Resolve(target, out _));
        }
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Refreshing += () => observed.TrySetResult();
        page.Use("form.save");
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        direct.NotifyActivated();
        Assert.Equal(same ? 1 : 0, registry.Snapshot("session", "build", "en-US").Activations?.Count ?? 0);
    });

    private static readonly string[] Controls = ["app.menu", "list.new", "list.tab", "form.name", "form.extra", "form.add", "form.kind", "form.card", "form.zone", "form.save"];

    private static readonly ProductFeature Create = new()
    {
        Id = "create", Title = "Crear un proceso", Aliases = ["nuevo proceso"], Description = "Un proceso reparte el trabajo.", Closing = "El proceso queda como borrador.", Adaptive = true,
        Steps =
        [
            Step("menu", "app.menu", "Abre «Procesos» en el menú.", approach: true),
            Step("tab", "list.tab", "Abre la pestaña «Plantillas»."),
            Step("open", "list.new", "Pulsa «Nuevo proceso»."),
            Step("name", "form.name", "Escribe el nombre."),
            Step("extra", "form.extra", "Indica el motivo.", when: "Aparece si ya hubo otro."),
            Step("add", "form.add", "Pulsa «Añadir paso»."),
            Step("kind", "form.kind", "Elige el tipo.", optional: true),
            Step("move", "form.card", "Arrastra el paso a su sitio.", drop: "form.zone", optional: true),
            Step("save", "form.save", "Pulsa «Guardar».", blocked: "Falta el nombre."),
        ],
        Facts = [new("f1", ["ya existe un proceso con esa clave"], "Elige otra clave.", EvidenceStatus.Declared)],
    };

    private static readonly ProductFeature Fill = new()
    {
        Id = "fill", Title = "Rellenar pasos", Aliases = ["rellenar pasos"], Closing = "Listo.", Adaptive = true,
        Steps = [Step("add", "form.add", "Añade un paso."), Step("kind", "form.kind", "Elige el tipo."), Step("again", "form.extra", "¿Otro más?", optional: true, repeat: "kind"), Step("save", "form.save", "Guarda.")],
    };

    private static readonly ProductFeature Import = new()
    {
        Id = "import", Title = "Importar", Aliases = ["importar"], Closing = "Importados.", Adaptive = true,
        Steps = [Step("open", "list.new", "Abre."), Step("row", "form.kind", "Corrige una fila.", optional: true), Step("save", "form.save", "Pulsa «Importar».", when: "Aparece después de analizar.")],
    };

    private static readonly ProductFeature On = new() { Id = "on", Title = "Encender el módulo", Aliases = ["activar los procesos"], Closing = "Todos encendidos.", Adaptive = true, Steps = [] };
    private static readonly ProductFeature Publish = new()
    {
        Id = "publish", Title = "Publicar", Aliases = ["activar un proceso"], Closing = "Publicado.", Adaptive = true,
        Steps = [Step("menu", "app.menu", "Abre «Procesos» en el menú.", approach: true), Step("row", "list.new", "Pulsa el proceso.", when: "Tiene que haber alguno."), Step("save", "form.save", "Pulsa «Publicar».")],
    };

    private static readonly ProductFeature Topic = new() { Id = "what", Title = "Qué es un borrador", Aliases = ["borrador"], Closing = "Una versión que todavía no se usa.", Adaptive = true, Steps = [] };

    [Fact]
    public void A_step_beneath_another_panel_is_not_taken_as_done()
    {
        var page = new FakePage(Controls);
        page.Show("list.new");
        Run(page, async client =>
        {
            await client.AskAsync("importar");
            await page.Told("Abre.");
            page.Show("form.kind", "form.save"); page.Use("list.new");
            await page.Told("Corrige una fila.");
            page.Cover("form.save", true); page.Cover("form.kind", true); page.Use("form.kind");
            await page.Told("Termina o cierra lo que tienes abierto delante.");
            page.Cover("form.save", false);
            await page.Told("Pulsa «Importar».");
            page.Hide("form.save"); page.Use("form.save");
            await page.Told("Importados.");
        });
    }

    private static readonly ProductFeature Review = new()
    {
        Id = "review", Title = "Revisar un archivo", Aliases = ["revisar"], Closing = "Revisado.", Adaptive = true,
        Steps =
        [
            Step("menu", "app.menu", "Abre el menú.", approach: true),
            Step("open", "list.new", "Abre la ficha."),
            Step("again", "form.card", "Pulsa «Revisar».", when: "Aparece si hay archivos pendientes."),
            Step("view", "form.extra", "Mira el archivo.", optional: true),
            Step("save", "form.save", "Pulsa «Guardar»."),
        ],
    };

    [Fact]
    public void A_required_step_covered_by_what_the_user_opened_waits_for_them()
    {
        var page = new FakePage(Controls);
        page.Show("list.new");
        Run(page, async client =>
        {
            await client.AskAsync("revisar");
            await page.Told("Abre la ficha.");
            page.Hide("list.new"); page.Show("form.card", "form.extra", "form.save"); page.Use("list.new");
            await page.Told("Pulsa «Revisar».");
            page.Use("form.card");
            await page.Told("Mira el archivo.");
            page.Cover("form.save", true); page.Cover("form.extra", true); page.Cover("form.card", true); page.Use("form.extra");
            await page.Told("Termina o cierra lo que tienes abierto delante.");
            page.Cover("form.save", false);
            await page.Told("Pulsa «Guardar».");
        });
    }

    [Fact]
    public void On_the_right_screen_without_the_condition_it_says_what_is_missing()
    {
        var page = new FakePage(Controls);
        page.Show("app.menu", "list.new");
        Run(page, async client =>
        {
            await client.AskAsync("revisar");
            await page.Told("Abre la ficha.");
            page.Hide("list.new"); page.Show("form.name"); page.Use("list.new");
            await page.Told("Aparece si hay archivos pendientes.");
            Assert.DoesNotContain(page.Said, t => t.Contains("Abre el menú.", StringComparison.Ordinal));
        });
    }

    private static void Run(FakePage page, Func<AssistanceClient, Task> scenario) => UiThread.Run(async () =>
    {
        var registry = new SemanticRegistry();
        using var controls = new PageControls(registry, page, _ => { }, () => { });
        var knowledge = new InMemoryKnowledge("app", "1", [Create, Fill, Topic, On, Publish, Import, Review]);
        var policy = new AllowlistPolicy(new Dictionary<string, HostAction>(), new Dictionary<Target, string>(), new Dictionary<string, string?>());
        var (clientEnd, hostEnd) = InProcessChannel.CreatePair();
        var host = Task.Run(() => new AssistanceHost(new ProcedureAgent(), knowledge, new LexicalInterpreter(knowledge), policy, new HostLimits(), TimeProvider.System).RunAsync(hostEnd, FakeApp.User()));
        await using (var client = new AssistanceClient(registry, page, TimeProvider.System, new() { AppId = "app", AppVersion = "1" }))
        {
            Assert.True(await client.StartAsync(clientEnd));
            await scenario(client);
        }
        await host.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public void The_whole_task_from_another_page_with_a_condition_that_does_not_hold_and_a_drag()
    {
        var page = new FakePage(Controls);
        page.Show("app.menu");
        Run(page, async client =>
        {
            await client.AskAsync("nuevo proceso");
            await page.Told("Abre «Procesos» en el menú.");
            Assert.StartsWith("Un proceso reparte el trabajo.", page.Said[0]); // para qué sirve, solo al principio
            page.Show("list.tab", "list.new");
            page.Set("list.tab", selected: true);
            page.Use("app.menu");
            await page.Told("Pulsa «Nuevo proceso»."); // la pestaña ya estaba elegida
            page.Show("form.name", "form.add", "form.save");
            page.Set("form.save", enabled: false);
            page.Use("list.new");
            await page.Told("Escribe el nombre.");
            page.Use("form.name");
            await page.Told("Pulsa «Añadir paso»."); // el motivo no ha aparecido: ese paso no hace falta
            page.Show("form.kind", "form.card", "form.zone");
            page.Use("form.add");
            await page.Told("Elige el tipo.");
            await page.Until(() => page.Pointed[^1] == "form.kind");
            while (!client.Engine.SkipPointed()) await Task.Delay(5); // «Siguiente»
            await page.Told("Arrastra el paso");
            await page.Until(() => page.Cursor.Count > 0 && page.Cursor[^1] == "form.zone"); // enseña el recorrido
            page.Use("form.zone");
            await page.Told("Falta el nombre."); // no se puede guardar todavía, y dice por qué
            page.Set("form.save", enabled: true);
            await page.Told("Pulsa «Guardar».");
            page.Hide("form.name", "form.add", "form.kind", "form.card", "form.zone", "form.save");
            page.Use("form.save");
            await page.Told("El proceso queda como borrador.");
        });
        Assert.DoesNotContain(page.Said, s => s.Contains("Indica el motivo", StringComparison.Ordinal));
    }

    [Fact]
    public void Going_ahead_is_not_held_back_and_a_repetition_returns_to_its_step()
    {
        var page = new FakePage(Controls);
        page.Show("form.add", "form.kind", "form.extra", "form.save");
        Run(page, async client =>
        {
            await client.AskAsync("rellenar pasos");
            await page.Told("Añade un paso.");
            page.Use("form.kind"); // ya sabía seguir
            await page.Told("¿Otro más?");
            page.Use("form.extra");
            await page.Told("Elige el tipo.");
            page.Use("form.kind");
            await page.Until(() => page.Said.Count(s => s.Contains("¿Otro más?", StringComparison.Ordinal)) == 2);
            while (!client.Engine.SkipPointed()) await Task.Delay(5); // «Siguiente» no repite
            await page.Told("Guarda.");
            page.Use("form.save");
            await page.Told("Listo.");
        });
    }

    [Fact]
    public void A_task_whose_last_step_never_appears_is_not_told_as_done()
    {
        var page = new FakePage(Controls);
        page.Show("list.new");
        Run(page, async client =>
        {
            await client.AskAsync("importar");
            await page.Told("Abre.");
            page.Use("list.new"); // y no se abre nada con lo que importar
            await page.Told("No puedo seguir con «Importar»: el paso siguiente no aparece en esta pantalla. Aparece después de analizar.");
        });
        Assert.DoesNotContain(page.Said, s => s.Contains("Importados.", StringComparison.Ordinal));
    }

    [Fact]
    public void Closing_the_panel_halfway_leads_back_to_its_entry()
    {
        var page = new FakePage(Controls);
        page.Show("list.tab", "list.new");
        page.Set("list.tab", selected: true);
        Run(page, async client =>
        {
            await client.AskAsync("nuevo proceso");
            await page.Told("Pulsa «Nuevo proceso».");
            page.Show("form.name", "form.add", "form.save");
            page.Use("list.new");
            await page.Told("Escribe el nombre.");
            page.Hide("form.name", "form.add", "form.save");
            await page.Until(() => page.Said.Count(s => s.Contains("Pulsa «Nuevo proceso»", StringComparison.Ordinal)) == 2);
        });
    }

    [Fact]
    public void Explanations_and_messages_are_answered_without_leaving_the_task()
    {
        var page = new FakePage(Controls);
        page.Show("form.add", "form.kind", "form.extra", "form.save");
        Run(page, async client =>
        {
            await client.AskAsync("¿qué es un borrador?");
            await page.Told("Una versión que todavía no se usa.");
            await client.AskAsync("me sale que ya existe un proceso con esa clave");
            await page.Told("Elige otra clave.");
            await client.AskAsync("rellenar pasos");
            await page.Told("Añade un paso.");
            await client.AskAsync("¿qué es un borrador?");
            await page.Until(() => page.Said.Count(s => s.Contains("Una versión que todavía", StringComparison.Ordinal)) == 2);
            await page.Told("Añade un paso.");
        });
    }

    [Fact]
    public void With_the_menu_out_of_sight_it_says_where_to_go_and_waits()
    {
        var page = new FakePage(Controls);
        Run(page, async client =>
        {
            await client.AskAsync("nuevo proceso");
            await page.Told("Abre «Procesos» en el menú.");
            Assert.Empty(page.Pointed);
            page.Show("list.tab", "list.new");
            await page.Told("Abre la pestaña «Plantillas».");
        });
    }

    [Fact]
    public void With_the_menu_out_of_sight_a_conditional_first_step_does_not_hide_where_to_go()
    {
        var page = new FakePage(Controls);
        Run(page, async client =>
        {
            await client.AskAsync("activar un proceso");
            await page.Told("Abre «Procesos» en el menú.");
            Assert.Empty(page.Pointed);
            page.Show("list.new");
            await page.Told("Pulsa el proceso.");
        });
    }

    [Fact]
    public void With_nothing_to_choose_it_says_so_instead_of_sending_back_to_the_same_place()
    {
        var page = new FakePage(Controls);
        page.Show("app.menu");
        Run(page, async client =>
        {
            await client.AskAsync("activar un proceso"); // no «activar los procesos», que es otra tarea
            await page.Told("Abre «Procesos» en el menú.");
            page.Use("app.menu");
            await page.Told("Ahora mismo no puedes hacer «Publicar» en esta pantalla. Tiene que haber alguno.");
            Assert.Single(page.Pointed);
        });
    }

    [Fact]
    public void An_open_list_is_announced_so_the_panel_steps_aside() => UiThread.Run(async () =>
    {
        var (page, moved) = (new FakePage(Controls), 0);
        page.Show("form.kind");
        var registry = new SemanticRegistry();
        using var controls = new PageControls(registry, page, _ => { }, () => moved++);
        registry.Refresh();
        Assert.Equal(0, moved);
        page.Set("form.kind", expanded: true);
        for (var i = 0; i < 100 && moved == 0; i++) await Task.Delay(5);
        Assert.Equal(1, moved);
        registry.Refresh();
        Assert.Equal(1, moved); // solo al abrirse o cerrarse
    });

    [Fact]
    public void A_control_drawn_again_is_the_same_control()
    {
        var page = new FakePage(Controls);
        page.Show("form.add", "form.kind", "form.extra", "form.save");
        Run(page, async client =>
        {
            await client.AskAsync("rellenar pasos");
            await page.Told("Añade un paso.");
            page.Show("form.add"); // otro nodo
            await Task.Delay(50);
            page.Use("form.add");
            await page.Told("Elige el tipo.");
        });
        Assert.Single(page.Said, s => s.Contains("Añade un paso", StringComparison.Ordinal));
    }
}
