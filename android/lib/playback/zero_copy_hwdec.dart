/// Per-media zero-copy MediaCodec preference for ordinary Android playback.
///
/// Upstream `media_kit` defaults Android `hwdec` to `auto-safe`, which selects
/// copy-back (`mediacodec-copy`) on libmpv and copies every decoded frame from
/// hardware buffers to CPU RAM before re-uploading to OpenGL ES. For ordinary
/// non-disc, non-Dolby playback, preferring zero-copy `mediacodec` with
/// automatic `mediacodec-copy` fallback eliminates ~1.2 GB/s of 4K 10-bit DRAM
/// copy traffic while keeping seamless fallback for unsupported codecs/GPUs.
///
/// Blu-ray discs keep `auto-safe` so the pinned copy-mode missing-PTS ledger
/// stays intact; Dolby Vision uses its own `DolbyOutputSetup` transaction; and
/// explicit software mode (`no`, including emulators) is never overridden.
class ZeroCopyHwdecSetup {
  static const preferredValue = 'mediacodec,mediacodec-copy';

  /// Only standard 8-bit SDR streams are eligible for zero-copy `mediacodec`
  /// (`SurfaceTexture` / `GL_TEXTURE_EXTERNAL_OES`). HDR10, HLG, Dolby Vision,
  /// 10-bit HEVC/AV1, and streams with unknown metadata stay on `auto-safe`
  /// (`mediacodec-copy`) so Android vendor GPU drivers cannot double-tone-map,
  /// truncate 10-bit P010, or crush limited-range shadows into near-black.
  static bool isStreamEligible(List<Map<String, dynamic>> streams) {
    final videos = streams
        .where((s) => '${s['Type'] ?? ''}'.toLowerCase() == 'video')
        .toList();
    if (videos.isEmpty) return false;
    for (final video in videos) {
      final bitDepth = video['BitDepth'];
      if (bitDepth is num && bitDepth > 8) return false;
      final profile = '${video['Profile'] ?? ''}'.toLowerCase();
      if (profile.contains('10') ||
          profile.contains('12') ||
          profile.contains('rext') ||
          profile.contains('pq') ||
          profile.contains('hlg')) {
        return false;
      }
      final combined = [
        video['VideoRange'],
        video['VideoRangeType'],
        video['ColorTransfer'],
        video['ColorPrimaries'],
        video['ColorSpace'],
        video['Title'],
        video['DisplayTitle'],
      ].map((v) => '${v ?? ''}'.toLowerCase()).join(' ');
      if (combined.contains('hdr') ||
          combined.contains('pq') ||
          combined.contains('smpte2084') ||
          combined.contains('hlg') ||
          combined.contains('arib-std-b67') ||
          combined.contains('bt2020') ||
          combined.contains('bt.2020') ||
          combined.contains('dolby') ||
          combined.contains('dovi') ||
          combined.contains('10bit') ||
          combined.contains('10-bit')) {
        return false;
      }
    }
    return true;
  }

  /// True when a decoded frame's actual pixel format or transfer curve shows
  /// HDR or >8-bit video that must not stay on zero-copy `mediacodec`.
  static bool decodedFrameRequiresCopyMode(Map<String, String> decoded) {
    final gamma = (decoded['video-params/gamma'] ?? '').toLowerCase();
    if (const {'pq', 'hlg', 'smpte2084', 'arib-std-b67'}.contains(gamma)) {
      return true;
    }
    final primaries = (decoded['video-params/primaries'] ?? '').toLowerCase();
    if (primaries == 'bt.2020') return true;
    final matrix = (decoded['video-params/colormatrix'] ?? '').toLowerCase();
    if (matrix == 'dolbyvision') return true;
    final pixfmt = (decoded['video-dec-params/pixelformat'] ??
            decoded['video-out-params/pixelformat'] ??
            '')
        .toLowerCase();
    // Match true >8-bit component formats (p010/p012/p016, yuv420p10, etc.)
    // without falsely matching 8-bit 'nv12' / 'yv12' / 'yuv420p'.
    if (RegExp(r'(?:p010|p012|p016|p10|p12|p16|10le|10be|12le|12be|16le|16be)')
        .hasMatch(pixfmt)) {
      return true;
    }
    return false;
  }

  String? _saved;
  bool get active => _saved != null;

  Future<bool> prepare({
    required bool eligible,
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
  }) async {
    if (!eligible) {
      await restore(read: read, write: write);
      return false;
    }
    if (_saved != null) return true;
    try {
      final current = (await read('options/hwdec')).trim();
      // Only upgrade default copy-back safe mode. Preserve explicit software
      // mode ('no'), Dolby's 'auto', or any already-direct configuration.
      if (current != 'auto-safe') return false;
      await write('hwdec', preferredValue);
      final actual = (await read('options/hwdec')).trim();
      if (actual != preferredValue) {
        await write('hwdec', current);
        return false;
      }
      _saved = current;
      return true;
    } catch (_) {
      return false;
    }
  }

  Future<void> restore({
    required Future<String> Function(String) read,
    required Future<void> Function(String, String) write,
  }) async {
    final saved = _saved;
    if (saved == null) return;
    _saved = null;
    try {
      if ((await read('options/hwdec')).trim() != saved) {
        await write('hwdec', saved);
      }
    } catch (_) {
      // Never block media teardown or switching on optional hwdec cleanup.
    }
  }
}
