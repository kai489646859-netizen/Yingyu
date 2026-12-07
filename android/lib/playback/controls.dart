import 'dart:math' as math;
// Controls forward to PlaybackSession; layout never owns playback state.
import 'danmaku_icons.dart';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import '../core/models.dart';
import '../ui/style.dart';
import 'player_status.dart';
import 'episode_number.dart';

String clockText(Duration d) =>
    '${d.inHours > 0 ? '${d.inHours}:' : ''}'
    '${d.inMinutes.remainder(60).toString().padLeft(2, '0')}:'
    '${d.inSeconds.remainder(60).toString().padLeft(2, '0')}';

String playbackRateText(double rate) =>
    '${rate.toStringAsFixed((rate * 10).round() == rate * 10 ? 1 : 2)}×';

String playbackTitle(MediaItem item) {
  if (item.type != 'Episode') return item.title;
  final series = item.data['SeriesName']?.toString().trim() ?? '';
  var episodeName = item.title.trim();
  final index = playbackEpisodeNumber(item);
  if (index > 0) {
    // Only strip an ordinal that agrees with the structured episode identity.
    // Keep a genuine name (including any text following the ordinal).
    final ordinal = RegExp(
      r'^第\s*0*' + RegExp.escape('$index') + r'\s*集(?:\s*[·:：\-—]\s*|\s+|$)',
    ).firstMatch(episodeName);
    if (ordinal != null) {
      episodeName = episodeName.substring(ordinal.end).trim();
    }
  }
  return [
    if (series.isNotEmpty) series,
    if (item.data['ParentIndexNumber'] != null)
      '第 ${item.data['ParentIndexNumber']} 季',
    if (index > 0) '第 $index 集',
    if (episodeName.isNotEmpty) episodeName,
  ].join(' · ');
}

class PlayerChrome extends StatelessWidget {
  const PlayerChrome({
    super.key,
    required this.title,
    required this.visible,
    required this.ready,
    required this.playing,
    required this.position,
    required this.duration,
    required this.onBack,
    required this.onToggle,
    required this.onSeekBack,
    required this.onSeekForward,
    required this.onMenu,
    required this.onScrubStart,
    required this.onScrub,
    required this.onScrubEnd,
    this.warning,
    this.accountLabel,
    this.onPrevious,
    this.onNext,
    this.onInfo,
    this.onAudio,
    this.onSubtitles,
    this.onEpisodes,
    this.onRate,
    this.onQuality,
    this.onFit,
    this.filled = false,
    this.episode = false,
    this.speed = 1,
    this.menuAnchors = const {},
    this.status,
    this.statusController,
    this.locked = false,
    this.unlockVisible = false,
    this.onLock,
    this.onScreenshot,
    this.onPip,
    this.onDanmakuSettings,
    this.onDanmakuFeatured,
    this.danmakuFeatured = false,
  });
  final VoidCallback? onPrevious, onNext, onInfo, onAudio, onSubtitles, onRate;
  final VoidCallback? onEpisodes, onQuality, onFit, onLock, onScreenshot, onPip;
  final bool filled, episode, locked, unlockVisible;
  final bool danmakuFeatured;
  final VoidCallback? onDanmakuSettings, onDanmakuFeatured;
  final double speed;
  final Map<String, GlobalKey> menuAnchors;
  final PlayerStatusData? status;
  final PlayerStatusController? statusController;
  final String title;
  final bool visible, ready, playing;
  final Duration position, duration;
  final VoidCallback? onBack;
  final VoidCallback onToggle, onSeekBack, onSeekForward, onMenu, onScrubStart;
  final ValueChanged<double> onScrub, onScrubEnd;
  final String? warning, accountLabel;
  Widget anchored(String name, Widget child) =>
      KeyedSubtree(key: menuAnchors[name], child: child);

  @override
  Widget build(BuildContext context) {
    final safe = MediaQuery.paddingOf(context);
    final glass = liquidGlassOf(context);
    final compact = !wideLayout(context);
    final slider = _SeekTimelineWithBubble(
      position: position,
      duration: duration,
      onScrubStart: onScrubStart,
      onScrub: onScrub,
      onScrubEnd: onScrubEnd,
    );
    Widget time(Duration value, {bool muted = false}) => Text(
      clockText(value),
      style: TextStyle(
        color: muted ? Colors.white.withValues(alpha: .78) : Colors.white,
        fontSize: compact ? 11.5 : 13,
        fontWeight: muted ? FontWeight.w500 : FontWeight.w600,
        fontFeatures: const [FontFeature.tabularFigures()],
        shadows: const [
          Shadow(color: Colors.black54, blurRadius: 3, offset: Offset(0, 1)),
        ],
      ),
    );
    final transport = Row(
      key: const Key('player-transport-group'),
      mainAxisSize: MainAxisSize.min,
      children: [
        if (episode)
          playerButton(
            CupertinoIcons.backward_end_fill,
            '上一集',
            onPrevious,
            size: 20,
          ),
        playerButton(
          CupertinoIcons.gobackward_10,
          '快退 10 秒',
          onSeekBack,
          size: 26,
        ),
        Padding(
          padding: EdgeInsets.symmetric(horizontal: compact ? 6 : 12),
          child: playerButton(
            playing ? Icons.pause_rounded : Icons.play_arrow_rounded,
            playing ? '暂停' : '播放',
            onToggle,
            size: 32,
            primary: true,
          ),
        ),
        playerButton(
          CupertinoIcons.goforward_10,
          '快进 10 秒',
          onSeekForward,
          size: 26,
        ),
        if (episode)
          playerButton(
            CupertinoIcons.forward_end_fill,
            '下一集',
            onNext,
            size: 20,
          ),
      ],
    );
    final rate = onRate == null
        ? const SizedBox(width: 50, height: 44)
        : anchored(
            'rate',
            Tooltip(
              message: '播放速度',
              child: CupertinoButton(
                padding: const EdgeInsets.symmetric(horizontal: 10),
                minimumSize: const Size(50, 44),
                onPressed: onRate,
                child: Text(
                  playbackRateText(speed),
                  style: TextStyle(
                    color: Colors.white,
                    fontSize: 14,
                    fontWeight: (speed - 1).abs() > 0.01
                        ? FontWeight.w700
                        : FontWeight.w600,
                    fontFeatures: const [FontFeature.tabularFigures()],
                  ),
                ),
              ),
            ),
          );
    Widget groupedToolButton(
      IconData icon,
      String label,
      VoidCallback? action, {
      double size = 22,
    }) => Tooltip(
      message: label,
      child: CupertinoButton(
        padding: EdgeInsets.zero,
        minimumSize: const Size(42, 44),
        onPressed: action,
        child: Icon(
          icon,
          size: size,
          color: action == null ? Colors.white38 : Colors.white,
          shadows: const [
            Shadow(color: Colors.black45, blurRadius: 3, offset: Offset(0, 1)),
          ],
        ),
      ),
    );
    final tools = _PlayerGlassCapsule(
      padding: const EdgeInsets.symmetric(horizontal: 4),
      child: Row(
        key: const Key('player-tools-group'),
        mainAxisSize: MainAxisSize.min,
        children: [
          rate,
          anchored(
            'audio',
            groupedToolButton(CupertinoIcons.waveform, '音频', onAudio, size: 22),
          ),
          anchored(
            'subtitles',
            groupedToolButton(
              Icons.subtitles_outlined,
              '字幕',
              onSubtitles,
              size: 22,
            ),
          ),
          if (episode && onEpisodes != null)
            anchored(
              'episodes',
              groupedToolButton(
                CupertinoIcons.list_bullet,
                '选集',
                onEpisodes,
                size: 22,
              ),
            ),
          anchored(
            'root',
            groupedToolButton(Icons.more_horiz, '播放器菜单', onMenu, size: 23),
          ),
        ],
      ),
    );
    Widget danmakuButton(
      String label,
      Widget icon,
      VoidCallback? action, {
      bool? toggled,
    }) => Semantics(
      label: label,
      toggled: toggled,
      child: IconButton(
        tooltip: label,
        onPressed: action,
        icon: icon,
        padding: EdgeInsets.zero,
        constraints: const BoxConstraints.tightFor(width: 42, height: 44),
      ),
    );
    final danmakuTools = onDanmakuSettings == null
        ? null
        : Padding(
            padding: const EdgeInsets.symmetric(horizontal: 4),
            child: Row(
              key: const Key('player-danmaku-tools'),
              mainAxisSize: MainAxisSize.min,
              children: [
                danmakuButton(
                  danmakuFeatured ? '精选弹幕：开' : '精选弹幕：关',
                  DanmakuToolbarIcon(featured: true, selected: danmakuFeatured),
                  onDanmakuFeatured,
                  toggled: danmakuFeatured,
                ),
                anchored(
                  'danmaku',
                  danmakuButton(
                    '弹幕设置',
                    const DanmakuToolbarIcon(),
                    onDanmakuSettings,
                  ),
                ),
              ],
            ),
          );
    final lockVisible = visible || (locked && unlockVisible);
    Widget sideAction({
      required bool right,
      required bool shown,
      required Key key,
      required IconData icon,
      required String label,
      required VoidCallback? action,
    }) => Align(
      alignment: right ? Alignment.centerRight : Alignment.centerLeft,
      child: Padding(
        padding: right
            ? EdgeInsets.only(right: 16 + safe.right)
            : EdgeInsets.only(left: 16 + safe.left),
        child: IgnorePointer(
          ignoring: !shown,
          child: ExcludeSemantics(
            excluding: !shown,
            child: AnimatedOpacity(
              opacity: shown ? 1 : 0,
              duration: const Duration(milliseconds: 150),
              child: KeyedSubtree(
                key: key,
                child: playerButton(icon, label, action, size: 26),
              ),
            ),
          ),
        ),
      ),
    );

    return Stack(
      children: [
        IgnorePointer(
          ignoring: !visible,
          child: AnimatedOpacity(
            opacity: visible ? 1 : 0,
            duration: const Duration(milliseconds: 150),
            child: Stack(
              children: [
                Positioned(
                  top: glass ? safe.top + 8 : 0,
                  left: glass ? safe.left + 12 : 0,
                  right: glass ? safe.right + 12 : 0,
                  child: AppGlassSurface(
                    key: const Key('player-top-glass'),
                    radius: glass ? 22 : 0,
                    overVideo: true,
                    child: Container(
                      decoration: liquidGlassOf(context)
                          ? null
                          : const BoxDecoration(
                              gradient: LinearGradient(
                                begin: Alignment.topCenter,
                                end: Alignment.bottomCenter,
                                colors: [
                                  Color(0xD9000000),
                                  Color(0x68000000),
                                  Colors.transparent,
                                ],
                                stops: [0, .48, 1],
                              ),
                            ),
                      padding: EdgeInsets.fromLTRB(
                        glass ? 10 : 16 + safe.left,
                        glass ? 6 : 10 + safe.top,
                        glass ? 10 : 16 + safe.right,
                        glass ? 6 : 24,
                      ),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          if (statusController != null)
                            ListenableBuilder(
                              listenable: statusController!,
                              builder: (context, _) => PlayerStatusBar(
                                data: statusController!.value,
                              ),
                            )
                          else if (status != null)
                            PlayerStatusBar(data: status!),
                          Row(
                            children: [
                              playerButton(
                                CupertinoIcons.chevron_back,
                                '退出播放',
                                onBack,
                                size: 22,
                              ),
                              const SizedBox(width: 6),
                              anchored(
                                'info',
                                playerButton(
                                  CupertinoIcons.exclamationmark_circle,
                                  '影片与播放信息',
                                  onInfo,
                                  size: 21,
                                ),
                              ),
                              const SizedBox(width: 10),
                              Expanded(
                                child: Column(
                                  crossAxisAlignment: CrossAxisAlignment.start,
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    Text(
                                      playing ? '正在播放 · $title' : title,
                                      maxLines: 1,
                                      overflow: TextOverflow.ellipsis,
                                      style: TextStyle(
                                        color: Colors.white,
                                        fontSize: phoneValue(context, 14, 16),
                                        fontWeight: FontWeight.w500,
                                      ),
                                    ),
                                    if (accountLabel != null)
                                      Text(
                                        accountLabel!,
                                        key: const Key('player-account-label'),
                                        maxLines: 1,
                                        overflow: TextOverflow.ellipsis,
                                        style: const TextStyle(
                                          color: Colors.white60,
                                          fontSize: 10,
                                        ),
                                      ),
                                  ],
                                ),
                              ),
                              if (onPip != null) ...[
                                const SizedBox(width: 6),
                                KeyedSubtree(
                                  key: const Key('player-pip-button'),
                                  child: playerButton(
                                    Icons.picture_in_picture_alt_rounded,
                                    '画中画',
                                    onPip,
                                    size: 21,
                                  ),
                                ),
                              ],
                            ],
                          ),
                        ],
                      ),
                    ),
                  ),
                ),
                if (ready &&
                    (onFit != null || (!locked && onScreenshot != null)))
                  Align(
                    alignment: Alignment.centerLeft,
                    child: Padding(
                      padding: EdgeInsets.only(left: 16 + safe.left),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          if (onFit != null)
                            anchored(
                              'fit',
                              playerButton(
                                filled
                                    ? CupertinoIcons
                                          .arrow_down_right_arrow_up_left
                                    : CupertinoIcons
                                          .arrow_up_left_arrow_down_right,
                                '画面比例',
                                onFit,
                                size: 22,
                              ),
                            ),
                          if (onFit != null && !locked && onScreenshot != null)
                            const SizedBox(height: 12),
                          if (!locked && onScreenshot != null)
                            KeyedSubtree(
                              key: const Key('player-screenshot'),
                              child: playerButton(
                                Icons.camera_alt_outlined,
                                '截取当前画面',
                                onScreenshot,
                                size: 22,
                              ),
                            ),
                        ],
                      ),
                    ),
                  ),
                if (ready)
                  Positioned(
                    left: glass ? safe.left + 12 : 0,
                    right: glass ? safe.right + 12 : 0,
                    bottom: glass ? safe.bottom + 8 : 0,
                    child: AppGlassSurface(
                      key: const Key('player-bottom-glass'),
                      radius: glass ? 24 : 0,
                      overVideo: true,
                      child: Container(
                        decoration: liquidGlassOf(context)
                            ? null
                            : const BoxDecoration(
                                gradient: LinearGradient(
                                  begin: Alignment.topCenter,
                                  end: Alignment.bottomCenter,
                                  colors: [
                                    Colors.transparent,
                                    Color(0x75000000),
                                    Color(0xE6000000),
                                  ],
                                  stops: [0, .42, 1],
                                ),
                              ),
                        padding: EdgeInsets.fromLTRB(
                          glass ? 10 : 16 + safe.left,
                          glass ? 8 : 20,
                          glass ? 10 : 16 + safe.right,
                          glass ? 8 : 8 + safe.bottom,
                        ),
                        child: Column(
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            if (warning != null)
                              Padding(
                                padding: const EdgeInsets.only(bottom: 8),
                                child: Text(
                                  warning!,
                                  style: const TextStyle(
                                    color: Colors.orange,
                                    fontSize: 12,
                                  ),
                                ),
                              ),
                            Padding(
                              padding: EdgeInsets.fromLTRB(
                                4,
                                phoneValue(context, 4, 2),
                                4,
                                phoneValue(context, 2, 4),
                              ),
                              child: Row(
                                children: [
                                  time(position),
                                  Expanded(
                                    child: SizedBox(
                                      height: phoneValue(context, 24, 28),
                                      child: slider,
                                    ),
                                  ),
                                  time(duration, muted: true),
                                ],
                              ),
                            ),
                            LayoutBuilder(
                              builder: (context, bounds) {
                                // Keep 44 dp targets. A narrow phone gets a second row.
                                final ratePainter = TextPainter(
                                  text: TextSpan(
                                    text: playbackRateText(speed),
                                    style: DefaultTextStyle.of(
                                      context,
                                    ).style.copyWith(fontSize: 14),
                                  ),
                                  textDirection: Directionality.of(context),
                                  textScaler: MediaQuery.textScalerOf(context),
                                )..layout();
                                final rateWidth = (ratePainter.width + 20)
                                    .clamp(50.0, double.infinity);
                                ratePainter.dispose();
                                final toolsWidth =
                                    rateWidth +
                                    10 +
                                    (3 +
                                            (episode && onEpisodes != null
                                                ? 1
                                                : 0)) *
                                        42;
                                final danmakuWidth = danmakuTools == null
                                    ? 0.0
                                    : 94.0;
                                final transportWidth =
                                    (episode ? 4 : 2) * 44 +
                                    52 +
                                    (compact ? 12 : 24);
                                final needed =
                                    transportWidth +
                                    2 * math.max(toolsWidth, danmakuWidth) +
                                    16;
                                if (bounds.maxWidth < needed) {
                                  final alongside =
                                      danmakuTools != null &&
                                      bounds.maxWidth >=
                                          danmakuWidth + toolsWidth + 8;
                                  return Column(
                                    children: [
                                      if (danmakuTools != null && !alongside)
                                        Align(
                                          alignment: Alignment.centerLeft,
                                          child: danmakuTools,
                                        ),
                                      transport,
                                      const SizedBox(height: 6),
                                      Row(
                                        mainAxisAlignment:
                                            MainAxisAlignment.end,
                                        children: [
                                          if (alongside) ...[
                                            danmakuTools,
                                            const Spacer(),
                                          ],
                                          tools,
                                        ],
                                      ),
                                    ],
                                  );
                                }
                                return SizedBox(
                                  height: 54,
                                  child: Stack(
                                    alignment: Alignment.center,
                                    children: [
                                      transport,
                                      if (danmakuTools != null)
                                        Align(
                                          alignment: Alignment.centerLeft,
                                          child: danmakuTools,
                                        ),
                                      Align(
                                        alignment: Alignment.centerRight,
                                        child: tools,
                                      ),
                                    ],
                                  ),
                                );
                              },
                            ),
                          ],
                        ),
                      ),
                    ),
                  ),
              ],
            ),
          ),
        ),
        if (onLock != null)
          sideAction(
            right: true,
            shown: lockVisible,
            key: const Key('player-screen-lock'),
            icon: locked ? Icons.lock_outline : Icons.lock_open_outlined,
            label: locked ? '解锁屏幕' : '锁定屏幕',
            action: onLock,
          ),
      ],
    );
  }
}

/// Equal thickness on both sides of the handle, without a gap or endpoint dot.
class PlaybackTimelineTrack extends RoundedRectSliderTrackShape {
  const PlaybackTimelineTrack();
  @override
  void paint(
    PaintingContext context,
    Offset offset, {
    required RenderBox parentBox,
    required SliderThemeData sliderTheme,
    required Animation<double> enableAnimation,
    required TextDirection textDirection,
    required Offset thumbCenter,
    Offset? secondaryOffset,
    bool isDiscrete = false,
    bool isEnabled = false,
    double additionalActiveTrackHeight = 0,
  }) => super.paint(
    context,
    offset,
    parentBox: parentBox,
    sliderTheme: sliderTheme,
    enableAnimation: enableAnimation,
    textDirection: textDirection,
    thumbCenter: thumbCenter,
    secondaryOffset: secondaryOffset,
    isDiscrete: isDiscrete,
    isEnabled: isEnabled,
    additionalActiveTrackHeight: 0,
  );
}

Widget playerTextButton(String label, VoidCallback? onPressed) => Tooltip(
  message: label,
  child: CupertinoButton(
    padding: const EdgeInsets.symmetric(horizontal: 8),
    minimumSize: const Size(56, 44),
    onPressed: onPressed,
    child: Text(
      label,
      style: TextStyle(
        fontSize: 14,
        color: onPressed == null ? Colors.white30 : Colors.white,
      ),
    ),
  ),
);

class _PlayerGlassCapsule extends StatelessWidget {
  const _PlayerGlassCapsule({
    required this.child,
    this.padding = EdgeInsets.zero,
  });

  final Widget child;
  final EdgeInsetsGeometry padding;

  @override
  Widget build(BuildContext context) {
    final highContrast = MediaQuery.highContrastOf(context);
    return DecoratedBox(
      decoration: BoxDecoration(
        color: highContrast ? const Color(0xE60B0E14) : const Color(0x7215191E),
        borderRadius: BorderRadius.circular(22),
        border: Border.all(
          color: highContrast
              ? Colors.white
              : Colors.white.withValues(alpha: .22),
          width: highContrast ? 1.2 : 0.9,
        ),
        boxShadow: highContrast
            ? null
            : [
                BoxShadow(
                  color: Colors.black.withValues(alpha: .24),
                  blurRadius: 12,
                  offset: const Offset(0, 4),
                ),
              ],
      ),
      child: Padding(padding: padding, child: child),
    );
  }
}

Widget playerButton(
  IconData icon,
  String label,
  VoidCallback? onPressed, {
  double size = 26,
  Color? color,
  bool primary = false,
}) => Builder(
  builder: (context) {
    final diameter = primary ? 52.0 : 44.0;
    final fg = onPressed == null
        ? Colors.white.withValues(alpha: .36)
        : (color ?? Colors.white);
    return Tooltip(
      message: label,
      child: CupertinoButton(
        padding: EdgeInsets.zero,
        minimumSize: Size(diameter, diameter),
        onPressed: onPressed,
        child: SizedBox.square(
          dimension: diameter,
          child: GlassControlSkin(
            radius: diameter / 2,
            circular: true,
            tone: LiquidGlassButtonTone.overVideo,
            child: Center(
              child: Icon(
                icon,
                size: size,
                color: fg,
                shadows: const [
                  Shadow(
                    color: Colors.black45,
                    blurRadius: 4,
                    offset: Offset(0, 1),
                  ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
  },
);

/// Seekbar with a crisp floating time bubble directly above the dragged thumb
/// (showing target time + relative offset, clamped to viewport edges).
class _SeekTimelineWithBubble extends StatefulWidget {
  const _SeekTimelineWithBubble({
    required this.position,
    required this.duration,
    required this.onScrubStart,
    required this.onScrub,
    required this.onScrubEnd,
  });

  final Duration position;
  final Duration duration;
  final VoidCallback onScrubStart;
  final ValueChanged<double> onScrub;
  final ValueChanged<double> onScrubEnd;

  @override
  State<_SeekTimelineWithBubble> createState() =>
      _SeekTimelineWithBubbleState();
}

class _SeekTimelineWithBubbleState extends State<_SeekTimelineWithBubble> {
  bool _scrubbing = false;
  double _startMs = 0;
  double _scrubMs = 0;

  static String _deltaText(double deltaMs) {
    final totalSeconds = (deltaMs / 1000).round();
    if (totalSeconds == 0) return '';
    final sign = totalSeconds > 0 ? '+' : '-';
    final abs = Duration(seconds: totalSeconds.abs());
    return '$sign${clockText(abs)}';
  }

  @override
  Widget build(BuildContext context) {
    final hasDuration = widget.duration.inMilliseconds > 0;
    final maxMs = hasDuration
        ? widget.duration.inMilliseconds.toDouble()
        : 1.0;
    final currentMs = hasDuration
        ? (_scrubbing ? _scrubMs : widget.position.inMilliseconds.toDouble())
              .clamp(0.0, maxMs)
        : 0.0;

    return LayoutBuilder(
      builder: (context, constraints) {
        final trackHorizontalPad = 12.0;
        final usableWidth = math.max(
          1.0,
          constraints.maxWidth - trackHorizontalPad * 2,
        );
        final fraction = (currentMs / maxMs).clamp(0.0, 1.0);
        final thumbX = trackHorizontalPad + usableWidth * fraction;
        final targetText = clockText(Duration(milliseconds: currentMs.round()));
        final delta = _scrubbing ? _deltaText(currentMs - _startMs) : '';
        final rawWidth =
            targetText.length * 8.6 +
            (delta.isEmpty ? 0.0 : delta.length * 7.8 + 10.0) +
            24.0;
        final maxBubbleWidth = math.max(
          76.0,
          math.min(210.0, constraints.maxWidth),
        );
        final bubbleWidth = rawWidth.clamp(76.0, maxBubbleWidth);
        final bubbleLeft = (thumbX - bubbleWidth * 0.5).clamp(
          0.0,
          math.max(0.0, constraints.maxWidth - bubbleWidth),
        );

        return Stack(
          clipBehavior: Clip.none,
          alignment: Alignment.center,
          children: [
            SliderTheme(
              data: SliderThemeData(
                trackHeight: 5.5,
                activeTrackColor: Colors.white,
                inactiveTrackColor: Colors.white.withValues(alpha: .28),
                thumbColor: Colors.white,
                overlayColor: Colors.white.withValues(alpha: .20),
                thumbShape: const RoundSliderThumbShape(
                  enabledThumbRadius: 6.5,
                ),
                trackShape: const PlaybackTimelineTrack(),
                trackGap: 0,
                padding: EdgeInsets.zero,
                overlayShape: const RoundSliderOverlayShape(overlayRadius: 15),
              ),
              child: Slider(
                key: const Key('playback-timeline'),
                padding: const EdgeInsets.symmetric(horizontal: 12),
                value: currentMs,
                max: maxMs,
                onChangeStart: (v) {
                  setState(() {
                    _scrubbing = true;
                    _startMs = widget.position.inMilliseconds.toDouble();
                    _scrubMs = v;
                  });
                  widget.onScrubStart();
                },
                onChanged: widget.duration > Duration.zero
                    ? (v) {
                        setState(() => _scrubMs = v);
                        widget.onScrub(v);
                      }
                    : null,
                onChangeEnd: (v) {
                  setState(() => _scrubbing = false);
                  widget.onScrubEnd(v);
                },
              ),
            ),
            if (_scrubbing && widget.duration > Duration.zero)
              Positioned(
                key: const Key('android-seek-preview-bubble'),
                left: bubbleLeft.toDouble(),
                top: -46,
                width: bubbleWidth,
                child: IgnorePointer(
                  child: DecoratedBox(
                    decoration: BoxDecoration(
                      color: const Color(0xE614181E),
                      borderRadius: BorderRadius.circular(14),
                      border: Border.all(
                        color: Colors.white.withValues(alpha: 0.24),
                        width: 0.9,
                      ),
                      boxShadow: [
                        BoxShadow(
                          color: Colors.black.withValues(alpha: 0.45),
                          blurRadius: 12,
                          offset: const Offset(0, 4),
                        ),
                      ],
                    ),
                    child: Padding(
                      padding: const EdgeInsets.symmetric(
                        horizontal: 10,
                        vertical: 5,
                      ),
                      child: FittedBox(
                        fit: BoxFit.scaleDown,
                        child: Row(
                          mainAxisAlignment: MainAxisAlignment.center,
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            Text(
                              targetText,
                              maxLines: 1,
                              softWrap: false,
                              style: const TextStyle(
                                color: Colors.white,
                                fontSize: 13,
                                fontWeight: FontWeight.w700,
                                fontFeatures: [FontFeature.tabularFigures()],
                              ),
                            ),
                            if (delta.isNotEmpty) ...[
                              const SizedBox(width: 6),
                              Text(
                                delta,
                                maxLines: 1,
                                softWrap: false,
                                style: const TextStyle(
                                  color: Color(0xFF38BDF8),
                                  fontSize: 11.5,
                                  fontWeight: FontWeight.w600,
                                  fontFeatures: [FontFeature.tabularFigures()],
                                ),
                              ),
                            ],
                          ],
                        ),
                      ),
                    ),
                  ),
                ),
              ),
          ],
        );
      },
    );
  }
}
