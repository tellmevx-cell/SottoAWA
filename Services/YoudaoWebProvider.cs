using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SottoAwA.Core;

namespace SottoAwA.Services;

/// <summary>
/// Keyless Youdao web translator & V4 English dictionary lookup (ported cleanly from Sotto).
/// Uses AES-128-CBC + MD5 session keys and 100% NativeAOT-safe JsonDocument parsing.
/// </summary>
public sealed class YoudaoWebProvider : ITranslationProvider
{
    private const string HomeUrl = "https://fanyi.youdao.com";
    private const string ApiBase = "https://dict.youdao.com";
    private const string ClientId = "fanyideskweb";
    private const string ProductId = "webfanyi";
    private const string KeySeed = "dsfdsfdfanknefjnjdsa";
    private const string DictSeed = "uL1GrRjYUMbJTt36SotGGD33pUtqh6kM";

    private sealed record SessionKeys(HttpClient Client, string Secret, string AesKey, string AesIv, DateTimeOffset ExpiresAt);

    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private SessionKeys? _cachedSession;

    public string Id => "youdao";
    public string DisplayName => "有道翻译";
    public bool SupportsStreaming => false;
    public bool SupportsIndexedBatch => false;

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStreamPartial,
        CancellationToken ct)
    {
        if (request.AllowDictionary && request.TargetLang == "zh-HANS" && LangDetector.IsSingleEnglishWord(request.Text))
        {
            try
            {
                var dict = await LookupWordAsync(request.Text.Trim(), ct);
                if (dict is not null) return dict;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // Fall back to regular translation
            }
        }

        return await TranslateTextAsync(request, ct);
    }

    private async Task<TranslationResult?> LookupWordAsync(string word, CancellationToken ct)
    {
        const string keyFrom = "webdict";
        string salted = word + keyFrom;
        string len = (salted.Length % 10).ToString();
        string seed = ReverseAscii(DictSeed);
        string sign = Md5Hex("web" + word + len + seed + Md5Hex(salted));

        var form = new Dictionary<string, string>
        {
            ["q"] = word,
            ["le"] = "en",
            ["client"] = "web",
            ["t"] = len,
            ["sign"] = sign,
            ["keyfrom"] = keyFrom,
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/jsonapi_s?doctype=json&jsonversion=4")
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.Referrer = new Uri(HomeUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0");

        using var resp = await SharedHttp.Client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("ec", out var ec) ||
            !ec.TryGetProperty("word", out var w))
            return null;

        string? ukPhone = w.TryGetProperty("ukphone", out var ukp) ? ukp.GetString() : null;
        string? usPhone = w.TryGetProperty("usphone", out var usp) ? usp.GetString() : null;

        var defs = new List<DictionaryDefinition>();
        if (w.TryGetProperty("trs", out var trs) && trs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in trs.EnumerateArray())
            {
                string pos = item.TryGetProperty("pos", out var p) ? (p.GetString() ?? "").Trim() : "";
                string tran = item.TryGetProperty("tran", out var t) ? (t.GetString() ?? "").Trim() : "";
                if (tran.Length > 0) defs.Add(new DictionaryDefinition(pos, tran));
            }
        }
        if (defs.Count == 0) return null;

        var examples = new List<(string En, string Zh)>();
        if (doc.RootElement.TryGetProperty("blng_sents_part", out var blng) &&
            blng.TryGetProperty("sentence-pair", out var pairs) &&
            pairs.ValueKind == JsonValueKind.Array)
        {
            foreach (var pair in pairs.EnumerateArray())
            {
                string en = pair.TryGetProperty("sentence", out var s) ? (s.GetString() ?? "").Trim() : "";
                string zh = pair.TryGetProperty("sentence-translation", out var st) ? (st.GetString() ?? "").Trim() : "";
                if (en.Length > 0 && examples.Count < 2) examples.Add((en, zh));
            }
        }

        var summary = new StringBuilder();
        foreach (var d in defs)
        {
            if (summary.Length > 0) summary.Append('\n');
            if (d.Pos.Length > 0) summary.Append(d.Pos).Append(' ');
            summary.Append(d.Meaning);
        }

        var entry = new DictionaryEntry(word, ukPhone, usPhone, defs, examples);
        return new TranslationResult(Id, summary.ToString(), "en", entry);
    }

    private async Task<TranslationResult> TranslateTextAsync(TranslationRequest request, CancellationToken ct)
    {
        var session = await GetOrOpenSessionAsync(ct);
        var form = BuildSignedParams(ProductId, session.Secret);
        form["i"] = request.Text;
        form["from"] = MapLang(request.SourceLang);
        form["to"] = MapLang(request.TargetLang);
        form["dictResult"] = "false";

        using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/webtranslate")
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.Referrer = new Uri(HomeUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0");

        using var resp = await session.Client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            _cachedSession = null;
            throw new InvalidOperationException($"有道翻译返回 HTTP {(int)resp.StatusCode}");
        }

        string encrypted = (await resp.Content.ReadAsStringAsync(ct)).Trim();
        return DecodeTranslation(encrypted, session.AesKey, session.AesIv);
    }

    private async Task<SessionKeys> GetOrOpenSessionAsync(CancellationToken ct)
    {
        var existing = _cachedSession;
        if (existing is not null && DateTimeOffset.UtcNow < existing.ExpiresAt)
            return existing;

        await _sessionGate.WaitAsync(ct);
        try
        {
            existing = _cachedSession;
            if (existing is not null && DateTimeOffset.UtcNow < existing.ExpiresAt)
                return existing;

            var handler = new SocketsHttpHandler
            {
                CookieContainer = new CookieContainer(),
                UseCookies = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            var client = new HttpClient(new NetworkGate(handler)) { Timeout = TimeSpan.FromSeconds(12) };

            using (var homeReq = new HttpRequestMessage(HttpMethod.Get, HomeUrl))
            {
                homeReq.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                using var _ = await client.SendAsync(homeReq, ct);
            }

            var keyParams = BuildSignedParams("webfanyi-key-getter", ReverseAscii(KeySeed));
            string query = await new FormUrlEncodedContent(keyParams).ReadAsStringAsync(ct);
            using var keyReq = new HttpRequestMessage(HttpMethod.Get, ApiBase + "/webtranslate/key?" + query);
            keyReq.Headers.Referrer = new Uri(HomeUrl);
            keyReq.Headers.UserAgent.ParseAdd("Mozilla/5.0");

            using var keyResp = await client.SendAsync(keyReq, ct);
            if (!keyResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"有道会话初始化失败 (HTTP {(int)keyResp.StatusCode})");

            await using var stream = await keyResp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            if (!root.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 0)
                throw new InvalidOperationException("有道会话密钥获取失败");

            var data = root.GetProperty("data");
            string secret = data.GetProperty("secretKey").GetString() ?? "";
            string aesKey = data.GetProperty("aesKey").GetString() ?? "";
            string aesIv = data.GetProperty("aesIv").GetString() ?? "";
            if (secret.Length == 0 || aesKey.Length == 0 || aesIv.Length == 0)
                throw new InvalidOperationException("有道未返回完整会话密钥");

            var created = new SessionKeys(client, secret, aesKey, aesIv, DateTimeOffset.UtcNow.AddMinutes(10));
            _cachedSession = created;
            return created;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private TranslationResult DecodeTranslation(string base64Url, string aesKey, string aesIv)
    {
        // Convert Base64Url to standard Base64
        string s = base64Url.Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";

        byte[] cipherBytes = Convert.FromBase64String(s);
        byte[] keyBytes = MD5.HashData(Encoding.UTF8.GetBytes(aesKey));
        byte[] ivBytes = MD5.HashData(Encoding.UTF8.GetBytes(aesIv));

        using var aes = Aes.Create();
        aes.Key = keyBytes;
        aes.IV = ivBytes;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        byte[] plainBytes = aes.DecryptCbc(cipherBytes, ivBytes, PaddingMode.PKCS7);

        using var doc = JsonDocument.Parse(plainBytes);
        var root = doc.RootElement;
        if (root.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() != 0)
            throw new InvalidOperationException($"有道翻译错误码 {codeEl.GetInt32()}");

        var sb = new StringBuilder();
        if (root.TryGetProperty("translateResult", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            bool firstGroup = true;
            foreach (var group in groups.EnumerateArray())
            {
                if (!firstGroup) sb.Append('\n');
                firstGroup = false;
                if (group.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in group.EnumerateArray())
                {
                    if (part.TryGetProperty("tgt", out var tgt) && tgt.ValueKind == JsonValueKind.String)
                        sb.Append(tgt.GetString());
                }
            }
        }

        string text = sb.ToString().Trim();
        if (text.Length == 0)
            throw new InvalidOperationException("有道翻译返回空译文");

        string? detected = null;
        if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
        {
            string? pair = typeEl.GetString();
            if (!string.IsNullOrEmpty(pair))
            {
                int idx = pair.IndexOf('2');
                if (idx > 0) detected = MapDetected(pair[..idx]);
            }
        }

        return new TranslationResult(Id, text, detected);
    }

    private static Dictionary<string, string> BuildSignedParams(string keyId, string key)
    {
        string ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        string sign = Md5Hex($"client={ClientId}&mysticTime={ts}&product={ProductId}&key={key}");
        return new Dictionary<string, string>
        {
            ["client"] = ClientId,
            ["product"] = ProductId,
            ["appVersion"] = "1.0.0",
            ["vendor"] = "web",
            ["pointParam"] = "client,mysticTime,product",
            ["keyfrom"] = "fanyi.web",
            ["keyid"] = keyId,
            ["mysticTime"] = ts,
            ["sign"] = sign,
        };
    }

    private static string Md5Hex(string input)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    private static string ReverseAscii(string s)
    {
        var chars = s.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    private static string MapLang(string code) => code switch
    {
        "auto" => "auto",
        "zh-HANS" => "zh-CHS",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "fr" => "fr",
        "de" => "de",
        "es" => "es",
        "ru" => "ru",
        "pt" => "pt",
        "it" => "it",
        _ => "auto",
    };

    private static string? MapDetected(string code) => code.ToLowerInvariant() switch
    {
        "zh-chs" or "zh-cht" or "zh" => "zh-HANS",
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
