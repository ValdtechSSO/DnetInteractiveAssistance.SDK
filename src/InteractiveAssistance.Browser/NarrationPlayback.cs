using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Browser;

/// <summary>Preferencias locales. Por defecto solo hay ayuda visual y escrita.</summary>
public sealed record NarrationSettings(bool Enabled = false, int Volume = 100, int Speed = 100);

/// <summary>Almacenamiento opcional de la integración, ligado al usuario, aplicación y tenant actuales.</summary>
public interface INarrationPreferences
{
    /// <summary>Restituye únicamente preferencias explícitas del ámbito autenticado.</summary>
    Task<NarrationSettings?> ReadAsync();
    /// <summary>Guarda la preferencia del usuario, nunca un permiso de lectura.</summary>
    Task WriteAsync(NarrationSettings settings);
}

/// <summary>Operaciones del navegador para una única superficie. Stop debe invalidar cualquier operación pendiente.</summary>
public interface INarrationDevice
{
    /// <summary>Habilita la salida durante un gesto del usuario.</summary>
    void Unlock();
    /// <summary>Ajusta volumen y velocidad en porcentajes.</summary>
    void Configure(int volume, int speed);
    /// <summary>Confirma que la fila indicada se ha pintado y sigue visible.</summary>
    Task<bool> PresentedAsync(int entry, string text);
    /// <summary>Obtiene y verifica el contenido para esta orden. Una repetición puede revalidar el búfer actual.</summary>
    Task<bool> LoadAsync(AgentCommand order, string text, bool repeat);
    /// <summary>Revalida el permiso e inicia una sola reproducción si la presentación sigue vigente.</summary>
    Task<bool> PlayAsync(bool manual);
    /// <summary>Suspende inmediatamente el sonido y consulta la continuidad de la orden.</summary>
    Task<bool> ConfirmMovementAsync(AgentCommand order);
    /// <summary>Reanuda desde la posición suspendida si ya había comenzado.</summary>
    void ResumeMovement();
    /// <summary>Cancela las descargas, silencia la salida y libera los recursos privados.</summary>
    void Stop();
    /// <summary>Indica la causa al detener la reproducción.</summary>
    void Stop(string cause) => Stop();
    /// <summary>Avisa del estado local sin compartir la frase ni la identidad de la orden.</summary>
    void Observe(string locale, string state) { }
    /// <summary>Libera también la salida de audio al finalizar la sesión.</summary>
    void Close() => Stop();
}

/// <summary>Coordina una explicación sin aplazar la espera de la guía. Se usa desde el hilo de la superficie.</summary>
public sealed class NarrationPlayback(INarrationDevice device, Func<int> lastEntry, TimeProvider clock,
    INarrationPreferences? preferences = null) : IGuidePlayback
{
    private sealed record Explanation(AgentCommand Order, string Text, int Entry);
    private Explanation? current;
    private int generation, edits, captures;
    private bool open;
    private bool needsRestore = true;
    private Task saves = Task.CompletedTask;
    private Task<bool>? moving;
    /// <summary>Preferencias efectivas.</summary>
    public NarrationSettings Settings { get; private set; } = new();
    /// <summary>La salida no pudo comenzar. Permite mostrar un botón de reproducción manual.</summary>
    public bool ManualRequired { get; private set; }
    /// <summary>Mensaje para la región accesible si la voz no puede anunciar la explicación.</summary>
    public string Announcement { get; private set; } = "";
    /// <summary>Hay una explicación que se puede volver a solicitar de forma expresa.</summary>
    public bool CanRepeat => current is not null && Allowed;
    /// <summary>Cambio de preferencias o disponibilidad de repetición.</summary>
    public event Action? Changed;
    /// <summary>Idioma de la guía activa para las métricas opcionales.</summary>
    public string Locale { get; set; } = "";

    private void Observe(string state)
    {
        try { device.Observe(Locale, state); }
        catch (Exception) { /* La guía no depende de la telemetría. */ }
    }

    private bool Allowed => open && Settings.Enabled && captures == 0;

    /// <summary>Un error o una lectura tardía no habilitan voz sobre una elección posterior.</summary>
    public async Task RestoreAsync()
    {
        if (preferences is null || !needsRestore) return;
        needsRestore = false;
        var version = edits;
        try
        {
            var saved = await preferences.ReadAsync();
            if (version == edits && saved is { Volume: >= 0 and <= 100, Speed: >= 50 and <= 200 })
            {
                Settings = saved;
                device.Configure(saved.Volume, saved.Speed);
                Changed?.Invoke();
            }
        }
        catch (Exception) { if (edits == version) Settings = new(); }
    }

    /// <summary>Aplica una elección expresa. Activar no lee retrospectivamente la última instrucción.</summary>
    public void Set(NarrationSettings settings)
    {
        if (Settings.Enabled && !settings.Enabled) Observe("muted");
        needsRestore = false;
        edits++;
        Settings = settings with { Volume = Math.Clamp(settings.Volume, 0, 100), Speed = Math.Clamp(settings.Speed, 50, 200) };
        if (!Settings.Enabled) Silence();
        else
        {
            try
            {
                device.Configure(Settings.Volume, Settings.Speed);
                if (captures == 0) device.Unlock();
            }
            catch (Exception) { Silence(); }
        }
        if (preferences is not null) saves = SaveAsync(saves, Settings);
        Changed?.Invoke();
    }

    private async Task SaveAsync(Task previous, NarrationSettings value)
    {
        try { await previous; await preferences!.WriteAsync(value); }
        catch (Exception) { /* La elección local se conserva mientras dure la sesión. */ }
    }

    /// <summary>Ocultar invalida los trabajos. Al reabrir solo se admite repetición manual.</summary>
    public void Panel(bool visible)
    {
        open = visible;
        if (!visible) Silence("hidden");
        Changed?.Invoke();
    }

    /// <summary>La aplicación adquiere el bloqueo antes de preparar su propia grabación.</summary>
    public IDisposable BeforeCapture()
    {
        captures++;
        Silence("capture");
        Changed?.Invoke();
        return new Capture(this);
    }

    /// <summary>Reserva el silencio solo si la salida confirma que se detuvo sin error.</summary>
    public IDisposable? TryBeforeCapture()
    {
        captures++;
        if (!Silence("capture")) { captures--; return null; }
        Changed?.Invoke();
        return new Capture(this);
    }

    private sealed class Capture(NarrationPlayback owner) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            owner.captures--;
            owner.Changed?.Invoke();
        }
    }

    /// <inheritdoc/>
    public void Explain(AgentCommand command, string text)
    {
        Silence();
        current = new(command, text, lastEntry());
        Observe(!Settings.Enabled ? "disabled" : !open ? "hidden" : captures != 0 ? "capture" : "candidate");
        if (open && Settings.Enabled && captures != 0) Announcement = text;
        Changed?.Invoke();
        if (Allowed) _ = StartAsync(current, false);
    }

    /// <summary>Repite la frase sin emitir otra orden de guía.</summary>
    public void Repeat()
    {
        if (!Allowed || current is null || moving is not null) return;
        try { device.Unlock(); }
        catch (Exception) { return; }
        _ = StartAsync(current, true);
    }

    private async Task StartAsync(Explanation explanation, bool manual)
    {
        int mine = ++generation;
        ManualRequired = false;
        Announcement = "";
        bool Valid() => mine == generation && Allowed && current == explanation;
        void Fallback(string cause = "failed")
        {
            Silence(cause);
            Announcement = explanation.Text;
            Changed?.Invoke();
        }
        try
        {
            var visible = device.PresentedAsync(explanation.Entry, explanation.Text);
            var loading = device.LoadAsync(explanation.Order, explanation.Text, manual);
            if (!await visible.WaitAsync(TimeSpan.FromMilliseconds(1200), clock) || !Valid())
            {
                if (Valid()) Fallback();
                return;
            }
            var start = clock.GetTimestamp();
            if (!await loading.WaitAsync(TimeSpan.FromMilliseconds(1200), clock) || !Valid())
            {
                if (Valid()) Fallback();
                return;
            }
            if (moving is { } pending && !await pending) return;
            if (!Valid()) return;
            var remaining = TimeSpan.FromMilliseconds(1200) - clock.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) { Fallback("late"); return; }
            if (!await device.PlayAsync(manual).WaitAsync(remaining, clock) && Valid())
            {
                ManualRequired = true;
                Announcement = explanation.Text;
            }
            if (Valid()) Changed?.Invoke();
        }
        catch (TimeoutException) { if (Valid()) Fallback("late"); }
        catch (Exception) { if (Valid()) Fallback(); }
    }

    /// <inheritdoc/>
    public void Move(AgentCommand command)
    {
        if (!Allowed || current is null) return;
        var mine = generation;
        moving = ConfirmAsync(command, mine);
        _ = FinishMoveAsync(moving, mine);
    }

    private async Task<bool> ConfirmAsync(AgentCommand order, int mine)
    {
        try
        {
            var start = clock.GetTimestamp();
            return await device.ConfirmMovementAsync(order).WaitAsync(TimeSpan.FromMilliseconds(300), clock)
                && mine == generation && Allowed && clock.GetElapsedTime(start).TotalMilliseconds <= 300;
        }
        catch (Exception) { return false; }
    }

    private async Task FinishMoveAsync(Task<bool> confirmation, int mine)
    {
        bool confirmed = await confirmation;
        if (mine != generation) return;
        moving = null;
        if (!confirmed) { Interrupt(); return; }
        try { device.ResumeMovement(); }
        catch (Exception) { Interrupt(); }
    }

    private bool Silence(string cause = "interrupted")
    {
        generation++;
        Announcement = "";
        moving = null;
        ManualRequired = false;
        try { device.Stop(cause); return true; }
        catch (Exception) { return false; }
    }

    /// <inheritdoc/>
    public void Interrupt()
    {
        current = null;
        Silence();
        Changed?.Invoke();
    }

    /// <summary>Retira todos los recursos de la sesión.</summary>
    public void Close()
    {
        needsRestore = true;
        edits++;
        Settings = new();
        Interrupt();
        try { device.Close(); }
        catch (Exception) { }
    }
}
