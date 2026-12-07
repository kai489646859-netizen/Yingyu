import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import '../core/emby.dart';
import '../core/models.dart';
import '../core/offline_downloads.dart';
import '../core/storage_space.dart';
import 'style.dart';

class OfflineDownloadsPage extends StatefulWidget {
  const OfflineDownloadsPage({
    super.key,
    required this.manager,
    required this.api,
    required this.account,
    required this.onPlayOffline,
    this.videoCacheBytes = 0,
    this.readVideoCacheBytes,
    this.onClearVideoCache,
  });

  final OfflineDownloadManager manager;
  final EmbyClient api;
  final Session account;
  final Future<void> Function(OfflineDownloadTask task, String localFilePath)
      onPlayOffline;
  final int videoCacheBytes;
  final int Function()? readVideoCacheBytes;
  final Future<void> Function()? onClearVideoCache;

  @override
  State<OfflineDownloadsPage> createState() => _OfflineDownloadsPageState();
}

enum _CacheFilter { all, completed, active }

class _OfflineDownloadsPageState extends State<OfflineDownloadsPage> {
  final Set<String> _expandedSeries = {};
  _CacheFilter _filter = _CacheFilter.all;
  bool _sortBySize = true;
  StorageBreakdown? _storage;
  bool _clearingVideoCache = false;
  bool _videoCacheCleared = false;

  int get _effectiveVideoCacheBytes {
    final reader = widget.readVideoCacheBytes;
    if (reader != null) return reader();
    return _videoCacheCleared ? 0 : widget.videoCacheBytes;
  }

  @override
  void initState() {
    super.initState();
    widget.manager.addListener(_onChanged);
    unawaited(widget.manager.ensureLoaded().then((_) => _refreshStorage()));
  }

  @override
  void dispose() {
    widget.manager.removeListener(_onChanged);
    super.dispose();
  }

  void _onChanged() {
    if (mounted) {
      setState(() {});
      unawaited(_refreshStorage());
    }
  }

  Future<void> _refreshStorage() async {
    final offlineBytes = widget.manager.totalStorageBytesForAccount(
      widget.account,
    );
    final snap = await StorageSpace.scanBreakdown(
      offlineVideosBytes: offlineBytes,
      videoCacheBytes: _effectiveVideoCacheBytes,
    );
    if (mounted) setState(() => _storage = snap);
  }

  Future<void> _clearPlaybackFragments() async {
    final action = widget.onClearVideoCache;
    if (action == null || _clearingVideoCache) return;
    final yes = await showCupertinoDialog<bool>(
      context: context,
      builder: (context) => CupertinoAlertDialog(
        title: const Text('清理播放片段缓存？'),
        content: const Text('仅清理观影期间自动保留的视频加速片段，不会删除已下载的离线影片与观看进度。'),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDestructiveAction: true,
            onPressed: () => Navigator.pop(context, true),
            child: const Text('清理'),
          ),
        ],
      ),
    );
    if (yes != true || !mounted) return;
    setState(() => _clearingVideoCache = true);
    var cleared = false;
    String? failureMessage;
    try {
      await action();
      cleared = true;
    } on AppFailure catch (error) {
      failureMessage = error.message;
    } catch (_) {
      failureMessage = '清理播放片段失败，请稍后重试';
    }
    if (!mounted) return;
    if (cleared) {
      _videoCacheCleared = true;
      final prev = _storage;
      final liveBytes = _effectiveVideoCacheBytes;
      if (prev != null) {
        setState(() {
          _storage = StorageBreakdown(
            offlineVideosBytes: prev.offlineVideosBytes,
            videoCacheBytes: liveBytes,
            posterBytes: prev.posterBytes,
            artworkBytes: prev.artworkBytes,
            landscapeBytes: prev.landscapeBytes,
            actorBytes: prev.actorBytes,
            browseBytes: prev.browseBytes,
            otherBytes: prev.otherBytes,
            disk: prev.disk,
          );
        });
      } else {
        setState(() {});
      }
    }
    await _refreshStorage();
    if (!mounted) return;
    setState(() => _clearingVideoCache = false);
    if (failureMessage != null) {
      await showCupertinoDialog<void>(
        context: context,
        builder: (context) => CupertinoAlertDialog(
          title: const Text('未能清理播放片段'),
          content: Text(failureMessage!),
          actions: [
            CupertinoDialogAction(
              onPressed: () => Navigator.pop(context),
              child: const Text('知道了'),
            ),
          ],
        ),
      );
    }
  }

  Future<void> _confirmDeleteGroup(
    String seriesTitle,
    List<OfflineDownloadTask> groupTasks,
  ) async {
    final yes = await showCupertinoDialog<bool>(
      context: context,
      builder: (context) => CupertinoAlertDialog(
        title: const Text('删除整部剧集离线文件？'),
        content: Text(
          '将删除“$seriesTitle”的全部 ${groupTasks.length} 集本地离线文件，不影响 Emby 服务器上的原文件与观看记录。',
        ),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDestructiveAction: true,
            onPressed: () => Navigator.pop(context, true),
            child: const Text('全部删除'),
          ),
        ],
      ),
    );
    if (yes == true) {
      for (final task in groupTasks) {
        await widget.manager.remove(task.id);
      }
    }
  }

  Future<void> _confirmDelete(OfflineDownloadTask task) async {
    final yes = await showCupertinoDialog<bool>(
      context: context,
      builder: (context) => CupertinoAlertDialog(
        title: const Text('删除离线影片？'),
        content: Text('将删除“${task.title}”的本地离线文件，不影响 Emby 服务器上的原文件与观看记录。'),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDestructiveAction: true,
            onPressed: () => Navigator.pop(context, true),
            child: const Text('删除'),
          ),
        ],
      ),
    );
    if (yes == true) {
      await widget.manager.remove(task.id);
    }
  }

  Future<void> _play(OfflineDownloadTask task) async {
    final path = widget.manager.resolvedFilePath(task);
    if (path == null) return;
    await widget.onPlayOffline(task, path);
  }

  @override
  Widget build(BuildContext context) {
    final allTasks = widget.manager.tasksForAccount(widget.account);
    final tasks = switch (_filter) {
      _CacheFilter.all => allTasks,
      _CacheFilter.completed => allTasks.where((t) => t.isCompleted).toList(),
      _CacheFilter.active => allTasks.where((t) => !t.isCompleted).toList(),
    };
    final totalBytes = widget.manager.totalStorageBytesForAccount(
      widget.account,
    );
    final completedCount = allTasks.where((t) => t.isCompleted).length;
    final entries = <({String? seriesKey, String title, List<OfflineDownloadTask> items})>[];
    final seriesBuckets = <String, List<OfflineDownloadTask>>{};
    final seriesTitles = <String, String>{};
    for (final task in tasks) {
      final key = task.seriesId.isNotEmpty
          ? task.seriesId
          : (task.itemType == 'Episode' && task.seriesName.isNotEmpty
                ? 'name:${task.seriesName}'
                : null);
      if (key == null) {
        entries.add((seriesKey: null, title: task.title, items: [task]));
      } else {
        if (!seriesBuckets.containsKey(key)) {
          final bucket = <OfflineDownloadTask>[];
          seriesBuckets[key] = bucket;
          final label = task.seriesName.isNotEmpty ? task.seriesName : task.title;
          seriesTitles[key] = label;
          entries.add((seriesKey: key, title: label, items: bucket));
        }
        seriesBuckets[key]!.add(task);
      }
    }
    for (final bucket in seriesBuckets.values) {
      bucket.sort((a, b) {
        final s = (a.parentIndexNumber ?? 0).compareTo(b.parentIndexNumber ?? 0);
        if (s != 0) return s;
        return (a.indexNumber ?? 0).compareTo(b.indexNumber ?? 0);
      });
    }
    if (_sortBySize) {
      entries.sort((a, b) {
        final aBytes = a.items.fold<int>(0, (s, t) => s + t.downloadedBytes);
        final bBytes = b.items.fold<int>(0, (s, t) => s + t.downloadedBytes);
        return bBytes.compareTo(aBytes);
      });
    }
    final bg = Theme.of(context).scaffoldBackgroundColor;
    final hPad = phoneValue(context, 16.0, 22.0);
    return Scaffold(
      backgroundColor: bg,
      appBar: CupertinoNavigationBar(
        backgroundColor: bg.withValues(alpha: 0.92),
        border: null,
        middle: Text(
          '缓存管理',
          style: TextStyle(
            color: labelColor(context),
            fontWeight: FontWeight.w700,
          ),
        ),
      ),
      body: ListView.separated(
        padding: EdgeInsets.fromLTRB(
          hPad,
          12,
          hPad,
          32 + MediaQuery.paddingOf(context).bottom,
        ),
        itemCount: entries.isEmpty ? 3 : entries.length + 2,
        separatorBuilder: (_, _) => const SizedBox(height: 10),
        itemBuilder: (context, index) {
          if (index == 0) {
            return _buildStorageDashboard(
              context,
              totalOfflineBytes: totalBytes,
              completedCount: completedCount,
              totalCount: allTasks.length,
            );
          }
          if (index == 1) {
            return _buildFilterBar(context, allTasks.length, completedCount);
          }
          if (entries.isEmpty) {
            return Padding(
              padding: const EdgeInsets.symmetric(vertical: 42, horizontal: 20),
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  Icon(
                    CupertinoIcons.cloud_download,
                    size: 46,
                    color: secondaryColor(context),
                  ),
                  const SizedBox(height: 12),
                  Text(
                    allTasks.isEmpty ? '暂无已缓存影片' : '当前筛选下暂无条目',
                    style: TextStyle(
                      fontSize: 16,
                      fontWeight: FontWeight.w700,
                      color: labelColor(context),
                    ),
                  ),
                  const SizedBox(height: 6),
                  Text(
                    allTasks.isEmpty
                        ? '在影片或剧集详情页点击“下载”后，可在此统一查看空间占用、离线原画播放与批量清理；系统会自动保留至少 2 GB 安全余量。'
                        : '试试切换上方筛选条件查看全部缓存任务。',
                    textAlign: TextAlign.center,
                    style: TextStyle(
                      fontSize: 13,
                      height: 1.45,
                      color: secondaryColor(context),
                    ),
                  ),
                ],
              ),
            );
          }
          final entry = entries[index - 2];
          if (entry.seriesKey != null && entry.items.length > 1) {
            return _buildSeriesGroupCard(
              context,
              entry.seriesKey!,
              entry.title,
              entry.items,
            );
          }
          return _buildTaskCard(context, entry.items.first);
        },
      ),
    );
  }

  Widget _buildStorageDashboard(
    BuildContext context, {
    required int totalOfflineBytes,
    required int completedCount,
    required int totalCount,
  }) {
    final text = labelColor(context);
    final muted = secondaryColor(context);
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final snap = _storage;
    final videoCacheBytes = snap?.videoCacheBytes ?? _effectiveVideoCacheBytes;
    final imageBytes = snap?.totalImagesBytes ?? 0;
    final disk = snap?.disk;
    final totalRef = (disk != null && disk.valid)
        ? disk.totalBytes
        : (totalOfflineBytes + videoCacheBytes + imageBytes).clamp(1, 1 << 60);
    double ratio(int bytes) => (bytes / totalRef).clamp(0.0, 1.0);
    final lowSpace = disk?.isLow == true;

    return Container(
      key: const Key('cache-manager-storage-card'),
      padding: const EdgeInsets.all(16),
      decoration: BoxDecoration(
        color: isDark ? const Color(0xFF20252C) : const Color(0xFFF3F5F8),
        borderRadius: BorderRadius.circular(18),
        border: Border.all(
          color: lowSpace
              ? Colors.orange.withValues(alpha: 0.65)
              : (isDark
                    ? Colors.white.withValues(alpha: 0.10)
                    : Colors.black.withValues(alpha: 0.08)),
        ),
      ),
      child: Column(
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
                  '本机存储与缓存',
                  style: TextStyle(
                    fontSize: 15,
                    fontWeight: FontWeight.w700,
                    color: text,
                  ),
                ),
              ),
              if (disk != null && disk.valid)
                Text(
                  '剩余 ${StorageSpace.formatBytes(disk.availableBytes)}',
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
                  if (totalOfflineBytes > 0)
                    Flexible(
                      flex: (ratio(totalOfflineBytes) * 1000).round().clamp(1, 1000),
                      child: Container(color: const Color(0xFF4C9BFF)),
                    ),
                  if (videoCacheBytes > 0)
                    Flexible(
                      flex: (ratio(videoCacheBytes) * 1000).round().clamp(1, 1000),
                      child: Container(color: const Color(0xFF34C759)),
                    ),
                  if (imageBytes > 0)
                    Flexible(
                      flex: (ratio(imageBytes) * 1000).round().clamp(1, 1000),
                      child: Container(color: const Color(0xFFFFB340)),
                    ),
                  const Spacer(flex: 100),
                ],
              ),
            ),
          ),
          const SizedBox(height: 10),
          Wrap(
            spacing: 14,
            runSpacing: 6,
            children: [
              _legendDot(context, const Color(0xFF4C9BFF), '离线影片 ${formatOfflineBytes(totalOfflineBytes)}'),
              _legendDot(context, const Color(0xFF34C759), '播放片段 ${StorageSpace.formatBytes(videoCacheBytes)}'),
              _legendDot(context, const Color(0xFFFFB340), '图片海报 ${StorageSpace.formatBytes(imageBytes)}'),
            ],
          ),
          if (lowSpace) ...[
            const SizedBox(height: 8),
            Text(
              '可用空间低于 2 GB 安全余量，新下载将自动暂停以保护设备存储。',
              style: TextStyle(
                fontSize: 12,
                color: Colors.orange.shade400,
                fontWeight: FontWeight.w600,
              ),
            ),
          ],
          const SizedBox(height: 8),
          Row(
            children: [
              Expanded(
                child: Text(
                  '已完成 $completedCount 项 · 共 $totalCount 项',
                  style: TextStyle(fontSize: 12, color: muted),
                ),
              ),
              if (widget.onClearVideoCache != null && videoCacheBytes > 0)
                CupertinoButton(
                  padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 4),
                  minimumSize: const Size(0, 28),
                  onPressed: _clearingVideoCache ? null : _clearPlaybackFragments,
                  child: Text(
                    _clearingVideoCache ? '清理中…' : '清空播放片段',
                    style: TextStyle(
                      fontSize: 12.5,
                      fontWeight: FontWeight.w600,
                      color: accentColor(context),
                    ),
                  ),
                ),
            ],
          ),
        ],
      ),
    );
  }

  Widget _legendDot(BuildContext context, Color color, String label) => Row(
    mainAxisSize: MainAxisSize.min,
    children: [
      Container(
        width: 8,
        height: 8,
        decoration: BoxDecoration(color: color, shape: BoxShape.circle),
      ),
      const SizedBox(width: 5),
      Text(label, style: TextStyle(fontSize: 12, color: secondaryColor(context))),
    ],
  );

  Widget _buildFilterBar(BuildContext context, int totalCount, int doneCount) {
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final activeBg = isDark ? Colors.white : const Color(0xFF181C22);
    final activeFg = isDark ? const Color(0xFF12151B) : Colors.white;
    final idleBg = isDark
        ? Colors.white.withValues(alpha: 0.08)
        : Colors.black.withValues(alpha: 0.06);
    final idleFg = labelColor(context);

    Widget chip(String label, bool selected, VoidCallback onTap) => GestureDetector(
      onTap: onTap,
      child: AnimatedContainer(
        duration: const Duration(milliseconds: 160),
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 6),
        decoration: BoxDecoration(
          color: selected ? activeBg : idleBg,
          borderRadius: BorderRadius.circular(16),
        ),
        child: Text(
          label,
          style: TextStyle(
            fontSize: 12.5,
            fontWeight: selected ? FontWeight.w700 : FontWeight.w500,
            color: selected ? activeFg : idleFg,
          ),
        ),
      ),
    );

    return SingleChildScrollView(
      scrollDirection: Axis.horizontal,
      child: Row(
        children: [
          chip('全部 ($totalCount)', _filter == _CacheFilter.all, () => setState(() => _filter = _CacheFilter.all)),
          const SizedBox(width: 8),
          chip('已完成 ($doneCount)', _filter == _CacheFilter.completed, () => setState(() => _filter = _CacheFilter.completed)),
          const SizedBox(width: 8),
          chip('下载队列', _filter == _CacheFilter.active, () => setState(() => _filter = _CacheFilter.active)),
          const SizedBox(width: 12),
          chip(
            _sortBySize ? '按体积 ↓' : '按时间 ↓',
            false,
            () => setState(() => _sortBySize = !_sortBySize),
          ),
        ],
      ),
    );
  }

  Widget _buildSeriesGroupCard(
    BuildContext context,
    String seriesKey,
    String seriesTitle,
    List<OfflineDownloadTask> groupTasks,
  ) {
    final expanded = _expandedSeries.contains(seriesKey);
    final done = groupTasks.where((t) => t.isCompleted).length;
    final active = groupTasks.where((t) => t.isActive).length;
    final pausedOrFailed = groupTasks
        .where((t) => !t.isCompleted && !t.isActive)
        .length;
    final bytes = groupTasks.fold<int>(0, (sum, t) => sum + t.downloadedBytes);
    final accent = accentColor(context);
    final text = labelColor(context);
    final muted = secondaryColor(context);

    return CinemaInteractiveCard(
      key: ValueKey('offline-series-$seriesKey'),
      radius: 18,
      padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 13),
      onTap: () {
        setState(() {
          if (expanded) {
            _expandedSeries.remove(seriesKey);
          } else {
            _expandedSeries.add(seriesKey);
          }
        });
      },
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Icon(
                CupertinoIcons.rectangle_stack_fill,
                size: 22,
                color: done == groupTasks.length ? accent : muted,
              ),
              const SizedBox(width: 12),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      seriesTitle,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(
                        fontSize: 15,
                        fontWeight: FontWeight.w700,
                        color: text,
                      ),
                    ),
                    const SizedBox(height: 2),
                    Text(
                      '已完成 $done/${groupTasks.length} 集'
                      '${active > 0 ? ' · 下载中 $active 集' : ''}'
                      ' · ${formatOfflineBytes(bytes)}',
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 12, color: muted),
                    ),
                  ],
                ),
              ),
              if (active > 0)
                CupertinoButton(
                  padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 4),
                  minimumSize: const Size(30, 30),
                  onPressed: () async {
                    for (final t in groupTasks.where((t) => t.isActive)) {
                      await widget.manager.pause(t.id);
                    }
                  },
                  child: Icon(CupertinoIcons.pause_fill, size: 17, color: text),
                )
              else if (pausedOrFailed > 0)
                CupertinoButton(
                  padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 4),
                  minimumSize: const Size(30, 30),
                  onPressed: () async {
                    for (final t in groupTasks.where(
                      (t) => !t.isCompleted && !t.isActive,
                    )) {
                      await widget.manager.resume(
                        t.id,
                        widget.api,
                        widget.account,
                      );
                    }
                  },
                  child: Icon(CupertinoIcons.play_fill, size: 17, color: accent),
                ),
              CupertinoButton(
                padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 4),
                minimumSize: const Size(30, 30),
                onPressed: () =>
                    unawaited(_confirmDeleteGroup(seriesTitle, groupTasks)),
                child: Icon(CupertinoIcons.trash, size: 17, color: muted),
              ),
              Icon(
                expanded
                    ? CupertinoIcons.chevron_up
                    : CupertinoIcons.chevron_down,
                size: 16,
                color: muted,
              ),
            ],
          ),
          if (expanded) ...[
            const SizedBox(height: 10),
            for (var i = 0; i < groupTasks.length; i++) ...[
              if (i > 0) const SizedBox(height: 8),
              _buildTaskCard(context, groupTasks[i]),
            ],
          ],
        ],
      ),
    );
  }

  Widget _buildTaskCard(BuildContext context, OfflineDownloadTask task) {
    final speed = widget.manager.speedBytesPerSecond(task.id);
    final progress = task.progress;
    final statusText = switch (task.status) {
      OfflineDownloadStatus.completed =>
        '已下载 · ${formatOfflineBytes(task.downloadedBytes)} · 点此离线播放',
      OfflineDownloadStatus.downloading =>
        '${formatOfflineBytes(task.downloadedBytes)}'
            '${task.totalBytes > 0 ? ' / ${formatOfflineBytes(task.totalBytes)}' : ''}'
            '${speed > 1024 ? ' · ${formatOfflineBytes(speed.round())}/s' : ''}',
      OfflineDownloadStatus.queued => '准备下载中…',
      OfflineDownloadStatus.paused =>
        '已暂停 · ${formatOfflineBytes(task.downloadedBytes)}'
            '${task.totalBytes > 0 ? ' / ${formatOfflineBytes(task.totalBytes)}' : ''}',
      OfflineDownloadStatus.failed => task.error ?? '下载失败，可重试断点续传',
    };
    final statusColor = switch (task.status) {
      OfflineDownloadStatus.completed => accentColor(context),
      OfflineDownloadStatus.failed => CupertinoColors.systemRed,
      _ => secondaryColor(context),
    };

    return CinemaInteractiveCard(
      key: ValueKey('offline-task-${task.id}'),
      radius: 18,
      padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 13),
      onTap: task.isCompleted ? () => unawaited(_play(task)) : null,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Icon(
                task.isCompleted
                    ? CupertinoIcons.play_circle_fill
                    : task.isActive
                    ? CupertinoIcons.arrow_down_circle_fill
                    : task.status == OfflineDownloadStatus.failed
                    ? CupertinoIcons.exclamationmark_circle_fill
                    : CupertinoIcons.pause_circle,
                size: 24,
                color: statusColor,
              ),
              const SizedBox(width: 12),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      task.title,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(
                        fontSize: 15,
                        fontWeight: FontWeight.w700,
                        color: labelColor(context),
                      ),
                    ),
                    if (task.subtitle.isNotEmpty ||
                        task.sourceLabel.isNotEmpty) ...[
                      const SizedBox(height: 2),
                      Text(
                        [
                          if (task.subtitle.isNotEmpty) task.subtitle,
                          if (task.sourceLabel.isNotEmpty) task.sourceLabel,
                        ].join(' · '),
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(
                          fontSize: 12,
                          color: secondaryColor(context),
                        ),
                      ),
                    ],
                  ],
                ),
              ),
              const SizedBox(width: 8),
              if (task.isActive)
                CupertinoButton(
                  padding: const EdgeInsets.symmetric(
                    horizontal: 8,
                    vertical: 4,
                  ),
                  minimumSize: const Size(32, 32),
                  onPressed: () => unawaited(widget.manager.pause(task.id)),
                  child: Icon(
                    CupertinoIcons.pause_fill,
                    size: 18,
                    color: labelColor(context),
                  ),
                )
              else if (!task.isCompleted)
                CupertinoButton(
                  padding: const EdgeInsets.symmetric(
                    horizontal: 8,
                    vertical: 4,
                  ),
                  minimumSize: const Size(32, 32),
                  onPressed: () => unawaited(
                    widget.manager.resume(task.id, widget.api, widget.account),
                  ),
                  child: Icon(
                    CupertinoIcons.play_fill,
                    size: 18,
                    color: accentColor(context),
                  ),
                ),
              CupertinoButton(
                padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                minimumSize: const Size(32, 32),
                onPressed: () => unawaited(_confirmDelete(task)),
                child: Icon(
                  CupertinoIcons.trash,
                  size: 18,
                  color: secondaryColor(context),
                ),
              ),
            ],
          ),
          const SizedBox(height: 8),
          if (!task.isCompleted) ...[
            ClipRRect(
              borderRadius: BorderRadius.circular(3),
              child: LinearProgressIndicator(
                value: progress,
                minHeight: 4,
                backgroundColor: labelColor(context).withValues(alpha: 0.08),
                valueColor: AlwaysStoppedAnimation<Color>(
                  task.status == OfflineDownloadStatus.failed
                      ? CupertinoColors.systemRed
                      : accentColor(context),
                ),
              ),
            ),
            const SizedBox(height: 6),
          ],
          Text(
            statusText,
            maxLines: 2,
            overflow: TextOverflow.ellipsis,
            style: TextStyle(fontSize: 12, color: statusColor),
          ),
        ],
      ),
    );
  }
}
