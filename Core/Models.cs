using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SottoAwA.Core;

public sealed record LanguageOption(string Code, string Name, string ShortName);

public static class Languages
{
    public static readonly IReadOnlyList<LanguageOption> SourceList =
    [
        new("auto", "自动检测", "自动"),
        new("zh-HANS", "中文 (简体)", "中文"),
        new("en", "英语", "英语"),
        new("ja", "日语", "日语"),
        new("ko", "韩语", "韩语"),
        new("fr", "法语", "法语"),
        new("de", "德语", "德语"),
        new("es", "西班牙语", "西语"),
        new("ru", "俄语", "俄语"),
        new("pt", "葡萄牙语", "葡语"),
        new("it", "意大利语", "意语"),
    ];

    public static readonly IReadOnlyList<LanguageOption> TargetList =
    [
        new("auto", "自动互译", "自动"),
        new("zh-HANS", "中文 (简体)", "中文"),
        new("en", "英语", "英语"),
        new("ja", "日语", "日语"),
        new("ko", "韩语", "韩语"),
        new("fr", "法语", "法语"),
        new("de", "德语", "德语"),
        new("es", "西班牙语", "西语"),
        new("ru", "俄语", "俄语"),
        new("pt", "葡萄牙语", "葡语"),
        new("it", "意大利语", "意语"),
    ];

    public static string GetName(string code, bool isSource = false)
    {
        if (code == "auto") return isSource ? "自动检测" : "自动互译";
        foreach (var item in TargetList)
        {
            if (item.Code == code) return item.Name;
        }
        return code;
    }

    public static string GetEnglishName(string code) => code switch
    {
        "zh-HANS" => "Simplified Chinese",
        "en" => "English",
        "ja" => "Japanese",
        "ko" => "Korean",
        "fr" => "French",
        "de" => "German",
        "es" => "Spanish",
        "ru" => "Russian",
        "pt" => "Portuguese",
        "it" => "Italian",
        _ => "the target language",
    };
}

public sealed record TranslationRequest(
    string Text,
    string SourceLang,
    string TargetLang,
    string? CustomInstruction = null,
    bool AllowDictionary = true,
    string Action = "default",
    bool Refresh = false);

public sealed record DictionaryDefinition(string Pos, string Meaning);

public sealed record DictionaryEntry(
    string Word,
    string? UkPhone,
    string? UsPhone,
    IReadOnlyList<DictionaryDefinition> Definitions,
    IReadOnlyList<(string En, string Zh)> Examples);

public sealed record TranslationResult(
    string ProviderId,
    string Text,
    string? DetectedLang = null,
    DictionaryEntry? Dictionary = null,
    string? Origin = null);

public enum CardStatus
{
    Idle,
    Loading,
    Streaming,
    Done,
    Error,
}

public sealed record ProviderCardState(
    string ProviderId,
    string ProviderName,
    CardStatus Status,
    string Text,
    string? ErrorMessage,
    bool Collapsed,
    DictionaryEntry? Dictionary = null,
    string? DetectedLang = null,
    string? Origin = null,
    bool CanRemember = false);

public sealed record PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

public sealed record RgbColor(byte R, byte G, byte B)
{
    public string ToCssHex() => $"#{R:X2}{G:X2}{B:X2}";
}

public sealed record OcrLine(string Text, PixelRect Box);

public sealed record OcrRegion(
    int Id,
    PixelRect Box,
    string SourceText,
    string TranslatedText,
    RgbColor Background,
    RgbColor Foreground,
    int LineCount,
    double LineHeight);

public sealed class HistoryItem
{
    public string Id { get; set; } = string.Empty;
    public string SourceText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public string SourceLang { get; set; } = "auto";
    public string TargetLang { get; set; } = "zh-HANS";
    public string ProviderName { get; set; } = string.Empty;
    public long TimestampUnix { get; set; }
    public bool Truncated { get; set; }
}

public sealed record AppSettings
{
    public string ThemeMode { get; set; } = "system"; // system | light | dark
    public string DefaultTargetLang { get; set; } = "zh-HANS";
    public string ScreenshotMode { get; set; } = "overlay"; // overlay | bubble | ocr
    public bool OfflineOnly { get; set; }
    public bool SaveHistory { get; set; } = true;
    public bool UseTranslationMemory { get; set; } = true;
    public string Glossary { get; set; } = string.Empty;
    public bool AutoCheckUpdates { get; set; }
    public int CaptureIntervalSeconds { get; set; } = 3;

    // Enabled translation providers (lean curated set)
    public bool EnableMicrosoft { get; set; } = true;
    public bool EnableYoudao { get; set; } = true;
    public bool EnableGoogle { get; set; } = true;
    public bool EnableBilibili { get; set; } = true;
    public bool EnableOpenAi { get; set; } = false;

    // OpenAI-compatible settings (API key stored separately in SecureStorage)
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OpenAiModel { get; set; } = "gpt-4o-mini";
    public string OpenAiMode { get; set; } = "translate"; // translate | polish | summarize | custom
    public string OpenAiCustomPrompt { get; set; } = string.Empty;
    public string? OpenAiCredentialId { get; set; }

    // OCR engine settings ("paddle" = local PP-OCRv6 SIMD worker, "windows" = enhanced local Windows OCR, "vision" = online Vision LLM)
    public string OcrEngineMode { get; set; } = "paddle";
    public string PaddleOcrTier { get; set; } = "small"; // small | tiny | cascade
    public string VisionBaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";
    public string VisionModel { get; set; } = "glm-4v-flash";
    public string? VisionCredentialId { get; set; }
    public bool OcrFallbackToLocal { get; set; } = true;

    public bool AutoCopyFirstResult { get; set; } = false;
    public bool AutoStart { get; set; } = false;
    public int ReadingFontSize { get; set; } = 14;

    // Customizable global hotkeys (empty string = unbound)
    public string HotKeyBubble { get; set; } = "Ctrl+Alt+A";
    public string HotKeyScreenshot { get; set; } = "Ctrl+Alt+S";
    public string HotKeySelection { get; set; } = "Ctrl+Alt+D";
}

public sealed class OcrWorkerRequest
{
    [JsonPropertyName("png")]
    public string Png { get; set; } = string.Empty;

    [JsonPropertyName("lang")]
    public string? Lang { get; set; }
}

public sealed class OcrWorkerLineDto
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("box")]
    public int[] Box { get; set; } = [];
}

public sealed class OcrWorkerResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("lines")]
    public List<OcrWorkerLineDto>? Lines { get; set; }
}

public sealed class OpenAiChatRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.1;

    [JsonPropertyName("stream")]
    public bool Stream { get; set; }

    [JsonPropertyName("messages")]
    public List<OpenAiMessage> Messages { get; set; } = [];

    [JsonPropertyName("chat_template_kwargs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, bool>? ChatTemplateKwargs { get; set; }
}

public sealed class OpenAiMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<HistoryItem>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(OcrWorkerRequest))]
[JsonSerializable(typeof(OcrWorkerResponse))]
[JsonSerializable(typeof(OpenAiChatRequest))]
public partial class AppJsonContext : JsonSerializerContext;
