import 'dart:async';

/// A bounded cold-start cushion before the first play command. Real full-cache
/// or EOF state wins; unknown properties never turn into fake buffered seconds.
Future<String> waitForDiscCushion({
  required Future<String> Function(String) read,
  required bool Function() active,
  double speed = 1,
  Duration timeout = const Duration(milliseconds: 900),
}) async {
  final clock = Stopwatch()..start();
  while (active() && clock.elapsed < timeout) {
    try {
      final left = timeout - clock.elapsed;
      final values = await Future.wait([
        read('demuxer-cache-duration'),
        read('demuxer-cache-idle'),
        read('eof-reached'),
        read('cache-pause-wait'),
        if (speed == 1) read('paused-for-cache'),
      ]).timeout(left);
      if (!active()) return '已取消';
      // An MPV cache pause already stops its audio/video clock. Submit
      // play now and let the same native gate resume when it has enough data.
      if (speed == 1 && values[4] == 'yes') {
        return '内核已在等待缓存，直接请求播放';
      }
      final seconds = double.tryParse(values[0]);
      if (values[1] == 'yes' || values[2] == 'yes') return '缓存已满或到达文件尾';
      final resume = double.tryParse(values[3]);
      // The frame is already verified. Do not impose a second, higher gate
      // than MPV's current recovery threshold (normally two media seconds).
      final target =
          resume != null && resume.isFinite && resume > 0 && resume <= 120
          ? resume
          : 4.0;
      if (seconds != null &&
          seconds.isFinite &&
          seconds >= target &&
          seconds <= 120) {
        return '已达到内核恢复门槛（$target秒媒体时间）';
      }
    } catch (_) {
      return active() ? '缓存暂不可确认，沿用内核恢复条件' : '已取消';
    }
    await Future<void>.delayed(const Duration(milliseconds: 50));
  }
  return active() ? '有界等待结束，沿用内核恢复条件' : '已取消';
}

/// The validated VideoLAN playlist supplies every EDL segment's start/length.
/// FFmpeg's separate MPEG-TS tail scan estimates a duration we already have.
/// Keep stream discovery, timestamp seeking and all ordinary media unchanged.
class DiscStartupSetup {
  Future<String>? _job;

  Future<String> prepare({
    required bool hasPlaylistTimeline,
    required Future<String> Function(String) read,
    required Future<void> Function(List<String>) command,
  }) {
    if (!hasPlaylistTimeline) return Future.value('沿用普通媒体探测');
    return _job ??= _prepare(read, command);
  }

  Future<String> _prepare(
    Future<String> Function(String) read,
    Future<void> Function(List<String>) command,
  ) async {
    const option = 'demuxer-lavf-o';
    const key = 'skip_estimate_duration_from_pts';
    String? previous;
    var attempted = false;
    try {
      previous = await read('options/$option');
      // media_kit already configures this map, including its protocol list.
      // Append only our new key; never replace or reparse the existing values.
      if (previous.contains(key)) return '已有原盘时长估算设置，保留原值';
      attempted = true;
      await command(['change-list', option, 'append', '$key=1']);
      final expected = previous.isEmpty ? '$key=1' : '$previous,$key=1';
      if (await read('options/$option') != expected) {
        throw StateError('Duration option was not confirmed');
      }
      return '原盘使用播放列表时长，跳过额外片尾时长估算；轨道探测与定位保留';
    } catch (_) {
      if (attempted && previous != null) {
        await command(['change-list', option, 'remove', key]);
        if (await read('options/$option') != previous) {
          throw StateError('原盘探测配置未能恢复');
        }
      }
      return '原盘时长优化未启用，保留原配置';
    }
  }
}

/// Keep nearby MPEG-TS probes inside MPV's byte buffer, as the PC disc bridge
/// does. This is independent of demuxer packet prefetch and does not shorten
/// track discovery. Restore the original value before opening ordinary media.
class DiscProbeSetup {
  String? _original;
  Future<void> _tail = Future.value();
  Future<String?> prepare({
    required bool disc,
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
  }) {
    final result = _tail.then((_) => _prepare(disc, read, write));
    _tail = result.then<void>((_) {}, onError: (Object _) {});
    return result;
  }

  Future<String?> _prepare(
    bool disc,
    Future<String> Function(String) read,
    Future<void> Function(String, String) write,
  ) async {
    const key = 'stream-buffer-size';
    if (!disc) {
      if (_original == null) return null;
      await write(key, _original!);
      if (await read('options/$key') != _original) {
        throw StateError('普通媒体字节缓冲配置未能恢复');
      }
      _original = null;
      return null;
    }
    if (_original != null) return null;
    final previous = await read('options/$key');
    final bytes = int.tryParse(previous);
    if (bytes == null || bytes < 0) return '原盘探测字节缓冲值未知，保留原值';
    if (bytes >= 4 * 1024 * 1024) return '原盘保留已有较大的探测字节缓冲';
    try {
      await write(key, '4194304');
      if (await read('options/$key') != '4194304') {
        throw StateError('原盘探测字节缓冲未生效');
      }
      _original = previous;
      return '原盘探测字节缓冲=4 MiB；附近回读优先复用；完整轨道探测与准确定位保留';
    } catch (_) {
      await write(key, previous);
      if (await read('options/$key') != previous) {
        throw StateError('原盘探测字节缓冲配置未能恢复');
      }
      return '原盘探测字节缓冲未启用，已恢复原配置';
    }
  }
}

/// Reduces redundant FFmpeg container Range probes on ordinary MP4/MKV/WebM
/// network streams while keeping full probing for MPEG-TS, HLS, and discs.
class OrdinaryProbeSetup {
  String? _original;
  String? _originalMkvStart;
  Future<void> _tail = Future.value();

  static String _extractContainer(String? container, String? pathOrUrl) {
    final raw = (container ?? '').trim().toLowerCase().replaceAll('.', '');
    if (raw.isNotEmpty) return raw;
    final text = (pathOrUrl ?? '').trim();
    if (text.isEmpty) return '';
    final parsed = Uri.tryParse(text);
    final queryContainer =
        (parsed?.queryParameters['Container'] ??
                parsed?.queryParameters['container'] ??
                '')
            .trim()
            .toLowerCase()
            .replaceAll('.', '');
    if (queryContainer.isNotEmpty) return queryContainer;
    final clean = (parsed?.path ?? text.split('?').first).toLowerCase();
    final dot = clean.lastIndexOf('.');
    return dot >= 0 && dot + 1 < clean.length ? clean.substring(dot + 1) : '';
  }

  static bool isFastContainer(String? container, String? pathOrUrl) {
    const fast = {'mp4', 'mkv', 'matroska', 'webm', 'mov', 'm4v', 'avi'};
    final ext = _extractContainer(container, pathOrUrl);
    if (ext.isEmpty) return false;
    return ext.split(RegExp(r'[,/;\s]+')).any(fast.contains);
  }

  static bool isMkvContainer(String? container, String? pathOrUrl) {
    const mkv = {'mkv', 'matroska', 'webm'};
    final ext = _extractContainer(container, pathOrUrl);
    if (ext.isEmpty) return false;
    return ext.split(RegExp(r'[,/;\s]+')).any(mkv.contains);
  }

  static bool isStandaloneTs(String? container, String? pathOrUrl) {
    const ts = {'ts', 'm2ts', 'mpegts'};
    final ext = _extractContainer(container, pathOrUrl);
    if (ext.isEmpty) return false;
    return ext.split(RegExp(r'[,/;\s]+')).any(ts.contains);
  }

  Future<String?> prepare({
    required bool fastProbe,
    bool skipMkvStartTime = false,
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
  }) {
    final result = _tail.then(
      (_) => _prepare(fastProbe, skipMkvStartTime, read, write),
    );
    _tail = result.then<void>((_) {}, onError: (Object _) {});
    return result;
  }

  Future<String?> _prepare(
    bool fastProbe,
    bool skipMkvStartTime,
    Future<String> Function(String) read,
    Future<void> Function(String, String) write,
  ) async {
    const key = 'demuxer-lavf-probe-info';
    const mkvKey = 'demuxer-mkv-probe-start-time';
    final applied = <String>[];
    if (!fastProbe) {
      if (_original != null) {
        try {
          await write(key, _original!);
        } catch (_) {}
        _original = null;
      }
    } else if (_original == null) {
      try {
        final previous = await read('options/$key');
        if (previous != 'auto') {
          await write(key, 'auto');
          if (await read('options/$key') == 'auto') {
            _original = previous;
            applied.add('$key=auto');
          }
        }
      } catch (_) {}
    }
    if (!skipMkvStartTime) {
      if (_originalMkvStart != null) {
        try {
          await write(mkvKey, _originalMkvStart!);
        } catch (_) {}
        _originalMkvStart = null;
      }
    } else if (_originalMkvStart == null) {
      try {
        final previous = await read('options/$mkvKey');
        if (previous != 'no') {
          await write(mkvKey, 'no');
          if (await read('options/$mkvKey') == 'no') {
            _originalMkvStart = previous;
            applied.add('$mkvKey=no');
          }
        }
      } catch (_) {}
    }
    if (applied.isEmpty) return null;
    return '普通封装启用快速流探测（${applied.join('，')}），减少多余网络探测往返';
  }
}

/// Applies safe, fast demuxer probing strictly for Blu-ray discs while keeping
/// probesize at 4 MiB so TrueHD Atmos, Blu-ray LPCM (pcm_bluray), and Dolby
/// Vision Profile 7 RPU side-data stay intact. Restores original values before
/// opening ordinary media so VFR MP4/MKV streams are never affected.
class DiscFastDemuxSetup {
  String? _origProbeSize;
  String? _origAnalyzeDuration;
  bool _fpsProbeAppended = false;
  Future<void> _tail = Future.value();

  static const int safeDiscProbeBytes = 4 * 1024 * 1024;
  static const String fastDiscAnalyzeDuration = '0.8';

  Future<String?> prepare({
    required bool disc,
    required bool hasPlaylistTimeline,
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
    required Future<void> Function(List<String>) command,
  }) {
    final result = _tail.then(
      (_) => _prepare(disc, hasPlaylistTimeline, read, write, command),
    );
    _tail = result.then<void>((_) {}, onError: (Object _) {});
    return result;
  }

  Future<String?> _prepare(
    bool disc,
    bool hasPlaylistTimeline,
    Future<String> Function(String) read,
    Future<void> Function(String, String) write,
    Future<void> Function(List<String>) command,
  ) async {
    if (!disc) {
      if (_origProbeSize != null) {
        try {
          await write('demuxer-lavf-probesize', _origProbeSize!);
        } catch (_) {}
        _origProbeSize = null;
      }
      if (_origAnalyzeDuration != null) {
        try {
          await write('demuxer-lavf-analyzeduration', _origAnalyzeDuration!);
        } catch (_) {}
        _origAnalyzeDuration = null;
      }
      if (_fpsProbeAppended) {
        try {
          await command(['change-list', 'demuxer-lavf-o', 'remove', 'fpsprobesize']);
        } catch (_) {}
        _fpsProbeAppended = false;
      }
      return null;
    }

    final applied = <String>[];
    if (_origProbeSize == null) {
      try {
        final prev = await read('options/demuxer-lavf-probesize');
        await write('demuxer-lavf-probesize', '$safeDiscProbeBytes');
        if (await read('options/demuxer-lavf-probesize') == '$safeDiscProbeBytes') {
          _origProbeSize = prev;
          applied.add('probesize=4MiB');
        }
      } catch (_) {}
    }
    if (_origAnalyzeDuration == null) {
      try {
        final prev = await read('options/demuxer-lavf-analyzeduration');
        await write('demuxer-lavf-analyzeduration', fastDiscAnalyzeDuration);
        final confirmed = await read('options/demuxer-lavf-analyzeduration');
        if (double.tryParse(confirmed)?.toStringAsFixed(1) == '0.8') {
          _origAnalyzeDuration = prev;
          applied.add('analyzeduration=0.8s');
        }
      } catch (_) {}
    }
    if (hasPlaylistTimeline && !_fpsProbeAppended) {
      try {
        final prev = await read('options/demuxer-lavf-o');
        if (!prev.contains('fpsprobesize')) {
          await command(['change-list', 'demuxer-lavf-o', 'append', 'fpsprobesize=0']);
          if ((await read('options/demuxer-lavf-o')).contains('fpsprobesize=0')) {
            _fpsProbeAppended = true;
            applied.add('fpsprobesize=0');
          }
        }
      } catch (_) {}
    }
    if (applied.isEmpty) return null;
    return '原盘快速解复用探测（${applied.join('，')}；保底 4 MiB 保护 TrueHD/LPCM/杜比 RPU）';
  }
}
