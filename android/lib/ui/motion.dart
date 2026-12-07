import 'package:flutter/physics.dart';
import 'package:flutter/widgets.dart';

/// Unified physics-based motion tokens and symmetric directional transitions
/// for Android (inspired by Motion & Anime.js spring models).
///
/// Guarantees bidirectional symmetry: navigating from A -> B and B -> A always
/// produces identical spring feel without dropped return animations.
abstract final class YingyuMotion {
  /// Crisp under-damped spring for bottom dock droplets and tab indicators.
  static const SpringDescription dockSpring = SpringDescription(
    mass: 1.0,
    stiffness: 420.0,
    damping: 33.0,
  );

  /// Smooth spring for settings category switches and overlay panels.
  static const SpringDescription panelSpring = SpringDescription(
    mass: 1.0,
    stiffness: 340.0,
    damping: 30.0,
  );

  static SpringSimulation dockSimulation({
    required double from,
    required double to,
    double velocity = 0.0,
  }) => SpringSimulation(
    dockSpring,
    from,
    to,
    velocity,
    tolerance: const Tolerance(distance: 0.004, velocity: 0.04),
    snapToEnd: true,
  );

  /// Bidirectional symmetric vertical/horizontal switch transition.
  /// [direction] >= 0 slides gently forward; < 0 mirrors in the exact opposite
  /// direction so top->bottom and bottom->top always animate symmetrically.
  static Widget directionalSwitcher({
    required Widget child,
    required int direction,
    required bool reducedMotion,
    Axis axis = Axis.vertical,
  }) {
    if (reducedMotion) return child;
    final sign = direction >= 0 ? 1.0 : -1.0;
    return AnimatedSwitcher(
      duration: const Duration(milliseconds: 220),
      reverseDuration: const Duration(milliseconds: 180),
      switchInCurve: Curves.easeOutCubic,
      switchOutCurve: Curves.easeInCubic,
      layoutBuilder: (currentChild, previousChildren) => Stack(
        alignment: Alignment.topCenter,
        children: [...previousChildren, ?currentChild],
      ),
      transitionBuilder: (widget, animation) {
        final isIncoming = widget.key == child.key;
        final offsetDelta = isIncoming ? sign * 0.035 : -sign * 0.025;
        final begin = axis == Axis.vertical
            ? Offset(0, offsetDelta)
            : Offset(offsetDelta, 0);
        final slide = Tween<Offset>(
          begin: begin,
          end: Offset.zero,
        ).animate(animation);
        return FadeTransition(
          opacity: animation,
          child: SlideTransition(position: slide, child: widget),
        );
      },
      child: child,
    );
  }
}
