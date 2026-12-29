using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using System.Threading.Channels;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace E2E.Tests;

/// <summary>Escenario F: filas que se montan y desmontan al desplazarse por una lista virtualizada.</summary>
public class VirtualizedListTests(SaasFixture saas) : IClassFixture<SaasFixture>
{
    private const string Row = "customers.detail.open";

    [Fact]
    public async Task The_guide_points_at_the_list_and_lets_the_user_choose_the_row()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await p.OpenCustomersAsync();
        await p.AskAsync("ver ficha");
        await p.HearsAsync("En «Lista de clientes», pulsa «Ver ficha» en la fila que quieras.");
        await p.AssertPointsAtAsync("#customer-list > *");
        await ScrollAsync(p, 6_000);
        await p.AssertPointsAtAsync("#customer-list > *"); // la lista sigue siendo el objetivo aunque cambien sus filas
        await p["#customer-list [role=gridcell][aria-rowindex='140'] button"].ClickAsync();
        await Expect(p["#customer-detail"]).ToContainTextAsync("Cliente ficticio 139");
        await p.HearsAsync("Has completado «Ver ficha».");
        Assert.DoesNotContain(p.Sent, m => m.Contains("ficticio", StringComparison.OrdinalIgnoreCase) || m.Contains("example.com", StringComparison.Ordinal) || m.Contains("\"c-", StringComparison.Ordinal));
        p.AssertNoErrors();
    }

    [Fact]
    public async Task A_row_that_leaves_the_window_loses_its_reference_and_no_other_row_gets_it()
    {
        await using var p = await SaasPage.OpenAsync(saas, "editor");
        await using var host = await ScriptedHost.AttachAsync(p);
        await p.OpenCustomersAsync();
        await p.AskAsync("hola");
        var before = await host.RowsAsync();
        Assert.InRange(before.Count, 5, 60); // solo las montadas, no las 401
        Assert.Equal(before.Count, before.Distinct().Count());
        Assert.Equal(ElementRole.Grid, host.RoleOf("customers.grid"));

        var target = new Target("customers.list", Row, before[3]);
        Assert.Equal(CommandStatus.Succeeded, (await host.HighlightAsync(target)).Status);
        var name = await PointedRowAsync(p);
        Assert.NotNull(name);
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(1);

        await ScrollAsync(p, 9_000);
        await Expect(p["#customer-list", name]).ToHaveCountAsync(0); // la fila ya no está montada
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);
        Assert.Null(await PointedRowAsync(p));
        var after = await host.RowsAsync();
        Assert.NotEmpty(after);
        Assert.Empty(after.Intersect(before));
        var refused = await host.HighlightAsync(target);
        Assert.Equal((CommandStatus.Rejected, ErrorCode.TargetNotFound), (refused.Status, refused.Error));
        // Sin decir cuál, tampoco elige una.
        Assert.Equal(ErrorCode.TargetAmbiguous, (await host.HighlightAsync(target with { Instance = null })).Error);
        await Expect(p[".ia-highlight"]).ToHaveCountAsync(0);

        // La misma fila, montada de nuevo, tiene otra referencia.
        await ScrollAsync(p, 0);
        await Expect(p["#customer-list [role=gridcell]", name]).ToHaveCountAsync(1);
        Assert.Empty((await host.RowsAsync()).Intersect(before.Concat(after)));
        Assert.Equal(ErrorCode.TargetNotFound, (await host.HighlightAsync(target)).Error);

        // Reordenar también cambia qué fila hay en cada sitio.
        var first = (await host.RowsAsync())[0];
        await p["#customer-list .blg-header-sort-button"].First.ClickAsync();
        await p["#customer-list .blg-header-sort-button"].First.ClickAsync();
        await Expect(p["#customer-list [role=gridcell][aria-rowindex='1'][aria-colindex='1']"]).ToHaveTextAsync("Cliente ficticio 400");
        Assert.Equal(ErrorCode.TargetNotFound, (await host.HighlightAsync(target with { Instance = first })).Error);
        p.AssertNoErrors();
    }

    private static async Task ScrollAsync(SaasPage p, int top)
    {
        await p.Page.EvaluateAsync("top => document.querySelector('#customer-list .blg-viewport').scrollTop = top", top);
        await Expect(p[$"#customer-list [role=gridcell][aria-rowindex='{top / 44 + 2}']"].First).ToBeVisibleAsync();
    }

    /// <summary>Nombre de la fila cuyo botón está señalado.</summary>
    private static Task<string?> PointedRowAsync(SaasPage p) => p.Page.EvaluateAsync<string?>("""
        () => {
            const row = document.querySelector('#customer-list [data-ia-target]')?.closest('[role=gridcell]')?.getAttribute('aria-rowindex');
            return row ? document.querySelector(`#customer-list [role=gridcell][aria-rowindex="${row}"][aria-colindex="1"]`).innerText.trim() : null;
        }
        """);

    /// <summary>Ocupa el sitio del servidor para ordenar lo que el agente real nunca pide: señalar una fila concreta.</summary>
    private sealed class ScriptedHost : IAsyncDisposable
    {
        private readonly Channel<ProtocolMessage> received = Channel.CreateUnbounded<ProtocolMessage>();
        private IWebSocketRoute socket = null!;
        private string session = "";
        private long sequence, revision;

        public static async Task<ScriptedHost> AttachAsync(SaasPage p)
        {
            var host = new ScriptedHost();
            await p.Page.RouteWebSocketAsync(url => url.EndsWith("/assistance", StringComparison.Ordinal), route =>
            {
                host.socket = route;
                route.OnMessage(frame =>
                {
                    Assert.True(SemaTrailJson.TryDeserialize(frame.Text!, out var message, out _));
                    if (message is SessionStart start)
                    {
                        route.Send(SemaTrailJson.Serialize(new SessionReady { SessionId = start.SessionId, Mode = AssistanceMode.Guided, Commands = CommandNames.All, KnowledgeAvailable = true }));
                        host.session = start.SessionId; // después: hasta aquí el cliente no admite comandos
                    }
                    else host.received.Writer.TryWrite(message!);
                });
            });
            await p.Page.ReloadAsync(); // Playwright solo intercepta los sockets de una página cargada después
            await p[".ia-toggle"].WaitForAsync();
            return host;
        }

        /// <summary>Referencias de las filas montadas, según lo que comunica el cliente.</summary>
        public async Task<List<string>> RowsAsync()
        {
            await RunAsync(CommandNames.GetUiState, null, new EmptyPayload());
            return [.. snapshot!.Elements.Where(e => e.Id == Row).Select(e => e.Instance!)];
        }

        public async Task<CommandResult> HighlightAsync(Target target)
        {
            await RowsAsync(); // revisión actual: el rechazo no puede deberse a que esté obsoleta
            return await RunAsync(CommandNames.Highlight, target, new VisualPayload { DurationMs = 0 });
        }

        public ElementRole RoleOf(string id) => snapshot!.Elements.Single(e => e.Id == id).Role;

        private UiSnapshot? snapshot;

        private async Task<CommandResult> RunAsync(string action, Target? target, CommandPayload payload)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (session.Length == 0) await Task.Delay(20, timeout.Token);
            var id = $"c-{++sequence}";
            socket.Send(SemaTrailJson.Serialize(new AgentCommand
            {
                SessionId = session, CommandId = id, Sequence = sequence, ExpectedRevision = revision, Action = action, Target = target, Payload = SemaTrailJson.WritePayload(payload), TimeoutMs = 5_000,
            }));
            await foreach (var message in received.Reader.ReadAllAsync(timeout.Token))
            {
                if (message is UiSnapshot s) (snapshot, revision) = (s, s.Revision);
                if (message is CommandResult r && r.CommandId == id) return r;
            }
            throw new TimeoutException();
        }

        public ValueTask DisposeAsync() { received.Writer.TryComplete(); return default; }
    }
}
