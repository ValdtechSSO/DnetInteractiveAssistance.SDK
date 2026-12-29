using System.Runtime.InteropServices.JavaScript;
using Dnet.NetWasm;
using Dnet.NetWasm.Components.Button;
using NetWasm.UI;
using NetWasm.UI.Browser;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;
#if ASSISTANCE
using Dnet.NetWasm.Assistance;
using Dnet.NetWasm.Assistance.Components;
using Dnet.NetWasm.Infrastructure.Assistance;
using InteractiveAssistance.Browser.NetWasm;
#endif

namespace Minimal;

public static partial class Program
{
    public static void Main()
    {
    }

    [JSExport("start")]
    public static void Start(string origin) => StartLocalized(origin, "es-ES");

    [JSExport("startLocalized")]
    public static void StartLocalized(string origin, string locale)
    {
        var services = new Services().AddDnet(locale);
#if ASSISTANCE
        services.AddDnetAssistance(options =>
        {
            options.AppId = "minimal";
            options.AppVersion = "1";
            options.Locale = locale;
#if DICTATION
            options.Dictation = BrowserDictation.TryCreate(options.AppId, options.AppVersion);
#endif
#if NARRATION
            var voice = BrowserNarrationDevice.TryCreate(options.AppId, options.AppVersion);
            options.Narration = voice;
            options.NarrationPreferences = voice;
#endif
            options.Connect = async ct => await BrowserWebSocketChannel.ConnectAsync(new Uri(origin.Replace("http", "ws", StringComparison.Ordinal) + "/assistance"), ct);
        });
#endif
        BrowserApp.Start(new App(locale == "en-US" ? "Press" : "Pulsa"), services, "#app");
    }
}

public sealed class App(string label) : Component
{
    protected override Node Build()
    {
        var clicks = new Signal<int>(0);
        var button = new DnetButton { Attributes = [Id("minimal-button")], OnClick = () => clicks.Value++, ChildContent = new Slot(() => Text(label)) };
#if ASSISTANCE
        DnetAssistance.ProvideScope("minimal.home");
        button.Assistance = new() { Id = "minimal.press", Label = () => label };
        return Main(button, P(Id("minimal-count"), Text(clicks)), new DnetAssistanceOutlet());
#else
        return Main(button, P(Id("minimal-count"), Text(clicks)));
#endif
    }
}
