using InteractiveAssistance.Agent;
using InteractiveAssistance.Host;

namespace Integration.Tests;

public class NarrationCatalogTests
{
    [Fact]
    public void Variants_require_an_eligible_entrance_and_the_entire_visible_text()
    {
        var feature = FakeApp.Create with { Description = "Alta.", Adaptive = true };
        var catalog = GuideCatalog.Compile("s1", "es-ES", [feature], (_, _) => true);
        var introduction = Assert.Single(catalog.Variants, v => v.WithPurpose);
        Assert.Equal("Alta.\n\nAbre Clientes.", introduction.Text);
        Assert.Equal(introduction, catalog.Match(introduction.Source, introduction.Text));
        Assert.Null(catalog.Match(introduction.Source with { Snapshot = "s2" }, introduction.Text));
        Assert.Null(catalog.Match(introduction.Source, introduction.Text + " Ada"));
        Assert.Null(catalog.Match(introduction.Source, "Alta."));
        Assert.Equal(feature.Steps.Count + 1, catalog.Variants.Count);
    }

    [Theory]
    [InlineData(1999)]
    [InlineData(2000)]
    [InlineData(2001)]
    public void The_limit_applies_after_adding_the_purpose_and_optional_suffix(int length)
    {
        const string purpose = "Purpose 😀";
        var step = FakeApp.Create.Steps[0] with { Explanation = "😀", Optional = true };
        int overhead = GuideText.Compose("en-US", step, purpose).Length - 2;
        step = step with { Explanation = new string('a', length - overhead) + "😀" };
        var feature = FakeApp.Create with { Description = purpose, Adaptive = true, Steps = [step] };
        GuideCatalog Compile() => GuideCatalog.Compile("s1", "en-US", [feature], (_, _) => true);
        if (length > 2000)
        {
            Assert.Throws<InvalidOperationException>(Compile);
            return;
        }
        var variants = Compile().Variants;
        Assert.Equal(2, variants.Count);
        var first = Assert.Single(variants, v => v.WithPurpose);
        Assert.True(first.Optional);
        Assert.Equal(length, first.Text.EnumerateRunes().Count());
        Assert.EndsWith("Select Next to skip it.", first.Text, StringComparison.Ordinal);
        Assert.Equal(step.Explanation + " This is optional. Select Next to skip it.", Assert.Single(variants, v => !v.WithPurpose).Text);
        Assert.False(GuideText.Valid("x\ud800"));
    }

    [Theory]
    [InlineData("es-ES", "Nunca borres clientes")]
    [InlineData("es-ES", "No eliminar clientes ni cuentas")]
    [InlineData("en-US", "Don’t remove customers")]
    [InlineData("en-US", "Do not remove customers, I do not want that")]
    public async Task Negative_statements_cannot_select_an_action(string locale, string text)
    {
        var feature = FakeApp.Delete with { Aliases = ["remove customer", "borrar cliente"] };
        var provider = new InMemoryKnowledge("app", "1", [feature]);
        var query = new ProductKnowledgeQuery("app", "1", text, new HashSet<string> { "customers.delete" }) { Locale = locale };
        Assert.Empty((await provider.FindAsync(query, default)).Features);
        var result = await new LexicalInterpreter(provider).InterpretAsync(new() { Query = query, Options = [feature.Id] }, default);
        Assert.Equal(IntentKind.Unknown, result.Kind);
    }

    [Theory]
    [InlineData("es-ES", "Descargar lista de proveedores", "Actualizar lista de proveedores")]
    [InlineData("en-US", "Download supplier list", "Update supplier list")]
    public void A_shared_object_without_the_action_is_insufficient(string locale, string title, string question)
    {
        var query = new ProductKnowledgeQuery("app", "1", question, new HashSet<string>()) { Locale = locale };
        var item = FakeApp.Create with { Title = title, Aliases = [] };
        Assert.Empty(new FeatureIndex().Find(query, [item]).Features);
    }

    [Fact]
    public void The_index_reuses_unchanged_aliases_and_isolates_the_profile()
    {
        var index = new FeatureIndex();
        var query = new ProductKnowledgeQuery("app", "1", "open accounts", new HashSet<string>()) { Locale = "en-US" };
        var item = FakeApp.Create with { Title = "Open account", Aliases = ["New account"] };
        Assert.Single(index.Find(query, [item]).Features);
        Assert.Equal(2, index.Count);
        Assert.Single(index.Find(query, [item with { Closing = "Done." }]).Features);
        Assert.Equal(2, index.Count);
        Assert.Single(index.Find(query, [item with { Aliases = ["Start account"] }]).Features);
        Assert.Equal(3, index.Count);
        var revised = new SearchProfile("en/custom", s => [s], s => s, s => s);
        Assert.Empty(index.Find(query with { Profile = revised }, [item]).Features);
        Assert.Equal(5, index.Count);
        Assert.Single(index.Find(query, [item]).Features);
        Assert.Equal(5, index.Count);
        Assert.Equal("editor", Assert.Single(query.Search.Stems("editor")));
        Assert.Equal("crear", Assert.Single(SearchProfile.For("fr-FR").Stems("CREAR")));
    }
}
