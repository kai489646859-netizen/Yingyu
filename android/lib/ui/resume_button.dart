import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'style.dart';

/// A separate hit target: surrounding artwork opens details, only this plays.
class ResumePlayButton extends StatelessWidget {
  const ResumePlayButton({
    super.key,
    required this.id,
    required this.onPressed,
  });
  final String id;
  final VoidCallback onPressed;
  @override
  Widget build(BuildContext context) {
    final contrast = Theme.of(context).brightness == Brightness.light
        ? const GlassBackdropContrast(light: false, mixed: true)
        : null;
    return Center(
      child: Semantics(
        label: '继续播放',
        button: true,
        child: CupertinoButton(
          key: ValueKey('resume-play-$id'),
          padding: EdgeInsets.zero,
          minimumSize: const Size(48, 48),
          onPressed: onPressed,
          child: LiquidGlassButtonSurface(
            circular: true,
            radius: 22,
            tone: LiquidGlassButtonTone.floating,
            blur: false,
            backdropContrast: contrast,
            child: SizedBox(
              width: 44,
              height: 44,
              child: Icon(
                CupertinoIcons.play_fill,
                size: phoneValue(context, 18, 20),
                color: contrast?.foreground(context) ?? Colors.white,
              ),
            ),
          ),
        ),
      ),
    );
  }
}
