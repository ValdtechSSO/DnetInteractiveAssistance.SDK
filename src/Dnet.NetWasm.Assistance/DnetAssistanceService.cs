using InteractiveAssistance.Browser;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;
using NetWasm.UI;
using NetWasm.UI.Reactive;

namespace Dnet.NetWasm.Assistance;

/// <summary>Entrada de la conversación.</summary>
/// <param name="Id">Clave de la fila.</param>
/// <param name="FromUser">La escribió el usuario.</param>
/// <param name="Text">Texto plano.</param>
public sealed record AssistanceEntry(int Id, bool FromUser, string Text);

/// <summary>Extensión de entrada opcional. El panel de texto no depende del grabador.</summary>
public interface IDictationPanel
{
    /// <summary>Controles montados únicamente mientras la ayuda está abierta.</summary>
    Slot Content { get; }
    /// <summary>Descarta el intento vigente, si lo había, e indica si consumió la cancelación.</summary>
    bool Cancel();
}

/// <summary>Configuración de la asistencia en una aplicación.</summary>
public sealed class DnetAssistanceOptions
{
    /// <summary>Captura opcional e independiente de la narración. Ausente por defecto.</summary>
    public IDictationPanel? Dictation { get; set; }
    /// <summary>Salida opcional. Sin ella no se ofrece voz ni se solicitan medios.</summary>
    public INarrationDevice? Narration { get; set; }
    /// <summary>Preferencias opcionales ya acotadas por identidad, tenant y aplicación.</summary>
    public INarrationPreferences? NarrationPreferences { get; set; }
    /// <summary>Aplicación integrada.</summary>
    public string AppId { get; set; } = "";
    /// <summary>Build exacto del producto; el host solo usa el catálogo de ese build.</summary>
    public string AppVersion { get; set; } = "";
    /// <summary>Idioma.</summary>
    public string Locale { get; set; } = "es-ES";
    /// <summary>Textos del panel que cambian respecto a los del idioma: <c>title</c>, <c>open</c>, <c>welcome</c>, <c>note</c>… (docs/integration/separate-help.md).</summary>
    public IReadOnlyDictionary<string, string>? Texts { get; set; }
    /// <summary>Modo que se solicita.</summary>
    public AssistanceMode Mode { get; set; } = AssistanceMode.Guided;
    /// <summary>La aplicación garantiza que este entorno está aislado.</summary>
    public bool IsIsolatedEnvironment { get; set; }
    /// <summary>Ofrece el estado después de la espera guiada.</summary>
    public bool StateAfterWait { get; set; } = true;
    /// <summary>Adjunta el estado inicial en la primera pregunta guiada.</summary>
    public bool StateOnQuestion { get; set; } = true;
    /// <summary>Permite leer o actuar mientras el cursor se desplaza en una secuencia.</summary>
    public bool ImmediateGuidance { get; set; } = true;
    /// <summary>Abre un canal ya autenticado. Se llama al iniciar una sesión, nunca antes.</summary>
    public Func<CancellationToken, ValueTask<IMessageChannel>>? Connect { get; set; }
    /// <summary>
    /// Abre el localizador de controles de la página, para guiar por pantallas que no registran los suyos. Se llama al iniciar una sesión; si
    /// falla, la sesión sigue solo con los controles registrados.
    /// </summary>
    public Func<CancellationToken, ValueTask<IPageLocator>>? Page { get; set; }
}

/// <summary>Asistencia de la pestaña: registro de la aplicación, sesión y conversación.</summary>
public sealed class DnetAssistanceService
{
    private const int MaxEntries = 200;
    private readonly DnetAssistanceOptions options;
    // Las entradas de la superficie se coordinan en el hilo de la interfaz, igual que el registro.
    private sealed class Opening
    {
        public readonly TaskCompletionSource<AssistanceClient?> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Lifetime = new();
        public int Waiters;
    }

    private Opening? opening;
    private AssistanceClient? client;
    private AssistanceClient? sendingDictation;
    private int pendingTyped;
    private PageControls? page;
    private int nextEntry;

    internal DnetAssistanceService(DnetAssistanceOptions options)
    {
        this.options = options;
        if (options.Narration is { } device && options.Mode == AssistanceMode.Guided)
        {
            Voice = new(device, () => nextEntry, TimeProvider.System, options.NarrationPreferences) { Locale = options.Locale };
            Voice.Changed += () => VoiceVersion.Value = VoiceVersion.Peek() + 1;
            _ = Voice.RestoreAsync();
        }
        Visuals.ImmediateGuidance = options.ImmediateGuidance;
        Visuals.Explained += text => { Dictation?.Cancel(); Add(false, text); };
        Components = new DnetAssistanceRegistry(Registry, () => IsActive, Visuals.Release, Visuals.UpdateList);
        Registry.Changed += RepositionSoon;
    }

    /// <summary>Registro donde la aplicación declara rutas y acciones.</summary>
    public SemanticRegistry Registry { get; } = new();
    /// <summary>Estado de la sesión.</summary>
    public Signal<SessionState> State { get; } = new(SessionState.Idle);
    /// <summary>Modo concedido por el host.</summary>
    public Signal<AssistanceMode> Mode { get; } = new(AssistanceMode.Guided);
    /// <summary>Conversación visible.</summary>
    public Signal<IReadOnlyList<AssistanceEntry>> Entries { get; } = new([]);
    internal DnetAssistanceVisuals Visuals { get; } = new();
    internal DnetAssistanceRegistry Components { get; }
    internal Signal<int> LanguageVersion { get; } = new(0);
    internal Signal<int> VoiceVersion { get; } = new(0);
    /// <summary>Permite bloquear la narración antes de la captura propia de la aplicación.</summary>
    public NarrationPlayback? Voice { get; }
    /// <summary>Idioma de la superficie.</summary>
    public string Locale
    {
        get { _ = LanguageVersion.Value; return options.Locale; }
    }
    internal IDictationPanel? Dictation => options.Mode == AssistanceMode.Guided ? options.Dictation : null;
    internal bool English => options.Locale.StartsWith("en", StringComparison.OrdinalIgnoreCase);
    internal AssistanceStrings Strings
    {
        get
        {
            _ = LanguageVersion.Value;
            return AssistanceStrings.For(options.Locale, options.Texts);
        }
    }

    /// <summary>Cambia la edición de la pestaña. Una sesión activa se reemplaza sin repetir la pregunta.</summary>
    public async Task ChangeLocaleAsync(string locale, IReadOnlyDictionary<string, string>? texts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        if (options.Locale == locale) return;
        bool reconnect = opening is not null || IsActive;
        var stopping = StopAsync();
        client = null;
        ClosePage();
        Visuals.Clear();
        options.Locale = locale;
        if (Voice is not null) Voice.Locale = locale;
        options.Texts = texts;
        Entries.Value = [];
        LanguageVersion.Value = LanguageVersion.Peek() + 1;
        if (reconnect) await Task.WhenAll(stopping, ConnectAsync());
        else await stopping;
    }

    internal string? Validation(string text)
    {
        if (QuestionText.Check(text, out int excess)) return null;
        bool es = options.Locale.StartsWith("es", StringComparison.OrdinalIgnoreCase);
        if (excess > 0) return es ? $"Caracteres de más: {excess}." : $"Characters over the limit: {excess}.";
        return es ? "Escribe una pregunta válida." : "Enter a valid question.";
    }

    /// <summary>Hay una sesión abierta.</summary>
    public bool IsActive => opening is null && client is { Engine.IsTerminal: false };

    /// <summary>Abre la sesión del widget sin iniciar una conversación.</summary>
    public Task<bool> ConnectAsync() => ConnectAsync(default);

    /// <summary>Espera a sessionReady. Cancelar esta espera no interrumpe a las otras entradas.</summary>
    public async Task<bool> ConnectAsync(CancellationToken cancellationToken) =>
        await GetClientAsync(cancellationToken) is not null;

    private async Task<AssistanceClient?> GetClientAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsActive) return client;
        if (options.Connect is null) return null;
        var pending = opening ??= new Opening();
        if (++pending.Waiters == 1) _ = StartAsync(pending);
        try
        {
            var ready = await pending.Ready.Task.WaitAsync(cancellationToken);
            return ready == client && IsActive ? ready : null;
        }
        finally
        {
            if (--pending.Waiters == 0 && opening == pending) CancelOpening(pending);
        }
    }

    private void CancelOpening(Opening pending)
    {
        opening = null;
        var abandoned = client;
        client = null;
        abandoned?.Engine.End(SessionState.Cancelled);
        ClosePage();
        State.Value = SessionState.Cancelled;
        pending.Ready.TrySetResult(null);
        pending.Lifetime.Cancel();
    }

    /// <summary>Pregunta algo; abre la sesión si hace falta.</summary>
    public async Task AskAsync(string text) => _ = await TryAskAsync(text);

    /// <summary>Rechaza el texto inválido antes de abrir la sesión o cambiar el historial.</summary>
    public Task<bool> TryAskAsync(string text) => AskCoreAsync(text, null);

    // La extensión retiene la conexión concedida, nunca una función que pueda volver a abrirla.
    internal sealed class DictationSession(AssistanceClient connection, string locale, int entry, CancellationToken lifetime)
    {
        internal readonly AssistanceClient Connection = connection;
        internal readonly string Locale = locale;
        internal readonly bool Paused = connection.Engine.State == SessionState.Paused;
        internal readonly int Entry = entry;
        internal readonly CancellationToken Lifetime = lifetime;
    }

    internal async Task<DictationSession?> PrepareDictationAsync(CancellationToken ct)
    {
        if (pendingTyped != 0) return null;
        var entry = nextEntry;
        var connection = await GetClientAsync(ct);
        return connection is not null && connection.Engine.Mode == AssistanceMode.Guided &&
            connection != sendingDictation && entry == nextEntry && !ct.IsCancellationRequested
            ? new(connection, options.Locale, entry, ct) : null;
    }

    internal Task<bool> ConfirmDictationAsync(DictationSession session, string text) => AskCoreAsync(text, session);

    private async Task<bool> AskCoreAsync(string text, DictationSession? session)
    {
        if (!QuestionText.Check(text, out _) || (sendingDictation is not null && sendingDictation == client)) return false;
        if (session is not null)
        {
            if (!IsActive || client != session.Connection || session.Lifetime.IsCancellationRequested ||
                session.Entry != nextEntry || session.Locale != options.Locale || client.Engine.Mode != AssistanceMode.Guided ||
                session.Paused != (client.Engine.State == SessionState.Paused)) return false;
            sendingDictation = session.Connection;
        }
        else pendingTyped++;
        try { return await SendQuestionAsync(text, session?.Connection); }
        finally
        {
            if (session is null) pendingTyped--;
            else if (sendingDictation == session.Connection) sendingDictation = null;
        }
    }

    private async Task<bool> SendQuestionAsync(string text, AssistanceClient? pinned)
    {
        // Si hay una apertura pendiente, la entrada escrita se une antes de retirar la espera del dictado.
        var connecting = pinned is null ? GetClientAsync(default) : null;
        Dictation?.Cancel();
        int version = LanguageVersion.Peek();
        Add(true, text);
        var current = pinned ?? await connecting!;
        if (version != LanguageVersion.Peek()) return false;
        if (current is null)
        {
            Add(false, Strings.Unavailable);
            return false;
        }
        var sent = await current.TryAskAsync(text);
        if (version != LanguageVersion.Peek() || client != current) return false;
        if (!sent) Add(false, options.Locale.StartsWith("es", StringComparison.OrdinalIgnoreCase)
            ? "No se pudo confirmar el envío. Comprueba la conversación antes de repetir la pregunta."
            : "Delivery is uncertain. Check the conversation before asking again.");
        return sent;
    }

    /// <summary>Pausa.</summary>
    public Task PauseAsync() => client?.PauseAsync() ?? Task.CompletedTask;
    /// <summary>Reanuda.</summary>
    public Task ResumeAsync() => client?.ResumeAsync() ?? Task.CompletedTask;
    /// <summary>Detiene la sesión y retira la ayuda.</summary>
    public Task StopAsync()
    {
        Dictation?.Cancel();
        Voice?.Close();
        if (opening is not { } pending) return client?.StopAsync() ?? Task.CompletedTask;
        CancelOpening(pending);
        return Task.CompletedTask;
    }
    /// <summary>Da por hecho el paso señalado.</summary>
    public void SkipStep() => client?.Engine.SkipPointed();
    internal Task UserIntervenedAsync() => client?.UserIntervenedAsync() ?? Task.CompletedTask;

    private async Task StartAsync(Opening pending)
    {
        if (Voice is not null) _ = Voice.RestoreAsync();
        var token = pending.Lifetime.Token;
        var next = new AssistanceClient(Registry, Visuals, TimeProvider.System, new AssistanceClientOptions
        {
            StateOnQuestion = options.StateOnQuestion, StateAfterWait = options.StateAfterWait, WaitForPageUpdate = options.Page is not null,
            AppId = options.AppId, AppVersion = options.AppVersion, Locale = options.Locale, Mode = options.Mode, IsIsolatedEnvironment = options.IsIsolatedEnvironment,
        });
        next.Engine.Playback = Voice;
        next.Engine.StateChanged += () =>
        {
            if (client != next) return;
            Scheduler.Batch(() =>
            {
                var previous = State.Peek();
                State.Value = next.Engine.State;
                Mode.Value = next.Engine.Mode;
                if (next.Engine.IsTerminal || previous is SessionState.WaitingForUser or SessionState.Paused or SessionState.Executing
                    || next.Engine.State is SessionState.Paused or SessionState.Executing or SessionState.WaitingForUser)
                    Dictation?.Cancel();
                if (next.Engine.IsTerminal) { Voice?.Close(); ClosePage(); }
            });
        };
        client = next;
        bool accepted = false;
        IPageLocator? locator = null;
        try
        {
            // Se abren en paralelo. Una respuesta de una apertura cancelada no puede
            // instalar controles en otra sesión ni usar su canal.
            var connecting = options.Connect!(token);
            try
            {
                if (options.Page is { } locate) locator = await locate(token);
            }
            catch (IOException) { /* Puede haber controles registrados sin localizador. */ }
            catch
            {
                await (await connecting).DisposeAsync();
                throw;
            }
            var channel = await connecting;
            if (token.IsCancellationRequested) await channel.DisposeAsync();
            else accepted = await next.StartAsync(channel, token);
            // Solo una sesión aceptada con catálogo puede incorporar localizadores.
            if (accepted && next.KnowledgeAvailable && opening == pending && !next.Engine.IsTerminal && locator is not null)
            {
                page = new PageControls(Registry, locator, Visuals.Release, RepositionSoon);
                locator = null;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException)
        {
            // Todas las entradas reciben el mismo rechazo y pueden volver a intentarlo.
        }
        catch (Exception error)
        {
            pending.Ready.TrySetException(error);
        }
        finally
        {
            locator?.Dispose();
            if (opening == pending)
            {
                if (!accepted)
                {
                    client = null;
                    ClosePage();
                }
                opening = null;
                pending.Ready.TrySetResult(accepted ? next : null);
            }
            pending.Lifetime.Dispose();
        }
    }

    private void ClosePage()
    {
        page?.Dispose();
        page = null;
    }

    // Un cambio de estado puede mover, ocultar o devolver el control señalado. Llega también desde la limpieza de un componente, donde
    // no se puede medir.
    private async void RepositionSoon()
    {
        if (!Visuals.IsTracking) return;
        await Task.Yield();
        if (Visuals.IsTracking) Visuals.Reposition();
    }

    private void Add(bool fromUser, string text) => Scheduler.Batch(() =>
        Entries.Value = [.. Entries.Peek().TakeLast(MaxEntries - 1), new AssistanceEntry(++nextEntry, fromUser, text)]);
}

/// <summary>Textos del panel.</summary>
internal sealed record AssistanceStrings(string Open, string Title, string Close, string Placeholder, string Send, string Next, string Pause, string Resume, string Stop,
    string Guided, string Demonstration, string Waiting, string Working, string Paused, string Unavailable, string GoToControl, string You, string Move, string PlaceAutomatically,
    string Welcome, string Note)
{
    private static readonly AssistanceStrings Es = new("Ayuda", "Ayuda", "Cerrar", "¿Qué quieres hacer?", "Preguntar", "Siguiente", "Pausar", "Reanudar", "Detener",
        "Guía: tú tienes el control", "Demostración con datos de prueba", "Esperando a que completes el paso", "Preparando el siguiente paso", "En pausa",
        "La asistencia no está disponible ahora mismo. Puedes seguir usando la aplicación con normalidad.", "Ir al control", "Tú:", "Mover a otra esquina o arrastrar", "Volver a la posición automática",
        "Dime qué quieres hacer y te señalo dónde, paso a paso.", "La ayuda puede equivocarse.");
    private static readonly AssistanceStrings En = new("Help", "Help", "Close", "What do you want to do?", "Ask", "Next", "Pause", "Resume", "Stop",
        "Guide: you are in control", "Demonstration with sample data", "Waiting for you to complete the step", "Preparing the next step", "Paused",
        "Assistance is not available right now. You can keep using the app as usual.", "Go to the control", "You:", "Move to another corner or drag", "Return to the automatic position",
        "Tell me what you want to do and I will point at where, step by step.", "Help can make mistakes.");

    public static AssistanceStrings For(string locale, IReadOnlyDictionary<string, string>? changes = null)
    {
        var s = locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? Es : En;
        if (changes is null || changes.Count == 0) return s;
        string Or(string key, string text) => changes.TryGetValue(key, out var own) ? own : text;
        return new(Or("open", s.Open), Or("title", s.Title), Or("close", s.Close), Or("placeholder", s.Placeholder), Or("send", s.Send), Or("next", s.Next),
            Or("pause", s.Pause), Or("resume", s.Resume), Or("stop", s.Stop), Or("guided", s.Guided), Or("demonstration", s.Demonstration), Or("waiting",
            s.Waiting), Or("working", s.Working), Or("paused", s.Paused), Or("unavailable", s.Unavailable), Or("goToControl", s.GoToControl), Or("you", s.You),
            Or("move", s.Move), Or("placeAutomatically", s.PlaceAutomatically), Or("welcome", s.Welcome), Or("note", s.Note));
    }
}
