import 'dart:convert';
import 'package:flutter/foundation.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'models.dart';
import 'image_loading.dart';

enum LibraryDisplay {
  posters('海报墙', '海报下显示片名和年份，图上显示评分'),
  standard('图文列表', '海报旁显示影片简介');

  const LibraryDisplay(this.label, this.description);
  final String label, description;
}

enum PosterActionMode { menu, longPress }

extension PosterActionModeLabel on PosterActionMode {
  String get label => this == PosterActionMode.longPress ? '长按' : '三点';
}

class InterfacePreferences extends ChangeNotifier {
  InterfacePreferences(this.prefs);
  final SharedPreferences prefs;
  PosterActionMode get posterActionMode =>
      prefs.getString('yingyu.ui.posterActions.v1') == 'longPress'
      ? PosterActionMode.longPress
      : PosterActionMode.menu;
  Future<void> setPosterActionMode(PosterActionMode mode) async {
    if (!await prefs.setString('yingyu.ui.posterActions.v1', mode.name)) {
      throw const AppFailure('海报操作偏好保存失败');
    }
    notifyListeners();
  }

  LibraryDisplay get libraryDisplay =>
      LibraryDisplay.values
          .where(
            (value) =>
                value.name == prefs.getString('yingyu.ui.libraryDisplay.v1'),
          )
          .firstOrNull ??
      LibraryDisplay.posters;

  Future<void> setLibraryDisplay(LibraryDisplay value) async {
    if (!await prefs.setString('yingyu.ui.libraryDisplay.v1', value.name)) {
      throw const AppFailure('媒体库展示偏好保存失败');
    }
    notifyListeners();
  }

  // Zero disables only the rolling request quota, not pacing or concurrency.
  static const imageRequestLimits = [1, 2, 3, 0];
  int get imageRequestLimit {
    final value = prefs.getInt('yingyu.images.limit.v2');
    if (imageRequestLimits.contains(value)) return value!;
    return switch (prefs.getInt('yingyu.images.limit.v1')) {
      6 => 1,
      10 => 2,
      _ => 3,
    };
  }

  Future<void> setImageRequestLimit(int value) async {
    if (!imageRequestLimits.contains(value)) return;
    if (!await prefs.setInt('yingyu.images.limit.v2', value)) {
      throw const AppFailure('图片请求上限保存失败');
    }
    notifyListeners();
  }

  ImageLoadSpeed get imageLoadSpeed {
    final value = prefs.getString('yingyu.images.speed.v1');
    return ImageLoadSpeed.values.where((s) => s.name == value).firstOrNull ??
        ImageLoadSpeed.fast;
  }

  Future<void> setImageLoadSpeed(ImageLoadSpeed value) async {
    if (!await prefs.setString('yingyu.images.speed.v1', value.name)) {
      throw const AppFailure('图片加载速度保存失败');
    }
    notifyListeners();
  }

  int get actorCacheGB {
    final value = prefs.getInt('yingyu.people.gb.v1') ?? 1;
    return const [1, 3, 5].contains(value) ? value : 1;
  }

  Future<void> setActorCacheGB(int value) async {
    if (!const [1, 3, 5].contains(value)) return;
    if (!await prefs.setInt('yingyu.people.gb.v1', value)) {
      throw const AppFailure('演员缓存容量保存失败');
    }
    notifyListeners();
  }

  int get landscapeCacheGB {
    final value = prefs.getInt('yingyu.landscape.gb.v1') ?? 1;
    return const [1, 3, 5].contains(value) ? value : 1;
  }

  Future<void> setLandscapeCacheGB(int value) async {
    if (!const [1, 3, 5].contains(value)) return;
    if (!await prefs.setInt('yingyu.landscape.gb.v1', value)) {
      throw const AppFailure('横版海报缓存容量保存失败');
    }
    notifyListeners();
  }

  bool get prepareNext => prefs.getBool('yingyu.next.prepare.v1') ?? true;
  Future<void> setPrepareNext(bool value) async {
    if (!await prefs.setBool('yingyu.next.prepare.v1', value)) {
      throw const AppFailure('下一集准备设置保存失败');
    }
    notifyListeners();
  }

  int get cacheGB {
    final value = prefs.getInt('yingyu.images.gb.v1') ?? 5;
    return const [1, 5, 10].contains(value) ? value : 5;
  }

  static const imageAutoCleanChoices = {
    0: '从不自动清理',
    15: '15 天自动清理',
    30: '30 天自动清理',
    60: '60 天自动清理',
  };
  int get imageAutoCleanDays {
    final value = prefs.getInt('yingyu.images.autoCleanDays.v1');
    return imageAutoCleanChoices.containsKey(value) ? value! : 0;
  }

  Future<void> setImageAutoCleanDays(int value) async {
    if (!imageAutoCleanChoices.containsKey(value)) return;
    if (!await prefs.setInt('yingyu.images.autoCleanDays.v1', value)) {
      throw const AppFailure('自动清理偏好保存失败');
    }
    notifyListeners();
  }

  bool get reducedMotion =>
      prefs.getBool('yingyu.ui.reducedMotion.v1') ?? false;

  Future<void> setCacheGB(int value) async {
    if (!const [1, 5, 10].contains(value)) return;
    if (!await prefs.setInt('yingyu.images.gb.v1', value)) {
      throw const AppFailure('缓存容量保存失败');
    }
    notifyListeners();
  }

  Future<void> setReducedMotion(bool value) async {
    if (!await prefs.setBool('yingyu.ui.reducedMotion.v1', value)) {
      throw const AppFailure('动画偏好保存失败');
    }
    notifyListeners();
  }

  // --- Search history toggle & per-account storage ---
  bool get searchHistoryEnabled =>
      prefs.getBool('yingyu.search.historyEnabled.v1') ?? true;

  Future<void> setSearchHistoryEnabled(bool value) async {
    if (!await prefs.setBool('yingyu.search.historyEnabled.v1', value)) {
      throw const AppFailure('搜索历史设置保存失败');
    }
    notifyListeners();
  }

  static const int maxSearchHistoryItems = 16;
  String _historyStorageKey(String accountId) =>
      'yingyu.search.history.v1.${accountId.isEmpty ? "default" : accountId}';

  List<String> readSearchHistory(String accountId) {
    if (!searchHistoryEnabled) return const [];
    final raw = prefs.getString(_historyStorageKey(accountId));
    if (raw == null || raw.isEmpty) return const [];
    try {
      final decoded = jsonDecode(raw);
      if (decoded is List) {
        return [
          for (final item in decoded)
            if (item is String && item.trim().isNotEmpty) item.trim(),
        ].take(maxSearchHistoryItems).toList(growable: false);
      }
    } catch (_) {}
    return const [];
  }

  Future<void> recordSearchHistory(String accountId, String query) async {
    if (!searchHistoryEnabled) return;
    final clean = query.trim();
    if (clean.isEmpty) return;
    final current = readSearchHistory(accountId)
        .where((e) => e.toLowerCase() != clean.toLowerCase())
        .toList();
    current.insert(0, clean);
    if (current.length > maxSearchHistoryItems) {
      current.removeRange(maxSearchHistoryItems, current.length);
    }
    await prefs.setString(_historyStorageKey(accountId), jsonEncode(current));
    notifyListeners();
  }

  Future<void> clearSearchHistory(String accountId) async {
    await prefs.remove(_historyStorageKey(accountId));
    notifyListeners();
  }

  // --- Picture-in-Picture toggle ---
  bool get pipEnabled => prefs.getBool('yingyu.player.pipEnabled.v1') ?? true;

  Future<void> setPipEnabled(bool value) async {
    if (!await prefs.setBool('yingyu.player.pipEnabled.v1', value)) {
      throw const AppFailure('画中画设置保存失败');
    }
    notifyListeners();
  }

  // --- Default playback rate ---
  static final Map<double, String> defaultPlaybackRateChoices =
      Map<double, String>.unmodifiable(<double, String>{
        0.5: '0.5×',
        1.0: '1.0×（默认）',
        1.5: '1.5×',
        2.0: '2.0×',
        3.0: '3.0×',
        4.0: '4.0×',
      });

  static double normalizePlaybackRate(double value) {
    if (!value.isFinite) return 1.0;
    if (defaultPlaybackRateChoices.containsKey(value)) return value;
    // Smoothly migrate legacy saved values (0.75, 1.25, 1.75) to unified tiers.
    if (value < 0.75) return 0.5;
    if (value <= 1.1) return 1.0;
    if (value <= 1.6) return 1.5;
    if (value <= 2.5) return 2.0;
    if (value <= 3.5) return 3.0;
    return 4.0;
  }

  double get defaultPlaybackRate {
    final value = prefs.getDouble('yingyu.player.defaultSpeed.v1') ?? 1.0;
    return normalizePlaybackRate(value);
  }

  Future<void> setDefaultPlaybackRate(double value) async {
    final normalized = normalizePlaybackRate(value);
    if (!await prefs.setDouble('yingyu.player.defaultSpeed.v1', normalized)) {
      throw const AppFailure('默认倍速保存失败');
    }
    notifyListeners();
  }

  // --- Subtitle style & HDR anti-glare ---
  static const subtitleOpacityChoices = <int, String>{
    100: '100% 不透明',
    85: '85% 柔和',
    70: '70% 护眼',
    55: '55% 半透',
    40: '40% 极柔',
  };

  int get subtitleOpacity {
    final value = prefs.getInt('yingyu.subtitles.opacity.v1') ?? 100;
    return subtitleOpacityChoices.containsKey(value) ? value : 100;
  }

  Future<void> setSubtitleOpacity(int value) async {
    if (!subtitleOpacityChoices.containsKey(value)) return;
    if (!await prefs.setInt('yingyu.subtitles.opacity.v1', value)) {
      throw const AppFailure('字幕透明度保存失败');
    }
    notifyListeners();
  }

  static const subtitleColorChoices = <int, String>{
    0: '纯白',
    1: '柔白（85% 亮度）',
    2: '护眼灰白（70% 亮度）',
    3: '暖柔黄',
  };

  int get subtitleColorPreset {
    final value = prefs.getInt('yingyu.subtitles.colorPreset.v1') ?? 0;
    return subtitleColorChoices.containsKey(value) ? value : 0;
  }

  Future<void> setSubtitleColorPreset(int value) async {
    if (!subtitleColorChoices.containsKey(value)) return;
    if (!await prefs.setInt('yingyu.subtitles.colorPreset.v1', value)) {
      throw const AppFailure('字幕色彩保存失败');
    }
    notifyListeners();
  }

  static const subtitleHdrPeakChoices = <int, String>{
    0: '跟随片源',
    300: '柔和（300 nit）',
    203: '影院标准（203 nit）',
    150: '深夜护眼（150 nit）',
  };

  int get subtitleHdrPeak {
    final value = prefs.getInt('yingyu.subtitles.hdrPeak.v1') ?? 0;
    return subtitleHdrPeakChoices.containsKey(value) ? value : 0;
  }

  Future<void> setSubtitleHdrPeak(int value) async {
    if (!subtitleHdrPeakChoices.containsKey(value)) return;
    if (!await prefs.setInt('yingyu.subtitles.hdrPeak.v1', value)) {
      throw const AppFailure('HDR 字幕亮度保存失败');
    }
    notifyListeners();
  }

  static const sdrToHdrModeChoices = <int, String>{
    0: '关闭',
    1: '柔和（450 nit）',
    2: '标准（600 nit）',
  };

  int get sdrToHdrMode {
    final value = prefs.getInt('yingyu.video.sdrToHdr.v1') ?? 0;
    return sdrToHdrModeChoices.containsKey(value) ? value : 0;
  }

  Future<void> setSdrToHdrMode(int value) async {
    if (!sdrToHdrModeChoices.containsKey(value)) return;
    if (!await prefs.setInt('yingyu.video.sdrToHdr.v1', value)) {
      throw const AppFailure('SDR 转 HDR 设置保存失败');
    }
    notifyListeners();
  }

  /// libmpv `#AARRGGBB` foreground color matching current opacity & color preset.
  String get mpvSubtitleColor {
    final alpha = ((subtitleOpacity.clamp(20, 100) * 255) / 100)
        .round()
        .clamp(0, 255);
    final hexA = alpha.toRadixString(16).padLeft(2, '0').toUpperCase();
    final rgb = switch (subtitleColorPreset) {
      1 => 'D9D9D9',
      2 => 'B5B5B5',
      3 => 'EDE0A8',
      _ => 'FFFFFF',
    };
    return '#$hexA$rgb';
  }

  /// libmpv `#AARRGGBB` border color scaled proportionally with opacity.
  String get mpvSubtitleBorderColor {
    final alpha = ((subtitleOpacity.clamp(20, 100) * 215) / 100)
        .round()
        .clamp(0, 255);
    final hexA = alpha.toRadixString(16).padLeft(2, '0').toUpperCase();
    return '#${hexA}000000';
  }

  bool get hasCustomSubtitleStyle =>
      subtitleOpacity != 100 || subtitleColorPreset != 0;

  // --- Optional Audio Passthrough (Dolby / Atmos / TrueHD / DTS) ---
  bool get audioPassthrough =>
      prefs.getBool('yingyu.audio.passthrough.v1') ?? false;

  Future<void> setAudioPassthrough(bool value) async {
    if (!await prefs.setBool('yingyu.audio.passthrough.v1', value)) {
      throw const AppFailure('音频直通设置保存失败');
    }
    notifyListeners();
  }
}
