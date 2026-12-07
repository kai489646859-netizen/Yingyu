import '../core/models.dart';
import '../core/personal_library.dart';
import 'playback_adjustments.dart';

enum SkipPart { intro, credits }

final _introChapterPattern = RegExp(
  r'(^|[\s\-_:：\[\(（【])(op|op\s*\d*|opening|intro|introduction|title\s*sequence|片头|片頭|主题曲|主題曲)($|[\s\-_:：\]\)）】])',
  caseSensitive: false,
);
final _creditsChapterPattern = RegExp(
  r'(^|[\s\-_:：\[\(（【])(ed|ed\s*\d*|ending|outro|credits|end\s*credits|closing|片尾|演职员|演職員|职员表)($|[\s\-_:：\]\)）】])',
  caseSensitive: false,
);

/// Automatically derives a fallback [SkipRule] from Emby `Chapters` markers
/// (`MarkerType`: `IntroStart` / `IntroEnd` / `CreditsStart`) or container
/// chapter titles (`OP`, `Opening`, `Intro`, `片头`, `ED`, `Ending`, `Credits`,
/// `片尾`). Never overrides a user's manually saved rule.
SkipRule? detectAutoSkipRule({
  required MediaItem item,
  required List<PlaybackChapter> chapters,
  required Duration duration,
}) {
  if (duration < const Duration(minutes: 3)) return null;

  Duration? introStart;
  Duration? introEnd;
  Duration? creditsStart;

  // 1. Prefer explicit Emby MarkerType / Chapters metadata when present.
  final embyChapters = objects(item.data['Chapters']);
  if (embyChapters.isNotEmpty) {
    final parsed = <({String name, String marker, Duration start})>[];
    for (final row in embyChapters) {
      final ticks = integer(row['StartPositionTicks']);
      if (ticks < 0) continue;
      parsed.add((
        name: '${row['Name'] ?? ''}'.trim(),
        marker: '${row['MarkerType'] ?? ''}'.trim().toLowerCase(),
        start: Duration(microseconds: ticks ~/ 10),
      ));
    }
    parsed.sort((a, b) => a.start.compareTo(b.start));

    for (var i = 0; i < parsed.length; i++) {
      final entry = parsed[i];
      if (entry.marker == 'introstart' && introStart == null) {
        introStart = entry.start;
      } else if (entry.marker == 'introend' &&
          introStart != null &&
          introEnd == null &&
          entry.start > introStart) {
        introEnd = entry.start;
      } else if (entry.marker == 'creditsstart' && creditsStart == null) {
        creditsStart = entry.start;
      }
    }

    if (introStart != null && introEnd == null) {
      final next = parsed.where((e) => e.start > introStart!).firstOrNull;
      if (next != null) introEnd = next.start;
    }

    // Fallback to Emby chapter titles if MarkerType was not set.
    if (introStart == null || creditsStart == null) {
      for (var i = 0; i < parsed.length; i++) {
        final entry = parsed[i];
        if (introStart == null &&
            entry.start <= const Duration(minutes: 10) &&
            _introChapterPattern.hasMatch(entry.name)) {
          final nextStart = i + 1 < parsed.length
              ? parsed[i + 1].start
              : entry.start + const Duration(seconds: 90);
          introStart = entry.start;
          introEnd = nextStart;
        }
        if (creditsStart == null &&
            entry.start >= duration - const Duration(minutes: 10) &&
            entry.start > duration * 0.55 &&
            _creditsChapterPattern.hasMatch(entry.name)) {
          creditsStart = entry.start;
        }
      }
    }
  }

  // 2. Fallback to live demuxer chapters (MKV/MP4/Blu-ray) for missing parts.
  if ((introStart == null || creditsStart == null) && chapters.isNotEmpty) {
    final sorted = List<PlaybackChapter>.of(chapters)
      ..sort((a, b) => a.start.compareTo(b.start));
    for (var i = 0; i < sorted.length; i++) {
      final ch = sorted[i];
      if (introStart == null &&
          ch.start <= const Duration(minutes: 10) &&
          _introChapterPattern.hasMatch(ch.title)) {
        final nextStart = i + 1 < sorted.length
            ? sorted[i + 1].start
            : ch.start + const Duration(seconds: 90);
        introStart = ch.start;
        introEnd = nextStart;
      }
      if (creditsStart == null &&
          ch.start >= duration - const Duration(minutes: 10) &&
          ch.start > duration * 0.55 &&
          _creditsChapterPattern.hasMatch(ch.title)) {
        creditsStart = ch.start;
      }
    }
  }

  IntroRange? intro;
  if (introStart != null && introEnd != null) {
    final len = introEnd - introStart;
    if (introStart <= const Duration(minutes: 10) &&
        len >= const Duration(seconds: 5) &&
        len <= const Duration(minutes: 10) &&
        introEnd < duration) {
      intro = IntroRange(introStart, introEnd);
    }
  }

  Duration? creditsRemaining;
  if (creditsStart != null &&
      creditsStart > duration * 0.55 &&
      creditsStart < duration - const Duration(seconds: 5)) {
    final rem = duration - creditsStart;
    if (rem <= const Duration(minutes: 10)) {
      creditsRemaining = rem;
    }
  }

  if (intro != null &&
      creditsRemaining != null &&
      intro.end > duration - creditsRemaining) {
    creditsRemaining = null;
  }

  if (intro == null && creditsRemaining == null) return null;
  return SkipRule(
    enabled: true,
    intro: intro,
    creditsRemaining: creditsRemaining,
    autoIntro: intro != null,
    autoCredits: creditsRemaining != null,
  );
}

/// Leave a small amount of decodable media so MPV crosses the real EOF.
Duration creditsSeekPosition(Duration current, Duration end) {
  if (current >= end) return end;
  final remaining = end - current;
  const preroll = Duration(milliseconds: 750);
  final half = remaining ~/ 2;
  return end - (half < preroll ? half : preroll);
}

class SkipTarget {
  const SkipTarget(this.part, this.position);
  final SkipPart part;
  final Duration position;
}

/// A visible opportunity to keep watching before an automatic skip. The UI
/// pauses its one-second timer while playback is paused or buffering.
class SkipCountdown {
  SkipCountdown(this.target);
  final SkipTarget target;
  int remaining = 3;

  bool tick({required bool allowed}) {
    if (!allowed || remaining == 0) return false;
    remaining--;
    return remaining == 0;
  }
}

/// One automatic attempt per part and playback session. Neither a failed seek
/// nor dragging back re-arms it. Manual buttons remain available in the range.
class SkipPolicy {
  final Set<SkipPart> _attempted = {};

  void consume(SkipPart part) => _attempted.add(part);

  void suppressCurrent(SkipRule? rule, Duration position, Duration duration) {
    if (rule?.introContains(position, duration) == true) {
      consume(SkipPart.intro);
    }
    if (rule?.creditsContains(position, duration) == true) {
      consume(SkipPart.credits);
    }
  }

  SkipTarget? automatic({
    required SkipRule? rule,
    required Duration position,
    required Duration duration,
    required bool allowed,
    required bool seeking,
  }) {
    // Seeking is a user intent boundary even when its command is still pending.
    if (seeking) suppressCurrent(rule, position, duration);
    if (!allowed || seeking || rule == null) return null;
    if (rule.autoIntro &&
        !_attempted.contains(SkipPart.intro) &&
        rule.introContains(position, duration)) {
      consume(SkipPart.intro);
      return SkipTarget(SkipPart.intro, rule.intro!.end);
    }
    if (rule.autoCredits &&
        !_attempted.contains(SkipPart.credits) &&
        rule.creditsContains(position, duration)) {
      consume(SkipPart.credits);
      return SkipTarget(SkipPart.credits, duration);
    }
    return null;
  }
}
