import 'package:flutter/cupertino.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'motion.dart';
import 'navigation_scrub.dart';
import 'style.dart';

class TabletCinemaNavigation extends StatelessWidget {
  const TabletCinemaNavigation({
    super.key,
    required this.index,
    required this.onChanged,
    required this.onSearch,
    required this.reducedMotion,
    required this.progress,
  });

  final int index;
  final ValueChanged<int> onChanged;
  final VoidCallback onSearch;
  final bool reducedMotion;
  final ValueListenable<double> progress;

  @override
  Widget build(BuildContext context) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final reduce = reducedMotion || MediaQuery.disableAnimationsOf(context);
    final lightBackdrop = !dark;
    final contrast = GlassBackdropContrast(light: lightBackdrop);
    final neutralFg = contrast.foreground(context);
    final selectedInk = glassSelectedForeground(
      context,
      lightBackdrop: lightBackdrop,
    );
    final shadows = glassForegroundShadows(lightBackdrop);
    const iconSize = 25.0;
    return Center(
      child: ConstrainedBox(
        constraints: const BoxConstraints(maxWidth: 610),
        child: Row(
          children: [
            Expanded(
              child: UltraClearGlassPill(
                radius: 28,
                reducedMotion: reduce,
                blurSigma: 9.0,
                clipBehavior: Clip.none,
                padding: const EdgeInsets.all(3),
                child: LayoutBuilder(
                  builder: (context, pillBounds) => NavigationScrub(
                    index: index,
                    onChanged: (next) {
                      if (next != index) HapticFeedback.selectionClick();
                      onChanged(next);
                    },
                    itemWidth: pillBounds.maxWidth / 4,
                    indicatorRadius: 25,
                    progress: progress,
                    reducedMotion: reduce,
                    indicator: IgnorePointer(
                      child: LiquidGlassRefractionLens(
                        key: const Key('navigation-glass-indicator'),
                        radius: 25,
                        reducedMotion: reduce,
                        refractBackdrop: false,
                      ),
                    ),
                    selectedChild: NavigationIcons(
                      color: selectedInk,
                      iconSize: iconSize,
                    ),

                    activeOverlayBuilder: (_, livePage) =>
                        LiquidGlassRefractionLens(
                          radius: 25,
                          reducedMotion: reduce,
                          displacement: 72.0,
                          aberration: 3.4,
                          livePosition: livePage,
                        ),
                    child: SizedBox(
                      height: 44,
                      child: NavigationIcons(
                        color: neutralFg,
                        iconSize: iconSize,
                        index: index,
                        onChanged: onChanged,
                        shadows: shadows,
                      ),
                    ),
                  ),
                ),
              ),
            ),
            const SizedBox(width: 8),
            CupertinoButton(
              key: const Key('tablet-cinema-search'),
              padding: EdgeInsets.zero,
              onPressed: onSearch,
              child: UltraClearGlassPill(
                radius: 25,
                reducedMotion: reduce,
                blurSigma: 13,
                child: SizedBox.square(
                  dimension: 50,
                  child: Icon(
                    CupertinoIcons.search,
                    color: neutralFg,
                    shadows: shadows,
                    semanticLabel: '搜索影片或演员',
                  ),
                ),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class TabletCinemaSettings extends StatefulWidget {
  const TabletCinemaSettings({
    super.key,
    required this.children,
    this.resetToken = 0,
  });

  final List<Widget> children;
  final int resetToken;

  @override
  State<TabletCinemaSettings> createState() => _TabletCinemaSettingsState();
}

class _TabletCinemaSettingsState extends State<TabletCinemaSettings> {
  String category = '';
  int direction = 1;
  final ScrollController _scroll = ScrollController();

  @override
  void didUpdateWidget(covariant TabletCinemaSettings oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (widget.resetToken != oldWidget.resetToken) {
      category = '';
      direction = -1;
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted && _scroll.hasClients) {
          _scroll.jumpTo(0);
        }
      });
    }
  }

  @override
  void dispose() {
    _scroll.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final sections = <({String title, Widget widget})>[
      for (final item in widget.children)
        if (settingsSectionTitle(item) case final title?)
          (title: title, widget: item),
    ];
    final activeIndex = sections.indexWhere((s) => s.title == category);
    final resolvedIndex = activeIndex >= 0 ? activeIndex : 0;
    final active = sections[resolvedIndex];
    final colors = Theme.of(context).colorScheme;
    final accent = accentColor(context);
    final activeTitle = active.title;
    final reduce = MediaQuery.disableAnimationsOf(context);
    final compact = MediaQuery.sizeOf(context).width < 920;
    return Column(
      children: [
        const SectionHeading('设置'),
        Expanded(
          child: Center(
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxWidth: 1280),
              child: Padding(
                padding: EdgeInsets.symmetric(
                  horizontal: contentInset(context),
                ),
                child: Row(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    SizedBox(
                      width: compact ? 184 : 224,
                      child: ListView(
                        padding: EdgeInsets.only(
                          top: 8,
                          bottom: browseBottomSpace(context),
                          right: compact ? 12 : 16,
                        ),
                        children: [
                          for (var i = 0; i < sections.length; i++)
                            Padding(
                              padding: const EdgeInsets.only(bottom: 8),
                              child: Semantics(
                                selected: sections[i].title == activeTitle,
                                child: CupertinoButton(
                                  key: ValueKey(
                                    'cinema-settings-${sections[i].title}',
                                  ),
                                  padding: EdgeInsets.zero,
                                  alignment: Alignment.centerLeft,
                                  onPressed: () => setState(() {
                                    direction = i >= resolvedIndex ? 1 : -1;
                                    category = sections[i].title;
                                  }),
                                  child: LiquidGlassButtonSurface(
                                    radius: 16,
                                    tone: sections[i].title == activeTitle
                                        ? LiquidGlassButtonTone.selected
                                        : LiquidGlassButtonTone.neutral,
                                    padding: const EdgeInsets.symmetric(
                                      horizontal: 14,
                                      vertical: 13,
                                    ),
                                    child: Row(
                                      children: [
                                        AnimatedContainer(
                                          duration: reduce
                                              ? Duration.zero
                                              : const Duration(
                                                  milliseconds: 180,
                                                ),
                                          curve: Curves.easeOutCubic,
                                          width: 3,
                                          height:
                                              sections[i].title == activeTitle
                                              ? 18
                                              : 0,
                                          margin: const EdgeInsets.only(
                                            right: 9,
                                          ),
                                          decoration: BoxDecoration(
                                            color: accent,
                                            borderRadius: BorderRadius.circular(
                                              2,
                                            ),
                                          ),
                                        ),
                                        Icon(
                                          cinemaSettingsCategoryIcon(
                                            sections[i].title,
                                          ),
                                          size: 17,
                                          color:
                                              sections[i].title == activeTitle
                                              ? glassSelectedForeground(context)
                                              : secondaryColor(context),
                                        ),
                                        const SizedBox(width: 10),
                                        Expanded(
                                          child: Text(
                                            sections[i].title,
                                            maxLines: 1,
                                            overflow: TextOverflow.ellipsis,
                                            style: TextStyle(
                                              fontSize: 15,
                                              color:
                                                  sections[i].title ==
                                                      activeTitle
                                                  ? glassSelectedForeground(
                                                      context,
                                                    )
                                                  : colors.onSurface,
                                              fontWeight:
                                                  sections[i].title ==
                                                      activeTitle
                                                  ? FontWeight.w700
                                                  : FontWeight.w500,
                                            ),
                                          ),
                                        ),
                                      ],
                                    ),
                                  ),
                                ),
                              ),
                            ),
                        ],
                      ),
                    ),
                    Expanded(
                      child: YingyuMotion.directionalSwitcher(
                        direction: direction,
                        reducedMotion: reduce,
                        child: PageList(
                          key: ValueKey('cinema-stage-$activeTitle'),
                          storageKey: PageStorageKey(
                            'cinema-settings-$activeTitle',
                          ),
                          controller: _scroll,
                          bottom: browseBottomSpace(context),
                          children: [
                            for (final item in widget.children)
                              if (settingsSectionTitle(item) == null ||
                                  identical(item, active.widget))
                                item,
                          ],
                        ),
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ),
        ),
      ],
    );
  }
}
