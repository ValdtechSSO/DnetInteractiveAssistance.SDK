using System.Diagnostics;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;

namespace InteractiveAssistance.Narration;

/// <summary>Una selección validada sin llamadas ni gasto. Solo el generador que la preparó puede ejecutarla.</summary>
public sealed class PreparedNarration
{
    internal PreparedNarration(NarrationGenerator owner, ISpeechSynthesizer provider, NarrationApproval approval, SpeechRequest request)
    {
        Owner = owner;
        Provider = provider;
        Approval = approval;
        Request = request;
        Key = new(approval.Scope, NarrationFingerprint.Synthesis(approval, request));
        TextSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(approval.Text)));
    }

    internal NarrationGenerator Owner { get; }
    internal ISpeechSynthesizer Provider { get; }
    internal SpeechRequest Request { get; }
    internal string? AppVersion { get; init; }
    /// <summary>Procedencia y selección que autorizaron esta petición.</summary>
    public NarrationApproval Approval { get; }
    /// <summary>Clave para agrupar trabajos de resultado equivalente.</summary>
    public ClipKey Key { get; }
    /// <summary>Huella UTF-8 de la frase visible sin etiquetas.</summary>
    public string TextSha256 { get; }
    /// <summary>Tamaño de entrada efectivo, incluido el marcado.</summary>
    public int InputBytes => Encoding.UTF8.GetByteCount(Request.Input);
}

/// <summary>Generador de servidor para un solo ámbito. Nunca se conecta a la conversación ni al cliente.</summary>
public sealed class NarrationGenerator
{
    internal readonly NarrationScope scope;
    private readonly Dictionary<string, ISpeechSynthesizer> providers;
    internal readonly IClipWriter writer;
    private readonly IClipDecoder decoder;
    internal readonly int maxClipBytes;
    private readonly TimeSpan timeout;

    /// <summary>Cuotas del lote por despliegue. Con ellas solo se ejecutan selecciones del publicador.</summary>
    public MediaBudget? Budget { get; init; }

    /// <summary>Registra adaptadores explícitos. El límite temporal se aplica a cada petición de síntesis.</summary>
    public NarrationGenerator(NarrationScope scope, IEnumerable<ISpeechSynthesizer> providers, IClipWriter writer,
        IClipDecoder decoder, int maxClipBytes = 256 * 1024, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.AppId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxClipBytes);
        this.scope = scope;
        this.providers = providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
        this.writer = writer;
        this.decoder = decoder;
        this.maxClipBytes = maxClipBytes;
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.timeout, TimeSpan.Zero);
    }

    /// <summary>Comprueba procedencia, perfil y entrada completa antes de reservar o ejecutar un trabajo.</summary>
    public PreparedNarration Prepare(GuideCatalog catalog, NarrationApproval approval) => Prepare(catalog, approval, null);

    internal PreparedNarration Prepare(GuideCatalog catalog, NarrationApproval approval, string? appVersion)
    {
        if (approval.Scope != scope || approval.Snapshot != catalog.Snapshot || approval.Locale != catalog.Locale ||
            string.IsNullOrWhiteSpace(approval.FeatureId) || string.IsNullOrWhiteSpace(approval.Snapshot) ||
            !GuideText.Valid(approval.Text) || !InCatalog(catalog, approval))
            throw new InvalidOperationException("The approved phrase does not match this catalog and scope.");

        var profile = approval.Profile;
        if (string.IsNullOrWhiteSpace(profile.Provider) || !providers.TryGetValue(profile.Provider, out var provider))
            throw new InvalidOperationException("Unknown speech provider.");
        if (!Enum.IsDefined(approval.Policy) || approval.Cues.IsDefault ||
            (approval.Policy == CuePolicy.None) != approval.Cues.IsEmpty)
            throw new InvalidOperationException("Invalid cue policy.");
        bool ssml = !approval.Cues.IsEmpty;
        var support = ValidateVoice(provider, approval, ssml);
        if (provider is OpenAIRealtimeSpeech && profile != OpenAIRealtimeSpeech.Profile(profile.Locale))
            throw new InvalidOperationException("Unsupported Realtime voice profile.");
        var input = ssml ? Markup(approval.Text, approval.Cues) : approval.Text;
        if (Encoding.UTF8.GetByteCount(input) > Math.Min(5000, support.MaxInputBytes))
            throw new InvalidOperationException("Speech input exceeds the UTF-8 limit.");

        return new(this, provider, approval, new(profile, input, ssml, [.. approval.Cues.Select(c => c.Name)]))
            { AppVersion = appVersion };
    }

    internal (MediaGrant Grant, decimal Cost) AuthorizedQuote(PreparedNarration plan)
    {
        var profile = plan.Request.Profile;
        var grant = Budget?.Find(scope.TenantId, scope.AppId, plan.AppVersion ?? "", plan.Approval.Locale, MediaUse.Narration);
        if (grant is null || grant.Provider != profile.Provider || grant.Model != profile.Model ||
            grant.Revision != profile.Revision || !grant.Inventory.Contains(plan.Key.Fingerprint) ||
            (plan.Provider is GoogleCloudSpeech or OpenAIRealtimeSpeech && grant.Region != "global"))
            throw new InvalidOperationException("Missing synthesis approval.");
        // Realtime se reserva por clip, con un máximo de salida por respuesta.
        if (plan.Provider is OpenAIRealtimeSpeech)
        {
            if (grant.UnitUsd < OpenAIRealtimeSpeech.ReservationUsd)
                throw new InvalidOperationException("Insufficient Realtime reservation per clip.");
            return (grant, grant.UnitUsd);
        }
        return (grant, plan.InputBytes * grant.UnitUsd);
    }

    private static bool InCatalog(GuideCatalog catalog, NarrationApproval approval)
    {
        if (approval.StepId is null)
            return !approval.Optional && !approval.WithPurpose &&
                catalog.Closings.TryGetValue(approval.FeatureId, out var closing) && closing == approval.Text;

        var source = new StepSource(approval.Snapshot, approval.FeatureId, approval.StepId);
        return !string.IsNullOrWhiteSpace(approval.StepId) && !catalog.Unverified.Contains(source) &&
            catalog.Match(source, approval.Text) is { } variant &&
            variant.WithPurpose == approval.WithPurpose && variant.Optional == approval.Optional;
    }

    private static VoiceSupport ValidateVoice(ISpeechSynthesizer provider, NarrationApproval approval, bool ssml)
    {
        var p = approval.Profile;
        if (string.IsNullOrWhiteSpace(p.Model) || string.IsNullOrWhiteSpace(p.Voice) ||
            string.IsNullOrWhiteSpace(p.Revision) || string.IsNullOrWhiteSpace(p.Pronunciation) ||
            string.IsNullOrWhiteSpace(p.Locale) || string.IsNullOrWhiteSpace(approval.Locale) ||
            string.IsNullOrWhiteSpace(p.Format) || p.SampleRateHz <= 0 ||
            !double.IsFinite(p.Rate) || p.Rate <= 0 || !double.IsFinite(p.Pitch) ||
            (p.Locale != approval.Locale && (!approval.AllowRegionalVoice ||
                !p.Locale.Split('-')[0].Equals(approval.Locale.Split('-')[0], StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Invalid profile or unapproved regional voice.");

        return provider.Voices.SingleOrDefault(v => v.Model == p.Model && v.Voice == p.Voice && v.Locale == p.Locale &&
            v.Format == p.Format && v.SampleRateHz == p.SampleRateHz && p.Rate >= v.MinRate && p.Rate <= v.MaxRate &&
            p.Pitch >= v.MinPitch && p.Pitch <= v.MaxPitch && (ssml ? v.Ssml && v.Timepoints : v.PlainText))
            ?? throw new InvalidOperationException("Unsupported voice, parameters or input mode.");
    }

    private static string Markup(string text, ImmutableArray<Cue> cues)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var result = new StringBuilder();
        using var xml = XmlWriter.Create(result, new() { OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize });
        xml.WriteStartElement("speak");
        int offset = 0, index = 0, previous = -1;
        foreach (var cue in cues)
        {
            if (cue.Offset <= previous || string.IsNullOrEmpty(cue.Name) || cue.Name.Length > 64 ||
                cue.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') || !names.Add(cue.Name))
                throw new InvalidOperationException("Invalid cue identifier or order.");

            int start = index;
            while (offset < cue.Offset && index < text.Length)
            {
                index += char.IsHighSurrogate(text[index]) ? 2 : 1;
                offset++;
            }
            if (index >= text.Length) throw new InvalidOperationException("Cue outside phrase.");
            xml.WriteString(text[start..index]);
            xml.WriteStartElement("mark");
            xml.WriteAttributeString("name", cue.Name);
            xml.WriteEndElement();
            previous = cue.Offset;
        }
        xml.WriteString(text[index..]);
        xml.WriteEndElement();
        xml.Flush();
        return result.ToString();
    }

    /// <summary>Sintetiza una vez. Publica el objeto privado tras releer, decodificar y validar sus marcas.</summary>
    public Task<ClipInfo> GenerateAsync(PreparedNarration plan, CancellationToken ct = default) =>
        GenerateAsync(plan, null, ct);

    internal async Task<ClipInfo> GenerateAsync(PreparedNarration plan, Action? onReserved, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var outcome = MediaOutcome.Error;
        try
        {
            var clip = await GenerateCoreAsync(plan, onReserved, ct).ConfigureAwait(false);
            outcome = MediaOutcome.Success;
            return clip;
        }
        catch (OperationCanceledException)
        {
            outcome = ct.IsCancellationRequested ? MediaOutcome.Discarded : MediaOutcome.Timeout;
            throw;
        }
        finally { MediaMetrics.Record(MediaUse.Narration, outcome, Stopwatch.GetElapsedTime(start)); }
    }

    private async Task<ClipInfo> GenerateCoreAsync(PreparedNarration plan, Action? onReserved, CancellationToken ct)
    {
        if (plan.Owner != this) throw new InvalidOperationException("Different generator.");
        ct.ThrowIfCancellationRequested();
        var request = plan.Request;
        if (Budget is not null || plan.Provider is GoogleCloudSpeech or OpenAIRealtimeSpeech)
        {
            var (grant, cost) = AuthorizedQuote(plan);
            if (Budget!.Reserve(grant, plan.Key.Fingerprint, cost) != MediaReservation.Reserved)
                throw new InvalidOperationException("Synthesis reservation denied.");
            request = request with { CredentialRef = grant.CredentialRef, CanDispatch = () =>
                Budget.Find(scope.TenantId, scope.AppId, plan.AppVersion!, plan.Approval.Locale, MediaUse.Narration) == grant };
        }
        SpeechResult result;
        onReserved?.Invoke();
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(timeout);
            result = await plan.Provider.SynthesizeAsync(request, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
        }
        if (request.CanDispatch?.Invoke() == false) throw new InvalidOperationException("Expired synthesis approval.");
        if (result.Audio.IsDefaultOrEmpty || result.Audio.Length > maxClipBytes)
            throw new InvalidDataException("Invalid clip size.");

        var checksum = Convert.ToHexStringLower(SHA256.HashData(result.Audio.AsSpan()));
        await using var staged = await writer.StageAsync(plan.Key, result.Audio, ct).ConfigureAwait(false);
        var bytes = await staged.ReadAsync(ct).ConfigureAwait(false);
        if (bytes.IsDefaultOrEmpty || bytes.Length != result.Audio.Length || Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan())) != checksum)
            throw new InvalidDataException("Staged clip integrity mismatch.");

        var clip = await decoder.DecodeAsync(bytes, ct).ConfigureAwait(false);
        var profile = plan.Request.Profile;
        if (clip.Format != profile.Format || clip.SampleRateHz != profile.SampleRateHz || clip.Duration <= TimeSpan.Zero)
            throw new InvalidDataException("Unexpected audio format, sample rate or duration.");

        var marks = ValidateMarks(plan, result.Marks, clip.Duration);
        var info = new ClipInfo(plan.Key, profile, bytes.Length, checksum, clip.Duration, marks);
        ct.ThrowIfCancellationRequested();
        await staged.PublishAsync(info, ct).ConfigureAwait(false);
        return info;
    }

    internal async Task<bool> ReusableAsync(StoredClip clip, PreparedNarration plan, CancellationToken ct)
    {
        var info = clip.Info;
        if (info.Key != plan.Key || info.Profile != plan.Approval.Profile || clip.Audio.IsDefaultOrEmpty ||
            info.ByteCount != clip.Audio.Length || info.ByteCount > maxClipBytes ||
            Convert.ToHexStringLower(SHA256.HashData(clip.Audio.AsSpan())) != info.Sha256) return false;
        var decoded = await decoder.DecodeAsync(clip.Audio, ct).ConfigureAwait(false);
        return decoded.Duration == info.Duration && info.Duration > TimeSpan.Zero &&
            decoded.Format == info.Profile.Format && decoded.SampleRateHz == info.Profile.SampleRateHz &&
            !info.Marks.IsDefault && ValidateMarks(plan, info.Marks, info.Duration).SequenceEqual(info.Marks);
    }

    private static ImmutableArray<Timepoint> ValidateMarks(PreparedNarration plan, ImmutableArray<Timepoint> marks, TimeSpan duration)
    {
        var expected = plan.Request.Marks;
        if (expected.IsEmpty) return [];
        bool valid = !marks.IsDefault && marks.Length == expected.Length;
        double previous = -1;
        for (int i = 0; valid && i < expected.Length; i++)
        {
            var point = marks[i];
            valid = point is not null && point.Name == expected[i] && double.IsFinite(point.Seconds)
                && point.Seconds >= 0 && point.Seconds > previous && point.Seconds < duration.TotalSeconds;
            if (valid) previous = point!.Seconds;
        }
        if (valid) return marks;
        if (plan.Approval.Policy == CuePolicy.Required) throw new InvalidDataException("Missing or invalid required timepoints.");
        return [];
    }
}
