using FunctionalMap;
using FunctionalMap.Analyzer;

namespace FunctionalMapTests;

/// <summary>Todo lo que se puede hacer en una aplicación: que no falte nada y que lo que no se entiende se diga.</summary>
public class SurfaceTests
{
    private const string Screen = """
        @using Dnet.NetWasm.Components.Button
        <section>
            <button @onclick="@Reload">@text["reload"]</button>
            <button class="link strong" @onclick="@Archive">Archivar</button>
            <div @ondrop="Drop" @ondragover="Over">Suelta aquí</div>
            @if (CanEdit.Value) {
                <DnetButton OnClick="@OpenEditor">Editar</DnetButton>
            } else if (Count.Value > 3) {
                <DnetButton OnClick="@Reload">Demasiados</DnetButton>
            } else {
                <DnetButton OnClick="@(() => Remove(0))">Vaciar</DnetButton>
            }
            @foreach (var row in Rows) {
                <button @onclick="() => Remove(row)">Quitar</button>
            }
            <PanelFrame OnCancel="@Close" OnAccept="@Save" AcceptText="@text["create"]" AcceptDisabled="@(Count.Value == 0)" />
            <div class="card-heading"><a
                href="#" @onclick="@Reload">Ver todo</a></div>
            <Named Caption="name" />
            <Named Caption="surname" />
            @render(box.Render())
            @render(Table()) @render(Bare()) @render(Picks()) @render(Chosen())
        </section>
        """;

    private const string Code = """
        using Dnet.NetWasm.Components.Button;
        using Dnet.NetWasm.Components.Grid;
        using Dnet.NetWasm.Components.Grid.Infrastructure.Entities;
        using Dnet.NetWasm.Components.PickList;
        using Dnet.NetWasm.Components.Select;
        using NetWasm.UI;
        using NetWasm.UI.Reactive;
        using NetWasm.UI.Routing;
        using static NetWasm.UI.Html;

        namespace Fixture;

        public sealed class Words { public string this[string key] => key; }

        /// <summary>Lista de pedidos.</summary>
        public sealed partial class Board
        {
            private const string Base = "api/boards";
            private static readonly int[] Rows = [1, 2];
            private readonly Words text = new();
            private readonly HttpClient http = new();
            private Signal<bool> CanEdit { get; } = new(false);
            private Signal<int> Count { get; } = new(0);
            private DnetButton box = null!;

            partial void OnInit()
            {
                CanEdit.Value = Count.Peek() > 1;
                var built = new DnetButton { OnClick = Export, ChildContent = new Slot(() => Text(text["export"])) };
                box = built;
            }

            private static GridOptions<string> Plain() => new() { CheckboxSelectionColumn = false, SuppressFilterRow = true };
            private Node Bare() => new BlgGrid<string> { OnRowClicked = _ => Reload(), OnSelectionChanged = _ => { }, GridOptions = Plain() }.Render();
            private Node Picks() => new PickList<string, string> { SelectedKeysChanged = _ => Reload() }.Render();
            private Node Chosen() => new DnetSelect<string, string> { DisplayValueConverter = t => t, ValueConverter = t => t, OnItemSelected = _ => Reload(), PlaceHolder = new(() => text["choose"]) }.Render();
            private Node Table() => new BlgGrid<string> { OnSelectionChanged = _ => http.GetAsync($"{Base}/1"), GridColumns = new(new List<GridColumn<string>> { new GridColumn<string> { EnableSimpleFilter = true } }) }.Render();
            private void Reload() => _ = http.GetAsync($"{Base}/{Count.Value}");
            private void Drop() => _ = Send(HttpMethod.Put, $"{Base}/order");
            private void Over() { }
            private void Archive()
            {
                var step = Count.Value > 0 ? "archive" : "restore";
                _ = http.PostAsync($"{Base}/{step}?all=1", null);
            }
            private void Export() => _ = http.GetAsync("api/ninguna");
            private void Remove(int row) => _ = http.DeleteAsync($"{Base}/{row}");
            private void OpenEditor() => _ = new Editor();
            private void Close() { }
            private void Save() => _ = Send(HttpMethod.Post, Base);
            private Task Send(HttpMethod method, string url) => http.SendAsync(new HttpRequestMessage(method, url));
        }

        public sealed partial class PanelFrame
        {
            public Action? OnCancel { get; set; }
            public Action? OnAccept { get; set; }
            public int Lines { get; init; }
            public Prop<string?> AcceptText { get; set; } = (string?)null;
            public Prop<bool> AcceptDisabled { get; set; } = false;
        }

        public sealed class Editor : Component
        {
            protected override Node Build() => Div(new DnetButton { OnClick = () => { }, ChildContent = new Slot(() => Text("Guardar")) });

            // Nadie lo dibuja: hay que denunciarlo, no callarlo.
            private static DnetButton Forgotten() => new() { OnClick = () => { } };
        }

        public static class Menu
        {
            private static readonly Words text = new();
            private static object Entry(int id, string link, string label, string icon) => (id, link, label, icon);
            public static object[] All() => [Entry(1, "Pedidos", text["orders"], "bi bi-box"), Entry(2, "Otra", "Otra cosa", "bi bi-x"), Entry(3, "/pedidos", "Pedidos", "bi bi-y")];
        }

        public static class Pages { public static Routes All() => Routes(() => Text("No existe"), Route("/pedidos", () => new Board().Render())); }
        """;

    private const string Frame = """
        @using Dnet.NetWasm.Components.Button
        <footer>
            @if (OnCancel is not null) {
                <span>
                    @if (Lines > 0) {
                        <DnetButton OnClick="@OnCancel">Nunca</DnetButton>
                    } else {
                        <DnetButton OnClick="@OnCancel">Cancelar</DnetButton>
                    }
                </span>
            }
            @if (OnAccept is not null) {
                <DnetButton OnClick="@OnAccept" disabled="@AcceptDisabled.Value">@(AcceptText.Value ?? "Aceptar")</DnetButton>
            }
        </footer>
        """;

    // En su archivo, junto a su plantilla.
    private const string NamedCode = """
        using NetWasm.UI.Reactive;

        namespace Fixture;

        /// <summary>Un campo cuyo rótulo pone cada pantalla.</summary>
        public sealed partial class Named
        {
            private readonly Words text = new();
            public string Caption { get; set; } = "";
            private Signal<bool> Wrong { get; } = new(false);
            private void Pick() => Wrong.Value = true;
        }
        """;

    private const string Named = """
        @using Dnet.NetWasm.Components.Button
        @using Dnet.NetWasm.Components.Form
        <DnetFormField>
            <DnetButton OnClick="@Pick">@text[Caption]</DnetButton>
            @if (Wrong.Value) { <span>Revisa el valor.</span> }
        </DnetFormField>
        """;

    private const string Server = """
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddAuthorization();
        var app = builder.Build();
        Boards.Map(app.MapGroup("/api/boards").RequireAuthorization("LeerPedidos"));
        app.Run();

        static class Boards
        {
            public static void Map(RouteGroupBuilder group)
            {
                group.MapGet("/{id:int}", (int id) => Results.Ok(id));
                group.MapPost("/", () => Results.Problem("El pedido ya existe.")).RequireAuthorization("EditarPedidos");
                group.MapPut("/order", () => Execute("UPDATE \"Orders\" SET \"Position\" = 1"));
                group.MapDelete("/{id:int}", (int id) => { if (id == 1) throw Last(); return Results.Ok(); });
                group.MapPost("/archive", () => Results.Ok()).RequireAuthorization(Readers);
                group.MapPost("/signed", () => Results.Ok()).RequireAuthorization(Signed);
                group.MapPost("/restore", () => Results.Ok());
                group.MapPost("/clone", () => Results.Ok());
                group.MapGet("/sin-pantalla", () => Results.Ok());
            }
            private const string Right = "permiso";
            private static readonly Microsoft.AspNetCore.Authorization.AuthorizationPolicy Readers = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireClaim(Right, "Archivar", nameof(Last)).Build();
            private static readonly Microsoft.AspNetCore.Authorization.AuthorizationPolicy Signed = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
            private static InvalidOperationException Last() => new("Es el último pedido.");
            private static IResult Execute(string sql) => Results.Ok(sql);
        }
        """;

    [Fact]
    public async Task Everything_that_can_be_done_is_found_with_its_condition_and_its_effect()
    {
        using var fixture = new FixtureCopy();
        void Write(string file, string content) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(fixture.Root, file))!); File.WriteAllText(Path.Combine(fixture.Root, file), content); }
        foreach (var other in Directory.GetFiles(fixture.Root, "Orders.*")) File.Delete(other);
        Write("Board.nwui", Screen); Write("Board.cs", Code); Write("PanelFrame.nwui", Frame); Write("Named.nwui", Named); Write("Named.cs", NamedCode);
        Write("Texts.resx", """<root><data name="reload"><value>Volver a cargar</value></data><data name="create"><value>Crear</value></data><data name="orders"><value>Mis pedidos</value></data><data name="export"><value>Exportar</value></data><data name="name"><value>Nombre</value></data><data name="surname"><value>Apellidos</value></data></root>""");
        Write("Server/Program.cs", Server);
        Write("Server/Server.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>""");
        File.WriteAllText(fixture.Project, File.ReadAllText(fixture.Project).Replace("<OutputType>", "<DefaultItemExcludes>$(DefaultItemExcludes);Server/**</DefaultItemExcludes><OutputType>"));
        fixture.Dotnet("restore");
        fixture.Dotnet("restore", Path.Combine(fixture.Root, "Server/Server.csproj"));

        var surface = await SurfaceGenerator.GenerateAsync(fixture.Project, fixture.Root, "app", "r1", Path.Combine(fixture.Root, "Server/Server.csproj"), Path.Combine(fixture.Root, "Texts.resx"));
        Assert.Equal(SurfaceSerializer.Write(surface), SurfaceSerializer.Write(SurfaceSerializer.Read(SurfaceSerializer.Write(surface))));
        var board = surface.Actions.Where(a => a.View == "Board").ToList();
        SurfaceAction Labelled(string label) => Assert.Single(board, a => a.Label == label);

        // Cómo se llama en el menú la dirección de cada pantalla.
        Assert.Equal(["Mis pedidos", "Pedidos"], Assert.Single(surface.Links, l => l.Key == "/pedidos").Value);
        // Eventos nativos, textos de los recursos y direcciones compuestas con constantes.
        Assert.Equal(["GET /api/boards/{}"], Labelled("Volver a cargar").Effects.Calls);
        // Soltar cuenta como acción; pasar por encima, no. El verbo llega como argumento.
        Assert.Equal(["PUT /api/boards/order"], Assert.Single(board, a => a.Kind == "drop").Effects.Calls);
        Assert.DoesNotContain(board, a => a.Event == "dragover");

        // Cada rama con lo que la hace aparecer, y de dónde sale ese dato.
        var edit = Labelled("Editar");
        Assert.Equal(["Editor"], edit.Effects.Opens);
        Assert.Equal(("CanEdit.Value", true), (Assert.Single(edit.Conditions).Expression, edit.Conditions[0].Holds));
        Assert.Contains(edit.Conditions[0].Sources, s => s.Contains("Count.Peek() > 1", StringComparison.Ordinal));
        Assert.Equal([("CanEdit.Value", false), ("Count.Value > 3", true)], Labelled("Demasiados").Conditions.Select(c => (c.Expression, c.Holds)));
        Assert.Equal([("CanEdit.Value", false), ("Count.Value > 3", false)], Labelled("Vaciar").Conditions.Select(c => (c.Expression, c.Holds)));
        Assert.Equal(["Rows"], Labelled("Quitar").RepeatedOver);

        // Un marco con dos eventos son dos botones, con el texto y el bloqueo que les da quien lo usa.
        Assert.Empty(Labelled("Cancelar").Effects.Calls);
        // Nadie le da "Lines": la rama que lo necesita no existe y la otra no depende de nada.
        Assert.DoesNotContain(board, a => a.Label == "Nunca");
        Assert.DoesNotContain(Labelled("Cancelar").Conditions, c => c.Expression.Contains("Lines", StringComparison.Ordinal));
        var create = Labelled("Crear");
        Assert.Equal(("POST /api/boards", "Count.Value == 0", "DnetButton"), (Assert.Single(create.Effects.Calls), create.DisabledWhen, create.Element));
        Assert.Equal(("PanelFrame", null), (create.DrawnBy, edit.DrawnBy));
        Assert.DoesNotContain(surface.Actions, a => a.View == "PanelFrame");
        // Una dirección que el código elige entre dos son dos operaciones, no cualquiera que se parezca.
        Assert.Equal(["POST /api/boards/archive", "POST /api/boards/restore"], Labelled("Archivar").Effects.Calls);
        Assert.Equal("button.link.strong", Labelled("Archivar").Selector);
        // Una política construida en el código dice lo que exige, no cómo se llama la variable.
        Assert.Equal(["Archivar o Last", "LeerPedidos"], surface.Endpoints.Single(e => e.Id == "POST /api/boards/archive").Policies);
        Assert.Equal(["LeerPedidos", "sesión iniciada"], surface.Endpoints.Single(e => e.Id == "POST /api/boards/signed").Policies);
        // Un enlace sin clases, con el evento en otra línea que su etiqueta, se reconoce por lo que lo contiene.
        Assert.Equal(".card-heading > a", Labelled("Ver todo").Selector?.Replace("div", "", StringComparison.Ordinal));
        // Un campo propio es uno distinto por cada rótulo que le dan.
        Assert.Equal(["Apellidos", "Nombre"], surface.Actions.Where(a => a.View == "Named").Select(a => a.Label).Order(StringComparer.Ordinal));
        // Su aviso solo se dibuja a veces, así que en la página no sirve para reconocerlo.
        Assert.False(surface.Views.Single(v => v.Name == "Named").Marked);
        Assert.True(surface.Views.Single(v => v.Name == "Board").Marked);
        // En una tabla también se marcan filas y se filtra por columna.
        Assert.Equal(("toggle", "GET /api/boards/1"), (Assert.Single(board, a => a.Id.EndsWith("/SelectRows", StringComparison.Ordinal)) is var rows ? rows.Kind : "", Assert.Single(rows.Effects.Calls)));
        Assert.Equal("text", Assert.Single(board, a => a.Id.EndsWith("/FilterRows", StringComparison.Ordinal)).Kind);
        // Salvo que sus opciones digan que no tiene casillas ni filtros: entonces solo se pulsa la fila.
        Assert.Single(board, a => a.Id.Contains("/SelectRows", StringComparison.Ordinal)); Assert.Single(board, a => a.Id.Contains("/FilterRows", StringComparison.Ordinal));
        // Una lista de marcar es un interruptor por elemento.
        // Lo que pone una lista vacía desaparece al elegir: no sirve para encontrarla.
        Assert.Null(Assert.Single(board, a => a.Element == "DnetSelect").Label);
        Assert.Equal(("toggle", ".dnet-pick-list-item input"), Assert.Single(board, a => a.Element == "PickList") is var picks ? (picks.Kind, picks.Selector) : default);
        // Control creado al iniciar y guardado en un campo.
        Assert.Contains(board, a => a.Effects.Calls.Contains("GET /api/ninguna"));

        // Cómo se llega, y qué exige, rechaza y cambia el servidor.
        Assert.Equal(["ruta /pedidos", edit.Id], surface.Views.Single(v => v.Name == "Editor").Reach);
        var post = surface.Endpoints.Single(e => e.Id == "POST /api/boards");
        Assert.Equal(["EditarPedidos", "LeerPedidos"], post.Policies.Order());
        Assert.Contains(post.Refusals, r => r.Contains("El pedido ya existe.", StringComparison.Ordinal));
        // También la negativa que se prepara en un método aparte.
        Assert.Contains(surface.Endpoints.Single(e => e.Id.StartsWith("DELETE ", StringComparison.Ordinal)).Refusals, r => r.Contains("Es el último pedido.", StringComparison.Ordinal));
        Assert.Equal([create.Id], post.UsedBy);
        Assert.Equal(["Orders"], surface.Endpoints.Single(e => e.Id == "PUT /api/boards/order").Writes);
        Assert.Empty(surface.Endpoints.Single(e => e.Id == "GET /api/boards/sin-pantalla").UsedBy);

        // Lo que no se ha podido seguir se dice.
        Assert.Contains(surface.Gaps, g => g.Kind == "OperacionSinServidor" && g.Detail == "GET /api/ninguna");
        Assert.Contains(surface.Gaps, g => g.Kind == "SinRecoger" && g.Detail.Contains("Forgotten", StringComparison.Ordinal));
    }
}
