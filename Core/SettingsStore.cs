using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using AwAUI.Platform;

namespace SottoAwA.Core;

public sealed class SettingsStore
{
    private const string OpenAiKeyName = "sottoawa.openai.apikey";
    private const string VisionKeyName = "sottoawa.vision.apikey";
    private const int MaxHistory = 50;

    private readonly string _configDir;
    private readonly string _settingsPath;
    private readonly string _historyPath;
    private readonly PlatformServices _platform;

    public AppSettings Settings { get; private set; } = new();
    public string OpenAiApiKey { get; private set; } = string.Empty;
    public string VisionApiKey { get; private set; } = string.Empty;
    public List<HistoryItem> History { get; private set; } = [];

    public SettingsStore(PlatformServices platform)
    {
        _platform = platform;
        var baseDir = platform.Paths.Config;
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SottoAwA");
        else
            baseDir = Path.Combine(baseDir, "SottoAwA");

        _configDir = baseDir;
        _settingsPath = Path.Combine(_configDir, "settings.json");
        _historyPath = Path.Combine(_configDir, "history.json");
    }

    public void LoadSync()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings);
                if (loaded is not null) Settings = loaded;
            }
        }
        catch
        {
            Settings = new AppSettings();
        }

        try
        {
            if (File.Exists(_historyPath))
            {
                var json = File.ReadAllText(_historyPath);
                var loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.ListHistoryItem);
                if (loaded is not null) History = loaded;
            }
        }
        catch
        {
            History = [];
        }

        OpenAiApiKey = Settings.OpenAiApiKeyFallback;
        VisionApiKey = Settings.VisionApiKeyFallback;
    }

    public async Task LoadSecretsAsync()
    {
        if (!_platform.SecureStorage.IsSupported) return;
        try
        {
            var key = await _platform.SecureStorage.GetAsync(OpenAiKeyName);
            if (!string.IsNullOrEmpty(key))
                OpenAiApiKey = key;
        }
        catch { }

        try
        {
            var vKey = await _platform.SecureStorage.GetAsync(VisionKeyName);
            if (!string.IsNullOrEmpty(vKey))
                VisionApiKey = vKey;
        }
        catch { }
    }

    public async Task SaveSettingsAsync(AppSettings updated, string? newApiKey = null, string? newVisionApiKey = null)
    {
        Settings = updated;
        if (newApiKey is not null)
        {
            OpenAiApiKey = newApiKey.Trim();
            Settings.OpenAiApiKeyFallback = await SaveSecretOrFallbackAsync(OpenAiKeyName, OpenAiApiKey);
        }
        if (newVisionApiKey is not null)
        {
            VisionApiKey = newVisionApiKey.Trim();
            Settings.VisionApiKeyFallback = await SaveSecretOrFallbackAsync(VisionKeyName, VisionApiKey);
        }

        try
        {
            Directory.CreateDirectory(_configDir);
            var json = JsonSerializer.Serialize(Settings, AppJsonContext.Default.AppSettings);
            await File.WriteAllTextAsync(_settingsPath, json);
        }
        catch
        {
            // Ignore IO failure
        }
    }

    private async Task<string> SaveSecretOrFallbackAsync(string name, string secret)
    {
        if (!_platform.SecureStorage.IsSupported)
            return secret;
        try
        {
            if (secret.Length == 0)
                await _platform.SecureStorage.RemoveAsync(name);
            else
                await _platform.SecureStorage.SetAsync(name, secret);
            return string.Empty;
        }
        catch
        {
            return secret;
        }
    }

    public void AddHistory(string sourceText, string translatedText, string sourceLang, string targetLang, string providerName)
    {
        var src = sourceText.Trim();
        var dst = translatedText.Trim();
        if (src.Length == 0 || dst.Length == 0) return;

        // Deduplicate top identical source
        History.RemoveAll(h => string.Equals(h.SourceText, src, StringComparison.Ordinal) && h.TargetLang == targetLang);
        History.Insert(0, new HistoryItem
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            SourceText = src.Length > 500 ? src[..500] : src,
            TranslatedText = dst.Length > 1000 ? dst[..1000] : dst,
            SourceLang = sourceLang,
            TargetLang = targetLang,
            ProviderName = providerName,
            TimestampUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });

        if (History.Count > MaxHistory)
            History.RemoveRange(MaxHistory, History.Count - MaxHistory);

        PersistHistoryAsync();
    }

    public void ClearHistory()
    {
        History.Clear();
        PersistHistoryAsync();
    }

    private void PersistHistoryAsync()
    {
        var snapshot = new List<HistoryItem>(History);
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(_configDir);
                var json = JsonSerializer.Serialize(snapshot, AppJsonContext.Default.ListHistoryItem);
                File.WriteAllText(_historyPath, json);
            }
            catch
            {
                // Ignore
            }
        });
    }
}
