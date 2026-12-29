using System.Text.Json;
using System.Text.Json.Serialization;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transcription;

internal sealed record Source(string Sample, string File, string Condition, string Reference, string Critical,
    bool Negation, string Origin, string Accent);

internal sealed record Series(string Locale, string? Context, string[] Terms, Source[] Samples);

internal sealed record Entry(string Locale, Source Source, TranscriptionPair Pair, DictationMeasurement Audio)
{
    internal IEnumerable<string> Keys => [Pair.Plain.Fingerprint, Pair.Glossary.Fingerprint];
    internal decimal BillableSeconds => Audio.HasSignal
        ? decimal.Ceiling(Audio.Duration.Ticks / (decimal)TimeSpan.TicksPerSecond) : 0;
}

internal sealed record Batch(string TenantId, string AppId, string AppVersion, string Revision, Series[] Profiles)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, MaxDepth = 12
    };

    internal static Batch Read(string root)
    {
        var path = Path.Combine(root, "batch.json");
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException();
        var batch = JsonSerializer.Deserialize<Batch>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException();
        if (new[] { batch.TenantId, batch.AppId, batch.AppVersion, batch.Revision }.Any(string.IsNullOrWhiteSpace) ||
            batch.Profiles.Length == 0 || batch.Profiles.Any(s => s is null) ||
            batch.Profiles.DistinctBy(s => s.Locale).Count() != batch.Profiles.Length)
            throw new InvalidDataException();
        return batch;
    }

    // Antes del primer envío se comprueba todo el inventario, incluso el último archivo.
    internal async Task<List<Entry>> PrepareAsync(string root, IDictationDecoder decoder, CancellationToken ct)
    {
        var entries = new List<Entry>();
        long totalBytes = 0;
        var keys = new HashSet<string>();
        foreach (var series in Profiles)
        {
            if (series.Samples.Length == 0 || series.Samples.Any(s => s is null) ||
                series.Samples.DistinctBy(s => s.Sample).Count() != series.Samples.Length ||
                series.Terms.Distinct(StringComparer.OrdinalIgnoreCase).Count() != series.Terms.Length)
                throw new InvalidDataException();
            foreach (var source in series.Samples)
            {
                bool control = source.Condition is "silence" or "noise";
                if (string.IsNullOrWhiteSpace(source.Sample) || source.File != Path.GetFileName(source.File) ||
                    (!control && (source.Condition is not ("clean" or "noisy") ||
                        source.Origin is not ("human" or "synthetic") || string.IsNullOrWhiteSpace(source.Reference) ||
                        string.IsNullOrWhiteSpace(source.Critical))) ||
                    (control && (source.Origin != "control" || source.Reference != "" || source.Critical != "" || source.Negation)))
                    throw new InvalidDataException();
                var format = Path.GetExtension(source.File) switch
                {
                    ".webm" => DictationFormat.WebMOpus,
                    ".mp4" => DictationFormat.Mp4Aac,
                    _ => throw new InvalidDataException()
                };
                var info = new FileInfo(Path.Combine(root, source.File));
                if (info.LinkTarget is not null || info.Length is <= 0 or > TranscriptionService.MaxBytes ||
                    (totalBytes += info.Length) > 128 * 1024 * 1024) throw new InvalidDataException();
                var clip = new DictationClip(format, await File.ReadAllBytesAsync(info.FullName, ct));
                var pair = new TranscriptionPair(OpenAITranscriber.CandidateProfile, series.Locale, clip,
                    series.Terms, series.Context);
                var measurement = await decoder.MeasureAsync(clip, ct);
                if (measurement.Duration <= TimeSpan.Zero || measurement.Duration > TimeSpan.FromSeconds(30) ||
                    measurement.HasSignal == (source.Condition == "silence")) throw new InvalidDataException();
                var entry = new Entry(series.Locale, source, pair, measurement);
                if (!entry.Keys.All(keys.Add)) throw new InvalidDataException();
                entries.Add(entry);
            }
        }
        return entries;
    }

    internal MediaPlan Simulation(List<Entry> entries)
    {
        var now = DateTimeOffset.UtcNow;
        return new("local", "simulation", "test", now, now.AddHours(1), 1000,
            [.. entries.GroupBy(e => e.Locale).Select(group => new MediaGrant(TenantId, AppId, AppVersion, group.Key,
                MediaUse.Evaluation, "simulation", OpenAITranscriber.CandidateProfile.Model, Revision, "local",
                "unused", "fixture", "fixture", DateOnly.FromDateTime(now.UtcDateTime), .0045m, 1000,
                [.. group.SelectMany(e => e.Keys)]))]);
    }

    internal void CheckPlan(MediaPlan plan, List<Entry> entries)
    {
        if (plan.Grants.Length != Profiles.Length) throw new InvalidDataException();
        decimal total = 0;
        foreach (var series in entries.GroupBy(e => e.Locale))
        {
            var grant = plan.Grants.Single(g => g.Locale == series.Key);
            var cost = series.Sum(e => e.BillableSeconds * grant.UnitUsd / 60m * 2);
            if (grant.Use != MediaUse.Evaluation || grant.TenantId != TenantId || grant.AppId != AppId ||
                grant.AppVersion != AppVersion || grant.Provider != "openai" || grant.Revision != Revision ||
                grant.Model != OpenAITranscriber.CandidateProfile.Model || grant.Region != "global" ||
                grant.CredentialRef != "OPENAI_API_KEY" || cost > grant.LimitUsd ||
                !grant.Inventory.ToHashSet().SetEquals(series.SelectMany(e => e.Keys)))
                throw new InvalidDataException();
            total += cost;
        }
        if (total > plan.GlobalLimitUsd) throw new InvalidDataException();
    }
}
