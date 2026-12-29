using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using Dnet.NetWasm;
using Dnet.NetWasm.Assistance;
using Dnet.NetWasm.Assistance.Components;
using Dnet.NetWasm.Components.Button;
using Dnet.NetWasm.Components.Form;
using Dnet.NetWasm.Components.PillTabs;
using Dnet.NetWasm.Components.Select;
using Dnet.NetWasm.Infrastructure.Assistance;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using NetWasm.UI;
using NetWasm.UI.Dom;
using NetWasm.UI.Reactive;
using NetWasm.UI.Testing;
using static NetWasm.UI.Html;

[assembly: CollectionBehavior(DisableTestParallelization = true)] // TestRenderer admite un solo árbol vivo

namespace DnetAdapter.Tests;

public class AdapterTests
{
    private readonly Signal<bool> enabled = new(true);
    private readonly Signal<bool> mounted = new(true);
    private DnetAssistanceService service = null!;
    private int clicks;

    private sealed class Screen(AdapterTests t) : Component
    {
        protected override Node Build()
        {
            DnetAssistance.ProvideScope("customers.list");
            t.service = Inject<DnetAssistanceService>();
            return Div(
                When(() => t.mounted.Value, () => new DnetButton
                {
                    OnClick = () => t.clicks++, Attributes = [Id("open")],
                    Assistance = new() { Id = "customers.create.open", Label = () => "Nuevo cliente", ActionId = "customers.create.open", Enabled = () => t.enabled.Value },
                }.Render()),
                new DnetInputText { Attributes = [Id("name")], Assistance = new() { Id = "customers.create.name" } },
                new DnetAssistanceOutlet());
        }
    }

    private TestRenderer Render(Action<DnetAssistanceOptions>? configure = null) => TestRenderer.Render(new Screen(this),
        new Services().AddDnet("es-ES").AddDnetAssistance(o => { o.AppId = "app"; o.AppVersion = "v1"; configure?.Invoke(o); }));

    [Fact]
    public async Task Registers_the_component_and_projects_only_safe_state()
    {
        using var r = Render();
        r.SetRect(r.Find("#open"), new Rect(10, 20, 100, 40));
        r.Input(r.Find("#name"), "Ana Secreta");
        r.Change(r.Find("#name"), "Ana Secreta");
        var snapshot = service.Registry.Snapshot("s", "v1", "es-ES");
        Assert.DoesNotContain("Secreta", SemaTrailJson.Serialize(snapshot));
        var button = snapshot.Elements.Single(e => e.Id == "customers.create.open");
        Assert.Equal(("customers.list", "Nuevo cliente", ElementRole.Button, true, true), (button.Scope, button.Label, button.Role, button.Visible, button.Enabled));
        Assert.Equal([ElementOperation.Highlight], button.Operations); // OnClick no lo hace activable
        Assert.Equal(ElementRole.TextBox, snapshot.Elements.Single(e => e.Id == "customers.create.name").Role);

        enabled.Value = false;
        await Task.Delay(20);
        Assert.False(service.Registry.Snapshot("s", "v1", "es-ES").Elements.Single(e => e.Id == "customers.create.open").Enabled);
    }

    private sealed class Fields(AdapterTests t) : Component
    {
        protected override Node Build()
        {
            DnetAssistance.ProvideScope("customers.create");
            t.service = Inject<DnetAssistanceService>();
            return Div(
                new DnetSelect<string, string> { Value = new Signal<string>("Secreto A"), Items = new List<string> { "Secreto A", "Secreto B" }, DisplayValueConverter = i => i, ValueConverter = i => i, Assistance = new() { Id = "kind" } },
                new DnetPillTabs<int> { Value = new Signal<int>(0), Items = new List<DnetPillTabItem<int>> { new(0, "Secreto C") }, Assistance = new() { Id = "tabs" } });
        }
    }

    [Fact]
    public void Lists_and_tabs_have_their_own_role_and_never_reveal_their_options()
    {
        using var r = TestRenderer.Render(new Fields(this), new Services().AddDnet("es-ES").AddDnetAssistance(o => { o.AppId = "app"; o.AppVersion = "v1"; }));
        var snapshot = service.Registry.Snapshot("s", "v1", "es-ES");
        Assert.Equal([("kind", ElementRole.ComboBox), ("tabs", ElementRole.Region)], snapshot.Elements.Select(e => (e.Id, e.Role)).Order());
        Assert.DoesNotContain("Secreto", SemaTrailJson.Serialize(snapshot));
    }

    [Fact]
    public async Task A_late_frame_does_not_leave_the_ring_out_of_place()
    {
        using var r = Render();
        r.SetRect(r.Find("#open"), new Rect(10, 20, 100, 40));
        service.Registry.Resolve(new("customers.list", "customers.create.open"), out var element);
        await service.Visuals.HighlightAsync(element!.Handle, TimeSpan.Zero, default);
        r.SetRect(r.Find(".ia-highlight"), new Rect(4, 14, 112, 52));
        await Task.Delay(100);
        Assert.Contains("translate(4px,14px)", r.Find(".ia-highlight").GetAttribute("style"));
        r.SetRect(r.Find(".ia-highlight"), new Rect(4, 394, 112, 52)); // el navegador aplica ahora su compensación
        for (var i = 0; i < 60 && !r.Find(".ia-highlight").GetAttribute("style")!.Contains("translate(4px,-366px)"); i++) await Task.Delay(10);
        Assert.Contains("translate(4px,-366px)", r.Find(".ia-highlight").GetAttribute("style"));
        service.Visuals.Clear();
    }

    [Fact]
    public async Task The_panel_steps_aside_while_the_list_of_the_control_is_open()
    {
        var isOpen = false;
        using var r = Render();
        r.Click(r.Find(".ia-toggle"));
        r.SetRect(r.Find("#name"), new Rect(10, 20, 100, 40));
        service.Registry.Resolve(new("customers.list", "customers.create.name"), out var element);
        var field = new DnetElementHandle((Element)((DnetElementHandle)element!.Handle).Key, () => isOpen);
        await service.Visuals.HighlightAsync(field, TimeSpan.Zero, default);
        Assert.Empty(r.FindAll(".ia-away"));
        isOpen = true;
        service.Visuals.UpdateList();
        Assert.Single(r.FindAll(".ia-panel.ia-away"));
        isOpen = false;
        service.Visuals.UpdateList();
        Assert.Empty(r.FindAll(".ia-away"));
        isOpen = true;
        service.Visuals.UpdateList();
        service.Visuals.Clear(); // el paso termina: el panel vuelve
        Assert.Empty(r.FindAll(".ia-away"));
    }

    [Fact]
    public void Unmounting_releases_the_reference()
    {
        using var r = Render();
        var target = new Target("customers.list", "customers.create.open");
        Assert.Null(service.Registry.Resolve(target, out _));
        mounted.Value = false;
        Assert.Equal(ErrorCode.TargetNotFound, service.Registry.Resolve(target, out _));
    }

    [Theory]
    [InlineData(0, 0, 600, 0)]
    [InlineData(1, 0, 600, 80)]
    [InlineData(0, -64, 600, 80)]
    [InlineData(64, 1, 600, 120)]
    [InlineData(-120, 160, 600, 120)]
    [InlineData(201, 0, 600, 180)]
    [InlineData(300, -400, 600, 180)]
    [InlineData(501, 0, 600, 250)]
    [InlineData(800, 200, 30, 30)]
    [InlineData(800, 200, 0, 0)]
    public void Guided_motion_respects_distance_and_requested_limit(int dx, int dy, int maximum, int expected) =>
        Assert.Equal(expected, DnetAssistanceVisuals.Duration(dx, dy, maximum));

    [Fact]
    public async Task A_running_transition_can_be_highlighted_and_cleared_immediately()
    {
        using var r = Render();
        r.SetRect(r.Find("#open"), new Rect(900, 600, 100, 40));
        service.Registry.Resolve(new("customers.list", "customers.create.open"), out var element);
        var handle = element!.Handle;
        Assert.True(await service.Visuals.StartCursorAsync(handle, TimeSpan.FromMilliseconds(600), default));
        Assert.InRange(service.Visuals.CursorMs.Peek(), 80, 250);
        Assert.True(await service.Visuals.HighlightAsync(handle, TimeSpan.Zero, default));
        Assert.NotNull(service.Visuals.Highlight.Peek());
        service.Visuals.Clear();
        Assert.Null(service.Visuals.Cursor.Peek());
        Assert.Null(service.Visuals.Highlight.Peek());
        Assert.True(await service.Visuals.StartCursorAsync(handle, TimeSpan.FromMilliseconds(600), default));
        Assert.Equal(0, service.Visuals.CursorMs.Peek());
        service.Visuals.Clear();
    }

    [Fact]
    public async Task Visuals_measure_follow_and_clear_without_activating()
    {
        using var r = Render();
        r.SetRect(r.Find("#open"), new Rect(10, 20, 100, 40));
        service.Registry.Resolve(new("customers.list", "customers.create.open"), out var element);
        Assert.True(await service.Visuals.HighlightAsync(element!.Handle, TimeSpan.FromSeconds(30), default));
        Assert.True(await service.Visuals.MoveCursorAsync(element.Handle, TimeSpan.FromMilliseconds(5), default));
        Assert.Equal("pointer-events:none;transform:translate(4px,14px);width:112px;height:52px", r.Find(".ia-highlight").GetAttribute("style"));
        Assert.Contains("translate(85px,46px)", r.Find(".ia-cursor").GetAttribute("style"));

        r.SetRect(r.Find("#open"), new Rect(10, 120, 100, 40));
        r.DispatchWindow(new DomEvent("scroll"));
        Assert.Contains("translate(4px,114px)", r.Find(".ia-highlight").GetAttribute("style"));

        r.SetRect(r.Find("#open"), new Rect(0, 0, 0, 0)); // oculto
        Assert.False(await service.Visuals.HighlightAsync(element.Handle, TimeSpan.Zero, default));
        service.Visuals.Clear();
        Assert.Empty(r.FindAll(".ia-highlight"));
        Assert.Empty(r.FindAll(".ia-cursor"));
        Assert.Equal(0, clicks);
    }

    [Fact]
    public async Task An_unmounted_control_is_forgotten_even_if_its_node_is_measured_again()
    {
        using var r = Render();
        r.SetRect(r.Find("#open"), new Rect(10, 20, 100, 40));
        service.Registry.Resolve(new("customers.list", "customers.create.open"), out var element);
        await service.Visuals.HighlightAsync(element!.Handle, TimeSpan.Zero, default);
        await service.Visuals.MoveCursorAsync(element.Handle, TimeSpan.Zero, default);
        Assert.True(service.Visuals.CanFocus);
        mounted.Value = false;
        Assert.False(service.Visuals.CanFocus);
        Assert.False(service.Visuals.IsTracking);
        await Task.Delay(20);
        r.DispatchWindow(new DomEvent("scroll"));
        Assert.Empty(r.FindAll(".ia-highlight"));
        Assert.Empty(r.FindAll(".ia-cursor"));
    }

    public static TheoryData<string, double, double, double, double, double, double> Placements => new()
    {
        { "Bottom", 1280, 800, 300, 100, 120, 40 },          // a la izquierda del panel
        { "Top", 1280, 1100, 1000, 700, 120, 40 },
        { "Bottom", 390, 760, 20, 100, 120, 40 },
        { "Top", 390, 760, 20, 380, 120, 40 },
        { "CompactBottom", 640, 512, 300, 236, 120, 40 },    // zoom 200 %
        { "CompactTop", 640, 512, 300, 420, 120, 40 },
        { "CompactBottom", 320, 256, 20, 60, 120, 40 },      // zoom 400 %
    };

    [Theory, MemberData(nameof(Placements))]
    public void The_panel_avoids_the_control(string expected, double width, double height, double x, double y, double w, double h) =>
        Assert.Equal(expected, PanelLayout.Choose(new Rect(x, y, w, h), new Rect(0, 0, width, height)).Placement.ToString());

    [Theory]
    [InlineData(24, 24, 900)]
    [InlineData(1156, 896, 20)]
    public void Automatic_panel_tracks_the_toggle_and_returns_after_a_conflict(double buttonX, double home, double other)
    {
        var view = new Rect(0, 0, 1280, 720);
        var toggle = new Rect(buttonX, 650, 100, 48);
        var start = PanelLayout.Choose(null, view, toggle);
        Assert.Equal(new AutomaticPanel(home, PanelPlacement.Bottom), start);
        Assert.Equal(new AutomaticPanel(other, PanelPlacement.Bottom), PanelLayout.Choose(new Rect(home + 30, 320, 90, 40), view, toggle));
        Assert.Equal(start, PanelLayout.Choose(new Rect(other + 30, 320, 90, 40), view, toggle));
        Assert.Equal(10, PanelLayout.Choose(null, new Rect(0, 0, 390, 720), toggle).X);
    }

    [Fact]
    public void The_chosen_place_stays_inside_the_window_and_survives_a_smaller_one()
    {
        Rect wide = new(0, 0, 1280, 800), small = new(0, 0, 500, 400);
        var spot = PanelLayout.Spot(new Rect(700, 450, 340, 300), wide);
        Assert.Equal(new PanelSpot(700, 50, true), spot); // desde abajo: crece hacia arriba
        Assert.Equal(new PanelSpot(700, 100, false), PanelLayout.Spot(new Rect(700, 100, 340, 300), wide));
        Assert.Equal(spot, PanelLayout.Fit(spot, 340, 300, wide));
        Assert.Equal(new PanelSpot(150, 50, true), PanelLayout.Fit(spot, 340, 300, small));
        Assert.Equal(new PanelSpot(10, 10, false), PanelLayout.Fit(new PanelSpot(-80, -30, false), 340, 300, wide));
        Assert.True(PanelLayout.Covers(spot, 340, 300, wide, new Rect(800, 500, 100, 40)));
        Assert.False(PanelLayout.Covers(spot, 340, 300, wide, new Rect(100, 500, 100, 40)));
    }

    [Theory]
    [InlineData(1280, 340, "10,B 10,T 930,T 930,B")]
    [InlineData(390, 370, "10,T 10,B 10,T 10,B")] // en un móvil ocupa todo el ancho
    public void The_corners_are_visited_in_turn(double width, double panel, string expected)
    {
        var view = new Rect(0, 0, width, 800);
        var spot = new PanelSpot(width - panel - 10, 10, true);
        var visited = Enumerable.Range(0, 4).Select(_ => spot = PanelLayout.NextCorner(spot, panel, 300, view)).Select(c => $"{c.X},{(c.FromBottom ? "B" : "T")}");
        Assert.Equal(expected, string.Join(' ', visited));
    }

    [Fact]
    public async Task Connection_and_page_loading_start_together_only_after_a_question()
    {
        var opening = new TaskCompletionSource<InteractiveAssistance.Transport.IMessageChannel>();
        var locating = new TaskCompletionSource<InteractiveAssistance.Browser.IPageLocator>();
        var calls = new List<string>();
        using var r = Render(o =>
        {
            o.Connect = _ => { calls.Add("connect"); return new(opening.Task); };
            o.Page = _ => { calls.Add("page"); return new(locating.Task); };
        });
        Assert.Empty(calls);
        var asking = service.AskAsync("Ayuda");
        Assert.Equal(["connect", "page"], calls);
        Assert.False(asking.IsCompleted);
        opening.SetException(new IOException());
        locating.SetException(new IOException());
        await asking.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(service.IsActive);
    }

    [Fact]
    public void Nothing_connects_until_the_user_asks()
    {
        var connections = 0;
        using var r = Render(o => o.Connect = _ => { connections++; throw new IOException(); });
        Assert.Empty(r.FindAll(".ia-panel"));
        r.Click(r.Find(".ia-toggle"));
        Assert.Equal(0, connections);
        Assert.Equal("true", r.Find(".ia-toggle").GetAttribute("aria-expanded"));
        r.Input(r.Find(".ia-input"), "<b>hola</b>");
        r.Click(r.Find(".ia-send"));
        Assert.Equal(1, connections);
        Assert.Equal("Tú: <b>hola</b>", r.Find(".ia-user").Text); // texto, no HTML
        Assert.Empty(r.FindAll(".ia-log b"));
        Assert.Contains("no está disponible", r.Find(".ia-agent").Text);
        Assert.False(service.IsActive);
        r.Click(r.Find("#open"));
        Assert.Equal(1, clicks); // la aplicación sigue funcionando
    }

    [Fact]
    public void A_target_works_in_an_app_without_the_adapter()
    {
        using var r = TestRenderer.Render(new DnetButton { OnClick = () => clicks++, Assistance = new() { Id = "a", Scope = "s" } });
        r.Click(r.Find("button"));
        Assert.Equal(1, clicks);
    }
}
