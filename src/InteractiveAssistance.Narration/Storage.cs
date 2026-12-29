using System.Collections.Immutable;

namespace InteractiveAssistance.Narration;

/// <summary>Referencia privada e inmutable. No es una dirección para el cliente.</summary>
public sealed record ClipKey(NarrationScope Scope, string Fingerprint);

/// <summary>Metadatos y marcas del mismo objeto verificado.</summary>
public sealed record ClipInfo(ClipKey Key, VoiceProfile Profile, int ByteCount, string Sha256,
    TimeSpan Duration, ImmutableArray<Timepoint> Marks);

/// <summary>Contenido privado junto a sus metadatos.</summary>
public sealed record StoredClip(ClipInfo Info, ImmutableArray<byte> Audio);

/// <summary>Única capacidad de almacén que necesita un servidor de lectura autorizado.</summary>
public interface IClipReader
{
    /// <summary>Obtiene una copia o vista inmutable de un objeto publicado del ámbito indicado.</summary>
    ValueTask<StoredClip?> ReadAsync(ClipKey key, CancellationToken ct);
}

/// <summary>Escritura exclusiva del generador.</summary>
public interface IClipWriter
{
    /// <summary>Prepara bytes privados sin hacerlos visibles al lector.</summary>
    ValueTask<IStagedClip> StageAsync(ClipKey key, ImmutableArray<byte> audio, CancellationToken ct);
}

/// <summary>Objeto temporal aislado. Al desecharlo se liberan los recursos sin publicar.</summary>
public interface IStagedClip : IAsyncDisposable
{
    /// <summary>Relee el objeto realmente almacenado para verificar integridad y decodificación.</summary>
    ValueTask<ImmutableArray<byte>> ReadAsync(CancellationToken ct);
    /// <summary>Publica exactamente la versión comprobada. Una colisión distinta debe fallar sin sobrescribir.</summary>
    ValueTask PublishAsync(ClipInfo info, CancellationToken ct);
}

/// <summary>Estado observado para limpieza. La generación distingue una recreación con la misma clave.</summary>
public sealed record ClipInventory(ClipKey Key, Guid Generation, DateTimeOffset Created, int ByteCount, int References);

/// <summary>Coordinación privada para trabajos, publicaciones, sesiones y limpieza.</summary>
public interface IClipRetention
{
    /// <summary>Protege una referencia hasta liberar la reserva.</summary>
    ValueTask<IAsyncDisposable> RetainAsync(ClipKey key, CancellationToken ct);
    /// <summary>Inventario completo de un ámbito. Un fallo de enumeración impide la retirada.</summary>
    ValueTask<IReadOnlyList<ClipInventory>> ListAsync(NarrationScope scope, CancellationToken ct);
    /// <summary>Retira solo la generación observada si continúa sin referencias bajo la coordinación del almacén.</summary>
    ValueTask<bool> TryRetireAsync(ClipInventory candidate, CancellationToken ct);
}

/// <summary>Capacidades privadas de un repositorio administrado por un único coordinador de publicación.</summary>
public interface IClipRepository : IClipReader, IClipWriter, IClipRetention;
