using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace InteractiveAssistance.Agent.Model;

/// <summary>Una pregunta al modelo. El esquema es estricto y la entrada son datos no confiables.</summary>
/// <param name="Kind">Nombre corto de la operación, para el esquema y las métricas.</param>
/// <param name="Instructions">Instrucciones fijas. No incluyen nada del usuario ni del producto.</param>
/// <param name="Schema">JSON Schema de la respuesta.</param>
/// <param name="Input">Datos en JSON.</param>
public sealed record ModelCall(string Kind, string Instructions, JsonElement Schema, string Input)
{
    /// <summary>Bytes de entrada admitidos. Por encima no se llama.</summary>
    public int MaxInputBytes { get; init; } = 48_000;
    /// <summary>Tokens de salida, incluido el razonamiento.</summary>
    public int MaxOutputTokens { get; init; } = 4_000;
    /// <summary>Plazo total.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Resultado de una llamada.</summary>
/// <param name="Value">Respuesta, si llegó completa y con la forma pedida.</param>
/// <param name="Outcome">ok, timeout, provider_error, incomplete, invalid_answer o input_limit.</param>
/// <param name="Model">Modelo que respondió, según el proveedor.</param>
/// <param name="InputTokens">Tokens de entrada facturados.</param>
/// <param name="OutputTokens">Tokens de salida facturados.</param>
/// <param name="Elapsed">Duración.</param>
public sealed record ModelAnswer<T>(T? Value, string Outcome, string? Model, long InputTokens, long OutputTokens, TimeSpan Elapsed) where T : class;

/// <summary>
/// Única puerta al proveedor. No da herramientas ni historial, y lo que devuelve es una propuesta que comprueba quien llama. No registra
/// entradas ni respuestas.
/// </summary>
/// <param name="client">Cliente del proveedor, con su clave y su modelo.</param>
/// <param name="effort">Esfuerzo de razonamiento, o el que tenga el modelo por defecto.</param>
/// <param name="log">Registro de fallos, sin contenido.</param>
public sealed partial class ModelCaller(IChatClient client, ReasoningEffort? effort, ILogger<ModelCaller> log)
{
    /// <summary>Nombre del medidor: llamadas, tokens y duración por operación y resultado.</summary>
    public const string MeterName = "InteractiveAssistance.Agent.Model";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Tokens = Meter.CreateCounter<long>("assistance.model.tokens");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("assistance.model.duration", "ms");

    /// <summary>Pregunta. Solo lanza si cancela quien llama; el resto de fallos llegan en <see cref="ModelAnswer{T}.Outcome"/>.</summary>
    public async Task<ModelAnswer<T>> AskAsync<T>(ModelCall call, JsonTypeInfo<T> type, CancellationToken cancellationToken) where T : class
    {
        var watch = Stopwatch.StartNew();
        ChatResponse? response = null;
        ModelAnswer<T> Finish(string outcome, T? value = null)
        {
            var (input, output) = (response?.Usage?.InputTokenCount ?? 0, response?.Usage?.OutputTokenCount ?? 0);
            KeyValuePair<string, object?> kind = new("kind", call.Kind), result = new("outcome", outcome);
            Tokens.Add(input, kind, result, new("direction", "input"));
            Tokens.Add(output, kind, result, new("direction", "output"));
            Duration.Record(watch.Elapsed.TotalMilliseconds, kind, result);
            if (outcome is not ("ok" or "provider_error")) Unusable(call.Kind, outcome);
            return new(value, outcome, response?.ModelId, input, output, watch.Elapsed);
        }

        if (Encoding.UTF8.GetByteCount(call.Input) > call.MaxInputBytes) return Finish("input_limit");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(call.Timeout);
        try
        {
            var options = new ChatOptions
            {
                MaxOutputTokens = call.MaxOutputTokens,
                ResponseFormat = ChatResponseFormat.ForJsonSchema(call.Schema, call.Kind),
                AdditionalProperties = new() { ["strict"] = true },
            };
            if (effort is { } level) options.Reasoning = new ReasoningOptions { Effort = level };
            // WaitAsync: el plazo se respeta aunque el cliente del proveedor tarde en atender la cancelación.
            response = await client.GetResponseAsync([new(ChatRole.System, call.Instructions), new(ChatRole.User, call.Input)], options, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Finish("timeout"); }
        catch (Exception e) // cada proveedor lanza sus propios tipos
        {
            ProviderFailed(call.Kind, e.GetType().Name);
            return Finish("provider_error");
        }

        // Una respuesta cortada o rechazada puede contener JSON a medias.
        if (response.FinishReason != ChatFinishReason.Stop) return Finish("incomplete");
        try { return JsonSerializer.Deserialize(response.Text, type) is { } value ? Finish("ok", value) : Finish("invalid_answer"); }
        catch (JsonException) { return Finish("invalid_answer"); }
    }

    /// <summary>Anota qué regla descartó una respuesta bien formada, nunca su contenido.</summary>
    public void Rejected(string kind, string rule) => RuleRejected(kind, rule);

    [LoggerMessage(LogLevel.Warning, "Model answer unusable ({Kind}, {Outcome})")]
    private partial void Unusable(string kind, string outcome);
    [LoggerMessage(LogLevel.Warning, "Model provider failed ({Kind}, {Type})")]
    private partial void ProviderFailed(string kind, string type);
    [LoggerMessage(LogLevel.Warning, "Model answer rejected ({Kind}, {Rule})")]
    private partial void RuleRejected(string kind, string rule);
}
