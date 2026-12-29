using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SottoAwA.Core;

namespace SottoAwA.Services;

public interface ITranslationProvider
{
    string Id { get; }
    string DisplayName { get; }
    bool SupportsStreaming { get; }
    bool SupportsIndexedBatch { get; }

    Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStreamPartial,
        CancellationToken ct);
}

public interface IBatchTranslationProvider
{
    Task<(IReadOnlyList<string> Translations, string? DetectedLang)> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLang,
        string targetLang,
        CancellationToken ct);
}

public static class SharedHttp
{
    public static readonly HttpClient Client = new(new NetworkGate(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(3),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    }))
    {
        Timeout = TimeSpan.FromSeconds(25),
    };
}
