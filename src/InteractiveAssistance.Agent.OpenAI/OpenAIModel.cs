using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;

namespace InteractiveAssistance.Agent.Model;

/// <summary>Crea la puerta al modelo con la misma configuración que usan los demás productos.</summary>
public static class OpenAIModel
{
    /// <summary>Clave del proveedor. En producción, desde un almacén de secretos.</summary>
    public const string ApiKeySetting = "LlmProviderConfig:ApiKey";
    /// <summary>Modelo.</summary>
    public const string ModelSetting = "LlmProviderConfig:InferenceModels:Intent:ModelId";
    /// <summary>Esfuerzo de razonamiento: none, low, medium, high o extraHigh. Vacío, el del modelo.</summary>
    public const string EffortSetting = "LlmProviderConfig:InferenceModels:Intent:ReasoningEffort";
    /// <summary>Dirección de un servicio compatible. Vacía, la de OpenAI.</summary>
    public const string EndpointSetting = "LlmProviderConfig:Endpoint";

    /// <summary>Crea la puerta, o devuelve <see langword="null"/> si no hay clave o modelo: entonces se usa el intérprete léxico.</summary>
    /// <param name="setting">Lee un valor de configuración.</param>
    /// <param name="logs">Registro.</param>
    public static ModelCaller? TryCreate(Func<string, string?> setting, ILoggerFactory logs)
    {
        if (setting(ApiKeySetting) is not { Length: > 0 } key || setting(ModelSetting) is not { Length: > 0 } model) return null;
        // Un valor mal escrito se detecta al arrancar, no en la primera pregunta.
        ReasoningEffort? effort = setting(EffortSetting) is { Length: > 0 } level ? Enum.Parse<ReasoningEffort>(level, ignoreCase: true) : null;
        var options = new OpenAIClientOptions { RetryPolicy = new ClientRetryPolicy(1) }; // el plazo total lo pone ModelCaller
        if (setting(EndpointSetting) is { Length: > 0 } endpoint) options.Endpoint = new Uri(endpoint);
        var client = new ChatClient(model, new ApiKeyCredential(key), options).AsIChatClient();
        return new ModelCaller(new NotStored(client), effort, logs.CreateLogger<ModelCaller>());
    }

    /// <summary>Pide al proveedor que no conserve la conversación.</summary>
    private sealed class NotStored(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            options = options?.Clone() ?? new ChatOptions();
            options.RawRepresentationFactory = _ => new ChatCompletionOptions { StoredOutputEnabled = false };
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
