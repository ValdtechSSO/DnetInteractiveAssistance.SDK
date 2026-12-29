using System.Security.Cryptography;
using System.Text;

namespace InteractiveAssistance.Narration;

/// <summary>Huellas separadas para revisión editorial y reutilización del audio efectivo.</summary>
public static class NarrationFingerprint
{
    /// <summary>Revisión de la traducción. Las etiquetas se aportan en el orden de lectura.</summary>
    public static string Editorial(NarrationScope scope, string source, string context, IEnumerable<string> labels,
        string glossary, string locale, string translationRevision) =>
        Hash(["editorial/1", scope.TenantId, scope.AppId, source, context, glossary, locale, translationRevision, .. labels]);

    internal static string Synthesis(NarrationApproval approval, SpeechRequest request)
    {
        var p = request.Profile;
        return Hash(["speech/1", approval.Scope.TenantId, approval.Scope.AppId, approval.Locale,
            p.Provider, p.Model, p.Voice, p.Locale, p.Revision, p.Pronunciation, p.Format,
            FormattableString.Invariant($"{p.SampleRateHz}/{p.Rate:R}/{(p.Pitch == 0 ? 0 : p.Pitch):R}"),
            request.IsSsml ? "ssml" : "text", request.Input, .. request.Marks]);
    }

    private static string Hash(string[] fields)
    {
        // BinaryWriter antepone la longitud UTF-8 de cada campo. No depende de separadores ni de la cultura.
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true));
        foreach (var field in fields) writer.Write(field);
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }
}
