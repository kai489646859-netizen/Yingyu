import 'dart:async';
import 'dart:math' as math;
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import '../core/emby.dart';
import '../core/models.dart';
import 'home_visibility.dart';
import 'poster.dart';
import 'poster_actions.dart';
import 'poster_art.dart';
import 'poster_press.dart';
import 'style.dart';

enum RandomFilterKind { all, unwatched, movies, series }

extension _RandomFilterLabel on RandomFilterKind {
  String get label => switch (this) {
    RandomFilterKind.all => '全部',
    RandomFilterKind.unwatched => '仅未看',
    RandomFilterKind.movies => '电影',
    RandomFilterKind.series => '剧集',
  };
}

/// Multi-card Random Discovery page for Android phone & tablet.
/// Supports filtering (All / Unwatched / Movies / Series + optional library),
/// in-place "换一批" refresh with anti-repeat memory, and keeps the current
/// batch intact when returning from a DetailPage.
class RandomDiscoveryPage extends StatefulWidget {
  const RandomDiscoveryPage({
    super.key,
    required this.api,
    required this.onItem,
    this.initialCandidates = const [],
    this.libraries = const [],
    this.batchSize = 12,
  });

  final EmbyClient api;
  final Future<void> Function(MediaItem) onItem;
  final List<MediaItem> initialCandidates;
  final List<MediaItem> libraries;
  final int batchSize;

  @override
  State<RandomDiscoveryPage> createState() => _RandomDiscoveryPageState();
}

class _RandomDiscoveryPageState extends State<RandomDiscoveryPage> {
  final math.Random _rng = math.Random();
  final List<String> _recentIds = [];
  final Set<String> _recentSet = {};

  RandomFilterKind _filter = RandomFilterKind.all;
  String? _selectedLibraryId;
  List<MediaItem> _batch = const [];
  bool _loading = false;
  String? _error;
  int _rollEpoch = 0;

  @override
  void initState() {
    super.initState();
    _seedFromLocal();
    unawaited(_roll(preferServer: true));
  }

  List<MediaItem> _dedupeAndFilter(List<MediaItem> source) {
    final seen = <String>{};
    final out = <MediaItem>[];
    for (final item in source) {
      if (item.id.isEmpty || !seen.add(item.id)) continue;
      if (item.type != 'Movie' && item.type != 'Series') continue;
      final played = object(item.data['UserData'])['Played'] == true;
      final matches = switch (_filter) {
        RandomFilterKind.all => true,
        RandomFilterKind.unwatched => !played,
        RandomFilterKind.movies => item.type == 'Movie',
        RandomFilterKind.series => item.type == 'Series',
      };
      if (!matches) continue;
      out.add(item);
    }
    return out;
  }

  List<MediaItem> _pickFromPool(List<MediaItem> pool) {
    if (pool.isEmpty) return const [];
    final fresh = pool.where((e) => !_recentSet.contains(e.id)).toList();
    final chosen =
        (fresh.length >= widget.batchSize ? fresh : List<MediaItem>.from(pool))
          ..shuffle(_rng);
    final result = chosen.take(widget.batchSize).toList();
    for (final item in result) {
      if (_recentSet.add(item.id)) {
        _recentIds.add(item.id);
      }
    }
    while (_recentIds.length > 72) {
      final oldest = _recentIds.removeAt(0);
      _recentSet.remove(oldest);
    }
    return result;
  }

  void _seedFromLocal() {
    if (_selectedLibraryId != null) return;
    final filtered = _dedupeAndFilter(widget.initialCandidates);
    if (filtered.isNotEmpty) {
      _batch = _pickFromPool(filtered);
    }
  }

  Future<void> _roll({required bool preferServer}) async {
    final epoch = ++_rollEpoch;
    setState(() {
      _loading = true;
      _error = null;
    });

    List<MediaItem> fetched = const [];
    if (preferServer && widget.api.session != null) {
      try {
        final types = switch (_filter) {
          RandomFilterKind.movies => 'Movie',
          RandomFilterKind.series => 'Series',
          RandomFilterKind.all || RandomFilterKind.unwatched => 'Movie,Series',
        };
        fetched = await widget.api.randomItems(
          limit: math.max(widget.batchSize * 3, 30),
          includeItemTypes: types,
          unwatchedOnly: _filter == RandomFilterKind.unwatched,
          parentId: _selectedLibraryId,
        );
      } catch (e) {
        if (!mounted || epoch != _rollEpoch) return;
        final fallback = _dedupeAndFilter(widget.initialCandidates);
        if (fallback.isEmpty) {
          setState(() {
            _loading = false;
            _error = safeError(e);
            _batch = const [];
          });
          return;
        }
      }
    }

    if (!mounted || epoch != _rollEpoch) return;
    final rawSource = fetched.isNotEmpty ? fetched : widget.initialCandidates;
    final activeAccount = widget.api.session;
    final visible = activeAccount != null
        ? HomeVisibilityScope.visible(context, activeAccount, rawSource)
        : rawSource;
    final pool = _dedupeAndFilter(visible);
    final next = _pickFromPool(pool);
    setState(() {
      _batch = next;
      _loading = false;
      _error = null;
    });
  }

  @override
  Widget build(BuildContext context) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final accent = selectionAccentColor(context);
    final muted = secondaryColor(context);
    final wide = MediaQuery.sizeOf(context).width >= 680;
    final inset = wide ? 24.0 : 14.0;
    final textScale = (MediaQuery.textScalerOf(context).scale(14) / 14).clamp(
      1.0,
      1.5,
    );
    final columns = switch (MediaQuery.sizeOf(context).width) {
      >= 1100 => 6,
      >= 840 => 5,
      >= 620 => 4,
      >= 340 => 3,
      _ => 2,
    };

    return Scaffold(
      appBar: AppBar(
        title: const Text('随机推荐'),
        actions: [
          Padding(
            padding: const EdgeInsets.only(right: 12),
            child: FilledButton.icon(
              key: const Key('random-reroll-button'),
              onPressed: _loading
                  ? null
                  : () => unawaited(_roll(preferServer: true)),
              icon: _loading
                  ? SizedBox(
                      width: 15,
                      height: 15,
                      child: CircularProgressIndicator(
                        strokeWidth: 2,
                        color: Theme.of(context).colorScheme.onPrimary,
                      ),
                    )
                  : const Icon(CupertinoIcons.shuffle, size: 16),
              label: const Text('换一批'),
              style: FilledButton.styleFrom(
                minimumSize: const Size(96, 36),
                padding: const EdgeInsets.symmetric(
                  horizontal: 14,
                  vertical: 6,
                ),
              ),
            ),
          ),
        ],
      ),
      body: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Padding(
            padding: EdgeInsets.fromLTRB(inset, 4, inset, 8),
            child: Text(
              '每次随机精选多部影片，点击“换一批”原地刷新，查看详情返回保留本批结果',
              style: TextStyle(fontSize: 12, color: muted),
            ),
          ),
          SizedBox(
            height: (38.0 * textScale).clamp(38.0, 56.0),
            child: ListView(
              scrollDirection: Axis.horizontal,
              padding: EdgeInsets.symmetric(horizontal: inset),
              children: [
                for (final kind in RandomFilterKind.values) ...[
                  ChoiceChip(
                    key: ValueKey('random-filter-${kind.name}'),
                    label: Text(
                      kind.label,
                      style: TextStyle(
                        fontWeight: _filter == kind
                            ? FontWeight.w600
                            : FontWeight.w400,
                        color: _filter == kind ? accent : labelColor(context),
                      ),
                    ),
                    selected: _filter == kind,
                    selectedColor: accent.withValues(alpha: dark ? 0.22 : 0.14),
                    checkmarkColor: accent,
                    side: BorderSide(
                      color: _filter == kind
                          ? accent.withValues(alpha: 0.72)
                          : Theme.of(context).colorScheme.outlineVariant,
                    ),
                    onSelected: (_) {
                      if (_filter == kind) return;
                      setState(() => _filter = kind);
                      unawaited(_roll(preferServer: true));
                    },
                  ),
                  const SizedBox(width: 8),
                ],
              ],
            ),
          ),
          if (widget.libraries.length > 1) ...[
            const SizedBox(height: 6),
            SizedBox(
              height: 34,
              child: ListView(
                scrollDirection: Axis.horizontal,
                padding: EdgeInsets.symmetric(horizontal: inset),
                children: [
                  _libraryPill(
                    label: '全部媒体库',
                    selected: _selectedLibraryId == null,
                    accent: accent,
                    dark: dark,
                    onTap: () {
                      if (_selectedLibraryId == null) return;
                      setState(() => _selectedLibraryId = null);
                      unawaited(_roll(preferServer: true));
                    },
                  ),
                  for (final lib in widget.libraries)
                    _libraryPill(
                      label: lib.title,
                      selected: _selectedLibraryId == lib.id,
                      accent: accent,
                      dark: dark,
                      onTap: () {
                        if (_selectedLibraryId == lib.id) return;
                        setState(() => _selectedLibraryId = lib.id);
                        unawaited(_roll(preferServer: true));
                      },
                    ),
                ],
              ),
            ),
          ],
          const SizedBox(height: 10),
          Expanded(
            child: _error != null && _batch.isEmpty
                ? Center(
                    child: Padding(
                      padding: const EdgeInsets.all(24),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Text(
                            _error!,
                            textAlign: TextAlign.center,
                            style: TextStyle(color: muted),
                          ),
                          const SizedBox(height: 14),
                          FilledButton(
                            onPressed: () =>
                                unawaited(_roll(preferServer: true)),
                            child: const Text('重试'),
                          ),
                        ],
                      ),
                    ),
                  )
                : _batch.isEmpty
                ? Center(
                    child: Padding(
                      padding: const EdgeInsets.all(24),
                      child: Text(
                        _loading
                            ? '正在随机挑选影片…'
                            : '当前筛选下暂无可随机的影片，试试切换筛选或点击“换一批”。',
                        textAlign: TextAlign.center,
                        style: TextStyle(color: muted, fontSize: 14),
                      ),
                    ),
                  )
                : LayoutBuilder(
                    builder: (context, constraints) {
                      final fullScale =
                          MediaQuery.textScalerOf(context).scale(14) / 14;
                      final cardWidth =
                          (constraints.maxWidth -
                              inset * 2 -
                              12 * (columns - 1)) /
                          columns;
                      final rowExtent =
                          cardWidth * 1.5 + 12 + 40 * fullScale.clamp(1.0, 2.2);
                      return GridView.builder(
                        key: const Key('random-cards-grid'),
                        padding: EdgeInsets.fromLTRB(inset, 4, inset, 28),
                        gridDelegate: SliverGridDelegateWithFixedCrossAxisCount(
                          crossAxisCount: columns,
                          crossAxisSpacing: 12,
                          mainAxisSpacing: 16,
                          mainAxisExtent: rowExtent,
                        ),
                        itemCount: _batch.length,
                        itemBuilder: (context, index) {
                          final item = _batch[index];
                          return _RandomPosterTile(
                            item: item,
                            api: widget.api,
                            onTap: () => unawaited(widget.onItem(item)),
                          );
                        },
                      );
                    },
                  ),
          ),
        ],
      ),
    );
  }

  Widget _libraryPill({
    required String label,
    required bool selected,
    required Color accent,
    required bool dark,
    required VoidCallback onTap,
  }) => Padding(
    padding: const EdgeInsets.only(right: 8),
    child: GestureDetector(
      onTap: onTap,
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 6),
        decoration: BoxDecoration(
          color: selected
              ? accent.withValues(alpha: dark ? 0.22 : 0.14)
              : groupedColor(context),
          borderRadius: BorderRadius.circular(16),
          border: Border.all(
            color: selected
                ? accent.withValues(alpha: 0.72)
                : Theme.of(context).colorScheme.outlineVariant,
          ),
        ),
        child: Text(
          label,
          style: TextStyle(
            fontSize: 12,
            fontWeight: selected ? FontWeight.w600 : FontWeight.w400,
            color: selected ? accent : labelColor(context),
          ),
        ),
      ),
    ),
  );
}

class _RandomPosterTile extends StatelessWidget {
  const _RandomPosterTile({
    required this.item,
    required this.api,
    required this.onTap,
  });

  final MediaItem item;
  final EmbyClient api;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final url = posterUrl(api, item);
    final played = object(item.data['UserData'])['Played'] == true;
    final sub = [
      if (item.year.isNotEmpty) item.year,
      item.type == 'Series' ? '剧集' : '电影',
      if (played) '已看',
    ].join(' · ');

    return Semantics(
      button: true,
      label: item.title,
      child: GestureDetector(
        onTap: onTap,
        behavior: HitTestBehavior.opaque,
        child: PosterPressFeedback(
          child: PosterActionRegion(
            item: item,
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                AspectRatio(
                  aspectRatio: 2 / 3,
                  child: ClipRRect(
                    borderRadius: BorderRadius.circular(12),
                    child: Stack(
                      fit: StackFit.expand,
                      children: [
                        DecoratedBox(
                          decoration: BoxDecoration(
                            color: Theme.of(
                              context,
                            ).colorScheme.surfaceContainerHighest,
                            borderRadius: BorderRadius.circular(12),
                            border: Border.all(
                              color: Theme.of(
                                context,
                              ).colorScheme.outlineVariant,
                            ),
                          ),
                          child: url != null
                              ? Poster(
                                  key: ValueKey('random-art-${item.id}'),
                                  url: url,
                                  active: true,
                                  kind: PosterKind.poster,
                                  decodeWidth: 360,
                                  fallback: Center(
                                    child: Icon(
                                      CupertinoIcons.film,
                                      size: 28,
                                      color: secondaryColor(context),
                                    ),
                                  ),
                                )
                              : Center(
                                  child: Icon(
                                    CupertinoIcons.film,
                                    size: 28,
                                    color: secondaryColor(context),
                                  ),
                                ),
                        ),
                        if (item.rating.isNotEmpty)
                          Positioned(
                            right: 6,
                            bottom: 6,
                            child: Container(
                              padding: const EdgeInsets.symmetric(
                                horizontal: 6,
                                vertical: 2,
                              ),
                              decoration: BoxDecoration(
                                color: const Color(0xCC0D111A),
                                borderRadius: BorderRadius.circular(8),
                              ),
                              child: Text(
                                '★ ${item.rating}',
                                style: const TextStyle(
                                  color: Colors.white,
                                  fontSize: 10,
                                  fontWeight: FontWeight.w600,
                                ),
                              ),
                            ),
                          ),
                      ],
                    ),
                  ),
                ),
                const SizedBox(height: 6),
                Text(
                  item.title,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(
                    fontSize: 13,
                    fontWeight: FontWeight.w600,
                    color: labelColor(context),
                  ),
                ),
                if (sub.isNotEmpty) ...[
                  const SizedBox(height: 2),
                  Text(
                    sub,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(
                      fontSize: 11,
                      color: secondaryColor(context),
                    ),
                  ),
                ],
              ],
            ),
          ),
        ),
      ),
    );
  }
}
