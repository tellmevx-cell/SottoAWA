using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SottoAwA.Core;

namespace SottoAwA.Services;

public sealed class TranslationOrchestrator
{
    private readonly MicrosoftEdgeProvider _microsoft = new();
    private readonly YoudaoWebProvider _youdao = new();
    private readonly GoogleTranslateProvider _google = new();
    private readonly BilibiliTranslateProvider _bilibili = new();
    private readonly OpenAiProvider _openAi;
    private readonly SettingsStore _store;
    private readonly record struct Key(string Engine, TranslationRequest Request);
    private readonly Dictionary<Key, TranslationResult> _cache = new();
    private readonly Queue<Key> _order = new();
    private int _generation;
    private Glossary _glossary;
    public int CachedCount { get { lock (_cache) return _cache.Count; } }
    public string DisabledReason => _store.Settings.OfflineOnly
        ? "已禁止联网。可提取本地文字，或使用术语与翻译记忆。"
        : "未启用翻译引擎，请在设置中选择服务。";

    public TranslationOrchestrator(SettingsStore store)
    {
        _store = store;
        _openAi = new OpenAiProvider(_store.OpenAiConfig);
        try { _glossary = new Glossary(store.Settings.Glossary, store.Settings.DefaultTargetLang); }
        catch (FormatException ex)
        {
            Diagnostics.Log("glossary.read", ex);
            _glossary = new Glossary("", "zh-HANS");
        }
    }

    public void ClearCache()
    {
        lock (_cache)
        {
            _generation++;
            _cache.Clear();
            _order.Clear();
        }
    }

    public void Reload()
    {
        _glossary = new Glossary(_store.Settings.Glossary, _store.Settings.DefaultTargetLang);
        ClearCache();
    }

    public IReadOnlyList<ITranslationProvider> GetEnabledProviders(string action = "default")
    {
        var s = _store.Settings;
        if (s.OfflineOnly || NetworkGate.Offline) return [];
        if (action is not ("default" or "translate")) return s.EnableOpenAi ? [_openAi] : [];
        var list = new List<ITranslationProvider>(5);
        if (s.EnableMicrosoft) list.Add(_microsoft);
        if (s.EnableYoudao) list.Add(_youdao);
        if (s.EnableGoogle) list.Add(_google);
        if (s.EnableBilibili) list.Add(_bilibili);
        if (s.EnableOpenAi) list.Add(_openAi);
        return list;
    }

    public TranslationResult? Lookup(TranslationRequest request)
    {
        if (request.Action is not ("default" or "translate") || request.Refresh) return null;
        string? term = _glossary.Lookup(request.Text, request.TargetLang);
        if (term is not null) return new TranslationResult("local", term, Origin: "个人术语");
        if (!_store.Settings.UseTranslationMemory) return null;
        var source = request.SourceLang == "auto" ? LangDetector.DetectDominant(request.Text) : request.SourceLang;
        var match = _store.Memory.FirstOrDefault(item => item.SourceLang == source && item.TargetLang == request.TargetLang
            && item.SourceText == request.Text);
        return match is null ? null : new TranslationResult("local", match.TranslatedText, source, Origin: "翻译记忆");
    }

    private void Cache(Key key, TranslationResult result, int generation)
    {
        if (key.Request.Text.Length > 4000 || result.Text.Length > 8000 || result.Dictionary is not null) return;
        lock (_cache)
        {
            if (generation != _generation) return;
            if (!_cache.ContainsKey(key)) _order.Enqueue(key);
            _cache[key] = result;
            while (_cache.Count > 128) _cache.Remove(_order.Dequeue());
        }
    }

    public bool IsTranslation(string providerId, string action) => action == "translate" ||
        (action == "default" && (providerId != _openAi.Id || _store.Settings.OpenAiMode == "translate"));

    public async Task<TranslationResult> TranslateAsync(ITranslationProvider provider, TranslationRequest request,
        Action<string>? partial, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = new Key(provider.Id, request with { Refresh = false });
        int generation;
        lock (_cache)
        {
            generation = _generation;
            if (!request.Refresh && _cache.TryGetValue(key, out var cached)) return cached with { Origin = "缓存" };
        }
        if (!GetEnabledProviders(request.Action).Contains(provider)) throw new InvalidOperationException(DisabledReason);
        var sw = Stopwatch.StartNew();
        try
        {
            if (provider == _openAi) await _store.LoadSecretsAsync();
            using var timeout = NetworkGate.Begin(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(provider.SupportsStreaming ? 150 : 45));
            bool translate = IsTranslation(provider.Id, request.Action);
            var mapped = translate ? _glossary.Protect(request.Text, request.TargetLang) : new ProtectedText(request.Text, []);
            bool protectedText = mapped.Replacements.Count > 0;
            var payload = protectedText ? request with { Text = mapped.Text, AllowDictionary = false,
                CustomInstruction = "Keep every __ST...__ marker exactly as written. " + request.CustomInstruction } : request;
            var result = await provider.TranslateAsync(payload, protectedText ? null : partial, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            result = result with { Text = mapped.Restore(result.Text) };
            if (string.IsNullOrWhiteSpace(result.Text)) throw new InvalidOperationException("引擎返回空译文");
            Cache(key, result, generation);
            Diagnostics.Log(provider.Id, elapsedMs: sw.ElapsedMilliseconds);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            Diagnostics.Log(provider.Id, ex);
            throw new TimeoutException(NetworkGate.Offline ? DisabledReason : "请求超时，请重试", ex);
        }
        catch (Exception ex) { Diagnostics.Log(provider.Id, ex); throw; }
    }

    public async Task<(IReadOnlyList<OcrRegion> Regions, string DetectedLang, string TargetLang)> TranslateRegionsAsync(
        IReadOnlyList<OcrRegion> regions, string source, string target,
        Action<IReadOnlyList<OcrRegion>, string, string>? progress, CancellationToken ct, bool refresh = false)
    {
        ct.ThrowIfCancellationRequested();
        var s = _store.Settings;
        string all = string.Join("\n", regions.Select(r => r.SourceText));
        string detected = LangDetector.DetectDominant(all);
        string to = LangDetector.ResolveTargetLanguage(all, target, s.DefaultTargetLang);
        var resolved = regions.ToArray();
        var pending = new List<OcrRegion>();
        var indices = new Dictionary<int, int>();
        var protectedText = new Dictionary<int, ProtectedText>();
        int generation = Volatile.Read(ref _generation);
        Key ImageKey(string text) => new("image", new TranslationRequest(text, source, to, AllowDictionary: false, Action: "translate"));
        for (int i = 0; i < resolved.Length; i++)
        {
            var region = resolved[i];
            var key = ImageKey(region.SourceText);
            var match = Lookup(key.Request);
            if (!refresh && match is null) lock (_cache) _cache.TryGetValue(key, out match);
            if (match is not null) resolved[i] = region with { TranslatedText = match.Text };
            else
            {
                indices.Add(region.Id, i);
                var mapped = _glossary.Protect(region.SourceText, to);
                protectedText.Add(region.Id, mapped);
                pending.Add(region with { SourceText = mapped.Text, TranslatedText = "" });
            }
        }
        if (pending.Count == 0) return (resolved, detected, to);
        var providers = GetEnabledProviders("translate");
        if (providers.Count == 0) throw new InvalidOperationException(DisabledReason);
        if (providers.Contains(_openAi)) await _store.LoadSecretsAsync();
        void Merge(IReadOnlyList<OcrRegion> items, string det, string lang)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.TranslatedText)) continue;
                int i = indices[item.Id];
                resolved[i] = resolved[i] with { TranslatedText = protectedText[item.Id].Restore(item.TranslatedText) };
            }
            progress?.Invoke(resolved.ToArray(), det, lang);
        }
        using var timeout = NetworkGate.Begin(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var result = await ImageTranslateEngine.TranslateRegionsAsync(pending, source, to, s.DefaultTargetLang, providers, Merge, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            Merge(result.Regions, result.DetectedLang, to);
            foreach (int index in indices.Values)
            {
                var region = resolved[index];
                Cache(ImageKey(region.SourceText), new TranslationResult("image", region.TranslatedText), generation);
            }
            return (resolved, result.DetectedLang, to);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(NetworkGate.Offline ? DisabledReason : "图片翻译超时，请重试", ex);
        }
    }

    public async Task<string> TestOpenAiAsync(AppSettings draftSettings, string draftKey, CancellationToken ct)
    {
        if (draftSettings.OfflineOnly || _store.Settings.OfflineOnly) throw new InvalidOperationException("离线模式已禁止测试连接");
        var temp = new OpenAiProvider(() => (draftSettings, draftKey));
        var res = await temp.TranslateAsync(new TranslationRequest("Hello world", "en", "zh-HANS", AllowDictionary: false, Action: "translate"), null, ct);
        return res.Text;
    }
}
