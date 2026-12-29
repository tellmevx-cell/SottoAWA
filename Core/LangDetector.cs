using System;
using System.Collections.Generic;
using System.Text;

namespace SottoAwA.Core;

public static class LangDetector
{
    /// <summary>
    /// Fast, zero-dependency script detector for automatic language direction flipping.
    /// </summary>
    public static string DetectDominant(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "en";

        int cjk = 0, kana = 0, hangul = 0, cyrillic = 0, latin = 0;
        foreach (char c in text)
        {
            if (c is (>= '\u3040' and <= '\u309F') or (>= '\u30A0' and <= '\u30FF'))
                kana++;
            else if (c is (>= '\uAC00' and <= '\uD7AF') or (>= '\u1100' and <= '\u11FF'))
                hangul++;
            else if (c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'))
                cjk++;
            else if (c is >= '\u0400' and <= '\u04FF')
                cyrillic++;
            else if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
                latin++;
        }

        if (kana > 0 && kana * 4 >= cjk) return "ja";
        if (hangul > 0 && hangul >= cjk) return "ko";
        if (cjk > 0 && cjk * 2 >= latin) return "zh-HANS";
        if (cyrillic > latin && cyrillic > 0) return "ru";
        return "en";
    }

    public static string ResolveTargetLanguage(string sourceText, string requestedTarget, string defaultTarget)
    {
        if (!string.IsNullOrEmpty(requestedTarget) && requestedTarget != "auto")
            return requestedTarget;

        var dominant = DetectDominant(sourceText);
        var fallback = string.IsNullOrEmpty(defaultTarget) || defaultTarget == "auto" ? "zh-HANS" : defaultTarget;

        if (dominant == fallback)
            return dominant == "zh-HANS" ? "en" : "zh-HANS";

        return fallback;
    }

    public static bool IsSingleEnglishWord(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length is < 2 or > 40) return false;
        foreach (char c in trimmed)
        {
            if (!(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-' or '\''))
                return false;
        }
        return true;
    }
}

public static class NamingConverter
{
    public sealed record NamingChip(string Label, string Value);

    /// <summary>
    /// Generates developer naming variants when translation output is a concise English phrase.
    /// </summary>
    public static IReadOnlyList<NamingChip> BuildChips(string translatedText)
    {
        if (string.IsNullOrWhiteSpace(translatedText) || translatedText.Length > 72 || translatedText.Contains('\n'))
            return [];

        var words = ExtractAsciiWords(translatedText);
        if (words.Count is < 1 or > 6)
            return [];

        // Require mostly ASCII letters in input so Chinese/mixed sentences don't show chips
        int asciiLetters = 0, nonAsciiLetters = 0;
        foreach (char c in translatedText)
        {
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) asciiLetters++;
            else if (char.IsLetter(c)) nonAsciiLetters++;
        }
        if (asciiLetters < 2 || nonAsciiLetters > 0) return [];

        return
        [
            new("camel", ToCamel(words)),
            new("Pascal", ToPascal(words)),
            new("snake", string.Join('_', words)),
            new("CONST", string.Join('_', words).ToUpperInvariant()),
            new("kebab", string.Join('-', words)),
        ];
    }

    private static List<string> ExtractAsciiWords(string input)
    {
        var result = new List<string>(6);
        int start = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char current = input[i];
            if (!char.IsAsciiLetterOrDigit(current))
            {
                if (i > start) result.Add(input[start..i].ToLowerInvariant());
                start = i + 1;
                continue;
            }
            if (i == start || !char.IsAsciiLetterUpper(current)) continue;
            bool startsWord = !char.IsAsciiLetterUpper(input[i - 1]) ||
                (i + 1 < input.Length && char.IsAsciiLetterLower(input[i + 1]));
            if (!startsWord) continue;
            result.Add(input[start..i].ToLowerInvariant());
            start = i;
        }
        if (start < input.Length) result.Add(input[start..].ToLowerInvariant());
        return result;
    }

    private static string ToCamel(List<string> words)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (i == 0) sb.Append(w);
            else
            {
                sb.Append(char.ToUpperInvariant(w[0]));
                if (w.Length > 1) sb.Append(w, 1, w.Length - 1);
            }
        }
        return sb.ToString();
    }

    private static string ToPascal(List<string> words)
    {
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            sb.Append(char.ToUpperInvariant(w[0]));
            if (w.Length > 1) sb.Append(w, 1, w.Length - 1);
        }
        return sb.ToString();
    }
}
