using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;

namespace InteractiveAssistance.Agent;

/// <summary>
/// Sigue una tarea con condiciones, opciones y repeticiones. No guarda estado: el progreso se deduce de los controles que el usuario ha usado
/// desde que la pidió, así que puede adelantarse, saltarse lo opcional o repetir una parte.
/// </summary>
internal static class AdaptiveProcedure
{
    // Tiempo que tarda en aparecer lo que abre un clic. Pasado, se considera que no va a aparecer.
    private static readonly TimeSpan Appears = TimeSpan.FromSeconds(2);
    // Lo que siempre está pero aún no se ha visto puede depender de datos que se están cargando.
    private static readonly TimeSpan Loads = TimeSpan.FromSeconds(8);

    public static AgentDecision Decide(AssistanceContext context, ProductFeature feature)
    {
        var english = GuideText.English(context.Snapshot.Locale);
        var steps = feature.Steps;
        if (steps.Count == 0) return new ConcludeDecision(feature.Closing ?? feature.Description ?? feature.Title, true);

        var position = Position(context, steps);
        if (position == steps.Count) return Finish(context, feature);

        for (var i = position; i < steps.Count; i++)
        {
            var step = steps[i];
            var element = Find(context, step.Target);
            if (element is { Visible: true })
            {
                // La pestaña que hay que elegir ya está elegida, o un campo que solo se consulta.
                if (element.Selected == true || (step.Optional && !element.Enabled)) continue;
                return Present(context, feature, i, element);
            }
            if (step.Approach) continue;
            if (!LookedFor(context, steps[position], "/aparece"))
                return new ProposeDecision(CommandNames.WaitForUser, null, new Condition { Visible = step.Target }, steps[position].Id + "/aparece", position > 0 && steps[position - 1].Approach ? Loads : Appears);
            if (step.Condition is not null || step.Optional) continue;

            // Está en otra página y el menú está recogido, como en un móvil: se le dice adónde ir y se espera a que llegue.
            // Mientras no llegue, da igual que lo primero de esa página sea condicional.
            var entrance = steps.First(s => !s.Approach).Target;
            if (steps[0].Approach && (steps.Take(i).All(s => s.Approach) || (steps[position].Approach && !context.Snapshot.Elements.Any(e => e.Visible && e.Scope == entrance.Scope))))
                return context.History.Any(h => h.StepId == steps[0].Id && h.Action == CommandNames.Explain && h.Status == CommandStatus.Succeeded)
                    ? new ProposeDecision(CommandNames.WaitForUser, null, new Condition { Visible = entrance }, steps[0].Id)
                    : new ProposeDecision(CommandNames.Explain, null, new ExplainPayload { Text = Compose(context, feature, steps[0]) }, steps[0].Id);

            if (position > 0 && !steps.Skip(position).Any(s => context.History.Any(h => h.StepId == s.Id)))
            {
                if (!steps[position - 1].Approach && !LookedFor(context, steps[position], "/carga"))
                    return new ProposeDecision(CommandNames.WaitForUser, null, new Condition { Visible = step.Target }, steps[position].Id + "/carga", Loads);
                // Ya hizo lo que lo abre y no ha llegado a aparecer: volver a mandarle allí no cambiaría nada.
                if (Find(context, steps[position - 1].Target) is { Visible: true }) return Impossible(feature, position, english);
                // Está en la pantalla correcta, pero no se cumple lo que hace aparecer el paso: se le dice qué falta.
                if (steps.Skip(position).Take(i - position).Any(s => s is { Condition: not null, Optional: false } && context.Snapshot.Elements.Any(e => e.Visible && e.Scope == s.Target.Scope))) return Impossible(feature, position, english);
            }
            // Está debajo de algo que el usuario acaba de abrir, como el visor de un archivo.
            if (element is not null && position > First(context, steps)) return Beneath(context, step);

            // Falta algo que siempre está: el usuario cerró la pantalla. Se le lleva de nuevo a la entrada.
            for (var j = i - 1; j >= 0; j--)
                if (Find(context, steps[j].Target) is { Visible: true, Selected: not true } entry && (!steps[j].Optional || steps[j].Approach))
                    // Si ya pidió pasar de largo, repetírselo no le llevaría a ninguna parte.
                    return context.Snapshot.Activations?.LastOrDefault() is { Skipped: true } last && last.Sequence > context.ActivationsBefore && Same(steps[j].Target, last.Target) ? Impossible(feature, position, english) : Present(context, feature, j, entry);
            return new ConcludeDecision(english ? $"I cannot find the next control for “{feature.Title}”. {steps.First(s => !s.Approach).Explanation}" : $"No encuentro en esta pantalla lo que necesito para continuar con «{feature.Title}». {Where(steps)}", false);
        }
        // Lo que falta está, pero debajo de un panel que el usuario abrió por el camino: darlo por terminado sería falso.
        if (steps.Skip(position).FirstOrDefault(s => !s.Optional && !s.Approach && Find(context, s.Target) is { Visible: false }) is { } beneath && position > First(context, steps))
            return Beneath(context, beneath);
        // Si no se ha hecho nada, salvo llegar a la pantalla, la tarea no se puede hacer ahora.
        if (position <= First(context, steps) || steps.Take(position).All(s => s.Approach)) return Impossible(feature, position, english);
        // Solo quedaban pasos que aquí no hacen falta, o falta uno imprescindible que no ha llegado a aparecer: entonces no está hecha.
        return steps.Skip(position).Any(s => s is { Optional: false, Approach: false } && Find(context, s.Target) is not { Visible: true })
            ? new ConcludeDecision(english ? $"The next step for “{feature.Title}” is missing. {Reason(steps, position)} Check for errors and ask again." : $"No puedo seguir con «{feature.Title}»: el paso siguiente no aparece en esta pantalla. {Reason(steps, position)} Si ves algún aviso, corrige lo que diga y vuelve a preguntarme.", false)
            : Finish(context, feature);
    }

    private static ProposeDecision Beneath(AssistanceContext context, ProcedureStep step)
    {
        var id = step.Id + "/debajo";
        return ProcedureAgent.Completed(context, id).Contains(CommandNames.Explain)
            ? new ProposeDecision(CommandNames.WaitForUser, null, new Condition { Visible = step.Target }, id)
            : new ProposeDecision(CommandNames.Explain, null, new ExplainPayload { Text = GuideText.English(context.Snapshot.Locale) ? "Finish or close the current panel to continue." : "Termina o cierra lo que tienes abierto delante. Cuando vuelvas, seguimos: todavía falta un paso." }, id);
    }

    private static ConcludeDecision Impossible(ProductFeature feature, int position, bool english) =>
        new(english ? $"“{feature.Title}” is unavailable on this screen. {Reason(feature.Steps, position)}".TrimEnd() : $"Ahora mismo no puedes hacer «{feature.Title}» en esta pantalla. {Reason(feature.Steps, position)}".TrimEnd(), false);

    // Mejor lo que condiciona un paso imprescindible que lo que condiciona uno opcional.
    private static string? Reason(IReadOnlyList<ProcedureStep> steps, int position) =>
        (steps.Skip(position).FirstOrDefault(s => s is { Condition: not null, Optional: false }) ?? steps.Skip(position).Concat(steps).FirstOrDefault(s => s.Condition is not null))?.Condition;

    private static AgentDecision Finish(AssistanceContext context, ProductFeature feature)
    {
        var english = GuideText.English(context.Snapshot.Locale);
        var closing = feature.Closing ?? (english ? $"You completed “{feature.Title}”." : $"Has completado «{feature.Title}».");
        // Pulsar no demuestra que el servidor aceptara: mientras el botón siga ahí, el resultado no se da por hecho.
        return Find(context, feature.Steps[^1].Target) is { Visible: true } && feature.Steps[^1].Optional is false
            ? new ConcludeDecision(english ? $"If there are no errors, you are done. {closing}" : $"Si no aparece ningún aviso de error, ya está. {closing}", true) : new ConcludeDecision(closing, true);
    }

    private static string Compose(AssistanceContext context, ProductFeature feature, ProcedureStep step)
    {
        var purpose = context.History.Any(h => h.Action == CommandNames.Explain && h.StepId is not null && h.Status == CommandStatus.Succeeded)
            ? null : feature.Description;
        return GuideText.Compose(context.Snapshot.Locale, step, purpose);
    }

    private static AgentDecision Present(AssistanceContext context, ProductFeature feature, int index, UiElement element)
    {
        var (steps, step) = (feature.Steps, feature.Steps[index]);
        if (!element.Enabled)
        {
            var id = step.Id + "/espera";
            return ProcedureAgent.Point(context, id, step.Target, GuideText.English(context.Snapshot.Locale)
                ? $"{element.Label ?? "This control"} is currently unavailable. {step.Blocked}".TrimEnd()
                : $"{(element.Label is { } label ? $"«{label}»" : "Este control")} todavía no se puede usar. {step.Blocked}".TrimEnd(), new Condition { Enabled = step.Target })
                ?? new ProposeDecision(CommandNames.WaitForUser, null, new Condition { Enabled = step.Target }, id);
        }
        var text = Compose(context, feature, step);
        // Se puede adelantar a otro paso. Un arrastre necesita además un segundo destino y conserva las órdenes individuales.
        var accepted = new List<Target> { step.Target };
        accepted.AddRange(steps.Skip(index).Select(s => s.DropOn ?? s.Target));
        var completion = new Condition { AnyActivated = [.. accepted.Distinct().Take(ProtocolLimits.MaxListItems)] };
        if (ProcedureAgent.Point(context, step.Id, step.Target, text, step.DropOn is null ? completion : null) is { } pointing) return pointing;
        // Al arrastrar, el cursor muestra el recorrido hasta la zona donde se suelta.
        if (step.DropOn is { } zone && !context.History.Reverse().TakeWhile(h => h.StepId == step.Id).Any(h => h.Action == CommandNames.MoveCursor && h.Target == zone && h.Status == CommandStatus.Succeeded))
            return new ProposeDecision(CommandNames.MoveCursor, zone, new VisualPayload { DurationMs = ProcedureAgent.VisualMs * 2 }, step.Id);
        return new ProposeDecision(CommandNames.WaitForUser, null, completion, step.Id);
    }

    /// <summary>Paso siguiente al último que el usuario ha completado.</summary>
    private static int Position(AssistanceContext context, IReadOnlyList<ProcedureStep> steps)
    {
        var at = First(context, steps);
        foreach (var used in context.Snapshot.Activations ?? [])
        {
            if (used.Sequence <= context.ActivationsBefore) continue;
            for (var i = at; i < steps.Count; i++)
                if (Same(steps[i].Target, used.Target) || (steps[i].DropOn is { } zone && Same(zone, used.Target)))
                {
                    // «Añadir» otra vez con el mismo botón ya es ese paso; con otro botón, el paso está por hacer.
                    at = steps[i].RepeatFrom is { } from && !used.Skipped && IndexOf(steps, from) is var back ? Same(steps[back].Target, steps[i].Target) ? back + 1 : back : i + 1;
                    break;
                }
        }
        return at;
    }

    // Donde se empezó, que no cambia aunque después se cierre o se abra otra cosa.
    private static int First(AssistanceContext context, IReadOnlyList<ProcedureStep> steps)
    {
        if (context.History.FirstOrDefault(h => h.StepId is not null)?.StepId is { } begun && IndexOf(steps, begun.Split('/')[0]) is >= 0 and var index) return index;
        var first = 0;
        while (first < steps.Count - 1 && steps[first].Approach) first++;
        // El usuario ya tiene abierta la pantalla a la que llevan los primeros pasos: no se le hace volver a entrar.
        for (var i = first + 1; i < steps.Count; i++)
            if (steps[i].Target.Scope != steps[first].Target.Scope)
            {
                if (Find(context, steps[i].Target) is { Visible: true }) return i;
                break;
            }
        // O ya ve lo que el primer paso sirve para mostrar.
        if (first + 1 < steps.Count && steps[first + 1].Condition is not null && Find(context, steps[first].Target)?.Selected is null or true && Find(context, steps[first + 1].Target) is { Visible: true }) return first + 1;
        return Find(context, steps[first].Target) is { Visible: true } ? first : 0;
    }

    // Se buscó en esta posición, y no apareció, desde la última vez que el usuario hizo algo.
    private static bool LookedFor(AssistanceContext context, ProcedureStep step, string how) =>
        context.History.Reverse().TakeWhile(h => h.Action != CommandNames.WaitForUser || h.Status != CommandStatus.Succeeded || h.StepId?.Contains('/', StringComparison.Ordinal) == true)
            .Any(h => h.StepId == step.Id + how && h.Status != CommandStatus.Succeeded);

    private static string Where(IReadOnlyList<ProcedureStep> steps) => "Se empieza así: " + steps.First(s => !s.Approach).Explanation;

    private static int IndexOf(IReadOnlyList<ProcedureStep> steps, string id)
    {
        for (var i = 0; i < steps.Count; i++)
            if (steps[i].Id == id) return i;
        return -1;
    }

    private static UiElement? Find(AssistanceContext context, Target target) =>
        context.Snapshot.Elements.FirstOrDefault(e => e.Scope == target.Scope && e.Id == target.Id && (target.Instance is null || e.Instance == target.Instance));

    private static bool Same(Target wanted, Target used) => wanted.Scope == used.Scope && wanted.Id == used.Id && (wanted.Instance is null || wanted.Instance == used.Instance);
}
