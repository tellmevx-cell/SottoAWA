using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SottoAwA.Core;

namespace SottoAwA.Services;

/// <summary>
/// Shared SSE streaming helper for OpenAI-compatible chat completion APIs (Bilibili Index-Translate & OpenAI).
/// 100% NativeAOT safe via source-generated OpenAiChatRequest + JsonDocument streaming parser.
/// </summary>
internal static class SseChatClient
{
    public static async Task<string> CompleteAsync(
        string endpointUrl,
        string? apiKey,
        OpenAiChatRequest payload,
        Action<string>? onStreamPartial,
        CancellationToken ct)
    {
        using var timeout = NetworkGate.Begin(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        ct = timeout.Token;
        payload.Stream = onStreamPartial is not null;
        string json = JsonSerializer.Serialize(payload, AppJsonContext.Default.OpenAiChatRequest);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        var completionOption = payload.Stream
            ? HttpCompletionOption.ResponseHeadersRead
            : HttpCompletionOption.ResponseContentRead;

        using var resp = await SharedHttp.Client.SendAsync(req, completionOption, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await resp.Content.ReadAsStringAsync(ct);
            string? detail = ExtractErrorMessage(errBody);
            throw new InvalidOperationException(detail ?? $"服务返回 HTTP {(int)resp.StatusCode}");
        }

        if (!payload.Stream)
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            string content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? "";
            if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("模型返回空内容");
            return content.Trim();
        }

        await using var respStream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(respStream, Encoding.UTF8);
        var sb = new StringBuilder();
        bool finished = false;
        while (true)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                if (!finished) throw new InvalidOperationException("输出流提前断开，请重试");
                break;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            ReadOnlySpan<char> data = line.AsSpan(5).Trim();
            if (data.IsEmpty) continue;
            if (data.SequenceEqual("[DONE]")) break;

            try
            {
                using var chunk = JsonDocument.Parse(data.ToString());
                if (chunk.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0)
                {
                    var choice = choices[0];
                    if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                    {
                        if (reason.GetString() == "length") throw new InvalidOperationException("输出超出模型长度限制，请缩短原文");
                        finished = true;
                    }
                    if (choice.TryGetProperty("delta", out var delta) &&
                        delta.TryGetProperty("content", out var contentEl) &&
                        contentEl.ValueKind == JsonValueKind.String)
                    {
                        string piece = contentEl.GetString() ?? "";
                        if (piece.Length > 0)
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(30));
                            sb.Append(piece);
                            onStreamPartial?.Invoke(sb.ToString());
                        }
                    }
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("模型响应格式异常，请重试", ex);
            }
        }

        string final = sb.ToString().Trim();
        if (final.Length == 0)
            throw new InvalidOperationException("模型返回空内容");
        return final;
    }

    private static string? ExtractErrorMessage(string body)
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
}

/// <summary>
/// Keyless Bilibili Index-Translate streaming LLM translator.
/// </summary>
public sealed class BilibiliTranslateProvider : ITranslationProvider
{
    private const string Endpoint = "https://index-translate.bilibili.com/v1/chat/completions";
    private const string Model = "Index-Translate-9B";

    public string Id => "bilibili";
    public string DisplayName => "Bilibili AI";
    public bool SupportsStreaming => true;
    public bool SupportsIndexedBatch => true;

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStreamPartial,
        CancellationToken ct)
    {
        string targetName = Languages.GetName(request.TargetLang);
        string srcName = request.SourceLang == "auto" ? "" : Languages.GetName(request.SourceLang);
        string prompt = string.IsNullOrWhiteSpace(request.CustomInstruction)
            ? $"Translate the following text into {Languages.GetEnglishName(request.TargetLang)}. Output only the translation, with no explanation.\n\n{request.Text}"
            : $"请将以下{srcName}文本译为{targetName}，遵循补充指令。\n\n〖源文〗\n{request.Text}\n\n〖约束要求〗\n〖注意〗{request.CustomInstruction}\n\n按指定的目标语言只输出译文。";

        var payload = new OpenAiChatRequest
        {
            Model = Model,
            Temperature = 0,
            ChatTemplateKwargs = new Dictionary<string, bool> { ["enable_thinking"] = false },
            Messages =
            [
                new OpenAiMessage { Role = "user", Content = prompt },
            ],
        };

        string result = await SseChatClient.CompleteAsync(Endpoint, null, payload, onStreamPartial, ct);
        return new TranslationResult(Id, result, LangDetector.DetectDominant(request.Text));
    }
}

/// <summary>
/// Configurable OpenAI-compatible streaming provider (OpenAI, DeepSeek, SiliconFlow, Ollama, etc.).
/// </summary>
public sealed class OpenAiProvider : ITranslationProvider
{
    private readonly Func<(AppSettings Settings, string ApiKey)> _configAccessor;

    public OpenAiProvider(Func<(AppSettings Settings, string ApiKey)> configAccessor)
    {
        _configAccessor = configAccessor;
    }

    public string Id => "openai";
    public string DisplayName => "AI 翻译";
    public bool SupportsStreaming => true;
    public bool SupportsIndexedBatch => true;

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStreamPartial,
        CancellationToken ct)
    {
        var (settings, apiKey) = _configAccessor();
        string baseUrl = string.IsNullOrWhiteSpace(settings.OpenAiBaseUrl)
            ? "https://api.openai.com/v1"
            : settings.OpenAiBaseUrl.Trim().TrimEnd('/');
        string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/chat/completions";

        bool isLoopback = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
                          (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
        if (!isLoopback && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在「设置」中配置 OpenAI API Key");

        string model = string.IsNullOrWhiteSpace(settings.OpenAiModel) ? "gpt-4o-mini" : settings.OpenAiModel.Trim();
        string targetEn = Languages.GetEnglishName(request.TargetLang);

        string mode = request.Action == "default" ? settings.OpenAiMode : request.Action;
        string systemPrompt = mode switch
        {
            "name" => "Return one concise English identifier phrase, words separated by spaces, no punctuation or explanation.",
            "commit" => "Write a concise Conventional Commits subject in English from the supplied diff or change notes. No Markdown.",
            "comments" => $"Translate only code comments into {targetEn}. Preserve all code, identifiers, whitespace and string literals. Return raw code only.",
            "error" => $"Explain this error in {targetEn}. Identify likely causes, distinguish uncertainty and suggest concise debugging steps. Preserve exact identifiers.",
            "technical" => $"Explain this technical passage in {targetEn}. Preserve identifiers and code blocks. Provide a brief example when useful.",
            "custom" when !string.IsNullOrWhiteSpace(settings.OpenAiCustomPrompt) => settings.OpenAiCustomPrompt.Replace("{target}", targetEn, StringComparison.Ordinal),
            "custom" => throw new InvalidOperationException("请在翻译引擎设置中填写自定义提示词"),
            "polish" => "You are an expert editor. Polish and improve the user's text while preserving its original language and meaning. Output only the polished text.",
            "summarize" => $"You are a concise summarizer. Summarize the key points in {targetEn}. Output only the summary.",
            _ => $"You are a professional translator. Translate the user's text into {targetEn}. Output ONLY the translation without quotes, notes, or explanations.",
        };

        if (!string.IsNullOrWhiteSpace(request.CustomInstruction))
            systemPrompt += "\nAdditional constraint: " + request.CustomInstruction;
        if (mode == "translate" && request.Action == "default" && !string.IsNullOrWhiteSpace(settings.OpenAiCustomPrompt))
            systemPrompt += "\nAdditional instruction: " + settings.OpenAiCustomPrompt.Replace("{target}", targetEn, StringComparison.Ordinal);

        var payload = new OpenAiChatRequest
        {
            Model = model,
            Temperature = 0.1,
            Messages =
            [
                new OpenAiMessage { Role = "system", Content = systemPrompt },
                new OpenAiMessage { Role = "user", Content = request.Text },
            ],
        };

        string result = await SseChatClient.CompleteAsync(endpoint, apiKey, payload, onStreamPartial, ct);
        return new TranslationResult(Id, result, LangDetector.DetectDominant(request.Text));
    }
}
