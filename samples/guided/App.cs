using System.Runtime.InteropServices.JavaScript;
using Dnet.NetWasm;
using Dnet.NetWasm.Components.Overlay;
using Dnet.NetWasm.Components.Select;
using NetWasm.UI;
using NetWasm.UI.Browser;
using NetWasm.UI.Dom;
using NetWasm.UI.Reactive;
using NetWasm.UI.Routing;
using static NetWasm.UI.Html;
using static NetWasm.UI.Routing.Router;

namespace Guided;

public static partial class Program
{
    public static void Main()
    {
    }

    [JSExport("start")]
    public static void Start(string locale) => BrowserApp.Start(new App(), new Services().AddDnet(locale).Add(new Texts(locale)), "#app");
}

public sealed class Texts(string locale)
{
    public bool English => locale == "en-US";
    public string this[string key] => key switch
    {
        "active" => English ? "Active" : "Activos",
        "templates" => English ? "Templates" : "Plantillas",
        "new" => English ? "New process" : "Nuevo proceso",
        "cancel" => English ? "Cancel" : "Cancelar",
        "accept" => English ? "OK" : "Aceptar",
        "save" => English ? "Save" : "Guardar",
        "processes" => English ? "Processes" : "Procesos",
        "edit" => English ? "Edit process" : "Editar proceso",
        "details" => English ? "Details" : "Datos",
        "name" => English ? "Name" : "Nombre",
        "reason" => English ? "Reason" : "Motivo",
        "urgent" => English ? "Urgent" : "Urgente",
        "team" => English ? "Team" : "Equipo",
        "steps" => English ? "Steps" : "Pasos",
        "add" => English ? "Add step" : "Añadir paso",
        "drop" => English ? "Drop here to move to the top" : "Soltar aquí para ponerlo el primero",
        "home" => English ? "Home" : "Inicio",
        "choose" => English ? "Choose a section." : "Elige una sección.",
        _ => throw new KeyNotFoundException(key)
    };
}

public sealed class App : Component
{
    private Texts Texts => Inject<Texts>();
    protected override Node Build() => Div(
        Nav(Link("/", Texts["home"]), Text(" "), Link("/procesos", Texts["processes"])),
        Routes(() => P(Text(Texts["choose"])), Route("/procesos", () => new Board().Render())),
        new DnetOverlay());

    private static Node Link(string path, string label) => A(Href(path), On("click", e => { if (e.IsPlainClick) Router.Current?.Navigate(path); }, ListenerFlags.PreventDefaultPlainClick), Text(label));
}

/// <summary>Los procesos del despacho.</summary>
public sealed partial class Board
{
    private readonly Signal<bool> templates = new(false);
    private readonly Signal<bool> editing = new(false);
    private readonly Signal<string> saved = new("");
    private Texts text = null!;

    partial void OnInit() => text = Inject<Texts>();

    private void OpenEditor() => editing.Value = true;

    private void Done(string? result)
    {
        editing.Value = false;
        saved.Value = result ?? "";
    }
}

public sealed class Step
{
    public Signal<string> Name { get; } = new("");
}

/// <summary>Editor de un proceso.</summary>
public sealed partial class Editor
{
    public Action<string?>? OnDone { get; set; }
    private readonly Signal<string> name = new("");
    private readonly Signal<string> reason = new("");
    private readonly Signal<bool> urgent = new(false);
    private readonly Signal<string> team = new("");
    private List<string> teams = [];
    private readonly Signal<List<Step>> steps = new([]);
    private Step? dragged;
    private Texts text = null!;

    partial void OnInit()
    {
        text = Inject<Texts>();
        teams = text.English ? ["Onboarding", "Offboarding", "Billing"] : ["Altas", "Bajas", "Cobros"];
    }

    private Node TeamSelect() => new DnetSelect<string, string> { Value = team, Items = teams, DisplayValueConverter = t => t, ValueConverter = t => t }.Render();

    private void AddStep() => steps.Value = [.. steps.Peek(), new Step()];

    private void MoveFirst()
    {
        if (dragged is { } step) steps.Value = [step, .. steps.Peek().Where(s => s != step)];
    }

    private void Save() => OnDone?.Invoke($"{name.Peek()}: {string.Join(" > ", steps.Peek().Select(s => s.Name.Peek()))}");
}

/// <summary>Marco común de los paneles.</summary>
public sealed partial class Frame
{
    public Prop<string> Title { get; set; } = "";
    public Slot? ChildContent { get; set; }
    public Action? OnCancel { get; set; }
    public Action? OnAccept { get; set; }
    public Prop<bool> AcceptDisabled { get; set; } = false;
    public Prop<string?> AcceptText { get; set; } = (string?)null;
    private Texts text = null!;

    partial void OnInit() => text = Inject<Texts>();
}
