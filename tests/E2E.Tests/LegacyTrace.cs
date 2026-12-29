using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Collections.Concurrent;
using System.Text.Json;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Microsoft.Playwright;

namespace E2E.Tests;

/// <summary>Observa la conexión real de una sola página del SaaS ficticio. No interviene en el transporte.</summary>
internal sealed class LegacyTrace
{
    private readonly ConcurrentQueue<(string Direction, string Json)> frames = new();
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LegacyTrace(IPage page)
    {
        page.WebSocket += (_, socket) =>
        {
            if (new Uri(socket.Url).AbsolutePath != "/assistance") return;
            socket.FrameSent += (_, frame) => frames.Enqueue(("client", frame.Text ?? ""));
            socket.FrameReceived += (_, frame) => frames.Enqueue(("host", frame.Text ?? ""));
            socket.Close += (_, _) => closed.TrySetResult();
        };
    }

    public async Task<ProtocolMessage[]> ReadAsync(string scenario)
    {
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var records = frames.ToArray();
        var messages = records.Select(frame =>
        {
            Assert.True(SemaTrailJson.TryDeserialize(frame.Json, out var message, out var error), error.ToString());
            Assert.Equal(message is SessionReady or AgentCommand or Cancel ? "host" : "client", frame.Direction);
            return message;
        }).ToArray();
        var start = Assert.IsType<SessionStart>(messages[0]);
        Assert.Equal("fictional-saas", start.AppId);
        Assert.Equal("0.7.0", start.SchemaVersion);
        Assert.Equal(AssistanceMode.Guided, Assert.IsType<SessionReady>(messages[1]).Mode);
        // El socket es dúplex. Una orden en tránsito puede llegar después de que el cliente envíe Stop.
        // El cliente no debe acusar recibo ni ejecutar nada más en esa sesión.
        var end = Assert.Single(messages.OfType<SessionEnd>());
        Assert.Null(end.Error);
        Assert.All(records.Skip(Array.IndexOf(messages, end) + 1), frame => Assert.Equal("host", frame.Direction));
        Assert.All(messages, m => Assert.Equal(start.SessionId, m.SessionId));
        Assert.DoesNotContain(messages.OfType<AgentCommand>(), c => ModePolicy.IsOperational(c.Action));
        Assert.DoesNotContain(records, r => r.Json.Contains("Inventada", StringComparison.Ordinal));

        // Los renders cambian la revisión y el número de reintentos, pero no el recorrido semántico.
        var fixture = Path.Combine(AppContext.BaseDirectory, "legacy-1.0", scenario + ".jsonl");
        var baseline = File.ReadLines(fixture).Select(line =>
        {
            using var record = JsonDocument.Parse(line);
            Assert.True(SemaTrailJson.TryDeserialize(record.RootElement.GetProperty("message").GetRawText().Replace("\"schemaVersion\":\"1.0\"", "\"schemaVersion\":\"0.7.0\""), out var message, out _));
            return message;
        });
        Assert.Equal(Highlights(baseline), Highlights(messages));

        // Sólo las preguntas y metadatos sintéticos de estas pruebas. Sin cabeceras ni identificador de sesión real.
        if (Environment.GetEnvironmentVariable("IA_TRACE_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            var lines = records.Select(r => $$"""{"from":"{{r.Direction}}","message":{{r.Json.Replace(start.SessionId, "s_fixture", StringComparison.Ordinal)}}}""");
            await File.WriteAllLinesAsync(Path.Combine(directory, scenario + ".jsonl"), lines);
        }
        return messages;
    }

    private static IEnumerable<Target> Highlights(IEnumerable<ProtocolMessage> messages)
    {
        Target? previous = null;
        foreach (var m in messages)
        {
            if (m is not AgentCommand { Action: CommandNames.Highlight or CommandNames.ExecuteSequence, Target: { } target } || target == previous) continue;
            yield return target;
            previous = target;
        }
    }
}
