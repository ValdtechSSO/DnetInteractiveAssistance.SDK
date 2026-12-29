using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dnet.NetWasm.Assistance;
using Dnet.NetWasm.Assistance.Components;
#if NARRATION
using InteractiveAssistance.Browser;
#endif
using InteractiveAssistance.Browser.NetWasm;
using NetWasm.UI;
using NetWasm.UI.Browser;
using static NetWasm.UI.Html;

namespace InteractiveAssistance.Widget;

/// <summary>La ayuda como aplicación propia dentro de la página del producto. La arranca help.mjs cuando alguien la abre.</summary>
public static partial class Program
{
    private static readonly Help Panel = new();
    private static string endpoint = "";
    private static string locator = "";

    /// <summary>Vacío: arranca con <see cref="Start"/>.</summary>
    public static void Main()
    {
    }

    /// <summary>Dibuja la ayuda en <paramref name="target"/>.</summary>
    /// <param name="target">Selector del elemento, ya en la página.</param>
    /// <param name="server">WebSocket del servidor de ayuda.</param>
    /// <param name="controls">Dirección completa de los controles que nombra la guía.</param>
    /// <param name="locale">Idioma de la página.</param>
    /// <param name="settings">Lo que devuelve <c>help.json</c>.</param>
    [JSExport("start")]
    public static void Start(string target, string server, string controls, string locale, string settings)
    {
        var help = JsonSerializer.Deserialize(settings, SettingsJson.Default.HelpSettings) ?? throw new ArgumentException("help.json is empty.", nameof(settings));
        (endpoint, locator) = (server, controls);
        var services = new Services().AddDnetAssistance(options =>
        {
            options.AppId = help.AppId;
            options.AppVersion = help.AppVersion;
            options.Locale = locale;
            options.Texts = help.Texts;
#if DICTATION
            options.Dictation = BrowserDictation.TryCreate(help.AppId, help.AppVersion);
#endif
#if NARRATION
            options.Narration = BrowserNarrationDevice.TryCreate(help.AppId, help.AppVersion);
            options.NarrationPreferences = options.Narration as INarrationPreferences;
#endif
            options.Connect = async ct => await BrowserWebSocketChannel.ConnectAsync(new Uri(endpoint), ct);
            options.Page = ct => locator.Length == 0 ? throw new IOException("Missing controls.") : BrowserPageLocator.OpenAsync(new Uri(locator), ct);
        });
        BrowserApp.Start(Panel, services, target);
    }

    /// <summary>El navegador notifica el idioma actualizado al cambiar el documento.</summary>
    [JSExport("changeLocale")]
    public static void ChangeLocale(string server, string controls, string locale, string settings)
    {
        var help = JsonSerializer.Deserialize(settings, SettingsJson.Default.HelpSettings);
        (endpoint, locator) = (server, controls);
        _ = Panel.Service.ChangeLocaleAsync(locale, help?.Texts);
    }

    /// <summary>Retira la sesión al desmontar el widget.</summary>
    [JSExport("stop")]
    public static void Stop() => _ = Panel.Service.StopAsync();
}

internal sealed record HelpSettings(string AppId, string AppVersion, Dictionary<string, string>? Texts);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HelpSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;

internal sealed class Help : Component
{
    internal DnetAssistanceService Service { get; private set; } = null!;
    protected override Node Build()
    {
        Service = Inject<DnetAssistanceService>();
        return new DnetAssistanceOutlet().Render();
    }
}
