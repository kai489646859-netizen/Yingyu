using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Yingyu.Update;

// Retain the original opener's redirects, authentication, exact Range and
// length validation. Serialize its mutable address refresh before overlapping
// bodies. Missing optional identity disables the optimization, not playback.
internal sealed class BlurayRangeIdentity(Uri original, long length, string? initialTag,
    Func<long, long, CancellationToken, Task<HttpResponseMessage>> open,
    Action<string> report) : IDisposable
{
    readonly SemaphoreSlim _headers = new(1, 1);
    readonly string? _tag = StrongTag(initialTag);
    string? _modified;
    int _qualified, _disabled, _samples;
    internal bool CanParallel => Volatile.Read(ref _qualified) != 0 && Volatile.Read(ref _disabled) == 0;

    internal async Task<HttpResponseMessage> Open(long start, long end, CancellationToken token)
    {
        await _headers.WaitAsync(token).ConfigureAwait(false);
        HttpResponseMessage? response = null;
        try
        {
            token.ThrowIfCancellationRequested();
            try { response = await open(start, end, token).ConfigureAwait(false); }
            catch (HttpRequestException httpError) when (CanParallel
                && httpError.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                throw new BlurayParallelRateLimitException((int)httpError.StatusCode.Value, httpError);
            }
            catch (Exception error) when (CanParallel && end - start + 1 <= BlurayReadAhead.HighRateRangeBytes
                && error.GetType().Name == "EmbyApiException")
            {
                if (error.Message.Contains("403", StringComparison.Ordinal)
                    || error.Message.Contains("429", StringComparison.Ordinal)
                    || error.Message.Contains("503", StringComparison.Ordinal))
                    throw new BlurayParallelRateLimitException(403, error);
                if (error.Message.StartsWith("原盘来源未正确支持分段读取，或文件已变化。", StringComparison.Ordinal))
                    throw new IsoSourceChangedException("原盘分段或来源身份校验失败，请刷新片源后重试。", error);
                throw;
            }
            token.ThrowIfCancellationRequested();
            if (CanParallel && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                throw new BlurayParallelRateLimitException((int)response.StatusCode);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range == null
                || range.From != start || range.To != end || range.Length != length)
                throw new IsoSourceChangedException("原盘分段或长度已变化，请刷新片源后重试。");
            string? tag = response.Headers.ETag is { IsWeak: false } value ? StrongTag(value.Tag) : null;
            if (_tag != null && tag != null && tag != _tag)
                throw new IsoSourceChangedException("原盘ETag已变化，请刷新片源后重试。");
            string? modified = response.Content.Headers.LastModified is { } lm ? lm.UtcDateTime.ToString("O") : null;
            if (_modified != null && modified != null && modified != _modified)
                throw new IsoSourceChangedException("原盘修改时间已变化，请刷新片源后重试。");
            if (_modified == null && modified != null) _modified = modified;
            Uri? target = response.RequestMessage?.RequestUri ?? original;
            bool httpTarget = target is { IsAbsoluteUri: true } && target.Scheme is "http" or "https"
                && string.IsNullOrEmpty(target.UserInfo);
            bool strongIdentity = (_tag != null && tag == _tag) || (_modified != null && modified == _modified);
            bool qualified = httpTarget && (strongIdentity || length > 0);
            if (!qualified) Volatile.Write(ref _disabled, 1);
            Volatile.Write(ref _qualified, qualified ? 1 : 0);
            if (Interlocked.Increment(ref _samples) <= 12)
                Report($"event=validated-range; http={httpTarget}; strongIdentity={strongIdentity}; parallelEligible={CanParallel}");
            var result = response; response = null; return result;
        }
        finally { response?.Dispose(); _headers.Release(); }
    }
    static string? StrongTag(string? text) => EntityTagHeaderValue.TryParse(text, out var tag)
        && !tag.IsWeak && tag.Tag != "*" ? tag.Tag : null;
    void Report(string text) { try { report(text); } catch { } }
    public void Dispose() => _headers.Dispose();
}

internal sealed class IsoSourceChangedException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class BlurayParallelRateLimitException(int statusCode, Exception? inner = null)
    : IOException($"原盘并行预读触发限流（HTTP {statusCode}）", inner)
{
    internal int StatusCode { get; } = statusCode;
}
