using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SottoAwA.Core;

namespace SottoAwA.Services;

/// <summary>
/// Free, keyless Microsoft Edge translation provider (same authorization-free endpoint used by
/// Microsoft Edge and Immersive Translate): POST https://edge.microsoft.com/translate/translatetext
/// Supports native JSON string-array batching with 1-to-1 alignment and fast China direct access.
/// 100% NativeAOT safe via AppJsonContext + JsonDocument.
/// </summary>
public sealed class MicrosoftEdgeProvider : ITranslationProvider, IBatchTranslationProvider
{
    private const string Endpoint = "https://edge.microsoft.com/translate/translatetext";

    public string Id => "microsoft";
    public string DisplayName => "微软翻译";
    public bool SupportsStreaming => false;
    public bool SupportsIndexedBatch => false;

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStreamPartial,
        CancellationToken ct)
    {
        var (results, detected) = await TranslateBatchAsync([request.Text], request.SourceLang, request.TargetLang, ct);
        string text = results.Count > 0 ? results[0] : string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("微软翻译返回空译文");

        return new TranslationResult(Id, text, detected);
    }

    public async Task<(IReadOnlyList<string> Translations, string? DetectedLang)> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLang,
        string targetLang,
        CancellationToken ct)
    {
        if (texts.Count == 0)
            return ([], null);

        string to = MapLang(targetLang);
        string from = sourceLang == "auto" ? string.Empty : MapLang(sourceLang);
        string url = string.IsNullOrEmpty(from)
            ? $"{Endpoint}?to={Uri.EscapeDataString(to)}"
            : $"{Endpoint}?from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}";

        var payloadList = texts is List<string> l ? l : new List<string>(texts);
        string bodyJson = JsonSerializer.Serialize(payloadList, AppJsonContext.Default.ListString);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(12));

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
        };
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");

        HttpResponseMessage resp;
        try
        {
            resp = await SharedHttp.Client.SendAsync(req, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("微软翻译请求超时");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("微软翻译网络不可达");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"微软翻译返回 HTTP {(int)resp.StatusCode}");

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            var root = doc.RootElement;

            // Edge translatetext wraps items in {"value":[...]} (or occasionally bare array)
            JsonElement items;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("value", out var valEl) && valEl.ValueKind == JsonValueKind.Array)
                items = valEl;
            else if (root.ValueKind == JsonValueKind.Array)
                items = root;
            else
                throw new InvalidOperationException("微软翻译响应格式异常");

            var output = new List<string>(texts.Count);
            string? detected = null;

            foreach (var item in items.EnumerateArray())
            {
                if (detected is null &&
                    item.TryGetProperty("detectedLanguage", out var detEl) &&
                    detEl.TryGetProperty("language", out var langEl) &&
                    langEl.ValueKind == JsonValueKind.String)
                {
                    detected = MapDetected(langEl.GetString());
                }

                string translated = string.Empty;
                if (item.TryGetProperty("translations", out var transArr) &&
                    transArr.ValueKind == JsonValueKind.Array &&
                    transArr.GetArrayLength() > 0 &&
                    transArr[0].TryGetProperty("text", out var textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    translated = (textEl.GetString() ?? string.Empty).Trim();
                }

                output.Add(translated);
            }

            return (output, detected);
        }
    }

    private static string MapLang(string code) => code switch
    {
        "zh-HANS" => "zh-Hans",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "fr" => "fr",
        "de" => "de",
        "es" => "es",
        "ru" => "ru",
        "pt" => "pt",
        "it" => "it",
        _ => "zh-Hans",
    };

    private static string? MapDetected(string? code) => code?.ToLowerInvariant() switch
    {
        "zh-hans" or "zh-hant" or "zh-chs" or "zh-cht" or "zh" => "zh-HANS",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "fr" => "fr",
        "de" => "de",
        "es" => "es",
        "ru" => "ru",
        "pt" => "pt",
        "it" => "it",
        _ => null,
    };
}
