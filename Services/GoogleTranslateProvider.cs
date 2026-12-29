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
/// Keyless Google Translate provider supporting both Chrome extension native batch endpoint
/// (translate_a/t?client=dict-chrome-ex) and classic gtx single endpoint (same strategy as Immersive Translate).
/// 100% NativeAOT safe via JsonDocument.
/// </summary>
public sealed class GoogleTranslateProvider : ITranslationProvider, IBatchTranslationProvider
{
    private const string BatchEndpoint = "https://translate.googleapis.com/translate_a/t";
    private const string SingleEndpoint = "https://translate.googleapis.com/translate_a/single";

    public string Id => "google";
    public string DisplayName => "Google";
    public bool SupportsStreaming => false;
    public bool SupportsIndexedBatch => false;

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStreamPartial,
        CancellationToken ct)
    {
        try
        {
            var (results, detected) = await TranslateBatchAsync([request.Text], request.SourceLang, request.TargetLang, ct);
            if (results.Count > 0 && !string.IsNullOrWhiteSpace(results[0]))
                return new TranslationResult(Id, results[0], detected);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back cleanly to classic gtx single endpoint
        }

        return await TranslateSingleGtxAsync(request, ct);
    }

    public async Task<(IReadOnlyList<string> Translations, string? DetectedLang)> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLang,
        string targetLang,
        CancellationToken ct)
    {
        if (texts.Count == 0)
            return ([], null);

        string sl = MapLang(sourceLang);
        string tl = MapLang(targetLang);
        string url = $"{BatchEndpoint}?client=dict-chrome-ex&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}";

        var formPairs = new List<KeyValuePair<string, string>>(texts.Count);
        foreach (var t in texts)
            formPairs.Add(new KeyValuePair<string, string>("q", t));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(formPairs),
        };
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

        HttpResponseMessage resp;
        try
        {
            resp = await SharedHttp.Client.SendAsync(req, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Google 翻译超时（可能需要代理）");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Google 网络不可达（可能需要代理）");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Google 返回 HTTP {(int)resp.StatusCode}");

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Google 响应格式异常");

            var results = new List<string>(texts.Count);
            string? detected = null;

            // When sl == "auto", dict-chrome-ex returns [["译文","en"], ...] (or ["译文","en"] for single item? Actually always array of [text, lang] for auto, or array of strings for explicit sl)
            if (texts.Count == 1 && root.GetArrayLength() == 2 && root[0].ValueKind == JsonValueKind.String && root[1].ValueKind == JsonValueKind.String)
            {
                results.Add(root[0].GetString()!.Trim());
                detected = MapDetected(root[1].GetString());
            }
            else
            {
                foreach (var elem in root.EnumerateArray())
                {
                    if (elem.ValueKind == JsonValueKind.String)
                    {
                        results.Add((elem.GetString() ?? string.Empty).Trim());
                    }
                    else if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() > 0)
                    {
                        string tr = elem[0].ValueKind == JsonValueKind.String ? (elem[0].GetString() ?? string.Empty).Trim() : string.Empty;
                        results.Add(tr);
                        if (detected is null && elem.GetArrayLength() > 1 && elem[1].ValueKind == JsonValueKind.String)
                            detected = MapDetected(elem[1].GetString());
                    }
                }
            }

            return (results, detected);
        }
    }

    private async Task<TranslationResult> TranslateSingleGtxAsync(TranslationRequest request, CancellationToken ct)
    {
        string sl = MapLang(request.SourceLang);
        string tl = MapLang(request.TargetLang);
        string url = $"{SingleEndpoint}?client=gtx&dt=t&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&q={Uri.EscapeDataString(request.Text)}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0");

        HttpResponseMessage resp;
        try
        {
            resp = await SharedHttp.Client.SendAsync(req, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Google 翻译超时（可能需要代理）");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Google 网络不可达（可能需要代理）");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Google 返回 HTTP {(int)resp.StatusCode}");

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                throw new InvalidOperationException("Google 返回空响应");

            var sb = new StringBuilder();
            var segs = root[0];
            if (segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in segs.EnumerateArray())
                {
                    if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                        sb.Append(seg[0].GetString());
                }
            }

            string text = sb.ToString().Trim();
            if (text.Length == 0)
                throw new InvalidOperationException("Google 返回空译文");

            string? detected = null;
            if (root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String)
                detected = MapDetected(root[2].GetString());

            return new TranslationResult(Id, text, detected);
        }
    }

    private static string MapLang(string code) => code switch
    {
        "auto" => "auto",
        "zh-HANS" => "zh-CN",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "fr" => "fr",
        "de" => "de",
        "es" => "es",
        "ru" => "ru",
        "pt" => "pt",
        "it" => "it",
        _ => "zh-CN",
    };

    private static string? MapDetected(string? code) => code switch
    {
        "zh-CN" or "zh-TW" or "zh" => "zh-HANS",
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
