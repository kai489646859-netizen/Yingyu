using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Yingyu.Update;

// Demand-driven HTTP reader with adaptive AIMD multi-lane parallel Range
// prefetch (4 -> 6 -> 8 public, up to 12 LAN), dynamic chunk sizing,
// concurrent MP4/MKV head+tail prefetch, 96 MiB hot RAM cache, and
// non-blocking async disk persistence. Falls back cleanly to single-stream
// on servers without Range or stable identity.
internal sealed class VideoCacheReader : IDisposable
{
    const int BlockBytes = VideoCacheStore.BlockBytes; // 64 KiB
    const int StartupChunkBytes = 1024 * 1024; // 1 MiB
    const int SteadyChunkBytes = 2 * 1024 * 1024; // 2 MiB
    const int HighSpeedChunkBytes = 4 * 1024 * 1024; // 4 MiB
    const int TailPrefetchBytes = 1024 * 1024; // 1 MiB
    const int MaxHotBlocks = 1536; // 96 MiB bounded RAM cache
    const int InitialParallelLanes = 2;
    const int LanInitialParallelLanes = 4;
    const int PublicMaxLanes = 8;
    const int LanMaxLanes = 12;
    const long MinParallelLength = 2L * 1024 * 1024;
    const long MinTailPrefetchLength = 4L * 1024 * 1024;
    const int MinSequentialBlocksBeforeWanParallel = 4; // 256 KiB sequential head start on WAN
    static readonly TimeSpan RenewalCooldown = TimeSpan.FromMinutes(10);

    sealed record InflightLane(long Start, long End, CancellationTokenSource Cts, bool IsTail);

    readonly HttpClient _http;
    readonly Uri _initial;
    readonly Func<Uri, IReadOnlyDictionary<string, string>> _headers;
    readonly VideoCacheStore _cache;
    readonly string _scope;
    readonly CancellationTokenSource _cancel = new();
    readonly object _gate = new();
    readonly object _hotGate = new();
    readonly Dictionary<long, byte[]> _hotBlocks = new();
    readonly Queue<long> _hotOrder = new();
    readonly Dictionary<long, InflightLane> _activeChunks = new();
    readonly List<Task> _laneTasks = new();
    TaskCompletionSource _blockPublished = NewSignal();
    Channel<(long Offset, byte[] Bytes)>? _writeQueue;
    Task? _writerTask;
    HttpResponseMessage? _response;
    Stream? _body;
    Uri _current;
    string? _tag, _modified, _identity;
    VideoCacheStore.Lease? _lease;
    long _streamPosition, _responseEnd, _position;
    long _prefetchOrigin;
    int _laneLimit = InitialParallelLanes;
    int _safeCeiling = LanMaxLanes;
    int _prefetchEpoch;
    int _sequentialBlocksRead;
    int _wanParallelUnlocked;
    double _playbackSpeed = 1.0;
    long _lastRenewalTicks;
    bool _initialized, _disposed, _seekable, _isLan, _tailScheduled, _parallelPolicyBlocked;

    // AIMD throughput controller state (protected by _hotGate).
    int _busyLanes;
    long _busySinceTicks;
    long _tierTicks;
    long _tierBytes;
    int _tierChunks;
    int _completedChunks;
    double _prevTierBps;
    int _prevTierLanes;
    double _lastMeasuredBps;

    internal long Length { get; private set; }
    internal long Position => _position;

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal VideoCacheReader(HttpClient http, Uri initial, string scope, VideoCacheStore cache,
        Func<Uri, IReadOnlyDictionary<string, string>> headers)
    { _http = http; _initial = _current = initial; _scope = scope; _cache = cache; _headers = headers; }

    int EffectiveCeiling => Math.Min(_isLan ? LanMaxLanes : PublicMaxLanes, Volatile.Read(ref _safeCeiling));

    int ActiveChunkBytes
    {
        get
        {
            int done = Volatile.Read(ref _completedChunks);
            if (done < 6) return StartupChunkBytes;
            if (done >= 16 && Volatile.Read(ref _laneLimit) <= 6 && Volatile.Read(ref _lastMeasuredBps) >= 12 * 1024 * 1024)
                return HighSpeedChunkBytes;
            return SteadyChunkBytes;
        }
    }

    int PrefetchAheadBytes
    {
        get
        {
            long desired = (long)ActiveChunkBytes * (Volatile.Read(ref _laneLimit) + 2);
            return (int)Math.Clamp(desired, 12L * 1024 * 1024, 36L * 1024 * 1024);
        }
    }

    bool CanParallel => _seekable && Length >= MinParallelLength
        && (_tag != null || _modified != null)
        && !Volatile.Read(ref _parallelPolicyBlocked)
        && Volatile.Read(ref _laneLimit) >= 2;

    static bool IsLanUri(Uri uri)
    {
        string host = uri.Host;
        if (string.IsNullOrEmpty(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            byte[] b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC;
        }
        return false;
    }

    internal void Initialize()
    {
        lock (_gate)
        {
            if (_initialized) return;
            Open(0);
            _initialized = true;
            _isLan = IsLanUri(_current);
            if (_isLan && Volatile.Read(ref _laneLimit) < LanInitialParallelLanes)
                Volatile.Write(ref _laneLimit, Math.Min(LanInitialParallelLanes, EffectiveCeiling));
            string? validator = _tag ?? (_modified != null ? "lm:" + _modified : null);
            if (validator != null && _seekable)
            {
                _identity = VideoCacheStore.Hash(_scope, validator, Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                try
                {
                    _lease = _cache.Begin(_identity);
                    StartAsyncWriter();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { _identity = null; VideoCacheSettings.Warning = "视频缓存暂不可用，继续直接播放"; }
            }
            else if (_tag == null && _modified == null)
            {
                VideoCacheSettings.Warning = "此片源没有可靠的文件校验标记或分段读取，仅使用本次临时缓冲";
            }
            // Sequential-first startup: on WAN/302 nodes keep initial header/probe
            // on the already-open sequential socket to minimize TTFB and avoid
            // startup HTTP 403; on LAN concurrency is free so warm the tail right away.
            if (CanParallel && _isLan)
            {
                ScheduleTailPrefetch();
            }
        }
    }

    void StartAsyncWriter()
    {
        if (_writeQueue != null || _identity == null) return;
        _writeQueue = Channel.CreateBounded<(long Offset, byte[] Bytes)>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });
        var reader = _writeQueue.Reader;
        string identity = _identity;
        _writerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var (offset, bytes) in reader.ReadAllAsync(_cancel.Token).ConfigureAwait(false))
                {
                    if (_disposed || _cancel.IsCancellationRequested) break;
                    try { _cache.Write(identity, offset, bytes); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    { VideoCacheSettings.Warning = "视频缓存写入失败，继续直接播放"; break; }
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    void EnqueueDiskWrite(long blockStart, byte[] bytes)
    {
        if (_identity == null || _writeQueue == null || _disposed) return;
        _writeQueue.Writer.TryWrite((blockStart, bytes));
    }

    void StoreHotBlock(long blockStart, byte[] bytes)
    {
        lock (_hotGate)
        {
            if (_disposed) return;
            if (!_hotBlocks.ContainsKey(blockStart))
                _hotOrder.Enqueue(blockStart);
            _hotBlocks[blockStart] = bytes;
            while (_hotBlocks.Count > MaxHotBlocks && _hotOrder.Count > 0)
            {
                long victim = _hotOrder.Dequeue();
                // Retain the first 512 KiB and final 1 MiB for container header/trailer probes.
                if (victim < 8 * BlockBytes || (Length > 0 && victim >= Length - TailPrefetchBytes))
                {
                    if (_hotBlocks.Count > MaxHotBlocks + 48)
                        _hotBlocks.Remove(victim);
                    else
                        _hotOrder.Enqueue(victim);
                    continue;
                }
                if (victim >= _prefetchOrigin - 2L * 1024 * 1024 && victim <= _prefetchOrigin + 32L * 1024 * 1024)
                {
                    if (_hotBlocks.Count > MaxHotBlocks + 96)
                        _hotBlocks.Remove(victim);
                    else
                        _hotOrder.Enqueue(victim);
                    continue;
                }
                _hotBlocks.Remove(victim);
            }
            _blockPublished.TrySetResult();
            _blockPublished = NewSignal();
        }
    }

    bool TryGetHotBlock(long blockStart, out byte[] bytes)
    {
        lock (_hotGate)
        {
            return _hotBlocks.TryGetValue(blockStart, out bytes!);
        }
    }

    void ScheduleTailPrefetch()
    {
        if (!CanParallel || _tailScheduled || Length < MinTailPrefetchLength || _disposed || _cancel.IsCancellationRequested)
            return;
        _tailScheduled = true;
        long tailStart = (Length - TailPrefetchBytes) / BlockBytes * BlockBytes;
        long tailEnd = Length - 1;
        if (tailStart <= 8 * BlockBytes) return;
        int epoch = Volatile.Read(ref _prefetchEpoch);
        lock (_hotGate)
        {
            if (IsRangeReadyLocked(tailStart, tailEnd) || HasOverlapLocked(tailStart, tailEnd)) return;
            LaunchLaneLocked(tailStart, tailEnd, epoch, isTail: true);
        }
    }

    internal void SetPlaybackSpeed(double speed)
    {
        if (!double.IsFinite(speed) || speed <= 0) return;
        Volatile.Write(ref _playbackSpeed, speed);
        if (speed > 1.01)
        {
            bool newlyUnlocked = Interlocked.Exchange(ref _wanParallelUnlocked, 1) == 0;
            if (newlyUnlocked && !_isLan && _initialized && CanParallel)
                ScheduleParallelPrefetch(Volatile.Read(ref _prefetchOrigin));
        }
    }

    internal void NotifyNormalSpeedStarvation()
    {
        if (_disposed || _cancel.IsCancellationRequested || _isLan) return;
        if (Volatile.Read(ref _parallelPolicyBlocked)) return;
        if (Interlocked.Exchange(ref _wanParallelUnlocked, 1) == 0)
        {
            PlaybackTransport.Write("Info", "Playback.VideoCache", "公网 1 倍速缺流缓冲，启用受控并行补救（遇 403 即熔断回单流）");
            if (_initialized && CanParallel)
                ScheduleParallelPrefetch(Volatile.Read(ref _prefetchOrigin));
        }
    }

    void ScheduleParallelPrefetch(long fromOffset)
    {
        if (!CanParallel || _disposed || _cancel.IsCancellationRequested) return;
        if (!_isLan && Volatile.Read(ref _wanParallelUnlocked) == 0) return;
        if (!_isLan && Volatile.Read(ref _sequentialBlocksRead) < MinSequentialBlocksBeforeWanParallel) return;
        int chunkBytes = ActiveChunkBytes;
        long aligned = fromOffset / chunkBytes * chunkBytes;
        int limit = Math.Min(Volatile.Read(ref _laneLimit), EffectiveCeiling);
        int epoch = Volatile.Read(ref _prefetchEpoch);
        int ahead = PrefetchAheadBytes;
        lock (_hotGate)
        {
            _prefetchOrigin = fromOffset;
            long startCursor = aligned;
            if (_body != null && _streamPosition >= aligned && _streamPosition < aligned + chunkBytes)
                startCursor = aligned + chunkBytes;
            long windowEnd = Math.Min(Length, aligned + ahead);
            for (long chunk = startCursor; chunk < windowEnd && _activeChunks.Count < limit; chunk += chunkBytes)
            {
                long laneEnd = Math.Min(Length - 1, chunk + chunkBytes - 1);
                if (HasOverlapLocked(chunk, laneEnd)) continue;
                if (IsRangeReadyLocked(chunk, laneEnd)) continue;
                LaunchLaneLocked(chunk, laneEnd, epoch, isTail: false);
            }
            _laneTasks.RemoveAll(static t => t.IsCompleted);
        }
    }

    void LaunchLaneLocked(long laneStart, long laneEnd, int epoch, bool isTail)
    {
        var laneCts = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        var lane = new InflightLane(laneStart, laneEnd, laneCts, isTail);
        _activeChunks[laneStart] = lane;
        var task = Task.Run(() => RunParallelLaneAsync(lane, epoch));
        _laneTasks.Add(task);
    }

    bool HasOverlapLocked(long start, long end)
    {
        foreach (var lane in _activeChunks.Values)
        {
            if (start <= lane.End && end >= lane.Start) return true;
        }
        return false;
    }

    bool IsRangeReadyLocked(long start, long endInclusive)
    {
        for (long b = start; b <= endInclusive; b += BlockBytes)
        {
            if (!_hotBlocks.ContainsKey(b)) return false;
        }
        return true;
    }

    void CancelDistantLanes(long targetOffset)
    {
        int ahead = PrefetchAheadBytes;
        lock (_hotGate)
        {
            _prefetchEpoch++;
            _prefetchOrigin = targetOffset;
            foreach (var pair in _activeChunks.ToArray())
            {
                if (pair.Value.IsTail) continue;
                if (pair.Value.End < targetOffset || pair.Value.Start > targetOffset + ahead)
                {
                    try { pair.Value.Cts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
    }

    void LaneBusyBegin()
    {
        lock (_hotGate)
        {
            if (_busyLanes++ == 0) _busySinceTicks = Stopwatch.GetTimestamp();
        }
    }

    void LaneBusyEnd(long completedBytes, bool isTail)
    {
        lock (_hotGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (!isTail && completedBytes > 0)
            {
                _tierBytes += completedBytes;
                _tierChunks++;
                Interlocked.Increment(ref _completedChunks);
            }
            if (_busyLanes > 0 && --_busyLanes == 0)
                _tierTicks += now - _busySinceTicks;
            if (!isTail && completedBytes > 0)
                EvaluateAdaptiveLanesLocked(now);
        }
    }

    void EvaluateAdaptiveLanesLocked(long nowTicks)
    {
        if (_tierChunks < 4) return;
        long wallTicks = _tierTicks + (_busyLanes > 0 ? nowTicks - _busySinceTicks : 0);
        double seconds = (double)wallTicks / Stopwatch.Frequency;
        if (seconds < 0.12) return;
        double bps = _tierBytes / seconds;
        Volatile.Write(ref _lastMeasuredBps, bps);
        int current = Volatile.Read(ref _laneLimit);
        int ceiling = EffectiveCeiling;
        if (_prevTierBps > 0 && current > _prevTierLanes)
        {
            if (bps < _prevTierBps * 1.15)
            {
                // Marginal gain < 15%: plateau reached; lock at previous optimal tier.
                Volatile.Write(ref _safeCeiling, _prevTierLanes);
                Volatile.Write(ref _laneLimit, _prevTierLanes);
                _tierBytes = 0; _tierTicks = 0; _tierChunks = 0;
                return;
            }
        }
        if (current < ceiling && (_prevTierBps == 0 || bps >= _prevTierBps * 1.15))
        {
            _prevTierBps = bps;
            _prevTierLanes = current;
            Volatile.Write(ref _laneLimit, Math.Min(ceiling, current + 2));
        }
        _tierBytes = 0; _tierTicks = 0; _tierChunks = 0;
    }

    async Task RunParallelLaneAsync(InflightLane lane, int epoch)
    {
        long start = lane.Start, end = lane.End;
        var laneCts = lane.Cts;
        long received = 0;
        LaneBusyBegin();
        try
        {
            var token = laneCts.Token;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            Uri address = _current;
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            foreach (var pair in _headers(address))
            {
                if (pair.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)
                    || pair.Key.Equals("If-Match", StringComparison.OrdinalIgnoreCase)
                    || pair.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                if (pair.Key.IndexOfAny(['\r', '\n', '\0']) >= 0 || pair.Value.IndexOfAny(['\r', '\n', '\0']) >= 0) return;
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
            request.Headers.Range = new RangeHeaderValue(start, end);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (_tag != null) request.Headers.IfMatch.Add(new EntityTagHeaderValue(_tag));

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                TripParallelPolicyBreaker();
                return;
            }
            if ((int)response.StatusCode is 429 or 503)
            {
                StepDownLanes();
                return;
            }
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                StepDownLanes();
                return;
            }
            var range = response.Content.Headers.ContentRange;
            if (range?.From != start || range.To != end || range.Length != Length)
            {
                StepDownLanes();
                return;
            }
            if (_tag != null && (response.Headers.ETag is not { IsWeak: false } etag || etag.Tag != _tag))
            {
                Volatile.Write(ref _laneLimit, 0);
                return;
            }
            if (_modified != null && response.Content.Headers.LastModified is { } lm && lm.UtcDateTime.ToString("O") != _modified)
            {
                Volatile.Write(ref _laneLimit, 0);
                return;
            }
            if (response.Content.Headers.ContentEncoding.Any(v => !v.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            {
                Volatile.Write(ref _laneLimit, 0);
                return;
            }
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            long cursor = start;
            while (cursor <= end)
            {
                token.ThrowIfCancellationRequested();
                int blockLen = (int)Math.Min(BlockBytes, end - cursor + 1);
                byte[] block = new byte[blockLen];
                int filled = 0;
                while (filled < blockLen)
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                    int n = await stream.ReadAsync(block.AsMemory(filled, blockLen - filled), readTimeout.Token).ConfigureAwait(false);
                    if (n == 0) return;
                    filled += n;
                }
                received += blockLen;
                StoreHotBlock(cursor, block);
                EnqueueDiskWrite(cursor, block);
                cursor += blockLen;
            }
            if (!lane.IsTail && epoch == Volatile.Read(ref _prefetchEpoch) && !_disposed && !_cancel.IsCancellationRequested)
                ScheduleParallelPrefetch(Volatile.Read(ref _prefetchOrigin));
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            StepDownLanes();
        }
        finally
        {
            LaneBusyEnd(received, lane.IsTail);
            lock (_hotGate)
            {
                if (_activeChunks.TryGetValue(start, out var registered) && ReferenceEquals(registered, lane))
                    _activeChunks.Remove(start);
                _blockPublished.TrySetResult();
                _blockPublished = NewSignal();
            }
            laneCts.Dispose();
        }
    }

    void TripParallelPolicyBreaker()
    {
        bool newlyBlocked;
        lock (_hotGate)
        {
            newlyBlocked = !Volatile.Read(ref _parallelPolicyBlocked);
            Volatile.Write(ref _parallelPolicyBlocked, true);
            _tierBytes = 0; _tierTicks = 0; _tierChunks = 0;
            foreach (var lane in _activeChunks.Values)
            {
                try { lane.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        if (newlyBlocked)
            PlaybackTransport.Write("Info", "Playback.VideoCache", "并行预读触发 HTTP 403，本条直链已熔断并行通道并切回顺序单流供数");
    }

    void StepDownLanes()
    {
        int prev = Volatile.Read(ref _laneLimit);
        int next = prev > 4 ? 4 : prev > 2 ? 2 : prev > 1 ? 1 : 0;
        Interlocked.CompareExchange(ref _laneLimit, next, prev);
        lock (_hotGate)
        {
            if (next < _safeCeiling) _safeCeiling = next;
            _tierBytes = 0; _tierTicks = 0; _tierChunks = 0;
            if (next <= 1)
            {
                foreach (var lane in _activeChunks.Values)
                {
                    try { lane.Cts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
    }

    bool TryWaitForInflightBlock(long blockStart, out byte[] bytes)
    {
        bytes = null!;
        long startedAt = Stopwatch.GetTimestamp();
        const long rescueLimitMs = 800;
        while (!_disposed && !_cancel.IsCancellationRequested)
        {
            Task signal;
            InflightLane? covering = null;
            lock (_hotGate)
            {
                if (_hotBlocks.TryGetValue(blockStart, out bytes!)) return true;
                foreach (var lane in _activeChunks.Values)
                {
                    if (blockStart >= lane.Start && blockStart <= lane.End) { covering = lane; break; }
                }
                if (covering == null) return false;
                if ((Stopwatch.GetTimestamp() - startedAt) * 1000 / Stopwatch.Frequency >= rescueLimitMs)
                {
                    // Head-of-line slow-block rescue: cancel the stalled lane so
                    // Read() fetches this exact block immediately on a fresh socket.
                    try { covering.Cts.Cancel(); } catch (ObjectDisposedException) { }
                    return false;
                }
                signal = _blockPublished.Task;
            }
            try
            {
                signal.WaitAsync(TimeSpan.FromMilliseconds(500), _cancel.Token).ConfigureAwait(false).GetAwaiter().GetResult();
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { throw; }
        }
        return false;
    }

    void Open(long start)
    {
        _cancel.Token.ThrowIfCancellationRequested(); CloseBody();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Uri address = _current;
        bool renewedFromInitial = false;
        for (int redirects = 0; redirects <= 8; redirects++)
        {
            if (!seen.Add(address.AbsoluteUri)) throw new IOException("视频地址循环跳转");
            if (address.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(address.UserInfo)) throw new IOException("视频读取地址不支持");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            foreach (var pair in _headers(address))
            {
                if (pair.Key.Equals("Range", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("If-Match", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                if (pair.Key.IndexOfAny(['\r', '\n', '\0']) >= 0 || pair.Value.IndexOfAny(['\r', '\n', '\0']) >= 0) throw new IOException("视频请求头无效");
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
            request.Headers.Range = new RangeHeaderValue(start, null);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (_tag != null) request.Headers.IfMatch.Add(new EntityTagHeaderValue(_tag));
            var response = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false).GetAwaiter().GetResult();
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location; response.Dispose();
                if (location == null) throw new IOException("视频跳转缺少目标");
                address = location.IsAbsoluteUri ? location : new Uri(address, location); continue;
            }
            // Long-movie STRM signed-URL expiry renewal: if the resolved CDN
            // target returns 401/403/410 during active playback, re-resolve
            // from the initial Emby entry (bounded by a 10-minute cooldown across
            // long sessions) while keeping strict Length/ETag checks.
            bool renewalCooldownReady = _lastRenewalTicks == 0
                || Stopwatch.GetElapsedTime(_lastRenewalTicks) >= RenewalCooldown;
            if (!renewedFromInitial && renewalCooldownReady && _initialized && !address.Equals(_initial)
                && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                int expiredStatus = (int)response.StatusCode;
                response.Dispose();
                renewedFromInitial = true;
                _lastRenewalTicks = Stopwatch.GetTimestamp();
                seen.Clear();
                address = _initial;
                PlaybackTransport.Write("Info", "Playback.VideoCache", "检测到直链过期（HTTP " + expiredStatus + "），已自动刷新片源地址继续播放");
                continue;
            }
            try
            {
                if (response.StatusCode == HttpStatusCode.PreconditionFailed) throw new IOException("视频文件已变化，请重新打开；不会混入旧缓存");
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentEncoding.Any(v => !v.Equals("identity", StringComparison.OrdinalIgnoreCase))) throw new IOException("视频字节响应被压缩，不能按原字节定位");
                var range = response.Content.Headers.ContentRange;
                long total, end;
                bool seekable = response.StatusCode == HttpStatusCode.PartialContent;
                if (seekable)
                {
                    if (range?.From != start || range.To is not { } last || range.Length is not { } size || last < start || last >= size || size <= 0
                        || response.Content.Headers.ContentLength is { } contentLength && contentLength != last - start + 1) throw new IOException("视频分段范围或长度无效");
                    total = size; end = last + 1;
                }
                else
                {
                    if (response.StatusCode != HttpStatusCode.OK || start != 0) throw new IOException("视频来源不支持所需字节定位");
                    total = response.Content.Headers.ContentLength ?? -1; end = total < 0 ? long.MaxValue : total;
                }
                string? tag = response.Headers.ETag is { IsWeak: false, Tag: not "*" } etag ? etag.Tag : null;
                string? modified = response.Content.Headers.LastModified is { } lm ? lm.UtcDateTime.ToString("O") : null;
                if (_initialized && (Length != total || _tag != tag || _seekable != seekable)) throw new IOException("视频文件校验标记或长度变化，请重新打开；不会混入旧缓存");
                bool urlChanged = _initialized && !address.Equals(_current);
                Length = total; _tag = tag; _modified ??= modified; _seekable = seekable; _current = address;
                if (urlChanged)
                {
                    _isLan = IsLanUri(address);
                    lock (_hotGate)
                    {
                        Volatile.Write(ref _parallelPolicyBlocked, false);
                        Volatile.Write(ref _wanParallelUnlocked, Volatile.Read(ref _playbackSpeed) > 1.01 ? 1 : 0);
                        _safeCeiling = _isLan ? LanMaxLanes : PublicMaxLanes;
                        _tierBytes = 0; _tierTicks = 0; _tierChunks = 0;
                    }
                    Volatile.Write(ref _laneLimit, _isLan ? LanInitialParallelLanes : InitialParallelLanes);
                }
                _response = response; _body = response.Content.ReadAsStream(timeout.Token); _streamPosition = start; _responseEnd = end;
                return;
            }
            catch { response.Dispose(); throw; }
        }
        throw new IOException("视频地址跳转次数超限");
    }

    internal int Read(byte[] destination, int offset, int count)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); Initialize(); _cancel.Token.ThrowIfCancellationRequested();
            if (_position == Length || count == 0) return 0;
            if (!_seekable)
            {
                int n = BodyRead(destination.AsMemory(offset, Length < 0 ? count : (int)Math.Min(count, Length - _position)));
                if (n == 0 && Length >= 0 && _position < Length) throw new EndOfStreamException("视频正文提前结束");
                _position += n; _streamPosition += n; return n;
            }
            long first = _position / BlockBytes * BlockBytes;
            int length = (int)Math.Min(BlockBytes, Length - first);
            _lease?.Protect(Math.Max(0, first - BlockBytes), first + 2L * BlockBytes);

            if (!TryGetHotBlock(first, out var bytes))
            {
                if (_identity != null)
                {
                    try { bytes = _cache.Read(_identity, first, length)!; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { VideoCacheSettings.Warning = "视频缓存读取失败，继续从片源读取"; bytes = null!; }
                }
                if (bytes != null)
                {
                    StoreHotBlock(first, bytes);
                }
                else if (!TryWaitForInflightBlock(first, out bytes))
                {
                    // Skip tiny forward gaps on the existing socket instead of reconnecting.
                    if (_body != null && first > _streamPosition && first - _streamPosition <= 4 * BlockBytes && _responseEnd >= first + length)
                    {
                        while (_streamPosition < first)
                        {
                            long skipAt = _streamPosition;
                            int skipLen = (int)Math.Min(BlockBytes, first - _streamPosition);
                            byte[] skipped = new byte[skipLen];
                            int got = 0;
                            while (got < skipLen)
                            {
                                int n = BodyRead(skipped.AsMemory(got, skipLen - got));
                                if (n == 0) throw new EndOfStreamException("视频分段正文不完整");
                                got += n; _streamPosition += n;
                            }
                            if (skipAt % BlockBytes == 0 && skipLen == (int)Math.Min(BlockBytes, Length - skipAt))
                            {
                                StoreHotBlock(skipAt, skipped);
                                EnqueueDiskWrite(skipAt, skipped);
                            }
                        }
                    }
                    if (!TryGetHotBlock(first, out bytes))
                    {
                        bytes = new byte[length];
                        if (_body == null || _streamPosition != first || _responseEnd < first + length) Open(first);
                        int filled = 0;
                        while (filled < length)
                        {
                            int n = BodyRead(bytes.AsMemory(filled, length - filled));
                            if (n == 0) throw new EndOfStreamException("视频分段正文不完整");
                            filled += n; _streamPosition += n;
                        }
                        _cancel.Token.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref _sequentialBlocksRead);
                        StoreHotBlock(first, bytes);
                        EnqueueDiskWrite(first, bytes);
                    }
                }
            }

            if (CanParallel) ScheduleParallelPrefetch(first);
            int from = (int)(_position - first), take = Math.Min(count, bytes.Length - from);
            Buffer.BlockCopy(bytes, from, destination, offset, take); _position += take; return take;
        }
    }

    int BodyRead(Memory<byte> memory)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return _body!.ReadAsync(memory, timeout.Token).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    internal long Seek(long offset)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); _cancel.Token.ThrowIfCancellationRequested();
            if (offset < 0 || Length >= 0 && offset > Length || !_seekable && offset != _position) return -1;
            if (offset != _position)
            {
                long targetBlock = offset / BlockBytes * BlockBytes;
                bool keepBody = _body != null
                    && (offset == _streamPosition
                        || TryGetHotBlock(targetBlock, out _)
                        || (offset > _streamPosition && offset - _streamPosition <= 4 * BlockBytes));
                if (!keepBody && _body != null) CloseBody();
                if (CanParallel && Math.Abs(offset - _position) > 2 * ActiveChunkBytes)
                    CancelDistantLanes(offset);
            }
            return _position = offset;
        }
    }

    internal void Cancel()
    {
        try { _cancel.Cancel(); } catch (ObjectDisposedException) { }
        lock (_hotGate)
        {
            _blockPublished.TrySetResult();
            _blockPublished = NewSignal();
        }
    }

    void CloseBody() { _body?.Dispose(); _body = null; _response?.Dispose(); _response = null; }

    public void Dispose()
    {
        Cancel();
        Task[] pendingLanes;
        Task? writer;
        lock (_hotGate)
        {
            foreach (var lane in _activeChunks.Values) { try { lane.Cts.Cancel(); } catch (ObjectDisposedException) { } }
            pendingLanes = _laneTasks.ToArray();
            _laneTasks.Clear();
            _hotBlocks.Clear();
            _hotOrder.Clear();
        }
        _writeQueue?.Writer.TryComplete();
        writer = _writerTask;
        try { Task.WhenAll(pendingLanes).Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        try { writer?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        lock (_gate)
        {
            if (_disposed) return; _disposed = true; CloseBody();
            try { _lease?.Dispose(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _http.Dispose(); _cancel.Dispose();
        }
    }
}
