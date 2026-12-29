using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Microsoft.Extensions.Time.Testing;

namespace Core.Tests;

internal sealed class FakeHandle : IElementHandle;

internal sealed class FakeVisuals : IAssistanceVisuals
{
    public List<string> Log { get; } = [];
    public TaskCompletionSource? Movement { get; set; }
    public TaskCompletionSource? Gate { get; set; }
    public bool Visible { get; set; } = true;

    public async ValueTask<bool> HighlightAsync(IElementHandle element, TimeSpan duration, CancellationToken cancellationToken)
    {
        Log.Add("highlight");
        if (Gate is not null) await Gate.Task.WaitAsync(cancellationToken);
        return Visible;
    }

    public async ValueTask<bool> MoveCursorAsync(IElementHandle element, TimeSpan duration, CancellationToken cancellationToken)
    {
        Log.Add("move");
        if (Movement is not null) await Movement.Task.WaitAsync(cancellationToken);
        return Visible;
    }
    public ValueTask ExplainAsync(string text, IElementHandle? near, CancellationToken cancellationToken) { Log.Add("explain:" + text); return default; }
    public void Clear() => Log.Add("clear");
}

internal sealed class SessionHarness
{
    public const string Scope = "customers.list";
    public static readonly Target Open = new(Scope, "customers.create.open");

    public SemanticRegistry Registry { get; } = new();
    public FakeVisuals Visuals { get; } = new();
    public FakeTimeProvider Time { get; } = new();
    public SessionEngine Engine { get; }
    public ElementState State { get; set; } = new(true, true);
    public IElementLease Button { get; }
    public int Writes { get; private set; }
    public Func<CancellationToken, ValueTask<ActionOutcome>>? Handler { get; set; }
    private long sequence;

    public SessionHarness(AssistanceMode mode = AssistanceMode.Guided, ActionImpact impact = ActionImpact.Navigation, bool stateAfterWait = false, bool page = false)
    {
        Engine = new SessionEngine(Registry, Visuals, Time) { WaitForPageUpdate = page };
        Registry.EnterScope(Scope);
        Button = Registry.RegisterElement(new ElementRegistration
        {
            Target = Open, Role = ElementRole.Button, Handle = new FakeHandle(), State = () => State, Label = "Nuevo cliente", ActionId = "customers.create.open",
        });
        Registry.RegisterAction(new ActionRegistration
        {
            Id = "customers.create.open", Scope = Scope, Impact = impact,
            Handler = ct => { Writes++; return Handler?.Invoke(ct) ?? new(ActionOutcome.Succeeded); },
        });
        Engine.Connect("s_1", "build-1", "es-ES");
        Engine.Ready(mode, stateAfterWait);
    }

    public AgentCommand Command(string action, CommandPayload? payload = null, Target? target = null, long? revision = null, int timeoutMs = 1000) => new()
    {
        SessionId = "s_1", CommandId = "c_" + ++sequence, Sequence = sequence, ExpectedRevision = revision ?? Registry.Revision,
        Action = action, Target = target, Payload = SemaTrailJson.WritePayload(payload ?? new EmptyPayload()), TimeoutMs = timeoutMs,
    };

    public AgentCommand Highlight() => Command(CommandNames.Highlight, new VisualPayload { DurationMs = 100 }, Open);
    public AgentCommand Activate() => Command(CommandNames.Activate, target: Open);
}
