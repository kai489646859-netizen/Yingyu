using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Yingyu.Update;

internal static class WindowsUpdateDownload
{
    const long ParallelThreshold = 4L * 1024 * 1024;
    const int ParallelChunkSize = 4 * 1024 * 1024;
    const int ParallelStreams = 4;
    const int ParallelWindowChunks = 6;

    internal sealed record ProgressSnapshot(long Bytes, long Total, double BytesPerSecond, string SourceLabel, string? Notice = null);

    static readonly SemaphoreSlim Gate = new(1, 1);
    static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(12),
        MaxConnectionsPerServer = 8
    }) { Timeout = Timeout.InfiniteTimeSpan };

    static string DirectoryPath => Path.Combine(CachePaths.Temporary, "WindowsUpdate");

    static string InstallerPath(string root, WindowsReleaseCheck.Asset asset)
    {
        string path = Path.Combine(root, asset.Sha256, asset.Name);
        if (!CacheLayout.IsWithin(root, path)) throw new IOException("更新缓存路径无效。");
        CacheLayout.RejectLinks(path);
        return path;
    }

    internal static Task PruneInstalledAsync() => Task.Run(async () =>
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (WindowsUpdatePublication.BetaFloor(WindowsReleaseCheck.InstalledVersion) is not { } installed)
                return;

            string root = DirectoryPath;
            CacheLayout.RejectLinks(root);
            if (!Directory.Exists(root)) return;
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                string digest = Path.GetFileName(directory);
                if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) continue;
                try
                {
                    CacheLayout.RejectLinks(directory);
                    foreach (string path in Directory.EnumerateFiles(directory))
                    {
                        if (!InstalledOrOlder(Path.GetFileName(path), installed.Base, installed.Iteration))
                            continue;

                        CacheLayout.RejectLinks(path);
                        File.Delete(path);
                    }
                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory, recursive: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    LogCleanupFailure(error);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LogCleanupFailure(error);
        }
        finally { Gate.Release(); }
    });

    static bool InstalledOrOlder(string file, Version installed, string? iteration)
    {
        if (file.EndsWith(".part", StringComparison.Ordinal) || file.EndsWith(".etag", StringComparison.Ordinal))
            file = file[..^5];

        const string prefix = WindowsReleaseCheck.InstallerPrefix;
        const string suffix = WindowsReleaseCheck.InstallerSuffix;
        if (!file.StartsWith(prefix, StringComparison.Ordinal) || !file.EndsWith(suffix, StringComparison.Ordinal))
            return false;

        string label = file[prefix.Length..^suffix.Length];
        if (label.StartsWith("beta.", StringComparison.Ordinal) &&
            WindowsUpdatePublication.TryParseBetaTag(label, out _, out var core, out var sequence))
            return !WindowsUpdatePublication.IsNewerBeta(core, sequence, installed, iteration);

        return WindowsReleaseCheck.ReleaseVersion(label) is { } version && version <= installed;
    }

    static void LogCleanupFailure(Exception error) =>
        PlaybackTransport.Write("Warning", "Windows.Update",
            $"stage=cache-cleanup; reason={WindowsReleaseCheck.FailureCode(error)}");

    static string SourceLabel(Uri address) => YingyuServices.OwnAsset(address)
        ? YingyuServices.MirrorDisplayName
        : "GitHub 官方源";

    internal static Task Fetch(WindowsReleaseCheck.Asset asset, IProgress<long> progress, CancellationToken token)
        => Task.Run(() => Download(Client, DirectoryPath, asset, progress, token), token);

    internal static Task Fetch(WindowsReleaseCheck.Asset asset, IProgress<ProgressSnapshot> progress, CancellationToken token)
        => Task.Run(() => Download(Client, DirectoryPath, asset, progress, token), token);

    internal static bool AllowedHost(Uri uri) => YingyuServices.OwnAsset(uri) ||
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.IdnHost is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    static async Task<(HttpResponseMessage Response, Uri FinalUri)> OpenWithTarget(HttpClient client, Uri address,
        long offset, long? rangeEnd, EntityTagHeaderValue? tag, CancellationToken token, bool probe = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        for (int i = 0; i < 5; i++)
        {
            if (!AllowedHost(address)) throw new IOException("安装包重定向到非官方地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("Yingyu-Windows");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (i == 0) request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            if (probe) request.Headers.Range = new RangeHeaderValue(0, 0);
            else if (rangeEnd is long end)
            {
                request.Headers.Range = new RangeHeaderValue(offset, end);
                if (tag is not null) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
            }
            else if (offset > 0 && tag is not null)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                request.Headers.IfRange = new RangeConditionHeaderValue(tag);
            }
            var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if ((int)result.StatusCode is not (301 or 302 or 303 or 307 or 308)) return (result, address);
            using (result)
            {
                var next = result.Headers.Location ?? throw new IOException("安装包重定向缺少地址。");
                address = new Uri(address, next);
            }
        }
        throw new IOException("安装包重定向次数过多。");
    }

    static async Task<HttpResponseMessage> Open(HttpClient client, Uri address, long offset, EntityTagHeaderValue? tag,
        CancellationToken token, bool probe = false)
        => (await OpenWithTarget(client, address, offset, null, tag, token, probe).ConfigureAwait(false)).Response;

    internal static async Task<long> ProbeLength(HttpClient client, Uri address, CancellationToken token)
    {
        using var response = await Open(client, address, 0, null, token, probe: true).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent &&
            response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 and <= WindowsReleaseCheck.MaxInstallerLength } range &&
            response.Content.Headers.ContentEncoding.All(c => c.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return range.Length!.Value;
        throw new IOException("安装包服务器未返回精确范围。");
    }

    static async Task<(Uri ResolvedUri, EntityTagHeaderValue ETag)?> ProbeParallel(HttpClient client,
        WindowsReleaseCheck.Asset asset, CancellationToken token)
    {
        var (response, finalUri) = await OpenWithTarget(client, asset.Address, 0, null, null, token, probe: true)
            .ConfigureAwait(false);
        using (response)
        {
            int status = (int)response.StatusCode;
            if (status == 429) throw new RemoteDownloadException("下载服务暂时限流（HTTP 429），请稍后继续。");
            if (status is 403 or 408 or >= 500 and <= 599)
                throw new TemporaryDownloadException($"下载服务暂时不可用（HTTP {status}）。");
            if (response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range &&
                range.Length == asset.Length &&
                response.Content.Headers.ContentEncoding.All(c => c.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
                response.Headers.ETag is { IsWeak: false } etag && etag != EntityTagHeaderValue.Any)
            {
                return (finalUri, etag);
            }
            return null;
        }
    }

    static async Task<bool> Verify(Stream stream, WindowsReleaseCheck.Asset asset, CancellationToken token)
        => stream.Length == asset.Length && Convert.ToHexStringLower(
            await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) == asset.Sha256;

    static FileStream Read(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal static Task Download(HttpClient client, string root, WindowsReleaseCheck.Asset asset,
        IProgress<long> progress, CancellationToken token) =>
        Download(client, root, asset, new Progress<ProgressSnapshot>(s => progress.Report(s.Bytes)), token);

    internal static async Task Download(HttpClient client, string root, WindowsReleaseCheck.Asset asset,
        IProgress<ProgressSnapshot> progress, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string installer = InstallerPath(root, asset);
            string partial = installer + ".part", validator = installer + ".etag";
            CacheLayout.RejectLinks(partial);
            CacheLayout.RejectLinks(validator);
            Directory.CreateDirectory(Path.GetDirectoryName(installer)!);
            if (File.Exists(installer))
            {
                bool valid;
                await using (var file = Read(installer)) valid = await Verify(file, asset, token).ConfigureAwait(false);
                if (valid)
                {
                    progress.Report(new(asset.Length, asset.Length, 0, SourceLabel(asset.Address)));
                    return;
                }
                File.Delete(installer);
            }
            var restarted = false;
            var retry = 0;
            bool backupTried = !YingyuServices.MirrorAvailable;
            while (true)
            {
                try
                {
                    await FetchAttempt(client, asset, progress, token, installer, partial, validator).ConfigureAwait(false);
                    return;
                }
                catch (InvalidResumeException) when (!restarted)
                {
                    restarted = true;
                    progress.Report(new(0, asset.Length, 0, SourceLabel(asset.Address), "续传位置失效，正在从头下载…"));
                    continue;
                }
                catch (DigestMismatchException) when (!backupTried && !token.IsCancellationRequested)
                {
                    backupTried = true;
                    var backup = await TryLookupBackupAsync(asset, token).ConfigureAwait(false);
                    if (backup is null)
                        throw new IOException("安装包 SHA-256 校验失败，请重新下载。");
                    asset = backup;
                    retry = 0;
                    restarted = false;
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=download-fallback; reason=DigestMismatch; target={asset.Address.Host}");
                    progress.Report(new(0, asset.Length, 0, SourceLabel(asset.Address), $"镜像校验异常，已自动回退 {SourceLabel(asset.Address)} 重新下载…"));
                    continue;
                }
                catch (Exception error) when (!backupTried && !token.IsCancellationRequested &&
                    error is RemoteDownloadException or TemporaryDownloadException or HttpRequestException or HttpIOException or OperationCanceledException)
                {
                    backupTried = true;
                    var backup = await TryLookupBackupAsync(asset, token).ConfigureAwait(false);
                    if (backup is not null)
                    {
                        asset = backup;
                        retry = 0;
                        restarted = false;
                        // Clear source-specific ETag so the fallback source starts cleanly without mismatched bytes.
                        if (File.Exists(validator)) File.Delete(validator);
                        PlaybackTransport.Write("Warning", "Windows.Update", $"stage=download-fallback; reason={WindowsReleaseCheck.FailureCode(error)}; target={asset.Address.Host}");
                        progress.Report(new(0, asset.Length, 0, SourceLabel(asset.Address), $"当前下载源不可用，已自动回退 {SourceLabel(asset.Address)}…"));
                        continue;
                    }
                    if (error is not (TemporaryDownloadException or OperationCanceledException or HttpIOException
                        or HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded }))
                        throw;
                    await Task.Delay(RetryDelays[retry++], token).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    (error is TemporaryDownloadException or HttpIOException or OperationCanceledException ||
                        error is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded }))
                {
                    if (retry >= RetryDelays.Length)
                        throw new IOException("下载连接多次中断，可继续下载。" + (error is TemporaryDownloadException ? " " + error.Message : ""), error);
                    await Task.Delay(RetryDelays[retry++], token).ConfigureAwait(false);
                }
            }
        }
        finally { Gate.Release(); }
    }

    static async Task<WindowsReleaseCheck.Asset?> TryLookupBackupAsync(WindowsReleaseCheck.Asset asset, CancellationToken token)
    {
        try { return await WindowsReleaseCheck.Backup(asset, token).ConfigureAwait(false); }
        catch (Exception lookup) when (!token.IsCancellationRequested &&
            lookup is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    sealed class InvalidResumeException() : IOException("服务器未确认续传范围，请重新下载。");
    sealed class TemporaryDownloadException(string message) : IOException(message);
    sealed class RemoteDownloadException(string message) : IOException(message);
    sealed class DigestMismatchException() : IOException("安装包 SHA-256 校验失败，请重新下载。");

    static async Task FetchAttempt(HttpClient client, WindowsReleaseCheck.Asset asset,
        IProgress<ProgressSnapshot> progress, CancellationToken token, string installer, string partial, string validator)
    {
        long offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (offset == asset.Length && await Publish(partial, validator, installer, asset, token).ConfigureAwait(false))
        {
            progress.Report(new(asset.Length, asset.Length, 0, SourceLabel(asset.Address)));
            return;
        }
        if (offset > asset.Length)
        {
            File.Delete(partial);
            File.Delete(validator);
            offset = 0;
        }
        EntityTagHeaderValue? savedTag = null;
        if (offset > 0 && offset < asset.Length && new FileInfo(validator) is { Exists: true, Length: <= 512 })
        {
            if (!EntityTagHeaderValue.TryParse(await File.ReadAllTextAsync(validator, token).ConfigureAwait(false), out savedTag)
                || savedTag.IsWeak || savedTag == EntityTagHeaderValue.Any) savedTag = null;
        }
        if (savedTag is null) offset = 0;

        if (asset.Length - offset >= ParallelThreshold)
        {
            var probe = await ProbeParallel(client, asset, token).ConfigureAwait(false);
            if (probe is { } p)
            {
                if (offset > 0 && !Equals(savedTag, p.ETag))
                {
                    offset = 0;
                    File.Delete(validator);
                }
                bool finished = await FetchParallelAttempt(client, asset, p.ResolvedUri, p.ETag, offset, progress, token, partial, validator)
                    .ConfigureAwait(false);
                if (finished)
                {
                    progress.Report(new(asset.Length, asset.Length, 0, SourceLabel(asset.Address)));
                    if (!await Publish(partial, validator, installer, asset, token).ConfigureAwait(false))
                        throw new DigestMismatchException();
                    return;
                }
                // Re-read real disk prefix before falling back to single stream.
                offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                savedTag = offset > 0 ? p.ETag : null;
            }
        }

        await FetchSingleAttempt(client, asset, offset, savedTag, progress, token, installer, partial, validator)
            .ConfigureAwait(false);
    }

    /// Ordered 4-stream windowed Range download that commits contiguous 4 MiB chunks sequentially to `.part`.
    static async Task<bool> FetchParallelAttempt(HttpClient client, WindowsReleaseCheck.Asset asset,
        Uri initialResolved, EntityTagHeaderValue expectedEtag, long startOffset,
        IProgress<ProgressSnapshot> progress, CancellationToken token, string partial, string validator)
    {
        string sourceLabel = SourceLabel(asset.Address);
        Uri resolvedUri = initialResolved;
        using var refreshLock = new SemaphoreSlim(1, 1);

        async Task<Uri> RefreshUrlAsync(Uri stale, CancellationToken ct)
        {
            await refreshLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (resolvedUri != stale) return resolvedUri;
                var refreshed = await ProbeParallel(client, asset, ct).ConfigureAwait(false);
                if (refreshed is not { } next || !Equals(next.ETag, expectedEtag))
                    throw new TemporaryDownloadException("下载链接刷新失败。");
                resolvedUri = next.ResolvedUri;
                return resolvedUri;
            }
            finally { refreshLock.Release(); }
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = linkedCts.Token;
        long nextWriteOffset = startOffset;
        long nextFetchOffset = startOffset;
        int inFlightChunks = 0;
        long liveReceived = startOffset;
        long lastSpeedSampleBytes = startOffset;
        double smoothedSpeed = 0;
        var speedWatch = Stopwatch.StartNew();
        long lastReportTick = 0;
        bool fallbackToSingle = false;
        Exception? fatalError = null;
        var stateLock = new object();
        // Unbounded maxCount avoids SemaphoreFullException when fast workers
        // complete chunks without blocking on the sliding window.
        using var windowSignal = new SemaphoreSlim(0);
        var readyChunks = new SortedDictionary<long, byte[]>();
        using var writeLock = new SemaphoreSlim(1, 1);

        void SignalWindow()
        {
            if (windowSignal.CurrentCount < ParallelStreams)
                windowSignal.Release();
        }

        void RecordProgress(int delta)
        {
            long current;
            double speed;
            bool shouldReport;
            lock (stateLock)
            {
                liveReceived = Math.Clamp(liveReceived + delta, 0, asset.Length);
                long elapsedMs = speedWatch.ElapsedMilliseconds;
                if (elapsedMs >= 500)
                {
                    long sampleDelta = liveReceived - lastSpeedSampleBytes;
                    double instant = sampleDelta > 0 ? sampleDelta * 1000.0 / elapsedMs : 0;
                    smoothedSpeed = smoothedSpeed <= 0 ? instant : smoothedSpeed * 0.45 + instant * 0.55;
                    lastSpeedSampleBytes = liveReceived;
                    speedWatch.Restart();
                    lastReportTick = 0;
                }
                current = liveReceived;
                speed = smoothedSpeed;
                shouldReport = elapsedMs - lastReportTick >= 200 || current == asset.Length;
                if (shouldReport) lastReportTick = elapsedMs;
            }
            if (shouldReport)
                progress.Report(new(current, asset.Length, speed, sourceLabel));
        }

        await using (var output = new FileStream(partial, startOffset == 0 ? FileMode.Create : FileMode.Open,
            FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
        {
            if (output.Length != startOffset) throw new IOException("安装包下载进度已改变，请重试。");
            output.Position = startOffset;
            await File.WriteAllTextAsync(validator, expectedEtag.ToString(), ct).ConfigureAwait(false);

            async Task FlushReadyAsync()
            {
                await writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        byte[]? nextChunk = null;
                        lock (stateLock)
                        {
                            if (fatalError is not null || fallbackToSingle) return;
                            if (readyChunks.TryGetValue(nextWriteOffset, out var chunk))
                            {
                                readyChunks.Remove(nextWriteOffset);
                                nextChunk = chunk;
                            }
                        }
                        if (nextChunk is null) break;
                        await output.WriteAsync(nextChunk, ct).ConfigureAwait(false);
                        lock (stateLock) { nextWriteOffset += nextChunk.Length; }
                        SignalWindow();
                    }
                }
                finally { writeLock.Release(); }
            }

            async Task<byte[]> DownloadChunkAsync(long start, long end)
            {
                int expectedLen = (int)(end - start + 1);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    int received = 0;
                    Uri target = Volatile.Read(ref resolvedUri);
                    try
                    {
                        using var response = await OpenChunkAsync(client, target, start, end, expectedEtag, ct)
                            .ConfigureAwait(false);
                        int status = (int)response.StatusCode;
                        if (status == 429)
                        {
                            fallbackToSingle = true;
                            linkedCts.Cancel();
                            throw new TemporaryDownloadException("并发下载触发限流，已自动降级单通道续传。");
                        }
                        if (status == 200)
                        {
                            fallbackToSingle = true;
                            linkedCts.Cancel();
                            throw new TemporaryDownloadException("服务器未返回分片响应。");
                        }
                        if (status is 403 or 410 or 416)
                        {
                            if (attempt < 2)
                            {
                                await RefreshUrlAsync(target, ct).ConfigureAwait(false);
                                continue;
                            }
                            throw new TemporaryDownloadException($"下载链接已过期（HTTP {status}）。");
                        }
                        if (status is 408 or >= 500 and <= 599)
                        {
                            if (attempt < 2)
                            {
                                await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
                                continue;
                            }
                            throw new TemporaryDownloadException($"下载服务暂时不可用（HTTP {status}）。");
                        }
                        if (response.StatusCode != HttpStatusCode.PartialContent)
                            throw new RemoteDownloadException($"安装包服务器响应失败（HTTP {status}）。");

                        var range = response.Content.Headers.ContentRange;
                        if (range?.Unit != "bytes" || range.From != start || range.To != end ||
                            range.Length != asset.Length ||
                            response.Content.Headers.ContentEncoding.Any(c => !c.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                            (response.Headers.ETag is { } respTag && !Equals(respTag, expectedEtag)))
                        {
                            fallbackToSingle = true;
                            linkedCts.Cancel();
                            throw new TemporaryDownloadException("分片区间或标识不匹配。");
                        }

                        byte[] buffer = new byte[expectedLen];
                        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        while (received < expectedLen)
                        {
                            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            idle.CancelAfter(TimeSpan.FromSeconds(25));
                            int read = await body.ReadAsync(buffer.AsMemory(received, expectedLen - received), idle.Token)
                                .ConfigureAwait(false);
                            if (read == 0) break;
                            received += read;
                            RecordProgress(read);
                        }
                        if (received != expectedLen)
                        {
                            lock (stateLock)
                            {
                                liveReceived = Math.Clamp(liveReceived - received, nextWriteOffset, asset.Length);
                            }
                            if (attempt < 2)
                            {
                                await Task.Delay(400 * (attempt + 1), ct).ConfigureAwait(false);
                                continue;
                            }
                            throw new TemporaryDownloadException("安装包分片下载提前结束。");
                        }
                        return buffer;
                    }
                    catch (Exception ex) when (ex is not RemoteDownloadException && !token.IsCancellationRequested && !fallbackToSingle)
                    {
                        if (received > 0 && received < expectedLen)
                        {
                            lock (stateLock)
                            {
                                liveReceived = Math.Clamp(liveReceived - received, nextWriteOffset, asset.Length);
                            }
                        }
                        if (attempt >= 2) throw;
                        await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
                    }
                }
                throw new TemporaryDownloadException("分片重试已耗尽。");
            }

            async Task WorkerAsync()
            {
                while (!ct.IsCancellationRequested)
                {
                    long start, end;
                    bool shouldWait = false;
                    lock (stateLock)
                    {
                        if (fatalError is not null || fallbackToSingle || nextFetchOffset >= asset.Length) return;
                        if (readyChunks.Count + inFlightChunks >= ParallelWindowChunks && nextFetchOffset > nextWriteOffset)
                        {
                            shouldWait = true;
                            start = end = 0;
                        }
                        else
                        {
                            start = nextFetchOffset;
                            end = Math.Min(start + ParallelChunkSize - 1, asset.Length - 1);
                            nextFetchOffset = end + 1;
                            inFlightChunks++;
                        }
                    }
                    if (shouldWait)
                    {
                        try { await windowSignal.WaitAsync(ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }
                        continue;
                    }

                    try
                    {
                        byte[] chunk = await DownloadChunkAsync(start, end).ConfigureAwait(false);
                        lock (stateLock) { readyChunks[start] = chunk; }
                        await FlushReadyAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested || fallbackToSingle || fatalError is not null)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        lock (stateLock) { fatalError ??= ex; }
                        linkedCts.Cancel();
                        return;
                    }
                    finally
                    {
                        lock (stateLock) { inFlightChunks--; }
                        SignalWindow();
                    }
                }
            }

            long remainingChunks = (asset.Length - startOffset + ParallelChunkSize - 1) / ParallelChunkSize;
            int workers = (int)Math.Min(ParallelStreams, Math.Max(1, remainingChunks));
            var tasks = Enumerable.Range(0, workers).Select(_ => WorkerAsync()).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (!token.IsCancellationRequested && fatalError is null && !fallbackToSingle)
                await FlushReadyAsync().ConfigureAwait(false);
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        if (fallbackToSingle) return false;
        if (fatalError is not null) throw fatalError;
        return new FileInfo(partial).Length == asset.Length;
    }

    static async Task<HttpResponseMessage> OpenChunkAsync(HttpClient client, Uri target, long start, long end,
        EntityTagHeaderValue expectedEtag, CancellationToken token)
    {
        if (!AllowedHost(target)) throw new IOException("安装包重定向到非官方地址。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.UserAgent.ParseAdd("Yingyu-Windows");
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.Range = new RangeHeaderValue(start, end);
        request.Headers.IfRange = new RangeConditionHeaderValue(expectedEtag);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
    }

    static async Task FetchSingleAttempt(HttpClient client, WindowsReleaseCheck.Asset asset,
        long offset, EntityTagHeaderValue? tag, IProgress<ProgressSnapshot> progress,
        CancellationToken token, string installer, string partial, string validator)
    {
        string sourceLabel = SourceLabel(asset.Address);
        using var response = await Open(client, asset.Address, offset, tag, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK) offset = 0;
        else if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (offset == 0 || range?.Unit != "bytes" || range.From != offset || range.To != asset.Length - 1
                || range.Length != asset.Length || !Equals(tag, response.Headers.ETag))
            {
                File.Delete(validator);
                throw new InvalidResumeException();
            }
        }
        else
        {
            int status = (int)response.StatusCode;
            if (offset > 0 && status == 416)
            {
                File.Delete(validator);
                throw new InvalidResumeException();
            }
            if (status == 429)
                throw new RemoteDownloadException("下载服务暂时限流（HTTP 429），请稍后继续。");
            if (status is 403 or 408 or >= 500 and <= 599)
                throw new TemporaryDownloadException($"下载服务暂时不可用（HTTP {status}）。");
            throw new RemoteDownloadException($"安装包服务器响应失败（HTTP {status}）。");
        }
        if (response.Content.Headers.ContentEncoding.Any(c => !c.Equals("identity", StringComparison.OrdinalIgnoreCase))
            || response.Content.Headers.ContentLength is long length && length != asset.Length - offset)
        {
            if (offset > 0) File.Delete(validator);
            throw new IOException("服务器返回的安装包长度或编码不匹配。");
        }
        await using (var output = new FileStream(partial, offset == 0 ? FileMode.Create : FileMode.Open,
            FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
        {
            if (output.Length != offset) throw new IOException("安装包下载进度已改变，请重试。");
            output.Position = offset;
            if (offset == 0)
            {
                File.Delete(validator);
                if (response.Headers.ETag is { IsWeak: false } accepted && accepted != EntityTagHeaderValue.Any)
                    await File.WriteAllTextAsync(validator, accepted.ToString(), token).ConfigureAwait(false);
            }
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] buffer = new byte[128 * 1024];
            long total = offset, lastReported = -1, sampleBytes = offset;
            double speed = 0;
            var watch = Stopwatch.StartNew();
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromSeconds(25));
                int count = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (count > asset.Length - total) throw new IOException("安装包大于发布记录的长度。");
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                total += count;
                long elapsedMs = watch.ElapsedMilliseconds;
                if (elapsedMs >= 500)
                {
                    double instant = (total - sampleBytes) * 1000.0 / elapsedMs;
                    speed = speed <= 0 ? instant : speed * 0.45 + instant * 0.55;
                    sampleBytes = total;
                    watch.Restart();
                }
                long percent = total * 100 / asset.Length;
                if (percent != lastReported || elapsedMs >= 500)
                {
                    lastReported = percent;
                    progress.Report(new(total, asset.Length, speed, sourceLabel));
                }
            }
            if (total != asset.Length) throw new TemporaryDownloadException("安装包下载提前结束。");
            await output.FlushAsync(token).ConfigureAwait(false);
        }
        if (!await Publish(partial, validator, installer, asset, token).ConfigureAwait(false))
            throw new DigestMismatchException();
    }

    static async Task<bool> Publish(string partial, string validator, string installer,
        WindowsReleaseCheck.Asset asset, CancellationToken token)
    {
        bool valid;
        await using (var file = Read(partial)) valid = await Verify(file, asset, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (valid) File.Move(partial, installer, true);
        else File.Delete(partial);
        File.Delete(validator);
        return valid;
    }

    internal static Task Install(WindowsReleaseCheck.Asset asset) =>
        Task.Run(() => InstallVerified(asset, DirectoryPath, CachePaths.InstallRoot));

    internal static async Task InstallVerified(WindowsReleaseCheck.Asset asset, string root, string installRoot)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            string path = InstallerPath(root, asset);
            await using var file = Read(path);
            if (!await Verify(file, asset, CancellationToken.None).ConfigureAwait(false))
                throw new IOException("安装包内容已改变，请重新下载。");
            var start = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)! };
            start.ArgumentList.Add("/DIR=" + installRoot);
            start.ArgumentList.Add("/NORESTART");
            start.ArgumentList.Add("/CLOSEAPPLICATIONS");
            using var installer = Process.Start(start) ?? throw new IOException("无法启动覆盖安装程序。");
        }
        finally { Gate.Release(); }
    }
}
