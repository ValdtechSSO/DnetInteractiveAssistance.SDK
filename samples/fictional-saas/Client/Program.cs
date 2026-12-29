using System.Runtime.InteropServices.JavaScript;
using Dnet.NetWasm;
using Dnet.NetWasm.Assistance;
using InteractiveAssistance.Browser.NetWasm;
using SemaTrail.Contracts.Runtime;
using NetWasm.UI;
using NetWasm.UI.Browser;

namespace FictionalSaas.Client;

public static partial class Program
{
    public static void Main()
    {
    }

    [JSExport("start")]
    public static async void Start(string origin)
    {
        var api = new Api(new HttpClient { BaseAddress = new Uri(origin) });
        var session = await api.SessionAsync();
        var services = new Services().AddDnet("es-ES").Add(api).Add(session).AddDnetAssistance(options =>
        {
            options.AppId = BuildInfo.AppId;
            options.AppVersion = BuildInfo.AppVersion;
            options.Mode = session.Demonstration ? AssistanceMode.Demonstration : AssistanceMode.Guided;
            options.IsIsolatedEnvironment = session.Demonstration;
            // La cookie de sesión del producto viaja con la conexión; aquí no hay credenciales.
            options.Connect = async ct => await BrowserWebSocketChannel.ConnectAsync(new Uri(origin.Replace("http", "ws", StringComparison.Ordinal) + "/assistance" + (session.Tab is null ? "" : "?tab=" + session.Tab)), ct);
        });
        BrowserApp.Start(new App(), services, "#app");
    }
}
