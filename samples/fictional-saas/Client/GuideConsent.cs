using Dnet.NetWasm.Assistance;
using NetWasm.UI;
using static NetWasm.UI.Html;
using NetWasm.UI.Reactive;

namespace FictionalSaas.Client;

// Esta interfaz pertenece al producto. El consumidor nunca recibe el localizador de pestaña ni el desafío.
public sealed partial class GuideConsent
{
    private string? tab;
    private readonly Signal<string?> challenge = new(null);
    private readonly Signal<string> message = new("");
    private bool busy;

    private Api api = null!;
    private DnetAssistanceService service = null!;

    partial void OnInit()
    {
        tab = Inject<SessionInfo>().Tab;
        api = Inject<Api>();
        service = Inject<DnetAssistanceService>();
    }

    private void Check() => _ = DecideAsync("check");
    private void Approve() => _ = DecideAsync("approve");
    private void Deny() => _ = DecideAsync("deny");
    private void Revoke() => _ = DecideAsync("revoke");

    private async Task DecideAsync(string decision)
    {
        if (busy || tab is null) return;
        busy = true;
        try
        {
            if (decision == "check" && !await service.ConnectAsync())
            {
                message.Value = "No se pudo conectar la asistencia.";
                return;
            }
            var reply = await api.DecideAsync(new(tab, decision, challenge.Value));
            challenge.Value = reply?.Challenge;
            message.Value = reply?.Message ?? "Solicitud no disponible.";
        }
        catch (HttpRequestException)
        {
            challenge.Value = null;
            message.Value = "No se pudo consultar la solicitud.";
        }
        finally
        {
            busy = false;
            if (decision == "revoke") await service.StopAsync();
        }
    }
}
