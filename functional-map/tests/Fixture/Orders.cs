using Dnet.NetWasm.Components.AdminLayout;
using Dnet.NetWasm.Components.AdminLayout.Menu;
using Dnet.NetWasm.Components.Button;
using Dnet.NetWasm.Infrastructure.Assistance;
using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;

namespace Fixture;

public sealed partial class Orders
{
    private static readonly int[] Rows = [1, 2];
    private Signal<int> Count { get; } = new(0);

    partial void OnInit() => DnetAssistance.ProvideScope("orders.list");

    private void Create() => Count.Value++;
    private void Remove(int row) { if (row > 0) Count.Value -= row; }
}

/// <summary>Control escrito en C#, con y sin inicializador previo.</summary>
public sealed class OrderEditor(IOrderService service) : Component
{
    protected override Node Build()
    {
        DnetAssistance.ProvideScope("orders.editor");
        return Div(
            new DnetButton { OnClick = SaveOrder, ChildContent = new Slot(() => Text("Continuar")) },
            new DnetButton { Assistance = Existing, OnClick = SaveOrder });
    }

    private static readonly DnetAssistanceTarget Existing = new() { Id = "orders.editor.save" };

    // Hay varias implementaciones posibles: la llamada no se puede atribuir a ninguna.
    private void SaveOrder() => service.Save();
}

public interface IOrderService { void Save(); }
public sealed class OrderServiceA : IOrderService { public void Save() => _ = new HttpClient().PostAsync("/api/a", null); }
public sealed class OrderServiceB : IOrderService { public void Save() => _ = new HttpClient().PostAsync("/api/b", null); }

/// <summary>Pantalla sin ámbito: no se puede etiquetar sin decidirlo.</summary>
public sealed class Orphan : Component
{
    protected override Node Build() => Div(new DnetButton { OnClick = () => { } });
}

/// <summary>Menú con tipos deducidos del destino.</summary>
public sealed class Shell : Component
{
    protected override Node Build()
    {
        DnetAssistance.ProvideScope("app.shell");
        return Div(new DesktopHeader { ChildContent = null }, new DesktopNavigationMenu { Menus = Menu() });
    }

    private static List<NavigationMenu> Menu() => [new() { Text = "Pedidos", Children = [new() { Text = "Lista", Link = "/orders", Children = [] }] }];
}
