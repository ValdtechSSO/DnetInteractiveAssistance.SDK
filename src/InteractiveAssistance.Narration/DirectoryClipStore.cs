using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InteractiveAssistance.Narration;

/// <summary>Almacén privado local de un ámbito. Un único escritor por carpeta, con sustitución atómica del manifiesto.</summary>
public sealed class DirectoryClipStore : IClipRepository, IManifestStore, IDisposable
{
    private sealed record ObjectData(Guid Generation, DateTimeOffset Created, ClipInfo Info, byte[] Audio);
    private readonly string root;
    private readonly NarrationScope scope;
    private readonly FileStream ownership;
    private readonly Lock gate = new();
    private readonly Dictionary<ClipKey, int> references = [];
    private readonly string manifest;
    private bool publisherAttached;
    private readonly Dictionary<ClipKey, (string File, ClipInventory Item)> abandoned = [];

    /// <summary>La aplicación debe excluir esta carpeta de sus rutas públicas y restringir sus permisos al servicio.</summary>
    public DirectoryClipStore(string privateDirectory, NarrationScope scope)
    {
        this.scope = scope;
        root = Path.Combine(Path.GetFullPath(privateDirectory), Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scope))));
        Directory.CreateDirectory(root);
        manifest = Path.Combine(root, "publication.json");
        ownership = new(Path.Combine(root, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        // El bloqueo excluye al escritor anterior. Solo sus temporales, nunca los del proceso vivo.
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.tmp"))
            {
                if (!Regex.IsMatch(Path.GetFileName(path), @"\A(publication\.json|[a-f0-9]{64}\.clip(\.[a-f0-9]{32})?)\.tmp\z"))
                    continue;
                var file = new FileInfo(path);
                var id = Guid.NewGuid();
                var key = new ClipKey(scope, $"temporary-{id:N}");
                abandoned.Add(key, (path, new(key, id, file.LastWriteTimeUtc, checked((int)file.Length), 0)));
            }
        }
        catch { ownership.Dispose(); throw; }
    }

    // Compartir un descriptor de directorio no debe permitir dos coordinadores con referencias distintas.
    internal void AttachPublisher(NarrationScope requested)
    {
        lock (gate)
        {
            Check(requested);
            if (publisherAttached) throw new InvalidOperationException("The archive already has a publisher.");
            publisherAttached = true;
        }
    }

    private void Check(NarrationScope requested)
    {
        ObjectDisposedException.ThrowIf(ownership.SafeFileHandle.IsClosed, this);
        if (scope != requested) throw new InvalidOperationException("Wrong archive scope.");
    }

    private string Location(ClipKey key)
    {
        Check(key.Scope);
        if (key.Fingerprint.Length != 64 || !key.Fingerprint.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Invalid clip key.");
        return Path.Combine(root, key.Fingerprint + ".clip");
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Empty archive object.");
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("Unreadable archive object.", ex); }
    }

    private static void Write<T>(string path, T data, bool replace)
    {
        string temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }

    /// <inheritdoc/>
    public ValueTask<PublicationState?> LoadAsync(NarrationScope requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Check(requested);
        lock (gate) return ValueTask.FromResult(Read<PublicationState>(manifest));
    }

    /// <inheritdoc/>
    public ValueTask CommitAsync(Guid expected, PublicationState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Check(state.Scope);
        lock (gate)
        {
            if ((Read<PublicationState>(manifest)?.Revision ?? Guid.Empty) != expected)
                throw new InvalidOperationException("Stale publication.");
            Write(manifest, state, true);
        }
        return ValueTask.CompletedTask;
    }

    private static ObjectData? LoadObject(ClipKey key, string path)
    {
        var data = Read<ObjectData>(path);
        if (data is not null && (data.Info is null || data.Audio is null || data.Info.Key != key ||
            data.Info.ByteCount != data.Audio.Length || data.Info.Sha256 != Convert.ToHexStringLower(SHA256.HashData(data.Audio))))
            throw new InvalidDataException("Corrupt audio object.");
        return data;
    }

    /// <inheritdoc/>
    public ValueTask<StoredClip?> ReadAsync(ClipKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var data = LoadObject(key, Location(key));
            return ValueTask.FromResult<StoredClip?>(data is null ? null : new(data.Info, [.. data.Audio]));
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IStagedClip> StageAsync(ClipKey key, ImmutableArray<byte> audio, CancellationToken ct)
    {
        var path = Location(key) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(path, audio.AsMemory(), ct);
            return new Stage(this, key, path);
        }
        catch { File.Delete(path); throw; }
    }

    private sealed class Stage(DirectoryClipStore owner, ClipKey key, string path) : IStagedClip
    {
        public async ValueTask<ImmutableArray<byte>> ReadAsync(CancellationToken ct) =>
            [.. await File.ReadAllBytesAsync(path, ct)];

        public async ValueTask PublishAsync(ClipInfo info, CancellationToken ct)
        {
            var audio = await File.ReadAllBytesAsync(path, ct);
            if (info.Key != key || info.ByteCount != audio.Length ||
                info.Sha256 != Convert.ToHexStringLower(SHA256.HashData(audio)))
                throw new InvalidDataException("Staged content changed.");
            lock (owner.gate)
            {
                ct.ThrowIfCancellationRequested();
                var target = owner.Location(key);
                ObjectData? previous;
                bool repair = false;
                try { previous = LoadObject(key, target); }
                catch (InvalidDataException)
                {
                    if (owner.references.ContainsKey(key)) throw;
                    previous = null;
                    repair = true;
                }
                if (previous is null)
                    Write(target, new ObjectData(Guid.NewGuid(), DateTimeOffset.UtcNow, info, audio), repair);
                else if (previous.Info with { Marks = info.Marks } != info || !previous.Info.Marks.SequenceEqual(info.Marks))
                    throw new InvalidOperationException("Conflicting immutable clip.");
            }
        }

        public ValueTask DisposeAsync()
        {
            File.Delete(path);
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc/>
    public ValueTask<IAsyncDisposable> RetainAsync(ClipKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (!File.Exists(Location(key))) throw new FileNotFoundException();
            references[key] = references.GetValueOrDefault(key) + 1;
            return ValueTask.FromResult<IAsyncDisposable>(new Reservation(this, key));
        }
    }

    private sealed class Reservation(DirectoryClipStore owner, ClipKey key) : IAsyncDisposable
    {
        private bool disposed;
        public ValueTask DisposeAsync()
        {
            lock (owner.gate)
            {
                if (!disposed && --owner.references[key] == 0) owner.references.Remove(key);
                disposed = true;
            }
            return ValueTask.CompletedTask;
        }
    }

    private ClipInventory Inventory(ClipKey key)
    {
        var path = Location(key);
        try
        {
            var value = LoadObject(key, path) ?? throw new FileNotFoundException();
            return new(key, value.Generation, value.Created, value.Info.ByteCount, references.GetValueOrDefault(key));
        }
        catch (InvalidDataException)
        {
            var file = new FileInfo(path);
            using var stream = file.OpenRead();
            return new(key, new Guid(SHA256.HashData(stream).AsSpan(0, 16)), file.LastWriteTimeUtc,
                checked((int)file.Length), references.GetValueOrDefault(key));
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<ClipInventory>> ListAsync(NarrationScope requested, CancellationToken ct)
    {
        Check(requested);
        lock (gate)
        {
            var result = abandoned.Values.Where(a => File.Exists(a.File)).Select(a => a.Item).ToList();
            foreach (var path in Directory.EnumerateFiles(root, "*.clip"))
            {
                ct.ThrowIfCancellationRequested();
                result.Add(Inventory(new(scope, Path.GetFileNameWithoutExtension(path))));
            }
            return ValueTask.FromResult<IReadOnlyList<ClipInventory>>(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<bool> TryRetireAsync(ClipInventory candidate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            Check(candidate.Key.Scope);
            if (abandoned.TryGetValue(candidate.Key, out var temporary))
            {
                var fileInfo = new FileInfo(temporary.File);
                if (temporary.Item != candidate || !fileInfo.Exists || fileInfo.LastWriteTimeUtc != candidate.Created ||
                    fileInfo.Length != candidate.ByteCount) return ValueTask.FromResult(false);
                fileInfo.Delete();
                abandoned.Remove(candidate.Key);
                return ValueTask.FromResult(true);
            }
            if (candidate.Key.Fingerprint.StartsWith("temporary-", StringComparison.Ordinal)) return ValueTask.FromResult(false);
            var file = Location(candidate.Key);
            if (!File.Exists(file) || references.ContainsKey(candidate.Key) || candidate.References != 0 ||
                Inventory(candidate.Key).Generation != candidate.Generation) return ValueTask.FromResult(false);
            File.Delete(file);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => ownership.Dispose();
}
