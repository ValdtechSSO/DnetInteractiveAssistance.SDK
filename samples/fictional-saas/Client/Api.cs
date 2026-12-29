using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace FictionalSaas.Client;

public sealed record Customer(string Name, string? Email, string Id = "");
public sealed record SessionInfo(string User, bool Demonstration, string? Tab = null);
public sealed record GuideDecision(string Tab, string Decision, string? Challenge);
public sealed record GuideReply(string? Challenge, string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Customer[]))]
[JsonSerializable(typeof(SessionInfo))]
[JsonSerializable(typeof(GuideDecision))]
[JsonSerializable(typeof(GuideReply))]
internal sealed partial class ApiJson : JsonSerializerContext;

/// <summary>Backend del producto. Autoriza por su cuenta: la asistencia no lo sustituye.</summary>
public sealed class Api(HttpClient http)
{
    public async Task<SessionInfo> SessionAsync() => (await http.GetFromJsonAsync("/api/session", ApiJson.Default.SessionInfo))!;
    public async Task<GuideReply?> DecideAsync(GuideDecision decision)
    {
        using var response = await http.PostAsJsonAsync("/api/guide", decision, ApiJson.Default.GuideDecision);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync(ApiJson.Default.GuideReply) : null;
    }

    public async Task<Customer[]> ListAsync() => (await http.GetFromJsonAsync("/api/customers", ApiJson.Default.CustomerArray))!;

    /// <summary>Devuelve <see langword="null"/> si se guardó, o el motivo.</summary>
    public async Task<string?> CreateAsync(Customer customer)
    {
        using var response = await http.PostAsJsonAsync("/api/customers", customer, ApiJson.Default.Customer);
        return response.StatusCode switch
        {
            HttpStatusCode.Created => null,
            HttpStatusCode.Forbidden => "No tienes permiso para crear clientes.",
            HttpStatusCode.BadRequest => "El nombre es obligatorio.",
            _ => "No se pudo guardar.",
        };
    }

    /// <summary>Importa todo o nada. Devuelve <see langword="null"/> si se guardó, o el motivo.</summary>
    public async Task<string?> ImportAsync(Customer[] customers)
    {
        using var response = await http.PostAsJsonAsync("/api/customers/import", customers, ApiJson.Default.CustomerArray);
        return response.StatusCode switch
        {
            HttpStatusCode.NoContent => null,
            HttpStatusCode.Forbidden => "No tienes permiso para importar clientes.",
            _ => "No se pudo importar. No se ha guardado ningún cliente.",
        };
    }
}
