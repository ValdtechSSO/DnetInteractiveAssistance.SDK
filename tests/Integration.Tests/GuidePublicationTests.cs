using InteractiveAssistance.Agent;
using InteractiveAssistance.Browser;
using InteractiveAssistance.Host;
using InteractiveAssistance.Transport;

namespace Integration.Tests;

public class GuidePublicationTests
{
    private static readonly GuideDeployment Deployment = new("t_1", "fictional", FakeApp.Version, "es-ES", "controls-1");

    private static GuideEdition Edition(GuideDeployment deployment, string revision, string text)
    {
        var open = FakeApp.Create.Steps[1] with { Explanation = text };
        var feature = FakeApp.Create with { Steps = [open] };
        var provider = new InMemoryKnowledge(deployment.AppId, deployment.AppVersion, [feature]);
        return new(deployment, revision, provider, new LexicalInterpreter(provider));
    }

    internal sealed class Tab : IAsyncDisposable
    {
        private readonly InProcessChannel ui;
        private readonly Task running;
        public FakeApp App { get; }
        public AssistanceClient Client { get; }
        public SemaTrailSurface Surface { get; }

        public Tab(AssistanceHost host, GuidePublication publication, string locale = "es-ES", bool atList = true, bool canWrite = true)
        {
            (ui, var server) = InProcessChannel.CreatePair();
            Surface = new() { Publication = publication };
            App = new(locale);
            if (atList) App.Click(FakeApp.Nav);
            Client = App.CreateClient(locale: locale);
            running = host.RunSurfaceAsync(server, canWrite ? FakeApp.User(false, "customers.write") : FakeApp.User(), Surface);
        }

        public Task<bool> OpenAsync() => Client.StartAsync(ui);

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("es-ES", true)]
    [InlineData("en-US", true)]
    [InlineData("es-ES", false)]
    [InlineData("en-US", false)]
    public void Direct_registration_follows_the_selected_edition_and_permissions(string locale, bool canWrite) => UiThread.Run(async () =>
    {
        var english = locale == "en-US";
        string[] instructions = ["Open Customers.", "Select New customer.", "Enter a name.", "Select Save."];
        var feature = FakeApp.Create with
        {
            RequiredCapability = "customers.write",
            Title = english ? "Create a customer" : FakeApp.Create.Title,
            Aliases = english ? ["new customer", "add customer"] : FakeApp.Create.Aliases,
            Steps = english ? [.. FakeApp.Create.Steps.Select((s, i) => s with { Explanation = instructions[i] })] : FakeApp.Create.Steps,
            Closing = english ? "Customer added." : "Cliente añadido.",
            Facts = []
        };
        var deployment = Deployment with { Locale = locale, ControlsRevision = null };
        var provider = new InMemoryKnowledge(deployment.AppId, deployment.AppVersion, [feature]);
        var edition = new GuideEdition(deployment, "pilot", provider, new LexicalInterpreter(provider));
        await using var tab = new Tab(FakeApp.CreateHost(), new(deployment, (_, _) => new(edition)), locale, atList: false, canWrite: canWrite);
        Assert.True(await tab.OpenAsync());
        Assert.True(tab.Client.KnowledgeAvailable);
        await tab.Client.AskAsync(feature.Title);
        var app = tab.App;
        await app.Until(() => app.Said.Count > 0);
        if (!canWrite)
        {
            Assert.Contains(english ? "permission" : "permiso", Assert.Single(app.Said), StringComparison.Ordinal);
            Assert.Empty(app.Pointed);
            Assert.Empty(app.Stored);
            return;
        }

        string[] labels = english ? ["Customers", "New customer", "Name", "Save"] : ["Clientes", "Nuevo cliente", "Nombre", "Guardar"];
        Action[] actions = [() => app.Click(FakeApp.Nav), () => app.Click(FakeApp.Open), () => app.Type("Ada"), () => app.Click(FakeApp.Save)];
        for (int i = 0; i < actions.Length; i++)
        {
            await app.Until(() => app.Said.Count > i);
            var step = feature.Steps[i];
            Assert.Equal(step.Explanation, app.Said[i]);
            Assert.Equal(step.Target.Id, app.Pointed[i]);
            Assert.Null(app.Registry.Resolve(step.Target, out var control));
            Assert.Equal(labels[i], control!.Label);
            Assert.Empty(app.Stored);
            actions[i]();
        }
        await app.Until(() => app.Said.Count > actions.Length);
        Assert.Equal(feature.Closing, app.Said[^1]);
        Assert.Equal(["Ada"], app.Stored);
    });

    [Fact]
    public void Publication_during_open_cannot_mix_controls_or_retarget_a_session() => UiThread.Run(async () =>
    {
        var host = FakeApp.CreateHost();
        var v1 = Edition(Deployment, "text-1", "Primera edición.");
        var v2 = Edition(Deployment, "text-2", "Segunda edición.");
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int resolutions = 0;
        var current = v1;
        var publication = new GuidePublication(Deployment, async (_, ct) =>
        {
            Interlocked.Increment(ref resolutions);
            var snapshot = Volatile.Read(ref current);
            selected.TrySetResult();
            await proceed.Task.WaitAsync(ct);
            return snapshot;
        });
        await using var oldTab = new Tab(host, publication);
        var opening = oldTab.OpenAsync();
        await selected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(opening.IsCompleted);
        Volatile.Write(ref current, v2);
        proceed.SetResult();
        Assert.True(await opening);
        await using var newTab = new Tab(host, publication);
        Assert.True(await newTab.OpenAsync());
        Volatile.Write(ref current, v1);
        await oldTab.Client.AskAsync("Crear un cliente");
        await newTab.Client.AskAsync("Crear un cliente");
        await oldTab.App.Until(() => oldTab.App.Said.Count > 0);
        await newTab.App.Until(() => newTab.App.Said.Count > 0);
        Assert.Equal("Primera edición.", oldTab.App.Said[0]);
        Assert.Equal("Segunda edición.", newTab.App.Said[0]);
        Assert.Equal(2, resolutions);
    });

    [Fact]
    public void Oversized_legacy_instructions_stop_with_a_safe_message() => UiThread.Run(async () =>
    {
        var edition = Edition(Deployment, "old", new string('x', 2001));
        await using var tab = new Tab(FakeApp.CreateHost(), new(Deployment, (_, _) => new(edition)));
        Assert.True(await tab.OpenAsync());
        await tab.Client.AskAsync("Crear un cliente");
        await tab.App.Until(() => tab.App.Said.Count > 0);
        Assert.Equal(GuideText.Unavailable("es-ES"), Assert.Single(tab.App.Said));
        Assert.Empty(tab.App.Pointed);
    });

    [Theory]
    [InlineData("controls")]
    [InlineData("snapshot")]
    [InlineData("catalogLocale")]
    [InlineData("tenant")]
    [InlineData("locale")]
    [InlineData("missing")]
    public void An_incompatible_manifest_never_falls_back_to_the_hosts_default_catalog(string reason) => UiThread.Run(async () =>
    {
        var deployment = reason switch
        {
            "tenant" => Deployment with { TenantId = "other" },
            "locale" => Deployment with { Locale = "en-US" },
            _ => Deployment
        };
        var incompatible = Edition(Deployment with { ControlsRevision = "controls-2" }, "text-2", "Incompatible");
        if (reason is "snapshot" or "catalogLocale")
            incompatible = Edition(Deployment, "v2", "Incompatible") with
            {
                Catalog = new(reason == "snapshot" ? "v1" : "v2", reason == "catalogLocale" ? "en-US" : "es-ES", [], [])
            };
        var publication = new GuidePublication(deployment, (_, _) =>
        {
            Assert.True(reason is "controls" or "missing" or "snapshot" or "catalogLocale");
            return new(reason == "missing" ? null : incompatible);
        });
        await using var tab = new Tab(FakeApp.CreateHost(), publication);
        Assert.True(await tab.OpenAsync());
        Assert.False(tab.Client.KnowledgeAvailable);
        Assert.False(tab.Surface.MatchesGuidedSession(FakeApp.User(), "fictional", FakeApp.Version, "es-ES"));
        await tab.Client.AskAsync("Crear un cliente");
        await tab.App.Until(() => tab.App.Said.Count > 0);
        Assert.Contains("No tengo la ayuda", tab.App.Said[0], StringComparison.Ordinal);
        Assert.Empty(tab.App.Pointed);
    });
}
