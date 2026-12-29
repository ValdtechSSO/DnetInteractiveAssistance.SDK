using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Agent;

/// <summary>Comando ya ejecutado y lo que se observó.</summary>
public sealed record StepOutcome(string Action, Target? Target, string? StepId, CommandStatus Status, ErrorCode? Error);

/// <summary>Todo lo que el agente puede saber para decidir un paso. No contiene referencias a componentes ni callbacks.</summary>
public sealed record AssistanceContext
{
    /// <summary>La superficie y el host admiten pasos completos sobre un mismo control.</summary>
    public bool Sequences { get; init; }
    /// <summary>Objetivo del usuario.</summary>
    public required string Goal { get; init; }
    /// <summary>Pregunta hecha durante el procedimiento, si está pendiente.</summary>
    public string? PendingQuestion { get; init; }
    /// <summary>Modo concedido.</summary>
    public required AssistanceMode Mode { get; init; }
    /// <summary>Estado recién observado.</summary>
    public required UiSnapshot Snapshot { get; init; }
    /// <summary>Lo que se entendió del objetivo.</summary>
    public required Intent Intent { get; init; }
    /// <summary>Lo que se entendió de la pregunta pendiente.</summary>
    public Intent? PendingIntent { get; init; }
    /// <summary>Comandos de este objetivo, en orden.</summary>
    public required IReadOnlyList<StepOutcome> History { get; init; }
    /// <summary>Última activación anterior a este objetivo: lo que el usuario hizo antes no cuenta como progreso.</summary>
    public long ActivationsBefore { get; init; }
}

/// <summary>Propuesta del agente. No es una autorización.</summary>
public abstract record AgentDecision;

/// <summary>Necesita que el usuario aclare algo.</summary>
/// <param name="Text">Pregunta.</param>
/// <param name="Options">Funcionalidades entre las que elegir, para entender la respuesta.</param>
public sealed record AskDecision(string Text, IReadOnlyList<string>? Options = null) : AgentDecision;

/// <summary>Responde a la pregunta pendiente y después continúa.</summary>
public sealed record AnswerDecision(string Text) : AgentDecision;

/// <summary>La pregunta pendiente es en realidad un objetivo nuevo.</summary>
public sealed record ChangeGoalDecision : AgentDecision;

/// <summary>Propone un comando.</summary>
public sealed record ProposeDecision(string Action, Target? Target, CommandPayload Payload, string? StepId = null, TimeSpan? Timeout = null) : AgentDecision;

/// <summary>Termina este objetivo.</summary>
/// <param name="Text">Texto para el usuario.</param>
/// <param name="GoalReached">El resultado se observó de verdad.</param>
public sealed record ConcludeDecision(string Text, bool GoalReached) : AgentDecision;

/// <summary>Decide un paso cada vez a partir del estado observado.</summary>
public interface IAssistanceAgent
{
    /// <summary>Siguiente decisión.</summary>
    ValueTask<AgentDecision> NextAsync(AssistanceContext context, CancellationToken cancellationToken);
}
