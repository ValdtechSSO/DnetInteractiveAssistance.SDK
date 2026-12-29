using InteractiveAssistance.Agent;

namespace InteractiveAssistance.Host;

/// <summary>Nombres estáticos de una funcionalidad autorizada. No incluye instrucciones ni valores de controles.</summary>
public sealed record GuideNames(string Feature, string Title, IReadOnlyList<string> Aliases, bool Current);

/// <summary>Proyección de la edición fijada al abrir esta superficie, antes de aplicar la aprobación editorial de términos.</summary>
public sealed record GuideVocabulary(GuideDeployment Deployment, string Revision, IReadOnlyList<GuideNames> Names);

public sealed partial class SemaTrailSurface
{
    /// <summary>Consulta solo la edición de la conexión Guided vigente. Nunca solicita una observación.</summary>
    public async ValueTask<GuideVocabulary?> VocabularyAsync(AuthorizedSession subject, string appId, string appVersion,
        string locale, CancellationToken ct)
    {
        if (Guided is not { Edition: { } edition } binding ||
            !MatchesGuidedSession(subject, appId, appVersion, locale)) return null;

        var rights = binding.Capabilities.Intersect(subject.Capabilities, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var listing = await edition.Knowledge.ListAsync(new ProductKnowledgeQuery(appId, appVersion, "", rights)
            { Locale = locale, Profile = edition.Profile }, ct);
        if (!ReferenceEquals(binding, Guided) || binding.Lifetime.IsCancellationRequested) return null;
        var active = current?.Feature;
        return new(edition.Deployment, edition.Revision, listing.Allowed
            .Where(f => f.RequiredCapability is null || rights.Contains(f.RequiredCapability))
            .Select(f => new GuideNames(f.Id, f.Title, f.Aliases, f.Id == active)).ToArray());
    }
}
