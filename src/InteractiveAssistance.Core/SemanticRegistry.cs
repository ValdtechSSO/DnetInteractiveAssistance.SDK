using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Core;

/// <summary>
/// Elementos, acciones, rutas y pantallas de una pestaña. Pertenece a un único hilo lógico: el de la interfaz.
/// </summary>
/// <remarks>
/// Dos elementos con la misma identidad no lanzan, porque durante un cambio de vista el nuevo puede montarse antes de que se
/// desmonte el anterior. Mientras coincidan, ninguno se puede resolver y el snapshot se marca como parcial.
/// </remarks>
public sealed class SemanticRegistry
{
    private const int MaxActivations = 100;

    private readonly List<ElementLease> elements = [];
    private readonly Dictionary<string, ActionRegistration> actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RouteRegistration> routes = new(StringComparer.Ordinal);
    private readonly Dictionary<Target, Func<string, CancellationToken, ValueTask<ActionOutcome>>> sampleFills = [];
    private readonly List<ScopeLease> scopes = [];
    private readonly Queue<UiActivation> activations = new();
    private long activated;
    internal long ActivationSequence => activated;
    internal UiActivation? LastActivation => activations.LastOrDefault();
    internal bool ActivatedAfter(long sequence, Func<Target, bool> matches) =>
        activations.Any(a => a.Sequence > sequence && matches(a.Target));

    /// <summary>Revisión monotónica: aumenta con cada cambio semántico.</summary>
    public long Revision { get; private set; }
    /// <summary>Ruta lógica actual.</summary>
    public string? CurrentRoute { get; private set; }
    /// <summary>Pantallas y diálogos activos, del más externo al más interno.</summary>
    public IReadOnlyList<string> ActiveScopes => [.. scopes.Select(s => s.Id).Distinct(StringComparer.Ordinal)];
    /// <summary>Cambió la revisión.</summary>
    public event Action? Changed;
    /// <summary>El usuario activó un elemento.</summary>
    public event Action<Target>? Activated;
    /// <summary>Se va a releer el estado: quien descubre controles por su cuenta los pone al día ahora.</summary>
    public event Action? Refreshing;

    /// <summary>Registra un elemento montado.</summary>
    public IElementLease RegisterElement(ElementRegistration registration)
    {
        RequireId(registration.Target.Scope);
        RequireId(registration.Target.Id);
        if (registration.Target.Instance is { } instance) RequireId(instance);
        if (registration.ActionId is { } action) RequireId(action);
        var lease = new ElementLease(this, registration);
        elements.Add(lease);
        Bump();
        return lease;
    }

    /// <summary>Registra una acción. Un identificador repetido es un error de programación.</summary>
    public IDisposable RegisterAction(ActionRegistration registration)
    {
        RequireId(registration.Id);
        RequireId(registration.Scope);
        if (!actions.TryAdd(registration.Id, registration)) throw new InvalidOperationException($"Action '{registration.Id}' is already registered.");
        Bump();
        return new Lease(() => { if (actions.Remove(registration.Id)) Bump(); });
    }

    /// <summary>Registra una ruta. Un identificador repetido es un error de programación.</summary>
    public IDisposable RegisterRoute(RouteRegistration registration)
    {
        RequireId(registration.Id);
        if (!routes.TryAdd(registration.Id, registration)) throw new InvalidOperationException($"Route '{registration.Id}' is already registered.");
        return new Lease(() => routes.Remove(registration.Id));
    }

    /// <summary>
    /// La aplicación declara cómo rellenar un campo con un dato de demostración, identificado por una clave que ella conoce. Los
    /// componentes nunca lo ofrecen por su cuenta.
    /// </summary>
    public IDisposable RegisterSampleFill(Target target, Func<string, CancellationToken, ValueTask<ActionOutcome>> fill)
    {
        if (!sampleFills.TryAdd(target with { Instance = null }, fill)) throw new InvalidOperationException($"A sample fill for '{target.Id}' is already registered.");
        Bump();
        return new Lease(() => { if (sampleFills.Remove(target with { Instance = null })) Bump(); });
    }

    /// <summary>Relleno de demostración de un objetivo.</summary>
    public Func<string, CancellationToken, ValueTask<ActionOutcome>>? FindSampleFill(Target target) => sampleFills.GetValueOrDefault(target with { Instance = null });

    /// <summary>Activa una pantalla o diálogo hasta que se libere.</summary>
    public IDisposable EnterScope(string id)
    {
        RequireId(id);
        var scope = new ScopeLease(id);
        scopes.Add(scope);
        Bump();
        return new Lease(() => { if (scopes.Remove(scope)) Bump(); });
    }

    /// <summary>La aplicación comunica la ruta que su router ha mostrado de verdad.</summary>
    public void SetRoute(string? routeId)
    {
        if (routeId is not null) RequireId(routeId);
        if (CurrentRoute == routeId) return;
        CurrentRoute = routeId;
        Bump();
    }

    /// <summary>Acción registrada, si su pantalla está activa.</summary>
    public ActionRegistration? FindAction(string id) =>
        actions.TryGetValue(id, out var action) && ActiveScopes.Contains(action.Scope) ? action : null;

    /// <summary>Ruta registrada.</summary>
    public RouteRegistration? FindRoute(string id) => routes.GetValueOrDefault(id);

    /// <summary>Localiza un elemento montado en una pantalla activa. No aproxima por texto ni por posición.</summary>
    public ErrorCode? Resolve(Target target, out ElementRegistration? element)
    {
        element = null;
        if (!ActiveScopes.Contains(target.Scope)) return ErrorCode.TargetNotFound;
        var matches = elements.Where(e => e.Registration.Target.Scope == target.Scope && e.Registration.Target.Id == target.Id
            && (target.Instance is null || e.Registration.Target.Instance == target.Instance)).ToList();
        if (matches.Count == 0) return ErrorCode.TargetNotFound;
        if (matches.Count > 1) return ErrorCode.TargetAmbiguous;
        element = matches[0].Registration;
        return null;
    }

    /// <summary>Inscripciones de una identidad exacta, incluida la instancia. Permite cotejar el nodo antes de combinar orígenes.</summary>
    public IEnumerable<IElementHandle> Handles(Target target) =>
        elements.Where(e => e.Registration.Target == target).Select(e => e.Registration.Handle);

    /// <summary>Vuelve a leer el estado de todos los elementos. Una interacción puede mostrar u ocultar controles que no avisan por su cuenta.</summary>
    public void Refresh()
    {
        Refreshing?.Invoke();
        var (changed, appeared) = (false, false);
        foreach (var element in elements)
        {
            appeared |= element.Last is null;
            changed |= element.Observe();
        }
        if (changed) Bump();
        else if (appeared) Changed?.Invoke(); // misma revisión: quien esperaba verlo ya puede seguir
    }

    /// <summary>El elemento está montado y era visible la última vez que se leyó. No mide: se puede llamar mientras se actualiza la interfaz.</summary>
    public bool IsVisible(Target target) => Resolve(target, out var element) is null && elements.First(e => e.Registration == element).Last is { Visible: true };

    /// <summary>El elemento estaba visible y habilitado la última vez que se leyó.</summary>
    public bool IsEnabled(Target target) => Resolve(target, out var element) is null && elements.First(e => e.Registration == element).Last is { Visible: true, Enabled: true };

    /// <summary>Anota que el usuario usó un control, o que quiere seguir sin él.</summary>
    public void NotifyActivated(Target target, bool skipped = false)
    {
        if (Handles(target).Skip(1).Any()) return;
        activations.Enqueue(new UiActivation(++activated, target, skipped));
        if (activations.Count > MaxActivations) activations.Dequeue();
        Bump(); // Una activación también cambia la evidencia de la próxima observación.
        Activated?.Invoke(target);
    }

    /// <summary>Proyección segura del estado actual.</summary>
    public UiSnapshot Snapshot(string sessionId, string appVersion, string locale)
    {
        Refresh();
        var active = ActiveScopes;
        var visible = elements.Where(e => active.Contains(e.Registration.Target.Scope)).ToList();
        var unique = visible.GroupBy(e => e.Registration.Target).Where(g => g.Count() == 1).Select(g => g.Single()).ToList();
        return new UiSnapshot
        {
            SessionId = sessionId,
            AppVersion = appVersion,
            Locale = locale,
            Revision = Revision,
            RouteId = CurrentRoute,
            ActiveScopes = [.. active.Take(ProtocolLimits.MaxListItems)],
            Elements = [.. unique.Take(ProtocolLimits.MaxElements).Select(Project)],
            Capabilities = AvailableActions(),
            Activations = activations.Count > 0 ? [.. activations] : null,
            Partial = unique.Count < visible.Count || unique.Count > ProtocolLimits.MaxElements || active.Count > ProtocolLimits.MaxListItems,
        };
    }

    /// <summary>Acciones registradas en las pantallas activas.</summary>
    public IReadOnlyList<string> AvailableActions()
    {
        var active = ActiveScopes;
        return [.. actions.Values.Where(a => active.Contains(a.Scope)).Select(a => a.Id).Order(StringComparer.Ordinal).Take(ProtocolLimits.MaxListItems)];
    }

    private UiElement Project(ElementLease lease)
    {
        var r = lease.Registration;
        var state = lease.Last!.Value;
        var action = r.ActionId is { } id ? FindAction(id) : null;
        var fillable = FindSampleFill(r.Target) is not null;
        List<ElementOperation> operations = [ElementOperation.Highlight];
        if (action is not null) operations.Add(ElementOperation.Activate);
        if (fillable) operations.Add(ElementOperation.Fill);
        return new UiElement
        {
            Scope = r.Target.Scope,
            Id = r.Target.Id,
            Instance = r.Target.Instance,
            Label = UnicodeText.Valid(r.Label) ? r.Label : null,
            Role = r.Role,
            Visible = state.Visible,
            Enabled = state.Enabled,
            RevealedBy = state.Visible ? null : r.RevealedBy?.Invoke(),
            Expanded = state.Expanded,
            Selected = state.Selected,
            Required = state.Required,
            Invalid = state.Invalid,
            Operations = operations,
            Impact = action?.Impact ?? (fillable ? ActionImpact.LocalEdit : ActionImpact.Visual),
        };
    }

    private void Bump()
    {
        Revision++;
        Changed?.Invoke();
    }

    private static void RequireId(string id)
    {
        if (!ProtocolLimits.IsValidId(id)) throw new ArgumentException("Semantic ids use ASCII letters, digits, '.', '-' and '_'.", nameof(id));
    }

    private sealed class ScopeLease(string id)
    {
        public string Id { get; } = id;
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }

    private sealed class ElementLease(SemanticRegistry owner, ElementRegistration registration) : IElementLease
    {
        private bool disposed;

        /// <summary>Último estado leído, o <see langword="null"/> si aún no se ha necesitado.</summary>
        public ElementState? Last { get; private set; }

        /// <summary>Lee el estado. La primera lectura no cuenta como cambio.</summary>
        public bool Observe()
        {
            var state = Registration.State();
            var changed = Last is { } previous && previous != state;
            Last = state;
            return changed;
        }

        public ElementRegistration Registration { get; } = registration;

        public void NotifyChanged()
        {
            if (!disposed && Observe()) owner.Bump();
        }

        public void NotifyActivated()
        {
            if (!disposed) owner.NotifyActivated(Registration.Target);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            owner.elements.Remove(this);
            owner.Bump();
        }
    }
}
