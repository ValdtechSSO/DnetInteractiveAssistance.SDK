using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InteractiveAssistance.Host;

/// <summary>Uso autorizado del contenido. Una evaluación nunca autoriza capturas de usuarios.</summary>
public enum MediaUse
{
    /// <summary>Sin permiso.</summary>
    Disabled,
    /// <summary>Inventario cerrado de frases editoriales.</summary>
    Narration,
    /// <summary>Inventario cerrado de muestras de evaluación.</summary>
    Evaluation,
    /// <summary>Dictado confirmado para este despliegue.</summary>
    Dictation
}

/// <summary>Autorización de servidor para una cuenta, variante y versión. No contiene credenciales.</summary>
public sealed record MediaGrant(string TenantId, string AppId, string AppVersion, string Locale,
    MediaUse Use, string Provider, string Model, string Revision, string Region, string CredentialRef,
    string DataApproval, string ProfileApproval, DateOnly PriceDate, decimal UnitUsd, decimal LimitUsd,
    ImmutableArray<string> Inventory)
{
    internal bool Valid(DateTimeOffset now)
    {
        string[] fields = [TenantId, AppId, AppVersion, Locale, Provider, Model, Revision, Region,
            CredentialRef, DataApproval, ProfileApproval];
        if (fields.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 256 || s.Trim() != s || s.Any(char.IsControl)) ||
            Use == MediaUse.Disabled || !Enum.IsDefined(Use) || PriceDate == default ||
            PriceDate > DateOnly.FromDateTime(now.UtcDateTime) || UnitUsd is <= 0 or > 1000000 ||
            LimitUsd <= 0 || Inventory.IsDefault) return false;
        if (Use == MediaUse.Dictation) return Inventory.IsEmpty;
        return !Inventory.IsEmpty && Inventory.Distinct(StringComparer.Ordinal).Count() == Inventory.Length &&
            Inventory.All(s => s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower));
    }
}

/// <summary>Ficha privada del período. Los topes por perfil comparten un máximo global en USD.</summary>
public sealed record MediaPlan(string Environment, string Period, string ApprovedBy, DateTimeOffset StartsAt,
    DateTimeOffset ExpiresAt, decimal GlobalLimitUsd, ImmutableArray<MediaGrant> Grants)
{
    /// <summary>Lectura estricta. Rechaza propiedades desconocidas, repetidas y autorizaciones incompletas.</summary>
    public static MediaPlan Read(ReadOnlySpan<byte> json, string environment, DateTimeOffset now) =>
        Read(json, environment, now, false);

    /// <summary>Permite cargar una ficha vencida para verificar cargos del período cerrado.</summary>
    public static MediaPlan ReadForReconciliation(ReadOnlySpan<byte> json, string environment, DateTimeOffset now) =>
        Read(json, environment, now, true);

    private static MediaPlan Read(ReadOnlySpan<byte> json, string environment, DateTimeOffset now, bool allowExpired)
    {
        var plan = JsonSerializer.Deserialize(json, MediaJson.Default.MediaPlan);
        if (plan is null || !plan.Valid(environment, now, allowExpired)) throw new InvalidDataException("Invalid media approval.");
        return plan;
    }

    internal bool Valid(string environment, DateTimeOffset now, bool allowExpired = false) =>
        !string.IsNullOrWhiteSpace(Environment) && Environment == environment &&
        !string.IsNullOrWhiteSpace(Period) && !string.IsNullOrWhiteSpace(ApprovedBy) &&
        StartsAt != default && StartsAt < ExpiresAt && StartsAt <= now && (allowExpired || now < ExpiresAt) && GlobalLimitUsd > 0 &&
        !Grants.IsDefaultOrEmpty && Grants.All(g => g is not null && g.Valid(now) && g.LimitUsd <= GlobalLimitUsd) &&
        Grants.DistinctBy(g => (g.TenantId, g.AppId, g.AppVersion, g.Locale, g.Use)).Count() == Grants.Length;
}

[JsonSerializable(typeof(MediaPlan))]
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, UseStringEnumConverter = true)]
internal partial class MediaJson : JsonSerializerContext;
