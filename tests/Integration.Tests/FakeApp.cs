using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Collections.Concurrent;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Browser;
using InteractiveAssistance.Core;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using InteractiveAssistance.Transport;

namespace Integration.Tests;

/// <summary>Ejecuta el lado cliente en un único hilo, como el navegador.</summary>
internal sealed class UiThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback, object?)> queue = [];
    public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));

    public static void Run(Func<Task> body)
    {
        var context = new UiThread();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SetSynchronizationContext(context);
            var task = body();
            task.ContinueWith(_ => context.queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in context.queue.GetConsumingEnumerable()) callback(state);
            failure = task.Exception?.InnerException;
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "El escenario no terminó.");
        if (failure is not null) throw new AggregateException(failure);
    }
}

/// <summary>SaaS ficticio reducido a su registro semántico: lista de clientes y alta en un diálogo.</summary>
internal sealed class FakeApp : IAssistanceVisuals
{
    private sealed class Handle(string id) : IElementHandle { public string Id { get; } = id; }

    public const string Version = "build-1";
    public static readonly Target Nav = new("app.shell", "navigation.customers");
    public static readonly Target Burger = new("app.shell", "menu.open");
    public static readonly Target Group = new("app.shell", "menu.sales");
    public static readonly Target Open = new("customers.list", "customers.create.open");
    public static readonly Target Name = new("customers.create.dialog", "customers.create.name");
    public static readonly Target Save = new("customers.create.dialog", "customers.create.save");

    public SemanticRegistry Registry { get; } = new();
    public List<string> Said { get; } = [];
    public List<string> Pointed { get; } = [];
    public List<string> Stored { get; } = [];
    public ConcurrentQueue<string> Wire { get; } = new();
    public bool OpenEnabled { get; set; } = true;
    private bool drawerOpen = true;
    private bool groupOpen = true;
    private readonly Dictionary<Target, IElementLease> leases = [];
    private readonly List<IDisposable> fills = [];
    private IDisposable? dialog;
    private string draft = "";
    private TaskCompletionSource signal = new();

    private readonly bool english;

    public FakeApp(string locale = "es-ES")
    {
        english = locale == "en-US";
        Registry.EnterScope("app.shell");
        Mount(Burger, ElementRole.Button, english ? "Open navigation" : "Abrir navegación");
        Mount(Group, ElementRole.Button, english ? "Sales" : "Ventas", state: () => new(drawerOpen, true, groupOpen), revealedBy: Burger);
        Mount(Nav, ElementRole.Link, english ? "Customers" : "Clientes", state: () => new(drawerOpen && groupOpen, true), revealedBy: Group);
        Registry.RegisterRoute(new RouteRegistration { Id = "customers.list", Navigate = GoToCustomers });
        Registry.RegisterAction(new ActionRegistration { Id = "customers.navigate", Scope = "app.shell", Impact = ActionImpact.Navigation, Handler = _ => { GoToCustomers(); return new(ActionOutcome.Succeeded); } });
        Registry.RegisterAction(new ActionRegistration { Id = "customers.create.open", Scope = "customers.list", Impact = ActionImpact.Navigation, Handler = _ => { OpenDialog(); return new(ActionOutcome.Succeeded); } });
        Registry.RegisterAction(new ActionRegistration { Id = "customers.create.demo-save", Scope = "customers.create.dialog", Impact = ActionImpact.BusinessWrite, Handler = _ => { SaveDraft(); return new(ActionOutcome.Succeeded); } });
    }

    /// <summary>Clic real del usuario.</summary>
    public void Click(Target target)
    {
        leases[target].NotifyActivated();
        if (target == Burger) { drawerOpen = true; Registry.Refresh(); }
        else if (target == Group) { groupOpen = !groupOpen; Registry.Refresh(); }
        else if (target == Nav) GoToCustomers();
        else if (target == Open) OpenDialog();
        else if (target == Save) SaveDraft();
    }

    /// <summary>Menú cerrado, como en un móvil.</summary>
    public void CollapseMenu() => (drawerOpen, groupOpen) = (false, false);

    public void Type(string value) { draft = value; leases[Name].NotifyActivated(); }

    public async Task Until(Func<bool> condition)
    {
        while (!condition())
        {
            try { await signal.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { Assert.Fail($"Sin progreso. Dicho: [{string.Join(" | ", Said)}]\nÚltimos mensajes del cliente:\n{string.Join("\n", Wire.Where(w => !w.Contains("uiSnapshot")).TakeLast(8))}"); }
        }
    }

    private void GoToCustomers()
    {
        if (Registry.CurrentRoute == "customers.list") return;
        Registry.SetRoute("customers.list");
        Registry.EnterScope("customers.list");
        Mount(Open, ElementRole.Button, english ? "New customer" : "Nuevo cliente", "customers.create.open", () => new(true, OpenEnabled));
    }

    private void OpenDialog()
    {
        dialog = Registry.EnterScope("customers.create.dialog");
        Mount(Name, ElementRole.TextBox, english ? "Name" : "Nombre", state: () => new(true, true, Required: true, Invalid: draft.Length == 0), fill: key => { draft = key == "sample.customer-name" ? "Cliente de prueba" : ""; });
        Mount(Save, ElementRole.Button, english ? "Save" : "Guardar", "customers.create.demo-save");
    }

    private void SaveDraft()
    {
        Stored.Add(draft);
        leases[Name].Dispose();
        leases[Save].Dispose();
        dialog!.Dispose();
        fills.ForEach(f => f.Dispose());
        fills.Clear();
    }

    private void Mount(Target target, ElementRole role, string label, string? action = null, Func<ElementState>? state = null, Action<string>? fill = null, Target? revealedBy = null)
    {
        if (fill is not null) fills.Add(Registry.RegisterSampleFill(target, (key, _) => { fill(key); leases[target].NotifyChanged(); return new(ActionOutcome.Succeeded); }));
        leases[target] = Registry.RegisterElement(new ElementRegistration
        {
            Target = target, Role = role, Label = label, RevealedBy = () => revealedBy, Handle = new Handle(target.Id), State = state ?? (() => new(true, true)), ActionId = action ?? (target == Nav ? "customers.navigate" : null),
        });
    }

    private void Signal() { var s = signal; signal = new(TaskCreationOptions.RunContinuationsAsynchronously); s.TrySetResult(); }
    ValueTask<bool> IAssistanceVisuals.HighlightAsync(IElementHandle e, TimeSpan d, CancellationToken ct) { Pointed.Add(((Handle)e).Id); Signal(); return new(true); }
    ValueTask<bool> IAssistanceVisuals.MoveCursorAsync(IElementHandle e, TimeSpan d, CancellationToken ct) => new(true);
    ValueTask IAssistanceVisuals.ExplainAsync(string text, IElementHandle? near, CancellationToken ct) { Said.Add(text); Signal(); return default; }
    public int Clears { get; private set; }
    void IAssistanceVisuals.Clear() { Clears++; Signal(); }

    public static readonly ProductFeature Create = new()
    {
        Id = "customers.create", Title = "Crear un cliente", Aliases = ["nuevo cliente", "añadir cliente"],
        Steps =
        [
            new() { Id = "go", Target = Nav, Explanation = "Abre Clientes.", Completion = new() { RouteActive = "customers.list" }, Status = EvidenceStatus.Verified },
            new() { Id = "open", Target = Open, Explanation = "Pulsa Nuevo cliente.", Completion = new() { ScopeActive = "customers.create.dialog" }, Status = EvidenceStatus.Verified },
            new() { Id = "name", Target = Name, Explanation = "Escribe el nombre.", Completion = new() { Activated = Name }, SampleKey = "sample.customer-name", Status = EvidenceStatus.Declared },
            new() { Id = "save", Target = Save, Explanation = "Guarda cuando quieras.", Completion = new() { Activated = Save }, Status = EvidenceStatus.Declared },
        ],
        Facts = [new("name.required", ["nombre obligatorio"], "El nombre es obligatorio.", EvidenceStatus.Declared), new("mail.required", ["correo obligatorio"], "El correo es opcional.", EvidenceStatus.Inferred)],
    };

    public static readonly ProductFeature Delete = new() { Id = "customers.delete", Title = "Eliminar un cliente", Aliases = ["borrar cliente"], RequiredCapability = "customers.delete", Steps = [Create.Steps[0]] };

    public static AssistanceHost CreateHost(HostLimits? limits = null, IAssistanceAgent? agent = null, string version = Version, IIntentInterpreter? interpreter = null)
    {
        var knowledge = new InMemoryKnowledge("fictional", version, [Create, Delete]);
        return new(agent ?? new ProcedureAgent(), knowledge, interpreter ?? new LexicalInterpreter(knowledge),
        new AllowlistPolicy(
            new Dictionary<string, HostAction> { ["customers.navigate"] = new(ActionImpact.Navigation), ["customers.create.open"] = new(ActionImpact.Navigation), ["customers.create.demo-save"] = new(ActionImpact.BusinessWrite, "customers.write") },
            new Dictionary<Target, string> { [Nav] = "customers.navigate", [Open] = "customers.create.open", [Save] = "customers.create.demo-save" },
            new Dictionary<string, string?> { ["customers.list"] = null }),
        limits ?? new HostLimits(), TimeProvider.System);
    }

    public static AuthorizedSession User(bool demo = false, params string[] capabilities) => new("u_1", "t_1", capabilities.ToHashSet(), demo);

    public AssistanceClient CreateClient(AssistanceMode mode = AssistanceMode.Guided, bool isolated = false, bool stateAfterWait = true, string locale = "es-ES") =>
        new(Registry, this, TimeProvider.System, new() { AppId = "fictional", AppVersion = Version, Locale = locale, Mode = mode, IsIsolatedEnvironment = isolated, StateAfterWait = stateAfterWait });

    /// <summary>Canal que registra todo lo que sale del cliente.</summary>
    public IMessageChannel Record(IMessageChannel inner) => new Recorder(inner, this);

    public int StaleSnapshots { get; set; }

    private sealed class Recorder(IMessageChannel inner, FakeApp app) : IMessageChannel
    {
        public async ValueTask SendAsync(ProtocolMessage m, CancellationToken ct)
        {
            if (m is UiSnapshot snapshot && app.StaleSnapshots > 0)
            {
                app.StaleSnapshots--;
                await SendAsync(new StateChanged { SessionId = m.SessionId, Revision = snapshot.Revision }, ct);
                m = snapshot with { Revision = snapshot.Revision - 1 };
            }
            app.Wire.Enqueue(SemaTrailJson.Serialize(m));
            await inner.SendAsync(m, ct);
        }
        public IAsyncEnumerable<ProtocolMessage> ReadAllAsync(CancellationToken ct) => inner.ReadAllAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
