using Dnet.NetWasm.Assistance;
using Dnet.NetWasm.Assistance.Components;
using Dnet.NetWasm.Components.AdminLayout;
using Dnet.NetWasm.Components.AdminLayout.Menu;
using Dnet.NetWasm.Components.Overlay;
using Dnet.NetWasm.Infrastructure.Assistance;
using InteractiveAssistance.Core;
using NetWasm.UI;
using NetWasm.UI.Reactive;
using NetWasm.UI.Routing;
using static NetWasm.UI.Html;

namespace FictionalSaas.Client;

public sealed class App : Component
{
    protected override Node Build()
    {
        DnetAssistance.ProvideScope("app.shell");
        var registry = Inject<DnetAssistanceService>().Registry;
        void GoToCustomers() => Router.Current!.Navigate("/customers");

        // Lo único que el producto declara para la asistencia: la ruta que se puede solicitar en una demostración.
        registry.RegisterRoute(new RouteRegistration { Id = "customers.list", Navigate = GoToCustomers });

        // El panel central se desplaza por su cuenta: la página no tiene scroll.
        return Div(
            new DesktopLayout
            {
                IsRightColumnHidden = true, IsDesktopMode = true, IsFooterHidden = true, ShowMinifier = true,
                ChildContent = new Slot(() => Spread(
                    new DesktopLeftColumn
                    {
                        ChildContent = new Slot(() => new DesktopNavigation { MenuChildContent = new Slot(() => new DesktopNavigationMenu { Menus = Menu() }.Render()), MinifierChildContent = new Slot(() => new DesktopMinifyMenu().Render()) }.Render()),
                    },
                    new DesktopHeader { MenuAssistance = new() { Id = "navigation.open" }, ChildContent = new Slot(() => Strong("SaaS ficticio")) },
                    new DesktopContent
                    {
                        ChildContent = new Slot(() => Div(Class("page"), Routes(() => P("Página no encontrada."), Route("/", () => new Home().Render()), Route("/customers", () => new CustomersPage().Render())))),
                    })),
            },
            new DnetOverlay { BaseZindex = 1100 },
            new GuideConsent(),
            new DnetAssistanceOutlet());
    }

    private static List<NavigationMenu> Menu() =>
    [
        new() { Text = "Inicio", Link = "/", IsNode = true, Children = [], Assistance = new() { Id = "navigation.home" } },
        new()
        {
            Text = "Ventas", IsNode = true, Assistance = new() { Id = "navigation.sales" },
            Children = [new() { Text = "Clientes", Link = "/customers", Children = [], Assistance = new() { Id = "navigation.customers" } }],
        },
    ];
}

public sealed class Home : Component
{
    protected override Node Build() => Section(H1("Inicio"), P("Aplicación de ejemplo con datos sintéticos."));
}
