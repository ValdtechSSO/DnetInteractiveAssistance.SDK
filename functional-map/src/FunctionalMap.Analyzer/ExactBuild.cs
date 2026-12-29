using System.Security.Cryptography;
using System.Text;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace FunctionalMap.Analyzer;

/// <summary>Plantilla <c>.nwui</c> que recibió el compilador, congelada con su huella.</summary>
public sealed record TemplateFile(string FullPath, string RelativePath, string Sha256, SourceText Text);

/// <summary>Compilación exacta de un proyecto: fuentes, código generado y plantillas del mismo build.</summary>
public sealed class ExactBuild
{
    private static readonly Lock LocatorGate = new();

    public required CSharpCompilation Compilation { get; init; }
    public required IReadOnlyList<SyntaxTree> Trees { get; init; }
    public required IReadOnlyDictionary<string, TemplateFile> Templates { get; init; }
    public required string Root { get; init; }
    public required string TargetFramework { get; init; }
    public required string Fingerprint { get; init; }
    /// <summary>Textos de la aplicación por clave, cuando los toma de un archivo de recursos.</summary>
    public IReadOnlyDictionary<string, string> Texts { get; init; } = new Dictionary<string, string>();

    /// <summary>Carga el proyecto con sus generadores. Un build incompleto lanza: nunca produce un mapa a medias.</summary>
    public static async Task<ExactBuild> LoadAsync(string projectPath, string repositoryRoot, string configuration = "Release", string? texts = null, CancellationToken ct = default)
    {
        RegisterMSBuild();
        return await LoadCoreAsync(Path.GetFullPath(projectPath), Path.GetFullPath(repositoryRoot).TrimEnd('/'), configuration, texts, ct);
    }

    internal static void RegisterMSBuild() { lock (LocatorGate) if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults(); }

    // Método aparte: los tipos de MSBuild no pueden cargarse antes de registrar el localizador.
    private static async Task<ExactBuild> LoadCoreAsync(string projectPath, string root, string configuration, string? texts, CancellationToken ct)
    {
        using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["Configuration"] = configuration,
            // NetWasm comprueba los módulos JS después de compilar el C#, y en una carga de diseño las bibliotecas aún no los han
            // aportado. Sin manifiesto se omite ese paso; las entradas del compilador de C# son las mismas.
            ["NetWasmInteropManifestPath"] = "",
        });
        var project = await workspace.OpenProjectAsync(projectPath, cancellationToken: ct);
        // MSBuild entrega como fallo también el aviso de que una opción está obsoleta; esa opción sigue valiendo.
        var failures = workspace.Diagnostics.Where(d => d.Kind == WorkspaceDiagnosticKind.Failure && !d.Message.Contains("is obsolete and reads as", StringComparison.Ordinal)).Select(d => d.Message).ToList();
        if (failures.Count > 0) throw new InvalidOperationException("The project did not load completely: " + failures[0]);
        var compilation = (CSharpCompilation)(await project.GetCompilationAsync(ct))!;
        if (compilation.GetDiagnostics(ct).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
            throw new InvalidOperationException("The project does not compile: " + error);

        var directory = Path.GetDirectoryName(projectPath)!;
        var templates = new Dictionary<string, TemplateFile>(StringComparer.Ordinal);
        foreach (var document in project.AdditionalDocuments.Where(d => d.FilePath?.EndsWith(".nwui", StringComparison.Ordinal) == true))
        {
            var path = Path.GetFullPath(document.FilePath!);
            if (!IsInside(path, root)) continue;
            templates[path] = new TemplateFile(path, Path.GetRelativePath(root, path), Sha256(await File.ReadAllBytesAsync(path, ct)), await document.GetTextAsync(ct));
        }

        // Fuentes propias y documentos de NwUi. El resto del código generado no contiene interfaz.
        var trees = new List<SyntaxTree>();
        foreach (var document in project.Documents)
            if (document.FilePath is { } file && IsInside(Path.GetFullPath(file), directory) && !IsIntermediate(Path.GetRelativePath(directory, file))) trees.Add((await document.GetSyntaxTreeAsync(ct))!);
        foreach (var document in await project.GetSourceGeneratedDocumentsAsync(ct))
            if (document.HintName.EndsWith(".nwui.g.cs", StringComparison.Ordinal)) trees.Add((await document.GetSyntaxTreeAsync(ct))!);
        if (templates.Count != trees.Count(t => t.FilePath.EndsWith(".nwui.g.cs", StringComparison.Ordinal)))
            throw new InvalidOperationException("Some .nwui templates produced no generated source.");

        var catalog = texts is null ? new SortedDictionary<string, string>() : ReadTexts(texts);
        return new ExactBuild
        {
            Texts = catalog,
            Compilation = compilation,
            Trees = [.. trees.OrderBy(t => t.FilePath, StringComparer.Ordinal)],
            Templates = templates,
            Root = root,
            TargetFramework = ((CSharpParseOptions)project.ParseOptions!).PreprocessorSymbolNames.Contains("NETWASM") ? "net10.0-netwasm" : "net10.0",
            Fingerprint = ComputeFingerprint(compilation, templates.Values, catalog, root),
        };
    }

    /// <summary>Entradas de texto de un .resx; las que llevan tipo son archivos o imágenes.</summary>
    public static SortedDictionary<string, string> ReadTexts(string path)
    {
        var texts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in System.Xml.Linq.XDocument.Load(path).Root!.Elements("data").Where(d => d.Attribute("type") is null && d.Attribute("mimetype") is null))
            texts[(string)data.Attribute("name")!] = (string?)data.Element("value") ?? "";
        return texts;
    }

    /// <summary>Huella independiente de la ruta del checkout.</summary>
    private static string ComputeFingerprint(CSharpCompilation compilation, IEnumerable<TemplateFile> templates, IDictionary<string, string> texts, string root)
    {
        var lines = new List<string> { "analyzer:" + UiExtractor.Version };
        foreach (var tree in compilation.SyntaxTrees)
            lines.Add($"source:{Path.GetFileName(tree.FilePath)}:{Sha256(Encoding.UTF8.GetBytes(tree.ToString().Replace(root, "", StringComparison.Ordinal)))}");
        lines.AddRange(texts.Select(t => $"text:{t.Key}:{Sha256(Encoding.UTF8.GetBytes(t.Value))}"));
        lines.AddRange(templates.Select(t => $"template:{t.RelativePath}:{t.Sha256}"));
        lines.AddRange(compilation.SyntaxTrees.Select(t => (CSharpParseOptions)t.Options).SelectMany(o => o.PreprocessorSymbolNames).Distinct().Select(s => "define:" + s));
        lines.AddRange(compilation.ReferencedAssemblyNames.Select(a => "reference:" + a));
        return Sha256(Encoding.UTF8.GetBytes(string.Join('\n', lines.Order(StringComparer.Ordinal))));
    }

    internal static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool IsInside(string path, string root) => path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);
    private static bool IsIntermediate(string relative) => relative.StartsWith("obj/", StringComparison.Ordinal) || relative.StartsWith("bin/", StringComparison.Ordinal);
}
