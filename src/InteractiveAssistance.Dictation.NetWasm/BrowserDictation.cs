using System.Collections.Immutable;
using System.Runtime.InteropServices.JavaScript;
using Dnet.NetWasm.Assistance;
using InteractiveAssistance.Dictation;
using NetWasm.UI;

namespace InteractiveAssistance.Browser.NetWasm;

/// <summary>Extensión de dictado de una superficie. Solo se instala con configuración explícita de la página.</summary>
public sealed class BrowserDictation : IDictationPanel
{
    private DictationPanel? panel;
    private BrowserDictation(string app, string build, bool local) =>
        Content = new Slot(() => (panel = new DictationPanel { App = app, BuildId = build, Local = local }).Render());

    /// <summary>No pide permiso, crea sesión ni abre dispositivos.</summary>
    public static BrowserDictation? TryCreate(string appId, string appVersion)
    {
        try { return Capture.Available(appId, appVersion) ? new(appId, appVersion, Capture.Local) : null; }
        catch (JSException) { return null; }
    }

    /// <inheritdoc/>
    public Slot Content { get; }
    /// <inheritdoc/>
    public bool Cancel() => panel?.Cancel() == true;
}

// Una instancia por pulsación. El permiso sigue vivo durante la revisión aunque se suelte el micrófono.
internal sealed class Capture : IDictationService, IDictationPermission, IMicrophoneCoordinator
{
    private readonly JSObject handle;
    private bool closed;
    private readonly CancellationTokenSource revoked = new();
    public CancellationToken Revoked => revoked.Token;
    public DictationId Id { get; private set; }
    public string Locale { get; private set; } = "";
    public ImmutableArray<DictationFormat> Formats { get; private set; }
    public DateTimeOffset Expires { get; private set; }
    public static bool Available(string app, string build) => Js.Available(app, build);
    public static bool Local => Js.IsLocal();

    public Capture(string app, string build, bool local)
    {
        handle = Js.Create(app, build, local);
        _ = ObserveAsync();
    }

    private async Task ObserveAsync()
    {
        try { await Js.Invalidated(handle); }
        catch (JSException) { }
        revoked.Cancel();
    }

    public async Task<IDictationPermission?> AuthorizeAsync(DictationId id, string locale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var parts = (await Js.Authorize(handle, id.Value.ToString("N"), locale)).Split('|');
        if (parts.Length != 2 || !int.TryParse(parts[1], out int remaining) || remaining <= 0 ||
            !Enum.TryParse<DictationFormat>(parts[0], out var format)) return null;
        Id = id;
        Locale = locale;
        Formats = [format];
        Expires = DateTimeOffset.UtcNow.AddMilliseconds(remaining);
        return this;
    }

    public ValueTask<IMicrophoneReservation?> TryReserveAsync(MicrophoneOwner owner, DictationId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new ValueTask<IMicrophoneReservation?>(owner == MicrophoneOwner.Assistant && id == Id &&
            Js.Reserve(handle) ? new Lease(this) : null);
    }

    private sealed class Lease(Capture capture) : IMicrophoneReservation
    {
        public MicrophoneOwner Owner => MicrophoneOwner.Assistant;
        public DictationId Id => capture.Id;
        public CancellationToken Lost => capture.Revoked;
        public void Dispose()
        {
            // Una cancelación durante el permiso o la grabación ya liberó la reserva en JS.
            if (!capture.closed) Js.Release(capture.handle);
        }
    }

    public Task<string> StartAsync() => Js.Start(handle);
    public Task<byte[]> ReadAsync() => Js.Read(handle);
    public string Reason => Js.Reason(handle);
    public void Finish() => Js.Finish(handle);
    public Task<bool> CheckAsync() => Js.Check(handle, Locale);

    public async Task<DictationResult> TranscribeAsync(DictationClip clip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cancel = ct.Register(Close);
        var audio = clip.Audio.ToArray();
        try
        {
            var reply = await Js.Submit(handle, audio);
            if (reply.StartsWith('=')) return DictationResult.Final(Id, reply[1..]);
            return DictationResult.Failure(Id, reply.StartsWith('!') &&
                Enum.TryParse<DictationError>(reply[1..], out var error) && Enum.IsDefined(error) &&
                error != DictationError.None ? error : DictationError.InvalidResponse);
        }
        finally { Array.Clear(audio); }
    }

    public void Close()
    {
        if (closed) return;
        closed = true;
        // close detiene las pistas. Dispose retira la referencia de la tabla de NetWasm.
        try { Js.Close(handle); }
        finally { handle.Dispose(); }
    }
    public ValueTask DisposeAsync() { Close(); return default; }

    private static class Js
    {
        private const string Module = "interactiveassistance.dictation";
        [JSImport("available", Module)] public static extern bool Available(string app, string build);
        [JSImport("isLocal", Module)] public static extern bool IsLocal();
        [JSImport("create", Module)] public static extern JSObject Create(string app, string build, bool local);
        [JSImport("invalidated", Module)] public static extern Task<string> Invalidated(JSObject d);
        [JSImport("authorize", Module)] public static extern Task<string> Authorize(JSObject d, string id, string locale);
        [JSImport("reserve", Module)] public static extern bool Reserve(JSObject d);
        [JSImport("release", Module)] public static extern void Release(JSObject d);
        [JSImport("start", Module)] public static extern Task<string> Start(JSObject d);
        [JSImport("finish", Module)] public static extern void Finish(JSObject d);
        [JSImport("check", Module)] public static extern Task<bool> Check(JSObject d, string locale);
        [JSImport("read", Module)] public static extern Task<byte[]> Read(JSObject d);
        [JSImport("reason", Module)] public static extern string Reason(JSObject d);
        [JSImport("submit", Module)] public static extern Task<string> Submit(JSObject d, byte[] audio);
        [JSImport("close", Module)] public static extern void Close(JSObject d);
    }
}
