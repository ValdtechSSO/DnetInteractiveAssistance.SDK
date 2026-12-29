using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using InteractiveAssistance.Agent;
using SemaTrail.Contracts.Runtime;
using Microsoft.Playwright;

namespace FunctionalMap.Cli;

/// <summary>
/// Recorre un procedimiento guiado en una aplicación aislada actuando como usuario. Pulsa donde señala el propio SDK (en una lista, la primera fila) y
/// solo da por bueno un paso cuando el cliente comunica que observó su condición.
/// </summary>
internal static class Verifier
{
    public static async Task<VerificationRun> RunAsync(ProductFeature feature, Uri signIn, string scenario, string? upload)
    {
        var steps = feature.Steps.ToDictionary(s => s.Id, _ => false, StringComparer.Ordinal);
        VerificationRun Result(bool completed, string? problem) => new(feature.Id, scenario, DateTimeOffset.UtcNow, completed, steps, problem);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        page.SetDefaultTimeout(10_000);
        if (upload is not null) page.FileChooser += async (_, chooser) => await chooser.SetFilesAsync(upload);
        var completedWaits = 0;
        var waits = new Dictionary<string, AgentCommand>(StringComparer.Ordinal);
        page.WebSocket += (_, socket) =>
        {
            socket.FrameReceived += (_, frame) =>
            {
                if (Read(frame) is AgentCommand { Action: CommandNames.WaitForUser or CommandNames.ExecuteSequence } command)
                    lock (waits) waits[command.CommandId] = command;
            };
            socket.FrameSent += (_, frame) =>
            {
                if (Read(frame) is not CommandResult result) return;
                lock (waits)
                {
                    if (!waits.Remove(result.CommandId, out var command) || command.Sequence != result.Sequence ||
                        command.SessionId != result.SessionId || result.Status != CommandStatus.Succeeded ||
                        result.Result?.Event is null or "gone") return;
                    if (command.Action == CommandNames.ExecuteSequence &&
                        result.Result.Steps is not [.., { Action: CommandNames.WaitForUser, Status: CommandStatus.Succeeded }]) return;
                    Interlocked.Increment(ref completedWaits);
                }
            };
        };
        try
        {
            await page.GotoAsync(signIn.AbsoluteUri);
            await page.Locator(".ia-toggle").ClickAsync();
            await page.Locator(".ia-input").FillAsync(feature.Title);
            await page.Locator(".ia-send").ClickAsync();
            var heard = 0;
            for (var i = 0; i < feature.Steps.Count; i++)
            {
                var step = feature.Steps[i];
                // Antes del paso, el asistente puede pedir que se abra el menú que lo contiene. Cada acción produce un mensaje nuevo: se lee
                // ese y no el último visible, porque el resaltado se mueve antes de que llegue su texto.
                for (var reached = false; !reached;)
                {
                    var message = page.Locator(".ia-agent").Nth(heard++);
                    await message.WaitForAsync();
                    var text = await message.InnerTextAsync();
                    reached = text == step.Explanation;
                    if (!reached && !text.StartsWith("Primero abre ", StringComparison.Ordinal)) return Result(false, $"Unexpected message at {step.Id}: {text}");
                    var before = Volatile.Read(ref completedWaits);
                    await ActAsync(page);
                    for (var wait = 0; Volatile.Read(ref completedWaits) == before; wait++)
                    {
                        if (wait == 100) return Result(false, $"Step {step.Id} was not observed.");
                        await Task.Delay(50);
                    }
                }
                steps[step.Id] = true;
            }
            await page.Locator(".ia-agent", new() { HasText = feature.Closing ?? $"Has completado «{feature.Title}»" }).WaitForAsync();
            return Result(true, null);
        }
        catch (Exception e) when (e is TimeoutException or PlaywrightException)
        {
            // Lo último que dijo el asistente explica casi siempre por qué no avanzó.
            var said = await page.Locator(".ia-agent").AllInnerTextsAsync();
            return Result(false, $"{(said.Count > 0 ? $"Last message: {said[^1]}" : "No answer")} ({e.Message.Split('\n')[0]})");
        }
    }

    /// <summary>Pulsa donde señala el SDK. En un campo escribe un valor sintético.</summary>
    private static async Task ActAsync(IPage page)
    {
        await page.Locator(".ia-highlight").WaitForAsync();
        await page.WaitForTimeoutAsync(100); // la página puede estar terminando de colocarse
        // Una lista entera: el usuario elegiría una fila.
        if (await page.Locator("[data-ia-target] [role=gridcell] button").CountAsync() > 0) { await page.Locator("[data-ia-target] [role=gridcell] button").First.ClickAsync(); return; }
        // Al abrir un diálogo puede recibir el foco el campo del paso siguiente.
        // Solo se escribe si el campo ya era el objetivo antes de pulsar.
        await using var field = await page.QuerySelectorAsync("input[data-ia-target], [data-ia-target] input");
        var ring = (await page.Locator(".ia-highlight").BoundingBoxAsync())!;
        await page.Mouse.ClickAsync(ring.X + ring.Width / 2, ring.Y + ring.Height / 2);
        if (field is null || !await field.EvaluateAsync<bool>("el => el === document.activeElement && !el.closest('.ia-root')")) return;
        await page.Keyboard.TypeAsync("Dato sintético");
        await page.Keyboard.PressAsync("Tab");
    }

    private static ProtocolMessage? Read(IWebSocketFrame frame) => SemaTrailJson.TryDeserialize(frame.Text ?? "", out var message, out _) ? message : null;
}
