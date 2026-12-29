using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;

namespace InteractiveAssistance.Core;

/// <summary>Estado de la sesión en el cliente.</summary>
public enum SessionState
{
    /// <summary>Sin sesión.</summary>
    Idle,
    /// <summary>Esperando al host.</summary>
    Connecting,
    /// <summary>Lista para un comando.</summary>
    Ready,
    /// <summary>Ejecutando.</summary>
    Executing,
    /// <summary>Esperando una acción del usuario.</summary>
    WaitingForUser,
    /// <summary>En pausa; no acepta comandos.</summary>
    Paused,
    /// <summary>Terminó con normalidad.</summary>
    Completed,
    /// <summary>La detuvo el usuario.</summary>
    Cancelled,
    /// <summary>Terminó por un error.</summary>
    Failed,
}

/// <summary>
/// Único motor de comandos. Valida en un orden fijo (duplicado, sesión, secuencia, datos, revisión, modo y objetivo), ejecuta un
/// comando a la vez y solo declara éxito con un resultado observado.
/// </summary>
public sealed partial class SessionEngine(SemanticRegistry registry, IAssistanceVisuals visuals, TimeProvider time)
{
    private const int DedupeWindow = 256;

    private readonly Dictionary<string, (AgentCommand Command, CommandResult Result)> completed = new(StringComparer.Ordinal);
    private readonly Queue<string> completedOrder = new();
    private CancellationTokenSource? inFlight;
    private string? inFlightId;
    private ErrorCode cancelReason;
    private long lastSequence;
    private bool stateAfterWait;
    private bool capturing;
    private bool captureInterrupted;

    /// <summary>Las páginas observadas por DOM reciben el clic antes que la aplicación.</summary>
    public bool WaitForPageUpdate { get; init; }
    // Incluye lo que la persona hizo entre el resaltado y la espera, también si se adelantó a otro paso admitido.
    private Target? pointedAt;
    private long activationFloor;
    private string sessionId = "";
    private string appVersion = "";
    private string locale = "";

    /// <summary>Estado actual.</summary>
    public SessionState State { get; private set; }
    /// <summary>Modo concedido por el host.</summary>
    public AssistanceMode Mode { get; private set; }
    /// <summary>Cambió <see cref="State"/>.</summary>
    public event Action? StateChanged;
    /// <summary>La sesión ha terminado y no acepta más comandos.</summary>
    public bool IsTerminal => State is SessionState.Completed or SessionState.Cancelled or SessionState.Failed;

    /// <summary>Empieza a conectar. Reutilizar el motor descarta todo lo de la sesión anterior.</summary>
    public void Connect(string newSessionId, string newAppVersion, string newLocale)
    {
        if (State is not SessionState.Idle && !IsTerminal) throw new InvalidOperationException("A session is already active.");
        (sessionId, appVersion, locale) = (newSessionId, newAppVersion, newLocale);
        completed.Clear();
        completedOrder.Clear();
        lastSequence = 0;
        pointedAt = null;
        Set(SessionState.Connecting);
    }

    /// <summary>El host aceptó la sesión.</summary>
    public void Ready(AssistanceMode mode) => Ready(mode, false);

    /// <summary>Activa las observaciones posteriores a una espera solo cuando ambos extremos las han negociado.</summary>
    public void Ready(AssistanceMode mode, bool stateAfterWait)
    {
        if (State != SessionState.Connecting) throw new InvalidOperationException("The session is not connecting.");
        Mode = mode;
        this.stateAfterWait = stateAfterWait && mode == AssistanceMode.Guided;
        Set(SessionState.Ready);
    }

    /// <summary>Snapshot de la sesión actual.</summary>
    public UiSnapshot Snapshot() => registry.Snapshot(sessionId, appVersion, locale);

    /// <summary>Pausa y cancela el comando en vuelo.</summary>
    public bool Pause()
    {
        if (State is not (SessionState.Ready or SessionState.Executing or SessionState.WaitingForUser)) return false;
        if (capturing) captureInterrupted = true;
        if (sequenceId is not null) sequenceCancelled = true;
        InterruptPlayback();
        Set(SessionState.Paused);
        CancelInFlight(ErrorCode.UserInterrupted);
        visuals.Clear();
        return true;
    }

    /// <summary>Reanuda. El agente debe observar de nuevo antes de continuar.</summary>
    public bool Resume()
    {
        if (State != SessionState.Paused) return false;
        Set(SessionState.Ready);
        return true;
    }

    /// <summary>Cancela el comando indicado, o el que esté en vuelo.</summary>
    public bool Cancel(string? commandId = null)
    {
        if (commandId is null || commandId == spokenCommand || commandId == inFlightId) InterruptPlayback();
        // Una cancelación global retira también el resaltado persistente de un comando ya terminado.
        if (commandId is null)
        {
            pointedAt = null;
            visuals.Clear();
        }
        if (capturing && (commandId is null || commandId == inFlightId))
        {
            captureInterrupted = true;
            return true;
        }
        if (sequenceId is not null && (commandId is null || sequenceId == commandId))
        {
            sequenceCancelled = true;
            CancelInFlight(ErrorCode.UserInterrupted);
            return true;
        }
        if (inFlight is null || (commandId is not null && commandId != inFlightId)) return false;
        CancelInFlight(ErrorCode.UserInterrupted);
        return true;
    }

    /// <summary>El usuario da por hecho lo que se le está señalando, por ejemplo porque el campo ya estaba relleno.</summary>
    public bool SkipPointed()
    {
        if (State != SessionState.WaitingForUser || pointedAt is not { } current) return false;
        registry.NotifyActivated(current, skipped: true);
        return true;
    }

    /// <summary>
    /// Interacción inesperada del usuario. En demostración pausa; en modo guiado el usuario tiene el control y no cambia nada.
    /// </summary>
    public bool UserIntervened() => Mode == AssistanceMode.Demonstration && State == SessionState.Executing && Pause();

    /// <summary>Termina la sesión y libera la capa visual.</summary>
    public void End(SessionState final, ErrorCode reason = ErrorCode.UserInterrupted)
    {
        if (final is not (SessionState.Completed or SessionState.Cancelled or SessionState.Failed)) throw new ArgumentOutOfRangeException(nameof(final));
        if (State == SessionState.Idle || IsTerminal) return;
        InterruptPlayback();
        Set(final);
        CancelInFlight(reason);
        visuals.Clear();
    }

    /// <summary>Valida y ejecuta un comando. Nunca lanza por el contenido del comando ni por un fallo de la aplicación.</summary>
    public async Task<CommandResult> ExecuteAsync(AgentCommand command)
    {
        // Un reenvío idéntico recibe el resultado guardado; el mismo id con otro contenido es un conflicto.
        if (completed.TryGetValue(command.CommandId, out var previous))
            return SameCommand(previous.Command, command) ? previous.Result : Reject(command, ErrorCode.SequenceConflict);
        if (IsTerminal || State is SessionState.Idle or SessionState.Connecting || command.SessionId != sessionId) return Reject(command, ErrorCode.SessionExpired);
        if (State == SessionState.Paused) return Reject(command, ErrorCode.UserInterrupted);
        if (capturing || sequenceId is not null || inFlight is not null || command.Sequence <= lastSequence) return Reject(command, ErrorCode.SequenceConflict);
        lastSequence = command.Sequence;
        if (command.Action is not (CommandNames.GetUiState or CommandNames.MoveCursor or CommandNames.WaitForUser)) InterruptPlayback();

        var result = await RunAsync(command);
        if (result.Status != CommandStatus.Succeeded || command.Action is CommandNames.WaitForUser or CommandNames.ExecuteSequence)
            InterruptPlayback();
        // Guardar junto al resultado original. Un reenvío nunca observa una pantalla posterior.
        if (stateAfterWait && State == SessionState.Ready && result.Status == CommandStatus.Succeeded &&
            command.Action is CommandNames.WaitForUser or CommandNames.ExecuteSequence)
        {
            (capturing, captureInterrupted, inFlightId) = (true, false, command.CommandId);
            try
            {
                // La captura DOM precede al manejador. Un botón o enlace puede abrir otra
                // pantalla y disparar una carga. No retrasar los saltos ni la escritura.
                if (WaitForPageUpdate && result.Result?.Event == "activated" &&
                    registry.LastActivation is { Skipped: false } activation)
                {
                    registry.Resolve(activation.Target, out var used);
                    if (used?.Role is not (ElementRole.TextBox or ElementRole.ComboBox))
                        await AwaitPageChangeAsync();
                    else
                        await Task.Yield();
                }
                if (IsTerminal || command.SessionId != sessionId) return result;
                if (!captureInterrupted)
                {
                    var state = Snapshot();
                    if (!captureInterrupted && !state.Partial && state.Revision == registry.Revision &&
                        state.Revision >= result.ObservedRevision && State == SessionState.Ready && command.SessionId == sessionId)
                        result = result with { State = state, ObservedRevision = state.Revision };
                }
            }
            catch (Exception)
            {
                // El observador de la aplicación puede fallar. La espera ya se completó.
                // El controlador conserva su vía de lectura explícita.
            }
            finally { (capturing, inFlightId) = (false, null); }
        }
        completed[command.CommandId] = (command, result);
        completedOrder.Enqueue(command.CommandId);
        if (completedOrder.Count > DedupeWindow) completed.Remove(completedOrder.Dequeue());
        return result;
    }

    // Una revisión semántica puede llegar antes del límite de recuperación. No leer
    // dentro del evento Changed, ya que el registro puede seguir actualizándose.
    private async Task AwaitPageChangeAsync()
    {
        var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Un botón deshabilitado durante el guardado aún no acredita otro contexto.
        var route = registry.CurrentRoute;
        var scopes = registry.ActiveScopes;
        void OnChange()
        {
            if (registry.CurrentRoute != route || !registry.ActiveScopes.SequenceEqual(scopes))
                changed.TrySetResult(true);
        }
        registry.Changed += OnChange;
        try
        {
            using var timeout = time.CreateTimer(_ => changed.TrySetResult(false), null,
                TimeSpan.FromMilliseconds(48), Timeout.InfiniteTimeSpan);
            await changed.Task;
        }
        finally { registry.Changed -= OnChange; }
    }

    private async Task<CommandResult> RunAsync(AgentCommand command, SequencePayload? group = null, long floor = 0)
    {
        if (!SemaTrailJson.TryGetPayload(command, out var payload)) return Reject(command, ErrorCode.InvalidMessage);
        if (payload is SequencePayload sequence) return await RunSequenceAsync(command, sequence);
        // Consultar o parar es válido precisamente cuando la revisión está obsoleta. Esperar tampoco la exige: no actúa sobre nada y
        // el propio clic que se espera puede haberla cambiado.
        if (command.Action is not (CommandNames.GetUiState or CommandNames.GetAvailableActions or CommandNames.Stop or CommandNames.WaitForUser))
        {
            // Puede haber cambiado un control sin evento entre la observación y el efecto.
            if (command.ExpectedRevision == registry.Revision) registry.Refresh();
            if (command.ExpectedRevision != registry.Revision) return Reject(command, ErrorCode.StaleState);
        }

        ElementRegistration? element = null;
        if (command.Target is { } target && registry.Resolve(target, out element) is { } unresolved) return Reject(command, unresolved);

        ActionRegistration? action = null;
        RouteRegistration? route = null;
        var impact = ActionImpact.Visual;
        switch (payload)
        {
            case NavigatePayload p:
                (route, impact) = (registry.FindRoute(p.RouteId), ActionImpact.Navigation);
                break;
            case InvokeActionPayload p:
                action = registry.FindAction(p.ActionId);
                break;
            case FillFieldPayload:
                impact = ActionImpact.LocalEdit;
                break;
            case EmptyPayload when command.Action == CommandNames.Activate:
                action = element!.ActionId is { } id ? registry.FindAction(id) : null;
                break;
        }
        if (action is not null) impact = action.Impact;
        // El modo se comprueba antes que la existencia: en modo guiado no se revela qué acciones hay.
        if (ModePolicy.Evaluate(Mode, command.Action, impact) is { } denied) return Reject(command, denied);
        if ((payload is NavigatePayload && route is null) || (command.Action is CommandNames.InvokeAction or CommandNames.Activate && action is null)
            || (payload is FillFieldPayload && registry.FindSampleFill(command.Target!) is null)) return Reject(command, ErrorCode.ActionNotRegistered);

        if (element is not null)
        {
            var state = element.State();
            // Se puede señalar un control oculto por el scroll o deshabilitado, pero no actuar sobre él.
            if (ModePolicy.IsOperational(command.Action))
            {
                if (!state.Visible) return Reject(command, ErrorCode.TargetNotVisible);
                if (!state.Enabled) return Reject(command, ErrorCode.TargetDisabled);
            }
        }

        // Sin Dispose: llegaría en mitad de la propia cancelación, y la espera que aún no se hubiera enterado seguiría viva para siempre.
        var cancellation = new CancellationTokenSource();
        using var timer = time.CreateTimer(_ => CancelInFlight(ErrorCode.Timeout, cancellation), null, TimeSpan.FromMilliseconds(command.TimeoutMs), Timeout.InfiniteTimeSpan);
        (inFlight, inFlightId) = (cancellation, command.CommandId);
        Set(payload is Condition ? SessionState.WaitingForUser : SessionState.Executing);

        // Si el elemento se desmonta o lo sustituye otro, el comando deja de tener sentido.
        void AbortIfUnmounted()
        {
            if (group is not null && EarlyActivation(group, floor)) return;
            if (registry.Resolve(command.Target!, out var current) is not null || !ReferenceEquals(current, element)) CancelInFlight(ErrorCode.TargetNotFound, cancellation);
        }
        // Una acción puede cerrar legítimamente su propio diálogo, así que solo se vigila durante los efectos visuales.
        var watch = element is not null && !ModePolicy.IsOperational(command.Action);
        if (watch) registry.Changed += AbortIfUnmounted;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            return await DispatchAsync(command, payload, element, action, route, cancellation.Token).AsTask().WaitAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Una escritura ya iniciada pudo llegar al servidor: cancelar no la revierte.
            if (impact is ActionImpact.BusinessWrite) return Result(command, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown);
            return Result(command, cancelReason == ErrorCode.Timeout ? CommandStatus.TimedOut : cancelReason == ErrorCode.TargetNotFound ? CommandStatus.Failed : CommandStatus.Cancelled, cancelReason);
        }
        catch (Exception)
        {
            // Los detalles no salen de la aplicación.
            return impact is ActionImpact.BusinessWrite
                ? Result(command, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown) : Result(command, CommandStatus.Failed, ErrorCode.ActionFailed);
        }
        finally
        {
            if (watch) registry.Changed -= AbortIfUnmounted;
            (inFlight, inFlightId) = (null, null);
            if (sequenceId is null && State is (SessionState.Executing or SessionState.WaitingForUser)) Set(SessionState.Ready);
        }
    }

    private async ValueTask<CommandResult> DispatchAsync(AgentCommand command, CommandPayload payload, ElementRegistration? element,
        ActionRegistration? action, RouteRegistration? route, CancellationToken ct)
    {
        switch (payload)
        {
            case VisualPayload p:
            {
                if (command.Action == CommandNames.MoveCursor && sequenceId is null) ContinueMovement(command, element!);
                if (command.Action == CommandNames.Highlight) (pointedAt, activationFloor) = (command.Target, registry.ActivationSequence);
                var duration = TimeSpan.FromMilliseconds(p.DurationMs);
                var visible = command.Action == CommandNames.Highlight
                    ? await visuals.HighlightAsync(element!.Handle, duration, ct)
                    : sequenceId is not null && visuals is ISequenceVisuals immediate
                        ? await immediate.StartCursorAsync(element!.Handle, duration, ct)
                        : await visuals.MoveCursorAsync(element!.Handle, duration, ct);
                return visible ? Result(command, CommandStatus.Succeeded, null, new ResultData { TargetVisible = true }) : Result(command, CommandStatus.Failed, ErrorCode.TargetNotVisible);
            }
            case ExplainPayload p:
                await visuals.ExplainAsync(p.Text, element?.Handle, ct);
                if (!ct.IsCancellationRequested) Presented(command, element, p.Text);
                return Result(command, CommandStatus.Succeeded, null);
            case Condition p:
            {
                var observed = await WaitAsync(p, ct);
                ct.ThrowIfCancellationRequested(); // caducó: lo señalado ahora es de otro comando
                activationFloor = registry.ActivationSequence;
                visuals.Clear(); // el paso terminó: lo señalado ya no es lo que hay que hacer
                return Result(command, CommandStatus.Succeeded, null, new ResultData { Event = observed, RouteId = registry.CurrentRoute });
            }
            case NavigatePayload p:
                route!.Navigate();
                await UntilAsync(() => registry.CurrentRoute == p.RouteId, ct);
                return Result(command, CommandStatus.Succeeded, null, new ResultData { RouteId = p.RouteId });
            case FillFieldPayload p:
                return Outcome(command, await registry.FindSampleFill(command.Target!)!(p.SampleKey, ct));
        }
        switch (command.Action)
        {
            case CommandNames.GetAvailableActions:
                return Result(command, CommandStatus.Succeeded, null, new ResultData { Actions = registry.AvailableActions() });
            case CommandNames.Activate or CommandNames.InvokeAction:
                return Outcome(command, await action!.Handler(ct));
            default:
                // GetUiState y Stop: el cliente envía el snapshot o cierra la sesión después de este resultado.
                return Result(command, CommandStatus.Succeeded, null);
        }
    }

    private async Task<string> WaitAsync(Condition condition, CancellationToken ct)
    {
        if (condition.Activated is { } target)
        {
            if (pointedAt is not null && Matches(target, pointedAt) &&
                registry.ActivatedAfter(activationFloor, t => Matches(target, t))) return "activated";
            var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnActivated(Target t)
            {
                if (Matches(target, t)) activated.TrySetResult();
            }
            // La activación se notifica antes de que la aplicación reaccione; si el control desaparece sin ella, ya no puede llegar.
            void OnChanged()
            {
                if (!activated.Task.IsCompleted && !ct.IsCancellationRequested && registry.Resolve(target, out _) == ErrorCode.TargetNotFound) CancelInFlight(ErrorCode.TargetNotFound);
            }
            registry.Activated += OnActivated;
            registry.Changed += OnChanged;
            try
            {
                OnChanged();
                await activated.Task.WaitAsync(ct);
            }
            finally
            {
                registry.Activated -= OnActivated;
                registry.Changed -= OnChanged;
            }
            return "activated";
        }
        if (condition.AnyActivated is { } any)
        {
            if (pointedAt is not null && any.Any(t => Matches(t, pointedAt)) &&
                registry.ActivatedAfter(activationFloor, actual => any.Any(wanted => Matches(wanted, actual)))) return "activated";
            var used = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnUsed(Target t) { if (any.Any(wanted => Matches(wanted, t))) used.TrySetResult("activated"); }
            // El usuario pudo cerrar la pantalla: no es un fallo, hay que volver a mirar.
            void OnGone() { if (registry.Resolve(any[0], out _) == ErrorCode.TargetNotFound) used.TrySetResult("gone"); }
            registry.Activated += OnUsed;
            registry.Changed += OnGone;
            try
            {
                OnGone();
                return await used.Task.WaitAsync(ct);
            }
            finally
            {
                registry.Activated -= OnUsed;
                registry.Changed -= OnGone;
            }
        }
        if (condition.Enabled is { } blocked)
        {
            registry.Refresh();
            await UntilAsync(() => registry.IsEnabled(blocked) || registry.Resolve(blocked, out _) == ErrorCode.TargetNotFound, ct);
            return "enabled";
        }
        if (condition.Visible is { } hidden)
        {
            registry.Refresh();
            await UntilAsync(() => registry.IsVisible(hidden), ct);
            return "visible";
        }
        if (condition.ScopeActive is { } scope)
        {
            await UntilAsync(() => registry.ActiveScopes.Contains(scope), ct);
            return "scopeActive";
        }
        await UntilAsync(() => registry.CurrentRoute == condition.RouteActive, ct);
        return "routeActive";
    }

    private static bool Matches(Target wanted, Target actual) =>
        wanted.Scope == actual.Scope && wanted.Id == actual.Id && (wanted.Instance is null || wanted.Instance == actual.Instance);

    private async Task UntilAsync(Func<bool> condition, CancellationToken ct)
    {
        if (condition()) return;
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() { if (ct.IsCancellationRequested || condition()) met.TrySetResult(); }
        registry.Changed += Check;
        try { await met.Task.WaitAsync(ct); }
        finally { registry.Changed -= Check; }
    }

    private void CancelInFlight(ErrorCode reason, CancellationTokenSource? expected = null)
    {
        if (inFlight is not { IsCancellationRequested: false } current || (expected is not null && !ReferenceEquals(expected, current))) return;
        cancelReason = reason;
        current.Cancel();
    }

    private static bool SameCommand(AgentCommand a, AgentCommand b) => SemaTrailJson.Serialize(a) == SemaTrailJson.Serialize(b);

    private CommandResult Outcome(AgentCommand command, ActionOutcome outcome) => outcome switch
    {
        ActionOutcome.Succeeded => Result(command, CommandStatus.Succeeded, null),
        ActionOutcome.Failed => Result(command, CommandStatus.Failed, ErrorCode.ActionFailed),
        _ => Result(command, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown),
    };

    private CommandResult Reject(AgentCommand command, ErrorCode error) => Result(command, CommandStatus.Rejected, error);

    private CommandResult Result(AgentCommand command, CommandStatus status, ErrorCode? error, ResultData? data = null) => new()
    {
        SessionId = command.SessionId, CommandId = command.CommandId, Sequence = command.Sequence, Status = status, Error = error,
        ObservedRevision = registry.Revision, Result = data,
    };

    private void Set(SessionState next)
    {
        if (State == next) return;
        State = next;
        StateChanged?.Invoke();
    }
}
