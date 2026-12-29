namespace InteractiveAssistance.Agent;

/// <summary>Interpreta por coincidencia de palabras con títulos, alias y términos. No necesita red ni modelo.</summary>
public sealed class LexicalInterpreter(IProductKnowledgeProvider knowledge) : IIntentInterpreter
{
    private const int MaxOptions = 3;

    /// <inheritdoc />
    public async ValueTask<Intent> InterpretAsync(IntentRequest request, CancellationToken cancellationToken)
    {
        var profile = request.Query.Search;
        var text = profile.Affirmative(request.Query.Text);
        if (string.IsNullOrWhiteSpace(text)) return Intent.Unknown;
        if (text != request.Query.Text) request = request with { Query = request.Query with { Text = text } };
        // Durante un procedimiento, un dato suyo tiene prioridad sobre otro objetivo.
        var fact = request.Current?.Facts.Select(f => (Fact: f, Score: f.Terms.Max(t => profile.Score(request.Query.Text, t))))
            .Where(f => f.Score >= 1).OrderByDescending(f => f.Fact.Status).FirstOrDefault().Fact;
        if (fact is not null) return new Intent { Kind = IntentKind.Facts, Facts = [fact] };

        var found = await knowledge.FindAsync(request.Query, cancellationToken);
        if (found.Features.Count == 0)
        {
            // La respuesta a "¿a cuál te refieres?" puede ser una sola palabra del título.
            if (request.Options.Count > 0)
            {
                var stems = profile.Stems(request.Query.Text);
                var chosen = (await knowledge.ListAsync(request.Query, cancellationToken)).Allowed.Where(f => request.Options.Contains(f.Id) && profile.Stems(f.Title).Intersect(stems).Any()).ToList();
                if (chosen.Count == 1) return Intent.For(chosen[0]);
            }
            if (found.RestrictedMatch) return Intent.Restricted;
            // "Me sale que hay un camino sin fin": un mensaje de la aplicación, sin decir de qué tarea.
            var told = (await knowledge.ListAsync(request.Query, cancellationToken)).Allowed.SelectMany(f => f.Facts).FirstOrDefault(f => f.Terms.Any(t => profile.Score(request.Query.Text, t) >= 1));
            return told is null ? Intent.Unknown : new Intent { Kind = IntentKind.Facts, Facts = [told] };
        }

        // A igual proporción gana el alias más concreto: "crear cliente potencial" frente a "crear cliente".
        var ranked = found.Features.Select(f => (Feature: f, Rank: f.Aliases.Append(f.Title).Select(a => (Score: profile.Score(request.Query.Text, a), Words: profile.Stems(a).Length)).Max())).OrderByDescending(f => f.Rank).ToList();
        var best = ranked.TakeWhile(f => f.Rank == ranked[0].Rank).Select(f => f.Feature).ToList();
        // "Activar los procesos" y "activar un proceso" tienen las mismas raíces: gana quien se llama justo así.
        if (best.Count > 1 && best.Where(f => f.Aliases.Append(f.Title).Any(a => profile.Same(request.Query.Text, a))).ToList() is [var named]) return Intent.For(named);
        return best.Count == 1 ? Intent.For(best[0]) : new Intent { Kind = IntentKind.Ambiguous, Features = [.. best.Take(MaxOptions)] };
    }
}
