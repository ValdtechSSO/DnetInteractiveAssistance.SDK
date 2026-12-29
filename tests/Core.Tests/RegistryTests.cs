using SemaTrailJson = SemaTrail.Contracts.SemaTrailJson;
using InteractiveAssistance.Core;
using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace Core.Tests;

public class RegistryTests
{
    private static ElementRegistration Element(string id, string? instance = null, string scope = "s", Func<ElementState>? state = null) =>
        new() { Target = new(scope, id, instance), Role = ElementRole.Button, Handle = new FakeHandle(), State = state ?? (() => new(true, true)) };

    [Fact]
    public void Duplicates_are_ambiguous_until_one_unmounts()
    {
        var registry = new SemanticRegistry();
        registry.EnterScope("s");
        var first = registry.RegisterElement(Element("a"));
        registry.RegisterElement(Element("a"));
        Assert.Equal(ErrorCode.TargetAmbiguous, registry.Resolve(new("s", "a"), out var none));
        Assert.Null(none);
        var snapshot = registry.Snapshot("x", "v", "es");
        Assert.Empty(snapshot.Elements);
        Assert.True(snapshot.Partial);

        first.Dispose();
        Assert.Null(registry.Resolve(new("s", "a"), out var element));
        Assert.NotNull(element);
        Assert.False(registry.Snapshot("x", "v", "es").Partial);
    }

    [Fact]
    public void Repeated_controls_need_their_instance()
    {
        var registry = new SemanticRegistry();
        registry.EnterScope("s");
        registry.RegisterElement(Element("row.edit", "i1"));
        var second = registry.RegisterElement(Element("row.edit", "i2"));
        Assert.Equal(ErrorCode.TargetAmbiguous, registry.Resolve(new("s", "row.edit"), out _));
        Assert.Null(registry.Resolve(new("s", "row.edit", "i2"), out _));
        second.Dispose();
        Assert.Equal(ErrorCode.TargetNotFound, registry.Resolve(new("s", "row.edit", "i2"), out _));
    }

    [Fact]
    public void Only_active_scopes_are_visible()
    {
        var registry = new SemanticRegistry();
        registry.RegisterElement(Element("a"));
        Assert.Equal(ErrorCode.TargetNotFound, registry.Resolve(new("s", "a"), out _));
        Assert.Empty(registry.Snapshot("x", "v", "es").Elements);
        var lease = registry.EnterScope("s");
        Assert.Single(registry.Snapshot("x", "v", "es").Elements);
        lease.Dispose();
        lease.Dispose();
        Assert.Empty(registry.ActiveScopes);
    }

    [Fact]
    public void Revision_only_moves_when_the_safe_state_changes()
    {
        var registry = new SemanticRegistry();
        registry.EnterScope("s");
        var enabled = true;
        var lease = registry.RegisterElement(Element("a", state: () => new(true, enabled)));
        var revision = registry.Revision;
        lease.NotifyChanged(); // primera lectura
        lease.NotifyChanged();
        Assert.Equal(revision, registry.Revision);
        enabled = false;
        lease.NotifyChanged();
        Assert.Equal(revision + 1, registry.Revision);
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(revision + 2, registry.Revision);
        lease.NotifyChanged();
        Assert.Equal(revision + 2, registry.Revision);
    }

    [Fact]
    public void A_hidden_element_names_what_shows_it_and_refresh_notices_it()
    {
        var registry = new SemanticRegistry();
        registry.EnterScope("s");
        var visible = false;
        registry.RegisterElement(new ElementRegistration { Target = new("s", "a"), Role = ElementRole.Link, Handle = new FakeHandle(), State = () => new(visible, true), RevealedBy = () => new("s", "menu") });
        Assert.Equal(new Target("s", "menu"), registry.Snapshot("x", "v", "es").Elements[0].RevealedBy);
        var revision = registry.Revision;
        registry.Refresh();
        Assert.Equal(revision, registry.Revision);
        Assert.False(registry.IsVisible(new("s", "a")));
        visible = true;
        registry.Refresh();
        Assert.Equal(revision + 1, registry.Revision);
        Assert.True(registry.IsVisible(new("s", "a")));
        Assert.Null(registry.Snapshot("x", "v", "es").Elements[0].RevealedBy);
    }

    [Fact]
    public void Metadata_does_not_grant_an_operation()
    {
        var registry = new SemanticRegistry();
        registry.EnterScope("s");
        registry.RegisterElement(new ElementRegistration { Target = new("s", "a"), Role = ElementRole.Button, Handle = new FakeHandle(), State = () => new(true, true), ActionId = "a.run" });
        Assert.Equal([ElementOperation.Highlight], registry.Snapshot("x", "v", "es").Elements[0].Operations);
        registry.RegisterAction(new ActionRegistration { Id = "a.run", Scope = "s", Impact = ActionImpact.Navigation, Handler = _ => new(ActionOutcome.Succeeded) });
        var element = registry.Snapshot("x", "v", "es").Elements[0];
        Assert.Equal([ElementOperation.Highlight, ElementOperation.Activate], element.Operations);
        Assert.Equal(ActionImpact.Navigation, element.Impact);
    }

    [Fact]
    public void A_large_screen_yields_an_explicitly_partial_valid_snapshot()
    {
        var registry = new SemanticRegistry();
        registry.EnterScope("s");
        for (var i = 0; i <= ProtocolLimits.MaxElements; i++) registry.RegisterElement(Element("e" + i));
        var snapshot = registry.Snapshot("x", "v", "es");
        Assert.True(snapshot.Partial);
        Assert.Equal(ProtocolLimits.MaxElements, snapshot.Elements.Count);
        Assert.NotEmpty(SemaTrailJson.Serialize(snapshot));
    }

    [Theory]
    [InlineData("#id")]
    [InlineData("juan@example.com")]
    public void Ids_that_look_like_selectors_or_data_are_refused(string id) =>
        Assert.Throws<ArgumentException>(() => new SemanticRegistry().RegisterElement(Element(id)));
}
