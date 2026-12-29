using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using SemaTrail.Contracts.Runtime;
using InteractiveAssistance.Transport;

namespace InteractiveAssistance.Browser.NetWasm;

/// <summary>
/// Canal sobre el WebSocket del navegador. <c>ClientWebSocket</c> compila en NetWasm, pero usa sockets WASI que un navegador no tiene.
/// </summary>
public sealed class BrowserWebSocketChannel : IMessageChannel
{
    private readonly JSObject connection;
    private bool closed;

    private BrowserWebSocketChannel(JSObject connection) => this.connection = connection;

    /// <summary>Conecta. El navegador adjunta la cookie de sesión del producto. Lanza <see cref="IOException"/> si no puede.</summary>
    public static async ValueTask<BrowserWebSocketChannel> ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
    {
        if (endpoint.Scheme is not ("ws" or "wss")) throw new ArgumentException("The endpoint must use ws or wss.", nameof(endpoint));
        try { return new(await BrowserOpening.OpenAsync(endpoint.AbsoluteUri, url => Js.Open(url), value => Js.Close(value), cancellationToken)); }
        catch (JSException) { throw new IOException("The assistance host is not reachable."); }
    }

    /// <inheritdoc />
    public ValueTask SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default)
    {
        if (closed || !Js.Send(connection, SemaTrailJson.Serialize(message, SemaTrail.Contracts.Sender.Surface))) throw new IOException("The connection is closed.");
        return default;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ProtocolMessage> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await Js.Receive(connection).WaitAsync(cancellationToken) is { Length: > 0 } json)
            yield return SemaTrailJson.TryDeserialize(json, out var message, out var error, SemaTrail.Contracts.Sender.Controller) ? message : throw new ProtocolViolationException(error);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // El objeto JS no se libera aquí: puede quedar una lectura pendiente, que termina con el cierre.
        if (!closed) Js.Close(connection);
        closed = true;
        return default;
    }

    private static class Js
    {
        private const string Module = "interactiveassistance.websocket";

        [JSImport("open", Module)]
        public static extern Task<JSObject> Open(string url);

        [JSImport("send", Module)]
        public static extern bool Send(JSObject connection, string text);

        [JSImport("receive", Module)]
        public static extern Task<string> Receive(JSObject connection);

        [JSImport("close", Module)]
        public static extern void Close(JSObject connection);
    }
}
