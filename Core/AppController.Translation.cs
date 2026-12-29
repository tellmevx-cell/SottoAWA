using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.UI;
using SottoAwA.Services;

namespace SottoAwA.Core;

public sealed partial class AppController
{
    public State<string> TextAction { get; } = new("default");
    public State<string> NetworkLabel { get; } = new("");
    public State<bool> Offline { get; } = new(false);
    public State<bool> LocalOcrText { get; } = new(false);
    public State<string> UpdateNotice { get; } = new("");
    private TranslationRequest? _request;
    private bool _firstSaved;

    public void RefreshPolicy()
    {
        var enabled = Orchestrator.GetEnabledProviders(TextAction.Peek());
        Offline.Value = Store.Settings.OfflineOnly;
        NetworkLabel.Value = Offline.Peek() ? "离线模式" : enabled.Count == 0 ? "未启用引擎" :
            string.Join(" · ", enabled.Select(p => p.Id switch
            {
                "microsoft" => "微软", "youdao" => "有道", "bilibili" => "B 站", "openai" => "自定义 AI", _ => p.DisplayName,
            }));
    }

    public void SetAction(string value)
    {
        if (TextAction.Peek() == value) return;
        CancelText();
        TextAction.Value = value;
        RefreshPolicy();
        Cards.Value = [];
        StatusBanner.Value = "";
    }

    private void CancelText(bool keepRequest = false)
    {
        Interlocked.Increment(ref _translateSeq);
        _translateCts?.Cancel();
        _translateCts?.Dispose();
        _translateCts = null;
        if (!keepRequest) _request = null;
    }

    public void StopTranslation()
    {
        CancelText(keepRequest: true);
        Cards.Value = Cards.Peek().Where(c => c.Status == CardStatus.Done).ToArray();
        StatusBanner.Value = "已停止翻译";
    }

    public void ClearSource()
    {
        CloseBatch();
        CancelText();
        Reactive.Batch(() =>
        {
            SourceText.Value = "";
            Cards.Value = [];
            DetectedLang.Value = "";
            StatusBanner.Value = "";
            LocalOcrText.Value = false;
            ShowHistory.Value = false;
        });
    }

    public void ShowHistoryEntry(HistoryItem item)
    {
        if (HasBatchResults() || Watching.Peek()) return;
        ClearSource();
        SetAction("default");
        SourceText.Value = item.SourceText;
        SourceLang.Value = item.SourceLang;
        TargetLang.Value = item.TargetLang;
        ResolvedTargetLang.Value = item.TargetLang;
        LocalOcrText.Value = true;
        StatusBanner.Value = item.Truncated ? "历史记录仅保存了较长文本的前半部分" : "已从本地历史打开";
        Cards.Value = [new ProviderCardState("local", item.ProviderName, CardStatus.Done, item.TranslatedText, null, false)];
    }

    public void Remember(string id)
    {
        var card = Cards.Peek().FirstOrDefault(c => c.ProviderId == id);
        if (_request is not { } request || card is not { Status: CardStatus.Done, CanRemember: true }) return;
        if (SourceText.Peek().Trim() != request.Text)
        {
            StatusBanner.Value = "原文已修改，请重新翻译后再保存";
            return;
        }
        try
        {
            string source = request.SourceLang == "auto" ? LangDetector.DetectDominant(request.Text) : request.SourceLang;
            Store.Remember(request.Text, card.Text, source, request.TargetLang);
            StatusBanner.Value = Store.Settings.UseTranslationMemory ? "已保存到翻译记忆" : "已保存，开启翻译记忆后可自动匹配";
        }
        catch (Exception ex) { StatusBanner.Value = "保存失败 · " + ex.Message; }
    }

    public void SubmitTranslation(string? overrideText = null, bool fromWatch = false)
    {
        if (!fromWatch && (HasBatchResults() || Watching.Peek())) return;
        CancelText();
        if (overrideText is not null && !fromWatch) SetAction("default");
        string text = (overrideText ?? SourceText.Peek()).Trim();
        if (overrideText is not null) SourceText.Value = text;
        if (text.Length == 0) { ClearSource(); return; }
        string action = TextAction.Peek();
        string dominant = LangDetector.DetectDominant(text);
        string target = action is "name" or "commit" ? "en" :
            LangDetector.ResolveTargetLanguage(text, TargetLang.Peek(), Store.Settings.DefaultTargetLang);
        var request = new TranslationRequest(text, SourceLang.Peek(), target, Action: action);
        _request = request;
        _firstSaved = false;
        ShowHistory.Value = false;
        LocalOcrText.Value = false;
        StatusBanner.Value = "";
        ResolvedTargetLang.Value = target;
        DetectedLang.Value = request.SourceLang == "auto" ? dominant : "";
        if (Orchestrator.Lookup(request) is { } local)
        {
            Cards.Value = [new ProviderCardState("local", local.Origin!, CardStatus.Done, local.Text, null, false)];
            SaveFirst(request, local, local.Origin!);
            return;
        }
        var providers = Orchestrator.GetEnabledProviders(action);
        Cards.Value = providers.Select(p => new ProviderCardState(p.Id, p.DisplayName, CardStatus.Loading, "", null, false,
            CanRemember: Orchestrator.IsTranslation(p.Id, action))).ToArray();
        if (providers.Count == 0)
        {
            StatusBanner.Value = action != "default" && !Offline.Peek() ? "请在设置中启用 OpenAI 兼容接口" : Orchestrator.DisabledReason;
            return;
        }
        _translateCts = new CancellationTokenSource();
        foreach (var provider in providers) RunProvider(provider, request, _translateSeq, _translateCts.Token);
    }

    private void SaveFirst(TranslationRequest request, TranslationResult result, string provider)
    {
        if (_firstSaved || SourceText.Peek().Trim() != request.Text) return;
        _firstSaved = true;
        string source = request.SourceLang == "auto" ? result.DetectedLang ?? LangDetector.DetectDominant(request.Text) : request.SourceLang;
        if (!Watching.Peek())
        {
            Store.AddHistory(request.Text, result.Text, source, request.TargetLang, provider);
            HistoryItems.Value = Store.History;
            if (Store.Settings.AutoCopyFirstResult && _mainWindow is not null)
                _ = _mainWindow.Platform.Clipboard.SetTextAsync(result.Text);
        }
    }

    private void RunProvider(ITranslationProvider provider, TranslationRequest request, long seq, CancellationToken ct)
    {
        void Apply(Action action) => PostToUi(() =>
        {
            if (!ct.IsCancellationRequested && seq == Volatile.Read(ref _translateSeq)) action();
        });
        _ = Task.Run(async () =>
        {
            try
            {
                long tick = 0;
                void Partial(string text)
                {
                    long now = Environment.TickCount64;
                    if (now - tick < 45) return;
                    tick = now;
                    Apply(() => UpdateCard(provider.Id, c => c with { Status = CardStatus.Streaming, Text = text }));
                }
                var result = await Orchestrator.TranslateAsync(provider, request, provider.SupportsStreaming ? Partial : null, ct);
                Apply(() =>
                {
                    if (request.SourceLang == "auto" && !string.IsNullOrEmpty(result.DetectedLang)) DetectedLang.Value = result.DetectedLang;
                    UpdateCard(provider.Id, c => c with
                    {
                        Status = CardStatus.Done, Text = result.Text, ErrorMessage = null,
                        Dictionary = result.Dictionary, DetectedLang = result.DetectedLang, Origin = result.Origin,
                    });
                    SaveFirst(request, result, provider.DisplayName);
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Apply(() => UpdateCard(provider.Id, c => c with { Status = CardStatus.Error, ErrorMessage = ex.Message }));
            }
        }, ct);
    }

    public void RetryProvider(string id)
    {
        if (_request is not { } request || SourceText.Peek().Trim() != request.Text)
        {
            StatusBanner.Value = "请重新提交当前原文";
            return;
        }
        var provider = Orchestrator.GetEnabledProviders(request.Action).FirstOrDefault(p => p.Id == id);
        if (provider is null) { StatusBanner.Value = Orchestrator.DisabledReason; return; }
        if (Cards.Peek().Any(c => c.ProviderId == id && c.Status is CardStatus.Loading or CardStatus.Streaming)) return;
        _translateCts ??= new CancellationTokenSource();
        StatusBanner.Value = "";
        UpdateCard(id, c => c with
        {
            Status = CardStatus.Loading, ErrorMessage = null, Text = "", Origin = null, Dictionary = null,
            CanRemember = Orchestrator.IsTranslation(provider.Id, request.Action),
        });
        RunProvider(provider, request with { Refresh = true }, _translateSeq, _translateCts.Token);
    }
}
