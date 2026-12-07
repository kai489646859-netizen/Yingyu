// Game-UI-inspired Cinema Stage layout & interaction primitives for Yingyu
// non-home / non-player pages (Library, Detail, Search, Settings, Account, Login).
// Calibrated cleanly for both Dark and Light modes with 1:1 Liquid Glass accents.
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';

import 'style.dart';

/// Atmospheric translucent glass panel for grouped cards, command decks, and forms.
class CinemaGlassPanel extends StatelessWidget {
  const CinemaGlassPanel({
    super.key,
    required this.child,
    this.radius = 22,
    this.padding = EdgeInsets.zero,
    this.highlighted = false,
    this.lightTopSheenOpacity,
    this.tintColor,
  });

  final Widget child;
  final double radius;
  final EdgeInsetsGeometry padding;
  final bool highlighted;
  final double? lightTopSheenOpacity;
  final Color? tintColor;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final dark = theme.brightness == Brightness.dark;
    final highContrast = MediaQuery.highContrastOf(context);
    final accent = tintColor ?? accentColor(context);
    final sheenOpacity = dark ? 0.22 : lightTopSheenOpacity ?? 0.85;
    final sheenEnd = !dark && lightTopSheenOpacity != null
        ? Colors.white.withValues(alpha: 0)
        : Colors.transparent;

    if (highContrast) {
      return Container(
        padding: padding,
        decoration: BoxDecoration(
          color: theme.colorScheme.surface,
          borderRadius: BorderRadius.circular(radius),
          border: Border.all(
            color: highlighted ? accent : theme.colorScheme.onSurface,
            width: 1.5,
          ),
        ),
        child: child,
      );
    }

    final baseFill = dark
        ? const Color(0xFF24292D).withValues(alpha: highlighted ? 0.90 : 0.78)
        : const Color(0xFFFFFFFF).withValues(alpha: highlighted ? 0.96 : 0.88);

    final borderColor = highlighted
        ? (dark
              ? Colors.white.withValues(alpha: 0.34)
              : const Color(0xFF0F172A).withValues(alpha: 0.24))
        : (dark
              ? Colors.white.withValues(alpha: 0.12)
              : const Color(0xFF0F172A).withValues(alpha: 0.09));

    return ClipRRect(
      borderRadius: BorderRadius.circular(radius),
      child: DecoratedBox(
        decoration: BoxDecoration(
          color: baseFill,
          borderRadius: BorderRadius.circular(radius),
          border: Border.all(
            color: borderColor,
            width: highlighted ? 1.15 : 0.9,
          ),
        ),
        child: Stack(
          fit: StackFit.passthrough,
          children: [
            Positioned(
              left: 0,
              right: 0,
              top: 0,
              height: 1.0,
              child: IgnorePointer(
                child: DecoratedBox(
                  decoration: BoxDecoration(
                    gradient: LinearGradient(
                      colors: [
                        sheenEnd,
                        Colors.white.withValues(alpha: sheenOpacity),
                        sheenEnd,
                      ],
                    ),
                  ),
                ),
              ),
            ),
            Padding(padding: padding, child: child),
          ],
        ),
      ),
    );
  }
}

/// Game-inventory-style interactive tile with hover/press spring scale,
/// subtle specular rim glow, and active indicator bar.
class CinemaInteractiveCard extends StatefulWidget {
  const CinemaInteractiveCard({
    super.key,
    required this.child,
    this.onTap,
    this.selected = false,
    this.radius = 18,
    this.padding = const EdgeInsets.all(14),
    this.showAccentBar = false,
    this.lightTopSheenOpacity,
  });

  final Widget child;
  final VoidCallback? onTap;
  final bool selected;
  final double radius;
  final EdgeInsetsGeometry padding;
  final bool showAccentBar;
  final double? lightTopSheenOpacity;

  @override
  State<CinemaInteractiveCard> createState() => _CinemaInteractiveCardState();
}

class _CinemaInteractiveCardState extends State<CinemaInteractiveCard> {
  bool _hovered = false;
  bool _pressed = false;

  @override
  Widget build(BuildContext context) {
    final active = widget.onTap != null;
    final disableMotion = MediaQuery.disableAnimationsOf(context);
    final accent = accentColor(context);
    final dark = Theme.of(context).brightness == Brightness.dark;
    final scale = !active || disableMotion
        ? 1.0
        : _pressed
        ? 0.975
        : (_hovered ? 1.015 : 1.0);

    Widget body = CinemaGlassPanel(
      radius: widget.radius,
      highlighted: widget.selected || _hovered,
      lightTopSheenOpacity: widget.lightTopSheenOpacity,
      padding: EdgeInsets.zero,
      child: Stack(
        fit: StackFit.passthrough,
        children: [
          if (widget.selected && widget.showAccentBar)
            Positioned(
              left: 0,
              top: 10,
              bottom: 10,
              width: 3.5,
              child: DecoratedBox(
                decoration: BoxDecoration(
                  color: accent,
                  borderRadius: const BorderRadius.horizontal(
                    right: Radius.circular(4),
                  ),
                  boxShadow: [
                    BoxShadow(
                      color: accent.withValues(alpha: dark ? 0.65 : 0.35),
                      blurRadius: 8,
                    ),
                  ],
                ),
              ),
            ),
          Padding(padding: widget.padding, child: widget.child),
        ],
      ),
    );

    if (!disableMotion) {
      body = AnimatedScale(
        scale: scale,
        duration: const Duration(milliseconds: 140),
        curve: Curves.easeOutCubic,
        child: body,
      );
    }

    if (!active) return body;

    return MouseRegion(
      cursor: SystemMouseCursors.click,
      onEnter: (_) {
        if (mounted && !_hovered) setState(() => _hovered = true);
      },
      onExit: (_) {
        if (mounted && _hovered) setState(() => _hovered = false);
      },
      child: GestureDetector(
        behavior: HitTestBehavior.opaque,
        onTapDown: (_) {
          if (mounted && !_pressed) setState(() => _pressed = true);
        },
        onTapUp: (_) {
          if (mounted && _pressed) setState(() => _pressed = false);
        },
        onTapCancel: () {
          if (mounted && _pressed) setState(() => _pressed = false);
        },
        onTap: widget.onTap,
        child: body,
      ),
    );
  }
}

/// Compact frosted pill badge for counts, statuses, metadata, and server tags.
class CinemaStageBadge extends StatelessWidget {
  const CinemaStageBadge({
    super.key,
    required this.label,
    this.icon,
    this.accent = false,
  });

  final String label;
  final IconData? icon;
  final bool accent;

  @override
  Widget build(BuildContext context) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final tint = accent ? accentColor(context) : labelColor(context);
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 4),
      decoration: BoxDecoration(
        color: accent
            ? tint.withValues(alpha: dark ? 0.20 : 0.12)
            : tint.withValues(alpha: dark ? 0.10 : 0.06),
        borderRadius: BorderRadius.circular(999),
        border: Border.all(
          color: accent
              ? tint.withValues(alpha: dark ? 0.42 : 0.28)
              : tint.withValues(alpha: dark ? 0.15 : 0.10),
          width: 0.8,
        ),
      ),
      child: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          if (icon != null) ...[
            Icon(
              icon,
              size: 13,
              color: accent ? accentColor(context) : secondaryColor(context),
            ),
            const SizedBox(width: 5),
          ],
          Flexible(
            child: Text(
              label,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(
                fontSize: 12,
                height: 1.2,
                fontWeight: accent ? FontWeight.w600 : FontWeight.w500,
                color: accent ? accentColor(context) : secondaryColor(context),
              ),
            ),
          ),
        ],
      ),
    );
  }
}

/// Game-UI category icon mapping for settings sections across phone & tablet.
IconData cinemaSettingsCategoryIcon(String title) => switch (title) {
  '首页' => CupertinoIcons.house_fill,
  '观影与播放' || '播放' => CupertinoIcons.play_circle_fill,
  '界面与外观' || '外观' => CupertinoIcons.paintbrush_fill,
  '存储与缓存' || '缓存' || '图片与缓存' || '缓存与加载' => CupertinoIcons.tray_full_fill,
  '账号与网络' || '服务器连接' => CupertinoIcons.wifi,
  '高级与备份' || '应用' => CupertinoIcons.slider_horizontal_3,
  '关于映屿' || '关于' => CupertinoIcons.info_circle_fill,
  '字幕' => CupertinoIcons.captions_bubble_fill,
  '弹幕' => CupertinoIcons.chat_bubble_2_fill,
  '离线翻译' => CupertinoIcons.globe,
  _ => CupertinoIcons.slider_horizontal_3,
};

/// Horizontal game-menu Liquid Glass category tab strip for quick switching.
class CinemaCategoryStrip extends StatelessWidget {
  const CinemaCategoryStrip({
    super.key,
    required this.items,
    required this.selected,
    required this.onSelected,
    this.iconBuilder,
    this.padding,
  });

  final List<String> items;
  final String selected;
  final ValueChanged<String> onSelected;
  final IconData Function(String)? iconBuilder;
  final EdgeInsetsGeometry? padding;

  @override
  Widget build(BuildContext context) {
    return SizedBox(
      height: 46,
      child: ListView.separated(
        scrollDirection: Axis.horizontal,
        padding:
            padding ?? EdgeInsets.symmetric(horizontal: contentInset(context)),
        itemCount: items.length,
        separatorBuilder: (_, _) => const SizedBox(width: 8),
        itemBuilder: (context, index) {
          final item = items[index];
          final active = item == selected;
          final fg = active
              ? glassSelectedForeground(context)
              : labelColor(context);
          return Semantics(
            selected: active,
            button: true,
            child: CupertinoButton(
              key: ValueKey('cinema-category-$item'),
              padding: EdgeInsets.zero,
              minimumSize: const Size(44, 40),
              onPressed: () => onSelected(item),
              child: LiquidGlassButtonSurface(
                tone: active
                    ? LiquidGlassButtonTone.selected
                    : LiquidGlassButtonTone.neutral,
                radius: 20,
                padding: const EdgeInsets.symmetric(
                  horizontal: 14,
                  vertical: 8,
                ),
                child: Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    if (iconBuilder != null) ...[
                      Icon(iconBuilder!(item), size: 15, color: fg),
                      const SizedBox(width: 6),
                    ],
                    Text(
                      item,
                      style: TextStyle(
                        fontSize: 13.5,
                        fontWeight: active ? FontWeight.w700 : FontWeight.w500,
                        color: fg,
                      ),
                    ),
                  ],
                ),
              ),
            ),
          );
        },
      ),
    );
  }
}

/// Atmospheric top header for non-home pages (Search, Personal Lists, Login, etc.).
class CinemaStageHeader extends StatelessWidget {
  const CinemaStageHeader({
    super.key,
    required this.title,
    this.subtitle,
    this.badge,
    this.leading,
    this.trailing,
  });

  final String title;
  final String? subtitle;
  final String? badge;
  final Widget? leading;
  final Widget? trailing;

  @override
  Widget build(BuildContext context) => Padding(
    padding: EdgeInsets.fromLTRB(
      contentInset(context),
      phoneValue(context, 8, 12),
      contentInset(context),
      phoneValue(context, 8, 12),
    ),
    child: Row(
      children: [
        if (leading != null) ...[leading!, const SizedBox(width: 10)],
        Expanded(
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            mainAxisSize: MainAxisSize.min,
            children: [
              Row(
                children: [
                  Flexible(
                    child: Text(
                      title,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(
                        fontSize: pageHeadingSize(context),
                        fontWeight: FontWeight.w800,
                        letterSpacing: -0.2,
                        color: labelColor(context),
                      ),
                    ),
                  ),
                  if (badge != null && badge!.isNotEmpty) ...[
                    const SizedBox(width: 10),
                    CinemaStageBadge(label: badge!, accent: true),
                  ],
                ],
              ),
              if (subtitle != null && subtitle!.isNotEmpty) ...[
                const SizedBox(height: 3),
                Text(
                  subtitle!,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(
                    fontSize: 12.5,
                    color: secondaryColor(context),
                  ),
                ),
              ],
            ],
          ),
        ),
        if (trailing != null) ...[const SizedBox(width: 10), trailing!],
      ],
    ),
  );
}
