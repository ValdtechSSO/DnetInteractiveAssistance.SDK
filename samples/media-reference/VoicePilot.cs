using System.Security.Cryptography;
using System.Text.Json;
using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;
using InteractiveAssistance.Narration;
using static Catalog;

// Laboratorio editorial de un solo lote. No se monta en el servidor ni publica una edición.
internal static class VoicePilot
{
    private static readonly NarrationScope Scope = new(Tenant, App);
    private const decimal Unit = OpenAIRealtimeSpeech.ReservationUsd;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private sealed record Line(string Locale, string? StepId, string Text, string Fingerprint);
    private sealed record Quote(string Provider, string Model, string Voice, string Revision,
        decimal ReservationPerClipUsd, decimal MaxCost, Line[] Inventory);

    private static NarrationEdition EditionFor(Script script, bool expanded)
    {
        var guide = Edition(script);
        if (expanded)
        {
            bool es = script.Locale == "es-ES";
            (string Id, string Text)[] examples =
            [
                ("button", script.Step),
                ("label", es ? "Abre «Configuración» y selecciona «Idioma»." : "Open Settings and select Language."),
                ("negation", es ? "No pulses «Eliminar». Pulsa «Cancelar»." : "Do not select Delete. Select Cancel."),
                ("quantity", es ? "Selecciona 3 de los 12 archivos." : "Select 3 of the 12 files."),
                ("percentage", es ? "Espera a que la carga llegue al 100 %." : "Wait until the upload reaches 100%."),
                ("time", es ? "Programa el aviso para las 15:30." : "Schedule the reminder for 3:30 PM."),
                ("acronym", es ? "Descarga el informe en formato PDF." : "Download the report as a PDF."),
                ("sequence", es ? "Revisa la dirección de correo. Si es correcta, pulsa «Guardar cambios»." :
                    "Check the email address. If it is correct, select Save changes.")
            ];
            var feature = new ProductFeature
            {
                Id = "voice-pilot", Title = script.Title, RequiredCapability = "guide",
                Steps = examples.Select(item => new ProcedureStep
                {
                    Id = item.Id, Explanation = item.Text, Target = new("pilot", item.Id),
                    Completion = new() { Activated = new("pilot", item.Id) }, Status = EvidenceStatus.Declared
                }).ToArray()
            };
            var knowledge = new InMemoryKnowledge(App, Build, [feature]);
            guide = new(new(Tenant, App, Build, script.Locale, null), "voice-pilot-1", knowledge, new LexicalInterpreter(knowledge))
            {
                Catalog = GuideCatalog.Compile("voice-pilot-1", script.Locale, [feature], (_, _) => true)
            };
        }
        var profile = OpenAIRealtimeSpeech.Profile(script.Locale);
        return new(guide, [.. guide.Catalog!.Variants.Select(v => NarrationApproval.Step(Scope, script.Locale, v, profile))]);
    }

    internal static async Task RunAsync(string[] args)
    {
        string? reuse = null;
        if (args is [.., "--expanded", "--reuse", var folderName])
        {
            reuse = Path.GetFullPath(folderName);
            args = args[..^2];
        }
        bool expanded = args.Last() == "--expanded";
        if (expanded) args = args[..^1];
        bool quote = args is ["--quote-marin"];
        bool preview = !expanded && args is ["--preview-marin", _];
        if (!quote && !preview && args is not ["--stage-marin", _, _]) throw new ArgumentException("Invalid voice pilot options.");
        var ffmpeg = Environment.GetEnvironmentVariable("IA_FFMPEG");
        if (!File.Exists(ffmpeg)) throw new InvalidOperationException("Set IA_FFMPEG to the FFmpeg path.");
        var decoder = new FfmpegMp3Decoder(ffmpeg);
        var editions = Scripts.Select(s => EditionFor(s, expanded)).ToArray();
        var counts = new List<RealtimeSpeechUsage>();
        FileStream? journal = null;
        void RecordUsage(RealtimeSpeechUsage usage)
        {
            // Una respuesta posterior puede fallar. Conservar los contadores ya recibidos para la conciliación.
            var output = journal ?? throw new InvalidOperationException("Missing private usage journal.");
            JsonSerializer.Serialize(output, usage);
            output.WriteByte(10);
            output.Flush(true);
            counts.Add(usage);
        }
        string? credential = null;
        var speech = new OpenAIRealtimeSpeech(Scripts.Select(s => s.Locale), ffmpeg, (name, _) =>
            ValueTask.FromResult(name == "development" && credential != null ? credential : throw new InvalidOperationException()))
            { OnUsage = RecordUsage };
        var memory = new MemoryClipStore();
        var generator = new NarrationGenerator(Scope, [speech], memory, decoder);
        var policy = new GenerationPolicy(_ => Unit, Parallelism: 1) { RequiredLocales = ["es-ES", "en-US"], RequireReview = true };
        var inventory = editions.SelectMany(edition => edition.Approvals.Select(approval =>
        {
            var entry = generator.Prepare(edition.Guide.Catalog!, approval);
            return new Line(approval.Locale, approval.StepId, approval.Text, entry.Key.Fingerprint);
        })).DistinctBy(item => item.Fingerprint).ToArray();
        Quote Estimate(Line[] lines) => new(speech.Id, OpenAIRealtimeSpeech.Model, OpenAIRealtimeSpeech.Voice,
            OpenAIRealtimeSpeech.Revision, Unit, lines.Length * Unit, lines);
        static string Bind(object value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
        var seeds = new List<StoredClip>();
        async Task SeedAsync(IClipWriter writer)
        {
            foreach (var clip in seeds)
            {
                await using var staged = await writer.StageAsync(clip.Info.Key, clip.Audio, default);
                await staged.PublishAsync(clip.Info, default);
            }
        }
        if (reuse != null)
        {
            var original = inventory.Where(i => i.StepId == "button").ToArray();
            var expected = Bind(Estimate(original));
            using var result = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Join(reuse, "result.json")));
            if (original.Length != 2 || result.RootElement.GetProperty("Binding").GetString() != expected ||
                result.RootElement.GetProperty("Calls").GetInt32() != 2 || !Directory.Exists(Path.Join(reuse, "clips")))
                throw new InvalidDataException("Expected the original two-clip pilot.");
            using var source = new DirectoryClipStore(Path.Join(reuse, "clips"), Scope);
            foreach (var item in original) seeds.Add(await ReadVerifiedAsync(source, item.Locale, item.Fingerprint));
            await SeedAsync(memory);
        }
        var dry = await NarrationPublisher.OpenAsync(generator, policy);
        var simulation = await dry.SimulateAsync(editions);
        var pending = inventory.Where(i => !seeds.Any(s => s.Info.Key.Fingerprint == i.Fingerprint)).ToArray();
        if (simulation.Calls != 0 || simulation.MaxCost != pending.Length * Unit || inventory.Length != (expanded ? 16 : 2) ||
            !simulation.Variants.Where(v => v.Reusable).Select(v => v.Key).ToHashSet().SetEquals(seeds.Select(s => s.Info.Key)))
            throw new InvalidOperationException("Unexpected inventory.");
        var plan = Estimate(pending);
        var reused = seeds.Select(s => new { s.Info.Key.Fingerprint, s.Info.Sha256 }).ToArray();
        var binding = reuse == null ? Bind(plan) : Bind(new { Plan = plan, Reused = reused });
        if (quote)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Binding = binding, Plan = plan, Reused = reused, simulation.Calls }, Json));
            return;
        }

        async Task<StoredClip> ReadVerifiedAsync(IClipReader source, string locale, string fingerprint)
        {
            var key = new ClipKey(Scope, fingerprint);
            var clip = await source.ReadAsync(key, default) ?? throw new InvalidDataException();
            if (clip.Info.Key != key || clip.Info.Profile != OpenAIRealtimeSpeech.Profile(locale) ||
                clip.Audio.Length != clip.Info.ByteCount || Convert.ToHexStringLower(SHA256.HashData(clip.Audio.AsSpan())) != clip.Info.Sha256 ||
                (await decoder.DecodeAsync(clip.Audio, default)).Duration != clip.Info.Duration)
                throw new InvalidDataException("Invalid Marin sample.");
            return clip;
        }

        if (preview)
        {
            // Solo lectura del lote existente. Jamás se resuelven credenciales ni se genera un clip ausente.
            var folder = Path.GetFullPath(args[1]);
            using var result = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Join(folder, "result.json")));
            if (result.RootElement.GetProperty("Binding").GetString() != binding)
                throw new InvalidDataException("Not the two-clip pilot.");
            using var source = new DirectoryClipStore(Path.Join(folder, "clips"), Scope);
            var target = Path.Join(folder, "playback");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(target);
            else Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var item in inventory)
            {
                var clip = await ReadVerifiedAsync(source, item.Locale, item.Fingerprint);
                var hash = clip.Info.Sha256;
                var file = Path.Join(target, item.Locale + ".mp3");
                if (!File.Exists(file))
                {
                    await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                    await output.WriteAsync(clip.Audio.AsMemory());
                }
                else if (!SHA256.HashData(await File.ReadAllBytesAsync(file)).SequenceEqual(Convert.FromHexString(hash)))
                    throw new InvalidDataException("Different preview already present.");
            }
            await File.WriteAllTextAsync(Path.Join(target, "marin.txt"), binding);
            return;
        }

        // Una autorización fija el contenido completo. Se rechazan carpetas usadas y cambios de inventario.
        var root = Path.GetFullPath(args[1]);
        if (args[2] != binding || Path.Exists(root)) throw new InvalidOperationException("Changed or occupied pilot.");
        credential = ResolveKey("development");
        if (string.IsNullOrWhiteSpace(credential)) throw new InvalidOperationException("Missing server credential.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var now = DateTimeOffset.UtcNow;
        var grants = pending.GroupBy(item => item.Locale).Select(group => new MediaGrant(Tenant, App, Build,
            group.Key, MediaUse.Narration, speech.Id, plan.Model, plan.Revision, "global", "development", binding,
            binding, DateOnly.FromDateTime(now.UtcDateTime), Unit, group.Count() * Unit, [.. group.Select(x => x.Fingerprint)]));
        var approval = new MediaPlan("voice-lab", Guid.NewGuid().ToString("N"), "local-operator", now,
            now.AddMinutes(10), plan.MaxCost, [.. grants]);
        var approvalBytes = JsonSerializer.SerializeToUtf8Bytes(approval, Json);
        approval = MediaPlan.Read(approvalBytes, "voice-lab", now);
        await File.WriteAllBytesAsync(Path.Join(root, "approval.json"), approvalBytes);
        using var ledger = MediaBudget.CreateMirrored(Path.Join(root, "primary"), Path.Join(root, "mirror"), approval, "voice-lab");
        using var store = new DirectoryClipStore(Path.Join(root, "clips"), Scope);
        await SeedAsync(store);
        var live = new NarrationGenerator(Scope, [speech], store, decoder) { Budget = ledger };
        var publisher = await NarrationPublisher.OpenAsync(live, policy);
        var batch = await publisher.SimulateAsync(editions);
        if (batch.MaxCost != plan.MaxCost) throw new InvalidOperationException("Unexpected generation cost.");
        using var usageFile = new FileStream(Path.Join(root, "usage.jsonl"), FileMode.CreateNew, FileAccess.Write);
        journal = usageFile;
        await using var review = await publisher.StageAsync(batch, plan.MaxCost);
        foreach (var script in Scripts) await review.ExportAsync(script.Locale, Path.Join(root, script.Locale));
        var replay = await publisher.SimulateAsync(editions);
        if (replay.MaxCost != 0 || replay.Calls != 0 || publisher.State.Builds.Length != 0)
            throw new InvalidOperationException("Reuse check failed.");
        var report = new
        {
            Binding = binding, batch.Calls, Reused = reused, ledger.CommittedUsd, ledger.Pending, Usage = counts,
            EstimateUsd = counts.Count == batch.Calls ? counts.Sum(c => c.EstimateUsd) : (decimal?)null,
            ReplayMaxCost = replay.MaxCost, Published = false
        };
        await File.WriteAllBytesAsync(Path.Join(root, "result.json"), JsonSerializer.SerializeToUtf8Bytes(report, Json));
        Console.WriteLine(JsonSerializer.Serialize(report));
    }
}
