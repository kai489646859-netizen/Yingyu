import 'release_refresh.dart';
import 'poster_actions.dart';
import 'home_visibility.dart';
import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/foundation.dart' show listEquals;
import 'package:flutter/material.dart' show Colors, Theme;
import 'package:flutter/rendering.dart' show RenderSliver, ScrollCacheExtent;
import '../core/home_feed.dart';
import '../core/models.dart';
import 'continue_watching.dart';
import 'poster.dart';
import 'poster_art.dart';
import 'poster_service.dart';
import 'style.dart';
import 'poster_motion.dart';
import 'episode_badge.dart';
import 'scroll_to_top.dart';
import 'swipe_pages.dart';
import 'home_order.dart';
import 'random_discovery_page.dart';
import 'surface.dart';
import 'tablet_cinema_home.dart';

class HomeDashboard extends StatefulWidget {
  const HomeDashboard({
    super.key,
    required this.feed,
    required this.active,
    required this.onItem,
    required this.onPlay,
    this.onResumeAll,
    this.onResumeDetail,
    this.onSearch,
    this.onFavorites,
    this.reducedMotion = false,
    this.connectionRetrying = false,
  });
  final HomeFeed feed;
  final bool active;
  final bool reducedMotion;
  final bool connectionRetrying;
  final Future<void> Function(MediaItem) onItem, onPlay;
  final VoidCallback? onResumeAll;
  final VoidCallback? onSearch, onFavorites;
  final Future<void> Function(MediaItem)? onResumeDetail;
  @override
  State<HomeDashboard> createState() => _HomeDashboardState();
}

class _HomeDashboardState extends State<HomeDashboard>
    with WidgetsBindingObserver {
  Timer? timer;
  Timer? featuredDayTimer;
  Future<void>? refreshJob;
  bool foreground = true, routeCurrent = false;
  final scroll = ScrollController();
  final _featuredSliver = GlobalKey();
  Object? _warmOwner;
  Object? _warmSession;
  List<({String url, PosterKind kind})>? _warmImages;
  (Session, int, bool)? _featuredScope;
  String? _featuredLead;
  bool _featuredLeadSettled = false;

  void cancelArtworkWarmup() {
    if (_warmOwner case final owner?) PosterDemand.set(owner, null);
    _warmOwner = null;
    _warmSession = null;
    _warmImages = null;
  }

  void planArtworkWarmup(List<MediaItem> featured, {required bool phone}) {
    final api = widget.feed.api;
    final session = api.session;
    if (!widget.active ||
        !foreground ||
        !routeCurrent ||
        api.backgroundWork.paused ||
        PosterDemand.loadingPaused.value ||
        session == null ||
        featured.isEmpty) {
      cancelArtworkWarmup();
      return;
    }
    final targets = <({String url, PosterKind kind})>{};
    final covers = <({String url, PosterKind kind}), String>{};
    for (final item in featured) {
      final poster = phone ? null : posterUrl(api, item);
      if (poster != null) {
        final cover = (url: poster, kind: PosterKind.poster);
        targets.add(cover);
        covers.putIfAbsent(cover, () => item.id);
      }
      final backdrop = cinemaArtworkUrl(api, item, phone: phone);
      if (backdrop != null) {
        final art = (url: backdrop, kind: PosterKind.artwork);
        targets.add(art);
        if (phone) covers.putIfAbsent(art, () => item.id);
      }
      if (mediaLogoUrl(api, item) case final logo?) {
        targets.add((url: logo, kind: PosterKind.artwork));
      }
    }
    final images = targets.toList();
    if (identical(_warmSession, session) && listEquals(_warmImages, images)) {
      return;
    }
    cancelArtworkWarmup();
    _warmSession = session;
    _warmImages = images;
    final owner = _warmOwner = Object();
    bool current() =>
        mounted &&
        identical(_warmOwner, owner) &&
        identical(widget.feed.api, api) &&
        identical(api.session, session) &&
        widget.active &&
        foreground &&
        routeCurrent &&
        !api.backgroundWork.paused &&
        !PosterDemand.loadingPaused.value;
    Future<void> useReadyCover(String id) async {
      if (!current() || _featuredLeadSettled) return;
      final first = covers.entries
          .where((e) => e.value == featured.first.id)
          .firstOrNull;
      if (id != featured.first.id &&
          first != null &&
          await homeImageCached(first.key.url, first.key.kind)) {
        id = featured.first.id;
      }
      if (!current() || _featuredLeadSettled) return;
      _featuredLeadSettled = true;
      if (id != featured.first.id) setState(() => _featuredLead = id);
    }

    WidgetsBinding.instance.addPostFrameCallback((_) async {
      // Look across today's covers before opening any optional download.
      for (final cover in covers.entries) {
        if (!current() || _featuredLeadSettled) break;
        if (await homeImageCached(cover.key.url, cover.key.kind)) {
          await useReadyCover(cover.value);
          break;
        }
      }
      for (final image in images) {
        if (!current()) break;
        final ready = await warmHomeImage(
          owner,
          image.url,
          current,
          kind: image.kind,
        );
        final id = covers[image];
        if (ready && id != null) await useReadyCover(id);
      }
    });
  }

  void scheduleFeaturedDay(bool cinema, DateTime now) {
    if (!cinema || !widget.active || !foreground || !routeCurrent) {
      featuredDayTimer?.cancel();
      featuredDayTimer = null;
      return;
    }
    featuredDayTimer ??= Timer(
      DateTime(now.year, now.month, now.day + 1).difference(now),
      () {
        featuredDayTimer = null;
        if (mounted) setState(() {});
      },
    );
  }

  void backgroundChanged() {
    if (widget.feed.api.backgroundWork.paused ||
        PosterDemand.loadingPaused.value) {
      cancelArtworkWarmup();
    }
    schedule();
    scheduleMicrotask(() {
      if (mounted) setState(() {});
    });
  }

  void schedule() {
    timer?.cancel();
    if (!foreground ||
        !widget.active ||
        !routeCurrent ||
        widget.feed.browse == null ||
        widget.feed.api.backgroundWork.paused) {
      return;
    }
    timer = Timer(widget.feed.browse!.preferences.interval, () async {
      if (mounted &&
          foreground &&
          widget.active &&
          ModalRoute.of(context)?.isCurrent == true) {
        await refresh();
      } else if (mounted) {
        schedule();
      }
    });
  }

  Future<void> refresh({bool force = false}) {
    if (refreshJob != null && !force) return refreshJob!;
    timer?.cancel();
    late final Future<void> task;
    task = widget.feed.refresh(force: force).whenComplete(() {
      if (identical(refreshJob, task)) {
        refreshJob = null;
        if (mounted) schedule();
      }
    });
    return refreshJob = task;
  }

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    widget.feed.browse?.preferences.addListener(schedule);
    widget.feed.api.backgroundWork.addListener(backgroundChanged);
    PosterDemand.loadingPaused.addListener(backgroundChanged);
    unawaited(refresh());
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    routeCurrent =
        (ModalRoute.isCurrentOf(context) ?? true) &&
        TickerMode.valuesOf(context).enabled;
    if (!routeCurrent) cancelArtworkWarmup();
    schedule();
  }

  @override
  void dispose() {
    timer?.cancel();
    featuredDayTimer?.cancel();
    scroll.dispose();
    cancelArtworkWarmup();
    widget.feed.browse?.preferences.removeListener(schedule);
    widget.feed.api.backgroundWork.removeListener(backgroundChanged);
    PosterDemand.loadingPaused.removeListener(backgroundChanged);
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  void didUpdateWidget(covariant HomeDashboard oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (!identical(oldWidget.feed, widget.feed)) {
      cancelArtworkWarmup();
      oldWidget.feed.browse?.preferences.removeListener(schedule);
      oldWidget.feed.api.backgroundWork.removeListener(backgroundChanged);
      widget.feed.browse?.preferences.addListener(schedule);
      widget.feed.api.backgroundWork.addListener(backgroundChanged);
    }
    if (!widget.active) cancelArtworkWarmup();
    schedule();
    if (widget.active && !oldWidget.active) {
      unawaited(refresh());
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    foreground = state == AppLifecycleState.resumed;
    if (!foreground) cancelArtworkWarmup();
    if (mounted) setState(() {});
    schedule();
    if (state == AppLifecycleState.resumed &&
        widget.active &&
        ModalRoute.of(context)?.isCurrent == true) {
      unawaited(refresh());
    }
  }

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: Listenable.merge([widget.feed, widget.feed.api.connection]),
    builder: (context, _) {
      final feed = widget.feed;
      final sections = feed.displaySections;
      final visibility = feed.store.homeOrder;
      final resolving = !visibility.ready(feed.account);
      final tablet = tabletCinemaOf(context);
      final phone = phoneCinemaOf(context);
      final cinema = tablet || phone;
      final now = DateTime.now();
      final localDay = now.year * 10000 + now.month * 100 + now.day;
      scheduleFeaturedDay(cinema, now);
      final daily = cinema && !resolving
          ? feed.cinemaFeatured(
              [
                for (final section in sections)
                  ...HomeVisibilityScope.visible(
                    context,
                    feed.account,
                    section.items,
                  ),
                ...HomeVisibilityScope.visible(
                  context,
                  feed.account,
                  feed.resume,
                ),
              ],
              localDay,
              limit: phone ? 6 : 14,
            )
          : const <MediaItem>[];
      final scope = (feed.account, localDay, phone);
      if (_featuredScope != scope) {
        _featuredScope = scope;
        _featuredLead = null;
        _featuredLeadSettled = false;
        cancelArtworkWarmup();
      } else if (_featuredLead != null &&
          daily.isNotEmpty &&
          !daily.any((item) => item.id == _featuredLead)) {
        _featuredLead = null;
        _featuredLeadSettled = false;
        cancelArtworkWarmup();
      }
      planArtworkWarmup(daily, phone: phone);
      final lead = daily.indexWhere((item) => item.id == _featuredLead);
      final featured = lead > 0
          ? [daily[lead], ...daily.take(lead), ...daily.skip(lead + 1)]
          : daily;
      final readError =
          feed.error ??
          [
            if (feed.resumeError != null) '继续观看：${feed.resumeError}',
            for (final section in sections)
              if (section.error != null)
                '${section.library.title}：${section.error}',
          ].join('\n');
      final randomCandidates = <MediaItem>[
        ...featured,
        for (final section in sections) ...section.items,
        ...feed.resume,
      ];
      final fixedCinemaHeader = tablet && featured.isNotEmpty;
      final pinnedPhoneNotice = !fixedCinemaHeader && featured.isNotEmpty;
      final pageNotice = context
          .dependOnInheritedWidgetOfExactType<PageHeaderAction>()
          ?.notice;
      Widget buildHeader({GlassBackdropContrast? contrast}) => SectionHeading(
        '首页',
        titleWidget: featured.isNotEmpty ? const SizedBox.shrink() : null,
        showNotice: fixedCinemaHeader || featured.isEmpty,
        trailing: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            if (!tablet)
              headerAction(
                'home-search',
                '搜索',
                CupertinoIcons.search,
                widget.onSearch,
                overLightBackdrop: featured.isEmpty,
                contrast: contrast,
              ),
            headerAction(
              'home-random',
              '随机推荐影片',
              CupertinoIcons.shuffle,
              () => _openRandomDiscovery(context, randomCandidates),
              overLightBackdrop: featured.isEmpty,
              contrast: contrast,
            ),
            headerAction(
              'home-order',
              '分区排序',
              CupertinoIcons.line_horizontal_3_decrease,
              () =>
                  showSurface<void>(context, (_) => HomeOrderPage(feed: feed)),
              overLightBackdrop: featured.isEmpty,
              contrast: contrast,
            ),
            headerAction(
              'home-refresh',
              '刷新首页',
              CupertinoIcons.refresh,
              feed.loading ? null : () => refresh(force: true),
              overLightBackdrop: featured.isEmpty,
              contrast: contrast,
            ),
          ],
        ),
      );
      final header = buildHeader();
      final dashboard = PosterMotionScope(
        active: widget.active,
        reducedMotion: widget.reducedMotion,
        child: Column(
          children: [
            if (featured.isEmpty)
              Padding(
                padding: EdgeInsets.only(
                  top: cinema ? MediaQuery.viewPaddingOf(context).top : 0,
                ),
                child: header,
              ),
            Expanded(
              child: ScrollToTop(
                controller: scroll,
                bottom:
                    browseBottomSpace(context, wide: 20) -
                    (wideLayout(context) ? 0 : 6),
                child: ReleaseRefreshScrollView(
                  onRefresh: () => refresh(force: true),
                  busy: feed.loading,
                  key: const PageStorageKey('home-feed'),
                  controller: scroll,
                  scrollCacheExtent: const ScrollCacheExtent.pixels(300),
                  physics: const BouncingScrollPhysics(
                    parent: AlwaysScrollableScrollPhysics(),
                  ),
                  slivers: [
                    if (featured.isNotEmpty)
                      SliverToBoxAdapter(
                        key: _featuredSliver,
                        child: TabletCinemaHome(
                          key: ValueKey((feed.account, localDay)),
                          api: feed.api,
                          items: featured,
                          active: widget.active,
                          reducedMotion: widget.reducedMotion,
                          scrollController: scroll,
                          header: fixedCinemaHeader
                              ? const SectionHeading(
                                  '首页',
                                  titleWidget: SizedBox(height: 44),
                                  showPageAction: false,
                                  showNotice: false,
                                )
                              : header,
                          phoneToolbar: phone ? phoneToolbar(context) : null,
                          phoneFooter: phone
                              ? Padding(
                                  padding: const EdgeInsets.symmetric(
                                    horizontal: 10,
                                  ),
                                  child: Row(
                                    mainAxisAlignment:
                                        MainAxisAlignment.spaceBetween,
                                    children: [
                                      headerAction(
                                        'home-order',
                                        '分区排序',
                                        CupertinoIcons
                                            .line_horizontal_3_decrease,
                                        () => showSurface<void>(
                                          context,
                                          (_) => HomeOrderPage(feed: feed),
                                        ),
                                        overLightBackdrop: true,
                                      ),
                                      headerAction(
                                        'home-refresh',
                                        '刷新首页',
                                        CupertinoIcons.refresh,
                                        feed.loading
                                            ? null
                                            : () => refresh(force: true),
                                        overLightBackdrop: true,
                                      ),
                                    ],
                                  ),
                                )
                              : null,
                          onDetail: widget.onItem,
                          onPlay: widget.onPlay,
                          onSelect: () => _featuredLeadSettled = true,
                        ),
                      ),
                    if (resolving)
                      SliverToBoxAdapter(
                        child: MessagePanel(
                          visibility.visibilityError(feed.account) ??
                              '正在核对分区可见范围',
                          busy:
                              visibility.visibilityError(feed.account) == null,
                          retry:
                              visibility.visibilityError(feed.account) ==
                                      null ||
                                  readError.isNotEmpty ||
                                  !allowSectionRetry
                              ? null
                              : () =>
                                    feed.browse?.ensureVisibility(force: true),
                        ),
                      ),
                    SliverToBoxAdapter(
                      child: ContinueWatching(
                        feed: feed,
                        active: widget.active,
                        allowRetry: false,
                        showError: false,
                        onPlay: widget.onPlay,
                        onDetail: widget.onResumeDetail ?? widget.onItem,
                        onViewAll: widget.onResumeAll,
                      ),
                    ),
                    if (phone && !resolving && sections.isNotEmpty)
                      SliverToBoxAdapter(child: phoneLibraries(sections)),
                    if (readError.isNotEmpty)
                      SliverToBoxAdapter(
                        child: MessagePanel(
                          readError,
                          retry: allowSectionRetry ? feed.retry : null,
                        ),
                      ),
                    if (!resolving &&
                        feed.error == null &&
                        (sections.isEmpty ||
                            (!feed.loading &&
                                HomeVisibilityScope.visible(
                                  context,
                                  feed.account,
                                  feed.resume,
                                ).isEmpty &&
                                feed.resumeError == null &&
                                sections.every(
                                  (section) =>
                                      !section.loading &&
                                      section.error == null &&
                                      HomeVisibilityScope.visible(
                                        context,
                                        feed.account,
                                        section.items,
                                      ).isEmpty,
                                ))))
                      SliverFillRemaining(
                        hasScrollBody: false,
                        child: MessagePanel(
                          feed.loading
                              ? '正在读取首页'
                              : sections.isEmpty && feed.sections.isNotEmpty
                              ? '首页分区已隐藏，可在分区排序中开启'
                              : '没有可显示的媒体库',
                          busy: feed.loading,
                          icon: CupertinoIcons.rectangle_stack,
                        ),
                      ),
                    SliverList.builder(
                      itemCount: sections.length,
                      itemBuilder: (context, index) => section(sections[index]),
                    ),
                    SliverToBoxAdapter(
                      child: SizedBox(
                        height: browseBottomSpace(context, wide: 32),
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ],
        ),
      );
      return Stack(
        fit: StackFit.expand,
        children: [
          dashboard,
          if (pinnedPhoneNotice && pageNotice != null)
            Positioned(
              top: MediaQuery.viewPaddingOf(context).top + (phone ? 54 : 8),
              left: 0,
              right: 0,
              child: pageNotice,
            ),
          if (fixedCinemaHeader)
            Positioned(
              top: MediaQuery.viewPaddingOf(context).top,
              left: 0,
              right: 0,
              child: Theme(
                data: playerTheme(context),
                child: Theme.of(context).brightness == Brightness.dark
                    ? header
                    : ListenableBuilder(
                        listenable: scroll,
                        builder: (_, _) {
                          final render = _featuredSliver.currentContext
                              ?.findRenderObject();
                          final heroExtent = render is RenderSliver
                              ? render.geometry?.scrollExtent
                              : null;
                          final top = scroll.hasClients ? scroll.offset : 0.0;
                          final center =
                              top + MediaQuery.viewPaddingOf(context).top + 24;
                          final light =
                              heroExtent != null && center >= heroExtent - 30;
                          return buildHeader(
                            contrast: GlassBackdropContrast(
                              light: light,
                              mixed: !light || center < heroExtent + 20,
                            ),
                          );
                        },
                      ),
              ),
            ),
        ],
      );
    },
  );

  void _openRandomDiscovery(BuildContext context, List<MediaItem> candidates) {
    final actionsScope = PosterActionsScope.maybeOf(context);
    final homeOrder = HomeVisibilityScope.of(context);
    final libs = [for (final section in widget.feed.sections) section.library];
    unawaited(
      Navigator.push(
        context,
        CupertinoPageRoute<void>(
          builder: (_) {
            Widget page = RandomDiscoveryPage(
              api: widget.feed.api,
              onItem: widget.onItem,
              initialCandidates: candidates,
              libraries: libs,
            );
            if (actionsScope != null) {
              page = PosterActionsScope(
                sync: actionsScope.sync,
                preferences: actionsScope.preferences,
                feed: actionsScope.feed,
                onItem: actionsScope.onItem,
                onDownload: actionsScope.onDownload,
                enabled: actionsScope.enabled,
                child: page,
              );
            }
            if (homeOrder != null) {
              page = HomeVisibilityScope(order: homeOrder, child: page);
            }
            return page;
          },
        ),
      ),
    );
  }

  Widget phoneToolbar(BuildContext context) {
    final contrast = Theme.of(context).brightness == Brightness.light
        ? const GlassBackdropContrast(light: false, mixed: true)
        : null;
    final actions = context
        .dependOnInheritedWidgetOfExactType<PageHeaderAction>();
    final maxAccountWidth = (MediaQuery.sizeOf(context).width * 0.34).clamp(
      92.0,
      148.0,
    );
    return Column(
      children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(12, 6, 12, 0),
          child: Row(
            children: [
              if (actions?.action case final action?)
                ConstrainedBox(
                  constraints: BoxConstraints(maxWidth: maxAccountWidth),
                  child: Theme(
                    data: playerTheme(context),
                    child: LiquidGlassButtonSurface(
                      tone: LiquidGlassButtonTone.floating,
                      radius: 24,
                      child: action,
                    ),
                  ),
                ),
              const Expanded(
                child: Padding(
                  padding: EdgeInsets.symmetric(horizontal: 6),
                  child: Text(
                    '映屿',
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    textAlign: TextAlign.center,
                    style: TextStyle(
                      color: Colors.white,
                      fontSize: 21,
                      fontWeight: FontWeight.w800,
                      shadows: [Shadow(blurRadius: 7, color: Colors.black54)],
                    ),
                  ),
                ),
              ),
              phoneToolbarButton(
                context,
                'home-random',
                '随机推荐',
                CupertinoIcons.shuffle,
                () {
                  final candidates = [
                    for (final section in widget.feed.sections)
                      ...section.items,
                  ];
                  _openRandomDiscovery(context, candidates);
                },
                contrast: contrast,
              ),
              if (widget.onFavorites != null) ...[
                const SizedBox(width: 6),
                phoneToolbarButton(
                  context,
                  'phone-cinema-favorites',
                  '收藏',
                  CupertinoIcons.heart,
                  widget.onFavorites,
                  contrast: contrast,
                ),
              ],
              if (widget.onSearch != null) ...[
                const SizedBox(width: 6),
                phoneToolbarButton(
                  context,
                  'home-search',
                  '搜索',
                  CupertinoIcons.search,
                  widget.onSearch,
                  contrast: contrast,
                ),
              ],
            ],
          ),
        ),
      ],
    );
  }

  Widget phoneToolbarButton(
    BuildContext context,
    String id,
    String label,
    IconData icon,
    VoidCallback? onPressed, {
    GlassBackdropContrast? contrast,
  }) => CupertinoButton(
    key: ValueKey(id),
    padding: EdgeInsets.zero,
    minimumSize: const Size(40, 40),
    onPressed: onPressed,
    child: LiquidGlassButtonSurface(
      circular: true,
      radius: 20,
      tone: LiquidGlassButtonTone.floating,
      enabled: onPressed != null,
      backdropContrast: onPressed == null ? null : contrast,
      child: SizedBox.square(
        dimension: 40,
        child: Icon(
          icon,
          size: 20,
          color: contrast?.foreground(context) ?? Colors.white,
          semanticLabel: label,
        ),
      ),
    ),
  );

  Widget phoneLibraries(List<HomeSection> sections) => Builder(
    builder: (context) {
      final textScale = (MediaQuery.textScalerOf(context).scale(14) / 14).clamp(
        1.0,
        1.35,
      );
      return Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Padding(
            padding: EdgeInsets.fromLTRB(16, 14, 16, 8),
            child: Text(
              '媒体库',
              style: TextStyle(fontSize: 20, fontWeight: FontWeight.w700),
            ),
          ),
          HorizontalPageSwipeBoundary(
            child: SizedBox(
              height: (96 * textScale).roundToDouble(),
              child: ListView.separated(
                key: const PageStorageKey('phone-cinema-libraries'),
                scrollDirection: Axis.horizontal,
                padding: const EdgeInsets.symmetric(horizontal: 16),
                itemCount: sections.length,
                separatorBuilder: (_, _) => const SizedBox(width: 10),
                itemBuilder: (context, index) {
                  final section = sections[index];
                  final items = HomeVisibilityScope.visible(
                    context,
                    widget.feed.account,
                    section.items,
                  );
                  return SizedBox(
                    width: 156,
                    child: ClipRRect(
                      borderRadius: BorderRadius.circular(13),
                      child: CupertinoButton(
                        key: ValueKey(
                          'phone-cinema-library-${section.library.id}',
                        ),
                        padding: EdgeInsets.zero,
                        onPressed: () => widget.onItem(section.library),
                        child: Stack(
                          fit: StackFit.expand,
                          children: [
                            ColoredBox(color: groupedColor(context)),
                            if (items.isNotEmpty)
                              Row(
                                children: [
                                  for (final item in items.take(3))
                                    Expanded(
                                      child: Poster(
                                        url: posterUrl(widget.feed.api, item),
                                        active: widget.active,
                                      ),
                                    ),
                                ],
                              ),
                            const DecoratedBox(
                              decoration: BoxDecoration(
                                gradient: LinearGradient(
                                  begin: Alignment.topCenter,
                                  end: Alignment.bottomCenter,
                                  colors: [
                                    Color(0x13202831),
                                    Color(0xF3161C25),
                                  ],
                                ),
                              ),
                            ),
                            Positioned(
                              left: 12,
                              right: 10,
                              bottom: 10,
                              child: Text(
                                section.library.title,
                                maxLines: 1,
                                overflow: TextOverflow.ellipsis,
                                style: const TextStyle(
                                  color: Colors.white,
                                  fontSize: 14,
                                  fontWeight: FontWeight.w700,
                                ),
                              ),
                            ),
                          ],
                        ),
                      ),
                    ),
                  );
                },
              ),
            ),
          ),
          const SizedBox(height: 8),
        ],
      );
    },
  );

  Widget headerAction(
    String id,
    String label,
    IconData icon,
    VoidCallback? action, {
    bool overLightBackdrop = false,
    GlassBackdropContrast? contrast,
  }) {
    final overBackdrop =
        (phoneCinemaOf(context) || tabletCinemaOf(context)) &&
        !overLightBackdrop;
    final dark = Theme.of(context).brightness == Brightness.dark;
    final dim = phoneValue(context, 36.0, 40.0);
    final iconColor = action == null
        ? secondaryColor(context)
        : contrast?.foreground(context) ??
              (overBackdrop
                  ? Colors.white
                  : dark
                  ? Colors.white
                  : const Color(0xFF1C2028));
    return Padding(
      padding: const EdgeInsets.only(left: 6),
      child: Semantics(
        label: label,
        button: true,
        child: CupertinoButton(
          key: ValueKey(id),
          padding: EdgeInsets.zero,
          minimumSize: const Size(44, 44),
          onPressed: action,
          child: LiquidGlassButtonSurface(
            circular: true,
            radius: dim / 2,
            tone: overBackdrop
                ? LiquidGlassButtonTone.floating
                : LiquidGlassButtonTone.neutral,
            enabled: action != null,
            backdropContrast: action == null ? null : contrast,
            child: SizedBox.square(
              dimension: dim,
              child: Center(
                child: id == 'home-order'
                    ? SizedBox(
                        width: phoneValue(context, 20, 22),
                        height: phoneValue(context, 20, 22),
                        child: FittedBox(
                          child: IconTheme(
                            data: IconThemeData(color: iconColor),
                            child: const HomeSectionOrderIcon(),
                          ),
                        ),
                      )
                    : Icon(
                        icon,
                        size: phoneValue(context, 19, 21),
                        color: iconColor,
                      ),
              ),
            ),
          ),
        ),
      ),
    );
  }

  bool get allowSectionRetry =>
      !widget.connectionRetrying && !widget.feed.api.connection.hasProblem;
  Widget section(HomeSection section) {
    final items = HomeVisibilityScope.visible(
      context,
      widget.feed.account,
      section.items,
    );
    if (!section.loading && section.error == null && items.isEmpty) {
      return const SizedBox.shrink();
    }
    final textScale = MediaQuery.textScalerOf(context).scale(13) / 13;
    final posterWidth = shelfPosterWidth(context);
    return Column(
      key: ValueKey('home-latest-${section.library.id}'),
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Padding(
          padding: EdgeInsets.fromLTRB(
            contentInset(context),
            phoneValue(context, 8, 17),
            contentInset(context),
            phoneValue(context, 4, 10),
          ),
          child: Row(
            children: [
              Expanded(
                child: Text(
                  '最新${section.library.title}',
                  style: TextStyle(
                    fontSize: phoneValue(context, 18, 22),
                    fontWeight: FontWeight.w700,
                  ),
                ),
              ),
              CupertinoButton(
                padding: const EdgeInsets.symmetric(horizontal: 8),
                onPressed: () => widget.onItem(section.library),
                child: const Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Text('查看全部', style: TextStyle(fontSize: 13)),
                    SizedBox(width: 4),
                    Icon(CupertinoIcons.chevron_forward, size: 13),
                  ],
                ),
              ),
            ],
          ),
        ),
        if (section.loading && items.isEmpty)
          const Padding(
            padding: EdgeInsets.all(20),
            child: CupertinoActivityIndicator(),
          ),
        if (items.isNotEmpty)
          HorizontalPageSwipeBoundary(
            child: SizedBox(
              height:
                  posterWidth / posterAspectRatio +
                  (phoneLayout(context) ? 10 : 14) +
                  34 * textScale,
              child: ListView.separated(
                key: PageStorageKey('latest-${section.library.id}'),
                scrollDirection: Axis.horizontal,
                scrollCacheExtent: const ScrollCacheExtent.pixels(272),
                padding: EdgeInsets.symmetric(
                  horizontal: contentInset(context),
                ),
                itemCount: items.length,
                separatorBuilder: (_, _) =>
                    SizedBox(width: phoneValue(context, 12, 16)),
                itemBuilder: (context, index) {
                  final item = items[index];
                  return PosterEntrance(
                    key: ValueKey('latest-${section.library.id}-${item.id}'),
                    id: 'latest:${section.library.id}:${item.id}',
                    active: widget.active,
                    axis: Axis.horizontal,
                    child: SizedBox(
                      width: posterWidth,
                      child: Semantics(
                        button: true,
                        child: GestureDetector(
                          onTap: () => widget.onItem(item),
                          behavior: HitTestBehavior.opaque,
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              ClipRRect(
                                borderRadius: BorderRadius.circular(
                                  phoneValue(context, 12, 11),
                                ),
                                child: SizedBox(
                                  width: posterWidth,
                                  height: posterWidth / posterAspectRatio,
                                  child: PosterActionRegion(
                                    item: item,
                                    externalMenu: true,
                                    active: widget.active,
                                    child: Stack(
                                      fit: StackFit.expand,
                                      children: [
                                        Poster(
                                          url: posterUrl(widget.feed.api, item),
                                          active: widget.active,
                                        ),
                                        EpisodeBadge(item: item),
                                      ],
                                    ),
                                  ),
                                ),
                              ),
                              const SizedBox(height: 6),
                              PosterActionTitle(
                                item: item,
                                active: widget.active,
                                child: Text(
                                  item.title,
                                  maxLines: 1,
                                  overflow: TextOverflow.ellipsis,
                                  style: const TextStyle(
                                    fontSize: 13,
                                    fontWeight: FontWeight.w600,
                                  ),
                                ),
                              ),
                            ],
                          ),
                        ),
                      ),
                    ),
                  );
                },
              ),
            ),
          ),
      ],
    );
  }
}
