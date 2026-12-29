using FunctionalMap;
using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace FunctionalMapTests;

/// <summary>Una guía solo puede afirmar lo que está en el código, y todo lo que hay tiene que quedar explicado.</summary>
public class GuideTests
{
    private static SurfaceAction Action(string view, string name, string kind = "click", string? label = null, string[]? path = null, string[]? calls = null, string[]? opens = null, string[]? goes = null,
        string? off = null, string? when = null, string? css = null, string? by = null) => new($"{view}/{name}", view, kind, "DnetButton", "OnClick", label, null, path ?? [], null, false, off, [],
        when is null ? [] : [new SurfaceCondition(when, true, [])], new([.. calls ?? []], [.. opens ?? []], [.. goes ?? []], []), $"{view}.nwui", 1, css, by);

    private static SurfaceView View(string name, string[]? routes = null, string[]? shownIn = null) => new(name, null, routes ?? [], SurfaceEffects.None, shownIn ?? [], null, $"{name}.nwui", 1);

    private static readonly SurfaceDocument Surface = new()
    {
        Links = new Dictionary<string, IReadOnlyList<string>> { ["/pedidos"] = ["Pedidos"] },
        AppId = "app", SourceRevision = "r", Fingerprint = "f", Jobs = [], Gaps = [],
        Views = [View("Orders", ["/pedidos"]), View("Toolbar", shownIn: ["Orders"]), View("NewOrder"), View("Order", ["/pedidos/{id}"]), View("Frame", shownIn: ["NewOrder"]), View("Returns", shownIn: ["Orders"])],
        Actions =
        [
            Action("Toolbar", "Open", label: "Nuevo", opens: ["NewOrder"]),
            Action("Orders", "tab", "choose", "Activos · Cerrados") with { Binding = "tab" },
            Action("Orders", "Reload", "component", when: "tab.Value == OrdersTab.Returns") with { Element = "Returns" },
            Action("Returns", "Accept", label: "Aceptar"),
            Action("Orders", "Row", "grid", goes: ["/Pedidos/{}"]),
            Action("Order", "Cancel", label: "Anular", calls: ["DELETE /api/pedidos/{}"]),
            Action("NewOrder", "name", "text", "Nombre"),
            Action("NewOrder", "reason", "text", "Motivo", when: "Late.Value"),
            Action("NewOrder", "Save", label: "Listo ? «Crear» : «Guardar»", calls: ["POST /api/pedidos"], off: "name.Value.Length == 0", by: "Frame"),
            Action("NewOrder", "Mark", label: "item.Name", by: "Frame"),
        ],
        Endpoints =
        [
            new("POST /api/pedidos", ["CrearPedidos"], null, ["Problem: El pedido ya existe.", "InvalidOperationException"], [], [], "p", 1),
            new("DELETE /api/pedidos/{id}", [], null, [], [], [], "p", 1),
        ],
    };

    private static GuideDocument Guide(params GuideStep[] steps) => new()
    {
        AppId = "app", Views = ["Toolbar", "NewOrder"], Places = new Dictionary<string, string> { ["/pedidos"] = "Pedidos" },
        Tasks = [new("crear", "Crear un pedido", ["nuevo pedido"], "Un pedido es un encargo.", steps, "Queda en la lista.", "CrearPedidos", [new("El pedido ya existe", "Cambia el nombre.")])],
        Topics = [new("que", "Qué es un pedido", ["pedido"], "Un encargo.")], Omitted = [new("NewOrder/Mark", "No cambia nada.")],
    };

    private static readonly GuideStep[] Right =
    [
        new("Orders/tab", "Abre «Activos».", Option: "Activos"), new("Toolbar/Open", "Pulsa «Nuevo»."), new("NewOrder/name", "Escribe el nombre.", "nombre"), new("NewOrder/reason", "Di el motivo.", When: "Si va con retraso."),
        new("NewOrder/Save", "Pulsa «Crear».", Disabled: "Falta el nombre."),
    ];

    [Fact]
    public void Localized_options_share_an_identifier_but_not_their_names()
    {
        static GuideStep Tab(string label) => new("Orders/tab", "Choose.", Option: label) { OptionId = "active" };
        var es = GuideCompiler.Compile(Guide(Tab("Activos")), Surface);
        var en = GuideCompiler.Compile(Guide(Tab("Active")) with { Locale = "en-US" }, Surface);
        var key = es.Features[0].Feature.Steps.Last().Target;
        Assert.Equal(key, en.Features[0].Feature.Steps.Last().Target);
        Assert.Equal("tab--active", key.Id);
        Assert.Equal("Active", en.Targets.Targets.Single(t => t.Id == key.Id).Label);
        Assert.Throws<InvalidOperationException>(() => GuideCompiler.Compile(Guide(Tab("Activos"), Tab("Cerrados")), Surface));
    }

    [Fact]
    public void Step_provenance_needs_feature_step_and_target_from_the_snapshot()
    {
        var map = MapValidatorTests.Sample();
        var catalog = GuideCatalogCompiler.Compile(map, "revision", "es-ES",
            new HashSet<(string, string, string)> { ("other", "open", NodeIds.Target("list", "open")) });
        Assert.Empty(catalog.Variants);
        Assert.Equal(new StepSource("revision", "customers.create", "open"), Assert.Single(catalog.Unverified));
    }

    [Fact]
    public void A_right_guide_leaves_nothing_unexplained()
    {
        var coverage = GuideChecker.Check(Guide(Right), Surface, ["Activos", "Cerrados"]);
        Assert.Empty(coverage.Errors);
        Assert.Empty(coverage.Missing);
        Assert.Equal((5, 4, 1, 1, 1), (coverage.Actions, coverage.Explained, coverage.Omitted, coverage.Refusals, coverage.RefusalsExplained));
    }

    [Fact]
    public void What_the_code_does_not_say_is_refused()
    {
        string Error(params GuideStep[] steps) => string.Join("\n", GuideChecker.Check(Guide(steps), Surface, ["Activos"]).Errors);
        Assert.Contains("/pedidos no se llama «Encargos» en la aplicación, sino «Pedidos».", GuideChecker.Check(Guide(Right) with { Places = new Dictionary<string, string> { ["/pedidos"] = "Encargos" } }, Surface, ["Activos"]).Errors);
        Assert.Contains("no existe la acción NewOrder/Print", Error(new GuideStep("NewOrder/Print", "Imprime.")));
        Assert.Contains("ningún paso anterior lleva a NewOrder", Error(new GuideStep("Orders/tab", "a"), Right[2]));
        Assert.Contains("solo aparece si Late.Value", Error(Right[1], Right[3] with { When = null }));
        Assert.Contains("se desactiva con", Error(Right[1], Right[4] with { Disabled = null }));
        Assert.Contains("ningún texto «Borrados»", Error(Right[0] with { Option = "Borrados" }));
        Assert.Contains("no es un paso anterior", Error(Right[1], Right[2] with { RepeatFrom = "luego" }));
        Assert.Contains("no se puede soltar", Error(Right[1], Right[2] with { DropOn = "NewOrder/Save" }));
        Assert.Contains("ninguna de sus operaciones exige CrearPedidos", Error(Right[1]));
        // Lo que se dibuja en otra pestaña no se ve hasta elegirla.
        Assert.Contains("Returns solo se ve al elegirla en Orders/tab", Error(new GuideStep("Returns/Accept", "a")));
        Assert.DoesNotContain("solo se ve", Error(Right[0], new GuideStep("Returns/Accept", "a")));
        // Tampoco está lo que abre un paso que se saltó.
        Assert.Contains("NewOrder solo se abre si se hace un paso opcional", Error(Right[1] with { Optional = true }, Right[2]));
        Assert.DoesNotContain("paso opcional", Error(Right[1] with { Optional = true }, Right[2] with { When = "Al pulsar «Nuevo»." }));
        // Abrir una fila lleva a la ficha aunque la dirección cambie de mayúsculas.
        Assert.DoesNotContain("lleva a Order", Error(new GuideStep("Orders/Row", "a"), new GuideStep("Order/Cancel", "b")));
    }

    [Fact]
    public void What_is_not_explained_is_listed()
    {
        var guide = Guide(Right[1], Right[2], Right[4]);
        guide = guide with { Tasks = [guide.Tasks[0] with { Problems = null }], Omitted = [] };
        var missing = string.Join("\n", GuideChecker.Check(guide, Surface).Missing);
        Assert.Contains("NewOrder/reason", missing);
        Assert.Contains("NewOrder/Mark", missing);
        Assert.Contains("El pedido ya existe.", missing);
        Assert.DoesNotContain("InvalidOperationException", missing);
    }

    [Fact]
    public void It_becomes_tasks_for_the_agent_and_controls_for_the_page()
    {
        var compiled = GuideCompiler.Compile(Guide(Right), Surface);
        Assert.Empty(compiled.Unreachable);
        var task = compiled.Features[0].Feature;
        Assert.True(task is { Adaptive: true, RequiredCapability: "CrearPedidos", Closing: "Queda en la lista.", Area: "Pedidos" });
        Assert.Equal(["menu", "p1", "p2", "nombre", "p4", "p5"], task.Steps.Select(s => s.Id));
        Assert.True(task.Steps[0] is { Approach: true, Explanation: "Abre «Pedidos» en el menú." });
        Assert.Equal(new Target("Orders", "tab--Activos"), task.Steps[1].Target);
        Assert.Equal(("Si va con retraso.", "Falta el nombre."), (task.Steps[4].Condition, task.Steps[5].Blocked));
        Assert.Empty(compiled.Features[1].Feature.Steps);

        GuideTarget Of(string id) => compiled.Targets.Targets.Single(t => t.Id == id);
        Assert.Equal("a[href$=\"/pedidos\" i], a[href=\"pedidos\" i]", Of("menu.pedidos").Css);
        Assert.Equal(("click", "Activos{}"), (Of("tab--Activos").Kind, Assert.Single(Of("tab--Activos").Names!)));
        // El botón del pie común se busca en el pie, no entre los de la pantalla.
        Assert.Equal((("Frame", "NewOrder"), "Crear|Guardar"), ((Of("Save").By, Of("Save").View), string.Join('|', Of("Save").Names!)));
        // Cada paso cita el código que lo respalda, y el catálogo resultante es válido. Con otro código no se mezcla.
        MapDocument Map(string revision) => new() { Build = new("app", "1", revision, "net10.0", "f"), Evidence = [], Nodes = [], Edges = [], Inventory = [], Features = [], Problems = [] };
        Assert.Empty(MapValidator.Validate(compiled.AddTo(compiled.AddTo(Map("r")))));
        Assert.Throws<InvalidOperationException>(() => compiled.AddTo(Map("otra")));
        // Todo lo que sale hacia el protocolo cabe en él.
        Assert.All(task.Steps, s => Assert.True(ProtocolLimits.IsValidId(s.Target.Scope) && ProtocolLimits.IsValidId(s.Target.Id)));
    }

    [Fact]
    public void A_field_without_a_fixed_label_is_told_apart_from_the_lists_beside_it()
    {
        var surface = Surface with { Actions = [.. Surface.Actions, Action("NewOrder", "custom", "text"), Action("NewOrder", "city", "choose", "Ciudad"), Action("NewOrder", "day", "date", "Fecha")] };
        var compiled = GuideCompiler.Compile(Guide([.. Right, new("NewOrder/custom", "Rellena el campo.")]), surface);
        Assert.Equal(["Ciudad", "Fecha", "Motivo", "Nombre"], compiled.Targets.Targets.Single(t => t.Id == "custom").Not!.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Two_controls_with_the_same_name_are_told_apart_by_the_block_around_each()
    {
        // «Quitar» en la cabecera y en cada fila; tres campos cuyo rótulo sale de los datos, dos de ellos dibujados con otra etiqueta.
        var surface = Surface with
        {
            Actions =
            [
                .. Surface.Actions, Action("NewOrder", "Remove", label: "Quitar") with { Blocks = ["div.head", "div.card"] }, Action("NewOrder", "Remove#2", label: "Quitar") with { Blocks = ["div.row", "div.card"] },
                Action("NewOrder", "short", "text", "Field.Label") with { Element = "DnetInputText" }, Action("NewOrder", "price", "text", "Field.Label") with { Element = "DnetInputText", Blocks = ["div.price"] },
                Action("NewOrder", "long", "text", "Field.Label") with { Element = "DnetInputTextArea" }, Action("NewOrder", "Add", label: "«Añadir» + \" · \" + Block.Label"),
                // Dos listas con el mismo aspecto en pestañas distintas, y otra fila dentro de una sección.
                Action("NewOrder", "OpenRow", label: "Item.Name", when: "tab.Value == 1") with { Selector = "button.item" }, Action("NewOrder", "EditRow", label: "Item.Key", when: "tab.Value == 2") with { Selector = "button.item" }, Action("NewOrder", "Attend", label: "Item.Case") with { Selector = "button.item", Blocks = ["section.alerts"] },
            ],
        };
        var steps = new[] { "Remove", "Remove#2", "short", "price", "long", "Add", "OpenRow", "EditRow" }.Select(n => new GuideStep("NewOrder/" + n, "Hazlo.")).ToArray();
        var compiled = GuideCompiler.Compile(Guide([.. Right, .. steps]), surface);
        Assert.Empty(compiled.Unreachable);
        GuideTarget Of(string id) => compiled.Targets.Targets.Single(t => t.Id == id);
        Assert.Equal(("div.head :is(button, a, [role=button])", "div.row *"), (Of("Remove").Css, Of("Remove").NotCss));
        Assert.Equal(("div.row :is(button, a, [role=button])", "div.head *"), (Of("Remove-2").Css, Of("Remove-2").NotCss));
        Assert.Equal("textarea", Of("long").Css);
        Assert.StartsWith("div.price :is(input", Of("price").Css, StringComparison.Ordinal);
        Assert.Equal("div.price *, textarea", Of("short").NotCss);
        Assert.All(new[] { "OpenRow", "EditRow" }, id => Assert.Equal(("button.item", "section.alerts *"), (Of(id).Css, Of(id).NotCss)));
        Assert.Equal("Añadir · {}", Assert.Single(Of("Add").Names!));
    }

    [Fact]
    public void Two_lists_that_look_the_same_in_the_same_place_are_reported()
    {
        var surface = Surface with { Actions = [.. Surface.Actions, Action("NewOrder", "Mine", label: "Item.Name") with { Selector = "button.item" }, Action("NewOrder", "Example", label: "Item.Text") with { Selector = "button.item" }] };
        Assert.Equal(["NewOrder/Mine"], GuideCompiler.Compile(Guide([.. Right, new("NewOrder/Mine", "Elige una.")]), surface).Unreachable);
    }

    [Fact]
    public void The_day_and_the_time_of_the_same_label_are_told_apart()
    {
        var surface = Surface with { Actions = [.. Surface.Actions, Action("NewOrder", "day", "date", "Empieza") with { Element = "DayPickerField" }, Action("NewOrder", "time", "date", "Empieza") with { Element = "DnetTimePicker" }, Action("NewOrder", "note", "text", "Nota"), Action("NewOrder", "note#2", "text", "Nota")] };
        var compiled = GuideCompiler.Compile(Guide([.. Right, new("NewOrder/day", "Elige el día."), new("NewOrder/time", "Pon la hora."), new("NewOrder/note", "Escríbela.")]), surface);
        Assert.Equal(["input[role=combobox]:not([inputmode=numeric])", "input[role=combobox][inputmode=numeric]"], new[] { "day", "time" }.Select(id => compiled.Targets.Targets.Single(t => t.Id == id).Css));
        Assert.Equal(["NewOrder/note"], compiled.Unreachable);
    }

    [Fact]
    public void Sending_the_form_is_the_same_as_its_button()
    {
        var surface = Surface with { Actions = [.. Surface.Actions.Where(a => a.Id != "NewOrder/Save"), Surface.Actions.Single(a => a.Id == "NewOrder/Save") with { Binding = "_ = SaveAsync()" }, Action("NewOrder", "Save#2", "submit") with { Binding = "SaveAsync", Selector = "form.order" }] };
        var compiled = GuideCompiler.Compile(Guide(Right), surface);
        Assert.Equal([("Save", "form.order")], compiled.Targets.Targets.Where(t => t.Form is not null).Select(t => (t.Id, t.Form!)));
    }

    [Fact]
    public void What_a_guide_leaves_out_is_empty()
    {
        var guide = GuideSerializer.Read("""{"schemaVersion":1,"appId":"app","views":[],"tasks":[]}""");
        Assert.Equal(0, guide.Topics.Count + guide.Places.Count + guide.Problems.Count + guide.Omitted.Count);
    }

    [Theory]
    [InlineData("Guardar", "Guardar")]
    [InlineData("Listo ? «Crear» : «Guardar»", "Crear|Guardar")]
    [InlineData("Ronda {0}", "Ronda {}")]
    [InlineData("item.Title", null)]
    [InlineData("AcceptText", null)]
    [InlineData("field!.Name", null)]
    [InlineData("this.Label", null)]
    [InlineData("Label(row)", null)]
    [InlineData(null, null)]
    [InlineData("$\"{«Editar»}: {Title()}\"", "Editar: {}")]
    [InlineData("$\"{IsPdf(File) ? «Ver PDF» : «Ver documento»}: {File.Name}\"", "Ver PDF: {}|Ver documento: {}")]
    [InlineData("$\"{Item.Name}: {Item.Key}\"", null)]
    [InlineData("Nota notes.Value.Count", "Nota{}")]
    [InlineData("Formulario DraftCount", "Formulario{}")]
    [InlineData("PageLabel(view.Index)", null)]
    [InlineData("NoteTitle(note) note.Text", null)]
    [InlineData("Number(width) + \" pt\"", "{} pt")]
    [InlineData("name + \" · \"", null)]
    [InlineData("Item.Reason switch «Enviar» | «Decidir»", "Enviar|Decidir")]
    public void Only_fixed_labels_are_names(string? label, string? names) => Assert.Equal(names, GuideCompiler.Names(label) is { } found ? string.Join('|', found) : null);
}
