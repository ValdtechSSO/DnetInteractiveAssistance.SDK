using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;

namespace InteractiveAssistance.Browser;

/// <summary>Datos con los que la aplicación abre una sesión.</summary>
public sealed record AssistanceClientOptions
{
    /// <summary>Aplicación integrada.</summary>
    public required string AppId { get; init; }
    /// <summary>Build exacto del producto.</summary>
    public required string AppVersion { get; init; }
    /// <summary>Idioma.</summary>
    public string Locale { get; init; } = "es-ES";
    /// <summary>Anuncia la ejecución local de pasos guiados. Puede desactivarse para usar órdenes individuales.</summary>
    public bool Sequences { get; init; } = true;
    /// <summary>Ofrece al controlador el estado completo observado al terminar una espera guiada.</summary>
    public bool StateAfterWait { get; init; } = true;
    /// <summary>Ofrece una observación inicial junto a la primera pregunta si el host la admite.</summary>
    public bool StateOnQuestion { get; init; } = true;
    /// <summary>El localizador DOM notifica la activación antes de que la aplicación procese el clic.</summary>
    public bool WaitForPageUpdate { get; init; }
    /// <summary>Modo que se solicita.</summary>
    public AssistanceMode Mode { get; init; } = AssistanceMode.Guided;
    /// <summary>La aplicación garantiza que este entorno está aislado. Sin esto se rechaza una demostración, aunque el host la conceda.</summary>
    public bool IsIsolatedEnvironment { get; init; }
}

/// <summary>Conecta el motor con el host: ejecuta sus comandos y le avisa de los cambios. No decide pasos ni permisos.</summary>
public sealed class AssistanceClient(SemanticRegistry registry, IAssistanceVisuals visuals, TimeProvider time, AssistanceClientOptions options) : IAsyncDisposable
{
    private IMessageChannel? channel;
    private string sessionId = "";
    private Task reading = Task.CompletedTask;
    private long announced;
    private bool announcing;
    private bool sequences;
    private bool initialObservation;

    /// <summary>Motor de la sesión.</summary>
    public SessionEngine Engine { get; } = new(registry, visuals, time) { WaitForPageUpdate = options.WaitForPageUpdate };
    /// <summary>Hay un catálogo para este build.</summary>
    public bool KnowledgeAvailable { get; private set; }

    /// <summary>Abre una sesión y espera la respuesta del host. Devuelve <see langword="false"/> si la rechaza.</summary>
    public async Task<bool> StartAsync(IMessageChannel newChannel, CancellationToken cancellationToken = default)
    {
        sessionId = "s_" + Guid.NewGuid().ToString("N");
        Engine.Connect(sessionId, options.AppVersion, options.Locale);
        channel = newChannel;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        reading = ReadAsync(newChannel, ready);
        try
        {
            await newChannel.SendAsync(new SessionStart { StateAfterWait = options.StateAfterWait, Sequences = options.Sequences, SessionId = sessionId, AppId = options.AppId, AppVersion = options.AppVersion, Locale = options.Locale, RequestedMode = options.Mode }, cancellationToken);
            return await ready.Task.WaitAsync(cancellationToken);
        }
        catch
        {
            Engine.End(SessionState.Failed, ErrorCode.ConnectionLost);
            await CloseAsync();
            throw;
        }
    }

    /// <summary>Envía una pregunta. Si la sesión estaba en pausa, la reanuda.</summary>
    public async Task AskAsync(string text) => _ = await TryAskAsync(text);

    /// <summary>Devuelve true si el canal aceptó el mensaje. No confirma su procesamiento remoto.</summary>
    public async Task<bool> TryAskAsync(string text)
    {
        if (!QuestionText.Check(text, out _) || Engine.IsTerminal || channel is null) return false;
        Engine.InterruptPlayback();
        bool attach = initialObservation && Engine.State == SessionState.Ready;
        initialObservation = false;
        if (Engine.State == SessionState.Paused && (!await TryResumeAsync() || Engine.State != SessionState.Ready))
            return false;
        UiSnapshot? state = null;
        if (attach)
        {
            try
            {
                var snapshot = Engine.Snapshot();
                if (!snapshot.Partial && snapshot.Revision == registry.Revision && Engine.State == SessionState.Ready)
                    state = snapshot;
            }
            catch (Exception) { /* El fallo del observador no debe perder la pregunta. */ }
        }
        return !Engine.IsTerminal && await SendAsync(new UserMessage { SessionId = sessionId, Text = text, State = state });
    }

    /// <summary>Pausa: el efecto local es inmediato y no espera al host.</summary>
    public async Task PauseAsync()
    {
        initialObservation = false;
        if (Engine.Pause()) await SendAsync(new Pause { SessionId = sessionId });
    }

    /// <summary>Reanuda desde el estado real.</summary>
    public async Task ResumeAsync() => _ = await TryResumeAsync();

    private async Task<bool> TryResumeAsync() =>
        Engine.Resume() && await SendAsync(new Resume { SessionId = sessionId });

    /// <summary>Detiene la sesión: primero limpia en local y después avisa.</summary>
    public async Task StopAsync()
    {
        if (Engine.State == SessionState.Idle || Engine.IsTerminal) return;
        Engine.End(SessionState.Cancelled);
        await SendAsync(new SessionEnd { SessionId = sessionId });
        await CloseAsync();
    }

    /// <summary>La aplicación observó una interacción ajena al paso actual. No se indica cuál.</summary>
    public async Task UserIntervenedAsync()
    {
        initialObservation = false;
        if (!Engine.UserIntervened()) return;
        await SendAsync(new UserIntervention { SessionId = sessionId, Revision = registry.Revision });
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await reading;
    }

    private async Task ReadAsync(IMessageChannel source, TaskCompletionSource<bool> ready)
    {
        var error = ErrorCode.ConnectionLost;
        registry.Changed += OnRegistryChanged;
        try
        {
            await foreach (var message in source.ReadAllAsync())
            {
                if (message.SessionId != sessionId) continue; // tardío, de otra sesión
                switch (message)
                {
                    case SessionReady m when Engine.State == SessionState.Connecting:
                        if (m.Mode == AssistanceMode.Demonstration && !options.IsIsolatedEnvironment)
                        {
                            error = ErrorCode.UnsupportedMode;
                            await SendAsync(new SessionEnd { SessionId = sessionId, Error = error });
                            return;
                        }
                        KnowledgeAvailable = m.KnowledgeAvailable;
                        announced = registry.Revision;
                        sequences = options.Sequences && m.Mode == AssistanceMode.Guided && m.Commands.Contains(CommandNames.ExecuteSequence);
                        initialObservation = options.StateOnQuestion && m.Mode == AssistanceMode.Guided && m.StateOnQuestion == true;
                        Engine.Ready(m.Mode, options.StateAfterWait && m.StateAfterWait == true);
                        ready.TrySetResult(true);
                        break;
                    case AgentCommand m:
                        initialObservation = false;
                        _ = ExecuteAsync(m); // sigue leyendo: puede llegar una cancelación
                        break;
                    case Cancel m:
                        Engine.Cancel(m.CommandId);
                        break;
                    case ResyncRequired:
                        initialObservation = false;
                        await SendAsync(Engine.Snapshot());
                        break;
                    case SessionEnd m:
                        Engine.End(m.Error is null ? SessionState.Completed : SessionState.Failed, m.Error ?? ErrorCode.SessionExpired);
                        return;
                }
            }
        }
        catch (ProtocolViolationException e) { error = e.Error; }
        catch (Exception e) when (e is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            registry.Changed -= OnRegistryChanged;
            Engine.End(SessionState.Failed, error); // no hace nada si ya terminó
            ready.TrySetResult(false);
            await CloseAsync();
        }
    }

    private async Task ExecuteAsync(AgentCommand command)
    {
        await SendAsync(new CommandAcknowledged { SessionId = sessionId, CommandId = command.CommandId, Sequence = command.Sequence });
        if (Engine.IsTerminal || command.SessionId != sessionId) return;
        if (command.Action == CommandNames.ExecuteSequence && !sequences)
        {
            await SendAsync(new CommandResult { SessionId = sessionId, CommandId = command.CommandId, Sequence = command.Sequence,
                Status = CommandStatus.Rejected, Error = ErrorCode.UnsupportedMode, ObservedRevision = registry.Revision });
            return;
        }
        var result = await Engine.ExecuteAsync(command);
        // Stop local puede completar la espera antes de que salga sessionEnd. La sesión terminada ya no publica resultados.
        if (Engine.IsTerminal || command.SessionId != sessionId) return;
        if (command.Action == CommandNames.GetUiState && result.Status == CommandStatus.Succeeded) await SendAsync(Engine.Snapshot());
        if (Engine.IsTerminal || command.SessionId != sessionId) return;
        await SendAsync(result);
        if (command.Action == CommandNames.Stop && result.Status == CommandStatus.Succeeded) Engine.End(SessionState.Completed, ErrorCode.SessionExpired);
    }

    // Una ráfaga de cambios produce un solo aviso con la última revisión.
    private async void OnRegistryChanged()
    {
        if (announcing || Engine.State is SessionState.Connecting || Engine.IsTerminal) return;
        announcing = true;
        await Task.Yield();
        announcing = false;
        if (Engine.IsTerminal || registry.Revision == announced) return;
        announced = registry.Revision;
        await SendAsync(new StateChanged { SessionId = sessionId, Revision = announced });
    }

    private async Task<bool> SendAsync(ProtocolMessage message)
    {
        if (channel is not { } current) return false;
        try { await current.SendAsync(message); return true; }
        // Perder la conexión lo gestiona el lector, que termina la sesión.
        catch (Exception e) when (e is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { return false; }
    }

    private async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref channel, null) is { } current) await current.DisposeAsync();
    }
}
