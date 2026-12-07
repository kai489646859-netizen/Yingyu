import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import '../core/accounts.dart';
import '../core/app_update.dart';
import '../core/browse_cache.dart';
import '../core/interface_preferences.dart';
import '../core/image_loading.dart';
import '../core/models.dart';
import '../core/settings_export.dart';
import '../core/settings_import.dart';
import '../core/storage_space.dart';
import '../core/store.dart';
import '../core/server_line_privacy.dart';
import 'server_line_privacy.dart';
import 'licenses.dart';
import 'logs.dart';
import 'poster.dart';
import 'style.dart';
import 'tablet_cinema.dart';
import 'surface.dart';
import 'offline_translation.dart';
import '../core/home_feed.dart';
import 'home_order.dart';
import 'settings_choice.dart';
import '../playback/cache_policy.dart';
import '../playback/danmaku_preferences.dart';
import '../playback/danmaku_settings.dart';
import '../playback/playback_report.dart';
import '../version.dart';
import 'release_notes.dart';

class SettingsPage extends StatefulWidget {
  const SettingsPage({
    super.key,
    required this.store,
    required this.browse,
    this.active = true,
    this.interfacePreferences,
    this.homeFeed,
    this.onOpenCacheManager,
  });
  final bool active;
  final InterfacePreferences? interfacePreferences;
  final HomeFeed? homeFeed;
  final AppStore store;
  final BrowseRepository browse;
  final Future<void> Function()? onOpenCacheManager;
  @override
  State<SettingsPage> createState() => _SettingsPageState();
}

class _SettingsPageState extends State<SettingsPage> {
  bool testingConnection = false;
  String? connectionResult;
  Future<void> testConnection() async {
    if (testingConnection || widget.browse.api.backgroundWork.paused) return;
    setState(() {
      testingConnection = true;
      connectionResult = null;
    });
    try {
      await widget.browse.api.testConnection();
      if (mounted) {
        setState(
          () => connectionResult =
              '连接正常 · ${widget.browse.api.connection.latencyMs ?? 0} ms',
        );
      }
    } catch (e) {
      if (mounted) setState(() => connectionResult = safeError(e));
    } finally {
      if (mounted) setState(() => testingConnection = false);
    }
  }

  late final preferences =
      widget.interfacePreferences ?? InterfacePreferences(widget.store.prefs);
  @override
  void dispose() {
    _phoneScroll.dispose();
    if (widget.interfacePreferences == null) preferences.dispose();
    super.dispose();
  }

  String? notice;
  String phoneCategory = '全部';
  int _entryEpoch = 0;
  final ScrollController _phoneScroll = ScrollController();

  @override
  void didUpdateWidget(covariant SettingsPage oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (widget.active && !oldWidget.active) {
      phoneCategory = '全部';
      _entryEpoch++;
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted && widget.active && _phoneScroll.hasClients) {
          _phoneScroll.jumpTo(0);
        }
      });
      unawaited(_refreshStorage());
    }
  }
  bool clearing = false;
  bool showAdvancedCache = false;
  StorageBreakdown? storageBreakdown;
  StoragePermissionSnapshot? storagePermissions;
  bool requestingPermissions = false;
  bool exportingSettings = false;
  bool importingSettings = false, applyingSettings = false;
  String? settingsExportStatus;
  String? settingsImportStatus;

  @override
  void initState() {
    super.initState();
    unawaited(_refreshStorage());
  }

  Future<void> _refreshStorage() async {
    final session = widget.browse.api.session;
    final offlineBytes = session == null
        ? 0
        : widget.store.offlineDownloads.totalStorageBytesForAccount(session);
    final results = await Future.wait<Object?>([
      StorageSpace.scanBreakdown(
        offlineVideosBytes: offlineBytes,
        videoCacheBytes: widget.store.videoCache.usedBytes,
        browseBytes: widget.browse.cache.estimatedBytes(),
      ),
      StorageSpace.permissionStatus(),
    ]);
    if (mounted) {
      setState(() {
        storageBreakdown = results[0] as StorageBreakdown;
        storagePermissions = results[1] as StoragePermissionSnapshot?;
      });
    }
  }

  Future<void> _handleStoragePermissions() async {
    if (requestingPermissions) return;
    setState(() => requestingPermissions = true);
    try {
      final before = storagePermissions;
      if (before != null && before.allGranted) {
        await StorageSpace.openAppSettings();
      } else {
        final after = await StorageSpace.requestPermissions();
        if (mounted && after != null) {
          setState(() {
            storagePermissions = after;
            notice = after.allGranted
                ? '媒体存储与通知权限已授权'
                : '部分权限未授予，可在系统应用设置中随时开启';
          });
          if (!after.allGranted && before != null && !before.allGranted) {
            await StorageSpace.openAppSettings();
          }
        }
      }
      await _refreshStorage();
    } finally {
      if (mounted) setState(() => requestingPermissions = false);
    }
  }

  int get _imageLoadProfile {
    if (preferences.imageRequestLimit == 0) return 2; // 极速
    if (preferences.imageLoadSpeed == ImageLoadSpeed.slow ||
        preferences.imageRequestLimit <= 1) {
      return 0; // 省流温和
    }
    return 1; // 均衡
  }

  Future<void> _setImageLoadProfile(int profile) => change(() async {
    switch (profile) {
      case 0: // 省流温和
        await preferences.setImageLoadSpeed(ImageLoadSpeed.slow);
        setImageLoadSpeed(ImageLoadSpeed.slow);
        await preferences.setImageRequestLimit(1);
        setImageRequestLimit(1);
      case 2: // 极速
        await preferences.setImageLoadSpeed(ImageLoadSpeed.fast);
        setImageLoadSpeed(ImageLoadSpeed.fast);
        await preferences.setImageRequestLimit(0);
        setImageRequestLimit(0);
      default: // 均衡
        await preferences.setImageLoadSpeed(ImageLoadSpeed.fast);
        setImageLoadSpeed(ImageLoadSpeed.fast);
        await preferences.setImageRequestLimit(3);
        setImageRequestLimit(3);
    }
  });

  Future<void> _setUnifiedImageCacheGB(int gb) => change(() async {
    await preferences.setCacheGB(gb);
    await imageCacheBudget.setLimit(gb * imageGB);
    final subGb = gb >= 10 ? 5 : (gb >= 5 ? 3 : 1);
    await preferences.setActorCacheGB(subGb);
    await actorCacheBudget.setLimit(subGb * imageGB);
    await preferences.setLandscapeCacheGB(subGb);
    await landscapeCacheBudget.setLimit(subGb * imageGB);
    unawaited(_refreshStorage());
  });

  Future<void> _clearAllTempCaches() async {
    if (clearing || applyingSettings || importingSettings) return;
    final ok = await showCupertinoDialog<bool>(
      context: context,
      builder: (context) => CupertinoAlertDialog(
        title: const Text('一键清理临时缓存？'),
        content: const Text(
          '将清理海报/大图/演员图片、浏览资料与播放片段缓存。已下载的离线影片、账号与观看进度会完整保留。',
        ),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDestructiveAction: true,
            onPressed: () => Navigator.pop(context, true),
            child: const Text('确认清理'),
          ),
        ],
      ),
    );
    if (ok != true || !mounted) return;
    setState(() => clearing = true);
    try {
      await Future.wait([
        posterCache.emptyCache(),
        artworkCache.emptyCache(),
        landscapeCache.emptyCache(),
        actorCache.emptyCache(),
        widget.browse.cache.clear(),
        widget.store.videoCache.clear(),
        StorageSpace.clearDiscMetaCache(),
      ]);
      if (mounted) {
        setState(() => notice = '已一键清理所有临时缓存（离线影片与进度已保留）');
      }
      await _refreshStorage();
    } catch (e) {
      if (mounted) setState(() => notice = safeError(e));
    } finally {
      if (mounted) setState(() => clearing = false);
    }
  }

  Future<void> exportSettings() async {
    if (exportingSettings || importingSettings) return;
    setState(() {
      exportingSettings = true;
      settingsExportStatus = null;
    });
    try {
      final saved = await SettingsExport.save(
        widget.store,
        preferences,
        widget.browse.preferences,
      );
      if (mounted) {
        setState(() => settingsExportStatus = saved ? '已保存设置文件' : '已取消导出');
      }
    } catch (_) {
      if (mounted) setState(() => settingsExportStatus = '设置文件保存失败，请重试');
    } finally {
      if (mounted) setState(() => exportingSettings = false);
    }
  }

  Future<void> importSettings() async {
    if (importingSettings || exportingSettings || clearing) return;
    setState(() {
      importingSettings = true;
      settingsImportStatus = null;
    });
    try {
      final bytes = await SettingsImport.choose();
      if (!mounted) return;
      if (bytes == null) {
        setState(() => settingsImportStatus = '已取消导入');
        return;
      }
      final plan = SettingsImport.parse(
        bytes,
        widget.store,
        preferences,
        widget.browse.preferences,
      );
      if (plan.changeCount == 0) {
        setState(() => settingsImportStatus = '文件中的设置与当前一致');
        return;
      }
      final accepted = await showCupertinoDialog<bool>(
        context: context,
        builder: (context) => CupertinoAlertDialog(
          title: const Text('导入映屿设置？'),
          content: const Text('将应用文件中的全局偏好。账号和观看记录保留在本机。'),
          actions: [
            CupertinoDialogAction(
              onPressed: () => Navigator.pop(context, false),
              child: const Text('取消'),
            ),
            CupertinoDialogAction(
              onPressed: () => Navigator.pop(context, true),
              child: const Text('导入'),
            ),
          ],
        ),
      );
      if (!mounted) return;
      if (accepted != true) {
        setState(() => settingsImportStatus = '已取消导入');
        return;
      }
      setState(() => applyingSettings = true);
      final before = (
        preferences.cacheGB,
        preferences.actorCacheGB,
        preferences.landscapeCacheGB,
        preferences.imageAutoCleanDays,
      );
      await plan.apply();
      setImageLoadSpeed(preferences.imageLoadSpeed);
      setImageRequestLimit(preferences.imageRequestLimit);
      try {
        if (preferences.cacheGB != before.$1) {
          await imageCacheBudget.setLimit(preferences.cacheGB * imageGB);
        }
        if (preferences.actorCacheGB != before.$2) {
          await actorCacheBudget.setLimit(preferences.actorCacheGB * imageGB);
        }
        if (preferences.landscapeCacheGB != before.$3) {
          await landscapeCacheBudget.setLimit(
            preferences.landscapeCacheGB * imageGB,
          );
        }
        if (preferences.imageAutoCleanDays != before.$4) {
          await imageCacheBudget.setAutoCleanDays(
            preferences.imageAutoCleanDays,
          );
        }
        if (mounted) setState(() => settingsImportStatus = '已导入设置');
      } catch (_) {
        if (mounted) {
          setState(() => settingsImportStatus = '设置已导入，缓存配置将在下次启动生效');
        }
      }
    } on FormatException {
      if (mounted) {
        setState(() => settingsImportStatus = '设置文件不是有效的 UTF-8 JSON');
      }
    } on AppFailure catch (error) {
      if (mounted) setState(() => settingsImportStatus = safeError(error));
    } catch (_) {
      if (mounted) setState(() => settingsImportStatus = '无法读取设置文件，请重试');
    } finally {
      if (mounted) {
        setState(() {
          importingSettings = false;
          applyingSettings = false;
        });
      }
    }
  }

  Future<void> change(Future<void> Function() action) async {
    if (applyingSettings) return;
    try {
      await action();
      if (mounted) setState(() => notice = null);
    } catch (e) {
      if (mounted) setState(() => notice = safeError(e));
    }
  }

  Future<void> clear(String name, Future<void> Function() action) async {
    if (applyingSettings) return;
    final confirmed = await showCupertinoDialog<bool>(
      context: context,
      builder: (context) => CupertinoAlertDialog(
        title: Text('清理$name？'),
        content: const Text('清理后需要重新加载对应内容。账户、观看进度和播放偏好会保留。'),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDestructiveAction: true,
            onPressed: () => Navigator.pop(context, true),
            child: const Text('确认清理'),
          ),
        ],
      ),
    );
    if (!mounted || confirmed != true) return;
    setState(() => clearing = true);
    try {
      await action();
      if (mounted) {
        setState(() => notice = widget.browse.cache.warning ?? '$name已清理');
      }
      await _refreshStorage();
    } catch (e) {
      if (mounted) setState(() => notice = safeError(e));
    } finally {
      if (mounted) setState(() => clearing = false);
    }
  }

  Widget _buildSubtitlePreview(BuildContext context) {
    final alpha = (preferences.subtitleOpacity.clamp(20, 100) / 100.0);
    final baseColor = switch (preferences.subtitleColorPreset) {
      1 => const Color(0xFFD9D9D9),
      2 => const Color(0xFFB5B5B5),
      3 => const Color(0xFFEDE0A8),
      _ => Colors.white,
    };
    final peakText =
        InterfacePreferences.subtitleHdrPeakChoices[preferences
            .subtitleHdrPeak] ??
        '跟随片源';
    return Padding(
      padding: const EdgeInsets.fromLTRB(16, 12, 16, 10),
      child: Container(
        key: const Key('subtitle-style-preview'),
        width: double.infinity,
        padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 12),
        decoration: BoxDecoration(
          gradient: const LinearGradient(
            colors: [Color(0xFF101319), Color(0xFF1A202B)],
          ),
          borderRadius: BorderRadius.circular(14),
          border: Border.all(color: Colors.white.withValues(alpha: 0.10)),
        ),
        child: Column(
          children: [
            Text(
              '这是一段实时字幕样式预览 · Subtitle Preview',
              textAlign: TextAlign.center,
              style: TextStyle(
                fontSize: 14.5,
                fontWeight: FontWeight.w600,
                color: baseColor.withValues(alpha: alpha),
                shadows: [
                  Shadow(
                    color: Colors.black.withValues(alpha: alpha * 0.85),
                    blurRadius: 4,
                    offset: const Offset(0, 1),
                  ),
                ],
              ),
            ),
            const SizedBox(height: 6),
            Text(
              '不透明度 ${preferences.subtitleOpacity}% · HDR 亮度上限：$peakText',
              style: TextStyle(
                fontSize: 11.5,
                color: Colors.white.withValues(alpha: 0.56),
              ),
            ),
          ],
        ),
      ),
    );
  }

  Widget _buildStorageOverviewCard(BuildContext context) {
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final text = labelColor(context);
    final muted = secondaryColor(context);
    final snap = storageBreakdown;
    final offlineBytes = snap?.offlineVideosBytes ?? 0;
    final videoBytes = snap?.videoCacheBytes ?? widget.store.videoCache.usedBytes;
    final imageBytes = snap?.totalImagesBytes ?? 0;
    final otherBytes = (snap?.browseBytes ?? 0) + (snap?.otherBytes ?? 0);
    final totalApp = offlineBytes + videoBytes + imageBytes + otherBytes;
    final disk = snap?.disk;
    final lowSpace = disk?.isLow == true;
    final totalRef = (disk != null && disk.valid)
        ? disk.totalBytes
        : totalApp.clamp(1, 1 << 60);
    int segFlex(int b) => ((b / totalRef) * 1000).round().clamp(1, 1000);

    Widget dot(Color color, String label) => Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        Container(
          width: 7,
          height: 7,
          decoration: BoxDecoration(color: color, shape: BoxShape.circle),
        ),
        const SizedBox(width: 5),
        Text(label, style: TextStyle(fontSize: 12, color: muted)),
      ],
    );

    return Padding(
      padding: const EdgeInsets.fromLTRB(16, 14, 16, 12),
      child: Column(
        key: const Key('settings-storage-overview'),
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Icon(
                CupertinoIcons.tray_full_fill,
                size: 18,
                color: lowSpace ? Colors.orange : text,
              ),
              const SizedBox(width: 8),
              Expanded(
                child: Text(
                  '映屿占用 ${StorageSpace.formatBytes(totalApp)}',
                  style: TextStyle(
                    fontSize: 15,
                    fontWeight: FontWeight.w700,
                    color: text,
                  ),
                ),
              ),
              if (disk != null && disk.valid)
                Text(
                  '设备剩余 ${StorageSpace.formatBytes(disk.availableBytes)}',
                  style: TextStyle(
                    fontSize: 12.5,
                    fontWeight: FontWeight.w600,
                    color: lowSpace ? Colors.orange : muted,
                  ),
                ),
            ],
          ),
          const SizedBox(height: 10),
          ClipRRect(
            borderRadius: BorderRadius.circular(5),
            child: Container(
              height: 8,
              color: isDark
                  ? Colors.white.withValues(alpha: 0.10)
                  : Colors.black.withValues(alpha: 0.08),
              child: Row(
                children: [
                  if (offlineBytes > 0)
                    Flexible(
                      flex: segFlex(offlineBytes),
                      child: Container(color: const Color(0xFF4C9BFF)),
                    ),
                  if (videoBytes > 0)
                    Flexible(
                      flex: segFlex(videoBytes),
                      child: Container(color: const Color(0xFF34C759)),
                    ),
                  if (imageBytes > 0)
                    Flexible(
                      flex: segFlex(imageBytes),
                      child: Container(color: const Color(0xFFFFB340)),
                    ),
                  if (otherBytes > 0)
                    Flexible(
                      flex: segFlex(otherBytes),
                      child: Container(color: const Color(0xFFAF7CFF)),
                    ),
                  const Spacer(flex: 120),
                ],
              ),
            ),
          ),
          const SizedBox(height: 10),
          Wrap(
            spacing: 12,
            runSpacing: 6,
            children: [
              dot(const Color(0xFF4C9BFF), '离线影片 ${StorageSpace.formatBytes(offlineBytes)}'),
              dot(const Color(0xFF34C759), '播放片段 ${StorageSpace.formatBytes(videoBytes)}'),
              dot(const Color(0xFFFFB340), '图片海报 ${StorageSpace.formatBytes(imageBytes)}'),
              dot(const Color(0xFFAF7CFF), '其他 ${StorageSpace.formatBytes(otherBytes)}'),
            ],
          ),
          if (lowSpace) ...[
            const SizedBox(height: 8),
            Text(
              '设备剩余空间低于 2 GB 安全余量，下载与缓存写入将自动保护。',
              style: TextStyle(
                fontSize: 12,
                fontWeight: FontWeight.w600,
                color: Colors.orange.shade400,
              ),
            ),
          ],
          const SizedBox(height: 12),
          Wrap(
            spacing: 10,
            runSpacing: 8,
            children: [
              if (widget.onOpenCacheManager != null)
                CupertinoButton(
                  padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 7),
                  minimumSize: const Size(0, 34),
                  color: isDark ? Colors.white : const Color(0xFF181C22),
                  borderRadius: BorderRadius.circular(17),
                  onPressed: () => widget.onOpenCacheManager!.call().then((_) {
                    if (mounted) unawaited(_refreshStorage());
                  }),
                  child: Text(
                    '管理缓存视频 ›',
                    style: TextStyle(
                      fontSize: 13,
                      fontWeight: FontWeight.w700,
                      color: isDark ? const Color(0xFF12151B) : Colors.white,
                    ),
                  ),
                ),
              CupertinoButton(
                padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 7),
                minimumSize: const Size(0, 34),
                color: isDark
                    ? Colors.white.withValues(alpha: 0.10)
                    : Colors.black.withValues(alpha: 0.07),
                borderRadius: BorderRadius.circular(17),
                onPressed: clearing ? null : _clearAllTempCaches,
                child: Text(
                  clearing ? '清理中…' : '一键清理临时缓存',
                  style: TextStyle(
                    fontSize: 13,
                    fontWeight: FontWeight.w600,
                    color: text,
                  ),
                ),
              ),
            ],
          ),
        ],
      ),
    );
  }

  Widget _subHeader(BuildContext context, String text) => SizedBox(
    width: double.infinity,
    child: Padding(
      padding: const EdgeInsets.fromLTRB(16, 14, 16, 6),
      child: Text(
        text,
        textAlign: TextAlign.left,
        style: TextStyle(
          fontSize: 12,
          fontWeight: FontWeight.w700,
          letterSpacing: 0.4,
          color: secondaryColor(context),
        ),
      ),
    ),
  );

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: Listenable.merge([
      widget.store,
      widget.browse.preferences,
      preferences,
      imageCacheBudget,
      actorCacheBudget,
      landscapeCacheBudget,
      widget.browse.api.connection,
      widget.browse.api.backgroundWork,
    ]),
    builder: (context, _) => layout(
      context,
      children: [
        if (notice != null)
          Padding(padding: const EdgeInsets.all(20), child: Text(notice!)),
        // 1. 观影与播放
        SettingsGroup(
          title: '观影与播放',
          footer: '音轨默认沿用影片主轨，手动切换后自动记忆。所有画质与 HDR 选项下次播放生效。',
          children: [
            _subHeader(context, '画面与 HDR'),
            SettingsRow(
              '原生 HDR 输出',
              icon: CupertinoIcons.sun_max,
              subtitle: widget.store.nativeHdr
                  ? '已开启 · 4K HDR10 / HLG / 杜比原盘与流媒体优先原生 HDR'
                  : '关闭 · 按当前屏幕自动柔和映射',
              onTap: () => change(
                () => widget.store.setNativeHdr(!widget.store.nativeHdr),
              ),
              trailing: CupertinoSwitch(
                value: widget.store.nativeHdr,
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                onChanged: (value) =>
                    change(() => widget.store.setNativeHdr(value)),
              ),
            ),
            SettingsChoice<int>(
              id: 'sdr-to-hdr-mode',
              title: 'SDR 增强转 HDR（实验）',
              icon: CupertinoIcons.sparkles,
              value: preferences.sdrToHdrMode,
              choices: InterfacePreferences.sdrToHdrModeChoices,
              reducedMotion: preferences.reducedMotion,
              subtitle:
                  '${InterfacePreferences.sdrToHdrModeChoices[preferences.sdrToHdrMode]} · 含 1080p 蓝光原盘，仅在支持 HDR 的屏幕生效',
              onChanged: (value) =>
                  change(() => preferences.setSdrToHdrMode(value)),
            ),
            _subHeader(context, '字幕与护眼'),
            _buildSubtitlePreview(context),
            SettingsRow(
              '自动选择字幕',
              onTap: () => change(
                () =>
                    widget.store.setAutoSubtitles(!widget.store.autoSubtitles),
              ),
              icon: CupertinoIcons.captions_bubble,
              subtitle: '优先简体中文，手动选择或关闭的记忆优先',
              trailing: CupertinoSwitch(
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                value: widget.store.autoSubtitles,
                onChanged: (value) =>
                    change(() => widget.store.setAutoSubtitles(value)),
              ),
            ),
            SettingsChoice<int>(
              id: 'subtitle-color',
              title: '字幕色彩与亮度',
              value: preferences.subtitleColorPreset,
              choices: InterfacePreferences.subtitleColorChoices,
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.textformat,
              subtitle:
                  InterfacePreferences.subtitleColorChoices[preferences
                      .subtitleColorPreset] ??
                  '纯白',
              onChanged: (value) =>
                  change(() => preferences.setSubtitleColorPreset(value)),
            ),
            SettingsChoice<int>(
              id: 'subtitle-opacity',
              title: '字幕不透明度',
              value: preferences.subtitleOpacity,
              choices: InterfacePreferences.subtitleOpacityChoices,
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.circle_lefthalf_fill,
              subtitle:
                  InterfacePreferences.subtitleOpacityChoices[preferences
                      .subtitleOpacity] ??
                  '100% 不透明',
              onChanged: (value) =>
                  change(() => preferences.setSubtitleOpacity(value)),
            ),
            SettingsChoice<int>(
              id: 'subtitle-hdr-peak',
              title: 'HDR 字幕峰值亮度',
              value: preferences.subtitleHdrPeak,
              choices: InterfacePreferences.subtitleHdrPeakChoices,
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.sun_min,
              subtitle:
                  '${InterfacePreferences.subtitleHdrPeakChoices[preferences.subtitleHdrPeak] ?? '跟随片源'} · 防止 HDR 片源字幕刺眼',
              onChanged: (value) =>
                  change(() => preferences.setSubtitleHdrPeak(value)),
            ),
            _subHeader(context, '声音与弹幕'),
            SettingsRow(
              '音量均衡',
              icon: CupertinoIcons.waveform,
              subtitle: widget.store.audioBalanceEnabled
                  ? '已开启（${widget.store.audioBalance.label}）· 播放中可随时调档'
                  : '平衡人声与大动态音效，夜间观影更舒适',
              onTap: () => change(
                () => widget.store.setAudioBalanceEnabled(
                  !widget.store.audioBalanceEnabled,
                ),
              ),
              trailing: CupertinoSwitch(
                value: widget.store.audioBalanceEnabled,
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                onChanged: (value) =>
                    change(() => widget.store.setAudioBalanceEnabled(value)),
              ),
            ),
            SettingsRow(
              '外接功放直通（全景声 / DTS）',
              icon: CupertinoIcons.hifispeaker,
              subtitle: preferences.audioPassthrough
                  ? '已开启源码直通（AC3 / E-AC3 / Atmos / TrueHD / DTS）'
                  : '仅外接功放或回音壁时开启；手机/平板直出请保持关闭',
              onTap: () => change(
                () => preferences.setAudioPassthrough(
                  !preferences.audioPassthrough,
                ),
              ),
              trailing: CupertinoSwitch(
                key: const Key('audio-passthrough-switch'),
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                value: preferences.audioPassthrough,
                onChanged: (value) =>
                    change(() => preferences.setAudioPassthrough(value)),
              ),
            ),
            SettingsRow(
              '弹幕设置',
              icon: CupertinoIcons.chat_bubble,
              subtitle: '显示样式、自动匹配、精选过滤与弹幕来源',
              onTap: () => showSurface<void>(
                context,
                (_) => DanmakuSettings(
                  initial: DanmakuPreferences.read(widget.store.prefs),
                  onChanged: (value) async {
                    await value.save(widget.store.prefs);
                  },
                ),
              ),
            ),
            _subHeader(context, '播放习惯'),
            SettingsChoice<double>(
              id: 'default-speed',
              title: '默认播放倍速',
              value: preferences.defaultPlaybackRate,
              choices: InterfacePreferences.defaultPlaybackRateChoices,
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.speedometer,
              subtitle:
                  InterfacePreferences.defaultPlaybackRateChoices[preferences
                      .defaultPlaybackRate] ??
                  '1.0×（默认）',
              onChanged: (value) =>
                  change(() => preferences.setDefaultPlaybackRate(value)),
            ),
            SettingsChoice<int>(
              id: 'hold-speed',
              title: '长按播放倍速',
              value: widget.store.holdSpeed,
              choices: const {3: '3 倍速', 2: '2 倍速'},
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.forward_fill,
              subtitle: '${widget.store.holdSpeed} 倍速 · 松手恢复原速度',
              onChanged: (value) =>
                  change(() => widget.store.setHoldSpeed(value)),
            ),
            SettingsRow(
              '自动播放下一集',
              onTap: () => change(
                () => widget.store.setAutoNext(!widget.store.autoNext),
              ),
              subtitle: '支持跨季连播，不会提前读取下一集影片',
              icon: CupertinoIcons.forward_end,
              trailing: CupertinoSwitch(
                value: widget.store.autoNext,
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                onChanged: (value) =>
                    change(() => widget.store.setAutoNext(value)),
              ),
            ),
            SettingsRow(
              '画中画播放',
              icon: CupertinoIcons.rectangle_on_rectangle,
              subtitle: '开启后播放页顶部显示浮窗按钮',
              onTap: () => change(
                () => preferences.setPipEnabled(!preferences.pipEnabled),
              ),
              trailing: CupertinoSwitch(
                key: const Key('pip-enabled-switch'),
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                value: preferences.pipEnabled,
                onChanged: (value) =>
                    change(() => preferences.setPipEnabled(value)),
              ),
            ),
          ],
        ),
        // 2. 界面与外观
        SettingsGroup(
          title: '界面与外观',
          children: [
            Padding(
              padding: const EdgeInsets.fromLTRB(16, 14, 16, 12),
              child: SizedBox(
                width: double.infinity,
                child: CupertinoSlidingSegmentedControl<ThemeMode>(
                  groupValue: widget.store.theme,
                  children: const {
                    ThemeMode.system: Text('跟随系统'),
                    ThemeMode.light: Text('浅色'),
                    ThemeMode.dark: Text('深色'),
                  },
                  onValueChanged: (value) {
                    if (value != null) {
                      change(() => widget.store.setTheme(value));
                    }
                  },
                ),
              ),
            ),
            if (widget.homeFeed != null)
              SettingsAction(
                id: 'home-section-order',
                title: '首页分区排序',
                actionLabel: '调整顺序',
                reducedMotion: preferences.reducedMotion,
                subtitle: '拖动调整最新影视分区顺序，继续观看保持顶部',
                icon: CupertinoIcons.sort_down,
                onAction: () => showSurface<void>(
                  context,
                  (_) => HomeOrderPage(feed: widget.homeFeed!),
                ),
              ),
            if (!phoneLayout(context))
              SettingsChoice<LibraryDisplay>(
                id: 'library-display-setting',
                title: '媒体库展示',
                value: preferences.libraryDisplay,
                choices: {
                  for (final value in LibraryDisplay.values) value: value.label,
                },
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.square_grid_2x2,
                subtitle:
                    '${preferences.libraryDisplay.label} · ${preferences.libraryDisplay.description}',
                onChanged: (value) =>
                    change(() => preferences.setLibraryDisplay(value)),
              ),
            SettingsChoice<PosterActionMode>(
              id: 'poster-actions-setting',
              title: '海报操作方式',
              value: preferences.posterActionMode,
              choices: {
                for (final mode in PosterActionMode.values) mode: mode.label,
              },
              subtitle: preferences.posterActionMode.label,
              icon: CupertinoIcons.hand_point_right,
              reducedMotion: preferences.reducedMotion,
              onChanged: (mode) =>
                  change(() => preferences.setPosterActionMode(mode)),
            ),
            SettingsRow(
              '减少动画',
              onTap: () => change(
                () => preferences.setReducedMotion(!preferences.reducedMotion),
              ),
              icon: CupertinoIcons.sparkles,
              subtitle: '减少页面切换与背景过渡动效',
              trailing: CupertinoSwitch(
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                value: preferences.reducedMotion,
                onChanged: (value) =>
                    change(() => preferences.setReducedMotion(value)),
              ),
            ),
          ],
        ),
        // 3. 存储与缓存
        SettingsGroup(
          title: '存储与缓存',
          footer: '底层自动优先保留高频海报、优先淘汰冷大图与演员照；一键清理临时缓存绝不删除已下载的离线影片、账号与进度。',
          children: [
            _buildStorageOverviewCard(context),
            if (storagePermissions != null)
              SettingsAction(
                id: 'storage-permissions',
                title: '存储与通知权限',
                actionLabel: storagePermissions!.allGranted ? '管理' : '去授权',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.lock_shield,
                subtitle: storagePermissions!.allGranted
                    ? '已授权 · 应用内置缓存与离线下载提醒均已就绪'
                    : '应用内置缓存已自动可用；授予媒体与通知权限可支持后台下载进度提醒',
                enabled: !requestingPermissions,
                onAction: _handleStoragePermissions,
              ),
            SettingsChoice<int>(
              id: 'cache-limit',
              title: '图片总缓存上限',
              value: preferences.cacheGB,
              choices: const {1: '1 GB', 5: '5 GB', 10: '10 GB'},
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.archivebox,
              subtitle: '${preferences.cacheGB} GB · 统一管理海报墙、横图、详情大图与演员照',
              onChanged: _setUnifiedImageCacheGB,
            ),
            SettingsChoice<int>(
              id: 'image-load-profile',
              title: '图片加载策略',
              icon: CupertinoIcons.photo,
              value: _imageLoadProfile,
              choices: const {
                0: '省流温和',
                1: '均衡推荐',
                2: '极速多并发',
              },
              reducedMotion: preferences.reducedMotion,
              subtitle: switch (_imageLoadProfile) {
                0 => '省流温和 · 降低服务器请求频率',
                2 => '极速多并发 · 最高 6 并发快速出图（限流自动退避）',
                _ => '均衡推荐 · 兼顾首屏出图与服务器负载',
              },
              onChanged: _setImageLoadProfile,
            ),
            SettingsChoice<int>(
              id: 'playback-cache-limit',
              title: '视频缓存上限',
              value: widget.store.playbackCacheGB,
              choices: playbackCacheChoices,
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.film,
              subtitle: widget.store.playbackCacheGB == 0
                  ? '不缓存 · 仅临时缓冲，退出视频后清理'
                  : '${playbackCacheChoices[widget.store.playbackCacheGB]} · 自动留足 2 GB 设备安全余量',
              onChanged: (value) =>
                  change(() => widget.store.setPlaybackCacheGB(value)),
            ),
            SettingsChoice<int>(
              id: 'image-auto-clean',
              reducedMotion: preferences.reducedMotion,
              title: '冷图自动清理',
              subtitle:
                  '${InterfacePreferences.imageAutoCleanChoices[preferences.imageAutoCleanDays]} · 仅清理久未使用的详情大图，保留常用海报',
              icon: CupertinoIcons.calendar,
              value: preferences.imageAutoCleanDays,
              choices: InterfacePreferences.imageAutoCleanChoices,
              enabled: !clearing,
              onChanged: (value) => change(() async {
                await preferences.setImageAutoCleanDays(value);
                await imageCacheBudget.setAutoCleanDays(value);
              }),
            ),
            SettingsRow(
              '按分类精细清理与刷新间隔',
              key: const Key('settings-cache-advanced-toggle'),
              icon: CupertinoIcons.slider_horizontal_3,
              subtitle: showAdvancedCache ? '点击收起细分缓存明细' : '展开查看海报/大图/演员/片段明细并单项清理',
              trailing: Icon(
                showAdvancedCache
                    ? CupertinoIcons.chevron_up
                    : CupertinoIcons.chevron_down,
                size: 16,
                color: secondaryColor(context),
              ),
              onTap: () =>
                  setState(() => showAdvancedCache = !showAdvancedCache),
            ),
            if (showAdvancedCache) ...[
              SettingsChoice<int>(
                id: 'refresh-interval',
                title: '自动刷新间隔',
                value: widget.browse.preferences.minutes,
                choices: const {5: '5 分钟', 15: '15 分钟', 30: '30 分钟'},
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.arrow_2_circlepath,
                subtitle: '每 ${widget.browse.preferences.minutes} 分钟同步媒体库更新',
                onChanged: (value) =>
                    change(() => widget.browse.preferences.setMinutes(value)),
              ),
              SettingsAction(
                id: 'clear-poster-cache',
                title: '海报墙缓存',
                actionLabel: '清理',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.photo,
                subtitle:
                    '当前占用 ${StorageSpace.formatBytes(storageBreakdown?.posterBytes ?? 0)}',
                enabled: !clearing,
                onAction: () => clear('海报墙缓存', posterCache.emptyCache),
              ),
              SettingsAction(
                id: 'clear-artwork-cache',
                title: '详情大图缓存',
                actionLabel: '清理',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.photo_on_rectangle,
                subtitle:
                    '当前占用 ${StorageSpace.formatBytes(storageBreakdown?.artworkBytes ?? 0)}',
                enabled: !clearing,
                onAction: () => clear('详情大图缓存', artworkCache.emptyCache),
              ),
              SettingsAction(
                id: 'clear-landscape-cache',
                title: '横版海报缓存',
                actionLabel: '清理',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.rectangle,
                subtitle:
                    '当前占用 ${StorageSpace.formatBytes(storageBreakdown?.landscapeBytes ?? 0)}',
                enabled: !clearing,
                onAction: () => clear('横版海报缓存', landscapeCache.emptyCache),
              ),
              SettingsAction(
                id: 'clear-actor-cache',
                title: '演员图片缓存',
                actionLabel: '清理',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.person_crop_rectangle,
                subtitle:
                    '当前占用 ${StorageSpace.formatBytes(storageBreakdown?.actorBytes ?? 0)}',
                enabled: !clearing,
                onAction: () => clear('演员图片缓存', actorCache.emptyCache),
              ),
              SettingsAction(
                id: 'clear-browse-cache',
                title: '浏览资料缓存',
                actionLabel: '清理',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.square_stack_3d_up,
                subtitle:
                    '当前占用 ${StorageSpace.formatBytes(storageBreakdown?.browseBytes ?? 0)}',
                enabled: !clearing,
                onAction: () => clear('浏览资料缓存', widget.browse.cache.clear),
              ),
              SettingsAction(
                id: 'clear-playback-cache',
                title: '播放片段缓存',
                actionLabel: '清理',
                reducedMotion: preferences.reducedMotion,
                icon: CupertinoIcons.trash,
                subtitle:
                    widget.store.videoCache.warning ??
                    '当前占用 ${StorageSpace.formatBytes(storageBreakdown?.videoCacheBytes ?? widget.store.videoCache.usedBytes)}',
                enabled: !clearing,
                onAction: () => clear('视频缓存', widget.store.videoCache.clear),
              ),
            ],
            if (widget.browse.cache.warning != null)
              SettingsRow('缓存状态', subtitle: widget.browse.cache.warning),
            if (imageCacheBudget.warning != null)
              SettingsRow('图片缓存状态', subtitle: imageCacheBudget.warning),
            if (actorCacheBudget.warning != null)
              SettingsRow('演员缓存状态', subtitle: actorCacheBudget.warning),
            if (landscapeCacheBudget.warning != null)
              SettingsRow('横版海报缓存状态', subtitle: landscapeCacheBudget.warning),
            if (widget.store.images.warning != null)
              SettingsRow('图片清理状态', subtitle: widget.store.images.warning),
          ],
        ),
        // 4. 账号与网络
        SettingsGroup(
          title: '账号与网络',
          footer: '连接测试仅核对 Emby 权限，不提前访问影片资源。',
          children: [
            SettingsAction(
              id: 'test-emby-connection',
              title: 'Emby 连接状态',
              actionLabel: '立即检测',
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.wifi,
              subtitle: testingConnection
                  ? '正在测试…'
                  : widget.browse.api.connection.hasProblem
                  ? '${widget.browse.api.connection.label} · ${connectionResult ?? widget.browse.api.connection.detail ?? "请检查网络"}'
                  : connectionResult?.startsWith('连接正常') == true
                  ? connectionResult
                  : widget.browse.api.connection.label,
              enabled:
                  !testingConnection &&
                  !widget.browse.api.backgroundWork.paused,
              onAction: testConnection,
            ),
            if (ServerLinePrivacy.current case final privacy?)
              ListenableBuilder(
                listenable: privacy,
                builder: (context, _) => SettingsRow(
                  '隐藏 Emby 服务器地址',
                  icon: CupertinoIcons.lock,
                  subtitle: privacy.enabled
                      ? '地址已隐藏，可在账号列表验证后查看'
                      : '在界面中隐藏已保存的 Emby 地址',
                  onTap: () => serverLineDialog(context, privacy),
                  trailing: CupertinoSwitch(
                    key: const Key('server-line-protection'),
                    activeTrackColor: switchActiveTrackColor(context),
                    thumbColor: Colors.white,
                    value: privacy.enabled,
                    onChanged: (_) => serverLineDialog(context, privacy),
                  ),
                ),
              ),
            SettingsRow(
              '允许流量播放',
              icon: CupertinoIcons.antenna_radiowaves_left_right,
              subtitle: '关闭时使用移动数据播放前先询问',
              onTap: () => change(
                () => widget.store.setAllowMobilePlayback(
                  !widget.store.allowMobilePlayback,
                ),
              ),
              trailing: CupertinoSwitch(
                value: widget.store.allowMobilePlayback,
                activeTrackColor: switchActiveTrackColor(context),
                thumbColor: Colors.white,
                onChanged: (value) =>
                    change(() => widget.store.setAllowMobilePlayback(value)),
              ),
            ),
            SettingsRow(
              '保存搜索历史',
              icon: CupertinoIcons.clock,
              subtitle: '按当前账号保存在本地，可随时清空',
              onTap: () => change(
                () => preferences.setSearchHistoryEnabled(
                  !preferences.searchHistoryEnabled,
                ),
              ),
              trailing: Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  CupertinoButton(
                    key: const Key('clear-search-history-inline'),
                    padding: const EdgeInsets.symmetric(horizontal: 8),
                    minimumSize: const Size(0, 28),
                    onPressed: () async {
                      final session = widget.browse.api.session;
                      final key = session == null
                          ? 'default'
                          : accountKey(session);
                      await preferences.clearSearchHistory(key);
                      if (mounted) {
                        setState(() => notice = '已清空搜索历史');
                      }
                    },
                    child: Text(
                      '清空',
                      style: TextStyle(
                        fontSize: 13,
                        color: secondaryColor(context),
                      ),
                    ),
                  ),
                  CupertinoSwitch(
                    key: const Key('search-history-enabled-switch'),
                    activeTrackColor: switchActiveTrackColor(context),
                    thumbColor: Colors.white,
                    value: preferences.searchHistoryEnabled,
                    onChanged: (value) =>
                        change(() => preferences.setSearchHistoryEnabled(value)),
                  ),
                ],
              ),
            ),
            SettingsRow(
              '离线翻译',
              icon: CupertinoIcons.globe,
              subtitle: '管理离线翻译语言包与字幕/简介翻译',
              onTap: () => showSurface<void>(
                context,
                (sheetContext) => Scaffold(
                  backgroundColor: Theme.of(
                    sheetContext,
                  ).scaffoldBackgroundColor,
                  appBar: CupertinoNavigationBar(
                    middle: const Text('离线翻译'),
                    trailing: CupertinoButton(
                      padding: EdgeInsets.zero,
                      onPressed: () => Navigator.pop(sheetContext),
                      child: const Text('完成'),
                    ),
                  ),
                  body: ListView(
                    padding: const EdgeInsets.symmetric(vertical: 12),
                    children: [
                      OfflineTranslationGroup(
                        service: widget.store.translation,
                        reducedMotion: preferences.reducedMotion,
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ],
        ),
        // 5. 高级与备份
        SettingsGroup(
          title: '高级与备份',
          children: [
            SettingsAction(
              id: 'export-settings',
              title: '导出设置',
              actionLabel: '保存 JSON',
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.square_arrow_up,
              subtitle: exportingSettings
                  ? '正在导出…'
                  : settingsExportStatus ?? '导出全局偏好，不含账号和观看记录',
              enabled: !exportingSettings && !importingSettings,
              onAction: exportSettings,
            ),
            SettingsAction(
              id: 'import-settings',
              title: '导入设置',
              actionLabel: '选择 JSON',
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.square_arrow_down,
              subtitle: importingSettings
                  ? '正在导入…'
                  : settingsImportStatus ?? '从映屿设置文件恢复全局偏好',
              enabled: !exportingSettings && !importingSettings && !clearing,
              onAction: importSettings,
            ),
            SettingsAction(
              id: 'logs-setting',
              title: '日志记录',
              actionLabel: '查看日志',
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.doc_text,
              onAction: () => showSurface<void>(
                context,
                (_) => LogsPage(log: widget.store.log),
              ),
            ),
            SettingsAction(
              id: 'feedback-setting',
              title: '问题反馈',
              actionLabel: '填写反馈',
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.chat_bubble,
              onAction: () => showSurface<void>(
                context,
                (_) => PlaybackReportPage.general(widget.store.log),
              ),
            ),
          ],
        ),
        // 6. 关于映屿
        SettingsGroup(
          title: '关于映屿',
          children: [
            SettingsRow(
              '版本',
              icon: CupertinoIcons.info_circle,
              subtitle: '点击检查更新或查看更新说明',
              trailing: ConstrainedBox(
                constraints: const BoxConstraints(maxWidth: 140),
                child: const Text(
                  appVersion,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                ),
              ),
              onTap: () => openUpdateSettings(context, widget.store.log),
            ),
            SettingsAction(
              id: 'licenses-setting',
              title: '开源许可',
              actionLabel: '查看',
              reducedMotion: preferences.reducedMotion,
              icon: CupertinoIcons.chevron_left_slash_chevron_right,
              onAction: () =>
                  showSurface<void>(context, (_) => const LicensesPage()),
            ),
            SettingsRow(
              'GitHub 仓库',
              key: const Key('github-repository-row'),
              icon: CupertinoIcons.link,
              onTap: () async {
                final opened = await AndroidAppUpdate.openRepository();
                if (!opened && context.mounted) {
                  ScaffoldMessenger.of(
                    context,
                  ).showSnackBar(const SnackBar(content: Text('无法打开浏览器')));
                }
              },
            ),
          ],
        ),
      ],
    ),
  );

  Widget layout(BuildContext context, {required List<Widget> children}) {
    if (tabletCinemaOf(context) && MediaQuery.sizeOf(context).width >= 700) {
      return TabletCinemaSettings(resetToken: _entryEpoch, children: children);
    }
    final sections = <String>[
      for (final item in children) ?settingsSectionTitle(item),
    ];
    final categories = ['全部', ...sections];
    final activeCategory = categories.contains(phoneCategory)
        ? phoneCategory
        : '全部';
    final filtered = activeCategory == '全部'
        ? children
        : [
            for (final item in children)
              if (settingsSectionTitle(item) == null ||
                  settingsSectionTitle(item) == activeCategory)
                item,
          ];
    return PageList(
      storageKey: activeCategory == '全部'
          ? const PageStorageKey('settings-page')
          : PageStorageKey('settings-page-$activeCategory'),
      controller: _phoneScroll,
      bottom: browseBottomSpace(context),
      header: Column(
        mainAxisSize: MainAxisSize.min,
        children: [
          const SectionHeading('设置'),
          if (phoneCinemaOf(context) || tabletCinemaOf(context))
            Padding(
              padding: const EdgeInsets.only(bottom: 6),
              child: CinemaCategoryStrip(
                items: categories,
                selected: activeCategory,
                iconBuilder: (name) => name == '全部'
                    ? CupertinoIcons.square_grid_2x2_fill
                    : cinemaSettingsCategoryIcon(name),
                onSelected: (value) => setState(() => phoneCategory = value),
              ),
            ),
        ],
      ),
      children: filtered,
    );
  }
}
