import 'package:flutter/foundation.dart';
import 'package:flutter/gestures.dart';
import 'package:flutter/widgets.dart';

import 'motion.dart';

/// Preview a continuous thumb position; commit the page only on release.
/// Pointer moves update only a transform, retaining the buttons and backdrop.
/// Supports symmetric physics-based spring snap and an optional elevated
/// refractive magnifying droplet rendered behind the items during sliding.
class NavigationScrub extends StatefulWidget {
  const NavigationScrub({
    super.key,
    required this.index,
    required this.onChanged,
    required this.itemWidth,
    required this.indicator,
    required this.child,
    required this.reducedMotion,
    this.progress,
    this.selectedChild,
    this.indicatorRadius = 27.0,
    this.activeOverlayIndicator,
    this.activeOverlayBuilder,
  });

  final int index;
  final ValueChanged<int> onChanged;
  final double itemWidth;
  final Widget indicator, child;
  final bool reducedMotion;
  final ValueListenable<double>? progress;

  /// Accent icons clipped to the moving droplet capsule.
  final Widget? selectedChild;
  final double indicatorRadius;

  /// Optional elevated optical droplet rendered ABOVE [child] while scrubbing
  /// or gliding between tabs so icons/labels refract cleanly beneath it.
  final Widget? activeOverlayIndicator;
  final Widget Function(BuildContext context, double page)?
  activeOverlayBuilder;

  @override
  State<NavigationScrub> createState() => _NavigationScrubState();
}

class _NavigationScrubState extends State<NavigationScrub>
    with TickerProviderStateMixin, WidgetsBindingObserver {
  final position = ValueNotifier<double>(0);
  late final AnimationController springController;
  late final AnimationController liftController;
  bool held = false, overridden = false, approaching = false;
  int? pointer;
  int? pending;
  int revision = 0;
  double lastVelocity = 0;
  DateTime? lastMoveAt;
  double? lastMovePage;
  Size? screen;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    widget.progress?.addListener(externalProgress);
    position.value = widget.index.toDouble();
    springController = AnimationController.unbounded(vsync: this)
      ..addListener(() {
        position.value = springController.value.clamp(0.0, 3.0);
      })
      ..addStatusListener((status) {
        if (status == AnimationStatus.completed) {
          approaching = false;
          if (!held) {
            liftController.reverse();
          }
          releaseOverride();
        }
      });
    liftController = AnimationController(
      vsync: this,
      duration: const Duration(milliseconds: 140),
      reverseDuration: const Duration(milliseconds: 115),
    );
  }

  double get external => (widget.progress?.value ?? widget.index.toDouble())
      .clamp(0, 3)
      .toDouble();

  double get overlayLift => Curves.easeOutCubic.transform(liftController.value);

  void externalProgress() => releaseOverride();

  void releaseOverride() {
    if (!mounted ||
        held ||
        !overridden ||
        springController.isAnimating ||
        pending != widget.index) {
      return;
    }
    if ((external - widget.index).abs() > .001) return;
    setState(() {
      overridden = false;
      pending = null;
    });
  }

  void snap(int index, {double velocity = 0.0}) {
    approaching = false;
    final from = position.value.clamp(0.0, 3.0);
    final to = index.toDouble();
    pending = index;
    if (widget.reducedMotion ||
        MediaQuery.disableAnimationsOf(context) ||
        (from - to).abs() < .001) {
      springController.stop();
      position.value = to;
      liftController.value = 0;
      releaseOverride();
    } else {
      springController.animateWith(
        YingyuMotion.dockSimulation(
          from: from,
          to: to,
          velocity: velocity.clamp(-14.0, 14.0),
        ),
      );
    }
  }

  void reset() {
    revision++;
    pointer = null;
    springController.stop();
    liftController.stop();
    liftController.value = 0;
    held = false;
    approaching = false;
    overridden = false;
    pending = null;
    position.value = widget.index.toDouble();
    lastVelocity = 0;
    lastMoveAt = null;
    lastMovePage = null;
  }

  @override
  void didUpdateWidget(NavigationScrub oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.progress != widget.progress) {
      oldWidget.progress?.removeListener(externalProgress);
      widget.progress?.addListener(externalProgress);
    }
    if (oldWidget.progress != widget.progress ||
        oldWidget.itemWidth != widget.itemWidth) {
      reset();
    } else if (oldWidget.index != widget.index && pending != widget.index) {
      // Programmatic or semantic tap switch: animate symmetrically with spring.
      final reduce =
          widget.reducedMotion || MediaQuery.disableAnimationsOf(context);
      if (reduce) {
        reset();
      } else {
        final startPos = overridden
            ? position.value
            : oldWidget.index.toDouble();
        position.value = startPos;
        overridden = true;
        pending = widget.index;
        if (widget.activeOverlayIndicator != null ||
            widget.activeOverlayBuilder != null) {
          liftController.forward();
        }
        snap(widget.index);
      }
    }
    if (overridden &&
        !held &&
        !springController.isAnimating &&
        pending == widget.index &&
        (external - widget.index).abs() <= .001) {
      overridden = false;
      pending = null;
    }
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final next = MediaQuery.sizeOf(context);
    if ((screen != null && screen != next) ||
        MediaQuery.viewInsetsOf(context).bottom > 0 ||
        !(ModalRoute.of(context)?.isCurrent ?? true)) {
      reset();
    }
    screen = next;
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state != AppLifecycleState.resumed && (held || overridden)) {
      setState(reset);
    }
  }

  double pageAt(Offset local) =>
      (local.dx / widget.itemWidth - .5).clamp(0, 3).toDouble();

  void start(PointerDownEvent details) {
    if (pointer != null ||
        details.buttons != kPrimaryButton ||
        widget.itemWidth <= 0) {
      return;
    }
    pointer = details.pointer;
    revision++;
    springController.stop();
    final from = overridden ? position.value : external;
    final to = pageAt(details.localPosition);
    position.value = from;
    lastVelocity = 0;
    lastMoveAt = DateTime.now();
    lastMovePage = to;
    final reduce =
        widget.reducedMotion || MediaQuery.disableAnimationsOf(context);
    approaching = !reduce && (from - to).abs() > .001;
    setState(() {
      held = true;
      overridden = true;
      pending = null;
    });
    if (!reduce &&
        (widget.activeOverlayIndicator != null ||
            widget.activeOverlayBuilder != null)) {
      liftController.forward();
    }
    if (approaching) {
      springController.animateWith(
        YingyuMotion.dockSimulation(from: from, to: to, velocity: 0),
      );
    } else {
      position.value = to;
    }
  }

  void move(PointerMoveEvent details) {
    if (!held || details.pointer != pointer) return;
    final targetPage = pageAt(details.localPosition);
    final now = DateTime.now();
    if (lastMoveAt != null && lastMovePage != null) {
      final dt = now.difference(lastMoveAt!).inMicroseconds / 1000000.0;
      if (dt > 0.002) {
        final instant = (targetPage - lastMovePage!) / dt;
        lastVelocity = lastVelocity * 0.4 + instant * 0.6;
      }
    }
    lastMoveAt = now;
    lastMovePage = targetPage;
    if (approaching) {
      springController.stop();
      approaching = false;
    }
    position.value = targetPage;
  }

  void finish(PointerUpEvent details) {
    if (!held || details.pointer != pointer) return;
    pointer = null;
    final height = context.size?.height ?? 0;
    final valid =
        details.localPosition.dy >= -48 &&
        details.localPosition.dy <= height + 48;
    final target = valid ? pageAt(details.localPosition).round() : widget.index;
    final token = ++revision;
    final releaseVelocity = lastVelocity;
    lastVelocity = 0;
    setState(() => held = false);
    // Start retracting the refractive droplet immediately on finger-up so the
    // settled tab label becomes razor-sharp without waiting for spring micro-tail.
    if (liftController.value > 0) liftController.reverse();
    snap(target, velocity: releaseVelocity);
    if (valid && target != widget.index) widget.onChanged(target);
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || token != revision) return;
      if (overridden && pending != widget.index) snap(widget.index);
    });
  }

  void cancel() {
    if (!held) return;
    pointer = null;
    revision++;
    lastVelocity = 0;
    setState(() => held = false);
    liftController.reverse();
    snap(widget.index);
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    widget.progress?.removeListener(externalProgress);
    springController.dispose();
    liftController.dispose();
    position.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final listenable = overridden ? position : widget.progress ?? position;
    return Listener(
      behavior: HitTestBehavior.opaque,
      onPointerDown: start,
      onPointerMove: move,
      onPointerUp: finish,
      onPointerCancel: (event) {
        if (event.pointer == pointer) cancel();
      },
      child: RawGestureDetector(
        key: const Key('navigation-scrub-area'),
        behavior: HitTestBehavior.opaque,
        // Own physical presses immediately, so retained button recognizers cannot
        // dispatch a second tap on release. Their semantic/keyboard actions stay.
        gestures: {
          EagerGestureRecognizer:
              GestureRecognizerFactoryWithHandlers<EagerGestureRecognizer>(
                () => EagerGestureRecognizer(
                  allowedButtonsFilter: (buttons) => buttons == kPrimaryButton,
                ),
                (_) {},
              ),
        },
        child: Stack(
          clipBehavior:
              (widget.activeOverlayIndicator != null ||
                  widget.activeOverlayBuilder != null)
              ? Clip.none
              : Clip.hardEdge,
          children: [
            Positioned(
              left: 0,
              top: 0,
              bottom: 0,
              width: widget.itemWidth,
              child: AnimatedBuilder(
                animation: Listenable.merge([listenable, liftController]),
                child: widget.indicator,
                builder: (context, child) {
                  final page = listenable.value.clamp(0.0, 3.0);
                  final hasOverlay =
                      widget.activeOverlayIndicator != null ||
                      widget.activeOverlayBuilder != null;
                  // Paint a single rim where the moving and resting shapes overlap.
                  final showResting = !hasOverlay || overlayLift <= .005;
                  return Transform.translate(
                    offset: Offset(page * widget.itemWidth, 0),
                    child: Opacity(opacity: showResting ? 1 : 0, child: child),
                  );
                },
              ),
            ),
            if (widget.activeOverlayIndicator != null ||
                widget.activeOverlayBuilder != null)
              Positioned(
                left: 0,
                top: 0,
                bottom: 0,
                width: widget.itemWidth,
                child: IgnorePointer(
                  child: AnimatedBuilder(
                    animation: Listenable.merge([listenable, liftController]),
                    child: widget.activeOverlayIndicator,
                    builder: (context, child) {
                      final lift = overlayLift;
                      if (lift <= 0.005) return const SizedBox.shrink();
                      final page = listenable.value.clamp(0.0, 3.0);
                      // Only magnify while actively held/sliding; on release,
                      // settle scale gently to 1.0.
                      final magnify = held ? lift : lift * lift * 0.35;
                      final overlay = widget.activeOverlayBuilder != null
                          ? widget.activeOverlayBuilder!(context, page)
                          : child!;
                      return Transform.translate(
                        offset: Offset(page * widget.itemWidth, 0),
                        child: Transform.scale(
                          scaleX: 1.0 + 0.18 * magnify,
                          scaleY: 1.0 + 0.42 * magnify,
                          child: overlay,
                        ),
                      );
                    },
                  ),
                ),
              ),
            widget.child,
            if (widget.selectedChild != null)
              Positioned.fill(
                child: IgnorePointer(
                  child: ExcludeSemantics(
                    child: AnimatedBuilder(
                      animation: Listenable.merge([listenable, liftController]),
                      child: widget.selectedChild,
                      builder: (context, child) {
                        final page = listenable.value.clamp(0.0, 3.0);
                        final lift = overlayLift <= .005 ? 0.0 : overlayLift;
                        final magnify = held ? lift : lift * lift * 0.35;
                        final scaleX = 1.0 + 0.18 * magnify;
                        final scaleY = 1.0 + 0.42 * magnify;
                        return ClipRRect(
                          clipper: _SlidingPillClipper(
                            left: page * widget.itemWidth,
                            width: widget.itemWidth,
                            radius: widget.indicatorRadius,
                            scaleX: scaleX,
                            scaleY: scaleY,
                          ),
                          child: child,
                        );
                      },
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

class _SlidingPillClipper extends CustomClipper<RRect> {
  const _SlidingPillClipper({
    required this.left,
    required this.width,
    required this.radius,
    this.scaleX = 1.0,
    this.scaleY = 1.0,
  });

  final double left;
  final double width;
  final double radius;
  final double scaleX;
  final double scaleY;

  @override
  RRect getClip(Size size) {
    final cx = left + width * 0.5;
    final cy = size.height * 0.5;
    final w = width * scaleX;
    final h = size.height * scaleY;
    final rect = Rect.fromCenter(center: Offset(cx, cy), width: w, height: h);
    return RRect.fromRectAndRadius(
      rect,
      Radius.elliptical(radius * scaleX, radius * scaleY),
    );
  }

  @override
  bool shouldReclip(_SlidingPillClipper old) =>
      left != old.left ||
      width != old.width ||
      radius != old.radius ||
      scaleX != old.scaleX ||
      scaleY != old.scaleY;
}
