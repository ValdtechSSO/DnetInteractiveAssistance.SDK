using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Transcription;

/// <summary>Transcripción de archivos completos. Una instancia de servidor por cuenta verificada.</summary>
public sealed class OpenAITranscriber : ISpeechToTextProvider, IDisposable
{
    private readonly HttpMessageInvoker transport;
    private readonly Func<string?> credential;
    private MediaGrant? approved;

    /// <summary>Resuelve la clave en el servidor solo para el perfil autorizado de este período.</summary>
    public static OpenAITranscriber ForGrant(MediaBudget budget, MediaGrant grant, Func<string, string?> resolve) =>
        ForGrant(budget, grant, resolve, null);

    internal static OpenAITranscriber ForGrant(MediaBudget budget, MediaGrant grant, Func<string, string?> resolve,
        HttpMessageHandler? handler)
    {
        if (grant.Use is not (MediaUse.Evaluation or MediaUse.Dictation) || grant.Provider != "openai" ||
            grant.Model != "gpt-transcribe" || grant.Region != "global" ||
            budget.Find(grant.TenantId, grant.AppId, grant.AppVersion, grant.Locale, grant.Use) != grant)
            throw new InvalidOperationException("Missing OpenAI profile approval.");
        string? CurrentKey()
        {
            string? key;
            try { key = resolve(grant.CredentialRef); }
            catch (Exception) { return null; } // El almacén puede incluir secretos en sus errores.
            return budget.Find(grant.TenantId, grant.AppId, grant.AppVersion, grant.Locale, grant.Use) == grant ? key : null;
        }
        return new(CurrentKey, true, handler ?? NewHandler()) { approved = grant };
    }

    internal bool Accepts(MediaGrant grant) => grant.Region == "global" && (approved is null || approved == grant);

    /// <summary>Sin clave o sin aprobación explícita no se anuncia ningún perfil ni se transmite audio.</summary>
    public OpenAITranscriber(string? apiKey, bool verified = false)
        : this(apiKey, verified, NewHandler()) { }

    private static SocketsHttpHandler NewHandler() => new() { AllowAutoRedirect = false, UseCookies = false };
    private static bool ValidKey(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(c => c is < '!' or > '~');

    internal OpenAITranscriber(string? apiKey, bool verified, HttpMessageHandler handler)
        : this(() => apiKey, verified, handler) { }

    private OpenAITranscriber(Func<string?> credential, bool verified, HttpMessageHandler handler)
    {
        this.credential = credential;
        transport = new(handler);
        Profiles = verified && ValidKey(credential())
            ? ImmutableArray.Create(CandidateProfile)
            : [];
    }

    /// <summary>Permite preparar el inventario de evaluación sin credenciales ni consultas de red.</summary>
    public static TranscriptionProfile CandidateProfile { get; } = new("gpt-transcribe",
        [DictationFormat.WebMOpus, DictationFormat.Mp4Aac],
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["es"] = "es", ["es-ES"] = "es", ["es-MX"] = "es",
            ["en"] = "en", ["en-US"] = "en", ["en-GB"] = "en"
        }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase), 2, true, 40, 64, 500);

    /// <inheritdoc/>
    public string Id => "openai";
    /// <inheritdoc/>
    public IReadOnlyList<TranscriptionProfile> Profiles { get; }

    /// <inheritdoc/>
    public async Task<DictationResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct)
    {
        DictationResult Error(DictationError code) => DictationResult.Failure(request.Id, code);
        ct.ThrowIfCancellationRequested();
        if (Profiles.Count != 1 || !ReferenceEquals(Profiles[0], request.Profile) ||
            (approved is not null && request.Reservation != approved)) return Error(DictationError.Unavailable);
        if (request.Clip.Audio.Length > TranscriptionService.MaxBytes) return Error(DictationError.LimitExceeded);

        var key = credential();
        ct.ThrowIfCancellationRequested();
        if (!ValidKey(key)) return Error(DictationError.Unavailable);
        using var message = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var form = new MultipartFormDataContent();
        message.Content = form;
        var webm = request.Clip.Format == DictationFormat.WebMOpus;
        var file = new ReadOnlyMemoryContent(request.Clip.Audio);
        file.Headers.ContentType = new(webm ? "audio/webm" : "audio/mp4");
        form.Add(file, "file", webm ? "clip.webm" : "clip.mp4");
        form.Add(new StringContent(request.Profile.Model), "model");
        form.Add(new StringContent("json"), "response_format");
        foreach (var language in request.Languages) form.Add(new StringContent(language), "languages[]");
        foreach (var term in request.Terms) form.Add(new StringContent(term), "keywords[]");
        if (request.Context is { } prompt) form.Add(new StringContent(prompt), "prompt");

        try
        {
            using var response = await transport.SendAsync(message, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return Error(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => DictationError.Busy,
                    HttpStatusCode.RequestEntityTooLarge => DictationError.LimitExceeded,
                    HttpStatusCode.RequestTimeout => DictationError.Timeout,
                    HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType => DictationError.InvalidClip,
                    >= HttpStatusCode.InternalServerError => DictationError.Uncertain,
                    _ => DictationError.Unavailable
                });
            if (response.Content.Headers.ContentType?.MediaType != "application/json")
                return Error(DictationError.InvalidResponse);
            await response.Content.LoadIntoBufferAsync(65536, ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) ||
                root.TryGetProperty("type", out _) || !root.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String) return Error(DictationError.InvalidResponse);
            ct.ThrowIfCancellationRequested();
            return DictationResult.Final(request.Id, text.GetString());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Error(DictationError.InvalidResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Error(DictationError.Uncertain);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => transport.Dispose();
}
