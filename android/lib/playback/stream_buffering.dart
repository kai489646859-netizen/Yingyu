import 'cache_policy.dart';
import 'disc_buffering.dart';

class StreamBufferSnapshot {
  const StreamBufferSnapshot._(
    this.ahead,
    this.bytes,
    this.gate,
    this.starved,
    this.recoveryLevel,
  );
  final int ahead, bytes;
  final String? gate;
  final bool starved;
  final int recoveryLevel;
}

/// Format an honest low-speed buffering hint when continuous buffering has
/// lasted long enough and measured download rate is well below media demand.
String? formatLowSpeedBufferHint({
  required Duration bufferingFor,
  required double? inputBytesPerSecond,
  required double? mediaBytesPerSecond,
  required double speed,
}) {
  if (bufferingFor < const Duration(seconds: 8)) return null;
  final inBps = inputBytesPerSecond;
  final mediaBps = mediaBytesPerSecond;
  if (inBps == null ||
      !inBps.isFinite ||
      inBps <= 0 ||
      mediaBps == null ||
      !mediaBps.isFinite ||
      mediaBps <= 0) {
    return null;
  }
  final effectiveSpeed = speed.isFinite && speed > 1.0 ? speed : 1.0;
  final requiredBps = mediaBps * effectiveSpeed;
  if (inBps >= requiredBps * 0.5) return null;

  String rateText(double bps) {
    final mb = bps / (1000 * 1000);
    if (mb < 0.1) {
      return '${(bps / 1000).round().clamp(1, 999)} KB/s';
    }
    return '${mb.toStringAsFixed(1)} MB/s';
  }

  final inText = rateText(inBps);
  final reqText = rateText(requiredBps);
  if (effectiveSpeed > 1.05) {
    final speedLabel = effectiveSpeed == effectiveSpeed.roundToDouble()
        ? effectiveSpeed.toStringAsFixed(0)
        : effectiveSpeed.toStringAsFixed(2).replaceFirst(RegExp(r'0$'), '');
    return '当前网速约 $inText，低于 $speedLabel× 片源需求（约 $reqText）';
  }
  return '当前网速约 $inText，低于片源码率（约 $reqText）';
}

/// Ordinary files, HDR and Dolby share a bounded packet budget and ahead time.
/// In the pinned MPV, cache-pause-wait is expressed in media seconds.
/// It does not pause an already running stream merely to reach this target.
class StreamBuffering {
  /// Soft wall-clock ceiling for a single 1x starvation refill under severe
  /// sustained throttling. Normal links (>= 3 MB/s) remain untouched.
  static const double lowSpeedWallBudgetSeconds = 14.0;
  static const double normalSpeedBypassBytesPerSecond = 3.0 * 1024 * 1024;
  static const Duration longPauseReliefThreshold = Duration(seconds: 15);

  StreamBuffering({
    required this.write,
    required this.onRestoreFailure,
    this.baseBytes = 64 * 1024 * 1024,
    this.memoryMiB = 64,
    this.shortHighSpeedRecovery = false,
  });
  final Future<void> Function(String, String) write;
  final void Function() onRestoreFailure;
  final int baseBytes, memoryMiB;
  final bool shortHighSpeedRecovery;
  String? applied;
  bool _starved = false;
  int _recoveryLevel = 0, _notificationEpoch = 0;
  bool _starvationActive = false;
  double? _estimatedBytesPerSecond;
  bool _lowSpeedCapped = false;
  bool get lowSpeedCapped => _lowSpeedCapped;

  static String target(double speed, {required bool fast}) =>
      (fast || speed <= 1
              ? 1.0
              : speed <= 2
              ? speed * 4
              : (speed * 8).clamp(8.0, 24.0))
          .toStringAsFixed(2);

  int _appliedAhead = steadyPacketCacheSeconds;
  late int _appliedBytes = baseBytes;
  StreamBufferSnapshot get snapshot => StreamBufferSnapshot._(
    _appliedAhead,
    _appliedBytes,
    applied,
    _starved,
    _recoveryLevel,
  );

  void beginFast({bool preserveRecovery = false}) {
    endStarvation();
    if (!preserveRecovery) {
      _starved = false;
      _recoveryLevel = 0;
      _estimatedBytesPerSecond = null;
      _lowSpeedCapped = false;
    }
  }

  void endStarvation() {
    _starvationActive = false;
    _notificationEpoch++;
  }

  Future<void> markStarved(
    double speed, {
    required bool fast,
    double? estimatedBytesPerSecond,
    double? observedInputBytesPerSecond,
    Duration? lastStarvationWait,
  }) async {
    if (_starvationActive) return;
    final epoch = _notificationEpoch;
    _starvationActive = true;
    try {
      await _configure(
        speed,
        fast: fast,
        starved: true,
        recoveryLevel: fast
            ? _recoveryLevel.clamp(1, 2)
            : (_recoveryLevel + 1).clamp(1, 2),
        estimatedBytesPerSecond: estimatedBytesPerSecond,
        observedInputBytesPerSecond: observedInputBytesPerSecond,
        lastStarvationWait: lastStarvationWait,
      );
    } catch (_) {
      if (epoch == _notificationEpoch) _starvationActive = false;
      rethrow;
    }
  }

  /// Mid-buffer relief: strictly for 1.0x steady playback that has remained in
  /// `paused-for-cache` beyond 15 seconds while already holding >= 1.0s of
  /// playable media. Temporarily lowers `cache-pause-wait` to 1.00s so an
  /// extreme server throttle does not freeze the spinner for ~1 minute.
  /// Does not permanently lock the recovery level; normal speeds restore full
  /// cushioning on subsequent configure/starvation calls.
  Future<bool> relieveLongPause({
    required double speed,
    required bool fast,
    required Duration pausedFor,
    required double cachedMediaSeconds,
  }) async {
    if (fast ||
        speed > 1.0 ||
        pausedFor < longPauseReliefThreshold ||
        !cachedMediaSeconds.isFinite ||
        cachedMediaSeconds < 1.0) {
      return false;
    }
    final current = double.tryParse(applied ?? '') ?? 1.0;
    if (current <= 1.05) return false;
    await restore('1.00');
    _lowSpeedCapped = true;
    return true;
  }

  Future<void> restoreSnapshot(StreamBufferSnapshot value) => _apply(value);

  Future<void> _apply(StreamBufferSnapshot next) async {
    final previous = snapshot;
    Map<String, String> options(StreamBufferSnapshot value) => {
      'cache-secs': '${value.ahead}',
      'demuxer-max-bytes': '${value.bytes}',
      'cache-pause-wait': value.gate ?? '1.00',
    };
    final before = options(previous), after = options(next);
    final attempted = <String>[];
    try {
      for (final entry in after.entries) {
        if (before[entry.key] == entry.value &&
            !(entry.key == 'cache-pause-wait' && applied == null)) {
          continue;
        }
        // A native setter may mutate before reporting a failure.
        attempted.add(entry.key);
        await write(entry.key, entry.value);
      }
    } catch (_) {
      var failed = false;
      for (final key in attempted.reversed) {
        try {
          await write(key, before[key]!);
        } catch (_) {
          failed = true;
        }
      }
      if (failed) onRestoreFailure();
      rethrow;
    }
    _appliedAhead = next.ahead;
    _appliedBytes = next.bytes;
    applied = next.gate;
    _starved = next.starved;
    _recoveryLevel = next.recoveryLevel;
  }

  Future<void> configure(
    double speed, {
    required bool fast,
    double? estimatedBytesPerSecond,
    double? observedInputBytesPerSecond,
    Duration? lastStarvationWait,
  }) async {
    await _configure(
      speed,
      fast: fast,
      starved: _starved,
      estimatedBytesPerSecond: estimatedBytesPerSecond,
      observedInputBytesPerSecond: observedInputBytesPerSecond,
      lastStarvationWait: lastStarvationWait,
    );
  }

  Future<void> _configure(
    double speed, {
    required bool fast,
    required bool starved,
    int? recoveryLevel,
    double? estimatedBytesPerSecond,
    double? observedInputBytesPerSecond,
    Duration? lastStarvationWait,
  }) async {
    if (estimatedBytesPerSecond != null &&
        estimatedBytesPerSecond.isFinite &&
        estimatedBytesPerSecond > 0) {
      _estimatedBytesPerSecond = estimatedBytesPerSecond;
    }
    final ahead = fast ? fastPacketCacheSeconds : steadyPacketCacheSeconds;
    final bytes = fast
        ? baseBytes
        : discForwardBufferBytes(
            baseBytes,
            speed,
            memoryMiB,
            previousBytes: baseBytes,
          );
    final level = recoveryLevel ?? _recoveryLevel;
    final highSpeedRecovery = shortHighSpeedRecovery && !fast && speed > 2;
    // A steady 24 media-second gate costs eight seconds of playable media at
    // 3x after a brief gap. Use a shorter runway, with extra cushion after
    // repeated starvation. MPV still owns the actual pause and release.
    final ordinary = highSpeedRecovery
        ? (speed * (level >= 2 ? 4 : 3)).clamp(8.0, 24.0).toDouble()
        : double.parse(target(speed, fast: fast));
    final recovery = speed * (level >= 2 ? 4 : 2);
    var cushion = starved && recovery > ordinary ? recovery : ordinary;
    // Cap high-bitrate (e.g. 4K Remux > 32 Mbps) recovery wait by byte budget
    // so brief network dips do not stall for 36-72 MiB before resuming.
    final bps = _estimatedBytesPerSecond;
    if (!fast && bps != null && bps > 4 * 1024 * 1024) {
      // Strictly for starved 1.25x-2x high-bitrate playback (leaving >2x untouched):
      // trim single-pause refill budget from 36 MiB to 22 MiB so slow single-stream links
      // do not freeze ~9-10s on every recovery cycle.
      // For repeated 1x starvation (level >= 2), allow up to 32 MiB (~3.5-4.0s) so
      // a 4K high-bitrate stream does not immediately re-buffer 5s after resuming.
      final capBytes = speed <= 1
          ? (starved && level >= 2 ? 32 * 1024 * 1024 : 18 * 1024 * 1024)
          : speed <= 2
          ? (starved ? 22 * 1024 * 1024 : 36 * 1024 * 1024)
          : 54 * 1024 * 1024;
      final floorSeconds = speed <= 1
          ? (starved && level >= 2 ? 3.5 : 1.5)
          : (speed <= 2 && starved ? 2.4 : 3.0);
      final capped = (capBytes / bps).clamp(floorSeconds, 24.0);
      if (cushion > capped) cushion = capped;
    }
    var lowSpeedCapped = false;
    if (!fast && speed <= 1 && starved) {
      final inBps =
          observedInputBytesPerSecond != null &&
              observedInputBytesPerSecond.isFinite &&
              observedInputBytesPerSecond > 0
          ? observedInputBytesPerSecond
          : null;
      final priorLongWait =
          lastStarvationWait != null &&
          lastStarvationWait >= const Duration(seconds: 14);
      final normalSpeed =
          inBps != null &&
          inBps >= normalSpeedBypassBytesPerSecond &&
          !priorLongWait;
      if (!normalSpeed) {
        if (inBps != null && bps != null && bps > 0) {
          final estimatedWaitSeconds = cushion * bps / inBps;
          if (estimatedWaitSeconds > lowSpeedWallBudgetSeconds) {
            final wallCap = (lowSpeedWallBudgetSeconds * inBps / bps).clamp(
              1.0,
              2.0,
            );
            if (cushion > wallCap) {
              cushion = wallCap;
              lowSpeedCapped = true;
            }
          }
        } else if (priorLongWait) {
          final waitCap = lastStarvationWait >= const Duration(seconds: 20)
              ? 1.5
              : 2.0;
          if (cushion > waitCap) {
            cushion = waitCap;
            lowSpeedCapped = true;
          }
        }
      }
    }
    await _apply(
      StreamBufferSnapshot._(
        ahead,
        bytes,
        cushion.toStringAsFixed(2),
        starved,
        level,
      ),
    );
    _lowSpeedCapped = lowSpeedCapped;
  }

  Future<void> restore(String? target) async {
    if (target == null || target == applied) return;
    final previous = applied ?? '1.00';
    try {
      await write('cache-pause-wait', target);
      applied = target;
    } catch (_) {
      try {
        await write('cache-pause-wait', previous);
      } catch (_) {
        onRestoreFailure();
      }
      rethrow;
    }
  }

  String get description =>
      '普通原文件；'
      '前向包缓存上限=${_appliedBytes ~/ (1024 * 1024)} MiB；'
      '恢复播放目标=${applied ?? "尚未配置"} 秒媒体时间';
}
