using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SottoAwA.Core;

namespace SottoAwA.Services;

/// <summary>Each entry has one target language. Explicit language prefixes override the default.</summary>
public sealed class Glossary
{
    private sealed record Entry(string Target, string Source, string Result);
    private readonly Entry[] _entries;

    public Glossary(string? text, string defaultLanguage)
    {
        var entries = new List<Entry>();
        var unique = new HashSet<(string, string)>();
        int number = 0;
        foreach (string raw in (text ?? "").Split('\n'))
        {
            number++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string target = defaultLanguage;
            int delimiter = line.IndexOf('=');
            if (delimiter <= 0) throw Invalid(number);
            string source = line[..delimiter].Trim();
            string result = line[(delimiter + 1)..].Trim();
            int end = source.IndexOf(']');
            if (source.StartsWith('[') && end > 0)
            {
                target = source[1..end];
                if (!Languages.TargetList.Any(x => x.Code == target && x.Code != "auto")) throw Invalid(number);
                source = source[(end + 1)..].Trim();
            }
            if (source.Length == 0 || result.Length == 0 || !unique.Add((target, source))) throw Invalid(number);
            entries.Add(new Entry(target, source, result));
        }
        _entries = entries.OrderByDescending(e => e.Source.Length).ToArray();
    }

    private static FormatException Invalid(int line) => new($"术语第 {line} 行格式错误或重复，请按 [zh-HANS] 原文 = 译文 填写");

    public string? Lookup(string text, string target) =>
        _entries.FirstOrDefault(e => e.Target == target && e.Source == text)?.Result;

    // Keep only matching terms in the request. Protect code fragments and never expose the rest of the glossary.
    public ProtectedText Protect(string text, string target)
    {
        var terms = _entries.Where(e => e.Target == target && text.Contains(e.Source, StringComparison.Ordinal)).ToArray();
        if (terms.Length == 0 && !text.Contains('`')) return new ProtectedText(text, []);
        var builder = new StringBuilder(text.Length);
        var replacements = new List<(string Marker, string Value)>();
        string prefix = "__ST";
        while (text.Contains(prefix, StringComparison.Ordinal)) prefix += "X";
        int index = 0;
        while (index < text.Length)
        {
            string? replacement = null;
            int length = 0;
            if (text[index] == '`')
            {
                int width = 1;
                while (index + width < text.Length && text[index + width] == '`') width++;
                int close = text.IndexOf(new string('`', width), index + width, StringComparison.Ordinal);
                if (close >= 0)
                {
                    length = close + width - index;
                    replacement = text.Substring(index, length);
                }
            }
            if (replacement is null)
            {
                foreach (var term in terms)
                {
                    if (!text.AsSpan(index).StartsWith(term.Source, StringComparison.Ordinal)) continue;
                    int end = index + term.Source.Length;
                    if (index > 0 && Word(text[index - 1]) && Word(term.Source[0])) continue;
                    if (end < text.Length && Word(text[end]) && Word(term.Source[^1])) continue;
                    replacement = term.Result;
                    length = term.Source.Length;
                    break;
                }
            }
            if (replacement is null) builder.Append(text[index++]);
            else
            {
                string marker = prefix + replacements.Count + "__";
                replacements.Add((marker, replacement));
                builder.Append(marker);
                index += length;
            }
        }
        return new ProtectedText(builder.ToString(), replacements);
    }

    private static bool Word(char value) => char.IsAsciiLetterOrDigit(value) || value == '_';
}

public sealed record ProtectedText(string Text, IReadOnlyList<(string Marker, string Value)> Replacements)
{
    public string Restore(string translated)
    {
        foreach (var (marker, value) in Replacements)
        {
            if (!translated.Contains(marker, StringComparison.Ordinal))
                throw new InvalidOperationException("引擎未保留术语或代码标记，请更换引擎或调整术语");
            translated = translated.Replace(marker, value, StringComparison.Ordinal);
        }
        return translated;
    }
}
