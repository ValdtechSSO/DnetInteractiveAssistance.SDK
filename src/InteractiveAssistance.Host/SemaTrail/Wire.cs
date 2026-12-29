using System.Net.WebSockets;
using System.Text.Json;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;
using Wire = SemaTrail.Contracts;

namespace InteractiveAssistance.Host;

// El consumidor externo solo puede enviar solicitudes de su rol.
internal static class SemaTrailWire
{
    internal const string Version = Wire.SemaTrailJson.Version;
    internal const long MaxCounter = Wire.SemaTrailJson.MaxCounter;
    internal static readonly string[] Profiles = ["core", "observe", "catalog", "guided"];

    internal static Wire.ConsumerRequest Parse(string text)
    {
        try
        {
            var message = Wire.SemaTrailJson.Read(text, Wire.Sender.Consumer);
            if (message.Body is not Wire.ConsumerRequest request) throw new JsonException();
            return request;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new ProtocolViolationException(ErrorCode.InvalidMessage) { CloseStatus = Rejection(text) };
        }
    }

    // Solo se inspecciona el sobre rechazado para conservar los códigos de cierre del binding.
    // Una solicitud ilegible o sin correlación válida no es una infracción de rol.
    private static WebSocketCloseStatus Rejection(string text)
    {
        try
        {
            var root = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            if (root.ValueKind == JsonValueKind.Object && root.GetPropertyCount() == 2 &&
                root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object &&
                body.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String &&
                ProtocolLimits.IsValidId(id.GetString())) return WebSocketCloseStatus.PolicyViolation;
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { return WebSocketCloseStatus.InvalidPayloadData; }
        return WebSocketCloseStatus.ProtocolError;
    }

    internal static string Encode(Wire.MessageBody message)
    {
        try { return Wire.SemaTrailJson.Write(message, Wire.Sender.Host); }
        catch (JsonException) { throw new ProtocolViolationException(ErrorCode.InvalidMessage); }
    }
}
