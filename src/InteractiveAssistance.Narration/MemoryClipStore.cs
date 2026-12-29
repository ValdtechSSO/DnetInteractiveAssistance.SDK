using System.Collections.Immutable;
using System.Security.Cryptography;

namespace InteractiveAssistance.Narration;

/// <summary>Almacén privado en memoria para el piloto. Las lecturas sobreviven a la retirada del índice.</summary>
public sealed class MemoryClipStore(TimeProvider? clock = null) : IClipRepository
{
    private sealed class Entry(StoredClip clip, DateTimeOffset created)
    {
        internal readonly StoredClip Clip = clip;
        internal readonly Guid Generation = Guid.NewGuid();
        internal readonly DateTimeOffset Created = created;
        internal int References;
    }

    private readonly Dictionary<ClipKey, Entry> entries = [];
    private readonly Lock gate = new();

    /// <inheritdoc/>
    public ValueTask<StoredClip?> ReadAsync(ClipKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return ValueTask.FromResult(entries.GetValueOrDefault(key)?.Clip);
    }

    /// <inheritdoc/>
    public ValueTask<IStagedClip> StageAsync(ClipKey key, ImmutableArray<byte> audio, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (audio.IsDefaultOrEmpty) throw new InvalidDataException("Empty clip.");
        return ValueTask.FromResult<IStagedClip>(new Stage(this, key, audio));
    }

    private sealed class Stage(MemoryClipStore owner, ClipKey key, ImmutableArray<byte> audio) : IStagedClip
    {
        private bool disposed;

        public ValueTask<ImmutableArray<byte>> ReadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            return ValueTask.FromResult(audio);
        }

        public ValueTask PublishAsync(ClipInfo info, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (info.Key != key || info.ByteCount != audio.Length ||
                info.Sha256 != Convert.ToHexStringLower(SHA256.HashData(audio.AsSpan())))
                throw new InvalidDataException("Clip integrity mismatch.");

            lock (owner.gate)
            {
                ct.ThrowIfCancellationRequested();
                if (owner.entries.TryGetValue(key, out var existing))
                {
                    var prior = existing.Clip.Info;
                    if (prior with { Marks = info.Marks } != info || !prior.Marks.SequenceEqual(info.Marks) ||
                        !existing.Clip.Audio.AsSpan().SequenceEqual(audio.AsSpan()))
                        throw new InvalidOperationException("Conflicting immutable clip.");
                }
                else owner.entries.Add(key, new(new(info, audio), owner.Now));
                disposed = true;
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    /// <inheritdoc/>
    public ValueTask<IAsyncDisposable> RetainAsync(ClipKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var entry = entries[key];
            entry.References++;
            return ValueTask.FromResult<IAsyncDisposable>(new Reservation(this, entry));
        }
    }

    private sealed class Reservation(MemoryClipStore owner, Entry entry) : IAsyncDisposable
    {
        private bool released;
        public ValueTask DisposeAsync()
        {
            lock (owner.gate)
            {
                if (!released) entry.References--;
                released = true;
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<ClipInventory>> ListAsync(NarrationScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return ValueTask.FromResult<IReadOnlyList<ClipInventory>>([.. entries.Where(p => p.Key.Scope == scope)
                .Select(p => new ClipInventory(p.Key, p.Value.Generation, p.Value.Created,
                    p.Value.Clip.Info.ByteCount, p.Value.References))]);
    }

    /// <inheritdoc/>
    public ValueTask<bool> TryRetireAsync(ClipInventory candidate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return ValueTask.FromResult(candidate.References == 0 && entries.TryGetValue(candidate.Key, out var entry)
                && entry.Generation == candidate.Generation && entry.References == 0 && entries.Remove(candidate.Key));
    }
}
