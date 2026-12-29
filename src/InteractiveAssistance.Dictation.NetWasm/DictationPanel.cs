using Dnet.NetWasm.Assistance;
using InteractiveAssistance.Dictation;
using NetWasm.UI.Reactive;
using NetWasm.UI.Dom;
using static NetWasm.UI.Html;

namespace InteractiveAssistance.Browser.NetWasm;

/// <summary>Grabación, revisión local y confirmación explícita de la pregunta.</summary>
public sealed partial class DictationPanel
{
    internal string App = "";
    internal string BuildId = "";
    private DnetAssistanceService service = null!;
    private enum Stage { Idle, Opening, Permission, Recording, Upload, Review }
    private readonly Signal<Stage> stage = new(Stage.Idle);
    private readonly Signal<int> seconds = new(30);
    private readonly Signal<string> draft = new("");
    private readonly Signal<bool> checking = new(false);
    private int edit;
    private readonly Signal<string> error = new("");
    private Run? current;

    private sealed class Run(Capture device)
    {
        public readonly Capture Device = device;
        public readonly CancellationTokenSource Lifetime = new();
        public DictationAttempt? Attempt;
        public DnetAssistanceService.DictationSession? Session;
        public IDisposable? Silence;
        public string? Route;
        public IReadOnlyList<string> Scopes = [];
    }

    partial void OnInit()
    {
        service = Inject<DnetAssistanceService>();
        void Changed()
        {
            if (current is { } run && (run.Route != service.Registry.CurrentRoute ||
                !run.Scopes.SequenceEqual(service.Registry.ActiveScopes))) Cancel();
        }
        service.Registry.Changed += Changed;
        OnCleanup(() => { service.Registry.Changed -= Changed; Cancel(); });
    }

    private string Label(string es, string en) => service.Locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? es : en;

    private string Status() => stage.Value switch
    {
        Stage.Opening => Label("Preparando el dictado…", "Preparing dictation…"),
        Stage.Permission => Label("Esperando acceso al micrófono…", "Waiting for microphone access…"),
        Stage.Recording => Label("Grabando", "Recording"),
        Stage.Upload => Label("Transcribiendo…", "Transcribing…"),
        Stage.Review when checking.Value => Label("Comprobando permiso…", "Checking permission…"),
        Stage.Review => Label("Revisa el borrador. Aún no se ha enviado.", "Review your draft. It hasn’t been sent."),
        _ => error.Value switch
        {
            "limit" => Label("Se alcanzó el límite. Graba una pregunta más breve.", "Limit reached. Record a shorter question."),
            "busy" => Label("El micrófono está ocupado.", "The microphone is busy."),
            "denied" => Label("Acceso al micrófono denegado. Puedes escribir.", "Microphone access denied. You can type."),
            "empty" => Label("No se detectó voz. Puedes escribir.", "No speech detected. You can type."),
            "uncertain" => Label("No se recibió el resultado. No se volverá a enviar.", "No result received. We won’t resend the clip."),
            "" => Label("Al terminar, el audio se enviará al servicio de transcripción.", "When you finish, audio goes to the transcription service."),
            _ => Label("Dictado no disponible. Puedes escribir.", "Dictation unavailable. You can type.")
        }
    };

    private void Start()
    {
        if (stage.Peek() == Stage.Review) Cancel();
        if (current is not null) return;
        try
        {
            var run = new Run(new Capture(App, BuildId))
            {
                Route = service.Registry.CurrentRoute, Scopes = service.Registry.ActiveScopes
            };
            current = run;
            stage.Value = Stage.Opening;
            _ = RecordAsync(run);
        }
        catch (Exception) { Cancel(); error.Value = "unavailable"; }
    }

    private async Task RecordAsync(Run run)
    {
        var device = run.Device;
        var ct = run.Lifetime.Token;
        try
        {
            device.Revoked.Register(() => End(run, "unavailable"));
            var attempt = await DictationAttempt.PrepareAsync(
                async token => (run.Session = await service.PrepareDictationAsync(token)) is not null,
                device, service.Locale, ct);
            if (attempt is null) { End(run, "unavailable"); return; }
            if (current != run) { await attempt.DisposeAsync(); return; }
            run.Attempt = attempt;
            attempt.Invalidated.Register(() => End(run, "unavailable"));
            byte[] audio;
            using (var lease = await device.TryReserveAsync(MicrophoneOwner.Assistant, attempt.Id, attempt.Invalidated))
            {
                if (lease is null) { End(run, "busy"); return; }
                if (!attempt.IsCurrent || lease.Lost.IsCancellationRequested) { End(run, "unavailable"); return; }
                if (service.Voice is { } voice)
                {
                    run.Silence = voice.TryBeforeCapture();
                    if (run.Silence is null) { End(run, "unavailable"); return; }
                }
                stage.Value = Stage.Permission;
                var status = await device.StartAsync();
                if (current != run) return;
                if (status != "ok") { End(run, status); return; }
                // Tras await, el cambio de etapa y el foco deben pertenecer a la misma actualización.
                Scheduler.Batch(() =>
                {
                    seconds.Value = 30;
                    stage.Value = Stage.Recording;
                    OnMount(() => { if (current == run && stage.Peek() == Stage.Recording) finishButton.Focus(); });
                });
                _ = CountdownAsync(run);
                audio = await device.ReadAsync();
            }
            try
            {
                if (current != run || !attempt.IsCurrent) return;
                if (audio.Length == 0) { End(run, device.Reason); return; }
                if (stage.Peek() != Stage.Upload) { End(run, "invalid"); return; }
                var result = await attempt.TranscribeAsync(new(attempt.Formats[0], audio));
                if (current != run || !attempt.IsCurrent) return;
                if (result.Draft is null)
                {
                    End(run, result.Error switch
                    {
                        DictationError.NoSpeech => "empty",
                        DictationError.LimitExceeded => "limit",
                        DictationError.Uncertain or DictationError.Timeout => "uncertain",
                        _ => "unavailable"
                    });
                    return;
                }
                Scheduler.Batch(() =>
                {
                    draft.Value = result.Draft;
                    stage.Value = Stage.Review;
                    OnMount(() => { if (current == run && stage.Peek() == Stage.Review) editor.Focus(); });
                });
            }
            finally { Array.Clear(audio); }
        }
        catch (Exception) { End(run, "unavailable"); }
    }

    private async Task CountdownAsync(Run run)
    {
        var start = TimeProvider.System.GetTimestamp();
        while (current == run && stage.Peek() == Stage.Recording)
        {
            await Task.Delay(1000);
            if (current != run || stage.Peek() != Stage.Recording) break;
            seconds.Value = Math.Max(0, 30 - (int)TimeProvider.System.GetElapsedTime(start).TotalSeconds);
        }
    }

    private void Finish()
    {
        if (current is not { } run || stage.Peek() != Stage.Recording) return;
        stage.Value = Stage.Upload;
        run.Device.Finish();
    }

    private string ConfirmLabel() => current?.Session?.Paused == true
        ? Label("Reanudar y enviar", "Resume and send")
        : Label("Enviar pregunta", "Send question");

    private void Edited() => edit++;
    private void Confirm() => _ = ConfirmAsync();

    private async Task ConfirmAsync()
    {
        if (current is not { Session: { } session, Attempt: { } attempt } run ||
            stage.Peek() != Stage.Review || checking.Peek()) return;
        var text = draft.Peek();
        if (service.Validation(text) is not null) { editor.Focus(); return; }
        var version = edit;
        checking.Value = true;
        try
        {
            var allowed = await run.Device.CheckAsync();
            if (current != run) return;
            if (!allowed || !attempt.IsCurrent || session.Locale != run.Device.Locale || attempt.Id != run.Device.Id)
            {
                End(run, "unavailable");
                return;
            }
            // Una edición durante la autorización necesita otra pulsación, incluso si se deshizo.
            if (version != edit || text != draft.Peek()) return;
            // El servicio consume el intento al entrar en la vía escrita, antes de reanudar o enviar.
            await service.ConfirmDictationAsync(session, text);
            if (current == run) End(run, "unavailable");
        }
        catch (Exception) { End(run, "unavailable"); }
        finally { if (current == run) checking.Value = false; }
    }

    private void Discard()
    {
        Cancel();
        OnMount(() => startButton.Focus());
    }

    internal bool Cancel()
    {
        if (current is not { } run) return false;
        End(run, "");
        return true;
    }

    private void End(Run run, string reason)
    {
        if (current != run) return;
        current = null;
        run.Device.Close();
        run.Lifetime.Cancel();
        if (run.Attempt is not null) _ = run.Attempt.DisposeAsync();
        run.Silence?.Dispose();
        run.Lifetime.Dispose();
        draft.Value = "";
        checking.Value = false;
        error.Value = reason;
        stage.Value = Stage.Idle;
    }
}
