using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Threading.Channels;
using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using InteractiveAssistance.Transport;

namespace InteractiveAssistance.Host;

/// <summary>Límites de una sesión. Evitan bucles y acotan el coste de un modelo.</summary>
public sealed record HostLimits
{
    /// <summary>Decisiones por objetivo.</summary>
    public int MaxDecisions { get; init; } = 80;
    /// <summary>Comandos sin éxito por objetivo. No se reinicia con los éxitos: señalar otra vez no es avanzar.</summary>
    public int MaxFailures { get; init; } = 3;
    /// <summary>Textos del usuario que se interpretan por sesión. Acota el gasto de un modelo.</summary>
    public int MaxQuestions { get; init; } = 60;
    /// <summary>Plazo de un comando normal.</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Plazo para que el usuario complete un paso.</summary>
    public TimeSpan UserTimeout { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Margen para que llegue un resultado tras el plazo del cliente.</summary>
    public TimeSpan ResultGrace { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Duración máxima de la sesión.</summary>
    public TimeSpan MaxSession { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>Sesión abierta, para consultas de solo lectura.</summary>
/// <param name="AppId">Aplicación.</param>
/// <param name="AppVersion">Build exacto.</param>
/// <param name="Snapshot">Última observación de la interfaz, si ya hubo alguna.</param>
public sealed record ActiveSession(string AppId, string AppVersion, UiSnapshot? Snapshot)
{
    /// <summary>Idioma de la sesión, disponible incluso antes de la primera observación.</summary>
    public string? Locale { get; init; }
}

/// <summary>Atiende sesiones: el agente propone, la política decide y el cliente ejecuta y observa.</summary>
public sealed partial class AssistanceHost
{
    private readonly IAssistanceAgent agent;
    private readonly IProductKnowledgeProvider knowledge;
    private readonly IIntentInterpreter interpreter;
    private readonly IAssistancePolicy policy;
    private readonly HostLimits limits;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private readonly List<Session> sessions = [];

    /// <summary>Crea el host. Es seguro compartirlo entre sesiones: cada una guarda su propio estado.</summary>
    public AssistanceHost(IAssistanceAgent agent, IProductKnowledgeProvider knowledge, IIntentInterpreter interpreter, IAssistancePolicy policy, HostLimits limits, TimeProvider time) =>
        (this.agent, this.knowledge, this.interpreter, this.policy, this.limits, this.time) = (agent, knowledge, interpreter, policy, limits, time);

    /// <summary>Sesión más reciente de ese usuario en ese tenant, o <see langword="null"/>. Si tiene varias pestañas, la última que abrió.</summary>
    public ActiveSession? FindSession(AuthorizedSession identity)
    {
        lock (gate) return sessions.FindLast(s => s.BelongsTo(identity))?.Describe();
    }

    /// <summary>Atiende un canal ya autenticado hasta que se cierre. La identidad no puede cambiar durante la sesión.</summary>
    public Task RunAsync(IMessageChannel channel, AuthorizedSession identity, CancellationToken cancellationToken = default) =>
        RunSessionAsync(channel, identity, null, cancellationToken);

    private async Task RunSessionAsync(IMessageChannel channel, AuthorizedSession identity, SemaTrailSurface? surface, CancellationToken cancellationToken)
    {
        await using (channel)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var expiry = time.CreateTimer(_ => lifetime.Cancel(), null, limits.MaxSession, Timeout.InfiniteTimeSpan);
            var session = new Session(this, channel, identity, surface);
            try { await session.RunAsync(lifetime.Token); }
            catch (ProtocolViolationException e) { await session.CloseAsync(e.Error); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { await session.CloseAsync(ErrorCode.SessionExpired); }
            catch (Exception e) when (e is IOException or System.Net.WebSockets.WebSocketException) { }
        }
    }

    private sealed partial class Session(AssistanceHost host, IMessageChannel channel, AuthorizedSession identity, SemaTrailSurface? surface)
    {
        private readonly HostLimits limits = host.limits;
        private readonly Channel<string> questions = Channel.CreateBounded<string>(8);
        private readonly SemaphoreSlim resumed = new(0, 1);
        private readonly List<StepOutcome> history = [];
        private SessionStart start = null!;
        private GuideEdition? edition;
        private bool English => GuideText.English(start.Locale);
        private IProductKnowledgeProvider Knowledge => edition?.Knowledge ?? host.knowledge;
        private IIntentInterpreter Interpreter => edition?.Interpreter ?? host.interpreter;
        private ValueTask<bool> HasCatalogAsync(CancellationToken ct) =>
            surface?.Publication is not null && edition is null ? new(false) :
                Knowledge.IsAvailableAsync(start.AppId, start.AppVersion, ct);
        private AssistanceMode mode;
        private bool StateAfterWait => mode == AssistanceMode.Guided && start.StateAfterWait == true;
        public bool Sequences => mode == AssistanceMode.Guided && start.Sequences == true;
        private volatile bool paused;
        private volatile UiSnapshot? observed;
        private sealed class PendingCommand(AgentCommand command)
            : TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            public AgentCommand Command { get; } = command;
        }

        private volatile PendingCommand? pending;
        private long sequence;
        private int interpreted;
        private IReadOnlyList<string> options = [];

        public bool BelongsTo(AuthorizedSession other) => identity.UserId == other.UserId && identity.TenantId == other.TenantId;

        public ActiveSession Describe() => new(start.AppId, start.AppVersion, observed) { Locale = start.Locale };

        public async Task RunAsync(CancellationToken ct)
        {
            await using var messages = channel.ReadAllAsync(ct).GetAsyncEnumerator(ct);
            if (!await messages.MoveNextAsync()) return;
            if (messages.Current is not SessionStart first) throw new ProtocolViolationException(ErrorCode.InvalidMessage);
            start = first;
            // Una demostración sin aislamiento certificado se degrada a guía en lugar de confiar en el cliente.
            mode = first.RequestedMode == AssistanceMode.Demonstration && identity.DemonstrationAllowed ? AssistanceMode.Demonstration : AssistanceMode.Guided;
            if (mode == AssistanceMode.Guided && surface?.Publication is { } publication)
                edition = await publication.SelectAsync(identity, start, ct);
            await using var reservation = edition?.Reservation;
            var ready = new SessionReady
            {
                SessionId = start.SessionId, Mode = mode, StateOnQuestion = mode == AssistanceMode.Guided ? true : null,
                StateAfterWait = StateAfterWait ? true : null,
                Commands = [.. CommandNames.All.Where(c => c == CommandNames.ExecuteSequence ? Sequences : mode == AssistanceMode.Demonstration || !ModePolicy.IsOperational(c))],
                KnowledgeAvailable = await HasCatalogAsync(ct),
            };

            // Una petición HTTPS puede llegar en cuanto el navegador recibe sessionReady,
            // incluso antes de que SendAsync devuelva el control. No adelantar el acceso externo.
            if (surface is not null && mode == AssistanceMode.Guided && (surface.Publication is null || edition is not null))
                surface.Guided = new(identity.UserId, identity.TenantId, start.AppId, start.AppVersion, start.Locale, ct,
                    edition, identity.Capabilities.ToHashSet(StringComparer.Ordinal));
            try { await channel.SendAsync(ready, ct); }
            catch
            {
                if (surface is not null) surface.Guided = null;
                throw;
            }

            using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var planning = PlanAsync(ended.Token);
            lock (host.gate) host.sessions.Add(this);
            try
            {
                while (await messages.MoveNextAsync())
                {
                    var message = messages.Current;
                    if (message.SessionId != start.SessionId) throw new ProtocolViolationException(ErrorCode.SessionExpired);
                    switch (message)
                    {
                        case UiSnapshot m:
                            if (m.AppVersion != start.AppVersion || m.Locale != start.Locale)
                            {
                                if (surface is not null) surface.Guided = null;
                                external?.Revoke("contextChanged");
                            }
                            Receive(m);
                            break;
                        case StateChanged m:
                            Advance(m.Revision);
                            external?.Notify(m);
                            break;
                        case CommandResult m:
                            if (pending is { Task.IsCompleted: false } active &&
                                m.CommandId == active.Command.CommandId && m.Sequence == active.Command.Sequence)
                            {
                                Advance(m.ObservedRevision);
                                active.TrySetResult(m);
                            }
                            break;
                        case UserMessage m:
                            surface?.ClearExplanation();
                            if (!GuideText.Valid(m.Text)) throw new ProtocolViolationException(ErrorCode.InvalidMessage);
                            // Una pregunta interrumpe la espera en curso; el plan se recalcula después de responder.
                            bool queued;
                            lock (host.gate)
                            {
                                AcceptInitialObservation(m.State);
                                queued = questions.Writer.TryWrite(m.Text);
                                if (queued) planningActive = true;
                                external?.Revoke("revoked");
                            }
                            if (queued && pending is { Task.IsCompleted: false } waiting)
                                await channel.SendAsync(new Cancel { SessionId = start.SessionId, CommandId = waiting.Command.CommandId }, ct);
                            break;
                        case Pause or UserIntervention:
                            surface?.ClearExplanation();
                            if (message is UserIntervention intervention) Advance(intervention.Revision);
                            lock (host.gate) { paused = true; Invalidate(); external?.Notify(message); }
                            break;
                        case Resume:
                            lock (host.gate) { Invalidate(); paused = false; external?.Notify(message); }
                            if (resumed.CurrentCount == 0) resumed.Release();
                            break;
                        case SessionEnd: return;
                        case SessionStart: throw new ProtocolViolationException(ErrorCode.InvalidMessage);
                    }
                }
            }
            finally
            {
                lock (host.gate)
                {
                    if (surface is not null) surface.Guided = null;
                    host.sessions.Remove(this);
                    external?.Revoke("disconnected");
                }
                await ended.CancelAsync();
                pending?.TrySetCanceled(CancellationToken.None);
                try { await planning; }
                catch (OperationCanceledException) { }
            }
        }

        public async ValueTask CloseAsync(ErrorCode error)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await channel.SendAsync(new SessionEnd { SessionId = start?.SessionId ?? "s_none", Error = error }, limit.Token); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ChannelClosedException or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { }
        }

        private async Task PlanAsync(CancellationToken ct)
        {
            string? carried = null;
            while (true)
            {
                var goal = carried ?? await questions.Reader.ReadAsync(ct);
                if (external is { } owner) await owner.Released.WaitAsync(ct);
                carried = await PursueAsync(goal, ct);
                lock (host.gate) planningActive = carried is not null || questions.Reader.Count > 0;
            }
        }

        /// <summary>Persigue un objetivo hasta concluir. Devuelve el objetivo nuevo si el usuario cambió de idea.</summary>
        private async Task<string?> PursueAsync(string goal, CancellationToken ct)
        {
            history.Clear();
            // Sin catálogo de este build no hay nada que entender: pedir otras palabras solo haría perder el tiempo al usuario.
            if (!await HasCatalogAsync(ct))
            {
                if (await ObserveAsync(ct) is { } current)
                    await SayAsync(English ? "Help for this version is unavailable. Reload the page or contact your administrator." : "No tengo la ayuda de esta versión de la aplicación. Recarga la página y, si sigue igual, avisa a quien la administra.", current, ct);
                return null;
            }
            var intent = await InterpretAsync(goal, null, ct);
            string? question = null;
            Intent? questionIntent = null;
            var failures = 0;
            long? before = null;
            for (var i = 0; i < limits.MaxDecisions; i++)
            {
                while (paused) await resumed.WaitAsync(ct);
                if (question is null && questions.Reader.TryRead(out question)) questionIntent = await InterpretAsync(question, intent.Kind == IntentKind.Feature ? intent.Features[0] : null, ct);
                if (await ObserveAsync(ct) is not { } state)
                {
                    if (paused) continue;
                    if (++failures >= limits.MaxFailures) return null;
                    continue;
                }

                before ??= state.Activations is { Count: > 0 } earlier ? earlier[^1].Sequence : 0;
                var decision = await host.agent.NextAsync(new AssistanceContext
                {
                    Goal = goal, Mode = mode, Sequences = Sequences && !state.Partial, Snapshot = state, Intent = intent, PendingQuestion = question, PendingIntent = questionIntent, History = [.. history], ActivationsBefore = before.Value,
                }, ct);
                var explanation = decision switch
                {
                    AskDecision ask => ask.Text,
                    AnswerDecision answer => answer.Text,
                    ConcludeDecision conclusion => conclusion.Text,
                    ProposeDecision { Payload: ExplainPayload explain } => explain.Text,
                    ProposeDecision { Payload: SequencePayload sequence } => sequence.Text,
                    _ => null
                };
                if (explanation is not null && !GuideText.Valid(explanation))
                    decision = new ConcludeDecision(GuideText.Unavailable(start.Locale), false);
                switch (decision)
                {
                    case AskDecision d:
                        if ((await ExplainAsync(d.Text, state, ct)).Error == ErrorCode.StaleState) continue;
                        options = d.Options ?? [];
                        return null;
                    case ConcludeDecision d:
                        var closing = d.GoalReached && intent is { Kind: IntentKind.Feature, Features.Count: 1 } &&
                            intent.Features[0].Closing == d.Text ? new GuideOrigin(intent.Features[0], null) : null;
                        if ((await SendAsync(CommandNames.Explain, null, new ExplainPayload { Text = d.Text }, state, ct, origin: closing)).Error == ErrorCode.StaleState) continue;
                        return null;
                    case AnswerDecision d:
                        if (question is null) return null; // el agente responde a algo que nadie preguntó
                        if ((await ExplainAsync(d.Text, state, ct)).Status != CommandStatus.Succeeded) continue;
                        question = null;
                        // La respuesta corta el paso en curso, aunque no llegara a interrumpir una espera: se vuelve a señalar.
                        history.Add(new StepOutcome(CommandNames.Explain, null, null, CommandStatus.Succeeded, null));
                        continue;
                    case ChangeGoalDecision when question is not null: return question;
                    case ProposeDecision d:
                    {
                        var origin = d.StepId is not null && intent is { Kind: IntentKind.Feature, Features.Count: 1 }
                            ? new GuideOrigin(intent.Features[0], d.StepId) : null;
                        var result = await SendAsync(d.Action, d.Target, d.Payload, state, ct, d.Timeout, origin: origin);
                        if (d.Action == CommandNames.ExecuteSequence && result.Result?.Steps is { } steps)
                        {
                            foreach (var step in steps)
                                history.Add(new StepOutcome(step.Action, step.Action == CommandNames.WaitForUser ? null : d.Target,
                                    d.StepId, step.Status, step.Status == CommandStatus.Succeeded ? null : result.Error));
                        }
                        else history.Add(new StepOutcome(d.Action, d.Target, d.StepId, result.Status, result.Error));
                        // Cada paso que completa el usuario renueva el margen: una tarea larga no es un bucle.
                        if (d.Action is (CommandNames.WaitForUser or CommandNames.ExecuteSequence) && d.Timeout is null && result.Status == CommandStatus.Succeeded) (i, failures) = (0, 0);
                        // Lo que cancela el usuario no es un fallo. Un resultado desconocido nunca se repite a ciegas.
                        if (result.Status is CommandStatus.OutcomeUnknown)
                        {
                            await SayAsync(English ? "I could not confirm the last action. Check before repeating it." : "No he podido confirmar si la última acción se completó. Compruébalo antes de repetirla.", state, ct);
                            return null;
                        }
                        if (result.Error is ErrorCode.NotAuthorized)
                        {
                            await SayAsync(English ? "You do not have permission to complete this step." : "No tienes permiso para completar este paso, así que me detengo aquí.", state, ct);
                            return null;
                        }
                        if (result.Status is not CommandStatus.Succeeded && result.Error is not (ErrorCode.UserInterrupted or ErrorCode.StaleState) && d.Timeout is null && ++failures >= limits.MaxFailures)
                        {
                            await SayAsync(English ? "I cannot continue from here." : "No consigo avanzar desde aquí, así que me detengo.", state, ct);
                            return null;
                        }
                        continue;
                    }
                    default: return null;
                }
            }
            return null;
        }

        private async Task<Intent> InterpretAsync(string text, ProductFeature? current, CancellationToken ct)
        {
            // Pasado el límite se sigue atendiendo la sesión, pero no se interpreta nada más.
            if (interpreted++ >= limits.MaxQuestions) return Intent.Unknown;
            var offered = options;
            options = [];
            var query = new ProductKnowledgeQuery(start.AppId, start.AppVersion, text, identity.Capabilities) { Locale = start.Locale, Profile = edition?.Profile };
            var intent = await Interpreter.InterpretAsync(new IntentRequest { Query = query, Current = current, Options = offered }, ct);
            return intent.Kind == IntentKind.Unknown ? intent with { Known = Subjects((await Knowledge.ListAsync(query, ct)).Allowed) } : intent;
        }

        // Las partes de la aplicación que se explican; en un catálogo pequeño que no las distingue, sus tareas.
        private static IReadOnlyList<string> Subjects(IReadOnlyList<ProductFeature> features)
        {
            const int MaxTitles = 4;
            var areas = features.Select(f => f.Area).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            return areas.Count > 0 ? areas : features.Count <= MaxTitles ? [.. features.Select(f => f.Title)] : [];
        }

        private Task<CommandResult> ExplainAsync(string text, UiSnapshot state, CancellationToken ct) =>
            SendAsync(CommandNames.Explain, null, new ExplainPayload { Text = text }, state, ct);

        // Solo para avisos fijos de diagnóstico. Las respuestas del agente se vuelven a decidir.
        private async Task<CommandResult> SayAsync(string text, UiSnapshot state, CancellationToken ct)
        {
            for (var attempt = 0; ; attempt++)
            {
                var result = await ExplainAsync(text, state, ct);
                if (result.Error != ErrorCode.StaleState || attempt == 2 || await ObserveAsync(ct) is not { } fresh) return result;
                state = fresh;
            }
        }

        private AgentCommand MakeCommand(long number, string action, Target? target, CommandPayload payload, UiSnapshot? state, TimeSpan timeout) =>
            new()
            {
                SessionId = start.SessionId, CommandId = "c_" + number, Sequence = number, ExpectedRevision = state?.Revision ?? 0,
                Action = action, Target = target, Payload = SemaTrailJson.WritePayload(payload),
                TimeoutMs = (int)Math.Min(timeout.TotalMilliseconds, ProtocolLimits.MaxTimeoutMs)
            };

        private async Task<CommandResult> SendAsync(string action, Target? target, CommandPayload payload, UiSnapshot? state, CancellationToken ct, TimeSpan? limit = null, Consumer? owner = null, GuideOrigin? origin = null)
        {
            var preserve = false;
            try
            {
                var result = await DispatchCoreAsync(action, target, payload, state, ct, limit, owner, origin);
                preserve = result.Status == CommandStatus.Succeeded && (action switch
                {
                    CommandNames.GetUiState or CommandNames.MoveCursor or CommandNames.Highlight or CommandNames.Explain => true,
                    CommandNames.WaitForUser or CommandNames.ExecuteSequence => AcceptWaitState(state, owner, payload, result),
                    _ => false
                });
                return result;
            }
            finally
            {
                // Toda espera consume evidencia, incluso cuando la revisión visual no cambia.
                if (!preserve || action is CommandNames.WaitForUser or CommandNames.ExecuteSequence) surface?.ClearExplanation();
                if (!preserve) Invalidate();
            }
        }

        private async Task<CommandResult> DispatchCoreAsync(string action, Target? target, CommandPayload payload, UiSnapshot? state, CancellationToken ct, TimeSpan? limit, Consumer? owner, GuideOrigin? origin)
        {
            bool waits = action is CommandNames.WaitForUser or CommandNames.ExecuteSequence;
            var timeout = limit ?? (waits ? limits.UserTimeout : limits.CommandTimeout);
            if (payload is SequencePayload plan)
                payload = plan with { EffectTimeoutMs = Math.Min(plan.EffectTimeoutMs, (int)Math.Min(limits.CommandTimeout.TotalMilliseconds, ProtocolLimits.MaxTimeoutMs)) };
            var command = MakeCommand(++sequence, action, target, payload, state, timeout);
            if (state is not null)
            {
                var context = new PolicyContext(owner?.Effective ?? identity, mode, state);
                if (action == CommandNames.ExecuteSequence)
                {
                    if (!Sequences || state.Partial || payload is not SequencePayload sequencePlan || target is null)
                        return Local(command, CommandStatus.Rejected, ErrorCode.NotAuthorized);
                    // No effect leaves the host before every constituent has passed the same policy as an individual order.
                    for (int i = 0; i < SequencePayload.Count; i++)
                        if (await host.policy.EvaluateAsync(context, sequencePlan.Part(command, i), ct) is { } refusal)
                            return Local(command, CommandStatus.Rejected, refusal);
                }
                else if (await host.policy.EvaluateAsync(context, command, ct) is { } denied)
                    return Local(command, CommandStatus.Rejected, denied);
            }

            var completion = new PendingCommand(command);
            pending = completion;
            try
            {
                if (owner is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (owner.CancelRequested) return Local(command, CommandStatus.Cancelled, ErrorCode.UserInterrupted);
                    if (external != owner || paused || !owner.CanDispatch) return Local(command, CommandStatus.Rejected, ErrorCode.NotAuthorized);
                }
                if (state is not null && !IsCurrent(state, owner, allowEarlyClick: owner is null && action == CommandNames.WaitForUser)) return Local(command, CommandStatus.Rejected, ErrorCode.StaleState);
                if (owner is null && edition?.MediaRevision is not null && !paused && questions.Reader.Count == 0)
                    surface?.AuthorizeExplanation(edition, command, payload, origin, state);
                await channel.SendAsync(command, ct);
                // Una pregunta pudo llegar justo antes de asignar el comando y no lo habría cancelado.
                if (waits && questions.Reader.Count > 0) await channel.SendAsync(new Cancel { SessionId = start.SessionId, CommandId = command.CommandId }, ct);
                var result = await completion.Task.WaitAsync(timeout + limits.ResultGrace, host.time, ct);
                if (action == CommandNames.ExecuteSequence && payload is SequencePayload sent && result.Status == CommandStatus.Succeeded &&
                    (result.Result?.Steps is null || !MatchesEvent(sent.Condition, result.Result.Event) || result.ObservedRevision < command.ExpectedRevision))
                    return Local(command, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown);
                if (action != CommandNames.ExecuteSequence && result.Result?.Steps is not null)
                    return Local(command, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown);
                return result;
            }
            catch (TimeoutException)
            {
                return ModePolicy.IsOperational(action) ? Local(command, CommandStatus.OutcomeUnknown, ErrorCode.OutcomeUnknown) : Local(command, CommandStatus.TimedOut, ErrorCode.Timeout);
            }
            finally { pending = null; }
        }

        private static bool MatchesEvent(SemaTrail.Contracts.Condition condition, string? evidence) => condition switch
        {
            { Activated: not null } => evidence == "activated",
            { AnyActivated: not null } => evidence is "activated" or "gone",
            { Visible: not null } => evidence == "visible",
            { Enabled: not null } => evidence == "enabled",
            { ScopeActive: not null } => evidence == "scopeActive",
            { RouteActive: not null } => evidence == "routeActive",
            _ => false
        };

        private static CommandResult Local(AgentCommand command, CommandStatus status, ErrorCode error) =>
            new() { SessionId = command.SessionId, CommandId = command.CommandId, Sequence = command.Sequence, Status = status, Error = error };
    }
}
