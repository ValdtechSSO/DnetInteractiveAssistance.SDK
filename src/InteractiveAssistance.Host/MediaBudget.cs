using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InteractiveAssistance.Host;

/// <summary>Resultado de una reserva anterior al envío al proveedor.</summary>
public enum MediaReservation
{
    /// <summary>Operación no aprobada.</summary>
    Denied,
    /// <summary>Reserva sincronizada a disco.</summary>
    Reserved,
    /// <summary>Esta operación ya pudo haber causado gasto.</summary>
    Duplicate,
    /// <summary>Saldo insuficiente.</summary>
    Exhausted
}

/// <summary>Registro privado para un período en disco local. Un único propietario por archivo.</summary>
public sealed class MediaBudget : IDisposable
{
    private readonly FileStream file;
    private readonly FileStream? mirror;
    private readonly bool reconcileOnly;
    private long length;
    private readonly TimeProvider clock;
    private readonly MediaPlan plan;
    private readonly object gate = new();
    private readonly Dictionary<(int Grant, string Key), (decimal Amount, bool Confirmed)> operations = [];
    private readonly decimal[] totals;
    private decimal total;
    private bool closed;
    private const int RecordBytes = sizeof(int) + 32 + sizeof(decimal) + sizeof(byte);

    /// <summary>Crea un período nuevo de forma exclusiva. Nunca usar como recuperación de un archivo perdido.</summary>
    public static MediaBudget Create(string path, MediaPlan plan, string environment, TimeProvider? clock = null) =>
        new(path, plan, environment, clock ?? TimeProvider.System, FileMode.CreateNew);

    /// <summary>Reabre el período sin crear ni sustituir el registro existente.</summary>
    public static MediaBudget Open(string path, MediaPlan plan, string environment, TimeProvider? clock = null) =>
        new(path, plan, environment, clock ?? TimeProvider.System, FileMode.Open);

    /// <summary>Aprovisiona dos registros privados que se sincronizan antes de autorizar cada envío.</summary>
    public static MediaBudget CreateMirrored(string path, string mirrorPath, MediaPlan plan, string environment,
        TimeProvider? clock = null) =>
        new(path, plan, environment, clock ?? TimeProvider.System, FileMode.CreateNew,
            mirrorPath ?? throw new ArgumentNullException(nameof(mirrorPath)));

    /// <summary>Exige ambas copias íntegras e idénticas antes de permitir gasto.</summary>
    public static MediaBudget OpenMirrored(string path, string mirrorPath, MediaPlan plan, string environment,
        TimeProvider? clock = null, string? expectedCheckpoint = null) =>
        new(path, plan, environment, clock ?? TimeProvider.System, FileMode.Open,
            mirrorPath ?? throw new ArgumentNullException(nameof(mirrorPath)), expectedCheckpoint: expectedCheckpoint);

    /// <summary>Reabre incluso después del cierre. Solo admite liquidar reservas previas.</summary>
    public static MediaBudget OpenForReconciliation(string path, MediaPlan plan, string environment,
        TimeProvider? clock = null, string? mirrorPath = null) =>
        new(path, plan, environment, clock ?? TimeProvider.System, FileMode.Open, mirrorPath, true);

    private static FileStream OpenFile(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Access = FileAccess.ReadWrite, Mode = mode, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && mode == FileMode.CreateNew)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private MediaBudget(string path, MediaPlan plan, string environment, TimeProvider clock, FileMode mode,
        string? mirrorPath = null, bool reconcileOnly = false, string? expectedCheckpoint = null)
    {
        if (!plan.Valid(environment, clock.GetUtcNow(), reconcileOnly)) throw new InvalidDataException("Invalid media approval.");
        this.reconcileOnly = reconcileOnly;
        this.clock = clock;
        this.plan = plan;
        totals = new decimal[plan.Grants.Length];
        var header = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan, MediaJson.Default.MediaPlan));
        // La cabecera distingue el par de un registro individual incluso si falta una copia.
        if (mirrorPath is not null) header = SHA256.HashData((byte[])[1, ..header]);
        try
        {
            file = OpenFile(path, mode);
            if (mirrorPath is not null) mirror = OpenFile(mirrorPath, mode);
            if (mode == FileMode.CreateNew)
            {
                Append(header);
                return;
            }
            length = file.Length;
            if (mirror is not null)
            {
                var hash = Fingerprint(file);
                if (mirror.Length != length || hash != Fingerprint(mirror))
                    throw new InvalidDataException("Media ledger copies differ.");
                if (expectedCheckpoint is not null && hash != expectedCheckpoint)
                    throw new InvalidDataException("Unexpected media checkpoint.");
            }
            file.Position = 0;
            Span<byte> checksum = stackalloc byte[32];
            file.ReadExactly(checksum);
            if (!header.AsSpan().SequenceEqual(checksum)) throw new InvalidDataException("Media plan mismatch.");
            var record = new byte[RecordBytes];
            while (file.Position < file.Length)
            {
                file.ReadExactly(record);
                file.ReadExactly(checksum);
                if (!SHA256.HashData(record).AsSpan().SequenceEqual(checksum))
                    throw new InvalidDataException("Damaged media ledger.");
                using var reader = new BinaryReader(new MemoryStream(record));
                var index = reader.ReadInt32();
                var key = Convert.ToHexStringLower(reader.ReadBytes(32));
                var amount = reader.ReadDecimal();
                var confirmed = reader.ReadBoolean();
                if (index < 0 || index >= totals.Length || amount < 0 ||
                    Check(index, key, amount, confirmed) != MediaReservation.Reserved)
                    throw new InvalidDataException("Inconsistent media ledger.");
                Apply(index, key, amount, confirmed);
            }
        }
        catch
        {
            try { mirror?.Dispose(); }
            finally { file?.Dispose(); }
            MediaMetrics.LedgerFailure();
            throw;
        }
    }

    private void Append(byte[] bytes)
    {
        // En Unix es posible desvincular un archivo abierto sin invalidar su descriptor.
        if (!File.Exists(file.Name) || file.Length != length ||
            (mirror is not null && (!File.Exists(mirror.Name) || mirror.Length != length)))
            throw new InvalidDataException("Missing or incomplete media ledger.");
        if (mirror is not null)
        {
            mirror.Write(bytes);
            mirror.Flush(true);
        }
        file.Write(bytes);
        file.Flush(true);
        length += bytes.Length;
    }

    private static string Fingerprint(FileStream stream)
    {
        stream.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Huella del último estado sincronizado para custodiar fuera de ambos volúmenes.</summary>
    public string Checkpoint()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            try
            {
                var hash = Fingerprint(file);
                if (file.Length != length || (mirror is not null && Fingerprint(mirror) != hash))
                    throw new InvalidDataException("Media ledger changed.");
                return hash;
            }
            catch { Dispose(); MediaMetrics.LedgerFailure(); throw; }
        }
    }

    /// <summary>Con el servidor detenido, repone una copia en una ruta nueva desde el último estado verificado.</summary>
    public static void RestoreCopy(string source, string destination, string expectedCheckpoint)
    {
        try
        {
            using var input = OpenFile(source, FileMode.Open);
            if (Fingerprint(input) != expectedCheckpoint) throw new InvalidDataException("Stale media ledger.");
            using var output = OpenFile(destination, FileMode.CreateNew);
            input.Position = 0;
            input.CopyTo(output);
            output.Flush(true);
            if (Fingerprint(output) != expectedCheckpoint) throw new InvalidDataException("Media restore failed.");
        }
        catch { MediaMetrics.LedgerFailure(); throw; }
    }

    /// <summary>Gasto máximo acumulado, incluidas todas las reservas inciertas.</summary>
    public decimal CommittedUsd { get { lock (gate) return total; } }

    /// <summary>Los permisos de medios nunca deben sobrevivir al período autorizado.</summary>
    public DateTimeOffset ExpiresAt => plan.ExpiresAt;

    /// <summary>Reservas pendientes de conciliación, incluso después de una interrupción.</summary>
    public int Pending { get { lock (gate) return operations.Values.Count(v => !v.Confirmed); } }

    /// <summary>Busca exclusivamente el ámbito autorizado en la ficha vigente.</summary>
    public MediaGrant? Find(string tenant, string app, string version, string locale, MediaUse use)
    {
        lock (gate)
        {
            if (!Live()) return null;
            return plan.Grants.SingleOrDefault(g => g.TenantId == tenant && g.AppId == app &&
                g.AppVersion == version && g.Locale == locale && g.Use == use);
        }
    }

    private bool Live()
    {
        var now = clock.GetUtcNow();
        return !closed && !reconcileOnly && now >= plan.StartsAt && now < plan.ExpiresAt;
    }

    /// <summary>Comprueba el saldo vigente, sin garantizarlo hasta reservar.</summary>
    public decimal Remaining(MediaGrant grant)
    {
        lock (gate)
        {
            int i = plan.Grants.IndexOf(grant);
            return i < 0 || !Live() ? 0 : Math.Min(plan.GlobalLimitUsd - total, grant.LimitUsd - totals[i]);
        }
    }

    /// <summary>Importe comprometido para el perfil durante todo el período.</summary>
    public decimal Committed(MediaGrant grant)
    {
        lock (gate)
        {
            int index = plan.Grants.IndexOf(grant);
            if (index < 0) throw new ArgumentException("Unknown media grant.", nameof(grant));
            return totals[index];
        }
    }

    /// <summary>Reserva una huella aprobada o el identificador aleatorio de un intento de dictado.</summary>
    public MediaReservation Reserve(MediaGrant grant, string operation, decimal maximumUsd) =>
        Write(grant, operation, maximumUsd, false);

    /// <summary>Liquida una única vez con el coste verificado. Nunca permite volver a enviar la operación.</summary>
    public bool Reconcile(MediaGrant grant, string operation, decimal actualUsd) =>
        Write(grant, operation, actualUsd, true) == MediaReservation.Reserved;

    private MediaReservation Write(MediaGrant grant, string operation, decimal amount, bool confirmed)
    {
        MediaReservation outcome;
        decimal delta, balance;
        try
        {
            lock (gate)
            {
                decimal before = total;
                outcome = WriteLocked(grant, operation, amount, confirmed);
                delta = total - before;
                balance = Remaining(grant);
            }
        }
        catch { MediaMetrics.LedgerFailure(); throw; }
        MediaMetrics.RecordBudget(grant.Use, outcome, confirmed, delta, balance);
        return outcome;
    }

    private MediaReservation WriteLocked(MediaGrant grant, string operation, decimal amount, bool confirmed)
    {
        int i = plan.Grants.IndexOf(grant);
        if (closed || i < 0 || string.IsNullOrEmpty(operation) || amount < 0 ||
            (!confirmed && (!Live() || amount == 0))) return MediaReservation.Denied;
        if (grant.Use == MediaUse.Dictation)
        {
            if (!Guid.TryParseExact(operation, "N", out var id) || id == Guid.Empty) return MediaReservation.Denied;
            operation = id.ToString("N");
        }
        else if (!confirmed && !grant.Inventory.Contains(operation)) return MediaReservation.Denied;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(operation));
        var key = Convert.ToHexStringLower(digest);
        // Los registros individuales antiguos aceptaban también identificadores en mayúsculas.
        if (grant.Use == MediaUse.Dictation && mirror is null && !operations.ContainsKey((i, key)))
        {
            var legacy = SHA256.HashData(Encoding.UTF8.GetBytes(operation.ToUpperInvariant()));
            var legacyKey = Convert.ToHexStringLower(legacy);
            if (operations.ContainsKey((i, legacyKey))) (digest, key) = (legacy, legacyKey);
        }
        var outcome = Check(i, key, amount, confirmed);
        if (outcome != MediaReservation.Reserved) return outcome;
        using var buffer = new MemoryStream(RecordBytes);
        using var writer = new BinaryWriter(buffer);
        writer.Write(i);
        writer.Write(digest);
        writer.Write(amount);
        writer.Write(confirmed);
        var record = buffer.ToArray();
        try
        {
            Append([.. record, .. SHA256.HashData(record)]);
            Apply(i, key, amount, confirmed);
        }
        catch { Dispose(); throw; }
        return outcome;
    }

    private MediaReservation Check(int i, string key, decimal amount, bool confirmed)
    {
        bool seen = operations.TryGetValue((i, key), out var prior);
        if (confirmed) return seen && !prior.Confirmed && amount <= prior.Amount
            ? MediaReservation.Reserved : MediaReservation.Denied;
        if (seen) return MediaReservation.Duplicate;
        return amount > 0 && amount <= plan.GlobalLimitUsd - total && amount <= plan.Grants[i].LimitUsd - totals[i]
            ? MediaReservation.Reserved : MediaReservation.Exhausted;
    }

    private void Apply(int i, string key, decimal amount, bool confirmed)
    {
        decimal delta = amount - operations.GetValueOrDefault((i, key)).Amount;
        operations[(i, key)] = (amount, confirmed);
        totals[i] += delta;
        total += delta;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            try { mirror?.Dispose(); }
            finally { file.Dispose(); }
        }
    }
}
