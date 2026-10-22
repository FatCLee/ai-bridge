using System.Text;

namespace AiBridge.Api;

public static class PiiText
{
    // A simple routing heuristic: any Han character selects zh, otherwise en.
    public static string SelectLanguage(string text, string configured)
    {
        var language = configured.ToLowerInvariant();
        if (language is "en" or "zh") return language;
        if (language != "auto") throw new InvalidOperationException("PiiDetector:Language must be auto, en, or zh.");
        return text.EnumerateRunes().Any(rune => rune.Value is
            >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or
            >= 0x20000 and <= 0x323AF or 0x3007) ? "zh" : "en";
    }

    // Python uses Unicode code points; .NET string offsets count UTF-16 units.
    public static int[] CodePointOffsets(string text)
    {
        var offsets = new List<int> { 0 };
        var utf16Offset = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            utf16Offset += rune.Utf16SequenceLength;
            offsets.Add(utf16Offset);
        }
        return offsets.ToArray();
    }
}
