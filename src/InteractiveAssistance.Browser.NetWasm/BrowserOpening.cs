using System.Runtime.InteropServices.JavaScript;

namespace InteractiveAssistance.Browser.NetWasm;

internal static class BrowserOpening
{
    // Cancelar la espera en .NET no cancela la promesa del navegador. Si se resuelve
    // más tarde, cerrar el socket o el observador que ya no tendrá propietario.
    public static async Task<JSObject> OpenAsync(string address, Func<string, Task<JSObject>> open,
        Action<JSObject> close, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = open(address);
        try { return await pending.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            _ = ReleaseAsync(pending, close);
            throw;
        }
    }

    private static async Task ReleaseAsync(Task<JSObject> pending, Action<JSObject> close)
    {
        try { close(await pending); }
        catch (JSException) { /* El navegador rechazó la apertura o ya cerró el recurso. */ }
    }
}
