using System.Diagnostics;
using FunctionalMap;
using FunctionalMap.Analyzer;
using InteractiveAssistance.Agent;

namespace FunctionalMapTests;

/// <summary>Copia de trabajo del proyecto sin identidades, dentro del repositorio para heredar sus versiones de paquetes.</summary>
public sealed class FixtureCopy : IDisposable
{
    public static string Repository { get; } = FindRepository();
    public string Root { get; } = Path.Combine(Repository, "artifacts", "fixture-" + Guid.NewGuid().ToString("N")[..8]);
    public string Project => Path.Combine(Root, "Fixture.csproj");

    public FixtureCopy()
    {
        Directory.CreateDirectory(Root);
        foreach (var file in Directory.GetFiles(Path.Combine(Repository, "functional-map/tests/Fixture"))) File.Copy(file, Path.Combine(Root, Path.GetFileName(file)));
        Dotnet("restore");
    }

    public void Dotnet(string command, string? project = null)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", $"{command} \"{project ?? Project}\" -v quiet -nologo") { RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output);
    }

    public Task<ExactBuild> LoadAsync(string? texts = null) => ExactBuild.LoadAsync(Project, Root, texts: texts);
    public void Dispose() => Directory.Delete(Root, true);

    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "global.json"))) directory = directory.Parent;
        return directory.FullName;
    }
}

public class AnalyzerTests
{
    private static MapDocument Generate(ExactBuild build) => MapGenerator.Generate(build, "app", "v1", "r1");

    [Fact]
    public async Task Untagged_controls_are_found_tagged_once_and_the_result_builds()
    {
        using var fixture = new FixtureCopy();
        // CRLF en un archivo: la edición debe conservarlo.
        var template = Path.Combine(fixture.Root, "Orders.nwui");
        File.WriteAllText(template, File.ReadAllText(template).Replace("\n", "\r\n"));
        var original = File.ReadAllLines(template);

        var build = await fixture.LoadAsync();
        var map = Generate(build);
        Assert.Empty(map.Problems);
        Assert.Equal(MapSerializer.Write(map), MapSerializer.Write(Generate(build))); // determinista
        Assert.Equal((1, 7, 1, 1, 1), (Count(map, TagStatus.AlreadyTagged), Count(map, TagStatus.Taggable), Count(map, TagStatus.Dynamic), Count(map, TagStatus.Unsupported), Count(map, TagStatus.NeedsReview)));
        Assert.All(map.Inventory, c => Assert.NotEqual(0, c.Line));

        var edits = Tagger.Plan(build, map);
        Assert.Equal(7, edits.Count);
        Assert.Equal(7, edits.Select(e => e.TargetId).Distinct().Count()); // mismo handler y mismo texto, identidades distintas
        Assert.Contains(edits, e => e.TargetId == "orders.list.create");
        Assert.Contains(edits, e => e.TargetId == "orders.editor.save-order");
        Tagger.Apply(fixture.Root, edits);

        var edited = File.ReadAllLines(template);
        Assert.Equal(original.Length, edited.Length);
        Assert.Contains("\r\n", File.ReadAllText(template));
        // Quitar lo insertado devuelve exactamente el original: nada más ha cambiado.
        Assert.Equal(original, edited.Select(l => edits.Aggregate(l, (line, e) => line.Replace(e.Insertion, ""))));

        Assert.Contains("new DesktopHeader { MenuAssistance = new()", File.ReadAllText(Path.Combine(fixture.Root, "Orders.cs")));

        fixture.Dotnet("build");
        var tagged = await fixture.LoadAsync();
        var after = Generate(tagged);
        Assert.Empty(after.Problems);
        Assert.Empty(Tagger.Plan(tagged, after)); // segunda pasada: sin cambios
        Assert.Equal((8, 0), (Count(after, TagStatus.AlreadyTagged), Count(after, TagStatus.Taggable)));
        Assert.NotEqual(map.Build.Fingerprint, after.Build.Fingerprint);
        // Se conserva cada handler.
        Assert.Equal(map.Inventory.Select(c => c.Handler), after.Inventory.Select(c => c.Handler));

        var matches = RoslynCorroborator.Check(after, tagged);
        Assert.All(matches, r => Assert.True(r.Confirmed, r.Detail));
        Assert.Contains(matches, r => r.Detail.Contains("Orders.nwui", StringComparison.Ordinal));
        Assert.Contains(matches, r => r.Detail.Contains("Orders.cs:", StringComparison.Ordinal));
        Assert.DoesNotContain(matches, r => r.Handler.Contains(".lambda-", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => RoslynCorroborator.Check(map, tagged));
        Assert.Throws<InvalidOperationException>(() => RoslynCorroborator.Check(after with { Build = after.Build with { TargetFramework = "other" } }, tagged));
        File.AppendAllText(template, "\n");
        Assert.Contains(RoslynCorroborator.Check(after, tagged), r => !r.Confirmed && r.Detail.Contains("Orders.nwui", StringComparison.Ordinal));

        // Un análisis anterior ya no sirve para editar.
        Assert.Throws<InvalidOperationException>(() => Tagger.Apply(fixture.Root, edits));
    }

    [Fact]
    public async Task Corroboration_requires_the_exact_overload_and_every_source_location()
    {
        using var fixture = new FixtureCopy();
        var code = Path.Combine(fixture.Root, "Orders.cs");
        File.WriteAllText(code, File.ReadAllText(code)
            .Replace("OnClick = SaveOrder", "OnClick = this.SaveOrder")
            .Replace("private void SaveOrder()", "private void SaveOrder(int i) { } private void SaveOrder()"));
        var build = await fixture.LoadAsync();
        var map = Generate(build);
        var edge = Assert.Single(map.Edges, e => e.Kind == EdgeKind.BindsEvent);
        var site = Assert.Single(map.Evidence, e => e.Id == Assert.Single(edge.Evidence));
        bool Confirmed(GraphEdge binding, params Evidence[] locations) =>
            Assert.Single(RoslynCorroborator.Check(map with { Edges = [binding], Evidence = locations }, build)).Confirmed;

        Assert.True(Confirmed(edge, site));
        Assert.False(Confirmed(edge with { To = edge.To.Replace("()", "(int)") }, site));
        Assert.False(Confirmed(edge, site with { File = "other/" + site.File }));
        Assert.False(Confirmed(edge, site with { Column = site.Column + 1 }));
        Assert.False(Confirmed(edge, site with { FileSha256 = "stale" }));
        Assert.False(Confirmed(edge with { Evidence = [] }, site));
        Assert.False(Confirmed(edge with { Evidence = [site.Id, "missing"] }, site));
        var second = site with { Id = "second", Line = site.Line + 1 };
        Assert.False(Confirmed(edge with { Evidence = [site.Id, second.Id] }, site, second));
    }

    [Fact]
    public async Task Corroboration_distinguishes_a_local_method_group_from_a_call()
    {
        using var fixture = new FixtureCopy();
        var code = Path.Combine(fixture.Root, "Orders.cs");
        File.WriteAllText(code, File.ReadAllText(code)
            .Replace("DnetAssistance.ProvideScope(\"orders.editor\");", """
                DnetAssistance.ProvideScope("orders.editor");
                        void Commit() => SaveOrder();
                        Commit();
                """, StringComparison.Ordinal)
            .Replace("OnClick = SaveOrder", "OnClick = (Commit)", StringComparison.Ordinal));
        var build = await fixture.LoadAsync();
        var map = Generate(build);
        var match = Assert.Single(RoslynCorroborator.Check(map, build));
        Assert.True(match.Confirmed, match.Detail);
        Assert.Equal("Fixture.OrderEditor.Build.Commit()", match.Handler);
        var line = Array.FindIndex(File.ReadAllLines(code), l => l.Trim() == "Commit();");
        var site = Assert.Single(map.Edges, e => e.Kind == EdgeKind.BindsEvent).Evidence.Single();
        var altered = map with { Evidence = map.Evidence.Select(e => e.Id == site ? e with { Line = line + 1, Column = 9 } : e).ToList() };
        Assert.False(Assert.Single(RoslynCorroborator.Check(altered, build)).Confirmed);
    }

    [Fact]
    public async Task Ambiguity_is_reported_and_never_resolved_by_name()
    {
        using var fixture = new FixtureCopy();
        var code = Path.Combine(fixture.Root, "Orders.cs");
        File.WriteAllText(code, File.ReadAllText(code).Replace("new DnetButton { OnClick = SaveOrder,", "new DnetButton { Assistance = Existing, OnClick = SaveOrder,"));
        var map = Generate(await fixture.LoadAsync());
        Assert.Contains(map.Problems, p => p.StartsWith("Duplicate target orders.editor/orders.editor.save", StringComparison.Ordinal));
        Assert.DoesNotContain(map.Nodes, n => n.Kind == NodeKind.Endpoint); // IOrderService tiene dos implementaciones
        Assert.Contains(map.Edges, e => e.Kind == EdgeKind.BindsEvent && e.To == "handler:Fixture.OrderEditor.SaveOrder()");
    }

    [Fact]
    public async Task Chained_screens_rules_and_repeated_controls_are_described_without_guessing()
    {
        using var fixture = new FixtureCopy();
        File.WriteAllText(Path.Combine(fixture.Root, "Chain.cs"), """
            using Dnet.NetWasm.Components.Button;
            using Dnet.NetWasm.Infrastructure.Assistance;
            using InteractiveAssistance.Core;
            using NetWasm.UI;
            using static NetWasm.UI.Html;

            namespace InteractiveAssistance.Core
            {
                [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = true)]
                public sealed class AssistanceFactAttribute(string id, string statement, params string[] terms) : System.Attribute { public object[] All => [id, statement, terms]; }
            }

            namespace Fixture
            {
                public sealed class Start : Component
                {
                    protected override Node Build()
                    {
                        DnetAssistance.ProvideScope("bulk.list");
                        return Div(new DnetButton { OnClick = OpenBulk, Assistance = new() { Id = "bulk.load.open", Label = () => "Cargar" } }, Row(1));
                    }
                    private void OpenBulk() => _ = new Pick();
                    // Se repite y su pantalla no tiene una lista identificada: no se puede señalar sin elegir una.
                    private DnetButton Row(int row) => new() { OnClick = OpenRow, Assistance = new() { Id = "bulk.row.open", Instance = $"r{row}", Label = () => "Abrir" } };
                    private void OpenRow() => _ = new Detail();
                }
                [AssistanceFact("bulk.format", "Solo texto.", "formato texto")]
                public sealed class Pick : Component
                {
                    protected override Node Build()
                    {
                        DnetAssistance.ProvideScope("bulk.load.pick");
                        return Div(new DnetButton { OnClick = Next, Assistance = new() { Id = "bulk.load.next", Label = () => "Seguir" } });
                    }
                    private void Next()
                    {
                        if (System.DateTime.UtcNow.Ticks == 0) return;
                        _ = new Confirm();
                    }
                }
                public sealed class Confirm : Component
                {
                    protected override Node Build()
                    {
                        DnetAssistance.ProvideScope("bulk.load.confirm");
                        return Div(new DnetButton { OnClick = Send, Assistance = new() { Id = "bulk.load.send", Label = () => "Enviar" } });
                    }
                    private void Send() => _ = new System.Net.Http.HttpClient().PostAsync("/api/bulk", null);
                }
                public sealed class Detail : Component { protected override Node Build() { DnetAssistance.ProvideScope("bulk.row.detail"); return Div(); } }
                [AssistanceFact("lost", "Sin pantalla.")]
                public sealed class NoScope : Component { protected override Node Build() => Div(); }
            }
            """);
        fixture.Dotnet("build");
        var map = Generate(await fixture.LoadAsync());
        Assert.Equal(["Fact lost needs a view with exactly one scope"], map.Problems);
        var feature = Assert.Single(map.Features).Feature; // una sola: el segundo diálogo continúa el primero
        Assert.Equal("bulk.load", feature.Id);
        Assert.Equal(["Pulsa «Cargar».", "Pulsa «Seguir». Solo texto."], feature.Steps.Select(s => s.Explanation));
        Assert.Equal("bulk.load.confirm", feature.Steps[1].Completion.ScopeActive);
        // Enviar no es un paso: la pantalla solo confirma, y decide el usuario.
        Assert.Equal("Todavía no se ha guardado nada. Revísalo y, si estás conforme, pulsa tú «Enviar»: yo termino aquí.", feature.Closing);
        Assert.Equal("Solo texto.", Assert.Single(feature.Facts).Statement);
        // Lo que va detrás de una salida anticipada puede no ocurrir.
        Assert.Equal(Certainty.Conditional, map.Edges.Single(e => e.Kind == EdgeKind.OpensScope && e.To == "scope:bulk.load.confirm").Certainty);
        Assert.Equal(Certainty.Static, map.Edges.Single(e => e.Kind == EdgeKind.OpensScope && e.To == "scope:bulk.load.pick").Certainty);
    }

    [Fact]
    public async Task A_real_app_with_shared_components_translations_and_separate_routes_gets_its_guide()
    {
        using var fixture = new FixtureCopy();
        var texts = Path.Combine(fixture.Root, "Texts.xml");
        File.WriteAllText(texts, """<root><data name="people"><value>Personas</value></data><data name="new"><value>Nuevo</value></data><data name="name"><value>Nombre</value></data><data name="country"><value>País</value></data><data name="level"><value>Nivel</value></data><data name="save"><value>Aceptar</value></data><data name="logo" type="x"><value>a.png</value></data></root>""");
        File.WriteAllText(Path.Combine(fixture.Root, "People.cs"), """
            using System.Net.Http;
            using Dnet.NetWasm.Components.AdminLayout;
            using Dnet.NetWasm.Components.AdminLayout.Menu;
            using Dnet.NetWasm.Components.Autocomplete;
            using Dnet.NetWasm.Components.Button;
            using Dnet.NetWasm.Components.Form;
            using Dnet.NetWasm.Infrastructure.Assistance;
            using NetWasm.UI;
            using NetWasm.UI.Reactive;
            using static NetWasm.UI.Html;

            namespace People;

            public sealed class Texts { public string this[string key] => key; }
            public static class AppRoutes { public static NetWasm.UI.Routing.Routes Pages() => Routes(() => Text(""), Route("/People", () => new ListPage(null!).Render())); }

            public sealed class MainShell(Texts text) : Component
            {
                protected override Node Build() { DnetAssistance.ProvideScope("main.shell"); return Div(new DesktopNavigationMenu { Menus = Menu() }); }
                private static NavigationMenu Entry(string link, string label, string? assistance = null) => new() { Text = label, Link = link, Children = [], Assistance = assistance is null ? null : new() { Id = assistance } };
                private List<NavigationMenu> Menu() => [Entry("Other", text["name"]), Entry("People", text["people"], assistance: "navigation.people")];
            }

            /// <summary>Botón que comparten varias pantallas: cada una le da su identidad.</summary>
            public sealed class Actions : Component
            {
                public DnetAssistanceTarget? AddAssistance { get; set; }
                public Action? OnAdd { get; set; }
                protected override Node Build() => Div(new DnetButton { OnClick = () => OnAdd?.Invoke(), Assistance = AddAssistance });
            }

            public sealed class ListPage(Texts text) : Component
            {
                protected override Node Build() { DnetAssistance.ProvideScope("people.list"); return Div(new Actions { AddAssistance = new() { Id = "people.create.open", Label = () => text["new"] }, OnAdd = Add }); }
                private void Add() => _ = new CreatePanel(null!, null!);
            }

            public interface IPeople { void Create(); }
            public sealed class PeopleApi(HttpClient http) : IPeople { public void Create() => _ = http.PostAsync("api/People/Create", null); }

            public sealed class CreatePanel(Texts text, IPeople people) : Component
            {
                private readonly Signal<bool> more = new(false);
                private readonly Signal<string> name = new("");
                protected override Node Build()
                {
                    DnetAssistance.ProvideScope("people.create");
                    return Div(
                        new DnetFormField { Label = new(() => text["name"]), IsRequired = true, ChildContent = new Slot(() => new DnetInputText { Value = name, Assistance = new() { Id = "people.create.name" } }.Render()) },
                        new AddressRow(text),
                        When(() => more.Value, () => new DnetFormField { Label = new(() => text["level"]), IsRequired = true, ChildContent = new Slot(() => new DnetInputText { Value = name, Assistance = new() { Id = "people.create.level" } }.Render()) }.Render()),
                        new DnetButton { OnClick = Save, Assistance = new() { Id = "people.create.save", Label = () => text["save"] } });
                }
                private void Save() => people.Create();
            }

            /// <summary>Sin ámbito propio: hereda el de la pantalla que la dibuja.</summary>
            public sealed class AddressRow(Texts text) : Component
            {
                private readonly Signal<string> country = new("");
                protected override Node Build() => Div(new DnetFormField { Label = new(() => text["country"]), IsRequired = true, ChildContent = new Slot(() => Countries()) });
                private Node Countries() => new DnetAutocomplete<string, string> { Value = country, EnableServerSide = true, Assistance = new() { Id = "address.country" } }.Render();
            }
            """);
        fixture.Dotnet("build");
        var build = await fixture.LoadAsync(texts);
        var map = Generate(build);
        Assert.Empty(map.Problems);
        var feature = Assert.Single(map.Features).Feature;
        Assert.Equal(["Abre «Personas».", "Pulsa «Nuevo».", "Completa «Nombre» y sal del campo. Es obligatorio.", "Escribe en «País» y elige una opción de la lista. Es obligatorio.", "Revisa los datos, también «Nivel», y pulsa «Aceptar» cuando quieras."], feature.Steps.Select(s => s.Explanation));
        Assert.Equal("people.list", feature.Steps[0].Completion.ScopeActive); // no comunica una ruta lógica
        Assert.Equal("people.create", feature.Steps[3].Target!.Scope);
        // Con una sola implementación se sigue la interfaz, pero otro registro podría cambiarla.
        Assert.Contains(map.Nodes, n => n.Kind == NodeKind.Endpoint && n.Id.Contains("/api/People/Create", StringComparison.Ordinal));
        Assert.Contains(map.Edges, e => e.Kind == EdgeKind.Calls && e.To.Contains("PeopleApi.Create", StringComparison.Ordinal) && e.Certainty == Certainty.Conditional);
        // Otro texto es otra versión de lo que ve el usuario.
        File.WriteAllText(texts, File.ReadAllText(texts).Replace("Personas", "Gente"));
        Assert.NotEqual(build.Fingerprint, (await fixture.LoadAsync(texts)).Fingerprint);
    }

    [Fact]
    public async Task A_project_that_does_not_compile_yields_no_map()
    {
        using var fixture = new FixtureCopy();
        File.AppendAllText(Path.Combine(fixture.Root, "Orders.cs"), "\npublic class Broken : Missing;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.LoadAsync());
    }

    [Fact]
    public async Task A_template_edited_after_the_build_is_not_mapped()
    {
        using var fixture = new FixtureCopy();
        var build = await fixture.LoadAsync();
        File.AppendAllText(Path.Combine(fixture.Root, "Orders.nwui"), "\n");
        var map = Generate(build);
        Assert.All(map.Inventory.Where(c => c.View == "Orders" && c.Component == "DnetButton"), c => Assert.NotEqual(TagStatus.Taggable, c.Status));
    }

    private static int Count(MapDocument map, TagStatus status) => map.Inventory.Count(c => c.Status == status);
}

public class MapValidatorTests
{
    public static MapDocument Sample(string app = "app", string version = "v1", string fingerprint = "f1", string title = "Crear cliente") => new()
    {
        Build = new(app, version, "r1", "net10.0-netwasm", fingerprint),
        Evidence = [new("ev:1", "test", "A.cs", 1, 1, "00", "SourceCSharp")],
        Nodes = [new(NodeIds.Scope("dialog"), NodeKind.Scope, "dialog", new Dictionary<string, string>(), ["ev:1"]), new(NodeIds.Target("list", "open"), NodeKind.UiTarget, "open", new Dictionary<string, string> { ["label"] = "Nuevo \"cliente\"" }, ["ev:1"])],
        Edges = [new(NodeIds.Target("list", "open"), NodeIds.Scope("dialog"), EdgeKind.OpensScope, Certainty.Static, ["ev:1"])],
        Inventory = [], Problems = [],
        Features = [new(new ProductFeature
        {
            Id = "customers.create", Title = title, Aliases = ["añadir cliente"],
            Steps = [new() { Id = "open", Target = new("list", "open"), Explanation = "Pulsa.", Completion = new() { ScopeActive = "dialog" }, Status = EvidenceStatus.Declared }],
        }, new Dictionary<string, IReadOnlyList<string>> { ["open"] = ["ev:1"] })],
    };

    private static MapDocument WithStep(Func<ProcedureStep, ProcedureStep> change)
    {
        var map = Sample();
        var feature = map.Features[0];
        return map with { Features = [feature with { Feature = feature.Feature with { Steps = [change(feature.Feature.Steps[0])] } }] };
    }

    [Fact]
    public void A_supported_map_round_trips() => Assert.Equal(MapSerializer.Write(Sample()), MapSerializer.Write(MapSerializer.Read(MapSerializer.Write(Sample()))));

    [Fact]
    public void Invented_facts_are_refused()
    {
        MapDocument[] invalid =
        [
            WithStep(s => s with { Target = new("list", "invented") }),
            WithStep(s => s with { Completion = new() { ScopeActive = "invented" } }),
            WithStep(s => s with { Completion = new() { RouteActive = "invented" } }),
            WithStep(s => s with { Status = EvidenceStatus.Verified }), // nadie lo verificó
            Sample() with { Evidence = [] },
            Sample() with { Edges = [new("target:x/y", NodeIds.Scope("dialog"), EdgeKind.OpensScope, Certainty.Static, ["ev:1"])] },
        ];
        Assert.All(invalid, m => Assert.NotEmpty(MapValidator.Validate(m)));
    }
}
