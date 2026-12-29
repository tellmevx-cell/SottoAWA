using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using SottoAwA.Services;

namespace SottoAwA.Core;

public sealed class SettingsStore
{
    private const string OpenAiKeyName = "sottoawa.openai.apikey";
    private const string VisionKeyName = "sottoawa.vision.apikey";
    private readonly string _settingsPath;
    private readonly string _historyPath;
    private readonly string _memoryPath;
    private readonly SecureStorage _storage;
    private readonly object _records = new();
    private readonly List<HistoryItem> _history = [];
    private readonly List<HistoryItem> _memory = [];
    private readonly object _loadGate = new();
    private Task? _loading;
    private int _saving;
    private bool _migrate;
    private volatile AppSettings _settings = new();
    public AppSettings Settings => _settings;
    public string OpenAiApiKey { get; private set; } = string.Empty;
    public string VisionApiKey { get; private set; } = string.Empty;
    public string Warning { get; private set; } = string.Empty;
    public IReadOnlyList<HistoryItem> History { get { lock (_records) return _history.ToArray(); } }
    public IReadOnlyList<HistoryItem> Memory { get { lock (_records) return _memory.ToArray(); } }

    public SettingsStore(PlatformServices platform, string? directory = null)
    {
        _storage = platform.SecureStorage;
        string root = platform.Paths.Config;
        if (string.IsNullOrWhiteSpace(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        directory ??= Path.Combine(root, "SottoAwA");
        _settingsPath = Path.Combine(directory, "settings.json");
        _historyPath = Path.Combine(directory, "history.json");
        _memoryPath = Path.Combine(directory, "memory.json");
        Diagnostics.SetDirectory(directory);
    }

    public void LoadSync()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                _settings = JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings) ?? throw new JsonException();
                using var doc = JsonDocument.Parse(json);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) continue;
                    if (prop.Name.Equals("OpenAiApiKeyFallback", StringComparison.OrdinalIgnoreCase))
                        OpenAiApiKey = prop.Value.GetString() ?? "";
                    if (prop.Name.Equals("VisionApiKeyFallback", StringComparison.OrdinalIgnoreCase))
                        VisionApiKey = prop.Value.GetString() ?? "";
                }
                _migrate = OpenAiApiKey.Length > 0 || VisionApiKey.Length > 0;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _settings = new AppSettings { OfflineOnly = true, SaveHistory = false };
            Warning = "配置读取失败，已暂停联网与历史记录。请检查设置。";
            Diagnostics.Log("settings.read", ex);
        }
        NetworkGate.SetOffline(Settings.OfflineOnly);
        LoadRecords(_historyPath, _history, 50);
        LoadRecords(_memoryPath, _memory, 500);
    }

    private static void LoadRecords(string path, List<HistoryItem> target, int limit)
    {
        try
        {
            if (!File.Exists(path)) return;
            var rows = JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.ListHistoryItem);
            if (rows is null) return;
            target.AddRange(rows.Where(r => r is not null && !string.IsNullOrWhiteSpace(r.SourceText)
                && !string.IsNullOrWhiteSpace(r.TranslatedText)).Take(limit));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log("records.read", ex);
        }
    }

    public (AppSettings Settings, string ApiKey) OpenAiConfig()
    {
        lock (_loadGate) return (Settings, OpenAiApiKey);
    }

    public (AppSettings Settings, string ApiKey) VisionConfig()
    {
        lock (_loadGate) return (Settings, VisionApiKey);
    }

    public Task LoadSecretsAsync()
    {
        lock (_loadGate) return _loading ??= LoadCredentialsAsync();
    }

    private async Task LoadCredentialsAsync()
    {
        var settings = Settings;
        OpenAiApiKey = await ReadCredentialAsync(OpenAiKeyName, settings.OpenAiCredentialId, OpenAiApiKey);
        VisionApiKey = await ReadCredentialAsync(VisionKeyName, settings.VisionCredentialId, VisionApiKey);
        if (!_migrate) return;
        try
        {
            await PersistSettingsAsync(settings with { }, OpenAiApiKey, VisionApiKey, migrate: true);
        }
        catch (Exception ex)
        {
            Warning = "旧配置中的明文密钥未能迁移，请检查配置目录权限后重新保存。";
            Diagnostics.Log("settings.migrate", ex);
        }
    }

    private static string CredentialName(string prefix, string? id) => id is null ? prefix : prefix + "." + id;

    private async Task<string> ReadCredentialAsync(string prefix, string? id, string legacy)
    {
        if (id == "" || !_storage.IsSupported) return legacy;
        try
        {
            string? key = await _storage.GetAsync(CredentialName(prefix, id));
            return string.IsNullOrWhiteSpace(key) ? legacy : key;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("credential.read", ex);
            Warning = "系统凭据读取失败，请检查密钥。";
            return legacy;
        }
    }

    public async Task SaveSettingsAsync(AppSettings updated, string? newApiKey = null, string? newVisionApiKey = null)
    {
        await LoadSecretsAsync();
        if (Interlocked.Exchange(ref _saving, 1) != 0) throw new InvalidOperationException("正在保存设置，请稍后重试");
        try
        {
            await PersistSettingsAsync(updated with { }, newApiKey?.Trim() ?? OpenAiApiKey, newVisionApiKey?.Trim() ?? VisionApiKey, _migrate);
        }
        finally { Volatile.Write(ref _saving, 0); }
    }

    // Stage changed credentials under new names. Publish the pointers and settings in one atomic rename.
    private async Task PersistSettingsAsync(AppSettings draft, string openAi, string vision, bool migrate)
    {
        var old = Settings;
        var staged = new List<string>();
        var retired = new List<string>();
        bool temporary = false;
        async Task<string?> Stage(string name, string? id, string existing, string key)
        {
            if (key == existing && !migrate && (key.Length == 0 || id != "")) return id;
            if (id != "") retired.Add(CredentialName(name, id));
            if (key.Length == 0) return "";
            if (_storage.IsSupported)
            {
                string next = Guid.NewGuid().ToString("N");
                string target = CredentialName(name, next);
                try
                {
                    await _storage.SetAsync(target, key);
                    staged.Add(target);
                    return next;
                }
                catch (Exception ex) { Diagnostics.Log("credential.write", ex); }
            }
            temporary = true;
            return "";
        }

        try
        {
            draft.OpenAiCredentialId = await Stage(OpenAiKeyName, old.OpenAiCredentialId, OpenAiApiKey, openAi);
            draft.VisionCredentialId = await Stage(VisionKeyName, old.VisionCredentialId, VisionApiKey, vision);
            AtomicWrite(_settingsPath, JsonSerializer.Serialize(draft, AppJsonContext.Default.AppSettings));
        }
        catch
        {
            await RemoveCredentialsAsync(staged);
            throw;
        }
        if (draft.OfflineOnly) NetworkGate.SetOffline(true);
        // A reader must never pair a new endpoint with the previous provider's key.
        lock (_loadGate)
        {
            OpenAiApiKey = openAi;
            VisionApiKey = vision;
            _settings = draft;
        }
        _migrate = false;
        if (!draft.OfflineOnly) NetworkGate.SetOffline(false);
        Warning = temporary ? "系统凭据不可用，密钥仅本次运行有效，重启后需重新输入。" : "";
        await RemoveCredentialsAsync(retired);
    }

    private async Task RemoveCredentialsAsync(List<string> names)
    {
        if (!_storage.IsSupported) return;
        foreach (string name in names)
        {
            try { await _storage.RemoveAsync(name); }
            catch (Exception ex) { Diagnostics.Log("credential.remove", ex); }
        }
    }

    public void AddHistory(string sourceText, string translatedText, string sourceLang, string targetLang, string providerName)
    {
        if (!Settings.SaveHistory) return;
        string source = sourceText.Trim();
        string result = translatedText.Trim();
        if (source.Length == 0 || result.Length == 0) return;
        var item = NewRecord(source, result, sourceLang, targetLang, providerName);
        item.Truncated = source.Length > 4000 || result.Length > 8000;
        if (source.Length > 4000) item.SourceText = source[..4000];
        if (result.Length > 8000) item.TranslatedText = result[..8000];
        try { UpdateRecords(_historyPath, _history, item, 50); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.Log("history.write", ex); }
    }

    public void Remember(string source, string result, string from, string to)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(result))
            throw new InvalidOperationException("原文和译文都需要填写");
        if (source.Length > 4000 || result.Length > 8000) throw new InvalidOperationException("文本过长，请分段保存");
        UpdateRecords(_memoryPath, _memory, NewRecord(source.Trim(), result.Trim(), from, to, "翻译记忆"), 500);
    }

    private static HistoryItem NewRecord(string source, string result, string from, string to, string name) => new()
    {
        Id = Guid.NewGuid().ToString("N"), SourceText = source, TranslatedText = result,
        SourceLang = from, TargetLang = to, ProviderName = name,
        TimestampUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    };

    public void ClearHistory() => UpdateRecords(_historyPath, _history, null, 50);
    public void Forget(string? id = null) => UpdateRecords(_memoryPath, _memory, null, 500, id);

    private void UpdateRecords(string path, List<HistoryItem> records, HistoryItem? item, int limit, string? removeId = null)
    {
        // Small bounded snapshots. Keep mutation, write and clear in the same critical section.
        lock (_records)
        {
            List<HistoryItem> next = [.. records];
            if (item is not null)
            {
                next.RemoveAll(x => x.SourceText == item.SourceText && x.SourceLang == item.SourceLang && x.TargetLang == item.TargetLang);
                next.Insert(0, item);
                if (next.Count > limit) next.RemoveRange(limit, next.Count - limit);
            }
            else if (removeId is not null) next.RemoveAll(x => x.Id == removeId);
            else next.Clear();
            if (next.Count == 0) File.Delete(path);
            else AtomicWrite(path, JsonSerializer.Serialize(next, AppJsonContext.Default.ListHistoryItem));
            records.Clear();
            records.AddRange(next);
        }
    }

    private static void AtomicWrite(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
