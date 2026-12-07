import 'dart:async';
import 'dart:io' show HttpException, SocketException;
import 'dart:typed_data';
import '../core/models.dart';
import 'disc_cache.dart';
import 'disc_stream.dart';

typedef DiscPartOpen =
    Future<DiscStreamSource> Function(
      String path,
      int start,
      int end,
      DiscStreamIdentity identity,
      DiscReadCancellation cancellation,
    );

/// At 2x/3x, preserve the current response while warming the adjacent range.
/// After handoff, recycle consumed pages and refill free network slots even
/// while earlier ranges are still being consumed. Two responses and the same
/// bounded byte budget; unqualified sources keep their continuous reader.
class DiscSpeedReader {
  DiscSpeedReader(
    DiscStreamOpen open,
    this.openPart, {
    required this.partBytes,
    this.maxParallelLanes = 2,
    this.maxBodyResumes = 1,
    this.frontStallTimeout = const Duration(milliseconds: 2000),
    this.frontStallMinOutOfOrderBytes = 8 * 1024 * 1024,
    this.frontStallMaxBps = 1536 * 1024,
    this.onDiagnostic,
    this.onNormalWarmupMissed,
    void Function()? onResume,
  }) : assert(
         partBytes >= DiscRangeCache.blockBytes &&
             partBytes % DiscRangeCache.blockBytes == 0,
       ),
       _laneLimit = 2,
       _laneCeiling = maxParallelLanes.clamp(2, 12) {
    _single = DiscStreamReader(
      (path, start, cancel) async {
        final source = await open(path, start, cancel);
        final expected = _continuation;
        if (expected != null && !expected.matches(source.identity)) {
          source.close(false);
          throw const DiscIdentityFailure();
        }
        return source;
      },
      onResume: onResume,
      metrics: metrics,
      maxBodyResumes: maxBodyResumes,
    );
  }
  final DiscPartOpen openPart;
  final int partBytes;
  final int maxParallelLanes;
  final int maxBodyResumes;
  final Duration frontStallTimeout;
  final int frontStallMinOutOfOrderBytes;
  final int frontStallMaxBps;
  final void Function(String)? onDiagnostic;
  final void Function()? onNormalWarmupMissed;
  int _laneLimit;
  int _laneCeiling;
  int _laneGeneration = 0;
  late final DiscStreamReader _single;
  final metrics = DiscReadMetrics();
  Future<void> _tail = Future.value();
  final _parts = <_Part>[];
  DiscStreamIdentity? _continuation;
  String? _path;
  int? _next, _singleEnd;
  double _speed = 1;
  bool _normalRecovery = false, _normalTrialStarted = false;
  int _normalWarmupFailures = 0;
  bool _opening = false, _openingTrialStarted = false;
  bool _normalHandoff = false, _normalReviewed = false;
  bool _normalRejected = false, _normalSample = false;
  bool _closed = false, _disabled = false, _reportedUnqualified = false;
  bool _retiring = false;
  int _allocated = 0;
  int _spaceWaiters = 0, _spaceWaitMicros = 0;
  Stopwatch? _frontWait;
  Completer<void> _space = Completer<void>();
  Object? _failure;
  int _partOpens = 0, _partReads = 0, peakResponses = 0, peakPartBytes = 0;
  static const _leadSampleBytes = 1024 * 1024;
  int _singleBytes = 0, _singleMicros = 0;
  int _sampleBytes = 0, _sampleMicros = 0, _openingLeadBytes = _leadSampleBytes;
  int _trialBytes = 0, _trialMicros = 0, _busy = 0, _busySince = 0;
  final _clock = Stopwatch()..start();
  bool _reviewed = false, _longSteadyRanges = false;
  bool _guardSteadyTwoTimesHandoff = false;
  int _highSpeedWarmupMisses = 0, _highSpeedWarmupRetryAtMs = 0;
  int _lastFrontRescueMs = -5000;

  bool get normalGainProven => _normalReviewed && !_normalRejected && !_disabled;

  int get openedResponses => _single.openedResponses + _partOpens;
  int get reusedBlocks => _single.reusedBlocks + _partReads;
  int get activeResponses =>
      (_single.hasOpenSource ? 1 : 0) + _parts.where((p) => p.active).length;
  int get retainedBytes => _allocated;
  bool get hasParts => _parts.isNotEmpty || _singleEnd != null;

  Future<void> retire() async {
    await _tail;
    await _retireParts();
    await _single.retire();
    _path = null;
    _next = null;
    _continuation = null;
  }

  // Request length and storage budget serve different purposes. A slow 32 MiB
  // response can pin the next playback bytes while the fast lane fills all
  // available storage with later ranges. Keep the existing two-lane byte
  // budget, but schedule smaller, page-aligned pieces (4/8 MiB in production).
  int get rangeBytes =>
      (partBytes ~/ (4 * DiscRangeCache.blockBytes) * DiscRangeCache.blockBytes)
          .clamp(DiscRangeCache.blockBytes, 2 * DiscRangeCache.blockBytes);
  bool get _useLongSteadyRanges =>
      !_opening &&
      !_normalRecovery &&
      _laneLimit == 2 &&
      _longSteadyRanges &&
      partBytes >= 3 * DiscRangeCache.blockBytes;
  int get _steadyRangeBytes =>
      _useLongSteadyRanges ? 2 * DiscRangeCache.blockBytes : rangeBytes;

  int get contiguousReadyBytes {
    if (_singleEnd != null) {
      return 0; // Continuous-to-ranged handoff is pending.
    }
    var ready = 0;
    for (final part in _parts) {
      ready += part.received - part.consumed;
      if (part.received < part.end - part.start) break;
    }
    return ready;
  }

  int get outOfOrderReadyBytes =>
      _parts.fold<int>(0, (sum, part) => sum + part.received - part.consumed) -
      contiguousReadyBytes;

  String get deliveryHealth =>
      '稳态分段请求=${_steadyRangeBytes ~/ 1048576} MiB；'
      '连续已收=${(contiguousReadyBytes / 1048576).toStringAsFixed(2)} MiB；'
      '后段已收=${(outOfOrderReadyBytes / 1048576).toStringAsFixed(2)} MiB；'
      '本次等前段=${_frontWait?.elapsedMilliseconds ?? 0} ms；'
      '满页等待者=$_spaceWaiters；满页等待累计=${(_spaceWaitMicros / 1000000).toStringAsFixed(2)} 秒；'
      '单路比较样本=${(_singleBytes / 1048576).toStringAsFixed(2)} MiB/${_singleMicros ~/ 1000} ms；'
      '流水比较样本=${(_trialBytes / 1048576).toStringAsFixed(2)} MiB；已核对收益=${_normalHandoff ? _normalReviewed : _reviewed}';
  String get mode => _disabled
      ? '单路（预读已退回）'
      : _parts.isNotEmpty
      ? '流水双路'
      : '连续单路';

  void setSpeed(double speed, {bool recovery = false, bool opening = false}) {
    if (!speed.isFinite || speed <= 0) return;
    _speed = speed;
    _normalRecovery = recovery;
    _opening = opening;
    _pumpParts();
  }

  void _wakeSpace() {
    _space.complete();
    _space = Completer<void>();
  }

  Future<Uint8List> _page(_Part part, int length) async {
    while (true) {
      part.cancellation.check();
      if (_closed) throw const AppFailure('原盘读取已取消');
      // A later range must not occupy the page needed to finish an earlier
      // active range. Otherwise a full forward buffer can deadlock delivery.
      final reserved =
          _parts
              .takeWhile((p) => p != part)
              .where(
                (p) =>
                    p.active &&
                    p._pages.isEmpty &&
                    p.received < p.end - p.start,
              )
              .length *
          DiscRangeCache.blockBytes;
      if (_allocated + length + reserved <= 2 * partBytes) {
        _allocated += length;
        _samplePeak();
        return Uint8List(length);
      }
      final wait = Stopwatch()..start();
      _spaceWaiters++;
      try {
        await _space.future;
      } finally {
        _spaceWaiters--;
        _spaceWaitMicros += wait.elapsedMicroseconds;
      }
    }
  }

  void _pumpParts() {
    if (_closed ||
        _retiring ||
        _disabled ||
        (_normalRecovery && _normalRejected) ||
        _speed < 2 ||
        _singleEnd != null ||
        _parts.isEmpty ||
        _parts.any((p) => p.error != null)) {
      return;
    }
    // Network completion, rather than consumption of a whole range, frees a
    // lane. Only open work for which at least one page can be retained.
    while (activeResponses < _laneLimit &&
        _parts.last.end < _continuation!.total &&
        _allocated + (activeResponses + 1) * DiscRangeCache.blockBytes <=
            2 * partBytes) {
      final front = _parts.first;
      // Preserve bytes already ahead, but don't open another speculative
      // request while the current range is the gap holding them back.
      if (_useLongSteadyRanges &&
          front.active &&
          front.received == front.consumed &&
          front.received < front.end - front.start &&
          _parts.skip(1).any((part) => part.received > part.consumed)) {
        return;
      }
      _startPart(_parts.last.end);
    }
  }

  Future<DiscRangeBlock> read(
    String path,
    int start,
    int length,
    DiscReadCancellation cancellation, {
    DiscReadProgress? onProgress,
    Uint8List? destination,
  }) {
    final result = _tail.then(
      (_) => _read(path, start, length, cancellation, onProgress, destination),
    );
    _tail = result.then<void>((_) {}, onError: (Object _) {});
    return result;
  }

  void _samplePeak() {
    if (activeResponses > peakResponses) peakResponses = activeResponses;
    if (retainedBytes > peakPartBytes) peakPartBytes = retainedBytes;
    assert(activeResponses <= maxParallelLanes);
    assert(retainedBytes <= 2 * partBytes);
  }

  void _networkBegin() {
    if (_busy++ == 0) _busySince = _clock.elapsedMicroseconds;
  }

  void _networkEnd() {
    if (--_busy == 0) _trialMicros += _clock.elapsedMicroseconds - _busySince;
  }

  void _disable(String reason, {bool forceSingle = false}) {
    _longSteadyRanges = false;
    if (!forceSingle && _laneLimit > 4) {
      _laneGeneration++;
      _laneLimit = 4;
      _laneCeiling = 4;
      onDiagnostic?.call('并发预读自动降档至 4 路：$reason；继续稳定供数');
      return;
    }
    if (!forceSingle && _laneLimit > 2) {
      _laneGeneration++;
      _laneLimit = 2;
      _laneCeiling = 2;
      onDiagnostic?.call('并发预读自动降档至 2 路：$reason；继续稳定供数');
      return;
    }
    if (_disabled) return;
    _laneGeneration++;
    _disabled = true;
    _laneLimit = 2;
    _laneCeiling = 2;
    onDiagnostic?.call('倍速预读退回单路：$reason；已读数据继续使用，本次播放不反复尝试');
  }

  void _onRateLimited(_Part part, DiscParallelRateLimitFailure error) {
    // Several requests from one wider window can fail after it has already
    // been narrowed. Still keep the part error for the ordered reader.
    if (part.laneGeneration != _laneGeneration) return;
    _disable('并行预读触发限流 HTTP ${error.statusCode}');
  }

  void _reviewGain() {
    // Compare actual active read time, excluding time sitting on a full cache.
    // Review once, after four bounded parts; never confuse the queued cache
    // jobs with network connections.
    final reviewUnit = partBytes > 8 * 1024 * 1024
        ? 8 * 1024 * 1024
        : partBytes;
    if ((_normalHandoff ? !_normalRecovery || _normalReviewed : _reviewed) ||
        _trialBytes < 4 * reviewUnit ||
        _singleBytes < 8 * 1024 * 1024 ||
        _singleMicros < 250000) {
      return;
    }
    if (_normalHandoff) {
      _normalReviewed = true;
    } else {
      _reviewed = true;
    }
    final micros =
        _trialMicros +
        (_busy == 0 ? 0 : _clock.elapsedMicroseconds - _busySince);
    if (micros > 0) {
      onDiagnostic?.call(
        '倍速读取核对：单路有效读取=${(_singleBytes / _singleMicros * 1000000 / 1048576).toStringAsFixed(2)} MiB/s；'
        '流水有效读取=${(_trialBytes / micros * 1000000 / 1048576).toStringAsFixed(2)} MiB/s；'
        '含响应头等待，不含缓存满等待；非线路测速',
      );
    }
    if (micros > 0 &&
        _trialBytes / micros < _singleBytes / _singleMicros * 1.1) {
      if (_normalHandoff) {
        _normalRejected = true;
        onDiagnostic?.call('原盘供数恢复没有达到单路读取的 1.1 倍，已收数据用完后回到单路');
      } else {
        _disable('读取吞吐未达到单路的 1.1 倍');
      }
      return;
    }
    // A proven two-lane steady read can pay the Range header cost less often.
    // Keep the original active-lane and retained-page limits.
    _longSteadyRanges =
        !_opening &&
        !_normalHandoff &&
        micros > 0 &&
        _trialBytes / micros >= _singleBytes / _singleMicros * 1.1;
    if (!_opening &&
        !_normalHandoff &&
        micros > 0 &&
        _laneLimit < _laneCeiling &&
        _trialBytes / micros >= _singleBytes / _singleMicros * 1.35) {
      final next = (_laneLimit + 2).clamp(2, _laneCeiling);
      if (next > _laneLimit) {
        _laneGeneration++;
        _laneLimit = next;
        // Allow one more adaptive climb review after widening lanes.
        _singleBytes = _trialBytes;
        _singleMicros = micros;
        _trialBytes = 0;
        _trialMicros = 0;
        if (_normalHandoff) {
          _normalReviewed = false;
        } else {
          _reviewed = false;
        }
        onDiagnostic?.call('原盘并发吞吐显著提升，自动爬坡至 $_laneLimit 路');
        _pumpParts();
      }
    }
  }

  void _startPart(int start, {bool warm = false, int warmReadBytes = 0}) {
    if (_closed) return;
    final identity = _continuation!;
    if (start >= identity.total) return;
    // During opening the old response can burst through a short overlap
    // before the adjacent response produces data. Give that trial a longer
    // byte range, and keep the original response until a full block is ready.
    // After handoff, also amortize response latency across a longer range.
    // _page still caps the retained bytes independently of range length.
    final pageBytes = DiscRangeCache.blockBytes;
    final guardedLeadBytes = warmReadBytes + _leadSampleBytes;
    // A guarded handoff must be able to hold the next read plus its lead.
    // Round to a page and stay within the existing per-lane budget.
    final warmRangeBytes = _guardSteadyTwoTimesHandoff
        ? ((guardedLeadBytes + pageBytes - 1) ~/ pageBytes * pageBytes)
              .clamp(rangeBytes, partBytes)
        : rangeBytes;
    final length = _normalRecovery && (warm ? _opening : _normalHandoff)
        ? 16 * 1024 * 1024
        : warm
        ? warmRangeBytes
        : _steadyRangeBytes;
    final end = (start + length).clamp(start, identity.total);
    final part = _Part(this, _path!, start, end, identity, _laneGeneration);
    _parts.add(part);
    _samplePeak();
    part.begin();
  }

  Future<void> _retireParts() async {
    final hadLongSteadyRanges = _longSteadyRanges && _laneLimit == 2;
    _retiring = true;
    final parts = _parts.toList();
    for (final part in parts) {
      part.cancel();
    }
    await Future.wait(parts.map((p) => p.done));
    for (final part in parts) {
      part.releasePages();
    }
    _parts.clear();
    _singleEnd = null;
    _normalHandoff = false;
    _guardSteadyTwoTimesHandoff = false;
    _longSteadyRanges = false;
    if (hadLongSteadyRanges) {
      // A new read position starts with short requests and can earn longer
      // ranges again using only measurements from the new position.
      _reviewed = false;
      _singleBytes = _singleMicros = 0;
      _trialBytes = _trialMicros = 0;
    }
    _retiring = false;
  }

  bool _canRescueFront(_Part part) =>
      !_closed &&
      !_disabled &&
      _singleEnd == null &&
      _parts.length >= 2 &&
      identical(_parts.first, part) &&
      part.active &&
      part.rescueGeneration < 2 &&
      part.received < part.end - part.start &&
      outOfOrderReadyBytes >= frontStallMinOutOfOrderBytes &&
      _clock.elapsedMilliseconds - _lastFrontRescueMs >=
          frontStallTimeout.inMilliseconds;

  void _wakeFrontForStallCheck(_Part sender) {
    if (_parts.length >= 2 &&
        !identical(_parts.first, sender) &&
        _canRescueFront(_parts.first)) {
      _parts.first._pulse();
    }
  }

  int _handoffBytes(int length) {
    if (!_normalRecovery) return rangeBytes;
    final maxLead = partBytes > 16 * 1024 * 1024 ? 16 * 1024 * 1024 : partBytes;
    if (_opening) {
      // Match recent opening throughput (~1s lead, down to 1 MiB on slow links)
      // so a ready adjacent lane does not wait behind a long slow prefix;
      // canExtend still lets fast bursts continue until Range headers arrive.
      final overlap = _openingLeadBytes.clamp(_leadSampleBytes, maxLead);
      return ((overlap + length - 1) ~/ length) * length;
    }
    // When 2-lane gain was already proven on this source (e.g. before an
    // internal HDR refill seek), hand off promptly using a short prefix rather
    // than stalling behind 8 MiB on a slow single connection.
    final minLead = normalGainProven
        ? rangeBytes
        : partBytes >= 8 * 1024 * 1024
        ? 8 * 1024 * 1024
        : rangeBytes;
    final overlap = _openingLeadBytes.clamp(minLead, maxLead);
    return ((overlap + length - 1) ~/ length) * length;
  }

  Future<DiscRangeBlock> _read(
    String path,
    int start,
    int length,
    DiscReadCancellation cancellation,
    DiscReadProgress? onProgress,
    Uint8List? destination,
  ) async {
    cancellation.check();
    if (_closed) throw const AppFailure('原盘读取已取消');
    if (_failure != null) throw _failure!;
    try {
      final sequential = path == _path && start == _next;
      if (!sequential) {
        await _retireParts();
        // Retire even when normal's next position differs, before any new part.
        await _single.retire();
        _continuation = null;
        _sampleBytes = _sampleMicros = 0;
        _openingLeadBytes = _leadSampleBytes;
      }
      _path = path;
      if (sequential &&
          _parts.isEmpty &&
          _speed >= 2 &&
          !_disabled &&
          (_speed != 2 ||
              _opening ||
              _normalRecovery ||
              _highSpeedWarmupMisses < 2 &&
                  _clock.elapsedMilliseconds >= _highSpeedWarmupRetryAtMs) &&
          (!_normalRecovery ||
              normalGainProven ||
              (_opening ? !_openingTrialStarted : !_normalTrialStarted))) {
        final identity = _single.identity;
        final handoffBytes = _handoffBytes(length);
        if (identity != null && start + handoffBytes < identity.total) {
          _continuation = identity;
          if (_normalSample || _normalRecovery) {
            // This transition has no active part. Do not carry a normal-speed
            // recovery sample into the established high-speed comparison.
            _trialBytes = 0;
            _trialMicros = 0;
          }
          _normalSample = _normalRecovery;
          _normalHandoff = _normalRecovery;
          _guardSteadyTwoTimesHandoff =
              _speed == 2 && !_normalRecovery && !_opening;
          if (_normalRecovery) {
            if (!normalGainProven) {
              _normalReviewed = false;
            }
            _normalRejected = false;
            if (_opening) {
              _openingTrialStarted = true;
            }
          }
          // During initial output the front lane is already starving. Keep
          // serving it until the adjacent lane is ready. Keep the rest of
          // that range available if the original response passes its start.
          _singleEnd = start + handoffBytes;
          _startPart(_singleEnd!, warm: true, warmReadBytes: length);
          onDiagnostic?.call(
            '${_normalRecovery ? (_opening ? '原盘开播需求供数' : '原盘供数恢复') : '倍速流水预读'}启动：'
            '最多 $_laneLimit 路；交接段 ${handoffBytes ~/ 1048576} MiB；'
            '分段内存预算=${2 * partBytes ~/ 1048576} MiB；前段优先交付；文件身份已校验；STRM 入口不重访',
          );
        } else if (identity == null && !_reportedUnqualified) {
          _reportedUnqualified = true;
          onDiagnostic?.call('倍速保持连续单路：未取得同一目标的强文件标记，不尝试拼接多路数据');
        }
      }
      // A failed optional warm-up must not destroy a still-valid continuous
      // response. Changed identity is always terminal, even during warm-up.
      for (final part in _parts) {
        if (part.error is DiscIdentityFailure) throw part.error!;
      }
      final singleEnd = _singleEnd;
      final firstPart = _parts.firstOrNull;
      if (singleEnd != null && firstPart != null) {
        final atBoundary = start >= singleEnd;
        final blockReady =
            firstPart.start + firstPart.received >= start + length;
        // A fast burst on the old connection can consume the first overlap
        // before high-RTT Range headers arrive. Keep serving from the old
        // connection until the adjacent lane delivers or runs out of overlap.
        final canExtend = _normalRecovery && start + length < firstPart.end;
        final steadySpeedHandoff = _guardSteadyTwoTimesHandoff;
        final handoffReadyAt = start + length + _leadSampleBytes;
        final highSpeedReady =
            firstPart.start + firstPart.received >= handoffReadyAt;
        final keepContinuous =
            steadySpeedHandoff && atBoundary && !highSpeedReady;
        final missedOverlap = keepContinuous && handoffReadyAt > firstPart.end;
        final leftHighSpeed = steadySpeedHandoff && _speed != 2;
        if (firstPart.error != null ||
            missedOverlap ||
            leftHighSpeed ||
            _normalHandoff &&
                atBoundary &&
                (!_normalRecovery || !blockReady && !canExtend)) {
          if (_normalHandoff) {
            if (!_opening) {
              _normalWarmupFailures++;
              if (_normalWarmupFailures >= 3) _normalTrialStarted = true;
            }
            onDiagnostic?.call('原盘相邻范围未及时供数，继续使用原连续响应');
            if (!_opening && !_normalTrialStarted) {
              onNormalWarmupMissed?.call();
            }
          } else if (firstPart.error != null) {
            _disable('相邻范围读取失败，沿用当前有效连续响应');
          } else if (missedOverlap && !leftHighSpeed) {
            _highSpeedWarmupMisses++;
            _highSpeedWarmupRetryAtMs = _clock.elapsedMilliseconds + 5000;
            onDiagnostic?.call('原盘倍速相邻范围未及时供数，继续使用原连续响应');
          }
          await _retireParts();
          _continuation = null;
          if (steadySpeedHandoff) _trialBytes = _trialMicros = 0;
        } else if (keepContinuous ||
            _normalHandoff && atBoundary && !blockReady) {
          _singleEnd = start + length;
        }
      }
      if (_singleEnd == null) {
        // Drop any trailing speculative parts that hit rate limiting so they
        // never abort already-ready front parts.
        while (_parts.length > 1 &&
            _parts.last.error is DiscParallelRateLimitFailure) {
          final dropped = _parts.removeLast();
          dropped.cancel();
          dropped.releasePages();
        }
        for (var i = 0; i < _parts.length; i++) {
          final partError = _parts[i].error;
          if (partError == null) continue;
          if (partError is DiscParallelRateLimitFailure) {
            if (i == 0 && _parts[i].received <= _parts[i].consumed) {
              throw partError;
            }
            continue;
          }
          throw partError;
        }
      }
      cancellation.check();
      if (_closed) throw const AppFailure('原盘读取已取消');
      DiscRangeBlock block;
      if (_singleEnd == null && _parts.isEmpty ||
          _singleEnd != null && start < _singleEnd!) {
        final watch = Stopwatch()..start();
        block = await _single.read(
          path,
          start,
          length,
          cancellation,
          onProgress: onProgress,
          destination: destination,
        );
        if (_parts.isEmpty) {
          _singleBytes += block.bytes.length;
          final elapsed = watch.elapsedMicroseconds;
          _singleMicros += elapsed;
          if (_opening && _speed == 1) {
            _sampleBytes += block.bytes.length;
            _sampleMicros += elapsed;
            if (_sampleBytes >= _leadSampleBytes) {
              // Aim ahead by about one recent second of demand. A slow
              // continuous response still hands off after a short prefix.
              _openingLeadBytes =
                  (_sampleBytes * 1000000 ~/ (_sampleMicros + 1)).clamp(
                    _leadSampleBytes,
                    partBytes,
                  );
              _sampleBytes = _sampleMicros = 0;
            }
          }
        }
        _samplePeak();
      } else {
        if (_singleEnd != null) {
          if (_guardSteadyTwoTimesHandoff && firstPart != null) {
            // Bytes already delivered from the original body are not a gain.
            _trialBytes = (_trialBytes - (start - firstPart.start)).clamp(
              0,
              _trialBytes,
            );
          }
          firstPart?.releasePages(before: start - firstPart.start);
          await _single.retire();
          _singleEnd = null;
          if (_normalHandoff && _normalRecovery) {
            if (!_opening) _normalTrialStarted = true;
            onDiagnostic?.call('原盘顺序范围已接续，后续使用 16 MiB 范围，保留原分段内存上限');
          }
        }
        // Remove a consumed part only after its socket has finished closing.
        while (_parts.isNotEmpty && start >= _parts.first.end) {
          await _parts.first.done;
          final doneError = _parts.first.error;
          if (doneError != null && doneError is! DiscParallelRateLimitFailure) {
            throw doneError;
          }
          _parts.first.releasePages();
          _parts.removeAt(0);
        }
        // Drop leading rate-limited parts with no remaining bytes so playback
        // seamlessly falls back to the continuous single stream.
        while (_parts.isNotEmpty &&
            _parts.first.error is DiscParallelRateLimitFailure &&
            _parts.first.start + _parts.first.received <= start) {
          final dropped = _parts.removeAt(0);
          dropped.cancel();
          await dropped.done;
          dropped.releasePages();
        }
        _reviewGain();
        if (_parts.isEmpty) {
          block = await _single.read(
            path,
            start,
            length,
            cancellation,
            onProgress: onProgress,
            destination: destination,
          );
          _samplePeak();
        } else {
          _pumpParts();
          var readStart = start;
          var readLength = length;
          Uint8List? prefixData;
          var prefixWritten = 0;
          while (true) {
            final current = _parts.first;
            cancellation.abort = () {
              for (final part in _parts) {
                part.cancel();
              }
            };
            _frontWait = Stopwatch()..start();
            try {
              final chunkDest = prefixData == null
                  ? destination
                  : Uint8List.sublistView(prefixData, prefixWritten);
              final partBlock = await current.read(
                readStart,
                readLength,
                cancellation,
                onProgress,
                chunkDest,
              );
              block = prefixData == null
                  ? partBlock
                  : DiscRangeBlock(start, current.identity.total, prefixData);
              break;
            } on _FrontStallRescue catch (rescue) {
              final resumeOffset = readStart + rescue.written;
              final oldEnd = current.end;
              final identity = current.identity;
              final nextRescueGen = current.rescueGeneration + 1;
              final bufferedBehindMiB = (outOfOrderReadyBytes / 1048576)
                  .toStringAsFixed(2);
              _lastFrontRescueMs = _clock.elapsedMilliseconds;
              current.cancel();
              await current.done;
              current.releasePages();
              cancellation.check();
              if (_closed) throw const AppFailure('原盘读取已取消');
              if (prefixData == null && rescue.written > 0) {
                prefixData = rescue.data;
              }
              prefixWritten += rescue.written;
              readStart = resumeOffset;
              readLength = rescue.count - rescue.written;
              final replacement = _Part(
                this,
                _path!,
                resumeOffset,
                oldEnd,
                identity,
                _laneGeneration,
                rescueGeneration: nextRescueGen,
              );
              _parts[0] = replacement;
              _samplePeak();
              replacement.begin();
              onDiagnostic?.call(
                '原盘前段分片慢速阻塞（后段已收 $bufferedBehindMiB MiB），重开前段剩余区间接力',
              );
            } finally {
              _frontWait = null;
            }
          }
          _partReads++;
          _pumpParts();
        }
      }
      cancellation.check();
      if (_closed) throw const AppFailure('原盘读取已取消');
      _next = start + block.bytes.length;
      return block;
    } catch (error) {
      var failure = error;
      if (error is DiscParallelRateLimitFailure &&
          !_closed &&
          !cancellation.cancelled) {
        _disable(
          '并行预读触发限流 HTTP ${error.statusCode}，已自动退回连续单路',
          forceSingle: true,
        );
        try {
          await _retireParts();
          await _single.retire();
          cancellation.check();
          if (_closed) throw const AppFailure('原盘读取已取消');
          final block = await _single.read(
            path,
            start,
            length,
            cancellation,
            onProgress: onProgress,
            destination: destination,
          );
          cancellation.check();
          if (_closed) throw const AppFailure('原盘读取已取消');
          _next = start + block.bytes.length;
          _samplePeak();
          return block;
        } catch (nextError) {
          failure = nextError;
        }
      } else if (error is _InterruptedPart &&
          !_closed &&
          !cancellation.cancelled &&
          _single.resumedResponses < maxBodyResumes) {
        // Share the existing one-recovery budget with the continuous reader.
        // A validated prefix may already have been delivered. Retire both
        // responses, then refill this block from the same identity-checked
        // target. The cache retains its longest prefix and consumers keep their
        // requested offsets, so this replay does not duplicate output bytes.
        _single.resumedResponses++;
        _disable('相邻响应正文中断，关闭旧连接后核对文件身份并恢复当前块一次');
        try {
          await _retireParts();
          await _single.retire();
          cancellation.check();
          if (_closed) throw const AppFailure('原盘读取已取消');
          final block = await _single.read(
            path,
            start,
            length,
            cancellation,
            onProgress: onProgress,
            destination: destination,
          );
          cancellation.check();
          if (_closed) throw const AppFailure('原盘读取已取消');
          _next = start + block.bytes.length;
          _samplePeak();
          return block;
        } catch (nextError) {
          failure = nextError;
        }
      }
      _next = null;
      if (!cancellation.cancelled && !_closed) _failure = failure;
      await _retireParts();
      await _single.retire();
      throw failure;
    } finally {
      cancellation.abort = null;
    }
  }

  Future<void> close() async {
    _closed = true;
    for (final part in _parts) {
      part.cancel();
    }
    await _single.close();
    await _tail;
    await _retireParts();
  }
}

class _Part {
  _Part(
    this.owner,
    this.path,
    this.start,
    this.end,
    this.identity,
    this.laneGeneration, {
    this.rescueGeneration = 0,
  });
  final DiscSpeedReader owner;
  final String path;
  final int start, end;
  final DiscStreamIdentity identity;
  final int laneGeneration;
  final int rescueGeneration;
  final _pages = <int, Uint8List>{};
  final cancellation = DiscReadCancellation();
  final _done = Completer<void>();
  Completer<void> _changed = Completer<void>();
  DiscStreamSource? _source;
  StreamIterator<List<int>>? _iterator;
  int received = 0, consumed = 0;
  bool active = false;
  Object? error;
  Future<void> get done => _done.future;
  void _pulse() {
    _changed.complete();
    _changed = Completer<void>();
  }

  void begin() {
    unawaited(_fill());
  }

  void cancel() {
    cancellation.cancel();
    _source?.close(false);
    _pulse();
    owner._wakeSpace();
  }

  void releasePages({int? before}) {
    for (final entry in _pages.entries.toList()) {
      if (before != null && entry.key + entry.value.length > before) continue;
      owner._allocated -= entry.value.length;
      _pages.remove(entry.key);
    }
    owner._wakeSpace();
  }

  Future<void> _fill() async {
    active = true;
    owner._samplePeak();
    try {
      late final DiscStreamSource source;
      owner._networkBegin();
      try {
        source = await owner.metrics.opening(
          () => owner.openPart(path, start, end - 1, identity, cancellation),
        );
      } finally {
        owner._networkEnd();
      }
      _source = source;
      owner._partOpens++;
      cancellation.check();
      if (source.start != start || !identity.matches(source.identity)) {
        throw const DiscIdentityFailure();
      }
      final iterator = _iterator = StreamIterator(source.bytes);
      cancellation.abort = () {
        source.close(false);
        _pulse();
      };
      while (true) {
        cancellation.check();
        owner._networkBegin();
        bool more;
        try {
          more = await owner.metrics.next(iterator);
        } finally {
          owner._networkEnd();
        }
        cancellation.check();
        if (!more) break;
        final chunk = iterator.current;
        if (received + chunk.length > end - start) {
          throw const DiscIdentityFailure();
        }
        owner._trialBytes += chunk.length;
        var at = 0;
        while (at < chunk.length) {
          cancellation.check();
          final pageAt =
              received ~/ DiscRangeCache.blockBytes * DiscRangeCache.blockBytes;
          final page = _pages[pageAt] ??= await owner._page(
            this,
            (end - start - pageAt).clamp(0, DiscRangeCache.blockBytes),
          );
          final count = (chunk.length - at).clamp(
            0,
            page.length - (received - pageAt),
          );
          final copyWatch = Stopwatch()..start();
          page.setRange(
            received - pageAt,
            received - pageAt + count,
            chunk,
            at,
          );
          owner.metrics.copyMicroseconds += copyWatch.elapsedMicroseconds;
          received += count;
          at += count;
          _pulse();
          owner._wakeFrontForStallCheck(this);
        }
      }
      if (received != end - start) throw const _InterruptedPart();
      source.close(true);
    } catch (e) {
      error =
          _source != null &&
              (e is SocketException ||
                  e is TimeoutException ||
                  e is HttpException &&
                      e.message.toLowerCase().contains('connection closed'))
          ? const _InterruptedPart()
          : e;
      _source?.close(false);
      if (e is DiscParallelRateLimitFailure && !cancellation.cancelled) {
        owner._onRateLimited(this, e);
      } else if (!cancellation.cancelled) {
        // Status/identity details are logged by the transport; do not log URLs.
        owner.onDiagnostic?.call('相邻预读未完成；保留读取错误，不重访 STRM 入口');
      }
    } finally {
      cancellation.abort = null;
      await _iterator?.cancel();
      active = false;
      _done.complete();
      _pulse();
      owner._wakeFrontForStallCheck(this);
      owner._wakeSpace();
      owner._pumpParts();
    }
  }

  Future<DiscRangeBlock> read(
    int offset,
    int length,
    DiscReadCancellation cancel,
    DiscReadProgress? onProgress,
    Uint8List? destination,
  ) async {
    final count = (end - offset).clamp(0, length);
    if (offset < start || count != (identity.total - offset).clamp(0, length)) {
      throw const DiscIdentityFailure();
    }
    if (destination != null && destination.length < count) {
      throw const AppFailure('原盘读取目标缓冲不足');
    }
    final data = destination == null
        ? Uint8List(count)
        : Uint8List.sublistView(destination, 0, count);
    var written = 0, published = 0;
    Stopwatch? stallWatch;
    var stallStartReceived = received;
    while (written < count) {
      cancel.check();
      cancellation.check();
      if (error != null) throw error!;
      final ready = (received - (offset - start)).clamp(written, count);
      if (ready > written) {
        final copyWatch = Stopwatch()..start();
        while (written < ready) {
          final relative = offset - start + written;
          final pageAt =
              relative ~/ DiscRangeCache.blockBytes * DiscRangeCache.blockBytes;
          final page = _pages[pageAt];
          if (page == null) throw const DiscIdentityFailure();
          final n = (ready - written).clamp(
            0,
            page.length - (relative - pageAt),
          );
          data.setRange(written, written + n, page, relative - pageAt);
          written += n;
        }
        owner.metrics.copyMicroseconds += copyWatch.elapsedMicroseconds;
        consumed = offset - start + written;
        releasePages(before: consumed);
        if (onProgress != null &&
            written < count &&
            written - published >= 256 * 1024) {
          published = written;
          onProgress(
            DiscRangeBlock(
              offset,
              identity.total,
              Uint8List.sublistView(data, 0, written),
            ),
          );
        }
      }
      if (written < count) {
        if (owner._canRescueFront(this)) {
          if (stallWatch == null) {
            stallWatch = Stopwatch()..start();
            stallStartReceived = received;
          } else {
            final elapsedUs = stallWatch.elapsedMicroseconds;
            if (elapsedUs >= owner.frontStallTimeout.inMicroseconds) {
              final deltaBytes = received - stallStartReceived;
              if (deltaBytes * 1000000 < owner.frontStallMaxBps * elapsedUs) {
                throw _FrontStallRescue(
                  written: written,
                  count: count,
                  data: data,
                );
              }
              stallWatch
                ..reset()
                ..start();
              stallStartReceived = received;
            }
          }
          final remainingMs =
              owner.frontStallTimeout.inMilliseconds -
              stallWatch.elapsedMilliseconds;
          if (remainingMs <= 0) continue;
          final wake = Timer(Duration(milliseconds: remainingMs), _pulse);
          try {
            await _changed.future;
          } finally {
            wake.cancel();
          }
        } else {
          stallWatch = null;
          await _changed.future;
        }
      }
    }
    return DiscRangeBlock(offset, identity.total, data);
  }
}

class _FrontStallRescue {
  const _FrontStallRescue({
    required this.written,
    required this.count,
    required this.data,
  });
  final int written;
  final int count;
  final Uint8List data;
}

class _InterruptedPart extends AppFailure {
  const _InterruptedPart() : super('原盘相邻范围响应正文中断或提前结束');
}
