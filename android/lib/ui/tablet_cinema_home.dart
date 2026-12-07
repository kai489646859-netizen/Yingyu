import 'dart:async';

import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';

import '../core/emby.dart';
import '../core/models.dart';
import '../core/video_labels.dart';
import 'episode_badge.dart';
import 'poster.dart';
import 'poster_actions.dart';
import 'poster_art.dart';
import 'phone_cinema.dart';
import 'style.dart';
import 'swipe_pages.dart';

class TabletCinemaHome extends StatefulWidget {
  const TabletCinemaHome({
    super.key,
    required this.api,
    required this.items,
    required this.active,
    required this.reducedMotion,
    required this.header,
    this.scrollController,
    this.phoneToolbar,
    this.phoneFooter,
    this.onSelect,
    required this.onDetail,
    required this.onPlay,
  });

  /// Matches Windows PC CinemaSpotlight auto-rotation cadence (6.5s).
  static const carouselInterval = Duration(milliseconds: 6500);

  final EmbyClient api;
  final List<MediaItem> items;
  final bool active, reducedMotion;
  final Widget header;
  final ScrollController? scrollController;
  final Widget? phoneToolbar, phoneFooter;
  final Future<void> Function(MediaItem) onDetail, onPlay;
  final VoidCallback? onSelect;

  @override
  State<TabletCinemaHome> createState() => _TabletCinemaHomeState();
}

class _TabletCinemaHomeState extends State<TabletCinemaHome>
    with WidgetsBindingObserver {
  final details = <String, ({MediaItem? item, DateTime expires})>{};
  final _posterStripController = ScrollController();
  String? selected;
  Timer? debounce;
  Timer? _carouselTimer;
  bool fetching = false, visibleRoute = false;
  bool _disableAnimations = false;
  bool _appForeground = true;
  bool _userInteracting = false;
  bool _stripDragging = false;
  int _tabletPointers = 0;
  bool _scrolledPastHero = false;
  bool _lastChangeAutomatic = false;
  int _autoTransitionSeq = 0;
  double _lastHeroHeight = 0;
  double _lastTileWidth = 0;
  double _lastInset = 0;

  MediaItem get current =>
      widget.items.where((item) => item.id == selected).firstOrNull ??
      widget.items.first;

  MediaItem? cached(String id) {
    final entry = details[id];
    return entry != null && entry.expires.isAfter(DateTime.now())
        ? entry.item
        : null;
  }

  bool titleMetadataPending(String id) =>
      widget.api.session != null &&
      !(details[id]?.expires.isAfter(DateTime.now()) ?? false);

  bool get _canAutoAdvance {
    if (!mounted) return false;
    if (widget.items.length <= 1) return false;
    if (!widget.active) return false;
    if (!visibleRoute) return false;
    if (!_appForeground) return false;
    if (widget.api.backgroundWork.paused) return false;
    if (widget.reducedMotion || _disableAnimations) return false;
    if (_userInteracting) return false;
    if (_scrolledPastHero) return false;
    return true;
  }

  bool _computeScrolledPastHero() {
    final scroll = widget.scrollController;
    if (scroll == null || !scroll.hasClients) return false;
    final threshold = _lastHeroHeight > 0 ? _lastHeroHeight * 0.55 : 260.0;
    return scroll.offset > threshold;
  }

  void _onPageScroll() {
    final past = _computeScrolledPastHero();
    if (past != _scrolledPastHero) {
      _scrolledPastHero = past;
      _syncCarouselTimer();
    }
  }

  void _onBackgroundWorkChanged() {
    schedule();
    _syncCarouselTimer();
  }

  void _clearInteraction() {
    _userInteracting = false;
    _stripDragging = false;
    _tabletPointers = 0;
  }

  void _setPhoneInteracting(bool interacting) {
    if (_userInteracting == interacting) return;
    _userInteracting = interacting;
    _syncCarouselTimer(reset: !interacting);
  }

  void _syncTabletInteraction() {
    final interacting = _stripDragging || _tabletPointers > 0;
    if (_userInteracting == interacting) return;
    _userInteracting = interacting;
    _syncCarouselTimer(reset: !interacting);
  }

  void _syncCarouselTimer({bool reset = false}) {
    if (!_canAutoAdvance) {
      _carouselTimer?.cancel();
      _carouselTimer = null;
      return;
    }
    if (reset) {
      _carouselTimer?.cancel();
      _carouselTimer = null;
    }
    _carouselTimer ??= Timer(
      TabletCinemaHome.carouselInterval,
      _advanceCarousel,
    );
  }

  void _advanceCarousel() {
    _carouselTimer = null;
    if (!_canAutoAdvance) return;
    final currentIndex = widget.items.indexWhere(
      (item) => item.id == current.id,
    );
    final nextIndex = currentIndex < 0
        ? 0
        : (currentIndex + 1) % widget.items.length;
    final next = widget.items[nextIndex];
    if (next.id == current.id) return;
    setState(() {
      selected = next.id;
      _lastChangeAutomatic = true;
      _autoTransitionSeq++;
    });
    _scrollTabletStripTo(nextIndex);
    schedule();
    _syncCarouselTimer();
  }

  void _scrollTabletStripTo(int index) {
    if (!_posterStripController.hasClients ||
        _userInteracting ||
        _lastTileWidth <= 0) {
      return;
    }
    final pos = _posterStripController.position;
    if (pos.maxScrollExtent <= 0) return;
    const gap = 12.0;
    final stride = _lastTileWidth + gap;
    final itemStart = _lastInset + index * stride;
    final itemEnd = itemStart + _lastTileWidth;
    final viewStart = pos.pixels;
    final viewEnd = viewStart + pos.viewportDimension;
    final double target;
    if (index == 0) {
      target = 0.0;
    } else if (itemStart >= viewStart + 8 && itemEnd <= viewEnd - 8) {
      return;
    } else {
      target = (itemStart + _lastTileWidth / 2 - pos.viewportDimension / 2)
          .clamp(0.0, pos.maxScrollExtent);
    }
    if ((target - pos.pixels).abs() < 2.0) return;
    unawaited(
      _posterStripController.animateTo(
        target,
        duration: const Duration(milliseconds: 420),
        curve: Curves.easeInOutCubic,
      ),
    );
  }

  bool _handleTabletStripScroll(ScrollNotification notification) {
    if (notification.depth != 0) return false;
    if (notification is ScrollStartNotification &&
        notification.dragDetails != null) {
      _stripDragging = true;
      _syncTabletInteraction();
    } else if (notification is UserScrollNotification &&
        notification.direction != ScrollDirection.idle) {
      _stripDragging = true;
      _syncTabletInteraction();
    } else if (notification is ScrollEndNotification && _stripDragging) {
      _stripDragging = false;
      _syncTabletInteraction();
    }
    return false;
  }

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    final lifecycle = WidgetsBinding.instance.lifecycleState;
    _appForeground =
        lifecycle == null || lifecycle == AppLifecycleState.resumed;
    widget.api.backgroundWork.addListener(_onBackgroundWorkChanged);
    widget.scrollController?.addListener(_onPageScroll);
    _scrolledPastHero = _computeScrolledPastHero();
    unawaited(
      CinemaLogoTagStore.warm(
        widget.api.session,
        onReady: () {
          if (mounted) setState(() {});
        },
      ),
    );
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    final foreground = state == AppLifecycleState.resumed;
    if (_appForeground == foreground) return;
    _appForeground = foreground;
    if (!foreground) _clearInteraction();
    _syncCarouselTimer();
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    visibleRoute =
        TickerMode.valuesOf(context).enabled &&
        (ModalRoute.isCurrentOf(context) ?? true);
    _disableAnimations = MediaQuery.disableAnimationsOf(context);
    if (!visibleRoute) _clearInteraction();
    schedule();
    _syncCarouselTimer();
  }

  @override
  void didUpdateWidget(TabletCinemaHome oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.api != widget.api) {
      oldWidget.api.backgroundWork.removeListener(_onBackgroundWorkChanged);
      widget.api.backgroundWork.addListener(_onBackgroundWorkChanged);
    }
    if (oldWidget.scrollController != widget.scrollController) {
      oldWidget.scrollController?.removeListener(_onPageScroll);
      widget.scrollController?.addListener(_onPageScroll);
      _scrolledPastHero = _computeScrolledPastHero();
    }
    if (oldWidget.active && !widget.active) {
      _clearInteraction();
    }
    unawaited(
      CinemaLogoTagStore.warm(
        widget.api.session,
        onReady: () {
          if (mounted) setState(() {});
        },
      ),
    );
    schedule();
    _syncCarouselTimer();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _carouselTimer?.cancel();
    _carouselTimer = null;
    debounce?.cancel();
    widget.api.backgroundWork.removeListener(_onBackgroundWorkChanged);
    widget.scrollController?.removeListener(_onPageScroll);
    _posterStripController.dispose();
    super.dispose();
  }

  void select(MediaItem item) {
    _syncCarouselTimer(reset: true);
    if (current.id == item.id) return;
    HapticFeedback.selectionClick();
    widget.onSelect?.call();
    setState(() {
      selected = item.id;
      _lastChangeAutomatic = false;
    });
    schedule();
  }

  void schedule() {
    debounce?.cancel();
    if (!widget.active ||
        !visibleRoute ||
        fetching ||
        widget.api.backgroundWork.paused) {
      return;
    }
    final item = current;
    if (details[item.id]?.expires.isAfter(DateTime.now()) ?? false) return;
    final hasLogo =
        mediaLogoTag(item).isNotEmpty ||
        CinemaLogoTagStore.lookup(widget.api.session, item) != null;
    if (hasLogo && (!item.playable || _range(item).isNotEmpty)) return;
    debounce = Timer(const Duration(milliseconds: 160), () => read(item));
  }

  Future<void> read(MediaItem item) async {
    final api = widget.api;
    final session = api.session;
    if (session == null || current.id != item.id) return;
    fetching = true;
    MediaItem? result;
    try {
      final candidate = MediaItem(
        await api.backgroundWork.run(
          () => api.api(
            'Users/${session.userId}/Items/${item.id}',
            query: {'Fields': 'MediaSources,MediaStreams'},
            requestTimeout: const Duration(seconds: 3),
          ),
        ),
      );
      if (candidate.id == item.id) result = candidate;
    } catch (_) {
      // Artwork and format fall back to the catalogue while offline.
    } finally {
      fetching = false;
    }
    if (!mounted || api != widget.api || session != api.session) return;
    if (!api.backgroundWork.paused) {
      if (result != null) {
        final ref = mediaLogoRef(result);
        if (ref != null) {
          CinemaLogoTagStore.remember(session, item.id, ref.itemId, ref.tag);
        } else {
          CinemaLogoTagStore.forget(session, item.id);
        }
      }
      details.remove(item.id);
      details[item.id] = (
        item: result,
        expires: DateTime.now().add(const Duration(minutes: 2)),
      );
      if (details.length > 24) details.remove(details.keys.first);
      if (current.id == item.id) setState(() {});
    }
    schedule();
  }

  @override
  Widget build(BuildContext context) {
    if (phoneCinemaOf(context)) {
      final size = MediaQuery.sizeOf(context);
      final topInset = MediaQuery.viewPaddingOf(context).top;
      final landscape = size.width > size.height;
      _lastHeroHeight =
          (landscape
              ? (size.height * .72).clamp(240.0, 340.0)
              : (size.height * .52).clamp(334.0, 520.0)) +
          topInset;
      return PhoneCinemaHome(
        api: widget.api,
        items: widget.items,
        selected: current.id,
        active: widget.active,
        reducedMotion: widget.reducedMotion,
        toolbar: widget.phoneToolbar!,
        footer: widget.phoneFooter!,
        metadata: cached,
        titleMetadataPending: titleMetadataPending,
        onSelect: select,
        onDetail: widget.onDetail,
        autoTransitionSeq: _autoTransitionSeq,
        onInteractionChanged: _setPhoneInteracting,
        onInteractionReset: () => _syncCarouselTimer(reset: true),
      );
    }
    return buildTablet(context);
  }

  Widget buildTablet(BuildContext context) => LayoutBuilder(
    builder: (context, bounds) {
      final item = current;
      final detail = cached(item.id);
      final detailRange = detail == null ? '' : _range(detail);
      final range = detailRange.isEmpty ? _range(item) : detailRange;
      final titleArt =
          mediaLogoUrl(widget.api, detail) ?? mediaLogoUrl(widget.api, item);
      final backdrop = cinemaArtworkUrl(widget.api, item, phone: false);
      final size = MediaQuery.sizeOf(context);
      final topInset = MediaQuery.viewPaddingOf(context).top;
      final bottomDock = browseBottomSpace(context, wide: 20);
      final wide = wideLayout(context);
      final inset = contentInset(context);
      final contentWidth = (bounds.maxWidth - inset * 2).clamp(
        0.0,
        double.infinity,
      );
      final tileWidth = wide
          ? (bounds.maxWidth / 7.4).clamp(92.0, 170.0)
          : (bounds.maxWidth / 5.8).clamp(96.0, 132.0);
      final heroHeight = wide
          ? size.height
          : (size.height * 0.64).clamp(560.0, 820.0);
      final actionPadding = wide
          ? (bottomDock - 4).clamp(62.0, double.infinity)
          : 24.0;
      final adaptContrast = Theme.of(context).brightness == Brightness.light;
      final surface = groupedColor(context);
      final textShadows = adaptContrast ? cinemaArtworkTextShadows : null;
      _lastHeroHeight = heroHeight;
      _lastTileWidth = tileWidth;
      _lastInset = inset;
      final reduced =
          widget.reducedMotion || MediaQuery.disableAnimationsOf(context);
      final motion = reduced
          ? Duration.zero
          : const Duration(milliseconds: 240);
      final backdropMotion = reduced
          ? Duration.zero
          : (_lastChangeAutomatic
                ? const Duration(milliseconds: 480)
                : const Duration(milliseconds: 240));
      return Listener(
        behavior: HitTestBehavior.translucent,
        onPointerDown: (_) {
          _tabletPointers++;
          _syncTabletInteraction();
        },
        onPointerUp: (_) {
          if (_tabletPointers > 0) _tabletPointers--;
          _syncTabletInteraction();
        },
        onPointerCancel: (_) {
          if (_tabletPointers > 0) _tabletPointers--;
          _syncTabletInteraction();
        },
        child: ConstrainedBox(
          constraints: BoxConstraints(minHeight: heroHeight),
          child: Stack(
            key: const Key('tablet-cinema-spotlight'),
            children: [
              Positioned.fill(
                child: _TabletHeroAlphaFade(
                  child: Stack(
                    fit: StackFit.expand,
                    children: [
                      ExcludeSemantics(
                        child: AnimatedSwitcher(
                          duration: backdropMotion,
                          switchInCurve: Curves.easeInOut,
                          switchOutCurve: Curves.easeInOut,
                          layoutBuilder: (current, previous) => Stack(
                            fit: StackFit.expand,
                            children: [...previous, ?current],
                          ),
                          child: DecoratedBox(
                            key: ValueKey(backdrop),
                            decoration: const BoxDecoration(
                              gradient: LinearGradient(
                                begin: Alignment.topRight,
                                end: Alignment.bottomLeft,
                                colors: [Color(0xFF1A1D24), Color(0xFF0A0C10)],
                              ),
                            ),
                            child: backdrop == null
                                ? null
                                : Poster(
                                    url: backdrop,
                                    active: widget.active,
                                    kind: PosterKind.artwork,
                                    backdrop: true,
                                    fallback: const SizedBox.shrink(),
                                  ),
                          ),
                        ),
                      ),
                      const DecoratedBox(
                        decoration: BoxDecoration(
                          gradient: LinearGradient(
                            begin: Alignment.centerLeft,
                            end: Alignment.centerRight,
                            colors: [
                              Color(0xB8090B0E),
                              Color(0x66090B0E),
                              Color(0x10090B0E),
                            ],
                            stops: [0, .48, 1],
                          ),
                        ),
                      ),
                      const DecoratedBox(
                        decoration: BoxDecoration(
                          gradient: LinearGradient(
                            begin: Alignment.topCenter,
                            end: Alignment.bottomCenter,
                            colors: [Color(0x4D000000), Color(0x00000000)],
                            stops: [0.0, 0.16],
                          ),
                        ),
                      ),
                    ],
                  ),
                ),
              ),
              ConstrainedBox(
                constraints: BoxConstraints(minHeight: heroHeight),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  mainAxisAlignment: MainAxisAlignment.spaceBetween,
                  children: [
                    Padding(
                      padding: EdgeInsets.only(top: topInset),
                      child: Theme(
                        data: playerTheme(context),
                        child: widget.header,
                      ),
                    ),
                    Column(
                      crossAxisAlignment: CrossAxisAlignment.stretch,
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        SizedBox(
                          height: wide
                              ? (size.height * .18).clamp(48.0, 180.0)
                              : (heroHeight * .15).clamp(40.0, 120.0),
                        ),
                        Padding(
                          padding: EdgeInsets.fromLTRB(
                            inset,
                            0,
                            inset,
                            wide ? 8 : 10,
                          ),
                          child: Align(
                            alignment: Alignment.centerLeft,
                            child: ConstrainedBox(
                              constraints: BoxConstraints(
                                maxWidth: contentWidth * (wide ? .62 : .88),
                              ),
                              child: Column(
                                mainAxisSize: MainAxisSize.min,
                                crossAxisAlignment: CrossAxisAlignment.start,
                                children: [
                                  SizedBox(
                                    height: wide ? 88 : 80,
                                    child: Align(
                                      alignment: Alignment.bottomLeft,
                                      child: Semantics(
                                        label: item.title,
                                        header: true,
                                        excludeSemantics: true,
                                        child: Poster(
                                          key: ValueKey(
                                            'cinema-title-${item.id}',
                                          ),
                                          url: titleArt,
                                          active: widget.active,
                                          kind: PosterKind.artwork,
                                          decodeWidth: 960,
                                          fit: BoxFit.contain,
                                          loadingPlaceholder:
                                              const SizedBox.shrink(),
                                          fallback:
                                              titleArt == null &&
                                                  titleMetadataPending(item.id)
                                              ? const SizedBox.shrink()
                                              : Text(
                                                  item.title,
                                                  maxLines: 2,
                                                  overflow:
                                                      TextOverflow.ellipsis,
                                                  style: TextStyle(
                                                    color: Colors.white,
                                                    fontSize: wide ? 40 : 34,
                                                    height: 1.06,
                                                    fontWeight: FontWeight.w800,
                                                    shadows: textShadows,
                                                  ),
                                                ),
                                        ),
                                      ),
                                    ),
                                  ),
                                  const SizedBox(height: 8),
                                  Wrap(
                                    spacing: 18,
                                    runSpacing: 6,
                                    children: [
                                      if (item.playable)
                                        _stat(
                                          '资源',
                                          range.isNotEmpty ? range : '封装未识别',
                                          textShadows,
                                        ),
                                      if (item.duration.inMinutes > 0)
                                        _stat(
                                          '片长',
                                          '${item.duration.inMinutes} 分钟',
                                          textShadows,
                                        ),
                                      if (item.rating.isNotEmpty)
                                        _stat('评分', item.rating, textShadows),
                                      if (item.year.isNotEmpty)
                                        _stat('上映', item.year, textShadows),
                                    ],
                                  ),
                                  if (item.overview.isNotEmpty)
                                    Padding(
                                      padding: const EdgeInsets.only(top: 8),
                                      child: Text(
                                        item.overview,
                                        maxLines: wide ? 2 : 3,
                                        overflow: TextOverflow.ellipsis,
                                        style: TextStyle(
                                          color: const Color(0xFFE2E6EE),
                                          height: 1.35,
                                          shadows: textShadows,
                                        ),
                                      ),
                                    ),
                                ],
                              ),
                            ),
                          ),
                        ),
                        HorizontalPageSwipeBoundary(
                          child: SizedBox(
                            height: tileWidth / posterAspectRatio + 12,
                            child: NotificationListener<ScrollNotification>(
                              onNotification: _handleTabletStripScroll,
                              child: ListView.separated(
                                key: const PageStorageKey(
                                  'tablet-cinema-posters',
                                ),
                                controller: _posterStripController,
                                padding: EdgeInsets.symmetric(
                                  horizontal: inset,
                                  vertical: 6,
                                ),
                                scrollDirection: Axis.horizontal,
                                itemCount: widget.items.length,
                                separatorBuilder: (_, _) =>
                                    const SizedBox(width: 12),
                                itemBuilder: (context, index) {
                                  final entry = widget.items[index];
                                  final focused = item.id == entry.id;
                                  return SizedBox(
                                    key: ValueKey('cinema-poster-${entry.id}'),
                                    width: tileWidth,
                                    child: PosterActionRegion(
                                      item: entry,
                                      active: widget.active,
                                      child: Semantics(
                                        selected: focused,
                                        child: CupertinoButton(
                                          padding: EdgeInsets.zero,
                                          onFocusChange: (focus) {
                                            if (focus) select(entry);
                                          },
                                          onPressed: () => select(entry),
                                          child: Semantics(
                                            label: entry.title,
                                            child: AnimatedContainer(
                                              duration: motion,
                                              padding: const EdgeInsets.all(3),
                                              decoration: BoxDecoration(
                                                borderRadius:
                                                    BorderRadius.circular(13),
                                                border: Border.all(
                                                  width: focused ? 2.5 : 2,
                                                  color: focused
                                                      ? Colors.white
                                                      : Colors.transparent,
                                                ),
                                              ),
                                              child: ClipRRect(
                                                borderRadius:
                                                    BorderRadius.circular(8),
                                                child: Stack(
                                                  fit: StackFit.expand,
                                                  children: [
                                                    Poster(
                                                      url: posterUrl(
                                                        widget.api,
                                                        entry,
                                                      ),
                                                      active: widget.active,
                                                    ),
                                                    EpisodeBadge(item: entry),
                                                  ],
                                                ),
                                              ),
                                            ),
                                          ),
                                        ),
                                      ),
                                    ),
                                  );
                                },
                              ),
                            ),
                          ),
                        ),
                        Padding(
                          padding: EdgeInsets.fromLTRB(
                            inset,
                            4,
                            inset,
                            actionPadding,
                          ),
                          child: _TabletCinemaActions(
                            scroll: widget.scrollController,
                            adaptContrast: adaptContrast,
                            surface: surface,
                            heroHeight: heroHeight,
                            bottomPadding: actionPadding,
                            builder: (contrast) => Wrap(
                              spacing: 10,
                              runSpacing: 6,
                              children: [
                                if (item.playable)
                                  FilledButton.icon(
                                    key: const Key('tablet-cinema-play'),
                                    onPressed: () => widget.onPlay(item),
                                    icon: const Icon(
                                      CupertinoIcons.play_fill,
                                      size: 18,
                                    ),
                                    label: const Text('播放'),
                                    style: ButtonStyle(
                                      animationDuration: contrast == null
                                          ? null
                                          : Duration.zero,
                                      minimumSize: const WidgetStatePropertyAll(
                                        Size(112, 44),
                                      ),
                                      backgroundColor:
                                          const WidgetStatePropertyAll(
                                            Colors.transparent,
                                          ),
                                      foregroundColor: WidgetStatePropertyAll(
                                        contrast?.foreground(context) ??
                                            Colors.white,
                                      ),
                                      iconColor: contrast == null
                                          ? null
                                          : WidgetStatePropertyAll(
                                              contrast.foreground(context),
                                            ),
                                      backgroundBuilder:
                                          liquidGlassButtonBackgroundBuilder(
                                            tone: LiquidGlassButtonTone.primary,
                                            blur: true,
                                            radius: 22,
                                            backdropContrast: contrast,
                                          ),
                                    ),
                                  ),
                                OutlinedButton.icon(
                                  key: const Key('tablet-cinema-detail'),
                                  onPressed: () => widget.onDetail(item),
                                  icon: const Icon(
                                    CupertinoIcons.info_circle,
                                    size: 18,
                                  ),
                                  label: const Text('详情'),
                                  style: ButtonStyle(
                                    animationDuration: contrast == null
                                        ? null
                                        : Duration.zero,
                                    minimumSize: const WidgetStatePropertyAll(
                                      Size(112, 44),
                                    ),
                                    backgroundColor:
                                        const WidgetStatePropertyAll(
                                          Colors.transparent,
                                        ),
                                    foregroundColor: WidgetStatePropertyAll(
                                      contrast?.foreground(context) ??
                                          Colors.white,
                                    ),
                                    iconColor: contrast == null
                                        ? null
                                        : WidgetStatePropertyAll(
                                            contrast.foreground(context),
                                          ),
                                    side: const WidgetStatePropertyAll(
                                      BorderSide.none,
                                    ),
                                    backgroundBuilder:
                                        liquidGlassButtonBackgroundBuilder(
                                          tone: LiquidGlassButtonTone.floating,
                                          radius: 22,
                                          backdropContrast: contrast,
                                        ),
                                  ),
                                ),
                              ],
                            ),
                          ),
                        ),
                      ],
                    ),
                  ],
                ),
              ),
            ],
          ),
        ),
      );
    },
  );

  Widget _stat(String label, String value, List<Shadow>? shadows) => Column(
    crossAxisAlignment: CrossAxisAlignment.start,
    children: [
      Text(
        label,
        style: TextStyle(
          color: const Color(0xFFC6D2E8),
          fontSize: 12,
          shadows: shadows,
        ),
      ),
      Text(
        value,
        style: TextStyle(
          color: Colors.white,
          fontSize: 16,
          fontWeight: FontWeight.w600,
          shadows: shadows,
        ),
      ),
    ],
  );
}

const _tabletScrimStops = [
  0.0,
  0.16,
  0.50,
  0.58,
  0.66,
  0.74,
  0.82,
  0.90,
  0.96,
  1.0,
];

List<Color> _tabletScrimColors(Color surface) => [
  const Color(0x4D000000),
  const Color(0x00000000),
  surface.withValues(alpha: 0),
  surface.withValues(alpha: 0.05),
  surface.withValues(alpha: 0.16),
  surface.withValues(alpha: 0.36),
  surface.withValues(alpha: 0.62),
  surface.withValues(alpha: 0.85),
  surface.withValues(alpha: 0.96),
  surface,
];

class _TabletCinemaActions extends StatelessWidget {
  const _TabletCinemaActions({
    required this.scroll,
    required this.adaptContrast,
    required this.surface,
    required this.heroHeight,
    required this.bottomPadding,
    required this.builder,
  });

  final ScrollController? scroll;
  final bool adaptContrast;
  final Color surface;
  final double heroHeight, bottomPadding;
  final Widget Function(GlassBackdropContrast?) builder;

  @override
  Widget build(BuildContext context) {
    if (!adaptContrast) return builder(null);
    return _buildActions();
  }

  Widget _buildActions() {
    final stops = _tabletScrimColors(surface);
    double brightnessAt(double fromBottom, Color artwork) {
      final position = (1 - fromBottom / heroHeight).clamp(0.0, 1.0);
      final end = _tabletScrimStops
          .indexWhere((stop) => stop >= position)
          .clamp(1, stops.length - 1);
      final start = _tabletScrimStops[end - 1];
      final fraction = (position - start) / (_tabletScrimStops[end] - start);
      final shade = Color.lerp(stops[end - 1], stops[end], fraction)!;
      final face = Color.alphaBlend(
        const Color(0x26FFFFFF),
        Color.alphaBlend(shade, artwork),
      );
      return face.computeLuminance();
    }

    final light =
        brightnessAt(bottomPadding + 22, const Color(0xFF394048)) >= .21;
    final mixed = light
        ? brightnessAt(bottomPadding + 44, Colors.black) < .25
        : brightnessAt(bottomPadding, const Color(0xFF909399)) > .16;
    return builder(GlassBackdropContrast(light: light, mixed: mixed));
  }
}

const _tabletHeroFadeStops = [
  0.0,
  0.50,
  0.58,
  0.66,
  0.74,
  0.82,
  0.90,
  0.96,
  1.0,
];

const _tabletHeroFadeColors = [
  Color(0xFFFFFFFF),
  Color(0xFFFFFFFF),
  Color(0xF2FFFFFF),
  Color(0xD6FFFFFF),
  Color(0xA3FFFFFF),
  Color(0x61FFFFFF),
  Color(0x26FFFFFF),
  Color(0x0AFFFFFF),
  Color(0x00FFFFFF),
];

/// Smoothly dissolves the bottom of the full-bleed hero backdrop & scrim into
/// alpha 0 via a multi-stop smoothstep dstIn mask so the exact underlying
/// light/dark page canvas shows through with zero seam at rest or while scrolling.
class _TabletHeroAlphaFade extends StatelessWidget {
  const _TabletHeroAlphaFade({required this.child});

  final Widget child;

  @override
  Widget build(BuildContext context) {
    return ShaderMask(
      key: const Key('tablet-cinema-bottom-scrim'),
      blendMode: BlendMode.dstIn,
      shaderCallback: (bounds) => const LinearGradient(
        begin: Alignment.topCenter,
        end: Alignment.bottomCenter,
        colors: _tabletHeroFadeColors,
        stops: _tabletHeroFadeStops,
      ).createShader(bounds),
      child: child,
    );
  }
}

String _range(MediaItem item) {
  final sources = objects(item.data['MediaSources']);
  if (sources.length <= 1) return videoRangeLabel(resourceVideo(item));
  final formats = sources
      .map(
        (source) => videoRangeLabel(
          resourceVideo(item, sourceId: source['Id']?.toString() ?? ''),
        ),
      )
      .toSet();
  if (formats.length == 1) return formats.single;
  if (formats.length == 2 && !formats.contains('')) return formats.join(' / ');
  return '多种资源';
}
