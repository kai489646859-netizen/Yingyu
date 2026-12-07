import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import '../core/emby.dart';
import '../core/models.dart';
import '../core/offline_downloads.dart';
import '../core/store.dart';
import 'style.dart';

/// Unified entry point for offline downloads from poster three-dot menus,
/// detail three-dot menus, and detail action buttons.
///
/// - Movies / Videos: enqueues immediately (with version selection if multiple
///   media sources exist).
/// - Series / Seasons (or Episodes when [preferBatch] is true): opens the
///   multi-season batch episode download sheet.
Future<void> triggerSmartOfflineDownload({
  required BuildContext context,
  required EmbyClient api,
  required AppStore store,
  required Session account,
  required MediaItem item,
  String? selectedSourceId,
  String? initialSeasonId,
  String? anchorEpisodeId,
  bool preferBatch = false,
}) async {
  final manager = store.offlineDownloads;
  await manager.ensureLoaded();
  if (!context.mounted) return;

  final isSeriesLike = item.type == 'Series' || item.type == 'Season';
  final hasSeriesParent =
      item.type == 'Episode' &&
      (item.data['SeriesId']?.toString().isNotEmpty ?? false);

  if (isSeriesLike || (preferBatch && hasSeriesParent)) {
    final seriesId = item.type == 'Series'
        ? item.id
        : item.data['SeriesId']?.toString() ?? '';
    if (seriesId.isEmpty) return;
    final seriesTitle = item.type == 'Series'
        ? item.title
        : (item.data['SeriesName']?.toString().isNotEmpty == true
              ? item.data['SeriesName'].toString()
              : item.title);
    final seasonId = item.type == 'Season'
        ? item.id
        : (initialSeasonId ?? item.data['SeasonId']?.toString());
    final anchorId = anchorEpisodeId ?? (item.type == 'Episode' ? item.id : null);
    await showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      backgroundColor: Colors.transparent,
      builder: (_) => OfflineBatchDownloadSheet(
        api: api,
        manager: manager,
        account: account,
        seriesId: seriesId,
        seriesTitle: seriesTitle,
        initialSeasonId: seasonId,
        anchorEpisodeId: anchorId,
      ),
    );
    return;
  }

  final existing = manager.taskForItem(
    account,
    item.id,
    sourceId: selectedSourceId,
  );
  if (existing != null) {
    if (existing.isCompleted) {
      if (context.mounted) {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(content: Text('“${item.title}”已完成离线下载，可在账户页离线播放')),
        );
      }
      return;
    }
    if (existing.isActive) {
      await manager.pause(existing.id);
      if (context.mounted) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(const SnackBar(content: Text('已暂停离线下载')));
      }
      return;
    }
    await manager.resume(existing.id, api, account);
    if (context.mounted) {
      ScaffoldMessenger.of(
        context,
      ).showSnackBar(const SnackBar(content: Text('已继续断点续传')));
    }
    return;
  }

  var sourceId = selectedSourceId;
  String? sourceLabel;
  final sources = objects(item.data['MediaSources']);
  if (sourceId == null && sources.length > 1) {
    final picked = await _pickSourceDialog(context, sources);
    if (picked == null) return;
    sourceId = picked.$1;
    sourceLabel = picked.$2;
  }

  try {
    await manager.enqueue(
      api: api,
      account: account,
      item: item,
      sourceId: sourceId,
      sourceLabel: sourceLabel,
    );
    if (context.mounted) {
      ScaffoldMessenger.of(context).showSnackBar(
        SnackBar(content: Text('已加入离线下载：${item.title}（可在账户页管理）')),
      );
    }
  } catch (e) {
    if (context.mounted) {
      ScaffoldMessenger.of(
        context,
      ).showSnackBar(SnackBar(content: Text(safeError(e))));
    }
  }
}

Future<(String, String)?> _pickSourceDialog(
  BuildContext context,
  List<Map<String, dynamic>> sources,
) async {
  return showCupertinoModalPopup<(String, String)>(
    context: context,
    builder: (ctx) => CupertinoActionSheet(
      title: const Text('选择离线下载版本'),
      actions: [
        for (final src in sources)
          CupertinoActionSheetAction(
            onPressed: () {
              final id = src['Id']?.toString() ?? '';
              final name = src['Name']?.toString() ??
                  src['Container']?.toString() ??
                  '默认版本';
              Navigator.pop(ctx, (id, name));
            },
            child: Text(
              src['Name']?.toString() ??
                  src['Container']?.toString() ??
                  '默认版本',
              maxLines: 2,
              overflow: TextOverflow.ellipsis,
            ),
          ),
      ],
      cancelButton: CupertinoActionSheetAction(
        onPressed: () => Navigator.pop(ctx),
        child: const Text('取消'),
      ),
    ),
  );
}

/// Multi-season batch episode picker designed for long-running shows and anime.
class OfflineBatchDownloadSheet extends StatefulWidget {
  const OfflineBatchDownloadSheet({
    super.key,
    required this.api,
    required this.manager,
    required this.account,
    required this.seriesId,
    required this.seriesTitle,
    this.initialSeasonId,
    this.anchorEpisodeId,
  });

  final EmbyClient api;
  final OfflineDownloadManager manager;
  final Session account;
  final String seriesId;
  final String seriesTitle;
  final String? initialSeasonId;
  final String? anchorEpisodeId;

  @override
  State<OfflineBatchDownloadSheet> createState() =>
      _OfflineBatchDownloadSheetState();
}

class _OfflineBatchDownloadSheetState extends State<OfflineBatchDownloadSheet> {
  static const _chunkSize = 50;

  bool _loadingSeasons = true;
  bool _loadingEpisodes = false;
  bool _submitting = false;
  String? _error;

  List<MediaItem> _seasons = const [];
  String? _selectedSeasonId;
  final Map<String, List<MediaItem>> _seasonEpisodes = {};
  final Set<String> _selectedIds = {};
  int _chunkIndex = 0;

  @override
  void initState() {
    super.initState();
    unawaited(_loadSeasons());
  }

  List<MediaItem> get _episodes =>
      _seasonEpisodes[_selectedSeasonId ?? ''] ?? const [];

  bool _isPlayed(MediaItem ep) =>
      object(ep.data['UserData'])['Played'] == true;

  bool _isInProgress(MediaItem ep) =>
      integer(object(ep.data['UserData'])['PlaybackPositionTicks']) > 0 &&
      !_isPlayed(ep);

  OfflineDownloadTask? _taskFor(MediaItem ep) =>
      widget.manager.taskForItem(widget.account, ep.id);

  bool _isAlreadyManaged(MediaItem ep) {
    final task = _taskFor(ep);
    return task != null && (task.isCompleted || task.isActive);
  }

  Future<void> _loadSeasons() async {
    setState(() {
      _loadingSeasons = true;
      _error = null;
    });
    try {
      final page = await widget.api.seasons(widget.seriesId);
      if (!mounted) return;
      final seasons = page.items;
      if (seasons.isEmpty) {
        setState(() {
          _loadingSeasons = false;
          _error = '未找到可下载的剧集季列表';
        });
        return;
      }
      final preferred = widget.initialSeasonId != null &&
              seasons.any((s) => s.id == widget.initialSeasonId)
          ? widget.initialSeasonId!
          : seasons.first.id;
      setState(() {
        _seasons = seasons;
        _selectedSeasonId = preferred;
        _loadingSeasons = false;
      });
      await _loadEpisodesFor(preferred);
    } catch (e) {
      if (!mounted) return;
      setState(() {
        _loadingSeasons = false;
        _error = safeError(e);
      });
    }
  }

  Future<void> _loadEpisodesFor(String seasonId) async {
    if (_seasonEpisodes.containsKey(seasonId)) {
      setState(() {
        _selectedSeasonId = seasonId;
        _chunkIndex = 0;
      });
      return;
    }
    setState(() {
      _selectedSeasonId = seasonId;
      _loadingEpisodes = true;
      _chunkIndex = 0;
      _error = null;
    });
    try {
      final collected = <MediaItem>[];
      var start = 0;
      const maxEpisodes = 600;
      while (collected.length < maxEpisodes) {
        final page = await widget.api.episodes(
          widget.seriesId,
          seasonId,
          start: start,
        );
        if (!mounted || _selectedSeasonId != seasonId) return;
        if (page.items.isEmpty) break;
        collected.addAll(page.items);
        start += page.items.length;
        if (start >= page.total || page.items.length < 48) break;
      }
      if (!mounted) return;
      setState(() {
        _seasonEpisodes[seasonId] = collected;
        _loadingEpisodes = false;
      });
    } catch (e) {
      if (!mounted) return;
      setState(() {
        _loadingEpisodes = false;
        _error = safeError(e);
      });
    }
  }

  void _selectAllInSeason() {
    final available = _episodes.where((e) => !_isAlreadyManaged(e)).toList();
    final allPicked =
        available.isNotEmpty &&
        available.every((e) => _selectedIds.contains(e.id));
    setState(() {
      if (allPicked) {
        for (final ep in available) {
          _selectedIds.remove(ep.id);
        }
      } else {
        for (final ep in available) {
          _selectedIds.add(ep.id);
        }
      }
    });
  }

  void _selectUnwatched() {
    setState(() {
      for (final ep in _episodes) {
        if (!_isAlreadyManaged(ep) && !_isPlayed(ep)) {
          _selectedIds.add(ep.id);
        }
      }
    });
  }

  void _selectNextCount(int count) {
    final eps = _episodes;
    if (eps.isEmpty) return;
    var startIdx = 0;
    if (widget.anchorEpisodeId != null) {
      final idx = eps.indexWhere((e) => e.id == widget.anchorEpisodeId);
      if (idx >= 0) startIdx = idx;
    } else {
      final inProg = eps.indexWhere(_isInProgress);
      if (inProg >= 0) {
        startIdx = inProg;
      } else {
        final firstUnwatched = eps.indexWhere((e) => !_isPlayed(e));
        if (firstUnwatched >= 0) startIdx = firstUnwatched;
      }
    }
    var added = 0;
    setState(() {
      for (var i = startIdx; i < eps.length && added < count; i++) {
        if (_isAlreadyManaged(eps[i])) continue;
        _selectedIds.add(eps[i].id);
        added++;
      }
    });
  }

  void _selectChunk(int chunk) {
    final eps = _episodes;
    final start = chunk * _chunkSize;
    final end = (start + _chunkSize).clamp(0, eps.length);
    final slice = eps
        .sublist(start, end)
        .where((e) => !_isAlreadyManaged(e))
        .toList();
    final allPicked =
        slice.isNotEmpty && slice.every((e) => _selectedIds.contains(e.id));
    setState(() {
      if (allPicked) {
        for (final ep in slice) {
          _selectedIds.remove(ep.id);
        }
      } else {
        for (final ep in slice) {
          _selectedIds.add(ep.id);
        }
      }
    });
  }

  Future<void> _showRangeDialog() async {
    final eps = _episodes;
    if (eps.isEmpty) return;
    final fromCtrl = TextEditingController(text: '1');
    final toCtrl = TextEditingController(text: '${eps.length.clamp(1, 20)}');
    final range = await showCupertinoDialog<(int, int)>(
      context: context,
      builder: (ctx) => CupertinoAlertDialog(
        title: const Text('按区间选集'),
        content: Padding(
          padding: const EdgeInsets.only(top: 12),
          child: Row(
            children: [
              Expanded(
                child: CupertinoTextField(
                  controller: fromCtrl,
                  keyboardType: TextInputType.number,
                  placeholder: '起始集',
                  textAlign: TextAlign.center,
                ),
              ),
              const Padding(
                padding: EdgeInsets.symmetric(horizontal: 8),
                child: Text('至'),
              ),
              Expanded(
                child: CupertinoTextField(
                  controller: toCtrl,
                  keyboardType: TextInputType.number,
                  placeholder: '结束集',
                  textAlign: TextAlign.center,
                ),
              ),
            ],
          ),
        ),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(ctx),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDefaultAction: true,
            onPressed: () {
              final a = int.tryParse(fromCtrl.text.trim()) ?? 1;
              final b = int.tryParse(toCtrl.text.trim()) ?? eps.length;
              Navigator.pop(ctx, (a, b));
            },
            child: const Text('勾选'),
          ),
        ],
      ),
    );
    fromCtrl.dispose();
    toCtrl.dispose();
    if (range == null || !mounted) return;
    final lo = range.$1.clamp(1, eps.length);
    final hi = range.$2.clamp(lo, eps.length);
    setState(() {
      for (var i = lo - 1; i < hi; i++) {
        if (!_isAlreadyManaged(eps[i])) {
          _selectedIds.add(eps[i].id);
        }
      }
    });
  }

  Future<void> _submit() async {
    if (_submitting || _selectedIds.isEmpty) return;
    setState(() => _submitting = true);
    final picked = <MediaItem>[];
    for (final list in _seasonEpisodes.values) {
      for (final ep in list) {
        if (_selectedIds.contains(ep.id) && !_isAlreadyManaged(ep)) {
          picked.add(ep);
        }
      }
    }
    var ok = 0;
    var failed = 0;
    for (final ep in picked) {
      try {
        await widget.manager.enqueue(
          api: widget.api,
          account: widget.account,
          item: ep,
        );
        ok++;
      } catch (_) {
        failed++;
      }
    }
    if (!mounted) return;
    Navigator.of(context).pop();
    ScaffoldMessenger.of(context).showSnackBar(
      SnackBar(
        content: Text(
          failed == 0
              ? '已将 $ok 集加入离线下载队列（可在账户页管理）'
              : '已加入 $ok 集，$failed 集暂不支持或排队失败',
        ),
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final bg = Theme.of(context).scaffoldBackgroundColor;
    final text = labelColor(context);
    final muted = secondaryColor(context);
    final accent = accentColor(context);
    final eps = _episodes;
    final chunkCount = (eps.length / _chunkSize).ceil();
    final safeChunk = chunkCount > 0 ? _chunkIndex.clamp(0, chunkCount - 1) : 0;
    final sliceStart = safeChunk * _chunkSize;
    final sliceEnd = (sliceStart + _chunkSize).clamp(0, eps.length);
    final visibleEps = eps.isEmpty ? const <MediaItem>[] : eps.sublist(sliceStart, sliceEnd);

    final availableInSeason = eps.where((e) => !_isAlreadyManaged(e)).toList();
    final allSeasonSelected =
        availableInSeason.isNotEmpty &&
        availableInSeason.every((e) => _selectedIds.contains(e.id));

    return SafeArea(
      top: false,
      child: Container(
        constraints: BoxConstraints(
          maxHeight: MediaQuery.sizeOf(context).height * 0.82,
        ),
        decoration: BoxDecoration(
          color: bg,
          borderRadius: const BorderRadius.vertical(top: Radius.circular(24)),
        ),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            const SizedBox(height: 10),
            Container(
              width: 40,
              height: 4,
              decoration: BoxDecoration(
                color: muted.withValues(alpha: 0.35),
                borderRadius: BorderRadius.circular(2),
              ),
            ),
            Padding(
              padding: const EdgeInsets.fromLTRB(18, 12, 12, 6),
              child: Row(
                children: [
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          '批量离线下载',
                          style: TextStyle(
                            fontSize: 17,
                            fontWeight: FontWeight.w700,
                            color: text,
                          ),
                        ),
                        const SizedBox(height: 2),
                        Text(
                          widget.seriesTitle,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(fontSize: 12.5, color: muted),
                        ),
                      ],
                    ),
                  ),
                  CupertinoButton(
                    padding: const EdgeInsets.all(6),
                    minimumSize: const Size(34, 34),
                    onPressed: () => Navigator.of(context).pop(),
                    child: Icon(CupertinoIcons.xmark_circle_fill, color: muted),
                  ),
                ],
              ),
            ),
            if (_seasons.length > 1)
              SizedBox(
                height: 38,
                child: ListView.separated(
                  scrollDirection: Axis.horizontal,
                  padding: const EdgeInsets.symmetric(horizontal: 16),
                  itemCount: _seasons.length,
                  separatorBuilder: (_, _) => const SizedBox(width: 8),
                  itemBuilder: (_, i) {
                    final s = _seasons[i];
                    final active = s.id == _selectedSeasonId;
                    return ChoiceChip(
                      label: Text(s.title),
                      selected: active,
                      onSelected: (_) => unawaited(_loadEpisodesFor(s.id)),
                    );
                  },
                ),
              ),
            if (!_loadingSeasons && !_loadingEpisodes && eps.isNotEmpty) ...[
              const SizedBox(height: 8),
              SizedBox(
                height: 36,
                child: ListView(
                  scrollDirection: Axis.horizontal,
                  padding: const EdgeInsets.symmetric(horizontal: 16),
                  children: [
                    _QuickChip(
                      label: allSeasonSelected ? '取消全选本季' : '全选本季 (${availableInSeason.length})',
                      onTap: _selectAllInSeason,
                    ),
                    const SizedBox(width: 8),
                    _QuickChip(label: '仅选未看', onTap: _selectUnwatched),
                    const SizedBox(width: 8),
                    _QuickChip(label: '后续 5 集', onTap: () => _selectNextCount(5)),
                    const SizedBox(width: 8),
                    _QuickChip(label: '后续 10 集', onTap: () => _selectNextCount(10)),
                    const SizedBox(width: 8),
                    _QuickChip(label: '按区间选集', onTap: () => unawaited(_showRangeDialog())),
                  ],
                ),
              ),
            ],
            if (chunkCount > 1) ...[
              const SizedBox(height: 8),
              SizedBox(
                height: 34,
                child: ListView.separated(
                  scrollDirection: Axis.horizontal,
                  padding: const EdgeInsets.symmetric(horizontal: 16),
                  itemCount: chunkCount + 1,
                  separatorBuilder: (_, _) => const SizedBox(width: 6),
                  itemBuilder: (_, idx) {
                    if (idx == 0) {
                      return _QuickChip(
                        label: '选本区间',
                        highlighted: true,
                        onTap: () => _selectChunk(safeChunk),
                      );
                    }
                    final c = idx - 1;
                    final from = c * _chunkSize + 1;
                    final to = ((c + 1) * _chunkSize).clamp(1, eps.length);
                    return ChoiceChip(
                      label: Text('$from-$to'),
                      selected: c == safeChunk,
                      onSelected: (_) => setState(() => _chunkIndex = c),
                    );
                  },
                ),
              ),
            ],
            const SizedBox(height: 10),
            Expanded(
              child: _loadingSeasons || _loadingEpisodes
                  ? const Center(child: CupertinoActivityIndicator())
                  : _error != null
                  ? Center(
                      child: Padding(
                        padding: const EdgeInsets.all(24),
                        child: Text(
                          _error!,
                          textAlign: TextAlign.center,
                          style: TextStyle(color: muted),
                        ),
                      ),
                    )
                  : visibleEps.isEmpty
                  ? Center(
                      child: Text('本季暂无可下载分集', style: TextStyle(color: muted)),
                    )
                  : GridView.builder(
                      padding: const EdgeInsets.fromLTRB(16, 4, 16, 16),
                      gridDelegate: SliverGridDelegateWithFixedCrossAxisCount(
                        crossAxisCount: MediaQuery.sizeOf(context).width >= 600 ? 8 : 5,
                        mainAxisSpacing: 8,
                        crossAxisSpacing: 8,
                        childAspectRatio: 1.18,
                      ),
                      itemCount: visibleEps.length,
                      itemBuilder: (_, i) {
                        final ep = visibleEps[i];
                        final epNum = integer(ep.data['IndexNumber']);
                        final label = epNum > 0 ? '$epNum' : '${sliceStart + i + 1}';
                        final task = _taskFor(ep);
                        final done = task?.isCompleted == true;
                        final active = task?.isActive == true;
                        final selected = _selectedIds.contains(ep.id);
                        final watched = _isPlayed(ep);
                        return InkWell(
                          borderRadius: BorderRadius.circular(12),
                          onTap: done || active
                              ? null
                              : () {
                                  setState(() {
                                    if (selected) {
                                      _selectedIds.remove(ep.id);
                                    } else {
                                      _selectedIds.add(ep.id);
                                    }
                                  });
                                },
                          child: Container(
                            decoration: BoxDecoration(
                              borderRadius: BorderRadius.circular(12),
                              color: done
                                  ? CupertinoColors.systemGreen.withValues(alpha: 0.14)
                                  : active
                                  ? accent.withValues(alpha: 0.12)
                                  : selected
                                  ? accent.withValues(alpha: 0.20)
                                  : text.withValues(alpha: 0.06),
                              border: Border.all(
                                width: selected ? 1.5 : 1,
                                color: done
                                    ? CupertinoColors.systemGreen.withValues(alpha: 0.55)
                                    : selected
                                    ? accent
                                    : text.withValues(alpha: 0.12),
                              ),
                            ),
                            child: Stack(
                              children: [
                                Center(
                                  child: Text(
                                    label,
                                    style: TextStyle(
                                      fontSize: 14,
                                      fontWeight: selected
                                          ? FontWeight.w700
                                          : FontWeight.w600,
                                      color: done
                                          ? CupertinoColors.systemGreen
                                          : selected
                                          ? accent
                                          : watched
                                          ? muted
                                          : text,
                                    ),
                                  ),
                                ),
                                if (done)
                                  const Positioned(
                                    right: 4,
                                    top: 4,
                                    child: Icon(
                                      CupertinoIcons.checkmark_circle_fill,
                                      size: 13,
                                      color: CupertinoColors.systemGreen,
                                    ),
                                  )
                                else if (active)
                                  Positioned(
                                    right: 4,
                                    top: 4,
                                    child: Icon(
                                      CupertinoIcons.arrow_down_circle_fill,
                                      size: 13,
                                      color: accent,
                                    ),
                                  )
                                else if (!watched)
                                  Positioned(
                                    right: 5,
                                    top: 5,
                                    child: Container(
                                      width: 5,
                                      height: 5,
                                      decoration: BoxDecoration(
                                        color: accent.withValues(alpha: 0.7),
                                        shape: BoxShape.circle,
                                      ),
                                    ),
                                  ),
                              ],
                            ),
                          ),
                        );
                      },
                    ),
            ),
            Container(
              padding: const EdgeInsets.fromLTRB(16, 10, 16, 14),
              decoration: BoxDecoration(
                border: Border(
                  top: BorderSide(color: text.withValues(alpha: 0.08)),
                ),
              ),
              child: Row(
                children: [
                  Expanded(
                    child: Text(
                      _selectedIds.isEmpty
                          ? '点选集数或使用上方快捷选项'
                          : '已选 ${_selectedIds.length} 集 · 后台顺序断点下载',
                      style: TextStyle(fontSize: 13, color: muted),
                    ),
                  ),
                  const SizedBox(width: 12),
                  FilledButton(
                    onPressed: _selectedIds.isEmpty || _submitting
                        ? null
                        : () => unawaited(_submit()),
                    child: Text(
                      _submitting
                          ? '正在加入…'
                          : '开始离线下载 (${_selectedIds.length})',
                    ),
                  ),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _QuickChip extends StatelessWidget {
  const _QuickChip({
    required this.label,
    required this.onTap,
    this.highlighted = false,
  });

  final String label;
  final VoidCallback onTap;
  final bool highlighted;

  @override
  Widget build(BuildContext context) {
    final accent = accentColor(context);
    final text = labelColor(context);
    return ActionChip(
      label: Text(
        label,
        style: TextStyle(
          fontSize: 12.5,
          fontWeight: highlighted ? FontWeight.w700 : FontWeight.w600,
          color: highlighted ? accent : text,
        ),
      ),
      onPressed: onTap,
      side: BorderSide(
        color: highlighted
            ? accent.withValues(alpha: 0.5)
            : text.withValues(alpha: 0.14),
      ),
      backgroundColor: highlighted
          ? accent.withValues(alpha: 0.12)
          : text.withValues(alpha: 0.05),
      visualDensity: VisualDensity.compact,
    );
  }
}
