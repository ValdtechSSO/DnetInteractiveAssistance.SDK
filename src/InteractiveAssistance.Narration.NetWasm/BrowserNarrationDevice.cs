using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance.Browser.NetWasm;

/// <summary>Adaptador opcional de audio, renderizado y HTTPS privado para una aplicación de la página.</summary>
public sealed class BrowserNarrationDevice : INarrationDevice, INarrationPreferences
{
    private readonly JSObject output;
    private BrowserNarrationDevice(JSObject value) => output = value;

    /// <summary>Solo se crea si la página ofrece explícitamente una vinculación para este producto y build.</summary>
    public static BrowserNarrationDevice? TryCreate(string appId, string appVersion)
    {
        try { return Js.Available(appId, appVersion) ? new(Js.Create()) : null; }
        catch (JSException) { return null; }
    }

    /// <inheritdoc/>
    public async Task<NarrationSettings?> ReadAsync()
    {
        var values = (await Js.Read(output)).Split('|');
        return values.Length == 3 && int.TryParse(values[1], out int volume) && int.TryParse(values[2], out int speed)
            ? new(values[0] == "1", volume, speed) : null;
    }
    /// <inheritdoc/>
    public async Task WriteAsync(NarrationSettings settings) =>
        _ = await Js.Save(output, settings.Enabled, settings.Volume, settings.Speed);
    /// <inheritdoc/>
    public void Configure(int volume, int speed) => Js.Configure(output, volume, speed);
    /// <inheritdoc/>
    public void Unlock() => Js.Unlock(output);
    /// <inheritdoc/>
    public void Stop() => Stop("interrupted");
    /// <inheritdoc/>
    public void Stop(string cause) => Js.Stop(output, cause);
    /// <inheritdoc/>
    public void Observe(string locale, string state) => Js.Observe(output, locale, state);
    /// <inheritdoc/>
    public void Close() => Js.Close(output);
    /// <inheritdoc/>
    public async Task<bool> PresentedAsync(int entry, string text) => await Js.Presented(output, entry, text) == "ok";
    /// <inheritdoc/>
    public async Task<bool> LoadAsync(AgentCommand order, string text, bool repeat)
    {
        SetOrder(order);
        return await Js.Load(output, text, repeat) == "ok";
    }
    /// <inheritdoc/>
    public async Task<bool> PlayAsync(bool manual) => await Js.Play(output, manual) == "ok";
    /// <inheritdoc/>
    public async Task<bool> ConfirmMovementAsync(AgentCommand order)
    {
        SetOrder(order);
        return await Js.Confirm(output) == "ok";
    }
    /// <inheritdoc/>
    public void ResumeMovement() => Js.Resume(output);

    private void SetOrder(AgentCommand order) => Js.Order(output, order.SessionId, order.CommandId,
        order.Sequence.ToString(CultureInfo.InvariantCulture), order.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
        order.Target?.Scope ?? "", order.Target?.Id ?? "", order.Target?.Instance ?? "");

    private static class Js
    {
        private const string Module = "interactiveassistance.narration";
        [JSImport("available", Module)] public static extern bool Available(string app, string build);
        [JSImport("create", Module)] public static extern JSObject Create();
        [JSImport("read", Module)] public static extern Task<string> Read(JSObject output);
        [JSImport("save", Module)] public static extern Task<string> Save(JSObject output, bool enabled, int volume, int speed);
        [JSImport("configure", Module)] public static extern void Configure(JSObject output, int volume, int speed);
        [JSImport("unlock", Module)] public static extern void Unlock(JSObject output);
        [JSImport("stop", Module)] public static extern void Stop(JSObject output, string cause);
        [JSImport("observe", Module)] public static extern void Observe(JSObject output, string locale, string state);
        [JSImport("close", Module)] public static extern void Close(JSObject output);
        [JSImport("presented", Module)] public static extern Task<string> Presented(JSObject output, int entry, string text);
        [JSImport("order", Module)] public static extern void Order(JSObject output, string session, string command, string sequence, string revision, string scope, string id, string instance);
        [JSImport("load", Module)] public static extern Task<string> Load(JSObject output, string text, bool repeat);
        [JSImport("play", Module)] public static extern Task<string> Play(JSObject output, bool manual);
        [JSImport("confirmMove", Module)] public static extern Task<string> Confirm(JSObject output);
        [JSImport("resume", Module)] public static extern void Resume(JSObject output);
    }
}
