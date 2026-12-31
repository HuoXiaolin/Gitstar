namespace Gitstar.Desktop;

// One budget for the application's scan client, public fallback pages and uncached avatars.
// Hold a slot through body consumption. Pace starts independently, even for tiny 304 responses.
internal sealed class ScanTraffic
{
    private readonly SemaphoreSlim slots;
    private readonly SemaphoreSlim starts = new(1,1);
    private readonly object sync = new();
    private readonly TimeProvider clock;
    private readonly int spacing;
    private long? lastStart, pausedAt;
    private int failures;
    internal int Limit { get; }
    internal int Active => Limit - slots.CurrentCount;

    internal ScanTraffic(bool lowImpact, TimeProvider? clock = null, int? spacingMilliseconds = null)
    {
        this.clock = clock ?? TimeProvider.System;
        Limit = lowImpact ? 2 : 4;
        spacing = spacingMilliseconds ?? (lowImpact ? 500 : 125);
        slots = new(Limit, Limit);
    }

    internal void CheckAvailable()
    {
        lock (sync)
        {
            if (pausedAt is not long since) return;
            if (clock.GetElapsedTime(since) < TimeSpan.FromSeconds(30))
                throw new IOException("连续连接失败，已暂停联网检查并保留上次结果。请在网络恢复后重试，可在「设置 → 检查与消息」开启低占用扫描。");
            pausedAt = null;
            failures = 0;
        }
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    internal async Task<IDisposable> Enter(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckAvailable();
        await slots.WaitAsync(ct);
        return new Lease(slots);
    }

    internal async Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request, CancellationToken ct,
        CancellationToken caller, bool auxiliary = false)
    {
        await starts.WaitAsync(ct);
        Task<HttpResponseMessage> pending;
        try
        {
            while (true)
            {
                CheckAvailable();
                int delay;
                lock (sync)
                {
                    int gap = failures == 0 ? spacing : Math.Max(spacing, 500 * failures);
                    delay = lastStart is long last ? gap - (int)Math.Min(int.MaxValue, clock.GetElapsedTime(last).TotalMilliseconds) : 0;
                }
                if (delay <= 0) break;
                await Task.Delay(TimeSpan.FromMilliseconds(delay), clock, ct);
            }
            ct.ThrowIfCancellationRequested();
            lastStart = clock.GetTimestamp();
            pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        finally { starts.Release(); }
        try
        {
            var response = await pending;
            if (!auxiliary) lock (sync) failures = 0;
            return response;
        }
        catch (Exception error) when (!auxiliary && !caller.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException)
        {
            lock (sync)
            {
                if (++failures >= 3) pausedAt ??= clock.GetTimestamp();
            }
            throw;
        }
    }
}
