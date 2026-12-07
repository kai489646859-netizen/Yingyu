// Presentation adapted from NipaPlay-Reload v1.11.9 (MIT).
// See dependencies/visual-reference for the pinned sources and license.
import 'package:flutter/foundation.dart';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import '../core/appearance.dart';
import 'poster_press.dart';
import 'navigation_scrub.dart';
import 'device_layout.dart';
import 'liquid_glass_button.dart';
import 'visual_effects.dart';
export 'cinema_stage.dart';
export 'liquid_glass_button.dart';
export 'visual_effects.dart';
export 'device_layout.dart';

const cinemaArtworkTextShadows = [
  Shadow(color: Color(0xE6090B0E), blurRadius: 3),
  Shadow(color: Color(0xCC090B0E), blurRadius: 7, offset: Offset(0, 1)),
];

Color accentColor(BuildContext context) =>
    Theme.of(context).colorScheme.primary;
bool tabletCinemaOf(BuildContext context) =>
    Theme.of(context).extension<TabletCinemaTheme>() != null;
bool phoneCinemaOf(BuildContext context) =>
    Theme.of(context).extension<PhoneCinemaTheme>() != null;

ThemeData playerTheme(BuildContext context) {
  final theme = appTheme(
    Brightness.dark,
    tabletCinema: tabletCinemaOf(context),
    phoneCinema: phoneCinemaOf(context),
    accentChoice:
        Theme.of(context).extension<AccentTheme>()?.choice ?? AppAccent.lilac,
    visualStyle:
        Theme.of(context).extension<VisualStyleTheme>()?.style ??
        VisualStyle.traditional,
  );
  if (!liquidGlassOf(context)) return theme;
  const shadows = [
    Shadow(color: Color(0xCC000000), blurRadius: 2, offset: Offset(0, 1)),
  ];
  return theme.copyWith(
    textTheme: theme.textTheme.copyWith(
      bodyMedium: theme.textTheme.bodyMedium?.copyWith(shadows: shadows),
      bodySmall: theme.textTheme.bodySmall?.copyWith(shadows: shadows),
      titleMedium: theme.textTheme.titleMedium?.copyWith(shadows: shadows),
    ),
  );
}

/// One translucent background layer for player panels; content stays opaque.
Color playerPanelColor(BuildContext context) =>
    const Color(0xFF1B1F23).withValues(alpha: .86);
bool wideLayout(BuildContext context) {
  final size = MediaQuery.sizeOf(context);
  return size.width >= 600 && size.width > size.height;
}

Color labelColor(BuildContext context) =>
    Theme.of(context).colorScheme.onSurface;
Color secondaryColor(BuildContext context) =>
    Theme.of(context).colorScheme.onSurfaceVariant;
Color groupedColor(BuildContext context) =>
    Theme.of(context).scaffoldBackgroundColor;

/// The parent of a grouped card (page, sheet or desktop panel).
class GroupedBackground extends InheritedWidget {
  const GroupedBackground({
    super.key,
    required this.color,
    this.transparentCards = false,
    required super.child,
  });
  final Color color;
  final bool transparentCards;
  static Color of(BuildContext context) =>
      context.dependOnInheritedWidgetOfExactType<GroupedBackground>()?.color ??
      groupedColor(context);
  static bool transparentCardsOf(BuildContext context) =>
      context
          .dependOnInheritedWidgetOfExactType<GroupedBackground>()
          ?.transparentCards ??
      false;
  @override
  bool updateShouldNotify(GroupedBackground oldWidget) =>
      color != oldWidget.color ||
      transparentCards != oldWidget.transparentCards;
}

double pageInset(double width) => (width * .027).clamp(28.0, 42.0);
double contentInset(BuildContext context) =>
    phoneLayout(context) ? 16 : pageInset(MediaQuery.sizeOf(context).width);

class DockInset extends InheritedWidget {
  const DockInset({super.key, required this.bottom, required super.child});
  final double bottom;
  static double of(BuildContext context) =>
      context.dependOnInheritedWidgetOfExactType<DockInset>()?.bottom ?? 0;
  @override
  bool updateShouldNotify(DockInset oldWidget) => bottom != oldWidget.bottom;
}

double browseBottomSpace(BuildContext context, {double wide = 24}) {
  final original = phoneLayout(context)
      ? 24
      : wideLayout(context)
      ? wide
      : tabletCinemaOf(context)
      ? 80
      : 112;
  final dock = DockInset.of(context);
  return dock > original ? dock : original.toDouble();
}

double pageHeadingSize(BuildContext context) => phoneLayout(context)
    ? 24
    : MediaQuery.orientationOf(context) == Orientation.portrait
    ? 28
    : 32;

/// Keep page geometry fixed while clipping the part covered by the IME. This
/// also lets visibility-based image loading exclude the covered posters.
class KeyboardCoveredArea extends StatelessWidget {
  const KeyboardCoveredArea({
    super.key,
    required this.child,
    this.bottomSpace = 0,
  });
  final Widget child;
  final double bottomSpace;
  @override
  Widget build(BuildContext context) => ClipRect(
    clipper: _KeyboardClip(
      (MediaQuery.viewInsetsOf(context).bottom - bottomSpace).clamp(
        0.0,
        double.infinity,
      ),
    ),
    child: child,
  );
}

class _KeyboardClip extends CustomClipper<Rect> {
  const _KeyboardClip(this.covered);
  final double covered;
  @override
  Rect getClip(Size size) => Rect.fromLTWH(
    0,
    0,
    size.width,
    (size.height - covered).clamp(0.0, size.height),
  );
  @override
  bool shouldReclip(_KeyboardClip oldClipper) => covered != oldClipper.covered;
}

ThemeData appTheme(
  Brightness brightness, {
  AppAccent accentChoice = AppAccent.lilac,
  VisualStyle visualStyle = VisualStyle.traditional,
  bool tabletCinema = false,
  bool phoneCinema = false,
}) {
  visualStyle = VisualStyle.traditional;
  final dark = brightness == Brightness.dark;
  // Pure achromatic obsidian-carbon cinema palette (matching #1D2124/#202528):
  // zero colored theme accents and zero legacy default tinted themes.
  final accent = dark ? const Color(0xFFFFFFFF) : const Color(0xFF1C2024);
  final background = dark ? const Color(0xFF1D2124) : const Color(0xFFF9FAFC);
  final surface = dark ? const Color(0xFF24292D) : const Color(0xFFFFFFFF);
  final foreground = dark ? const Color(0xFFF5F7F9) : const Color(0xFF161A1E);
  final secondary = dark ? const Color(0xFF9EA6AE) : const Color(0xFF5A626A);
  final scheme =
      ColorScheme.fromSeed(
        seedColor: const Color(0xFF7D858D),
        brightness: brightness,
      ).copyWith(
        primary: accent,
        onPrimary: dark ? const Color(0xFF14171A) : Colors.white,
        surface: surface,
        onSurface: foreground,
        onSurfaceVariant: secondary,
        surfaceContainerHighest: dark
            ? const Color(0xFF2B3035)
            : const Color(0xFFE5E7EC),
        outlineVariant: dark
            ? const Color(0x2AFFFFFF)
            : const Color(0x221C2024),
      );
  return ThemeData(
    extensions: [
      AccentTheme(accentChoice),
      VisualStyleTheme(visualStyle),
      if (tabletCinema) const TabletCinemaTheme(),
      if (phoneCinema) const PhoneCinemaTheme(),
    ],
    useMaterial3: true,
    fontFamily: 'Roboto',
    brightness: brightness,
    colorScheme: scheme,
    scaffoldBackgroundColor: visualStyle == VisualStyle.liquidGlass
        ? Colors.transparent
        : background,
    splashFactory: NoSplash.splashFactory,
    highlightColor: dark ? const Color(0x20FFFFFF) : const Color(0x18000000),
    cupertinoOverrideTheme: CupertinoThemeData(
      brightness: brightness,
      primaryColor: accent,
      scaffoldBackgroundColor: visualStyle == VisualStyle.liquidGlass
          ? Colors.transparent
          : background,
      textTheme: CupertinoTextThemeData(
        textStyle: TextStyle(
          fontFamily: 'Roboto',
          color: foreground,
          fontSize: 17,
        ),
        primaryColor: accent,
      ),
    ),
    textTheme: TextTheme(
      headlineLarge: const TextStyle(
        fontSize: 30,
        fontWeight: FontWeight.w700,
        letterSpacing: 0,
      ),
      titleLarge: const TextStyle(fontSize: 22, fontWeight: FontWeight.w700),
      titleMedium: const TextStyle(fontSize: 18, fontWeight: FontWeight.w600),
      bodyMedium: TextStyle(fontSize: 14, color: foreground),
      bodySmall: TextStyle(fontSize: 12, color: secondary),
    ),
    appBarTheme: AppBarTheme(
      actionsIconTheme: IconThemeData(color: accent),
      backgroundColor: background,
      surfaceTintColor: Colors.transparent,
      elevation: 0,
      centerTitle: false,
      titleTextStyle: TextStyle(
        fontFamily: 'Roboto',
        color: foreground,
        fontSize: tabletCinema ? 21 : 18,
        fontWeight: FontWeight.w600,
      ),
    ),
    dividerTheme: DividerThemeData(color: scheme.outlineVariant, thickness: .5),
    iconTheme: IconThemeData(color: foreground, size: 22),
    iconButtonTheme: IconButtonThemeData(
      style:
          IconButton.styleFrom(
            foregroundColor: accent,
            backgroundColor: Colors.transparent,
            disabledBackgroundColor: Colors.transparent,
            overlayColor: Colors.transparent,
          ).copyWith(
            backgroundBuilder: liquidGlassButtonBackgroundBuilder(
              tone: LiquidGlassButtonTone.neutral,
              radius: 20,
            ),
          ),
    ),
    textButtonTheme: TextButtonThemeData(
      style:
          TextButton.styleFrom(
            foregroundColor: accent,
            backgroundColor: Colors.transparent,
            overlayColor: Colors.transparent,
          ).copyWith(
            backgroundBuilder: liquidGlassButtonBackgroundBuilder(
              tone: LiquidGlassButtonTone.neutral,
            ),
          ),
    ),
    filledButtonTheme: FilledButtonThemeData(
      style: ButtonStyle(
        foregroundColor: WidgetStateProperty.resolveWith(
          (states) => states.contains(WidgetState.disabled)
              ? scheme.onSurface.withValues(alpha: .46)
              : scheme.onSurface,
        ),
        backgroundColor: const WidgetStatePropertyAll(Colors.transparent),
        surfaceTintColor: const WidgetStatePropertyAll(Colors.transparent),
        shadowColor: const WidgetStatePropertyAll(Colors.transparent),
        overlayColor: const WidgetStatePropertyAll(Colors.transparent),
        elevation: const WidgetStatePropertyAll(0),
        shape: const WidgetStatePropertyAll(StadiumBorder()),
        backgroundBuilder: liquidGlassButtonBackgroundBuilder(
          tone: LiquidGlassButtonTone.primary,
          radius: 24,
        ),
      ),
    ),
    outlinedButtonTheme: OutlinedButtonThemeData(
      style: ButtonStyle(
        foregroundColor: WidgetStateProperty.resolveWith(
          (states) => states.contains(WidgetState.disabled)
              ? foreground.withValues(alpha: .42)
              : foreground,
        ),
        backgroundColor: const WidgetStatePropertyAll(Colors.transparent),
        surfaceTintColor: const WidgetStatePropertyAll(Colors.transparent),
        shadowColor: const WidgetStatePropertyAll(Colors.transparent),
        overlayColor: const WidgetStatePropertyAll(Colors.transparent),
        elevation: const WidgetStatePropertyAll(0),
        side: const WidgetStatePropertyAll(BorderSide.none),
        shape: const WidgetStatePropertyAll(StadiumBorder()),
        backgroundBuilder: liquidGlassButtonBackgroundBuilder(
          tone: LiquidGlassButtonTone.neutral,
          radius: 24,
        ),
      ),
    ),
    elevatedButtonTheme: ElevatedButtonThemeData(
      style: ButtonStyle(
        foregroundColor: WidgetStateProperty.resolveWith(
          (states) => states.contains(WidgetState.disabled)
              ? foreground.withValues(alpha: .42)
              : foreground,
        ),
        backgroundColor: const WidgetStatePropertyAll(Colors.transparent),
        surfaceTintColor: const WidgetStatePropertyAll(Colors.transparent),
        shadowColor: const WidgetStatePropertyAll(Colors.transparent),
        overlayColor: const WidgetStatePropertyAll(Colors.transparent),
        elevation: const WidgetStatePropertyAll(0),
        shape: const WidgetStatePropertyAll(StadiumBorder()),
        backgroundBuilder: liquidGlassButtonBackgroundBuilder(
          tone: LiquidGlassButtonTone.neutral,
          radius: 24,
        ),
      ),
    ),
    snackBarTheme: SnackBarThemeData(
      behavior: SnackBarBehavior.floating,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
    ),
    progressIndicatorTheme: ProgressIndicatorThemeData(
      color: accent,
      linearTrackColor: dark
          ? const Color(0xFF454750)
          : const Color(0xFFD5D4DD),
      trackGap: 0,
      stopIndicatorRadius: 0,
    ),
  );
}

/// The scroll viewport covers the entire page, including the tablet gutters.
/// Only the content is inset; the empty margins still accept drag gestures.
class PageList extends StatelessWidget {
  const PageList({
    super.key,
    required this.children,
    this.storageKey,
    this.controller,
    this.bottom = 0,
    this.header,
  });
  final List<Widget> children;
  final Key? storageKey;
  final ScrollController? controller;
  final double bottom;
  final Widget? header;
  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, bounds) {
      final inset = ((bounds.maxWidth - 820) / 2).clamp(0.0, double.infinity);
      final dock = DockInset.of(context);
      final list = ListView(
        key: storageKey,
        controller: controller,
        padding: EdgeInsets.fromLTRB(
          inset,
          0,
          inset,
          dock > bottom ? dock : bottom,
        ),
        physics: const BouncingScrollPhysics(
          parent: AlwaysScrollableScrollPhysics(),
        ),
        children: children,
      );
      return header == null
          ? list
          : Column(
              children: [
                header!,
                Expanded(child: list),
              ],
            );
    },
  );
}

/// A compact action shared by the fixed headings of the main pages.
class PageHeaderAction extends InheritedWidget {
  const PageHeaderAction({
    super.key,
    required this.action,
    this.notice,
    required super.child,
  });
  final Widget? action;
  final Widget? notice;
  @override
  bool updateShouldNotify(PageHeaderAction oldWidget) =>
      action != oldWidget.action || notice != oldWidget.notice;
}

class SectionHeading extends StatelessWidget {
  const SectionHeading(
    this.title, {
    super.key,
    this.subtitle,
    this.trailing,
    this.titleWidget,
    this.showPageAction = true,
    this.showNotice = true,
  });
  final String title;
  final String? subtitle;
  final Widget? trailing;
  final Widget? titleWidget;
  final bool showPageAction, showNotice;
  @override
  Widget build(BuildContext context) => Column(
    mainAxisSize: MainAxisSize.min,
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      Padding(
        padding: EdgeInsets.fromLTRB(
          contentInset(context),
          phoneValue(context, 2, 8),
          phoneValue(context, 12, 20),
          phoneValue(context, 4, 10),
        ),
        child: Row(
          children: [
            Expanded(
              child:
                  titleWidget ??
                  Text(
                    title,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(
                      color: labelColor(context),
                      fontSize: pageHeadingSize(context),
                      fontWeight: FontWeight.w700,
                      letterSpacing: 0,
                    ),
                  ),
            ),
            ?trailing,
            if (showPageAction)
              ?context
                  .dependOnInheritedWidgetOfExactType<PageHeaderAction>()
                  ?.action,
          ],
        ),
      ),
      if (showNotice)
        ?context.dependOnInheritedWidgetOfExactType<PageHeaderAction>()?.notice,
    ],
  );
}

class NavigationIcons extends StatelessWidget {
  const NavigationIcons({
    super.key,
    required this.color,
    required this.iconSize,
    this.index,
    this.onChanged,
    this.shadows,
  });

  final Color color;
  final double iconSize;
  final int? index;
  final ValueChanged<int>? onChanged;
  final List<Shadow>? shadows;

  @override
  Widget build(BuildContext context) {
    const labels = ['首页', '媒体库', '设置', '账户'];
    const icons = [
      CupertinoIcons.house_fill,
      CupertinoIcons.rectangle_stack_fill,
      CupertinoIcons.settings_solid,
      CupertinoIcons.person_fill,
    ];
    final change = onChanged;
    return Row(
      children: [
        for (var i = 0; i < icons.length; i++)
          Expanded(
            child: change != null
                ? Semantics(
                    selected: i == index,
                    label: labels[i],
                    child: CupertinoButton(
                      key: ValueKey('navigation-tab-$i'),
                      padding: EdgeInsets.zero,
                      minimumSize: const Size(0, 44),
                      onPressed: () {
                        if (i != index) HapticFeedback.selectionClick();
                        change(i);
                      },
                      child: Icon(
                        icons[i],
                        size: iconSize,
                        color: color,
                        shadows: shadows,
                      ),
                    ),
                  )
                : Center(child: Icon(icons[i], size: iconSize, color: color)),
          ),
      ],
    );
  }
}

class GlassNavigation extends StatelessWidget {
  const GlassNavigation({
    super.key,
    required this.index,
    required this.onChanged,
    this.reducedMotion = false,
    this.progress,
    this.onSearch,
    this.overArtwork = false,
  });
  final VoidCallback? onSearch;
  final int index;
  final ValueChanged<int> onChanged;
  final bool reducedMotion;
  final bool overArtwork;
  final ValueListenable<double>? progress;
  @override
  Widget build(BuildContext context) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final lightBackdrop = !overArtwork && !dark;
    final neutralInk = GlassBackdropContrast(
      light: lightBackdrop,
    ).foreground(context);
    final shadows = glassForegroundShadows(lightBackdrop);
    final reduce = reducedMotion || MediaQuery.disableAnimationsOf(context);
    // Ultra-clear transparent liquid glass dock: keeps artwork and page
    // content crisp beneath the refractive droplet during slide/scrub.
    final pillRadius = phoneValue(context, 32.0, 34.0);
    final navigation = SizedBox(
      height: phoneValue(context, 56, 68),
      child: ClipRRect(
        key: const Key('phone-navigation'),
        borderRadius: BorderRadius.circular(pillRadius),
        clipBehavior: Clip.none,
        child: UltraClearGlassPill(
          radius: pillRadius,
          reducedMotion: reduce,
          blurSigma: 9.0,
          clipBehavior: Clip.none,
          child: Padding(
            padding: const EdgeInsets.all(4),
            child: LayoutBuilder(
              builder: (context, constraints) {
                final width = constraints.maxWidth / 4;
                final selectedInk = glassSelectedForeground(
                  context,
                  lightBackdrop: lightBackdrop,
                );
                final indicatorRadius = phoneValue(context, 27, 29);
                final iconSize = phoneValue(context, 24, 26);
                final indicator = IgnorePointer(
                  child: RepaintBoundary(
                    child: LiquidGlassRefractionLens(
                      key: const Key('navigation-glass-indicator'),
                      radius: indicatorRadius,
                      reducedMotion: reduce,
                      refractBackdrop: false,
                    ),
                  ),
                );
                return NavigationScrub(
                  index: index,
                  progress: progress,
                  itemWidth: width,
                  indicatorRadius: indicatorRadius,
                  reducedMotion: reduce,
                  onChanged: (next) {
                    if (next != index) HapticFeedback.selectionClick();
                    onChanged(next);
                  },
                  indicator: indicator,
                  selectedChild: NavigationIcons(
                    color: selectedInk,
                    iconSize: iconSize,
                  ),

                  activeOverlayBuilder: (_, livePage) =>
                      LiquidGlassRefractionLens(
                        radius: indicatorRadius,
                        reducedMotion: reduce,
                        displacement: 72.0,
                        aberration: 3.4,
                        livePosition: livePage,
                      ),
                  child: NavigationIcons(
                    color: neutralInk,
                    iconSize: iconSize,
                    index: index,
                    onChanged: onChanged,
                    shadows: shadows,
                  ),
                );
              },
            ),
          ),
        ),
      ),
    );
    if (!phoneLayout(context)) {
      return Align(
        alignment: Alignment.bottomCenter,
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 560),
          child: navigation,
        ),
      );
    }
    if (onSearch == null) return navigation;
    return Row(
      children: [
        Expanded(child: navigation),
        const SizedBox(width: 10),
        CupertinoButton(
          padding: EdgeInsets.zero,
          minimumSize: const Size(56, 56),
          onPressed: onSearch,
          child: UltraClearGlassPill(
            radius: 28,
            reducedMotion: reduce,
            blurSigma: 13,
            child: SizedBox(
              width: 56,
              height: 56,
              child: Icon(
                CupertinoIcons.search,
                color: neutralInk,
                shadows: shadows,
                semanticLabel: '搜索影片或演员',
              ),
            ),
          ),
        ),
      ],
    );
  }
}

class SettingsIcon extends StatelessWidget {
  const SettingsIcon(this.icon, {super.key, this.destructive = false});
  final IconData icon;
  final bool destructive;
  @override
  Widget build(BuildContext context) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final tint = destructive
        ? Theme.of(context).colorScheme.error
        : (dark ? const Color(0xFFE6ECF7) : const Color(0xFF1F2737));
    return Container(
      width: phoneValue(context, 30, 32),
      height: phoneValue(context, 30, 32),
      alignment: Alignment.center,
      decoration: BoxDecoration(
        color: destructive
            ? tint.withValues(alpha: dark ? 0.20 : 0.12)
            : (dark
                  ? Colors.white.withValues(alpha: 0.09)
                  : const Color(0xFF0F172A).withValues(alpha: 0.06)),
        borderRadius: BorderRadius.circular(10),
        border: Border.all(
          color: destructive
              ? tint.withValues(alpha: dark ? 0.40 : 0.24)
              : (dark
                    ? Colors.white.withValues(alpha: 0.16)
                    : const Color(0xFF0F172A).withValues(alpha: 0.10)),
          width: 0.85,
        ),
      ),
      child: Icon(icon, size: 17, color: tint),
    );
  }
}

abstract interface class NamedSettingsSection {
  String? get sectionTitle;
}

String? settingsSectionTitle(Widget widget) => switch (widget) {
  final NamedSettingsSection section => section.sectionTitle,
  _ => null,
};

class SettingsGroup extends StatelessWidget implements NamedSettingsSection {
  const SettingsGroup({
    super.key,
    this.title,
    this.footer,
    required this.children,
  });
  final String? title, footer;
  final List<Widget> children;
  @override
  String? get sectionTitle => title;
  @override
  Widget build(BuildContext context) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final transparent =
        liquidGlassOf(context) || GroupedBackground.transparentCardsOf(context);
    final radius = phoneValue(context, 20.0, 22.0);
    return Padding(
      padding: EdgeInsets.fromLTRB(
        phoneValue(context, 16, 20),
        8,
        phoneValue(context, 16, 20),
        phoneValue(context, 10, 14),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          if (title != null)
            Padding(
              padding: const EdgeInsets.fromLTRB(8, 0, 8, 8),
              child: Text(
                title!,
                style: TextStyle(
                  fontSize: phoneValue(context, 14, 15.5),
                  fontWeight: FontWeight.w700,
                  letterSpacing: 0.2,
                  color: labelColor(context),
                ),
              ),
            ),
          AppGlassSurface(
            enabled: !GroupedBackground.transparentCardsOf(context),
            child: ClipRRect(
              borderRadius: BorderRadius.circular(radius),
              child: DecoratedBox(
                decoration: BoxDecoration(
                  color: transparent
                      ? Colors.transparent
                      : (dark
                            ? const Color(0xFF171D2A).withValues(alpha: 0.82)
                            : const Color(0xFFFFFFFF).withValues(alpha: 0.90)),
                  borderRadius: BorderRadius.circular(radius),
                  border: transparent
                      ? null
                      : Border.all(
                          color: dark
                              ? Colors.white.withValues(alpha: 0.11)
                              : const Color(0xFF0F172A).withValues(alpha: 0.08),
                          width: 0.9,
                        ),
                ),
                child: Column(
                  children: [
                    for (var i = 0; i < children.length; i++) ...[
                      if (i > 0)
                        const Divider(height: .5, indent: 16, endIndent: 16),
                      children[i],
                    ],
                  ],
                ),
              ),
            ),
          ),
          if (footer != null)
            Padding(
              padding: const EdgeInsets.fromLTRB(12, 7, 12, 0),
              child: Text(
                footer!,
                style: TextStyle(
                  fontSize: 12.5,
                  height: 1.4,
                  color: secondaryColor(context),
                ),
              ),
            ),
        ],
      ),
    );
  }
}

class SettingsRow extends StatelessWidget {
  const SettingsRow(
    this.title, {
    super.key,
    this.subtitle,
    this.icon,
    this.trailing,
    this.onTap,
    this.destructive = false,
    this.selected = false,
    this.showSelectionMark = true,
    this.showDisclosure = true,
    this.singleLine = false,
  });
  final String title;
  final String? subtitle;
  final IconData? icon;
  final Widget? trailing;
  final VoidCallback? onTap;
  final bool destructive;
  final bool selected, showSelectionMark, showDisclosure, singleLine;
  @override
  Widget build(BuildContext context) {
    return PosterPressFeedback(
      active: onTap != null,
      child: CupertinoButton(
        pressedOpacity: 1,
        padding: EdgeInsets.zero,
        onPressed: onTap,
        child: Container(
          decoration: selected
              ? BoxDecoration(
                  color: selectionAccentColor(context).withValues(
                    alpha: Theme.of(context).brightness == Brightness.dark
                        ? 0.16
                        : 0.10,
                  ),
                  borderRadius: BorderRadius.circular(12),
                )
              : null,
          padding: EdgeInsets.symmetric(
            horizontal: phoneValue(context, 14, 20),
            vertical: phoneValue(context, 10, 14),
          ),
          child: Row(
            children: [
              if (icon != null) ...[
                SettingsIcon(icon!, destructive: destructive),
                SizedBox(width: phoneValue(context, 10, 14)),
              ],
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      title,
                      maxLines: singleLine ? 1 : null,
                      overflow: singleLine ? TextOverflow.ellipsis : null,
                      style: TextStyle(
                        fontSize: phoneValue(context, 15, 16),
                        fontWeight: selected
                            ? FontWeight.w600
                            : FontWeight.w400,
                        color: destructive
                            ? Theme.of(context).colorScheme.error
                            : selected
                            ? selectionAccentColor(context)
                            : labelColor(context),
                      ),
                    ),
                    if (subtitle != null) ...[
                      const SizedBox(height: 5),
                      Text(
                        subtitle!,
                        maxLines: singleLine ? 1 : null,
                        overflow: singleLine ? TextOverflow.ellipsis : null,
                        style: TextStyle(
                          fontSize: 12,
                          height: 1.35,
                          color: selected
                              ? selectionAccentColor(
                                  context,
                                ).withValues(alpha: .88)
                              : secondaryColor(context),
                        ),
                      ),
                    ],
                  ],
                ),
              ),
              if (trailing != null) ...[
                const SizedBox(width: 12),
                trailing!,
              ] else if (selected && showSelectionMark) ...[
                const SizedBox(width: 12),
                Icon(
                  CupertinoIcons.checkmark_alt,
                  size: 17,
                  color: selectionAccentColor(context),
                ),
              ] else if (!selected && onTap != null && showDisclosure) ...[
                const SizedBox(width: 12),
                Icon(
                  CupertinoIcons.chevron_forward,
                  size: 15,
                  color: secondaryColor(context),
                ),
              ],
            ],
          ),
        ),
      ),
    );
  }
}

Color selectionAccentColor(BuildContext context) =>
    Theme.of(context).brightness == Brightness.dark
    ? const Color(0xFF38BDF8)
    : const Color(0xFF0284C7);

Color switchActiveTrackColor(BuildContext context) =>
    Theme.of(context).brightness == Brightness.dark
    ? const Color(0xFF0EA5E9)
    : const Color(0xFF0284C7);

class MessagePanel extends StatelessWidget {
  const MessagePanel(
    this.message, {
    super.key,
    this.retry,
    this.busy = false,
    this.icon = CupertinoIcons.exclamationmark_circle,
  });
  final String message;
  final VoidCallback? retry;
  final bool busy;
  final IconData icon;
  @override
  Widget build(BuildContext context) => Center(
    child: SingleChildScrollView(
      padding: const EdgeInsets.all(24),
      child: Column(
        mainAxisSize: MainAxisSize.min,
        children: [
          if (busy)
            const CupertinoActivityIndicator(radius: 12)
          else
            Icon(icon, size: 48, color: secondaryColor(context)),
          const SizedBox(height: 16),
          Text(
            message,
            textAlign: TextAlign.center,
            style: TextStyle(fontSize: 14, color: secondaryColor(context)),
          ),
          if (retry != null)
            Padding(
              padding: const EdgeInsets.only(top: 12),
              child: CupertinoButton(
                padding: EdgeInsets.zero,
                onPressed: retry,
                child: LiquidGlassButtonSurface(
                  radius: 20,
                  padding: const EdgeInsets.symmetric(
                    horizontal: 20,
                    vertical: 10,
                  ),
                  child: Text(
                    '重试',
                    style: TextStyle(
                      color: accentColor(context),
                      fontWeight: FontWeight.w600,
                    ),
                  ),
                ),
              ),
            ),
        ],
      ),
    ),
  );
}
