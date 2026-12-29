using SemaTrail.Contracts.Runtime;

namespace InteractiveAssistance;

// Compartido como fuente para que el navegador y el catálogo no dependan uno del otro.
internal static class UnicodeText
{
    internal static bool Valid(string? text) => Check(text, out _);

    internal static bool Check(string? text, out int excess)
    {
        excess = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (++i == text.Length || !char.IsLowSurrogate(text[i])) return false;
            }
            else if (char.IsLowSurrogate(text[i])) return false;
            count++;
        }
        excess = Math.Max(0, count - ProtocolLimits.MaxTextLength);
        return excess == 0;
    }
}
