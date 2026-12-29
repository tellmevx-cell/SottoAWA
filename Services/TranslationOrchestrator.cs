using System;
using System.Collections.Generic;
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

    public TranslationOrchestrator(SettingsStore store)
    {
        _store = store;
        _openAi = new OpenAiProvider(() => (_store.Settings, _store.OpenAiApiKey));
    }

    public IReadOnlyList<ITranslationProvider> GetEnabledProviders()
    {
        var s = _store.Settings;
        var list = new List<ITranslationProvider>(5);
        if (s.EnableMicrosoft) list.Add(_microsoft);
        if (s.EnableYoudao) list.Add(_youdao);
        if (s.EnableGoogle) list.Add(_google);
        if (s.EnableBilibili) list.Add(_bilibili);
        if (s.EnableOpenAi) list.Add(_openAi);
        if (list.Count == 0) list.Add(_microsoft);
        return list;
    }

    public ITranslationProvider? FindProvider(string id) => id switch
    {
        "microsoft" => _microsoft,
        "youdao" => _youdao,
        "google" => _google,
        "bilibili" => _bilibili,
        "openai" => _openAi,
        _ => null,
    };

    public async Task<string> TestOpenAiAsync(AppSettings draftSettings, string draftKey, CancellationToken ct)
    {
        var temp = new OpenAiProvider(() => (draftSettings, draftKey));
        var res = await temp.TranslateAsync(
            new TranslationRequest("Hello world", "en", "zh-HANS", AllowDictionary: false),
            null,
            ct);
        return res.Text;
    }
}
