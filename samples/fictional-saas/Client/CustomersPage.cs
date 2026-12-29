using Dnet.NetWasm.Assistance;
using Dnet.NetWasm.Components.Button;
using Dnet.NetWasm.Components.Dialog.Infrastructure.Interfaces;
using Dnet.NetWasm.Components.Dialog.Infrastructure.Models;
using Dnet.NetWasm.Components.Form;
using Dnet.NetWasm.Components.Grid;
using Dnet.NetWasm.Components.Grid.Infrastructure.Entities;
using Dnet.NetWasm.Infrastructure.Models.SearchModels;
using Dnet.NetWasm.Components.Grid.Infrastructure.Enums;
using Dnet.NetWasm.Components.Overlay.Infrastructure.Enums;
using Dnet.NetWasm.Infrastructure.Assistance;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;

namespace FictionalSaas.Client;

public sealed partial class CustomersPage
{
    private readonly Signal<IEnumerable<Customer>> customers = new([]);
    private readonly GridOptions<Customer> options = new() { Pagination = false, SuppressPaginationPanel = true, RowHeight = 44, EnableSorting = true, AriaLabel = "Clientes", RowKeySelector = c => c.Id };
    private List<GridColumn<Customer>> columns = null!;
    private int mountedRows;
    private Api api = null!;
    private IDialogService dialogs = null!;

    partial void OnInit()
    {
        DnetAssistance.ProvideScope("customers.list");
        api = Inject<Api>();
        dialogs = Inject<IDialogService>();
        columns =
        [
            new() { ColumnId = 1, ColumnOrder = 1, DataField = "Name", HeaderName = "Nombre", Width = 200, CellDataType = CellDataType.Text, CellDataFn = p => p.RowData!.Name, Sortable = true },
            new() { ColumnId = 2, ColumnOrder = 2, DataField = "Email", HeaderName = "Correo", Width = 200, CellDataType = CellDataType.Text, CellDataFn = p => p.RowData!.Email ?? "" },
            new() { ColumnId = 3, ColumnOrder = 3, DataField = "Id", HeaderName = "Ficha", Width = 130, CellTemplateFn = p => OpenButton(p.RowData!) },
        ];
        var registry = Inject<DnetAssistanceService>().Registry;
        var action = registry.RegisterAction(new ActionRegistration
        {
            Id = "customers.create.open", Scope = "customers.list", Impact = ActionImpact.Navigation, Handler = _ => { OpenEditor(); return new(ActionOutcome.Succeeded); },
        });
        OnMount(() => { registry.SetRoute("customers.list"); Reload(); });
        OnCleanup(() => { action.Dispose(); registry.SetRoute(null); });
    }

    private async void Reload()
    {
        var list = await api.ListAsync();
        Scheduler.Batch(() => customers.Value = list);
    }

    private Node CustomerGrid() => new BlgGrid<Customer>
    {
        GridData = new(() => customers.Value), GridColumns = new(columns), GridOptions = new(options), Assistance = new() { Id = "customers.grid", Label = () => "Lista de clientes" },
    }.Render();

    // La referencia es nueva cada vez que se monta la fila: no dice de quién es, y la de una fila que sale de la vista no vuelve a existir.
    private Content OpenButton(Customer customer) => new DnetButton
    {
        OnClick = () => OpenDetail(customer), ChildContent = new Slot(() => Text("Ver ficha")),
        Assistance = new() { Id = "customers.detail.open", Instance = $"row-{++mountedRows}", Label = () => "Ver ficha" },
    };

    private void OpenDetail(Customer customer) => dialogs.Open(_ => new CustomerDetail(customer).Render(), new DialogConfig { Title = "Ficha del cliente", Width = "420px", Height = "auto" });

    private void OpenImport() => dialogs.Open(r => new ImportDialog(() => r.Detach(CloseReason.Ok), Reload).Render(), new DialogConfig { Title = "Importar clientes", Width = "520px", Height = "auto" });

    private void OpenEditor()
    {
        var reference = dialogs.Open(r => new CustomerEditor(() => r.Detach(CloseReason.Ok)).Render(), new DialogConfig { Title = "Nuevo cliente", Width = "420px", Height = "auto" });
        reference.Close += _ => Reload();
    }
}

/// <summary>Ficha de solo lectura. La asistencia sabe que está abierta, no de quién es.</summary>
public sealed class CustomerDetail(Customer customer) : Component
{
    protected override Node Build()
    {
        DnetAssistance.ProvideScope("customers.detail.dialog");
        return Div(Id("customer-detail"), P(Strong("Nombre: "), customer.Name), P(Strong("Correo: "), customer.Email ?? "sin correo"));
    }
}

/// <summary>Formulario de alta. Se dibuja en un overlay, así que declara su propio ámbito.</summary>
public sealed class CustomerEditor(Action close) : Component
{
    protected override Node Build()
    {
        DnetAssistance.ProvideScope("customers.create.dialog");
        var api = Inject<Api>();
        var session = Inject<SessionInfo>();
        var registry = Inject<DnetAssistanceService>().Registry;
        var name = new Signal<string>("");
        var email = new Signal<string>("");
        var error = new Signal<string?>(null);

        async Task<bool> SaveAsync()
        {
            var problem = await api.CreateAsync(new Customer(name.Peek(), email.Peek().Length == 0 ? null : email.Peek()));
            Scheduler.Batch(() => error.Value = problem);
            if (problem is null) close();
            return problem is null;
        }

        // Solo existe en el entorno aislado: en el producto real nadie registra esta acción.
        if (session.Demonstration)
        {
            var action = registry.RegisterAction(new ActionRegistration
            {
                Id = "customers.create.demo-save", Scope = "customers.create.dialog", Impact = ActionImpact.BusinessWrite,
                Handler = async _ => await SaveAsync() ? ActionOutcome.Succeeded : ActionOutcome.Failed,
            });
            var fill = registry.RegisterSampleFill(new("customers.create.dialog", "customers.create.name"), (key, _) =>
            {
                if (key != "sample.customer-name") return new(ActionOutcome.Failed);
                Scheduler.Batch(() => name.Value = "Cliente de prueba");
                return new(ActionOutcome.Succeeded);
            });
            OnCleanup(() => { action.Dispose(); fill.Dispose(); });
        }

        return Div(Class("customer-form"),
            new DnetFormField
            {
                Label = "Nombre", IsRequired = true,
                ChildContent = new Slot(() => new DnetInputText { Value = name, Attributes = [Id("customer-name")], Assistance = new() { Id = "customers.create.name", Label = () => "Nombre" } }.Render()),
            },
            new DnetFormField
            {
                Label = "Correo",
                ChildContent = new Slot(() => new DnetInputText { Value = email, Attributes = [Id("customer-email")], Assistance = new() { Id = "customers.create.email", Label = () => "Correo" } }.Render()),
            },
            P(Id("customer-error"), Attr("role", "alert"), Text(() => error.Value ?? "")),
            new DnetButton
            {
                OnClick = () => _ = SaveAsync(), Attributes = [Id("customer-save")], ChildContent = new Slot(() => Text("Guardar")),
                Assistance = new() { Id = "customers.create.save", Label = () => "Guardar", ActionId = session.Demonstration ? "customers.create.demo-save" : null },
            });
    }
}
