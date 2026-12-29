using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace InteractiveAssistance.Narration;

/// <summary>Adaptador de generación de lotes para el servicio global de Google Cloud Text-to-Speech.</summary>
public sealed class GoogleCloudSpeech : ISpeechSynthesizer, IDisposable
{
    private readonly HttpMessageInvoker transport;
    private readonly Func<string, CancellationToken, ValueTask<string>> token;

    /// <summary>El servidor resuelve un token OAuth de corta duración. Declarar únicamente voces verificadas.</summary>
    public GoogleCloudSpeech(IEnumerable<VoiceSupport> verifiedVoices, Func<string, CancellationToken, ValueTask<string>> token)
        : this(verifiedVoices, token, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    internal GoogleCloudSpeech(IEnumerable<VoiceSupport> verifiedVoices, Func<string, CancellationToken, ValueTask<string>> token,
        HttpMessageHandler handler)
    {
        Voices = verifiedVoices.ToImmutableArray();
        if (Voices.Any(v => v.Format != "audio/mpeg" || v.MaxInputBytes is <= 0 or > 5000 ||
            v.Model != "Neural2" || !v.Voice.StartsWith(v.Locale + "-Neural2-", StringComparison.Ordinal) ||
            v.SampleRateHz <= 0 || v.Ssml != v.Timepoints))
            throw new ArgumentException("Unsupported Google voice.", nameof(verifiedVoices));
        this.token = token ?? throw new ArgumentNullException(nameof(token));
        transport = new(handler);
    }

    /// <inheritdoc/>
    public string Id => "google";

    /// <inheritdoc/>
    public IReadOnlyList<VoiceSupport> Voices { get; }

    /// <inheritdoc/>
    public async Task<SpeechResult> SynthesizeAsync(SpeechRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = request.Profile;
        if (request.CanDispatch?.Invoke() != true || request.CredentialRef is null || p.Provider != Id ||
            string.IsNullOrWhiteSpace(request.Input) || request.Marks.IsDefault ||
            request.IsSsml == request.Marks.IsEmpty ||
            !Voices.Any(v => v.Voice == p.Voice && v.Locale == p.Locale && v.Model == p.Model &&
                v.SampleRateHz == p.SampleRateHz && v.Format == p.Format &&
                p.Rate >= v.MinRate && p.Rate <= v.MaxRate && p.Pitch >= v.MinPitch && p.Pitch <= v.MaxPitch &&
                (request.IsSsml ? v.Ssml && v.Timepoints : v.PlainText) &&
                Encoding.UTF8.GetByteCount(request.Input) <= v.MaxInputBytes))
            throw new InvalidOperationException("Unverified Google synthesis profile.");

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            input = new Dictionary<string, string> { [request.IsSsml ? "ssml" : "text"] = request.Input },
            voice = new { languageCode = p.Locale, name = p.Voice },
            audioConfig = new { audioEncoding = "MP3", sampleRateHertz = p.SampleRateHz, speakingRate = p.Rate, pitch = p.Pitch },
            enableTimePointing = request.IsSsml ? new[] { "SSML_MARK" } : Array.Empty<string>()
        });
        using var message = new HttpRequestMessage(HttpMethod.Post, "https://texttospeech.googleapis.com/v1beta1/text:synthesize");
        string bearer;
        try { bearer = await token(request.CredentialRef, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception) { throw new InvalidOperationException("Google access token unavailable."); }
        if (string.IsNullOrWhiteSpace(bearer) || bearer.Any(c => c is < '!' or > '~'))
            throw new InvalidOperationException("Missing Google access token.");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        message.Content = new ByteArrayContent(body);
        message.Content.Headers.ContentType = new("application/json");
        ct.ThrowIfCancellationRequested();
        if (!request.CanDispatch()) throw new InvalidOperationException("Expired synthesis approval.");
        using var response = await transport.SendAsync(message, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("Google synthesis rejected.", null, response.StatusCode);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("Unexpected synthesis response type.");
        await response.Content.LoadIntoBufferAsync(512 * 1024, ct);
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _) || !root.TryGetProperty("audioContent", out var data) ||
                !data.TryGetBytesFromBase64(out var bytes) || bytes.Length is 0 or > 262144)
                throw new InvalidDataException("Missing or invalid synthesized audio.");
            var marks = ImmutableArray.CreateBuilder<Timepoint>();
            if (root.TryGetProperty("timepoints", out var points))
                foreach (var point in points.EnumerateArray())
                {
                    if (!point.TryGetProperty("markName", out var name) || name.GetString() is not { Length: > 0 } id ||
                        !point.TryGetProperty("timeSeconds", out var seconds) || !seconds.TryGetDouble(out var time))
                    {
                        marks.Clear();
                        break;
                    }
                    marks.Add(new(id, time));
                }
            ct.ThrowIfCancellationRequested();
            return new(ImmutableArray.CreateRange(bytes), marks.ToImmutable());
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid synthesis response.");
        }
    }

    /// <inheritdoc/>
    public void Dispose() => transport.Dispose();
}
