using Dnet.NetWasm.Infrastructure.Assistance;
using NetWasm.UI;

namespace Dnet.NetWasm.Assistance;

/// <summary>Instalación opcional de la asistencia.</summary>
public static class DnetAssistanceServices
{
    /// <summary>
    /// Registra la asistencia. No abre conexiones ni crea observadores: eso ocurre cuando el usuario pregunta algo. Coloca un
    /// <see cref="Components.DnetAssistanceOutlet"/> junto a <c>DnetOverlay</c>.
    /// </summary>
    public static Services AddDnetAssistance(this Services services, Action<DnetAssistanceOptions> configure)
    {
        var options = new DnetAssistanceOptions();
        configure(options);
        if (options.AppId.Length == 0 || options.AppVersion.Length == 0) throw new ArgumentException("AppId and AppVersion are required.", nameof(configure));
        var service = new DnetAssistanceService(options);
        return services.Add(service).Add<IDnetAssistanceRegistry>(service.Components);
    }
}
