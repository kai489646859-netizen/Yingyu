import 'dart:async';

import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';

import '../core/emby.dart';
import '../core/models.dart';
import 'poster.dart';
import 'poster_art.dart';
import 'style.dart';
import 'swipe_pages.dart';

class PhoneCinemaHome extends StatefulWidget {
  const PhoneCinemaHome({
    super.key,
    required this.api,
    required this.items,
    required this.selected,
    required this.active,
    required this.reducedMotion,
    required this.toolbar,
    required this.footer,
    required this.metadata,
    required this.titleMetadataPending,
    required this.onSelect,
    required this.onDetail,
    this.autoTransitionSeq = 0,
    this.onInteractionChanged,
    this.onInteractionReset,
  });

  final EmbyClient api;
  final List<MediaItem> items;
  final String selected;
  final bool active, reducedMotion;
  final Widget toolbar, footer;
  final MediaItem? Function(String) metadata;
  final bool Function(String) titleMetadataPending;
  final ValueChanged<MediaItem> onSelect;
  final Future<void> Function(MediaItem) onDetail;
  final int autoTransitionSeq;
  final ValueChanged<bool>? onInteractionChanged;
  final VoidCallback? onInteractionReset;

  @override
  State<PhoneCinemaHome> createState() => _PhoneCinemaHomeState();
}

class _PhoneCinemaHomeState extends State<PhoneCinemaHome>
    with SingleTickerProviderStateMixin {
  late final pages = PageController(
    initialPage: selectedIndex,
    keepPage: false,
  );
  late final _wrapFade = AnimationController(
    vsync: this,
    value: 1.0,
    duration: const Duration(milliseconds: 220),
  );
  int? _programmaticTarget;
  int _wrapGeneration = 0;
  bool _userDragging = false;
  int _activePointers = 0;

  bool get _interacting => _userDragging || _activePointers > 0;

  int get selectedIndex => widget.items
      .indexWhere((item) => item.id == widget.selected)
      .clamp(0, widget.items.length - 1);

  void _notifyInteraction(bool wasInteracting) {
    final now = _interacting;
    if (now != wasInteracting) {
      widget.onInteractionChanged?.call(now);
    }
  }

  void _cancelAutoTransition() {
    _wrapGeneration++;
    _programmaticTarget = null;
    if (_wrapFade.value != 1.0) {
      _wrapFade.value = 1.0;
    }
  }

  Future<void> _animateAutoAdvance(int target) async {
    if (!mounted || !pages.hasClients) return;
    final currentPage = (pages.page ?? pages.initialPage.toDouble()).round();
    if (currentPage == target) return;
    final reduced =
        widget.reducedMotion || MediaQuery.disableAnimationsOf(context);
    if (reduced) {
      _programmaticTarget = target;
      pages.jumpToPage(target);
      _programmaticTarget = null;
      return;
    }
    final isWrapToStart =
        target == 0 &&
        currentPage >= widget.items.length - 1 &&
        widget.items.length > 2;
    final gen = ++_wrapGeneration;
    _programmaticTarget = target;
    try {
      if (isWrapToStart) {
        await _wrapFade.animateTo(
          0.18,
          duration: const Duration(milliseconds: 170),
          curve: Curves.easeOut,
        );
        if (!mounted || gen != _wrapGeneration || !pages.hasClients) return;
        pages.jumpToPage(target);
        await _wrapFade.animateTo(
          1.0,
          duration: const Duration(milliseconds: 260),
          curve: Curves.easeInOut,
        );
      } else {
        await pages.animateToPage(
          target,
          duration: const Duration(milliseconds: 460),
          curve: Curves.easeInOutCubic,
        );
      }
    } finally {
      if (gen == _wrapGeneration) {
        _programmaticTarget = null;
        if (mounted && _wrapFade.value != 1.0) {
          _wrapFade.value = 1.0;
        }
      }
    }
  }

  bool _handleScrollNotification(ScrollNotification notification) {
    if (notification.depth != 0) return false;
    final was = _interacting;
    if (notification is ScrollStartNotification &&
        notification.dragDetails != null) {
      _cancelAutoTransition();
      _userDragging = true;
    } else if (notification is UserScrollNotification &&
        notification.direction != ScrollDirection.idle) {
      _cancelAutoTransition();
      _userDragging = true;
    } else if (notification is ScrollEndNotification) {
      _userDragging = false;
    }
    _notifyInteraction(was);
    return false;
  }

  void _onPointerDown(PointerDownEvent _) {
    final was = _interacting;
    _activePointers++;
    _notifyInteraction(was);
  }

  void _onPointerEnd(PointerEvent _) {
    final was = _interacting;
    if (_activePointers > 0) _activePointers--;
    _notifyInteraction(was);
  }

  @override
  void didUpdateWidget(PhoneCinemaHome oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.active && !widget.active) {
      final was = _interacting;
      _userDragging = false;
      _activePointers = 0;
      _cancelAutoTransition();
      _notifyInteraction(was);
    }
    final previous = oldWidget.items.indexWhere(
      (item) => item.id == oldWidget.selected,
    );
    final moved =
        previous >= widget.items.length ||
        (previous >= 0 && widget.items[previous].id != oldWidget.selected);
    if (moved && previous != selectedIndex) {
      _cancelAutoTransition();
      final target = selectedIndex;
      _programmaticTarget = target;
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted && pages.hasClients) pages.jumpToPage(target);
        if (_programmaticTarget == target) _programmaticTarget = null;
      });
      return;
    }
    if (widget.autoTransitionSeq != oldWidget.autoTransitionSeq) {
      unawaited(_animateAutoAdvance(selectedIndex));
    }
  }

  @override
  void dispose() {
    _cancelAutoTransition();
    _wrapFade.dispose();
    pages.dispose();
    super.dispose();
  }

  void goTo(int index) {
    _cancelAutoTransition();
    widget.onInteractionReset?.call();
    if (!pages.hasClients) return;
    if (widget.reducedMotion || MediaQuery.disableAnimationsOf(context)) {
      pages.jumpToPage(index);
    } else {
      pages.animateToPage(
        index,
        duration: const Duration(milliseconds: 250),
        curve: Curves.easeOutCubic,
      );
    }
  }

  @override
  Widget build(BuildContext context) {
    final size = MediaQuery.sizeOf(context);
    final textShadows = Theme.of(context).brightness == Brightness.light
        ? cinemaArtworkTextShadows
        : const [
            Shadow(
              color: Color(0x88000000),
              blurRadius: 6,
              offset: Offset(0, 1),
            ),
          ];
    final landscape = size.width > size.height;
    final topInset = MediaQuery.viewPaddingOf(context).top;
    final height = landscape
        ? (size.height * .72).clamp(240.0, 340.0)
        : (size.height * .52).clamp(334.0, 520.0);
    final extra = (MediaQuery.textScalerOf(context).scale(14) - 14).clamp(
      0.0,
      38.0,
    );
    final label = labelColor(context);
    return SizedBox(
      key: const Key('phone-cinema-spotlight'),
      height: height + topInset + (landscape ? extra * 3.5 : extra * 7),
      child: Stack(
        children: [
          Positioned.fill(
            child: Listener(
              behavior: HitTestBehavior.translucent,
              onPointerDown: _onPointerDown,
              onPointerUp: _onPointerEnd,
              onPointerCancel: _onPointerEnd,
              child: NotificationListener<ScrollNotification>(
                onNotification: _handleScrollNotification,
                child: HorizontalPageSwipeBoundary(
                  child: FadeTransition(
                    opacity: _wrapFade,
                    child: PageView.builder(
                      key: const Key('phone-cinema-carousel'),
                      controller: pages,
                      itemCount: widget.items.length,
                      findChildIndexCallback: (key) {
                        final index = widget.items.indexWhere(
                          (item) => ValueKey(item.id) == key,
                        );
                        return index < 0 ? null : index;
                      },
                      onPageChanged: (index) {
                        if (_programmaticTarget != null) return;
                        widget.onSelect(widget.items[index]);
                      },
                      itemBuilder: (context, index) {
                        final item = widget.items[index];
                        final detail = widget.metadata(item.id);
                        final active = widget.active;
                        final artwork = cinemaArtworkUrl(
                          widget.api,
                          item,
                          phone: true,
                        );
                        return Stack(
                          key: ValueKey(item.id),
                          fit: StackFit.expand,
                          children: [
                            PhoneCinemaArtwork(url: artwork, active: active),
                            Align(
                              alignment: Alignment.bottomCenter,
                              child: Padding(
                                padding: EdgeInsets.fromLTRB(
                                  18,
                                  66 + topInset,
                                  18,
                                  48,
                                ),
                                child: Column(
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    Semantics(
                                      button: true,
                                      onTap: () => widget.onDetail(item),
                                      child: GestureDetector(
                                        key: ValueKey(
                                          'phone-cinema-item-${item.id}',
                                        ),
                                        behavior: HitTestBehavior.opaque,
                                        excludeFromSemantics: true,
                                        onTap: () => widget.onDetail(item),
                                        child: PhoneCinemaTitle(
                                          item: item,
                                          logo:
                                              mediaLogoUrl(
                                                widget.api,
                                                detail,
                                              ) ??
                                              mediaLogoUrl(widget.api, item),
                                          height:
                                              (landscape ? 58.0 : 76.0) +
                                              extra * 1.8,
                                          active: active,
                                          metadataPending: widget
                                              .titleMetadataPending(item.id),
                                        ),
                                      ),
                                    ),
                                    const SizedBox(height: 5),
                                    PhoneCinemaFacts(item: item),
                                    if (item.overview.isNotEmpty) ...[
                                      const SizedBox(height: 9),
                                      Flexible(
                                        child: Align(
                                          alignment: Alignment.centerLeft,
                                          heightFactor: 1,
                                          child: Text(
                                            item.overview,
                                            maxLines: 3,
                                            overflow: TextOverflow.ellipsis,
                                            style: TextStyle(
                                              color: const Color(0xEBFFFFFF),
                                              fontSize: 13,
                                              height: 1.4,
                                              shadows: textShadows,
                                            ),
                                          ),
                                        ),
                                      ),
                                    ],
                                  ],
                                ),
                              ),
                            ),
                          ],
                        );
                      },
                    ),
                  ),
                ),
              ),
            ),
          ),
          Positioned(top: topInset, left: 0, right: 0, child: widget.toolbar),
          Positioned(
            bottom: 0,
            left: 0,
            right: 0,
            child: Stack(
              alignment: Alignment.center,
              children: [
                widget.footer,
                if (widget.items.length > 1)
                  Padding(
                    padding: const EdgeInsets.symmetric(horizontal: 56),
                    child: FittedBox(
                      fit: BoxFit.scaleDown,
                      child: Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          for (var i = 0; i < widget.items.length; i++)
                            Semantics(
                              selected: i == selectedIndex,
                              label: '精选 ${i + 1}，${widget.items[i].title}',
                              child: CupertinoButton(
                                key: ValueKey('phone-cinema-dot-$i'),
                                onPressed: () => goTo(i),
                                padding: EdgeInsets.zero,
                                minimumSize: Size(
                                  widget.items.length > 7 ? 18 : 24,
                                  44,
                                ),
                                child: AnimatedContainer(
                                  duration:
                                      widget.reducedMotion ||
                                          MediaQuery.disableAnimationsOf(
                                            context,
                                          )
                                      ? Duration.zero
                                      : const Duration(milliseconds: 180),
                                  width: i == selectedIndex ? 18 : 6,
                                  height: 6,
                                  decoration: BoxDecoration(
                                    color: label.withValues(
                                      alpha: i == selectedIndex ? 1 : .36,
                                    ),
                                    borderRadius: BorderRadius.circular(10),
                                  ),
                                ),
                              ),
                            ),
                        ],
                      ),
                    ),
                  ),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

class PhoneCinemaArtwork extends StatelessWidget {
  const PhoneCinemaArtwork({super.key, required this.url, this.active = true});

  final String? url;
  final bool active;

  @override
  Widget build(BuildContext context) {
    final background = groupedColor(context);
    return ExcludeSemantics(
      child: Stack(
        fit: StackFit.expand,
        children: [
          ColoredBox(
            color: Theme.of(context).brightness == Brightness.dark
                ? Color.alphaBlend(
                    accentColor(context).withValues(alpha: .21),
                    background,
                  )
                : const Color(0xFF1F2633),
          ),
          if (url != null)
            Poster(
              key: ValueKey(url),
              url: url,
              active: active,
              kind: PosterKind.artwork,
              decodeWidth: 1280,
              fallback: const SizedBox.shrink(),
            ),
          DecoratedBox(
            decoration: BoxDecoration(
              gradient: LinearGradient(
                begin: Alignment.topCenter,
                end: Alignment.bottomCenter,
                colors: Theme.of(context).brightness == Brightness.dark
                    ? [
                        const Color(0x80000000),
                        const Color(0x22000000),
                        Colors.transparent,
                        const Color(0x8C090B0E),
                        background.withValues(alpha: .94),
                        background,
                      ]
                    : [
                        const Color(0x94000000),
                        const Color(0x38000000),
                        const Color(0x26080C12),
                        const Color(0x980A0D12),
                        const Color(0xCC0A0D12),
                        Color.lerp(const Color(0x8A0A0D12), background, 0.58)!,
                        background.withValues(alpha: .96),
                        background,
                      ],
                stops: Theme.of(context).brightness == Brightness.dark
                    ? const [0, .14, .34, .64, .88, 1]
                    : const [0, .14, .32, .56, .82, .91, .97, 1],
              ),
            ),
          ),
        ],
      ),
    );
  }
}

class PhoneCinemaTitle extends StatelessWidget {
  const PhoneCinemaTitle({
    super.key,
    required this.item,
    required this.logo,
    required this.height,
    this.active = true,
    this.metadataPending,
  });

  final MediaItem item;
  final String? logo;
  final double height;
  final bool active;
  final bool? metadataPending;

  @override
  Widget build(BuildContext context) => Semantics(
    label: item.title,
    header: true,
    excludeSemantics: true,
    child: SizedBox(
      height: height,
      width: double.infinity,
      child: FractionallySizedBox(
        widthFactor: .86,
        child: Center(
          child: Poster(
            key: ValueKey('phone-cinema-title-${item.id}'),
            url: logo,
            active: active,
            kind: PosterKind.artwork,
            fit: BoxFit.contain,
            decodeWidth: 960,
            loadingPlaceholder: metadataPending != null
                ? const SizedBox.shrink()
                : null,
            fallback: logo == null && metadataPending == true
                ? const SizedBox.shrink()
                : Text(
                    item.title,
                    textAlign: TextAlign.center,
                    maxLines: 2,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(
                      color: Colors.white,
                      fontSize: 34,
                      height: 1.04,
                      fontWeight: FontWeight.w800,
                      shadows: Theme.of(context).brightness == Brightness.light
                          ? cinemaArtworkTextShadows
                          : const [
                              Shadow(
                                color: Color(0x99000000),
                                blurRadius: 10,
                                offset: Offset(0, 2),
                              ),
                            ],
                    ),
                  ),
          ),
        ),
      ),
    ),
  );
}

class PhoneCinemaDetailHeader extends StatelessWidget {
  const PhoneCinemaDetailHeader({
    super.key,
    required this.item,
    required this.artwork,
    required this.logo,
    required this.actions,
  });

  final MediaItem item;
  final String? artwork, logo;
  final Widget actions;

  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, bounds) => Stack(
      key: const Key('phone-cinema-detail'),
      children: [
        Positioned.fill(child: PhoneCinemaArtwork(url: artwork)),
        Padding(
          padding: const EdgeInsets.fromLTRB(22, 0, 22, 14),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              SizedBox(height: (bounds.maxWidth * .67).clamp(174.0, 360.0)),
              PhoneCinemaTitle(item: item, logo: logo, height: 86),
              const SizedBox(height: 4),
              PhoneCinemaFacts(item: item, showRuntime: true),
              const SizedBox(height: 8),
              actions,
            ],
          ),
        ),
      ],
    ),
  );
}

class PhoneCinemaFacts extends StatelessWidget {
  const PhoneCinemaFacts({
    super.key,
    required this.item,
    this.showRuntime = false,
  });
  final MediaItem item;
  final bool showRuntime;

  @override
  Widget build(BuildContext context) {
    const label = Colors.white;
    final classification = '${item.data['OfficialRating'] ?? ''}'.trim();
    final allGenres = switch (item.data['Genres']) {
      final List genres => genres.whereType<String>(),
      _ => const <String>[],
    };
    final genres = showRuntime ? allGenres : allGenres.take(3);
    final style = TextStyle(
      color: label,
      fontSize: 13,
      fontWeight: FontWeight.w600,
      shadows: Theme.of(context).brightness == Brightness.light
          ? cinemaArtworkTextShadows
          : const [
              Shadow(
                color: Color(0x88000000),
                blurRadius: 6,
                offset: Offset(0, 1),
              ),
            ],
    );
    return Column(
      children: [
        Wrap(
          spacing: 10,
          runSpacing: 4,
          alignment: WrapAlignment.center,
          crossAxisAlignment: WrapCrossAlignment.center,
          children: [
            if (item.rating.isNotEmpty) Text('★ ${item.rating}', style: style),
            if (classification.isNotEmpty)
              Container(
                padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
                decoration: BoxDecoration(
                  border: Border.all(color: label.withValues(alpha: .55)),
                  borderRadius: BorderRadius.circular(5),
                ),
                child: Text(classification, style: style),
              ),
            if (item.year.isNotEmpty) Text(item.year, style: style),
            if (showRuntime && item.duration.inMinutes > 0)
              Text('${item.duration.inMinutes} 分钟', style: style),
          ],
        ),
        if (genres.isNotEmpty)
          Padding(
            padding: const EdgeInsets.only(top: 8),
            child: Wrap(
              spacing: 6,
              runSpacing: 4,
              alignment: WrapAlignment.center,
              children: [
                for (final genre in genres)
                  Container(
                    padding: const EdgeInsets.symmetric(
                      horizontal: 8,
                      vertical: 3,
                    ),
                    decoration: BoxDecoration(
                      color: const Color(0x40090B0E),
                      border: Border.all(color: label.withValues(alpha: .32)),
                      borderRadius: BorderRadius.circular(14),
                    ),
                    child: Text(
                      genre,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: style.copyWith(fontSize: 11),
                    ),
                  ),
              ],
            ),
          ),
      ],
    );
  }
}
