using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using AwAUI.Imaging;
using SottoAwA.Core;
using PixelRect = SottoAwA.Core.PixelRect;

namespace SottoAwA.Services;

/// <summary>
/// High-accuracy online OCR service using any OpenAI-compatible Vision LLM endpoint
/// (e.g. Zhipu GLM-4V-Flash, SiliconFlow Qwen2.5-VL, OpenAI gpt-4o-mini, Doubao Vision, Ollama).
/// Extracts exact text + normalized 0..1000 bounding boxes for seamless in-place screenshot overlay,
/// with automatic graceful fallback to plain-text mode if a model omits coordinates.
/// 100% NativeAOT safe (uses Utf8JsonWriter + JsonDocument, zero reflection).
/// </summary>
public sealed class VisionOcrService
{
    private const string SystemPrompt = """
You are a high-precision OCR engine. Extract ALL visible text from the image accurately, preserving every word, punctuation mark, and code token without omission or hallucination.
Return ONLY a JSON array (no markdown fences, no explanation). Each element must be:
{"text":"exact text of this paragraph or visual block","box":[x1,y1,x2,y2]}
where x1,y1,x2,y2 are integers in 0..1000 normalized to the image width and height.
Merge consecutive lines that belong to the same paragraph into one item. Keep distinct headings, buttons, or separate labels as separate items.
If there is no text in the image, return [].
""";

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(
        Bitmap bitmap,
        string baseUrl,
        string model,
        string apiKey,
        CancellationToken ct = default)
    {
        string cleanBase = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://open.bigmodel.cn/api/paas/v4"
            : baseUrl.Trim().TrimEnd('/');
        string endpoint = cleanBase.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? cleanBase
            : cleanBase + "/chat/completions";

        bool isLoopback = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
                          (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
        if (!isLoopback && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在「设置 → 文字识别」中填写视觉模型 API Key");

        string effectiveModel = string.IsNullOrWhiteSpace(model) ? "glm-4v-flash" : model.Trim();
        byte[] pngBytes = PngCodec.Encode(bitmap);
        string dataUrl = "data:image/png;base64," + Convert.ToBase64String(pngBytes);

        string requestJson = BuildVisionRequestJson(effectiveModel, dataUrl);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        HttpResponseMessage resp;
        try
        {
            resp = await SharedHttp.Client.SendAsync(req, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("视觉 OCR 请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("视觉 OCR 网络连接失败：" + ex.Message);
        }

        using (resp)
        {
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                string? detail = ExtractError(body);
                throw new InvalidOperationException(detail ?? $"视觉 OCR 返回 HTTP {(int)resp.StatusCode}");
            }

            string content = ExtractAssistantContent(body);
            if (string.IsNullOrWhiteSpace(content))
                return [];

            return ParseVisionLines(content, bitmap.Width, bitmap.Height);
        }
    }

    public async Task<string> TestConnectionAsync(
        string baseUrl,
        string model,
        string apiKey,
        CancellationToken ct = default)
    {
        // Generate a tiny 180x48 white test bitmap with clear high-contrast bars (or test text recognition)
        using var bmp = CreateSimpleTestBitmap();
        var lines = await RecognizeAsync(bmp, baseUrl, model, apiKey, ct);
        return lines.Count > 0 ? $"识别成功：{lines[0].Text}" : "接口连通正常";
    }

    private static string BuildVisionRequestJson(string model, string dataUrl)
    {
        using var ms = new System.IO.MemoryStream(4096);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("model", model);
            w.WriteNumber("temperature", 0.0);
            w.WritePropertyName("messages");
            w.WriteStartArray();

            w.WriteStartObject();
            w.WriteString("role", "system");
            w.WriteString("content", SystemPrompt);
            w.WriteEndObject();

            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WritePropertyName("content");
            w.WriteStartArray();

            w.WriteStartObject();
            w.WriteString("type", "image_url");
            w.WritePropertyName("image_url");
            w.WriteStartObject();
            w.WriteString("url", dataUrl);
            w.WriteEndObject();
            w.WriteEndObject();

            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", "Extract all text and boxes as JSON.");
            w.WriteEndObject();

            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static IReadOnlyList<OcrLine> ParseVisionLines(string rawContent, int imgW, int imgH)
    {
        string trimmed = StripCodeFences(rawContent).Trim();

        // Try extracting JSON array even if the model added brief prose around it
        int start = trimmed.IndexOf('[');
        int end = trimmed.LastIndexOf(']');
        if (start >= 0 && end > start)
        {
            string slice = trimmed[start..(end + 1)];
            try
            {
                using var doc = JsonDocument.Parse(slice);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var result = new List<OcrLine>();
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        string text = el.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String
                            ? (tEl.GetString() ?? string.Empty).Trim()
                            : string.Empty;
                        if (text.Length == 0) continue;

                        PixelRect box = new(
                            Math.Min(12, imgW / 12),
                            Math.Min(12, imgH / 12),
                            Math.Max(4, imgW - Math.Min(24, imgW / 6)),
                            Math.Max(4, imgH - Math.Min(24, imgH / 6)));

                        if (el.TryGetProperty("box", out var bEl) && bEl.ValueKind == JsonValueKind.Array && bEl.GetArrayLength() == 4 &&
                            bEl[0].ValueKind == JsonValueKind.Number && bEl[1].ValueKind == JsonValueKind.Number &&
                            bEl[2].ValueKind == JsonValueKind.Number && bEl[3].ValueKind == JsonValueKind.Number)
                        {
                            double x1 = bEl[0].GetDouble();
                            double y1 = bEl[1].GetDouble();
                            double x2 = bEl[2].GetDouble();
                            double y2 = bEl[3].GetDouble();

                            // Handle 0..1 floats, 0..1000 normalized boxes, and direct pixel boxes
                            bool unitNorm = x2 <= 1.0 && y2 <= 1.0 && x1 >= 0 && y1 >= 0;
                            double scaleX = unitNorm ? imgW : (x2 <= 1000 && imgW > 0 ? imgW / 1000.0 : 1.0);
                            double scaleY = unitNorm ? imgH : (y2 <= 1000 && imgH > 0 ? imgH / 1000.0 : 1.0);

                            int px1 = Math.Clamp((int)Math.Round(x1 * scaleX), 0, Math.Max(0, imgW - 2));
                            int py1 = Math.Clamp((int)Math.Round(y1 * scaleY), 0, Math.Max(0, imgH - 2));
                            int px2 = Math.Clamp((int)Math.Round(x2 * scaleX), px1 + 2, imgW);
                            int py2 = Math.Clamp((int)Math.Round(y2 * scaleY), py1 + 2, imgH);
                            if (px2 > px1 + 2 && py2 > py1 + 2)
                                box = new PixelRect(px1, py1, px2 - px1, py2 - py1);
                        }

                        result.Add(new OcrLine(text, box));
                    }
                    if (result.Count > 0 || slice == "[]")
                        return result;
                }
            }
            catch
            {
                // Fall back to plain text below
            }
        }

        // Plain-text fallback when a Vision model ignores JSON formatting
        if (trimmed.Length == 0 || trimmed == "[]")
            return [];

        int padX = Math.Min(12, imgW / 14);
        int padY = Math.Min(10, imgH / 14);
        return [new OcrLine(trimmed, new PixelRect(padX, padY, Math.Max(4, imgW - padX * 2), Math.Max(4, imgH - padY * 2)))];
    }

    private static string StripCodeFences(string text)
    {
        string s = text.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            int nl = s.IndexOf('\n');
            if (nl >= 0) s = s[(nl + 1)..];
            if (s.EndsWith("```", StringComparison.Ordinal))
                s = s[..^3];
        }
        return s.Trim();
    }

    private static string ExtractAssistantContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var msg) &&
            msg.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static string? ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.String)
                return msg.GetString();
        }
        catch { }
        return null;
    }

    private static Bitmap CreateSimpleTestBitmap()
    {
        // Simple 64x32 white test image for fast connectivity check
        var bmp = new Bitmap(new AwAUI.PixelSize(64, 32), PixelFormat.Bgra8888);
        for (int y = 0; y < 32; y++)
        {
            var row = bmp.GetRow(y);
            for (int x = 0; x < 64; x++)
            {
                int i = x * 4;
                row[i] = 255; row[i + 1] = 255; row[i + 2] = 255; row[i + 3] = 255;
            }
        }
        bmp.Invalidate();
        return bmp;
    }
}
