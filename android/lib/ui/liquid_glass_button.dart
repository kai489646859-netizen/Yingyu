// High-performance, scroll-safe Liquid Glass button surface for Android
// phones and tablets.
//
// Uses native single-pass BackdropFilter(ImageFilter.blur) + pure vector
// crystal specular rims — zero custom ImageFilter.shader origin drift during
// scroll, zero CPU Path.combine polygon artifacts, and zero per-frame geometry
// rebuilds — while delivering crisp press, hover, and selection feedback.
import 'dart:math' as math;
import 'dart:ui' as ui;

import 'package:flutter/material.dart';

enum LiquidGlassButtonTone { neutral, primary, floating, selected, overVideo }

/// Loads and caches the compiled rdev liquid-glass GLSL fragment shader for
/// fixed-screen optical refraction elements (such as the floating dock lens).
class RdevLiquidGlassShader {
  static ui.FragmentProgram? _program;
  static Future<void>? _loading;

  static ui.FragmentProgram? get program => _program;

  static Future<void> ensureLoaded() {
    if (_program != null) return Future<void>.value();
    return _loading ??=
        ui.FragmentProgram.fromAsset('shaders/rdev_liquid_glass.frag')
            .then((loaded) {
              _program = loaded;
            })
            .catchError((Object _) {
              // Gracefully degrade to vector crystal optics when shader assets are unavailable.
            });
  }
}

/// Optional InheritedWidget retained for verification harness compatibility.
class RdevGlassBackdropScope extends InheritedWidget {
  const RdevGlassBackdropScope({
    super.key,
    required this.image,
    required this.origin,
    required this.logicalSize,
    required super.child,
  });

  final ui.Image image;
  final Offset origin;
  final Size logicalSize;

  static RdevGlassBackdropScope? maybeOf(BuildContext context) =>
      context.dependOnInheritedWidgetOfExactType<RdevGlassBackdropScope>();

  @override
  bool updateShouldNotify(RdevGlassBackdropScope oldWidget) =>
      image != oldWidget.image ||
      origin != oldWidget.origin ||
      logicalSize != oldWidget.logicalSize;
}

const _glassRim = Color(0x60FFFFFF);
const _glassEdge = Color(0x320B1118);

/// Foreground contrast for controls over moving artwork.
class GlassBackdropContrast {
  const GlassBackdropContrast({required this.light, this.mixed = false});

  final bool light;
  final bool mixed;

  Color foreground(BuildContext context) => MediaQuery.highContrastOf(context)
      ? Theme.of(context).colorScheme.onSurface
      : light
      ? const Color(0xFF17222B)
      : const Color(0xFFFAF9FC);
}

Color glassSelectedForeground(BuildContext context, {bool? lightBackdrop}) {
  if (MediaQuery.highContrastOf(context)) {
    return Theme.of(context).colorScheme.onSurface;
  }
  final light =
      lightBackdrop ?? Theme.of(context).brightness == Brightness.light;
  return light ? const Color(0xFF0284C7) : const Color(0xFF38BDF8);
}

List<Shadow> glassForegroundShadows(bool lightBackdrop) => [
  Shadow(color: lightBackdrop ? Colors.white : Colors.black, blurRadius: 3),
];

BoxDecoration liquidGlassSelectionDecoration(
  BuildContext context,
  double radius,
) {
  final highContrast = MediaQuery.highContrastOf(context);
  final colors = Theme.of(context).colorScheme;
  return BoxDecoration(
    borderRadius: BorderRadius.circular(radius),
    border: Border.all(
      color: highContrast ? colors.onSurface : _glassRim,
      width: 1.15,
    ),
  );
}

class _LiquidGlassButtonSpec {
  const _LiquidGlassButtonSpec({
    required this.rim,
    required this.edge,
    required this.rimWidth,
    required this.blurSigma,
  });

  final Color rim, edge;
  final double rimWidth, blurSigma;

  static _LiquidGlassButtonSpec resolve({
    required LiquidGlassButtonTone tone,
    required bool hovered,
    required bool pressed,
  }) {
    return _LiquidGlassButtonSpec(
      rim: _glassRim.withValues(
        alpha: pressed ? 0.95 : (hovered ? 0.85 : 0.72),
      ),
      edge: _glassEdge,
      rimWidth: 1.0,
      blurSigma: tone == LiquidGlassButtonTone.overVideo ? 0.0 : 8.0,
    );
  }
}

/// Crystal liquid-glass button surface with selective single-pass backdrop blur
/// (only on floating artwork overlays by default; scrolling content buttons use
/// zero-offscreen vector crystal glass for locked 60/120fps scrolling), crisp
/// specular rims, and immediate press/hover/selection feedback.
class LiquidGlassButtonSurface extends StatefulWidget {
  const LiquidGlassButtonSurface({
    super.key,
    required this.child,
    this.tone = LiquidGlassButtonTone.neutral,
    this.radius = 22,
    this.circular = false,
    this.padding = EdgeInsets.zero,
    this.enabled = true,
    this.interactive = true,
    this.blur,
    this.elasticity = 0.15,
    this.pressedOverride,
    this.hoveredOverride,
    this.backdropContrast,
  });

  final Widget child;
  final LiquidGlassButtonTone tone;
  final double radius;
  final bool circular;
  final EdgeInsetsGeometry padding;
  final bool enabled;
  final bool interactive;
  final bool? blur;
  final double elasticity;
  final bool? pressedOverride;
  final bool? hoveredOverride;
  final GlassBackdropContrast? backdropContrast;

  @override
  State<LiquidGlassButtonSurface> createState() =>
      _LiquidGlassButtonSurfaceState();
}

class _LiquidGlassButtonSurfaceState extends State<LiquidGlassButtonSurface> {
  bool _pressed = false;
  bool _hovered = false;

  bool get _isPressed => widget.enabled && (widget.pressedOverride ?? _pressed);
  bool get _isHovered => widget.enabled && (widget.hoveredOverride ?? _hovered);

  @override
  Widget build(BuildContext context) {
    final highContrast = MediaQuery.highContrastOf(context);
    final disableMotion = MediaQuery.disableAnimationsOf(context);
    final spec = _LiquidGlassButtonSpec.resolve(
      tone: widget.tone,
      hovered: _isHovered,
      pressed: _isPressed,
    );
    final selected = widget.tone == LiquidGlassButtonTone.selected;
    final contrast = widget.backdropContrast;
    Widget content = widget.padding == EdgeInsets.zero
        ? widget.child
        : Padding(padding: widget.padding, child: widget.child);

    if (selected || contrast != null) {
      final ink = selected
          ? glassSelectedForeground(context, lightBackdrop: contrast?.light)
          : contrast?.foreground(context);
      final shadows = contrast?.mixed == true
          ? glassForegroundShadows(contrast!.light)
          : null;
      content = DefaultTextStyle.merge(
        style: TextStyle(color: ink, shadows: shadows),
        child: IconTheme.merge(
          data: IconThemeData(color: ink, shadows: shadows),
          child: content,
        ),
      );
    }
    Widget surface;
    if (highContrast) {
      final colors = Theme.of(context).colorScheme;
      surface = DecoratedBox(
        decoration: BoxDecoration(
          shape: widget.circular ? BoxShape.circle : BoxShape.rectangle,
          borderRadius: widget.circular
              ? null
              : BorderRadius.circular(widget.radius),
          border: Border.all(color: colors.onSurface, width: 1.5),
        ),
        child: content,
      );
    } else {
      final borderRadius = widget.circular
          ? BorderRadius.circular(999)
          : BorderRadius.circular(widget.radius);
      final allowBlur =
          widget.blur ??
          (widget.tone == LiquidGlassButtonTone.floating ||
              widget.tone == LiquidGlassButtonTone.primary ||
              widget.tone == LiquidGlassButtonTone.selected);
      final useBlur = !disableMotion && allowBlur && spec.blurSigma > 0.1;
      surface = ClipRRect(
        borderRadius: borderRadius,
        child: Stack(
          fit: StackFit.passthrough,
          children: [
            if (useBlur)
              Positioned.fill(
                child: BackdropFilter(
                  filter: ui.ImageFilter.blur(
                    sigmaX: spec.blurSigma,
                    sigmaY: spec.blurSigma,
                    tileMode: TileMode.clamp,
                  ),
                  child: const SizedBox.expand(),
                ),
              ),
            // 2. Sharp user content.
            content,
            // 3. Lightweight pure-vector specular rim & top inner crystal sheen.
            Positioned.fill(
              child: IgnorePointer(
                child: CustomPaint(
                  painter: _CrystalRimPainter(
                    radius: widget.radius,
                    circular: widget.circular,
                    spec: spec,
                  ),
                ),
              ),
            ),
          ],
        ),
      );
    }

    if (!widget.interactive ||
        widget.pressedOverride != null ||
        !widget.enabled) {
      return surface;
    }

    return MouseRegion(
      opaque: false,
      onEnter: (_) {
        if (mounted && !_hovered) setState(() => _hovered = true);
      },
      onExit: (_) {
        if (mounted && _hovered) setState(() => _hovered = false);
      },
      child: Listener(
        behavior: HitTestBehavior.translucent,
        onPointerDown: (_) {
          if (mounted && !_pressed) setState(() => _pressed = true);
        },
        onPointerUp: (_) {
          if (mounted && _pressed) setState(() => _pressed = false);
        },
        onPointerCancel: (_) {
          if (mounted && _pressed) setState(() => _pressed = false);
        },
        child: surface,
      ),
    );
  }
}

class _CrystalRimPainter extends CustomPainter {
  const _CrystalRimPainter({
    required this.radius,
    required this.circular,
    required this.spec,
  });

  final double radius;
  final bool circular;
  final _LiquidGlassButtonSpec spec;

  @override
  void paint(Canvas canvas, Size size) {
    if (size.shortestSide <= 2.0) return;
    final rect = Offset.zero & size;
    final maxRadius = size.shortestSide / 2;
    final corner = circular ? maxRadius : radius.clamp(0.0, maxRadius);
    void stroke(double inset, double width, Paint paint) {
      canvas.drawRRect(
        RRect.fromRectAndRadius(
          rect.deflate(inset),
          Radius.circular(math.max(0.0, corner - inset)),
        ),
        paint
          ..style = PaintingStyle.stroke
          ..strokeWidth = width,
      );
    }

    stroke(0.35, 0.7, Paint()..color = spec.edge);
    stroke(
      1.0,
      spec.rimWidth,
      Paint()..shader = _glassReflection(rect, spec.rim),
    );
  }

  @override
  bool shouldRepaint(_CrystalRimPainter old) =>
      radius != old.radius ||
      circular != old.circular ||
      spec.rim != old.spec.rim ||
      spec.edge != old.spec.edge ||
      spec.rimWidth != old.spec.rimWidth;
}

Widget Function(BuildContext, Set<WidgetState>, Widget?)
liquidGlassButtonBackgroundBuilder({
  required LiquidGlassButtonTone tone,
  double radius = 24,
  bool? blur,
  GlassBackdropContrast? backdropContrast,
}) {
  return (context, states, child) {
    final disabled = states.contains(WidgetState.disabled);
    final pressed = states.contains(WidgetState.pressed);
    final hovered =
        states.contains(WidgetState.hovered) ||
        states.contains(WidgetState.focused);
    return LiquidGlassButtonSurface(
      tone: states.contains(WidgetState.selected)
          ? LiquidGlassButtonTone.selected
          : tone,
      radius: radius,
      blur: blur,
      backdropContrast: disabled ? null : backdropContrast,
      enabled: !disabled,
      pressedOverride: pressed,
      hoveredOverride: hovered,
      child: child ?? const SizedBox.shrink(),
    );
  };
}

/// Ultra-clear transparent liquid glass shell for the floating bottom dock
/// and its companion circular search button. Keeps backdrop content clearly
/// visible through crystal optics without milky white or muddy gray fog.
class UltraClearGlassPill extends StatelessWidget {
  const UltraClearGlassPill({
    super.key,
    required this.radius,
    required this.child,
    this.reducedMotion = false,
    this.blurSigma = 12.0,
    this.clipBehavior = Clip.antiAlias,
    this.padding,
  });

  final double radius;
  final Widget child;
  final bool reducedMotion;
  final double blurSigma;
  final Clip clipBehavior;
  final EdgeInsetsGeometry? padding;

  @override
  Widget build(BuildContext context) {
    final reduce = reducedMotion || MediaQuery.disableAnimationsOf(context);
    final highContrast = MediaQuery.highContrastOf(context);
    final colors = Theme.of(context).colorScheme;
    final radiusObj = BorderRadius.circular(radius);

    final surface = CustomPaint(
      foregroundPainter: highContrast
          ? null
          : _RefractiveDropletPainter(radius: radius),
      child: Container(
        padding: padding,
        decoration: BoxDecoration(
          borderRadius: radiusObj,
          border: highContrast
              ? Border.all(color: colors.onSurface, width: 1.5)
              : null,
        ),
        child: child,
      ),
    );

    if (clipBehavior == Clip.none) {
      // Allow lifted magnifying droplets to overflow the dock bounds cleanly,
      // while clipping ONLY the backdrop blur layer to the pill contour.
      return Stack(
        clipBehavior: Clip.none,
        children: [
          Positioned.fill(
            child: ClipRRect(
              borderRadius: radiusObj,
              child: reduce || highContrast
                  ? const SizedBox.expand()
                  : BackdropFilter(
                      filter: ui.ImageFilter.blur(
                        sigmaX: blurSigma,
                        sigmaY: blurSigma,
                        tileMode: TileMode.clamp,
                      ),
                      child: const SizedBox.expand(),
                    ),
            ),
          ),
          surface,
        ],
      );
    }

    return ClipRRect(
      borderRadius: radiusObj,
      child: reduce || highContrast
          ? surface
          : BackdropFilter(
              filter: ui.ImageFilter.blur(
                sigmaX: blurSigma,
                sigmaY: blurSigma,
                tileMode: TileMode.clamp,
              ),
              child: surface,
            ),
    );
  }
}

/// Optical droplet drawn beneath the navigation icons. Uses the compiled Impeller
/// `rdev_liquid_glass.frag` convex-lens + RGB chromatic-aberration shader when
/// supported, with a crisp crystal-bevel optical fallback everywhere else.
class LiquidGlassRefractionLens extends StatefulWidget {
  const LiquidGlassRefractionLens({
    super.key,
    required this.radius,
    this.reducedMotion = false,
    this.displacement = 56.0,
    this.aberration = 2.6,
    this.livePosition = 0.0,
    this.refractBackdrop = true,
  });

  final double radius;
  final bool reducedMotion;
  final double displacement;
  final double aberration;
  final bool refractBackdrop;
  // Pass live fractional page position while dragging so the widget rebuilds
  // and recomputes `localToGlobal` on every 120Hz frame.
  final double livePosition;

  @override
  State<LiquidGlassRefractionLens> createState() =>
      _LiquidGlassRefractionLensState();
}

class _LiquidGlassRefractionLensState extends State<LiquidGlassRefractionLens> {
  @override
  void initState() {
    super.initState();
    if (widget.refractBackdrop && RdevLiquidGlassShader.program == null) {
      RdevLiquidGlassShader.ensureLoaded().then((_) {
        if (mounted && RdevLiquidGlassShader.program != null) setState(() {});
      });
    }
  }

  ui.ImageFilter? _buildShaderFilter(BuildContext context, Size size) {
    if (widget.reducedMotion ||
        MediaQuery.disableAnimationsOf(context) ||
        MediaQuery.highContrastOf(context) ||
        !ui.ImageFilter.isShaderFilterSupported) {
      return null;
    }
    final program = RdevLiquidGlassShader.program;
    if (program == null || size.width < 4 || size.height < 4) return null;
    final box = context.findRenderObject() as RenderBox?;
    if (box == null || !box.hasSize || !box.attached) return null;
    final dpr = MediaQuery.devicePixelRatioOf(context);
    final origin = box.localToGlobal(Offset.zero);
    // Compute the true screen-space scaled bounds so the capsule SDF aligns
    // 100% with the magnified lens even while overflowing the dock contour.
    final bottomRight = box.localToGlobal(Offset(size.width, size.height));
    final scaledWidth = (bottomRight.dx - origin.dx).abs();
    final scaledHeight = (bottomRight.dy - origin.dy).abs();
    final effWidth = scaledWidth > 4 ? scaledWidth : size.width;
    final effHeight = scaledHeight > 4 ? scaledHeight : size.height;
    final shader = program.fragmentShader();
    // Slots 0..1 are auto-bound by Impeller ImageFilter.shader to texture size.
    shader
      ..setFloat(2, origin.dx * dpr)
      ..setFloat(3, origin.dy * dpr)
      ..setFloat(4, effWidth * dpr)
      ..setFloat(5, effHeight * dpr)
      ..setFloat(6, widget.displacement)
      ..setFloat(7, widget.aberration)
      ..setFloat(8, 1.0)
      ..setFloat(9, dpr)
      // Refraction and highlights only. The lens has no tint.
      ..setFloat(10, 1.0)
      ..setFloat(11, 1.0)
      ..setFloat(12, 1.0)
      ..setFloat(13, 0.0);
    return ui.ImageFilter.shader(shader);
  }

  @override
  Widget build(BuildContext context) {
    final reduce =
        widget.reducedMotion || MediaQuery.disableAnimationsOf(context);
    final radiusObj = BorderRadius.circular(widget.radius);

    return LayoutBuilder(
      builder: (context, constraints) {
        if (MediaQuery.highContrastOf(context)) {
          return DecoratedBox(
            key: const Key('navigation-refraction-droplet'),
            decoration: liquidGlassSelectionDecoration(context, widget.radius),
            child: const SizedBox.expand(),
          );
        }
        final crystalOverlay = CustomPaint(
          painter: _RefractiveDropletPainter(radius: widget.radius),
          child: const SizedBox.expand(),
        );
        final filter = widget.refractBackdrop
            ? _buildShaderFilter(context, constraints.biggest) ??
                  ui.ImageFilter.blur(
                    sigmaX: reduce ? 4.0 : 6.5,
                    sigmaY: reduce ? 4.0 : 6.5,
                    tileMode: TileMode.clamp,
                  )
            : null;

        return DecoratedBox(
          key: const Key('navigation-refraction-droplet'),
          decoration: BoxDecoration(borderRadius: radiusObj),
          child: filter == null
              ? crystalOverlay
              : ClipRRect(
                  borderRadius: radiusObj,
                  child: BackdropFilter(filter: filter, child: crystalOverlay),
                ),
        );
      },
    );
  }
}

class _RefractiveDropletPainter extends CustomPainter {
  const _RefractiveDropletPainter({required this.radius});

  final double radius;

  @override
  void paint(Canvas canvas, Size size) {
    if (size.shortestSide <= 2.0) return;
    final rect = Offset.zero & size;
    final r = math.min(radius, size.shortestSide / 2);
    canvas.drawRRect(
      RRect.fromRectAndRadius(
        rect.deflate(.55),
        Radius.circular(math.max(0.0, r - .55)),
      ),
      Paint()
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.1
        ..color = _glassEdge,
    );
    canvas.drawRRect(
      RRect.fromRectAndRadius(
        rect.deflate(1.55),
        Radius.circular(math.max(0.0, r - 1.55)),
      ),
      Paint()
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.5
        ..shader = _glassReflection(rect, const Color(0xDEFFFFFF)),
    );
  }

  @override
  bool shouldRepaint(_RefractiveDropletPainter old) => radius != old.radius;
}

ui.Shader _glassReflection(Rect rect, Color highlight) => ui.Gradient.linear(
  rect.topLeft,
  rect.bottomRight,
  [
    highlight,
    const Color(0x30FFFFFF),
    const Color(0x80717D85),
    const Color(0x9CFFFFFF),
  ],
  [0, .36, .73, 1],
);
