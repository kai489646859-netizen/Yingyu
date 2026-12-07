import 'dart:async';

/// Unified playback speed options shared across Android and Windows.
const unifiedPlaybackSpeeds = <double>[4.0, 3.0, 2.0, 1.5, 1.0, 0.5];

/// Maps any playback speed to its anti-drop optimization tier (1, 2, 3, or 4).
/// Intermediate speeds round up to the next higher tier (e.g. 1.5x -> tier 2).
int speedOptimizationTier(double speed) {
  if (!speed.isFinite || speed <= 1.0) return 1;
  if (speed <= 2.0) return 2;
  if (speed <= 3.0) return 3;
  return 4;
}

/// Reversible MPV render/decoder load-shedding per speed tier:
/// - Tier 1 (<=1.0x): full fidelity baseline (restores any modified options).
/// - Tier 2 (1.5x-2.0x): disable per-frame 4K `hdr-compute-peak` compute pass
///   and lighten luma scaling (`scale=bilinear` when supported) while
///   preserving static HDR/Dolby metadata and accurate color mapping.
/// - Tier 3 (3.0x): also enable `framedrop=decoder+vo` and `cscale=bilinear`
///   to prevent hardware decoder/GPU shader snowballing above 60fps.
/// - Tier 4 (4.0x): also disable heavy `dither` to keep 96-240fps fluid.
class SpeedTierOptimizer {
  int _appliedTier = 1;
  final Map<String, String> _saved = {};
  Future<void> _tail = Future.value();
  int _generation = 0;
  int _pending = 0;

  int get appliedTier => _appliedTier;
  bool get needsRestoration => _pending != 0 || _saved.isNotEmpty;

  Future<bool> restoreForNextLoad({
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
    required bool Function() active,
  }) async {
    await apply(1, read: read, write: write, active: active);
    return active() && _saved.isEmpty;
  }

  void reset() {
    _generation++;
    _appliedTier = 1;
    _saved.clear();
  }

  Future<void> apply(
    double speed, {
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
    bool Function()? active,
  }) {
    final gen = ++_generation;
    _pending++;
    final run = _tail.then(
      (_) => _applySerialized(
        speed,
        gen: gen,
        read: read,
        write: write,
        active: active,
      ),
    ).whenComplete(() => _pending--);
    _tail = run.catchError((Object _) {});
    return run;
  }

  Future<void> _applySerialized(
    double speed, {
    required int gen,
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
    bool Function()? active,
  }) async {
    bool isCurrent() => gen == _generation && (active == null || active());
    if (!isCurrent()) return;
    final tier = speedOptimizationTier(speed);
    if (tier == _appliedTier && _saved.isEmpty && tier == 1) return;
    // Restore the high-speed drop and dither overrides before reading options
    // that still apply at 2x.
    final desired = <({String key, String? target, bool optional})>[
      (key: 'framedrop', target: tier >= 3 ? 'decoder+vo' : null, optional: false),
      (key: 'dither', target: tier >= 4 ? 'no' : null, optional: false),
      (key: 'hdr-compute-peak', target: tier >= 2 ? 'no' : null, optional: false),
      (key: 'scale', target: tier >= 2 ? 'bilinear' : null, optional: true),
      (key: 'cscale', target: tier >= 3 ? 'bilinear' : null, optional: true),
    ];
    var completed = true;
    for (final entry in desired) {
      if (!isCurrent()) {
        completed = false;
        break;
      }
      final key = entry.key;
      final target = entry.target;
      try {
        if (target != null) {
          String current;
          try {
            current = await read('options/$key');
          } catch (_) {
            if (entry.optional) continue;
            rethrow;
          }
          if (!isCurrent()) {
            completed = false;
            break;
          }
          if (current == target) continue;
          if (current.isEmpty) {
            if (!entry.optional) completed = false;
            continue;
          }
          _saved.putIfAbsent(key, () => current);
          await write(key, target);
          if (isCurrent() && await read('options/$key') != target) {
            completed = false;
          }
        } else if (_saved[key] case final String original) {
          var restored = false;
          for (var attempt = 0; attempt < 2 && isCurrent(); attempt++) {
            try {
              await write(key, original);
              if (!isCurrent()) break;
              restored = await read('options/$key') == original;
              if (restored) break;
            } catch (_) {
              // Retry one transient setter or readback failure.
            }
          }
          if (!isCurrent() || !restored) {
            completed = false;
            continue;
          }
          _saved.remove(key);
        }
      } catch (_) {
        // Keep the snapshot if the write failed so the next intent can restore.
        completed = false;
      }
    }
    if (completed && isCurrent()) {
      _appliedTier = tier;
    }
  }
}
