using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Condition = SemaTrail.Contracts.Condition;

namespace InteractiveAssistance.Agent;

/// <summary>
/// Agente determinista: lo que hay que entender ya llega interpretado. Sigue el procedimiento del catálogo contra el estado observado: omite lo que ya está hecho, retoma el paso
/// si algo lo interrumpió y se detiene cuando falta evidencia.
/// </summary>
public sealed class ProcedureAgent : IAssistanceAgent
{
    /// <summary>Duración del movimiento del cursor virtual.</summary>
    public const int VisualMs = 600;
    private const int MaxRevealDepth = 5;
    private static string NoPermission(AssistanceContext context) => GuideText.English(context.Snapshot.Locale)
        ? "You do not have permission for this operation. Contact your account administrator."
        : "No tienes permiso para esa operación. Consulta con quien administra tu cuenta.";

    /// <inheritdoc />
    public ValueTask<AgentDecision> NextAsync(AssistanceContext context, CancellationToken cancellationToken) => new(Decide(context));

    private static AgentDecision Decide(AssistanceContext context)
    {
        var english = GuideText.English(context.Snapshot.Locale);
        var intent = context.Intent;
        if (context.PendingQuestion is not null) return Answer(context);
        if (intent.Kind == IntentKind.Restricted) return new ConcludeDecision(NoPermission(context), false);
        if (intent.Kind == IntentKind.Ambiguous)
            return new AskDecision(english ? $"Which one do you mean? {string.Join(", ", intent.Features.Select(f => f.Title))}" : $"¿A cuál de estas te refieres: {string.Join(", ", intent.Features.Select(f => $"«{f.Title}»"))}?", [.. intent.Features.Select(f => f.Id)]);
        if (intent.Kind == IntentKind.Facts) return new ConcludeDecision(string.Join(' ', intent.Facts.Select(f => f.Statement)), false);
        if (intent.Kind != IntentKind.Feature) return new AskDecision(english ? "I cannot explain that yet." + (intent.Known.Count == 0 ? "" : $" I can help with {string.Join(", ", intent.Known)}.") : NotCovered(intent.Known));
        var feature = intent.Features[0];
        if (feature.Adaptive) return AdaptiveProcedure.Decide(context, feature);

        var completed = -1;
        for (var i = 0; i < feature.Steps.Count; i++)
            if (IsDone(feature.Steps[i], context)) completed = i;
        if (completed == feature.Steps.Count - 1)
            return new ConcludeDecision(feature.Closing ?? (english ? $"You completed “{feature.Title}”." : $"Has completado «{feature.Title}»."), true);

        var step = feature.Steps[completed + 1];
        var done = Completed(context, step.Id);
        // Ya señalado y explicado: el usuario pudo pulsarlo y hacer que desaparezca, así que se espera sin exigir que siga montado.
        if (context.Mode == AssistanceMode.Guided && done.Contains(CommandNames.Explain)) return new ProposeDecision(CommandNames.WaitForUser, null, step.Completion, step.Id);

        var element = context.Snapshot.Elements.FirstOrDefault(e => e.Scope == step.Target.Scope && e.Id == step.Target.Id && (step.Target.Instance is null || e.Instance == step.Target.Instance));
        if (element is null) return new ConcludeDecision(english ? "I cannot find the next control on this screen." : "No encuentro en esta pantalla el control que necesito para continuar, así que me detengo aquí.", false);
        if (!element.Visible)
        {
            // Una ruta registrada no necesita el menú: en una demostración se navega directamente.
            if (context.Mode == AssistanceMode.Demonstration && step.Completion.RouteActive is { } route) return new ProposeDecision(CommandNames.Navigate, null, new NavigatePayload { RouteId = route }, step.Id);
            return Reveal(context, step, element);
        }
        if (!element.Enabled) return new ConcludeDecision(english ? $"“{element.Label ?? step.Target.Id}” is disabled. Check this screen and ask again." : $"«{element.Label ?? step.Target.Id}» está deshabilitado ahora mismo. Revisa lo que falta en esta pantalla y vuelve a preguntarme.", false);

        if (Point(context, step.Id, step.Target, step.Explanation, step.Completion) is { } pointing) return pointing;
        if (context.Mode == AssistanceMode.Demonstration)
        {
            if (step.Completion.RouteActive is { } destination) return new ProposeDecision(CommandNames.Navigate, null, new NavigatePayload { RouteId = destination }, step.Id);
            if (step.SampleKey is { } sample && element.Operations.Contains(ElementOperation.Fill) && !done.Contains(CommandNames.FillField))
                return new ProposeDecision(CommandNames.FillField, step.Target, new FillFieldPayload { SampleKey = sample }, step.Id);
            if (element.Operations.Contains(ElementOperation.Activate) && !done.Contains(CommandNames.Activate))
                return new ProposeDecision(CommandNames.Activate, step.Target, new EmptyPayload(), step.Id);
        }
        return new ProposeDecision(CommandNames.WaitForUser, null, step.Completion, step.Id);
    }

    // Pedir otras palabras para algo que no está explicado haría perder el tiempo: se dice qué sí lo está.
    private static string NotCovered(IReadOnlyList<string> known) => "Eso todavía no sé explicarlo." + (known.Count == 0 ? "" :
        $" De momento puedo ayudarte con {(known.Count == 1 ? "" : string.Join(", ", known.SkipLast(1).Select(k => $"«{k}»")) + " y ")}«{known[^1]}». Si tu duda es de ahí, cuéntame qué quieres hacer.");

    /// <summary>El control está oculto: guía hacia el primero visible de la cadena que lo muestra y espera a que aparezca el siguiente.</summary>
    private static AgentDecision Reveal(AssistanceContext context, ProcedureStep step, UiElement hidden)
    {
        for (var i = 0; i < MaxRevealDepth; i++)
        {
            if (hidden.RevealedBy is not { } by || context.Snapshot.Elements.FirstOrDefault(e => e.Scope == by.Scope && e.Id == by.Id && e.Instance == by.Instance) is not { } opener) break;
            if (!opener.Visible) { hidden = opener; continue; }
            var target = new Target(opener.Scope, opener.Id, opener.Instance);
            var id = $"{step.Id}/{opener.Id}";
            var condition = new Condition { Visible = new Target(hidden.Scope, hidden.Id, hidden.Instance) };
            return Point(context, id, target, GuideText.English(context.Snapshot.Locale) ? $"First open “{opener.Label ?? opener.Id}”." : $"Primero abre «{opener.Label ?? opener.Id}».", condition)
                ?? new ProposeDecision(CommandNames.WaitForUser, null, condition, id);
        }
        return new ConcludeDecision(GuideText.English(context.Snapshot.Locale) ? $"I cannot show “{hidden.Label ?? step.Target.Id}” on this screen." : $"«{hidden.Label ?? step.Target.Id}» no está visible ahora mismo y no sé cómo mostrarlo, así que me detengo aquí.", false);
    }

    /// <summary>Agrupa solo pasos guiados completos. Conserva las órdenes individuales para reanudaciones y arrastres. Devuelve <see langword="null"/> cuando ya está hecho.</summary>
    internal static ProposeDecision? Point(AssistanceContext context, string stepId, Target target, string text, Condition? completion = null)
    {
        var done = Completed(context, stepId);
        if (context.Sequences && context.Mode == AssistanceMode.Guided && completion is not null && done.Count == 0)
            return new(CommandNames.ExecuteSequence, target, new SequencePayload(VisualMs, text, completion, ProtocolLimits.MaxTimeoutMs), stepId);
        return !done.Contains(CommandNames.MoveCursor) ? new(CommandNames.MoveCursor, target, new VisualPayload { DurationMs = VisualMs }, stepId)
            : !done.Contains(CommandNames.Highlight) ? new(CommandNames.Highlight, target, new VisualPayload { DurationMs = 0 }, stepId)
            : !done.Contains(CommandNames.Explain) ? new(CommandNames.Explain, target, new ExplainPayload { Text = text }, stepId) : null;
    }

    // Solo cuentan los éxitos seguidos de este paso: tras una pausa o un cambio se vuelve a señalar desde el principio.
    internal static HashSet<string> Completed(AssistanceContext context, string stepId) =>
        context.History.Reverse().TakeWhile(h => h.StepId == stepId && h.Status == CommandStatus.Succeeded).Select(h => h.Action).ToHashSet(StringComparer.Ordinal);

    private static AgentDecision Answer(AssistanceContext context)
    {
        if (context.PendingIntent is not { } pending) return new ChangeGoalDecision();
        var english = GuideText.English(context.Snapshot.Locale);
        var following = context.Intent.Kind == IntentKind.Feature ? context.Intent.Features[0].Id : null;
        return pending.Kind switch
        {
            IntentKind.Facts => new AnswerDecision(string.Join(' ', pending.Facts.Select(f => f.Status == EvidenceStatus.Inferred ? english ? $"Inferred from code and not verified. {f.Statement}" : $"Lo deduzco del código, pero no está comprobado: {f.Statement}" : f.Statement))),
            // Repetir el objetivo en curso no lo reinicia: se retoma el paso.
            IntentKind.Feature when pending.Features[0].Id == following => new AnswerDecision(english ? "Let’s continue." : "Seguimos con ello."),
            // Una explicación no obliga a abandonar la tarea.
            IntentKind.Feature when following is not null && pending.Features[0] is { Steps.Count: 0, Closing: { } explanation } => new AnswerDecision(explanation),
            IntentKind.Feature or IntentKind.Ambiguous => new ChangeGoalDecision(),
            _ when following is null => new ChangeGoalDecision(),
            IntentKind.Restricted => new AnswerDecision(NoPermission(context)),
            _ => new AnswerDecision(english ? "I cannot verify that in this version." : "No tengo evidencia para responder a eso en esta versión, así que prefiero no suponerlo."),
        };
    }

    private static bool IsDone(ProcedureStep step, AssistanceContext context)
    {
        if (step.Completion.ScopeActive is { } scope) return context.Snapshot.ActiveScopes.Contains(scope);
        if (step.Completion.RouteActive is { } route) return context.Snapshot.RouteId == route;
        // Una activación no deja rastro en el estado: solo cuenta si se observó en esta sesión.
        return context.History.Any(h => h.StepId == step.Id && h.Action is CommandNames.WaitForUser or CommandNames.Activate or CommandNames.FillField && h.StepId == step.Id && h.Status == CommandStatus.Succeeded);
    }
}
