using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using SottoAwA.Core;

namespace SottoAwA.Services;

/// <summary>
/// Extracts visual text regions from OCR lines, samples background (2px outer ring quantized histogram)
/// and WCAG-AA high-contrast foreground colors directly from AwAUI.Graphics.Bitmap,
/// and batch-translates regions with progressive UI callbacks.
/// </summary>
public static class ImageTranslateEngine
{
    private const string IndexedBatchInstruction =
        "每行均以 [编号] 开头，严格保留相同 [编号] 并逐行一一对应输出译文，不要合并、拆分或遗漏行。";

    public static IReadOnlyList<OcrRegion> ExtractRegions(Bitmap bitmap, IReadOnlyList<OcrLine> lines)
    {
        if (lines.Count == 0 || bitmap.Width <= 0 || bitmap.Height <= 0)
            return [];

        // Sort top-to-bottom, left-to-right
        var sorted = lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text) && !l.Box.IsEmpty)
            .OrderBy(l => l.Box.Y)
            .ThenBy(l => l.Box.X)
            .ToList();

        // Merge vertically adjacent lines that share left alignment & similar line height into clean paragraphs
        var groups = new List<List<OcrLine>>();
        foreach (var line in sorted)
        {
            List<OcrLine>? targetGroup = null;
            for (int i = groups.Count - 1; i >= 0; i--)
            {
                var prev = groups[i][^1];
                int verticalGap = line.Box.Y - prev.Box.Bottom;
                double avgH = (prev.Box.Height + line.Box.Height) * 0.5;
                bool heightSimilar = Math.Abs(prev.Box.Height - line.Box.Height) <= avgH * 0.35;
                bool closeVertically = verticalGap >= -avgH * 0.2 && verticalGap <= avgH * 0.55;
                bool leftAligned = Math.Abs(line.Box.X - prev.Box.X) <= Math.Max(24, avgH * 1.4);
                bool horizontallyOverlaps = line.Box.X < prev.Box.Right && prev.Box.X < line.Box.Right;
                bool prevLooksSentence = prev.Text.Length >= 18 && !prev.Text.EndsWith(':') && !prev.Text.EndsWith('：');

                if (heightSimilar && closeVertically && leftAligned && horizontallyOverlaps && prevLooksSentence)
                {
                    targetGroup = groups[i];
                    break;
                }
            }

            if (targetGroup is not null) targetGroup.Add(line);
            else groups.Add([line]);
        }

        var regions = new List<OcrRegion>(groups.Count);
        int id = 1;
        foreach (var g in groups)
        {
            int minX = g.Min(l => l.Box.X);
            int minY = g.Min(l => l.Box.Y);
            int maxR = g.Max(l => l.Box.Right);
            int maxB = g.Max(l => l.Box.Bottom);

            minX = Math.Clamp(minX, 0, bitmap.Width - 1);
            minY = Math.Clamp(minY, 0, bitmap.Height - 1);
            int w = Math.Clamp(maxR - minX, 1, bitmap.Width - minX);
            int h = Math.Clamp(maxB - minY, 1, bitmap.Height - minY);
            var box = new PixelRect(minX, minY, w, h);

            string joined = JoinLines(g);
            var (bg, fg) = SampleColors(bitmap, box);
            double lineH = g.Average(l => (double)l.Box.Height);

            regions.Add(new OcrRegion(
                Id: id++,
                Box: box,
                SourceText: joined,
                TranslatedText: string.Empty,
                Background: bg,
                Foreground: fg,
                LineCount: g.Count,
                LineHeight: lineH));
        }
        return regions;
    }

    public static async Task<(IReadOnlyList<OcrRegion> Regions, string DetectedLang, string TargetLang)> TranslateRegionsAsync(
        IReadOnlyList<OcrRegion> regions,
        string sourceLang,
        string targetLang,
        string defaultTargetLang,
        IReadOnlyList<ITranslationProvider> providers,
        Action<IReadOnlyList<OcrRegion>, string, string>? onProgress,
        CancellationToken ct)
    {
        if (regions.Count == 0)
            return (regions, "en", defaultTargetLang);

        string joinedAll = string.Join("\n", regions.Select(r => r.SourceText));
        string detected = LangDetector.DetectDominant(joinedAll);
        string resolvedTarget = LangDetector.ResolveTargetLanguage(joinedAll, targetLang, defaultTargetLang);

        var activeProvider = providers.FirstOrDefault()
            ?? throw new InvalidOperationException("请至少启用一个翻译服务");

        var working = regions.ToArray();

        // Deduplicate unique translatable texts
        var uniqueList = new List<string>();
        var textToIndices = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < working.Length; i++)
        {
            if (!ShouldTranslate(working[i].SourceText))
            {
                working[i] = working[i] with { TranslatedText = working[i].SourceText };
                continue;
            }
            string key = working[i].SourceText;
            if (!textToIndices.TryGetValue(key, out var list))
            {
                list = [];
                textToIndices[key] = list;
                uniqueList.Add(key);
            }
            list.Add(i);
        }

        if (uniqueList.Count == 0)
            return (working, detected, resolvedTarget);

        // Fast-path: prefer native array-batching providers (Microsoft Edge / Google dict-chrome-ex)
        // for 1-to-1 exact OCR region alignment in a single HTTP request!
        var batchProviders = providers.OfType<IBatchTranslationProvider>().ToList();
        if (batchProviders.Count > 0)
        {
            var nativeBatches = SplitBatches(uniqueList, maxItems: 25, maxChars: 2400);
            bool nativeAllOk = true;
            foreach (var batch in nativeBatches)
            {
                ct.ThrowIfCancellationRequested();
                bool batchDone = false;
                foreach (var bp in batchProviders)
                {
                    try
                    {
                        var (translatedList, det) = await bp.TranslateBatchAsync(batch, sourceLang, resolvedTarget, ct);
                        if (translatedList.Count == batch.Count && translatedList.All(t => !string.IsNullOrWhiteSpace(t)))
                        {
                            if (!string.IsNullOrEmpty(det)) detected = det;
                            for (int i = 0; i < batch.Count; i++)
                            {
                                if (!string.IsNullOrWhiteSpace(translatedList[i]))
                                    ApplyToIndices(working, textToIndices[batch[i]], translatedList[i].Trim());
                            }
                            onProgress?.Invoke(working.ToArray(), detected, resolvedTarget);
                            batchDone = true;
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch
                    {
                        // Try next batch provider
                    }
                }
                if (!batchDone)
                {
                    nativeAllOk = false;
                    break;
                }
            }
            if (nativeAllOk)
                return (working, detected, resolvedTarget);
        }

        // Split into batches of up to 12 items / 900 chars for non-array providers
        var batches = SplitBatches(uniqueList, activeProvider.SupportsIndexedBatch ? 10 : 16, 900);

        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            bool useIndexed = false;

            TranslationResult? res = null;
            Exception? lastErr = null;
            foreach (var provider in providers)
            {
                try
                {
                    useIndexed = provider.SupportsIndexedBatch && batch.Count > 1;
                    string input = FormatBatch(batch, useIndexed);
                    string? instruction = useIndexed ? IndexedBatchInstruction : null;
                    var req = new TranslationRequest(input, sourceLang, resolvedTarget, instruction, AllowDictionary: false, Action: "translate");
                    res = await provider.TranslateAsync(req, null, ct);
                    activeProvider = provider;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }

            if (res is null)
                throw lastErr ?? new InvalidOperationException("截图翻译失败");

            if (!string.IsNullOrEmpty(res.DetectedLang))
                detected = res.DetectedLang;

            var mapped = ParseBatchResult(res.Text, batch.Count, useIndexed);
            var missing = new List<int>();
            for (int i = 0; i < batch.Count; i++)
            {
                if (mapped.TryGetValue(i, out var translated) && !string.IsNullOrWhiteSpace(translated))
                {
                    ApplyToIndices(working, textToIndices[batch[i]], translated.Trim());
                }
                else
                {
                    missing.Add(i);
                }
            }

            // Fallback per-item translation only for misaligned items
            foreach (int idx in missing)
            {
                ct.ThrowIfCancellationRequested();
                var singleReq = new TranslationRequest(batch[idx], sourceLang, resolvedTarget, null, AllowDictionary: false, Action: "translate");
                var singleRes = await activeProvider.TranslateAsync(singleReq, null, ct);
                if (string.IsNullOrWhiteSpace(singleRes.Text)) throw new InvalidOperationException("部分区域未返回译文，请重试");
                ApplyToIndices(working, textToIndices[batch[idx]], singleRes.Text.Trim());
            }

            onProgress?.Invoke(working.ToArray(), detected, resolvedTarget);
        }

        return (working, detected, resolvedTarget);
    }

    private static void ApplyToIndices(OcrRegion[] regions, List<int> indices, string translated)
    {
        foreach (int idx in indices)
            regions[idx] = regions[idx] with { TranslatedText = translated };
    }

    private static string JoinLines(List<OcrLine> lines)
    {
        if (lines.Count == 1) return lines[0].Text;
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            string t = lines[i].Text.Trim();
            if (t.Length == 0) continue;
            if (sb.Length > 0)
            {
                char prev = sb[^1];
                char next = t[0];
                if (prev < 128 && next < 128) sb.Append(' ');
            }
            sb.Append(t);
        }
        return sb.ToString();
    }

    private static bool ShouldTranslate(string text)
    {
        foreach (char c in text)
        {
            if (char.IsLetter(c)) return true;
        }
        return false;
    }

    private static List<List<string>> SplitBatches(List<string> items, int maxItems, int maxChars)
    {
        var batches = new List<List<string>>();
        var current = new List<string>();
        int chars = 0;
        foreach (var item in items)
        {
            if (current.Count > 0 && (current.Count >= maxItems || chars + item.Length > maxChars))
            {
                batches.Add(current);
                current = [];
                chars = 0;
            }
            current.Add(item);
            chars += item.Length;
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    private static string FormatBatch(List<string> items, bool indexed)
    {
        if (items.Count == 1) return items[0];
        var sb = new StringBuilder();
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            string clean = items[i].Replace("\r", " ").Replace("\n", " ");
            if (indexed) sb.Append('[').Append(i + 1).Append("] ");
            sb.Append(clean);
        }
        return sb.ToString();
    }

    private static Dictionary<int, string> ParseBatchResult(string text, int expectedCount, bool indexed)
    {
        var map = new Dictionary<int, string>();
        if (expectedCount == 1)
        {
            map[0] = text.Trim();
            return map;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (indexed)
        {
            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (line.Length >= 4 && line[0] == '[')
                {
                    int close = line.IndexOf(']');
                    if (close > 1 && int.TryParse(line.AsSpan(1, close - 1), out int num) && num >= 1 && num <= expectedCount)
                    {
                        map[num - 1] = line[(close + 1)..].Trim();
                    }
                }
            }
        }
        else if (lines.Length == expectedCount)
        {
            for (int i = 0; i < expectedCount; i++)
                map[i] = lines[i].Trim();
        }
        return map;
    }

    // ---- Color Sampling (2px outer ring background + WCAG-AA high-contrast foreground) ----

    private static (RgbColor Bg, RgbColor Fg) SampleColors(Bitmap bmp, PixelRect box)
    {
        var bg = SampleBackground(bmp, box);
        var fg = SampleForeground(bmp, box, bg);
        return (bg, fg);
    }

    private static RgbColor ReadPixel(Bitmap bmp, int x, int y)
    {
        x = Math.Clamp(x, 0, bmp.Width - 1);
        y = Math.Clamp(y, 0, bmp.Height - 1);
        var row = bmp.GetRow(y);
        int i = x * 4;
        // Bitmap is BGRA8888
        return new RgbColor(row[i + 2], row[i + 1], row[i]);
    }

    private static RgbColor SampleBackground(Bitmap bmp, PixelRect box)
    {
        int rMinX = Math.Max(0, box.X - 2);
        int rMinY = Math.Max(0, box.Y - 2);
        int rMaxX = Math.Min(bmp.Width, box.Right + 2);
        int rMaxY = Math.Min(bmp.Height, box.Bottom + 2);

        var buckets = new Dictionary<int, (int Count, int R, int G, int B)>();
        void Add(int x, int y)
        {
            var c = ReadPixel(bmp, x, y);
            int key = ((c.R >> 4) << 8) | ((c.G >> 4) << 4) | (c.B >> 4);
            buckets.TryGetValue(key, out var cur);
            buckets[key] = (cur.Count + 1, cur.R + c.R, cur.G + c.G, cur.B + c.B);
        }

        int stepX = Math.Max(1, (rMaxX - rMinX) / 40);
        int stepY = Math.Max(1, (rMaxY - rMinY) / 24);

        for (int y = rMinY; y < box.Y; y++)
            for (int x = rMinX; x < rMaxX; x += stepX) Add(x, y);
        for (int y = box.Bottom; y < rMaxY; y++)
            for (int x = rMinX; x < rMaxX; x += stepX) Add(x, y);
        for (int y = box.Y; y < box.Bottom; y += stepY)
        {
            for (int x = rMinX; x < box.X; x++) Add(x, y);
            for (int x = box.Right; x < rMaxX; x++) Add(x, y);
        }

        if (buckets.Count == 0)
        {
            Add(box.X, box.Y);
            Add(box.Right - 1, box.Y);
            Add(box.X, box.Bottom - 1);
            Add(box.Right - 1, box.Bottom - 1);
        }

        var best = (Count: 0, R: 255, G: 255, B: 255);
        foreach (var b in buckets.Values)
            if (b.Count > best.Count) best = b;

        if (best.Count == 0) return new RgbColor(255, 255, 255);
        return new RgbColor((byte)(best.R / best.Count), (byte)(best.G / best.Count), (byte)(best.B / best.Count));
    }

    private static RgbColor SampleForeground(Bitmap bmp, PixelRect box, RgbColor bg)
    {
        int stepX = Math.Max(1, box.Width / 28);
        int stepY = Math.Max(1, box.Height / 18);

        var samples = new List<(RgbColor C, double Dist)>(96);
        double maxDist = 0;
        for (int y = box.Y; y < box.Bottom; y += stepY)
        {
            for (int x = box.X; x < box.Right; x += stepX)
            {
                var c = ReadPixel(bmp, x, y);
                double d = ColorDistance(c, bg);
                if (d > maxDist) maxDist = d;
                samples.Add((c, d));
            }
        }

        if (maxDist < 32) return FallbackInk(bg);

        double cutoff = Math.Max(32.0, maxDist * 0.55);
        int sr = 0, sg = 0, sb = 0, count = 0;
        foreach (var s in samples)
        {
            if (s.Dist >= cutoff)
            {
                sr += s.C.R; sg += s.C.G; sb += s.C.B; count++;
            }
        }
        if (count == 0) return FallbackInk(bg);

        var fg = new RgbColor((byte)(sr / count), (byte)(sg / count), (byte)(sb / count));
        return EnsureContrast(fg, bg);
    }

    private static double ColorDistance(RgbColor a, RgbColor b)
    {
        double dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
        return Math.Sqrt(2 * dr * dr + 4 * dg * dg + 3 * db * db);
    }

    private static double RelativeLuminance(RgbColor c)
    {
        static double Ch(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static double ContrastRatio(RgbColor a, RgbColor b)
    {
        double l1 = RelativeLuminance(a), l2 = RelativeLuminance(b);
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    private static RgbColor FallbackInk(RgbColor bg) =>
        RelativeLuminance(bg) > 0.4 ? new RgbColor(26, 31, 41) : new RgbColor(242, 245, 249);

    private static RgbColor EnsureContrast(RgbColor fg, RgbColor bg)
    {
        if (ContrastRatio(fg, bg) >= 4.5) return fg;
        var anchor = FallbackInk(bg);
        for (int step = 1; step <= 8; step++)
        {
            double t = step / 8.0;
            var cand = new RgbColor(
                (byte)Math.Round(fg.R * (1 - t) + anchor.R * t),
                (byte)Math.Round(fg.G * (1 - t) + anchor.G * t),
                (byte)Math.Round(fg.B * (1 - t) + anchor.B * t));
            if (ContrastRatio(cand, bg) >= 4.5) return cand;
        }
        return anchor;
    }
}
