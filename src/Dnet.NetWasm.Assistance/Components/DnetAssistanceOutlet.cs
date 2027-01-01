using System.Globalization;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using NetWasm.UI;
using NetWasm.UI.Dom;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;

namespace Dnet.NetWasm.Assistance.Components;

/// <summary>
/// Punto de montaje de la asistencia. No es modal: no atrapa el foco, no bloquea el scroll y la capa visual no recibe el puntero.
/// Escape solo detiene la asistencia cuando el foco está en el panel, para no competir con los diálogos de la aplicación.
/// </summary>
public sealed partial class DnetAssistanceOutlet
{
    private readonly Signal<bool> open = new(false);
    private readonly Signal<string> question = new("");
    private DnetAssistanceService service = null!;
    private AssistanceStrings strings => service.Strings;
    private int edit;
    private int? sending;
    // Fijo: solo hay un panel, y los identificadores automáticos se repiten si en la página hay otra aplicación NwUi.
    private readonly string panelId = "ia-panel";
    // Sitio elegido por el usuario; sin él, el panel se coloca solo.
    private readonly Signal<PanelSpot?> spot = new(null);
    private readonly Signal<(double Width, double Height)> size = new((0, 0));
    private readonly Signal<Rect> view = new(default);
    private readonly Signal<bool> dragging = new(false);
    private Computed<PanelSpot?> shown = null!;
    private Computed<AutomaticPanel> automatic = null!;
    private readonly List<IDisposable> drag = [];
    private IDisposable? sizing;
    private bool dragged;

    partial void OnInit()
    {
        service = Inject<DnetAssistanceService>();
        new Effect(() => { if (service.Visuals.ListOpen.Value) service.Dictation?.Cancel(); });
        new Effect(() =>
        {
            _ = service.LanguageVersion.Value;
            edit++;
            question.Value = "";
        });
        service.Visuals.Drawn = () => (ring, cursor);
        automatic = new(() => PanelLayout.Choose(service.Visuals.Highlight.Value, view.Value, service.Visuals.ToggleBounds.Value));
        // Si en su sitio taparía el control señalado, el panel se aparta; al dejar de estorbar, vuelve. Mientras se arrastra, manda el usuario.
        shown = new(() =>
        {
            if (spot.Value is not { } chosen) return null;
            var (width, height) = size.Value;
            var fitted = PanelLayout.Fit(chosen, width, height, view.Value);
            return !dragging.Value && service.Visuals.Highlight.Value is { } target && PanelLayout.Covers(fitted, width, height, view.Value, target) ? null : fitted;
        });
        new Effect(() =>
        {
            if (open.Value) OnWindow("resize", _ => Scheduler.Batch(MeasureAnchor), ListenerFlags.Passive);
        });
        // Los observadores solo existen mientras hay algo señalado.
        var tracking = new Computed<bool>(() => service.Visuals.Highlight.Value is not null || service.Visuals.Cursor.Value is not null);
        new Effect(() =>
        {
            if (!tracking.Value) return;
            OnWindow("resize", _ => service.Visuals.Reposition(), ListenerFlags.Passive);
            OnWindow("scroll", _ => service.Visuals.Reposition(), ListenerFlags.Passive | ListenerFlags.Capture);
        });
        // Al terminar una animación los controles quedan en su sitio definitivo: un menú o un diálogo que se despliega, por ejemplo.
        new Effect(() =>
        {
            if (!Running()) return;
            void Settled(DomEvent e) { if (!e.Inside) { service.Components.RefreshSoon(); service.Visuals.Reposition(); } }
            OnDocument("transitionend", Settled, ListenerFlags.Passive, root);
            OnDocument("animationend", Settled, ListenerFlags.Passive, root);
        });
        // Durante una demostración, tocar la página fuera del panel devuelve el control al usuario.
        var watched = new Computed<bool>(() => service.State.Value == SessionState.Executing && service.Mode.Value == AssistanceMode.Demonstration);
        new Effect(() =>
        {
            if (watched.Value) OnDocument("pointerdown", e => { if (!e.Inside) _ = service.UserIntervenedAsync(); }, ListenerFlags.Passive, root);
        });
        OnCleanup(() =>
        {
            service.Voice?.Panel(false);
            // Puede quedar una medición aplazada: sin nada señalado no hace nada.
            service.Visuals.Drawn = () => (null, null);
            service.Visuals.Clear();
            EndDrag();
            sizing?.Dispose();
            _ = service.StopAsync();
        });
    }

    private bool Running() => service.State.Value is SessionState.Ready or SessionState.Executing or SessionState.WaitingForUser or SessionState.Paused;

    private string Status() => service.State.Value switch
    {
        SessionState.Paused => strings.Paused,
        SessionState.WaitingForUser => strings.Waiting,
        SessionState.Connecting or SessionState.Executing => strings.Working,
        _ => service.Mode.Value == AssistanceMode.Demonstration ? strings.Demonstration : strings.Guided,
    };

    private void MeasureAnchor()
    {
        service.Visuals.ToggleBounds.Value = toggle.GetRect();
        view.Value = Viewport();
    }

    private void Toggle()
    {
        if (!open.Peek()) MeasureAnchor();
        open.Value = !open.Peek();
        if (!open.Peek()) service.Dictation?.Cancel();
        service.Voice?.Panel(open.Peek());
        // Abrir y cerrar son gestos del usuario: el foco le sigue. Ningún mensaje del asistente lo mueve.
        OnMount(() =>
        {
            sizing?.Dispose();
            sizing = null;
            if (!open.Peek())
            {
                EndDrag();
                toggle.Focus();
                return;
            }
            // El tamaño compacto no cuenta: solo lo tiene mientras está apartado.
            sizing = OnResize(panel, r => { if (r.Width > 0 && !IsCompact()) Scheduler.Batch(() => size.Value = (r.Width, r.Height)); });
            input.Focus();
        });
    }

    private bool VoiceOn()
    {
        _ = service.VoiceVersion.Value;
        return service.Voice?.Settings.Enabled == true;
    }

    private string VoiceLabel(string es, string en)
    {
        _ = service.LanguageVersion.Value;
        _ = service.VoiceVersion.Value;
        return service.English ? en : es;
    }

    private string ReplayLabel()
    {
        _ = service.VoiceVersion.Value;
        return service.Voice?.ManualRequired == true ? VoiceLabel("Reproducir", "Play") : VoiceLabel("Repetir", "Replay");
    }

    private string SpeakLabel() => VoiceOn() ? VoiceLabel("Silenciar", "Mute") : VoiceLabel("Activar voz", "Enable voice");

    private string SpeakIcon() => VoiceOn()
        ? "M3 9v6h4l5 5V4L7 9H3zm13.5 3A4.5 4.5 0 0 0 14 7.97v8.05A4.5 4.5 0 0 0 16.5 12zM14 3.23v2.06a7 7 0 0 1 0 13.42v2.06a9 9 0 0 0 0-17.54z"
        : "M16.5 12A4.5 4.5 0 0 0 14 7.97v2.21l2.45 2.45c.03-.2.05-.41.05-.63zm2.5 0c0 .94-.2 1.82-.54 2.64l1.51 1.51A8.8 8.8 0 0 0 21 12a9 9 0 0 0-7-8.77v2.06A7 7 0 0 1 19 12zM4.27 3 3 4.27 7.73 9H3v6h4l5 5v-6.73l4.25 4.25c-.67.52-1.42.93-2.25 1.18v2.06a9 9 0 0 0 3.69-1.81L19.73 21 21 19.73l-9-9zM12 4 9.91 6.09 12 8.18z";

    private const string PlayIcon = "M8 5v14l11-7z";

    private string ReplayIcon()
    {
        _ = service.VoiceVersion.Value;
        return service.Voice?.ManualRequired == true ? PlayIcon : "M12 5V1L7 6l5 5V7a5 5 0 1 1-5 5H5a7 7 0 1 0 7-7z";
    }

    private string PauseLabel() => service.State.Value == SessionState.Paused ? strings.Resume : strings.Pause;

    private string PauseIcon() => service.State.Value == SessionState.Paused ? PlayIcon : "M6 5h4v14H6zM14 5h4v14h-4z";

    private string VoiceAnnouncement()
    {
        _ = service.VoiceVersion.Value;
        return service.Voice?.Announcement ?? "";
    }

    private void ToggleVoice()
    {
        if (service.Voice is { } voice) voice.Set(voice.Settings with { Enabled = !voice.Settings.Enabled });
    }

    private void RepeatVoice() => service.Voice?.Repeat();

    private void CycleSpeed()
    {
        if (service.Voice is { } voice)
            voice.Set(voice.Settings with { Speed = voice.Settings.Speed switch { 100 => 125, 125 => 150, 150 => 75, _ => 100 } });
    }

    private void CycleVolume()
    {
        if (service.Voice is { } voice)
            voice.Set(voice.Settings with { Volume = voice.Settings.Volume <= 25 ? 100 : voice.Settings.Volume - 25 });
    }

    private string Speed()
    {
        _ = service.VoiceVersion.Value;
        return ((service.Voice?.Settings.Speed ?? 100) / 100d).ToString("0.##", CultureInfo.InvariantCulture) + "×";
    }

    private string Volume()
    {
        _ = service.VoiceVersion.Value;
        return (service.Voice?.Settings.Volume ?? 100) + "%";
    }

    private bool IsCompact() => shown.Peek() is null && automatic.Peek().Placement is PanelPlacement.CompactBottom or PanelPlacement.CompactTop;

    private Rect Measure()
    {
        var rect = panel.GetRect();
        Scheduler.Batch(() => (view.Value, size.Value) = (Viewport(), (rect.Width, rect.Height)));
        return rect;
    }

    private void DragStart(DomEvent start)
    {
        dragged = false;
        if (start.Button != 0) return;
        EndDrag();
        var from = Measure();
        drag.Add(OnDocument("pointermove", e =>
        {
            var (dx, dy) = (e.ClientX - start.ClientX, e.ClientY - start.ClientY);
            if (!dragged && Math.Abs(dx) + Math.Abs(dy) < 4) return; // un clic con mal pulso no lo mueve
            dragged = true;
            var to = new Rect(from.X + dx, from.Y + dy, from.Width, from.Height);
            Scheduler.Batch(() => (dragging.Value, spot.Value) = (true, PanelLayout.Spot(to, view.Peek())));
        }, ListenerFlags.Passive));
        drag.Add(OnDocument("pointerup", _ => EndDrag(), ListenerFlags.Passive));
        drag.Add(OnDocument("pointercancel", _ => EndDrag(), ListenerFlags.Passive));
    }

    private void EndDrag()
    {
        foreach (var listener in drag) listener.Dispose();
        drag.Clear();
        // Se guarda donde se ha visto, no donde llegó el puntero fuera de la ventana.
        Scheduler.Batch(() =>
        {
            if (dragging.Peek()) spot.Value = shown.Peek();
            dragging.Value = false;
        });
    }

    // Al soltar, el navegador envía además un clic al botón.
    private void MoveKey() => dragged = false;

    private void NextCorner()
    {
        if (dragged)
        {
            dragged = false;
            return;
        }
        var from = Measure();
        Scheduler.Batch(() => spot.Value = PanelLayout.NextCorner(PanelLayout.Spot(from, view.Peek()), from.Width, from.Height, view.Peek()));
    }

    private void PlaceAutomatically()
    {
        Scheduler.Batch(() => spot.Value = null);
        move.Focus(); // el botón pulsado desaparece
    }

    private string PanelClass() => (service.Visuals.ListOpen.Value ? "ia-away " : "") + (automatic.Value.Placement switch
    {
        _ when shown.Value is not null => "ia-panel",
        PanelPlacement.Top => "ia-panel ia-panel-top",
        PanelPlacement.CompactBottom => "ia-panel ia-compact",
        PanelPlacement.CompactTop => "ia-panel ia-compact ia-panel-top",
        _ => "ia-panel",
    });

    private string PanelStyle() => shown.Value is { } s
        ? $"left:{Px(s.X)};right:auto;{(s.FromBottom ? "top:auto;bottom:" : "bottom:auto;top:")}{Px(s.Edge)};max-height:min(var(--ia-max-height),calc(100vh - {Px(s.Edge + 10)}))"
        : $"left:{Px(automatic.Value.X)};right:auto";

    private void GoToControl() => service.Visuals.FocusHighlighted();

    private void Edited()
    {
        service.Dictation?.Cancel();
        edit++;
    }

    private void Ask() => _ = SubmitAsync();

    // Al vaciarse la pregunta, el botón pulsado deja su sitio al micrófono: el foco vuelve al campo.
    private void Send()
    {
        Ask();
        input.Focus();
    }

    private async Task SubmitAsync()
    {
        var text = question.Peek();
        if (sending == edit || service.Validation(text) is not null) return;
        var version = edit;
        sending = version;
        try
        {
            if (await service.TryAskAsync(text) && version == edit && text == question.Peek())
                question.Value = "";
        }
        finally { if (sending == version) sending = null; }
    }

    private void InputKey(DomEvent e)
    {
        if (e.Key == "Enter" && !e.IsComposing) Ask();
    }

    private void PanelKey(DomEvent e)
    {
        if (e.Key == "Escape" && service.Dictation?.Cancel() != true) Stop();
    }

    private void PauseOrResume() => _ = service.State.Peek() == SessionState.Paused ? service.ResumeAsync() : service.PauseAsync();

    private void Stop() => _ = service.StopAsync();

    private string HighlightStyle()
    {
        const double Margin = DnetAssistanceVisuals.Margin;
        return service.Visuals.Highlight.Value is { } r
            // En línea: aunque falte la hoja de estilos, el anillo nunca se queda con el clic del control que señala.
            ? $"pointer-events:none;transform:translate({Px(r.X - Margin + service.Visuals.RingShift.Value.X)},{Px(r.Y - Margin + service.Visuals.RingShift.Value.Y)});width:{Px(r.Width + 2 * Margin)};height:{Px(r.Height + 2 * Margin)}" : "";
    }

    private string CursorStyle() => service.Visuals.Cursor.Value is { } p
        ? $"pointer-events:none;transform:translate({Px(p.X + service.Visuals.CursorShift.Value.X)},{Px(p.Y + service.Visuals.CursorShift.Value.Y)});transition-duration:{service.Visuals.CursorMs.Value.ToString(CultureInfo.InvariantCulture)}ms" : "";

    private static string Px(double value) => value.ToString("0.#", CultureInfo.InvariantCulture) + "px";
}
