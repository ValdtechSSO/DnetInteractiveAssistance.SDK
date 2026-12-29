using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Browser;
using InteractiveAssistance.Core;
using InteractiveAssistance.Host;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;
using InteractiveAssistance.Transport;

/// <summary>Sesión guiada completa en proceso: registro, motor, cliente, canal, host y agente. Su traza debe ser igual en .NET y en WASM.</summary>
internal sealed class SessionScenario : IAssistanceVisuals
{
    private sealed class Handle : IElementHandle;
    private static readonly Target Open = new("list", "create.open");
    private static readonly Target Save = new("dialog", "create.save");
    private readonly SemanticRegistry registry = new();
    private readonly List<string> trace = [];
    private readonly Dictionary<string, IElementLease> leases = [];
    private readonly TaskCompletionSource finished = new();

    public static async Task<List<string>> RunAsync()
    {
        var s = new SessionScenario();
        s.registry.EnterScope("list");
        s.Mount(Open);
        var feature = new ProductFeature
        {
            Id = "create", Title = "Crear un cliente",
            Steps = [new() { Id = "open", Target = Open, Explanation = "Abre", Completion = new() { ScopeActive = "dialog" } }, new() { Id = "save", Target = Save, Explanation = "Guarda", Completion = new() { Activated = Save } }],
        };
        var policy = new AllowlistPolicy(new Dictionary<string, HostAction>(), new Dictionary<Target, string>(), new Dictionary<string, string?>());
        var knowledge = new InMemoryKnowledge("app", "v1", [feature]);
        var host = new AssistanceHost(new ProcedureAgent(), knowledge, new LexicalInterpreter(knowledge), policy, new HostLimits(), TimeProvider.System);
        var (clientEnd, hostEnd) = InProcessChannel.CreatePair();
        var running = host.RunAsync(hostEnd, new AuthorizedSession("u", "t", new HashSet<string>()));
        await using (var client = new AssistanceClient(s.registry, s, TimeProvider.System, new() { AppId = "app", AppVersion = "v1" }))
        {
            s.trace.Add($"start {await client.StartAsync(clientEnd)} {client.Engine.Mode}");
            await client.AskAsync("¿Cómo creo un cliente?");
            await s.finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await running;
        s.trace.Add($"elements {s.registry.Snapshot("s", "v1", "es").Elements.Count}");
        await s.ExpireAsync();
        return s.trace;
    }

    // Una espera que caduca no puede borrar después lo que señala otro comando, aunque entonces se cumpla.
    private async Task ExpireAsync()
    {
        var shown = false;
        var late = new Target("list", "late");
        registry.RegisterElement(new() { Target = late, Role = ElementRole.Button, Handle = new Handle(), State = () => new(shown, true) });
        var engine = new SessionEngine(registry, this, TimeProvider.System);
        engine.Connect("e", "v1", "es");
        engine.Ready(AssistanceMode.Guided);
        trace.Add($"wait {(await engine.ExecuteAsync(Command(1, CommandNames.WaitForUser, null, new Condition { Visible = late }, 50))).Status}");
        trace.Add($"point {(await engine.ExecuteAsync(Command(2, CommandNames.Highlight, late, new VisualPayload { DurationMs = 100 }, 1000))).Status}");
        shown = true;
        registry.Refresh();
        await Task.Delay(50);
        trace.Add(trace[^1] == "clear" ? "FAIL lost" : "still pointed");

        AgentCommand Command(long sequence, string action, Target? target, CommandPayload payload, int timeout) => new()
        {
            SessionId = "e", CommandId = "c" + sequence, Sequence = sequence, ExpectedRevision = registry.Revision,
            Action = action, Target = target, Payload = SemaTrailJson.WritePayload(payload), TimeoutMs = timeout,
        };
    }

    private void Mount(Target t) => leases[t.Id] = registry.RegisterElement(new() { Target = t, Role = ElementRole.Button, Handle = new Handle(), State = () => new(true, true) });

    ValueTask<bool> IAssistanceVisuals.HighlightAsync(IElementHandle e, TimeSpan d, CancellationToken ct) { trace.Add("highlight"); return new(true); }
    ValueTask<bool> IAssistanceVisuals.MoveCursorAsync(IElementHandle e, TimeSpan d, CancellationToken ct) { trace.Add("move"); return new(true); }
    ValueTask IAssistanceVisuals.ExplainAsync(string text, IElementHandle? near, CancellationToken ct)
    {
        trace.Add("explain " + text);
        // El usuario actúa mientras lee: primero abre el diálogo y después guarda, lo que desmonta el botón.
        if (text == "Abre") { leases[Open.Id].NotifyActivated(); registry.EnterScope("dialog"); Mount(Save); }
        if (text == "Guarda") { leases[Save.Id].NotifyActivated(); leases[Save.Id].Dispose(); }
        if (text.StartsWith("Has completado", StringComparison.Ordinal)) finished.TrySetResult();
        return default;
    }
    void IAssistanceVisuals.Clear() => trace.Add("clear");
}
