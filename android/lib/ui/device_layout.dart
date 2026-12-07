import 'package:flutter/widgets.dart';

/// Use the complete display, never a sheet, keyboard or split-screen window.
/// Unknown dimensions conservatively retain the existing tablet presentation.
bool phoneDisplay(Size physicalSize, double pixelRatio) {
  final shortest = _displayShortestSide(physicalSize, pixelRatio);
  return shortest != null && shortest < 600;
}

double? _displayShortestSide(Size physicalSize, double pixelRatio) {
  if (!pixelRatio.isFinite ||
      pixelRatio <= 0 ||
      !physicalSize.width.isFinite ||
      !physicalSize.height.isFinite ||
      physicalSize.shortestSide <= 0) {
    return null;
  }
  return physicalSize.shortestSide / pixelRatio;
}

bool phoneLayout(BuildContext context) {
  // Subscribe to metrics changes without classifying by the window bounds.
  MediaQuery.sizeOf(context);
  final display = View.maybeOf(context)?.display;
  return display != null &&
      phoneDisplay(display.size, display.devicePixelRatio);
}

bool tabletLayout(BuildContext context) {
  MediaQuery.sizeOf(context);
  final display = View.maybeOf(context)?.display;
  if (display == null) return false;
  final shortest = _displayShortestSide(display.size, display.devicePixelRatio);
  return shortest != null && shortest.isFinite && shortest >= 600;
}

double phoneValue(BuildContext context, double phone, double tablet) =>
    phoneLayout(context) ? phone : tablet;

double shelfPosterWidth(BuildContext context) {
  final size = MediaQuery.sizeOf(context);
  if (phoneLayout(context)) {
    return ((size.width - 56) / (size.width > size.height ? 5.6 : 3.3)).clamp(
      76.0,
      144.0,
    );
  }
  return ((size.width - 64) / (size.width > size.height ? 8.6 : 5.6)).clamp(
    120.0,
    138.0,
  );
}

double mediaListPosterHeight(BuildContext context) =>
    phoneValue(context, 112, 140);

double resumeArtworkWidth(BuildContext context) {
  final size = MediaQuery.sizeOf(context);
  return phoneLayout(context)
      ? ((size.width - 32) * .70).clamp(176.0, 280.0)
      : ((size.width - 64) / (size.width > size.height ? 4.4 : 3.0)).clamp(
          220.0,
          320.0,
        );
}
