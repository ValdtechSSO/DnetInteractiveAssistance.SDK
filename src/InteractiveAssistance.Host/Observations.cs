using InteractiveAssistance.Transport;
using Condition = SemaTrail.Contracts.Condition;
using Target = SemaTrail.Contracts.Target;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Host;

public sealed partial class AssistanceHost
{
    private sealed partial class Session
    {
        // Un solo lector de mensajes y un solo planificador (propio o delegado) por sesión.
        // El bloqueo nunca cubre E/S, políticas ni callbacks del consumidor.
        private readonly Lock observationGate = new();
        private long latestRevision;
        private bool canInitialize = true;

        // El lector recibe la primera pregunta bajo el bloqueo de propiedad y antes de encolarla.
        // Las siguientes preguntas y las sesiones con actividad previa usan la observación normal.
        private void AcceptInitialObservation(UiSnapshot? state)
        {
            lock (observationGate)
            {
                if (!canInitialize) return;
                canInitialize = false;
                if (state is not { Partial: false } || mode != AssistanceMode.Guided || paused ||
                    external is not null || planningActive || pending is not null || reading is not null ||
                    currentState is not null || state.SessionId != start.SessionId || state.AppVersion != start.AppVersion ||
                    state.Locale != start.Locale || state.Revision < latestRevision) return;
                latestRevision = state.Revision;
                observed = currentState = state;
            }
        }
        private UiSnapshot? currentState;
        private ObservationRead? reading;

        private sealed class ObservationRead
        {
            public UiSnapshot? Snapshot;
        }

        public void Invalidate()
        {
            lock (observationGate)
            {
                canInitialize = false;
                currentState = null;
                reading = null;
            }
        }

        private void Receive(UiSnapshot state)
        {
            observed = state;
            lock (observationGate)
            {
                latestRevision = Math.Max(latestRevision, state.Revision);
                // Una sincronización espontánea o dos respuestas sin correlación no confirman una lectura.
                if (reading is { Snapshot: null } active &&
                    pending is { Command.Action: CommandNames.GetUiState, Task.IsCompleted: false })
                    active.Snapshot = state;
                else Invalidate();
            }
        }

        // El resultado ya se correlacionó con la orden pendiente. No restaurar una observación
        // retirada mientras se esperaba al usuario, ni una revisión superada en el canal de entrada.
        private bool AcceptWaitState(UiSnapshot? previous, Consumer? owner, CommandPayload payload, CommandResult result)
        {
            if (!StateAfterWait || previous is null || result.State is not { Partial: false } state ||
                state.SessionId != start.SessionId || state.Revision != result.ObservedRevision ||
                state.Revision < previous.Revision || owner is not null && (!owner.CanDispatch || owner.CancelRequested)) return false;
            if (state.Locale != start.Locale || state.AppVersion != start.AppVersion)
            {
                owner?.Revoke("contextChanged");
                return false;
            }
            var condition = payload is SequencePayload plan ? plan.Condition : payload as Condition;
            if (condition is null || !MatchesEvent(condition, result.Result?.Event) ||
                !Confirms(condition, result.Result!.Event!, previous, state)) return false;
            lock (observationGate)
            {
                if (paused || external != owner || !ReferenceEquals(currentState, previous) || state.Revision < latestRevision) return false;
                observed = currentState = state;
                latestRevision = state.Revision;
                return true;
            }
        }

        private static bool Confirms(Condition condition, string evidence, UiSnapshot previous, UiSnapshot state)
        {
            static bool Matches(Target target, string scope, string id, string? instance) =>
                target.Scope == scope && target.Id == id && (target.Instance is null || target.Instance == instance);

            if (condition.ScopeActive is { } scope) return state.ActiveScopes.Contains(scope);
            if (condition.RouteActive is { } route) return state.RouteId == route;
            if (condition.Visible is { } visible) return state.Elements.Any(e => e.Visible && Matches(visible, e.Scope, e.Id, e.Instance));
            if (condition.Enabled is { } enabled) return state.Elements.Any(e => e.Enabled && Matches(enabled, e.Scope, e.Id, e.Instance));
            if (evidence == "gone") return !state.Elements.Any(e => Matches(condition.AnyActivated![0], e.Scope, e.Id, e.Instance));

            // No basta con la revisión de la pantalla. La activación debe ser nueva y del control esperado.
            var floor = previous.Activations?.LastOrDefault()?.Sequence ?? 0;
            return state.Activations?.Any(a => a.Sequence > floor &&
                (condition.Activated is { } target && Matches(target, a.Target.Scope, a.Target.Id, a.Target.Instance)
                || condition.AnyActivated?.Any(t => Matches(t, a.Target.Scope, a.Target.Id, a.Target.Instance)) == true)) == true;
        }

        private void Advance(long revision)
        {
            lock (observationGate) latestRevision = Math.Max(latestRevision, revision);
        }

        public bool IsCurrent(UiSnapshot state, Consumer? owner, bool allowEarlyClick = false)
        {
            lock (observationGate)
                return !paused && external == owner && ReferenceEquals(currentState, state) && (allowEarlyClick || state.Revision >= latestRevision);
        }

        private async Task<UiSnapshot?> ObserveAsync(CancellationToken ct, Consumer? owner = null)
        {
            ct.ThrowIfCancellationRequested();
            if (owner is not null && (!owner.CanDispatch || owner.CancelRequested)) return null;
            ObservationRead read;
            lock (observationGate)
            {
                if (paused || external != owner) return null;
                if (currentState is { Partial: false } cached && cached.Revision >= latestRevision) return cached;
                currentState = null;
                canInitialize = false;
                reading = read = new();
            }
            var result = await SendAsync(CommandNames.GetUiState, null, new EmptyPayload(), null, ct, owner: owner);
            lock (observationGate)
            {
                if (reading != read) return null; // pausa, cambio de propietario o resincronización durante la lectura
                reading = null;
                if (read.Snapshot is not { } state || result.Status != CommandStatus.Succeeded) return null;
                if (state.AppVersion != start.AppVersion) throw new ProtocolViolationException(ErrorCode.VersionMismatch);
                if (paused || external != owner || state.Locale != start.Locale) return null;
                // El acceso delegado puede repetir una lectura atrasada una vez. Nunca se conserva para otra decisión.
                if (state.Revision < latestRevision) return owner is null ? null : state;
                currentState = state;
                return state;
            }
        }
    }
}
