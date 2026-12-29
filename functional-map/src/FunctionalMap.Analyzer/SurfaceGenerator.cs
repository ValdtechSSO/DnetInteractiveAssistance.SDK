using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace FunctionalMap.Analyzer;

/// <summary>Une lo que se puede hacer en la interfaz con lo que el servidor permite, exige y cambia.</summary>
public static class SurfaceGenerator
{
    public static async Task<SurfaceDocument> GenerateAsync(string projectPath, string repositoryRoot, string appId, string sourceRevision, string? serverPath = null, string? texts = null, CancellationToken ct = default)
    {
        // Dos cargas independientes: cada una abre su propio espacio de trabajo.
        var client = ExactBuild.LoadAsync(projectPath, repositoryRoot, texts: texts, ct: ct);
        var server = serverPath is null ? null : LoadServerAsync(serverPath, Path.GetFullPath(repositoryRoot).TrimEnd('/'), ct);
        var build = await client;
        return Generate(build, appId, sourceRevision, server is null ? null : await server);
    }

    public static SurfaceDocument Generate(ExactBuild build, string appId, string sourceRevision, CSharpCompilation? server = null)
    {
        var extractor = new SurfaceExtractor(build);
        var (views, actions, gaps) = extractor.Run();
        var (endpoints, jobs) = (new List<SurfaceEndpoint>(), new List<SurfaceJob>());
        var fingerprint = build.Fingerprint;
        if (server is not null)
        {
            var source = new SourceSet(server, build.Root, build.Texts);
            (endpoints, jobs, var missing) = new ServerExtractor(source).Run();
            gaps.AddRange(missing);
            var users = actions.SelectMany(a => a.Effects.Calls.Select(c => (Call: c, By: a.Id))).Concat(views.SelectMany(v => v.Loads.Calls.Select(c => (Call: c, By: v.Name)))).ToLookup(u => u.Call, u => u.By, StringComparer.OrdinalIgnoreCase);
            var used = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var call in users.OrderBy(u => u.Key, StringComparer.Ordinal))
            {
                // Una parte de la dirección puede decidirse al ejecutar: entonces son posibles todas las que encajan.
                var pattern = Pattern(call.Key);
                var matches = endpoints.Where(e => e.Id.Equals(call.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0) matches = [.. endpoints.Where(e => pattern.IsMatch(e.Id) || Pattern(e.Id).IsMatch(call.Key))];
                // Dos ramas de una misma llamada ("nuevo ? POST /a : PUT /a/{}") se combinan aquí en cruces que no existen: basta con que una llegue.
                var sibling = users.Any(u => u.Key != call.Key && u.Key[(u.Key.IndexOf(' ') + 1)..].Equals(call.Key[(call.Key.IndexOf(' ') + 1)..], StringComparison.OrdinalIgnoreCase) && endpoints.Any(e => e.Id.Equals(u.Key, StringComparison.OrdinalIgnoreCase) || Pattern(e.Id).IsMatch(u.Key)));
                if (matches.Count == 0 && !sibling && !extractor.Crossed.Contains(call.Key)) gaps.Add(new("OperacionSinServidor", call.Key, "", 0));
                foreach (var match in matches) (used.TryGetValue(match.Id, out var by) ? by : used[match.Id] = new(StringComparer.Ordinal)).UnionWith(call);
            }
            endpoints = [.. endpoints.Select(e => e with { UsedBy = [.. (used.GetValueOrDefault(e.Id) ?? []).Order(StringComparer.Ordinal)] })];
            fingerprint = ExactBuild.Sha256(Encoding.UTF8.GetBytes(fingerprint + string.Concat(source.Trees.Select(t => ExactBuild.Sha256(Encoding.UTF8.GetBytes(t.ToString()))).Order(StringComparer.Ordinal))));
        }
        return new SurfaceDocument { AppId = appId, SourceRevision = sourceRevision, Fingerprint = fingerprint, Views = views, Actions = actions, Endpoints = endpoints, Jobs = jobs, Gaps = gaps, Links = extractor.Links(views.SelectMany(v => v.Routes)) };
    }

    private static Regex Pattern(string operation) => new("^" + Regex.Escape(operation).Replace(@"\{}", "[^/]+", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase);

    private static async Task<CSharpCompilation> LoadServerAsync(string path, string root, CancellationToken ct)
    {
        ExactBuild.RegisterMSBuild();
        return await LoadCoreAsync(Path.GetFullPath(path), ct);
    }

    private static async Task<CSharpCompilation> LoadCoreAsync(string path, CancellationToken ct)
    {
        using var workspace = MSBuildWorkspace.Create();
        var project = await workspace.OpenProjectAsync(path, cancellationToken: ct);
        // MSBuild entrega sus avisos (paquetes vulnerables, opciones obsoletas) como fallos. Una carga incompleta no compila, y eso sí se rechaza.
        var compilation = (CSharpCompilation)(await project.GetCompilationAsync(ct))!;
        return compilation.GetDiagnostics(ct).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error ? throw new InvalidOperationException("The server project does not compile: " + error) : compilation;
    }
}
