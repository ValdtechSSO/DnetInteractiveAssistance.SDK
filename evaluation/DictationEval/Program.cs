using System.Diagnostics;
using System.Text.Json;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transcription;

if (args is not (["prepare" or "simulate", _] or ["provision", _, _] or ["run", _, _, "--send-approved"]))
{
    Console.Error.WriteLine("DictationEval prepare|simulate DIR  /  provision DIR ENV  /  run DIR ENV --send-approved");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var ct = stop.Token;
string stage = "configuración";
try
{
    var root = Path.GetFullPath(args[1]);
    var batch = Batch.Read(root);
    bool simulate = args[0] == "simulate";
    var approved = args.Length >= 3
        ? MediaPlan.Read(File.ReadAllBytes(Path.Combine(root, "plan.json")), args[2], DateTimeOffset.UtcNow)
        : null;
    string ffmpeg = Environment.GetEnvironmentVariable("IA_FFMPEG") ?? throw new InvalidDataException();
    string probe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
    var decoder = new FfmpegDictationDecoder(ffmpeg, probe);
    stage = "validación de formatos, muestras y vocabulario";
    var versions = new { ffmpeg = await VersionAsync(ffmpeg, ct), ffprobe = await VersionAsync(probe, ct) };
    var entries = await batch.PrepareAsync(root, decoder, ct);
    Console.WriteLine($"{entries.Count} clips, {entries.Count * 2} pasadas, {entries.Count(e => e.Audio.Duration.TotalSeconds > 10)} clips largos.");
    if (args[0] == "prepare")
    {
        stage = "escritura del inventario";
        using var inventory = CreatePrivate(root, "inventory.json");
        var profiles = entries.GroupBy(e => e.Locale).Select(group => new
        {
            group.Key, clips = group.Count(), maxBillableSeconds = group.Sum(e => 2 * e.BillableSeconds),
            inventory = group.SelectMany(e => e.Keys)
        });
        JsonSerializer.Serialize(inventory, new { batch.TenantId, batch.AppId, batch.AppVersion, batch.Revision,
            OpenAITranscriber.CandidateProfile.Model, versions, profiles }, Batch.Json);
        Console.WriteLine("Inventario privado preparado. Sin llamadas de red.");
        return 0;
    }

    stage = "autorización del lote y límites de gasto";
    if (approved is not null) batch.CheckPlan(approved, entries);
    var plan = approved ?? batch.Simulation(entries);
    var ledger = Path.Combine(root, simulate ? "simulation.ledger" : "evaluation.ledger");
    if (args[0] == "provision")
    {
        using var created = MediaBudget.Create(ledger, plan, args[2]);
        Console.WriteLine("Registro de evaluación creado. Sin llamadas de red.");
        return 0;
    }
    using var budget = simulate ? MediaBudget.Create(ledger, plan, "local") : MediaBudget.Open(ledger, plan, args[2]);
    if (budget.CommittedUsd != 0 || budget.Pending != 0) throw new InvalidOperationException();
    var key = simulate ? null : Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (!simulate && string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException();
    stage = "creación del archivo privado de resultados";
    using var output = CreatePrivate(root, simulate ? "simulation.jsonl" : "observations.jsonl");
    stage = "evaluación de muestras";
    int calls = 0;
    foreach (var group in entries.GroupBy(e => e.Locale))
    {
        var grant = plan.Grants.Single(g => g.Locale == group.Key);
        using var account = simulate ? null : OpenAITranscriber.ForGrant(budget, grant, _ => key);
        ISpeechToTextProvider provider = simulate ? new Simulation() : account!;
        if (provider.Profiles.Count == 0) throw new InvalidOperationException();
        int index = 0;
        foreach (var entry in group)
        {
            var s = entry.Source;
            // Alternar el orden de las parejas para repartir calentamiento y variaciones de red.
            bool first = index++ % 2 == 0;
            foreach (bool glossary in new[] { first, !first })
            {
                ct.ThrowIfCancellationRequested();
                var sample = glossary ? entry.Pair.Glossary : entry.Pair.Plain;
                var observed = await sample.EvaluateMeasuredAsync(provider, decoder, budget, grant, ct);
                if (observed.Dispatched) calls++;
                var row = new
                {
                    provider = provider.Id, grant.Model, grant.Revision, versions,
                    entry.Locale, s.Sample, s.Condition, s.Origin, s.Accent, s.Reference, s.Critical, s.Negation,
                    entry.Pair.AudioSha256, sample.Fingerprint, glossary, seconds = observed.Duration.TotalSeconds,
                    decodeMs = observed.DecodeTime.TotalMilliseconds, providerMs = observed.ProviderTime.TotalMilliseconds,
                    serverMs = observed.ServerTime.TotalMilliseconds, observed.Dispatched, observed.ReservedUsd,
                    error = observed.Result.Error.ToString(), draft = observed.Result.Draft ?? ""
                };
                JsonSerializer.Serialize(output, row, Batch.Json);
                output.WriteByte(10);
                output.Flush(true);
                if (observed.Result.Error is not (DictationError.None or DictationError.NoSpeech))
                    throw new InvalidOperationException();
            }
        }
    }
    Console.WriteLine(simulate ? $"Simulación local. {calls} respuestas simuladas, 0 USD reales."
        : $"{calls} llamadas. Reserva de {budget.CommittedUsd} USD pendiente de conciliación.");
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Evaluación cancelada. Conserva el registro de reservas.");
    return 130;
}
catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or JsonException
    or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OverflowException)
{
    Console.Error.WriteLine($"Lote detenido durante {stage}. Revisa la entrada y conserva los archivos de gasto y resultados.");
    return 1;
}

static FileStream CreatePrivate(string root, string name)
{
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    return new(Path.Combine(root, name), options);
}

static async Task<string> VersionAsync(string path, CancellationToken ct)
{
    using var process = Process.Start(new ProcessStartInfo(path, "-version")
        { RedirectStandardOutput = true, UseShellExecute = false }) ?? throw new InvalidOperationException();
    var info = await process.StandardOutput.ReadToEndAsync(ct);
    await process.WaitForExitAsync(ct);
    if (process.ExitCode != 0) throw new InvalidDataException();
    return info.Split('\n')[0].Trim();
}

internal sealed class Simulation : ISpeechToTextProvider
{
    public string Id => "simulation";
    public IReadOnlyList<TranscriptionProfile> Profiles => [OpenAITranscriber.CandidateProfile];
    public Task<DictationResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // La respuesta fija permite detectar falsas activaciones ante ruido. No recibe la referencia.
        return Task.FromResult(DictationResult.Final(request.Id, "SIMULATION"));
    }
}
