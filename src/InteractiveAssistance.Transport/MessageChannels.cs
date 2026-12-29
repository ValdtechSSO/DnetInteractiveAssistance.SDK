using Sender = SemaTrail.Contracts.Sender;
using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Transport;

/// <summary>El otro extremo envió algo que incumple el contrato. No incluye el contenido.</summary>
public sealed class ProtocolViolationException(ErrorCode error) : Exception($"Protocol violation: {error}.")
{
    /// <summary>Código.</summary>
    public ErrorCode Error { get; } = error;
    /// <summary>Motivo de cierre cuando el canal es WebSocket.</summary>
    public WebSocketCloseStatus CloseStatus { get; init; } = WebSocketCloseStatus.ProtocolError;
}

/// <summary>Canal bidireccional y ordenado de una sesión. La autenticación pertenece a quien lo crea.</summary>
public interface IMessageChannel : IAsyncDisposable
{
    /// <summary>Envía un mensaje. Admite llamadas concurrentes.</summary>
    ValueTask SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default);
    /// <summary>Lee hasta que el otro extremo cierra. Lanza <see cref="ProtocolViolationException"/> ante un mensaje inválido.</summary>
    IAsyncEnumerable<ProtocolMessage> ReadAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>Dos extremos en el mismo proceso. Serializa de verdad, así que prueba el mismo contrato que la red.</summary>
public sealed class InProcessChannel : IMessageChannel
{
    private readonly ChannelWriter<string> writer;
    private readonly ChannelReader<string> reader;

    private readonly Sender sender;
    private InProcessChannel(ChannelWriter<string> writer, ChannelReader<string> reader, Sender sender) =>
        (this.writer, this.reader, this.sender) = (writer, reader, sender);

    /// <summary>Crea los dos extremos conectados.</summary>
    public static (InProcessChannel Client, InProcessChannel Host) CreatePair()
    {
        var up = Channel.CreateBounded<string>(64);
        var down = Channel.CreateBounded<string>(64);
        return (new(up.Writer, down.Reader, Sender.Surface), new(down.Writer, up.Reader, Sender.Controller));
    }

    /// <inheritdoc />
    public ValueTask SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default) =>
        writer.WriteAsync(SemaTrailJson.Serialize(message, sender), cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<ProtocolMessage> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var json in reader.ReadAllAsync(cancellationToken))
            yield return SemaTrailJson.TryDeserialize(json, out var message, out var error, sender == Sender.Surface ? Sender.Controller : Sender.Surface) ? message : throw new ProtocolViolationException(error);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        writer.TryComplete();
        return default;
    }
}

/// <summary>Canal sobre un <see cref="WebSocket"/> ya conectado y autenticado. Un mensaje de texto por mensaje de protocolo.</summary>
public sealed class WebSocketChannel : IMessageChannel
{
    private readonly WebSocketTextChannel text;
    private readonly Sender sender;

    /// <summary>Conecta un ClientWebSocket de la interfaz o un WebSocket aceptado por el host.</summary>
    public WebSocketChannel(WebSocket socket)
        : this(socket, socket is ClientWebSocket ? Sender.Surface : Sender.Controller) { }

    /// <summary>Fija el extremo local al crear el canal, también si el socket está envuelto en un adaptador.</summary>
    public WebSocketChannel(WebSocket socket, Sender sender)
    {
        if (sender is not (Sender.Surface or Sender.Controller))
            throw new ArgumentOutOfRangeException(nameof(sender));
        this.sender = sender;
        text = new(socket);
    }

    /// <inheritdoc />
    public ValueTask SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default) =>
        text.SendAsync(SemaTrailJson.Serialize(message, sender), cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<ProtocolMessage> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var json in text.ReadAllAsync(cancellationToken))
            yield return SemaTrailJson.TryDeserialize(json, out var message, out var error, sender == Sender.Surface ? Sender.Controller : Sender.Surface) ? message : throw new ProtocolViolationException(error);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => text.DisposeAsync();
}

/// <summary>Encuadre WebSocket común. El extremo autenticado determina los mensajes permitidos.</summary>
public sealed class WebSocketTextChannel(WebSocket socket) : IAsyncDisposable
{
    private readonly SemaphoreSlim sending = new(1, 1);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Envía un texto completo y ordenado.</summary>
    public async ValueTask SendAsync(string text, CancellationToken cancellationToken)
    {
        var bytes = Utf8.GetBytes(text);
        if (bytes.Length > ProtocolLimits.MaxMessageBytes) throw new ProtocolViolationException(ErrorCode.InvalidMessage);
        await sending.WaitAsync(cancellationToken);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken); }
        finally { sending.Release(); }
    }

    /// <summary>Recompone fragmentos con límite de bytes antes de decodificar.</summary>
    public async IAsyncEnumerable<string> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var pending = new MemoryStream();
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (received.MessageType == WebSocketMessageType.Close) yield break;
                if (received.MessageType != WebSocketMessageType.Text) throw new ProtocolViolationException(ErrorCode.InvalidMessage) { CloseStatus = WebSocketCloseStatus.InvalidMessageType };
                if (pending.Length + received.Count > ProtocolLimits.MaxMessageBytes) throw new ProtocolViolationException(ErrorCode.InvalidMessage) { CloseStatus = WebSocketCloseStatus.MessageTooBig };
                pending.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage) continue;
                string json;
                try { json = Utf8.GetString(pending.GetBuffer(), 0, (int)pending.Length); }
                catch (DecoderFallbackException) { throw new ProtocolViolationException(ErrorCode.InvalidMessage) { CloseStatus = WebSocketCloseStatus.InvalidPayloadData }; }
                pending.SetLength(0);
                yield return json;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            // Cierre completo: sin esperar la respuesta, el otro extremo lo ve como una conexión perdida.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or InvalidOperationException) { } // el otro extremo ya no está
        }
        socket.Dispose();
    }
}
