using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SottoAwA.Services;

/// <summary>One policy for all transports, including model downloads, tests and the cookie client.</summary>
public sealed class NetworkGate(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private static readonly object Gate = new();
    private static CancellationTokenSource _session = new();
    public static bool Offline => Volatile.Read(ref _session).IsCancellationRequested;

    public static void SetOffline(bool offline)
    {
        lock (Gate)
        {
            if (offline == Offline) return;
            if (offline) _session.Cancel();
            else Volatile.Write(ref _session, new CancellationTokenSource());
        }
    }

    public static CancellationTokenSource Begin(CancellationToken cancellation)
    {
        var session = Volatile.Read(ref _session);
        if (session.IsCancellationRequested) throw new InvalidOperationException("离线模式已禁止网络请求");
        return CancellationTokenSource.CreateLinkedTokenSource(cancellation, session.Token);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var linked = Begin(cancellationToken);
        try
        {
            return await base.SendAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
        {
            throw new InvalidOperationException("已切换到离线模式");
        }
    }
}
