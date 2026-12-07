import 'dart:async';
import 'dart:collection';
import 'dart:math' as math;
import 'dart:io' show HttpDate, HttpException, SocketException;
import 'dart:typed_data';
import '../core/models.dart';
import 'byte_cache.dart';
import 'cache_policy.dart';
import 'disc_cache.dart';
import 'disc_stream.dart';

typedef CachedRangeOpen =
    Future<Uint8List> Function(
      int start,
      int end,
      DiscReadCancellation cancellation,
    );

typedef CachedRangeProgress =
    Future<void> Function(
      int start,
      int end,
      DiscReadCancellation cancellation,
      void Function(int start, Uint8List bytes) publish,
    );

class CachedRangeRateLimited implements Exception {
  const CachedRangeRateLimited({
    this.status = 429,
    this.retryAfter = const Duration(seconds: 5),
  });
  final int status;
  final Duration retryAfter;
}

class CachedRangeRejected implements Exception {
  const CachedRangeRejected(this.reason, {this.tailOnly = false});
  final String reason;
  final bool tailOnly;
}

class CachedRangeIncomplete implements Exception {
  const CachedRangeIncomplete();
}

class _InflightLane {
  _InflightLane(
    this.start,
    this.end,
    this.cancel, {
    required this.isTail,
    required this.progressive,
  });
  final int start, end;
  final DiscReadCancellation cancel;
  final bool isTail, progressive;
  late final Future<void> job;
  Completer<void> _progress = Completer<void>();
  bool finished = false;

  Future<void> get progress => _progress.future;

  void notifyProgress() {
    final previous = _progress;
    _progress = Completer<void>();
    previous.complete();
  }
}

/// Demand-driven HTTP reader with adaptive AIMD multi-lane parallel Range
/// prefetch (4 -> 6 -> 8 public, up to 12 on LAN), dynamic chunk sizing,
/// concurrent MP4/MKV head+tail prefetch, 32 MiB hot RAM ring, and non-blocking
/// background disk cache persistence.
class CachedMediaReader {
  CachedMediaReader({
    required this.open,
    required this.cache,
    required this.scope,
    this.openRange,
    this.openRangeProgress,
    this.useProgressiveRange,
    this.allowParallelReadAhead,
    this.preferSequentialReadAhead,
    this.deferParallelUntilSequential,
    this.parallel403TripThreshold,
    this.playbackSpeed,
    this.maxParallelLanes = 4,
    this.lanMaxParallelLanes = 12,
    this.isLan,
    this.deferDiskUntilPlayback = false,
    this.onReadAhead,
  }) : _diskActivated = !deferDiskUntilPlayback,
       _laneLimit = openRange == null
           ? 1
           : math.min(2, maxParallelLanes.clamp(1, 12)),
       _safeCeiling = 12;

  final DiscStreamOpen open;
  final CachedRangeOpen? openRange;
  final CachedRangeProgress? openRangeProgress;
  final bool Function()? useProgressiveRange,
      allowParallelReadAhead,
      preferSequentialReadAhead,
      deferParallelUntilSequential;
  final int Function()? parallel403TripThreshold;
  final double Function()? playbackSpeed;
  final int maxParallelLanes;
  final int lanMaxParallelLanes;
  final bool Function()? isLan;
  final PlaybackByteCache cache;
  final String scope;
  final bool deferDiskUntilPlayback;
  final void Function(String)? onReadAhead;
  bool _diskActivated;
  bool get canPersist => _identity != null;
  bool get _progressive =>
      openRangeProgress != null && useProgressiveRange?.call() == true;
  bool get _preferSequentialReadAhead =>
      _progressive && (preferSequentialReadAhead?.call() ?? true);
  Future<void>? _foregroundWrite;
  static const blockBytes = playbackCacheBlockBytes;
  static const _startupChunkBytes = blockBytes * 4; // 1 MiB
  static const _steadyChunkBytes = blockBytes * 8; // 2 MiB
  static const _highSpeedChunkBytes = blockBytes * 16; // 4 MiB
  static const _tailPrefetchBytes = blockBytes * 4; // 1 MiB
  static const _minParallelTotalBytes = 2 * 1024 * 1024;
  static const _minTailPrefetchTotalBytes = 4 * 1024 * 1024;
  static const _hotRingBlocks = 256; // 64 MiB hot RAM ring
  static const _maxDiskQueueBlocks = 64; // 16 MiB bounded async write queue
  static const _recoveryRangesPerTier = 3;
  static const _parallel403TripCount = 2;
  static const _parallelStallTripCount = 2;
  static const _startupSequentialBlocks = 4; // 1 MiB sequential before WAN parallel
  static const _asyncWarmHotWindowBytes = 24 * 1024 * 1024;

  late final _reader = DiscStreamReader(_open);
  DiscStreamSource? _seed;
  Future<void>? _initializing;
  String? _identity, _validator;
  int total = 0, aheadBytes = 0, cursor = 0, _epoch = 0;
  int _warmedUntil = 0;
  int _laneLimit;
  int _safeCeiling;
  int? _failureCeiling;
  bool _closed = false,
      _warming = false,
      _enabled = false,
      _speculationFailed = false,
      _tailPrefetched = false;
  DiscReadCancellation? _active;
  int? _activeStart;
  Future<DiscRangeBlock>? _activeJob;
  bool _activeSpeculative = false;
  DiscReadCancellation? _activeOwner;
  final _hot = <int, DiscRangeBlock>{};
  final _lanes = <int, _InflightLane>{};
  final _diskQueue = Queue<({String identity, int start, Uint8List bytes})>();
  final _diskQueuedOffsets = <int>{};
  bool _drainingDisk = false;

  // AIMD throughput controller state.
  final _clock = Stopwatch()..start();
  int _lastForegroundFallbackMs = -5000;
  int _busyLanes = 0;
  int _busySinceMicros = 0;
  int _tierMicros = 0;
  int _tierBytes = 0;
  int _tierChunks = 0;
  int _completedChunks = 0;
  double _prevTierBps = 0;
  int _prevTierLanes = 0;
  double _lastMeasuredBps = 0;
  int peakParallelLanes = 1;
  int get currentLaneLimit => _laneLimit;
  bool _steadyReadAhead = false;
  bool _primedSteadyReadAhead = false;
  int? _parallelRetryAtMs;
  int _retryGeneration = 0, _retryLanes = 1, _retryRanges = 0;
  int _url403Waves = 0;
  int _last403WaveMs = -10000;
  int _consecutiveStallRescues = 0;
  int _sequentialBlocksRead = 0;
  bool _parallelPolicyBlocked = false;
  bool _externalStarvedRescue = false;
  String _lastLaneFailure = '无';
  bool get parallelPolicyBlocked => _parallelPolicyBlocked;
  bool get hasActiveOrRecentParallel =>
      !_parallelPolicyBlocked &&
      (_lanes.isNotEmpty || _completedChunks > 0 || peakParallelLanes > 1);

  bool tripParallelPolicy(String reason, {String? notice}) {
    final newlyBlocked = !_parallelPolicyBlocked;
    _parallelPolicyBlocked = true;
    _parallelRetryAtMs = null;
    _lastLaneFailure = reason;
    _cancelAllLanes();
    if (newlyBlocked && notice != null) {
      onReadAhead?.call(notice);
    }
    return newlyBlocked;
  }

  void resetParallelPolicy() {
    _parallelPolicyBlocked = false;
    _externalStarvedRescue = false;
    _url403Waves = 0;
    _last403WaveMs = -10000;
    _consecutiveStallRescues = 0;
    _parallelRetryAtMs = null;
    _failureCeiling = null;
  }

  void notifyNormalSpeedStarvation() {
    if (_closed ||
        _parallelPolicyBlocked ||
        deferParallelUntilSequential?.call() != true ||
        (playbackSpeed?.call() ?? 1) > 1 ||
        _externalStarvedRescue) {
      return;
    }
    _externalStarvedRescue = true;
    // Start conservatively with 1 rescue lane alongside the main sequential
    // stream; single-403 policy still trips permanently if the server rejects it.
    if (_laneLimit > 2) _laneLimit = 2;
    onReadAhead?.call('普通文件 1 倍速缺流，启用受控并发补救（遇 403 即熔断回单流）');
    if (_steadyReadAhead) {
      _scheduleParallelPrefetch(cursor);
    }
  }

  String get foregroundReadAheadState {
    final lane = _findCoveringLane(cursor);
    var ready = 0;
    for (
      var at = cursor;
      at < total && ready < _startupChunkBytes * 4;
      at += blockBytes
    ) {
      final block = _hot[at];
      if (block == null) break;
      ready += block.bytes.length;
    }
    return '预读已启用=$_enabled；渐进读取=$_progressive；'
        '前段连续内存字节（最多 4 MiB）=$ready；'
        '前段有并行请求=${lane != null}；在途并行=${_lanes.length}；'
        '并行档位=$_laneLimit；并行熔断=$_parallelPolicyBlocked；'
        '分段待验证=${_parallelRetryAtMs != null}；'
        '${_parallelRetryAtMs == null ? '' : '验证档=$_retryLanes；'}'
        '最近并行失败=$_lastLaneFailure';
  }

  int get _effectiveCeiling {
    final configured = isLan?.call() == true
        ? math.max(maxParallelLanes, lanMaxParallelLanes)
        : maxParallelLanes;
    var ceiling = math.min(
      configured.clamp(1, 12),
      math.min(_safeCeiling, _failureCeiling ?? 12),
    );
    if (_externalStarvedRescue &&
        deferParallelUntilSequential?.call() == true &&
        (playbackSpeed?.call() ?? 1) <= 1) {
      ceiling = math.min(ceiling, 2);
    }
    return ceiling;
  }

  int get _activeChunkBytes {
    if (_completedChunks < 6) return _startupChunkBytes;
    if (_completedChunks >= 16 &&
        _laneLimit <= 6 &&
        _lastMeasuredBps >= 12 * 1024 * 1024) {
      return _highSpeedChunkBytes;
    }
    return _steadyChunkBytes;
  }

  int get _parallelAheadWindow {
    final desired = _activeChunkBytes * (_laneLimit + 2);
    return desired.clamp(12 * 1024 * 1024, 32 * 1024 * 1024);
  }

  bool get _startupParallelDeferred =>
      deferParallelUntilSequential?.call() == true &&
      (!_steadyReadAhead || _sequentialBlocksRead < _startupSequentialBlocks);

  // Public external 302 cloud-drive links frequently reject concurrent Range
  // connections with HTTP 403 and impose a 20-30s bandwidth throttle even on a
  // single probe. At 1.0x when sequential read-ahead is preferred, stay purely
  // single-stream while playback is healthy so playback never self-inflicts an
  // early 403 throttle; only unlock controlled 1-lane rescue if real 1.0x
  // starvation actually occurs (with single-403 instant trip still active).
  bool get _externalSequentialOnly =>
      deferParallelUntilSequential?.call() == true &&
      (preferSequentialReadAhead?.call() ?? false) &&
      (playbackSpeed?.call() ?? 1) <= 1 &&
      !_externalStarvedRescue;

  bool get _canParallel =>
      openRange != null &&
      !_closed &&
      !_parallelPolicyBlocked &&
      !_startupParallelDeferred &&
      !_externalSequentialOnly &&
      total >= _minParallelTotalBytes &&
      _laneLimit >= 2 &&
      (allowParallelReadAhead?.call() ?? true) &&
      (!_steadyReadAhead ||
          _clock.elapsedMilliseconds >= (_parallelRetryAtMs ?? 0));

  Future<DiscStreamSource> _open(
    String path,
    int start,
    DiscReadCancellation cancellation,
  ) async {
    final seed = _seed;
    if (seed != null && seed.start == start) {
      _seed = null;
      return seed;
    }
    _seed?.close(false);
    _seed = null;
    final response = await open(path, start, cancellation);
    if (total != 0 &&
        (total != response.total || _validator != response.validator)) {
      response.close(false);
      throw const AppFailure('视频文件已发生变化，请重新打开，旧缓存不会混入');
    }
    return response;
  }

  Future<void> initialize(int start, DiscReadCancellation cancellation) =>
      _initializing ??= () async {
        final source = await open(
          '',
          start ~/ blockBytes * blockBytes,
          cancellation,
        );
        if (_closed || cancellation.cancelled) {
          source.close(false);
          cancellation.check();
          throw const AppFailure('播放已退出');
        }
        total = source.total;
        _validator = source.validator;
        _seed = source;
        // The reader now owns this response. A completed HEAD/small local GET
        // must not close the remote stream while the next range consumes it.
        cancellation.abort = null;
        // An unvalidated response must never resurrect another session's bytes.
        if (_reusable(_validator)) {
          _identity = playbackCacheHash([scope, _validator, total]);
        }
        // On LAN, start directly with up to 4 lanes; on public networks stay at
        // 2 lanes initially and let AIMD climb smoothly without triggering 403.
        if (openRange != null && isLan?.call() == true && _laneLimit < 4) {
          _laneLimit = math.min(4, _effectiveCeiling);
        }
        // Concurrently prefetch the final 1 MiB for MP4 moov / MKV Cues probes.
        if (_canParallel &&
            !_tailPrefetched &&
            total >= _minTailPrefetchTotalBytes) {
          _tailPrefetched = true;
          _scheduleTailPrefetch();
        }
      }();

  static bool _reusable(String? validator) {
    if (validator == null || validator.startsWith('W/')) return false;
    if (validator.startsWith('etag:"') ||
        validator.startsWith('"') ||
        validator.startsWith('modified:')) {
      return true;
    }
    try {
      HttpDate.parse(validator);
      return true;
    } catch (_) {
      return false;
    }
  }

  void configureAhead(int bytes) {
    final wasEnabled = _enabled;
    _diskActivated = true;
    aheadBytes = bytes;
    _enabled = true;
    if (!wasEnabled) _speculationFailed = false;
    _warm();
  }

  void enableSteadyReadAhead() {
    if (_steadyReadAhead || _closed) return;
    _steadyReadAhead = true;
    if (_failureCeiling != null) {
      _failureCeiling = null;
      final initialLanes = isLan?.call() == true ? 4 : 2;
      _laneLimit = math.max(
        _laneLimit,
        math.min(initialLanes, _effectiveCeiling),
      );
    }
    _primeSequentialGap();
    _scheduleParallelPrefetch(cursor);
  }

  void _primeSequentialGap() {
    if (!_steadyReadAhead ||
        _primedSteadyReadAhead ||
        _diskActivated ||
        !_progressive ||
        _activeJob != null ||
        _closed ||
        allowParallelReadAhead?.call() == false) {
      return;
    }
    // Bridge the time between the first play request and disk readiness using
    // the current sequential response. Do not open an extra HTTP request.
    final end = math.min(total, cursor + _startupChunkBytes);
    for (var at = cursor; at < end; at += blockBytes) {
      if (_hot.containsKey(at)) continue;
      if (!_reader.canContinueAt(at) || _findCoveringLane(at) != null) return;
      _primedSteadyReadAhead = true;
      unawaited(
        _block(
          at,
          speculative: true,
        ).then<void>((_) {}, onError: (Object _) {}),
      );
      return;
    }
  }

  int get _aheadEnd {
    final limit = cache.limitBytes;
    final capacity = limit < 0
        ? aheadBytes
        : limit ~/ (blockBytes + playbackCacheHeaderBytes) * blockBytes;
    return math.min(total, cursor + math.min(aheadBytes, capacity));
  }

  void suspend() {
    _warmedUntil = 0;
    _enabled = false;
    _steadyReadAhead = false;
    _primedSteadyReadAhead = false;
    _epoch++;
    _active?.cancel();
    _cancelAllLanes();
    _seed?.close(false);
    _seed = null;
    if (_identity != null) cache.release(_identity);
  }

  void stopWarming() {
    _warmedUntil = 0;
    _enabled = false;
    _steadyReadAhead = false;
    _primedSteadyReadAhead = false;
    _epoch++;
    if (_activeSpeculative) _active?.cancel();
    _cancelAllLanes();
    if (_identity != null) cache.release(_identity);
  }

  void _cancelAllLanes() {
    for (final lane in _lanes.values.toList()) {
      lane.cancel.cancel();
    }
    _lanes.clear();
  }

  void _cancelDistantLanes(int target) {
    final window = _parallelAheadWindow;
    for (final entry in _lanes.entries.toList()) {
      final lane = entry.value;
      if (lane.isTail) continue;
      // A new epoch prevents old progressive lanes from publishing.
      // Don't leave the new demand waiting on one of those lanes.
      if (lane.progressive ||
          lane.end < target ||
          lane.start > target + window) {
        lane.cancel.cancel();
        _lanes.remove(entry.key);
      }
    }
  }

  void _storeHot(int start, DiscRangeBlock block) {
    _hot[start] = block;
    while (_hot.length > _hotRingBlocks) {
      int? victim;
      for (final key in _hot.keys) {
        // Keep first 512 KiB (head) and final 1 MiB (tail) for container probes.
        if (key < blockBytes * 2 ||
            (total > 0 && key >= total - _tailPrefetchBytes)) {
          continue;
        }
        // Keep active playback neighborhood in RAM to avoid disk reads + SHA-256.
        if (key >= cursor - 2 * 1024 * 1024 &&
            key <= cursor + 24 * 1024 * 1024) {
          continue;
        }
        victim = key;
        break;
      }
      victim ??= _hot.keys.first;
      _hot.remove(victim);
    }
  }

  void _enqueueDiskSave(int start, Uint8List bytes) {
    final identity = _diskActivated && _enabled ? _identity : null;
    if (identity == null ||
        _closed ||
        !cache.ready ||
        cache.limitBytes == 0 ||
        cache.warning != null ||
        cache.contains(identity, start) ||
        _diskQueuedOffsets.contains(start)) {
      return;
    }
    if (_diskQueue.length >= _maxDiskQueueBlocks) {
      final dropped = _diskQueue.removeFirst();
      _diskQueuedOffsets.remove(dropped.start);
    }
    _diskQueue.add((identity: identity, start: start, bytes: bytes));
    _diskQueuedOffsets.add(start);
    if (!_drainingDisk) unawaited(_drainDiskQueue());
  }

  Future<void> _drainDiskQueue() async {
    if (_drainingDisk) return;
    _drainingDisk = true;
    try {
      while (!_closed && _diskQueue.isNotEmpty) {
        final item = _diskQueue.removeFirst();
        _diskQueuedOffsets.remove(item.start);
        if (cache.warning != null ||
            cache.contains(item.identity, item.start)) {
          continue;
        }
        await _save(item.identity, item.start, item.bytes);
      }
    } finally {
      _drainingDisk = false;
      if (!_closed && _diskQueue.isNotEmpty) {
        unawaited(_drainDiskQueue());
      }
    }
  }

  void _laneBusyBegin() {
    if (_busyLanes++ == 0) _busySinceMicros = _clock.elapsedMicroseconds;
  }

  void _laneBusyEnd(int completedBytes) {
    final now = _clock.elapsedMicroseconds;
    if (completedBytes > 0) {
      _tierBytes += completedBytes;
      _tierChunks++;
      _completedChunks++;
    }
    if (_busyLanes > 0 && --_busyLanes == 0) {
      _tierMicros += now - _busySinceMicros;
    }
    if (completedBytes > 0) _evaluateAdaptiveLanes(now);
  }

  void _evaluateAdaptiveLanes(int nowMicros) {
    if (_tierChunks < 4) return;
    final wallMicros =
        _tierMicros + (_busyLanes > 0 ? (nowMicros - _busySinceMicros) : 0);
    if (wallMicros < 120000) return; // Need >=120ms sample to avoid noise
    final bps = _tierBytes * 1000000.0 / wallMicros;
    _lastMeasuredBps = bps;
    final ceiling = _effectiveCeiling;
    if (_prevTierBps > 0 && _laneLimit > _prevTierLanes) {
      if (bps < _prevTierBps * 1.15) {
        // Marginal gain < 15%: plateau reached; lock at previous optimal tier.
        _safeCeiling = _prevTierLanes;
        _laneLimit = _prevTierLanes;
        _tierBytes = 0;
        _tierMicros = 0;
        _tierChunks = 0;
        return;
      }
    }
    if (_laneLimit < ceiling &&
        (_prevTierBps == 0 || bps >= _prevTierBps * 1.15)) {
      _prevTierBps = bps;
      _prevTierLanes = _laneLimit;
      _laneLimit = math.min(ceiling, _laneLimit + 2);
      _tierBytes = 0;
      _tierMicros = 0;
      _tierChunks = 0;
    } else {
      // Refresh sliding window at current steady tier.
      _tierBytes = 0;
      _tierMicros = 0;
      _tierChunks = 0;
    }
  }

  void _stepDownLanes({bool rateLimited = false}) {
    final next = _laneLimit > 4
        ? 4
        : _laneLimit > 2
        ? 2
        : 1;
    _laneLimit = next;
    _failureCeiling = math.min(_failureCeiling ?? 12, next);
    _tierBytes = 0;
    _tierMicros = 0;
    _tierChunks = 0;
    if (rateLimited && next == 1) {
      _cancelAllLanes();
    }
  }

  void _scheduleTailPrefetch() {
    final rangeOpener = openRange;
    if (rangeOpener == null || _closed || total < _minTailPrefetchTotalBytes) {
      return;
    }
    final tailStart = ((total - _tailPrefetchBytes) ~/ blockBytes) * blockBytes;
    final tailEnd = total - 1;
    if (tailStart <= blockBytes * 4 || _isRangeHot(tailStart, tailEnd)) return;
    _launchLane(tailStart, tailEnd, _epoch, rangeOpener, isTail: true);
  }

  void _scheduleParallelPrefetch(int fromBlock) {
    final rangeOpener = openRange;
    if (rangeOpener == null || !_canParallel) return;
    final retry = _steadyReadAhead && _parallelRetryAtMs != null
        ? _retryGeneration
        : null;
    final chunkBytes = _activeChunkBytes;
    final alignedChunk = fromBlock ~/ chunkBytes * chunkBytes;
    final windowEnd = math.min(total, alignedChunk + _parallelAheadWindow);
    final epoch = _epoch;
    final normalLimit = math.min(_laneLimit, _effectiveCeiling);
    final limit = retry == null
        ? normalLimit
        : math.min(_retryLanes, normalLimit);
    for (
      var chunkStart = alignedChunk + chunkBytes;
      chunkStart < windowEnd && _lanes.length < limit;
      chunkStart += chunkBytes
    ) {
      final chunkEnd = math.min(total - 1, chunkStart + chunkBytes - 1);
      if (_hasOverlappingLane(chunkStart, chunkEnd)) continue;
      if (_isRangeHot(chunkStart, chunkEnd)) continue;
      _launchLane(chunkStart, chunkEnd, epoch, rangeOpener, retry: retry);
    }
  }

  bool _hasOverlappingLane(int start, int end) {
    for (final lane in _lanes.values) {
      if (start <= lane.end && end >= lane.start) return true;
    }
    return false;
  }

  _InflightLane? _findCoveringLane(int blockStart) {
    for (final lane in _lanes.values) {
      if (blockStart >= lane.start && blockStart <= lane.end) return lane;
    }
    return null;
  }

  void _launchLane(
    int chunkStart,
    int chunkEnd,
    int epoch,
    CachedRangeOpen rangeOpener, {
    bool isTail = false,
    int? retry,
  }) {
    final cancel = DiscReadCancellation();
    final progressive = !isTail && _progressive ? openRangeProgress : null;
    final lane = _InflightLane(
      chunkStart,
      chunkEnd,
      cancel,
      isTail: isTail,
      progressive: progressive != null,
    );
    _lanes[chunkStart] = lane;
    lane.job = () async {
      _laneBusyBegin();
      var received = 0;
      var completed = false;
      void publish(int start, Uint8List bytes) {
        if (_closed || cancel.cancelled || (!isTail && epoch != _epoch)) return;
        received += bytes.length;
        _storeHot(start, DiscRangeBlock(start, total, bytes));
        _enqueueDiskSave(start, bytes);
        lane.notifyProgress();
      }

      try {
        if (progressive != null) {
          await progressive(chunkStart, chunkEnd, cancel, publish);
        } else {
          final bytes = await rangeOpener(chunkStart, chunkEnd, cancel);
          for (var off = 0; off < bytes.length; off += blockBytes) {
            final length = math.min(blockBytes, bytes.length - off);
            publish(
              chunkStart + off,
              Uint8List.fromList(
                Uint8List.sublistView(bytes, off, off + length),
              ),
            );
          }
        }
        completed = !cancel.cancelled && epoch == _epoch;
        if (completed && received > 0) {
          _consecutiveStallRescues = 0;
        }
        if (retry != null && completed) {
          if (received != chunkEnd - chunkStart + 1) {
            throw const CachedRangeIncomplete();
          }
          if (retry == _retryGeneration && _steadyReadAhead) {
            _recordSuccessfulRetry();
          }
        }
      } catch (error) {
        final current = !_closed && !cancel.cancelled;
        final rateLimited = error is CachedRangeRateLimited;
        if (current && (isTail || epoch == _epoch)) {
          _recordLaneFailure(error, isTail: isTail, isRetry: retry != null);
        }
        // Keep the existing startup guard. Steady playback only backs off
        // optional requests; it never reduces the configured lane tier.
        if (!_steadyReadAhead && (current || rateLimited)) {
          _stepDownLanes(rateLimited: rateLimited);
        }
      } finally {
        lane.finished = true;
        lane.notifyProgress();
        _laneBusyEnd(
          isTail || retry != null || (_steadyReadAhead && !completed)
              ? 0
              : received,
        );
        if (identical(_lanes[chunkStart], lane)) {
          _lanes.remove(chunkStart);
        }
        if (!_closed &&
            !isTail &&
            !cancel.cancelled &&
            epoch == _epoch &&
            _canParallel) {
          _scheduleParallelPrefetch(cursor);
        }
      }
    }();
    final activeCount = _lanes.length + (_activeJob != null ? 1 : 0);
    if (activeCount > peakParallelLanes) peakParallelLanes = activeCount;
  }

  void _recordLaneFailure(
    Object error, {
    required bool isTail,
    bool isRetry = false,
  }) {
    final String reason;
    var retryAfter = const Duration(seconds: 5);
    if (error is CachedRangeRateLimited) {
      if (error.status == 403) {
        final nowMs = _clock.elapsedMilliseconds;
        if (isRetry || _url403Waves == 0 || nowMs - _last403WaveMs >= 500) {
          _url403Waves++;
          _last403WaveMs = nowMs;
        }
        final tripCount = (parallel403TripThreshold?.call() ?? _parallel403TripCount)
            .clamp(1, 10);
        if (_url403Waves >= tripCount) {
          final newlyBlocked = !_parallelPolicyBlocked;
          _parallelPolicyBlocked = true;
          _parallelRetryAtMs = null;
          _lastLaneFailure = '${isTail ? '片尾' : '前向'} HTTP 403（已熔断并行）';
          _cancelAllLanes();
          if (newlyBlocked) {
            onReadAhead?.call(
              tripCount <= 1
                  ? '外部直链前向分段返回 HTTP 403，已立即熔断并行预读，改用顺序单流供数'
                  : '前向分段多次返回 HTTP 403，本条直链已熔断并行预读，改用顺序单流供数',
            );
          }
          return;
        }
        reason = 'HTTP 403（退避冷静）';
        retryAfter = Duration(
          milliseconds: math.max(1000, error.retryAfter.inMilliseconds),
        );
        _cancelAllLanes();
        _lastLaneFailure = '${isTail ? '片尾' : '前向'} $reason';
        _delayParallelRetry(retryAfter);
        return;
      }
      reason = 'HTTP ${error.status}';
      // Even a zero Retry-After must not spin on the same rejected range.
      retryAfter = Duration(
        milliseconds: math.max(1000, error.retryAfter.inMilliseconds),
      );
    } else if (error is CachedRangeRejected) {
      reason = error.reason;
      if (isTail && error.tailOnly) retryAfter = Duration.zero;
    } else if (error is TimeoutException ||
        error is HttpException ||
        error is SocketException ||
        error is CachedRangeIncomplete) {
      reason = '响应或正文中断';
    } else {
      reason = '分段请求失败';
    }
    _lastLaneFailure = '${isTail ? '片尾' : '前向'} $reason';
    _delayParallelRetry(retryAfter);
  }

  void _delayParallelRetry(Duration delay) {
    _retryGeneration++;
    _retryLanes = 1;
    _retryRanges = 0;
    _parallelRetryAtMs = math.max(
      _parallelRetryAtMs ?? 0,
      _clock.elapsedMilliseconds + delay.inMilliseconds,
    );
  }

  void _recordSuccessfulRetry() {
    if (_parallelRetryAtMs == null || ++_retryRanges < _recoveryRangesPerTier) {
      return;
    }
    _retryRanges = 0;
    if (_retryLanes < math.min(_laneLimit, _effectiveCeiling)) {
      _retryLanes++;
    } else {
      _parallelRetryAtMs = null;
      onReadAhead?.call('前向分段验证成功，恢复并行预读');
    }
  }

  bool _isRangeHot(int start, int endInclusive) {
    for (var b = start; b <= endInclusive; b += blockBytes) {
      if (!_hot.containsKey(b)) return false;
    }
    return true;
  }

  Future<DiscRangeBlock> _block(
    int start, {
    bool speculative = false,
    DiscReadCancellation? owner,
  }) async {
    if (_closed) throw const AppFailure('播放已退出');
    final identity = _diskActivated ? _identity : null;
    if (_hot[start] case final hit?) {
      if (!deferDiskUntilPlayback &&
          speculative &&
          identity != null &&
          !cache.contains(identity, start)) {
        await _save(identity, start, hit.bytes);
      }
      return hit;
    }
    final size = math.min(blockBytes, total - start);
    if (identity != null &&
        (!deferDiskUntilPlayback || cache.contains(identity, start))) {
      final bytes = await cache.read(identity, start, size);
      if (bytes != null) {
        _seed?.close(false);
        _seed = null;
        final cachedBlock = DiscRangeBlock(start, total, bytes);
        _storeHot(start, cachedBlock);
        return cachedBlock;
      }
    }
    // If any parallel prefetch lane is already fetching a range covering this
    // block, await it instead of opening a duplicate HTTP stream.
    if (_findCoveringLane(start) case final lane?) {
      if (lane.progressive) {
        while (!lane.finished &&
            !lane.cancel.cancelled &&
            !_hot.containsKey(start)) {
          final waits = [lane.progress, lane.cancel.whenCancelled];
          if (owner != null) waits.add(owner.whenCancelled);
          final progress = Future.any(waits);
          final stalled =
              owner != null && (_enabled || _steadyReadAhead) && _progressive
              ? await progress
                    .then((_) => false)
                    .timeout(
                      const Duration(milliseconds: 500),
                      onTimeout: () => true,
                    )
              : await progress.then((_) => false);
          owner?.check();
          if (_closed) throw const AppFailure('播放已退出');
          if (stalled &&
              (_enabled || _steadyReadAhead) &&
              !lane.finished &&
              !lane.cancel.cancelled &&
              !_hot.containsKey(start)) {
            if (identical(_lanes[lane.start], lane)) _lanes.remove(lane.start);
            lane.cancel.cancel();
            if (_steadyReadAhead) {
              if (++_consecutiveStallRescues >= _parallelStallTripCount) {
                final newlyBlocked = !_parallelPolicyBlocked;
                _parallelPolicyBlocked = true;
                _parallelRetryAtMs = null;
                _lastLaneFailure = '前向 正文连续停滞（已熔断并行）';
                _cancelAllLanes();
                if (newlyBlocked) {
                  onReadAhead?.call('前向并行分块连续停滞，本条直链已熔断并行预读，改用顺序单流供数');
                }
              } else {
                _lastLaneFailure = '前向 正文停止推进';
                _delayParallelRetry(const Duration(seconds: 5));
              }
            }
            final now = _clock.elapsedMilliseconds;
            if (now - _lastForegroundFallbackMs >= 5000) {
              _lastForegroundFallbackMs = now;
              onReadAhead?.call(
                '正在等待读取的分块 0.5 秒未推进，改用顺序读取；'
                '其余在途分段=${_lanes.length}',
              );
            }
            break;
          }
        }
      } else {
        await lane.job;
      }
      owner?.check();
      if (_hot[start] case final hit?) {
        if (!speculative &&
            identity != null &&
            _enabled &&
            !cache.contains(identity, start)) {
          _enqueueDiskSave(start, hit.bytes);
        }
        return hit;
      }
    }
    if (_activeStart == start &&
        _activeJob != null &&
        _active?.cancelled == false) {
      if (!speculative) _activeSpeculative = false;
      if (owner != null) {
        _activeOwner = owner;
        final joined = _activeJob;
        owner.abort = () {
          if (identical(_activeOwner, owner) && identical(_activeJob, joined)) {
            _active?.cancel();
          }
        };
      }
      return _activeJob!;
    }
    if (_activeJob != null) {
      // Only cancel an in-flight speculative pull if it is far from the newly
      // demanded offset; never tear down an adjacent live stream unnecessarily.
      if (!speculative &&
          _activeSpeculative &&
          (_activeStart == null ||
              (_activeStart! - start).abs() > blockBytes * 2)) {
        _active?.cancel();
      }
      try {
        await _activeJob;
      } catch (_) {}
      return _block(start, speculative: speculative, owner: owner);
    }
    final cancellation = DiscReadCancellation();
    _active = cancellation;
    _activeSpeculative = speculative;
    _activeStart = start;
    final job = _activeJob = () async {
      final result = await _reader.read('', start, size, cancellation);
      cancellation.check();
      if (!_closed) {
        _sequentialBlocksRead++;
        _storeHot(start, result);
        if (identity != null) {
          if (!deferDiskUntilPlayback) {
            await _save(identity, start, result.bytes);
          } else if (!speculative && _enabled) {
            _enqueueDiskSave(start, result.bytes);
          }
        }
      }
      return result;
    }();
    _activeOwner = owner;
    owner?.abort = () {
      if (identical(_activeOwner, owner) && identical(_activeJob, job)) {
        cancellation.cancel();
      }
    };
    try {
      return await job;
    } finally {
      owner?.abort = null;
      if (identical(_activeJob, job)) {
        _activeJob = null;
        _active = null;
        _activeStart = null;
      }
    }
  }

  Future<void> _save(String identity, int start, Uint8List bytes) async {
    try {
      await cache.write(identity, start, bytes);
    } catch (_) {
      cache.warning = '播放缓存暂不可写，继续直接播放';
    }
  }

  Future<Uint8List> read(
    int start,
    int length,
    DiscReadCancellation cancellation,
  ) async {
    cancellation.check();
    await initialize(start, cancellation);
    cancellation.check();
    if (start < 0 || start >= total || length <= 0) {
      throw const AppFailure('视频读取范围无效');
    }
    final first = start ~/ blockBytes * blockBytes;
    // A far-away index read/seek cancels old speculation immediately.
    if ((first - cursor).abs() > blockBytes * 4) {
      _epoch++;
      _warmedUntil = first;
      _speculationFailed = false;
      if (_activeSpeculative) _active?.cancel();
      if (_preferSequentialReadAhead) {
        _cancelAllLanes();
      } else {
        _cancelDistantLanes(first);
      }
    }
    cursor = first;
    _scheduleParallelPrefetch(first);
    final out = BytesBuilder(copy: false);
    var at = start, left = math.min(length, total - start);
    while (left > 0) {
      cancellation.check();
      final aligned = at ~/ blockBytes * blockBytes;
      final block = await _block(aligned, owner: cancellation);
      cancellation.check();
      final from = at - aligned,
          take = math.min(left, block.bytes.length - from);
      out.add(Uint8List.sublistView(block.bytes, from, from + take));
      at += take;
      left -= take;
    }
    cursor = at ~/ blockBytes * blockBytes;
    _primeSequentialGap();
    _scheduleParallelPrefetch(cursor);
    _protect();
    _warm();
    return out.takeBytes();
  }

  void _protect() {
    final identity = _identity;
    if (identity == null || !_enabled) return;
    cache.protectRange(identity, cursor, _aheadEnd);
  }

  void _warm() {
    if (_warming ||
        !_enabled ||
        !cache.ready ||
        cache.limitBytes == 0 ||
        _closed ||
        _identity == null ||
        _speculationFailed ||
        aheadBytes <= 0 ||
        total <= 0) {
      return;
    }
    _warming = true;
    final epoch = _epoch;
    unawaited(() async {
      try {
        var at = math.max(cursor, _warmedUntil), cachedBlocks = 0;
        _protect();
        while (!_closed && _enabled && epoch == _epoch && at < _aheadEnd) {
          if (at < cursor) at = cursor;
          final aheadDistance = at - cursor;
          if (!cache.contains(_identity!, at)) {
            // When parallel prefetch lanes are active, let them own the
            // hot window instead of competing on the primary single stream.
            // At 2× and above, fill the first missing block before deferring
            // to the parallel window, which starts at the next chunk. _block
            // joins a covering in-flight lane when one already exists.
            final fillFront = _progressive && (playbackSpeed?.call() ?? 1) >= 2;
            if (!fillFront &&
                !_preferSequentialReadAhead &&
                _canParallel &&
                (!_steadyReadAhead || _parallelRetryAtMs == null) &&
                _hot[at] == null &&
                aheadDistance < _parallelAheadWindow) {
              await Future<void>.delayed(const Duration(milliseconds: 25));
              continue;
            }
            final block = _hot[at] ?? await _block(at, speculative: true);
            if (_closed || !_enabled || epoch != _epoch) break;
            if (deferDiskUntilPlayback && !cache.contains(_identity!, at)) {
              if (aheadDistance < _asyncWarmHotWindowBytes &&
                  _diskQueue.length < _maxDiskQueueBlocks - 4) {
                // Keep the sequential socket pumping into the 64 MiB hot RAM ring
                // without pausing on synchronous SHA-256 + disk writes.
                _enqueueDiskSave(at, block.bytes);
              } else {
                await _save(_identity!, at, block.bytes);
              }
            }
            cachedBlocks = 0;
          } else if (++cachedBlocks == 64) {
            // Network and disk reads already yield. Only a scan of cached
            // offsets needs to give the event loop an opportunity to run.
            cachedBlocks = 0;
            await Future<void>.delayed(Duration.zero);
          }
          final tracked =
              cache.contains(_identity!, at) ||
              _diskQueuedOffsets.contains(at) ||
              _hot.containsKey(at);
          if (cache.warning != null || !tracked) break;
          at += blockBytes;
          if (epoch == _epoch) _warmedUntil = at;
        }
      } catch (_) {
        if (epoch == _epoch && !_closed) _speculationFailed = true;
      } finally {
        _warming = false;
        // A newer cursor owns the next job. Never retry a failed HTTP request.
        if (epoch != _epoch && !_closed) _warm();
      }
    }());
  }

  Future<void> close() async {
    _closed = true;
    suspend();
    _diskQueue.clear();
    _diskQueuedOffsets.clear();
    await _reader.close();
    await _foregroundWrite;
    if (_identity != null) cache.release(_identity);
  }
}
