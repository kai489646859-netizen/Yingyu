import 'subtitle_size_menu.dart';
import 'dart:async';
import 'dart:io' show File, Platform;
import 'dart:math' as math;
import 'dart:ui' as ui;
import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import '../core/models.dart';
import '../core/accounts.dart';
import '../core/browse_cache.dart';
import '../core/interface_preferences.dart';
import '../ui/style.dart';
import '../ui/surface.dart';
import 'connection_notice.dart';
import 'controls.dart';
import 'control_visibility.dart';
import 'menu.dart';
import 'backend.dart';
import 'device.dart';
import 'device_awake.dart';
import 'session.dart';
import 'media_notice.dart';
import 'episode_neighbors.dart';
import 'episode_menu.dart';
import 'info.dart';
import 'feedback.dart';
import 'playback_report.dart';
import 'system_media.dart';
import 'danmaku_sources.dart';
import 'danmaku_overlay.dart';
import 'danmaku_settings.dart';
import 'danmaku_preferences.dart';
import 'episode_actions.dart';
import 'intro_editor.dart';
import 'episode_continuity.dart';
import 'orientation.dart';
import 'player_status.dart';
import 'network_route.dart';
import 'network_recovery.dart';
import 'opening_metadata.dart';
import 'frame_rate_hint.dart';
import 'subtitle_import.dart';
import 'subtitle_search.dart';
import '../core/log.dart';

class PlayerPage extends StatefulWidget {
  const PlayerPage({
    super.key,
    required this.createSession,
    this.fromBeginning = false,
    this.initialMetadata,
    this.createSessionForItem,
    this.browse,
    this.allowNetwork,
    this.networkEvents,
    this.createDanmakuSource,
  });
  final PlaybackSession Function() createSession;
  final bool fromBeginning;
  final OpeningMetadata? initialMetadata;
  final PlaybackSession Function(MediaItem)? createSessionForItem;
  final BrowseRepository? browse;
  final Future<bool> Function(BuildContext)? allowNetwork;

  /// Injectable platform events for host tests; Android supplies the default.
  final Stream<dynamic>? networkEvents;
  final DanmakuSources Function()? createDanmakuSource;
  @override
  State<PlayerPage> createState() => _PlayerPageState();
}

class _PlayerPageState extends State<PlayerPage> with WidgetsBindingObserver {
  late PlaybackSession session;
  final menuAnchors = {
    for (final name in [
      'root',
      'danmaku',
      'quality',
      'fit',
      'rate',
      'audio',
      'subtitles',
      'episodes',
      'info',
    ])
      name: GlobalKey(),
  };
  Rect? menuAnchor(String pane) {
    final box = (menuAnchors[pane] ?? menuAnchors['root'])?.currentContext
        ?.findRenderObject();
    final overlay = Navigator.of(context).overlay?.context.findRenderObject();
    if (box is! RenderBox || overlay is! RenderBox || !box.attached) {
      return null;
    }
    return box.localToGlobal(Offset.zero, ancestor: overlay) & box.size;
  }

  final orientation = PlaybackOrientation();
  late final Future<void> orientationReady;
  bool controls = true, exiting = false;
  bool audioDucked = false;
  bool inPip = false;
  bool locked = false, unlockVisible = false, foreground = true;
  final playerStatus = PlayerStatusController();
  StreamSubscription<dynamic>? _networkSubscription;
  NetworkPlaybackRecovery? _networkRecovery;
  bool _networkSeen = false;
  void _networkChanged(dynamic event) {
    final routes = PlaybackNetworkRoutes.shared;
    final previousKind = routes.kind;
    final changed = routes.update(event);
    final seen = _networkSeen;
    _networkSeen = true;
    if (!mounted || exiting || session.closed || !seen) return;
    if (routes.available &&
        routes.kind == 'mobile' &&
        previousKind != 'mobile') {
      setState(() => overlay = '已切换到手机流量');
      scheduleOverlayHide();
    }
    if (changed) {
      session.store.log.add(
        LogArea.network,
        '默认网络变化：类型=${routes.kind}；可用=${routes.available}；代次=${routes.revision}；未采集网络名称或地址',
      );
      _networkRecovery?.changed(
        routes.available &&
            foreground &&
            !session.background &&
            session.backend.snapshot.playing,
      );
    }
  }

  final _awake = PlayerAwake();
  final _systemMedia = SystemMedia();
  bool _systemInput = true;
  bool _systemDismissed = false;
  int _mediaTransport = 0;
  DateTime _reportStart = DateTime.now();
  final _positionRefresh = ValueNotifier<Duration>(Duration.zero);
  Object? _builtState;

  // Position updates belong to the controls; all structural transitions remain
  // immediate, including buffering, errors, completion and source changes.
  Object get _pageState {
    final backend = session.backend, state = backend.snapshot;
    return (
      session,
      session.item,
      session.currentMetadata,
      session.route,
      session.ready,
      session.loading,
      session.closed,
      session.completed,
      session.background,
      session.error,
      session.speed,
      session.holdingSpeed,
      session.canChangeSpeed,
      session.openingMessage,
      session.bufferHint,
      session.trackSelection?.warning,
      session.audioBalanceWarning,
      session.syncWarning,
      state.playing,
      state.buffering,
      state.duration,
      sourceNotice,
      _pendingFormat,
      backend is VideoGeometryBackend
          ? (backend as VideoGeometryBackend).videoAspectRatio
          : null,
    );
  }

  final _touchPointers = <int>{};
  bool get boosted => session.holdingSpeed;
  bool get _playbackInteractive =>
      session.ready &&
      !session.loading &&
      !session.closed &&
      session.error == null &&
      !exiting &&
      !switching;
  // Window brightness and device volume do not depend on media readiness.
  bool get _levelsInteractive =>
      !session.closed &&
      session.error == null &&
      !exiting &&
      !switching &&
      !retrying &&
      foreground &&
      !session.background;
  Timer? hideTimer, overlayHideTimer, _screenshotPreviewTimer;
  Size _videoViewport = Size.zero;
  bool _savingScreenshot = false;
  int _screenshotGeneration = 0;
  Uint8List? _screenshotPreview;
  String? _screenshotLabel;
  void _clearScreenshotPreview() {
    ++_screenshotGeneration;
    _screenshotPreviewTimer?.cancel();
    _screenshotPreviewTimer = null;
    _screenshotPreview = null;
    _screenshotLabel = null;
  }

  void _showScreenshotResult(String message, Uint8List? preview) {
    _screenshotPreviewTimer?.cancel();
    final generation = _screenshotGeneration;
    setState(() {
      _screenshotLabel = message;
      _screenshotPreview = preview;
    });
    _screenshotPreviewTimer = Timer(const Duration(seconds: 3), () {
      if (mounted && generation == _screenshotGeneration) {
        setState(_clearScreenshotPreview);
      }
    });
  }

  final _danmakuBoundaryKey = GlobalKey();
  void scheduleOverlayHide() {
    overlayHideTimer?.cancel();
    final owner = session, value = overlay;
    overlayHideTimer = Timer(playbackControlVisibility, () {
      if (mounted &&
          session == owner &&
          overlay == value &&
          !exiting &&
          !owner.closed &&
          !_levelDragActive &&
          !_seekDragActive) {
        setState(() => overlay = null);
      }
    });
  }

  bool fitBusy = false;
  Future<void> toggleFit() async {
    if (fitBusy || locked || !_playbackInteractive) return;
    final owner = session;
    final next = fit == BoxFit.contain ? BoxFit.cover : BoxFit.contain;
    fitBusy = true;
    try {
      await act(() async {
        if (owner.backend is MpvBackend) {
          await (owner.backend as MpvBackend).setPhoneFill(
            next == BoxFit.cover,
          );
        }
        if (mounted &&
            session == owner &&
            !owner.closed &&
            !exiting &&
            !switching) {
          setState(() => fit = next);
        }
      });
    } finally {
      fitBusy = false;
      if (mounted) scheduleHide();
    }
  }

  String? sourceNotice;
  bool _noticeWatching = false, _noticeDismissed = false;
  bool _pendingFormat = false, _unknownPresented = false;
  void dismissSourceNotice() {
    _noticeDismissed = true;
    sourceNotice = null;
  }

  void refreshSourceNotice() {
    if (!_noticeWatching ||
        _noticeDismissed ||
        !session.ready ||
        session.closed) {
      return;
    }
    final backend = session.backend;
    final notice = backend is MediaNoticeBackend
        ? (backend as MediaNoticeBackend).sourceNotice
        : mediaNotice(
            bluray: false,
            streams: session.route?.streams ?? const [],
          );
    // An unavailable snapshot is not a completed presentation. Keep a known
    // label during transient gaps so it cannot disappear and restart its timer.
    if (notice.isEmpty) {
      if (sourceNotice == null && !_unknownPresented) {
        sourceNotice = '画面格式信息暂未提供';
        _pendingFormat = _unknownPresented = true;
      }
      return;
    }
    _pendingFormat = false;
    sourceNotice = notice;
  }

  Object? _canvasOwner;
  String _canvasSize = '';
  void resizeCanvas(BoxConstraints size) {
    if (session.backend is! MpvBackend || session.closed || exiting) return;
    final owner = session;
    final ratio = View.of(context).devicePixelRatio;
    final width = (size.maxWidth * ratio).round();
    final height = (size.maxHeight * ratio).round();
    final shape = '${width}x$height';
    if (identical(_canvasOwner, owner.backend) && _canvasSize == shape) return;
    _canvasOwner = owner.backend;
    _canvasSize = shape;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || exiting || session != owner || owner.closed) return;
      unawaited(
        (owner.backend as MpvBackend)
            .resizeScreenViewport(width, height)
            .catchError((Object failure) {
              if (mounted && session == owner && !exiting) {
                setState(() => operationError = safeError(failure));
              }
            }),
      );
    });
  }

  double brightness = .5, volume = .5;
  int _brightnessEdits = 0, _volumeEdits = 0;
  Duration? scrub;
  Duration dragStart = Duration.zero;
  double dragDx = 0, dragDy = 0, levelStart = .5;
  bool _seekDragActive = false;
  Offset _surfaceDragOrigin = Offset.zero;
  bool _levelDragActive = false, _seekDirectionFirm = false;
  static const _seekFirmDistance = 48.0;
  // Preview stays immediate. Only discard tiny residual motion at release;
  // Flutter has already applied its normal drag recognition threshold.
  static const _seekCommitDistance = 6.0;
  bool leftSide = false;

  void _beginSurfaceDrag(Offset position, double width) {
    if (locked) return;
    overlayHideTimer?.cancel();
    if (overlay == 'brightness-level' || overlay == 'volume-level') {
      setState(() => overlay = null);
    }
    _surfaceDragOrigin = position;
    _levelDragActive = false;
    _seekDirectionFirm = false;
    leftSide = position.dx < width / 2;
    levelStart = leftSide ? brightness : volume;
    dragDy = 0;
  }

  void _applyLevelDrag(double dy, double height) {
    if (locked || !_levelsInteractive || !height.isFinite || height <= 0) {
      return;
    }
    _levelDragActive = true;
    overlayHideTimer?.cancel();
    _seekDragActive = false;
    dragDy = dy;
    final value = (levelStart - dy / height * 1.5).clamp(.0, 1.0);
    setState(() {
      scrub = null;
      if (leftSide) {
        _brightnessEdits++;
        brightness = value;
      } else {
        _volumeEdits++;
        volume = value;
      }
      overlay = leftSide ? 'brightness-level' : 'volume-level';
    });
    act(() => leftSide ? Device.brightness(value) : Device.volume(value));
  }

  void _finishLevelDrag() {
    _levelDragActive = false;
    if (overlay == 'brightness-level' || overlay == 'volume-level') {
      overlayHideTimer?.cancel();
      setState(() => overlay = null);
    }
    if (locked) return;
    if (_levelsInteractive && leftSide) {
      unawaited(recordBrightness(session, '亮度手势结束'));
    }
    scheduleHide();
  }

  String? overlay, operationError;
  Timer? _transportFeedbackTimer;
  IconData? _transportFeedback;
  MediaItem? _danmakuEpisode;
  bool _danmakuContinuous = false;
  PlaybackSession? _danmakuMetadataOwner;
  final _danmakuStatus = ValueNotifier<String>('等待播放就绪');

  late DanmakuPreferences _danmakuPrefs = DanmakuPreferences.read(
    session.store.prefs,
  );
  final _danmakuController = DanmakuOverlayController();
  Timer? _danmakuSaveTimer;

  void _changeDanmaku(DanmakuPreferences value) {
    setState(() => _danmakuPrefs = value);
    _danmakuSaveTimer?.cancel();
    _danmakuSaveTimer = Timer(const Duration(milliseconds: 250), _saveDanmaku);
  }

  void _saveDanmaku() {
    _danmakuSaveTimer?.cancel();
    _danmakuSaveTimer = null;
    unawaited(_danmakuPrefs.save(session.store.prefs));
  }

  Future<void> _importDanmaku(PlaybackSession owner) async {
    try {
      final document = await SubtitleImport.pick(danmaku: true);
      if (document == null) return;
      try {
        final track = await DanmakuSources.localXml(
          await File(document.path).readAsBytes(),
        );
        if (!mounted || session != owner || owner.closed || exiting) return;
        if (track == null) throw const AppFailure('XML 文件没有可显示的弹幕');
        _danmakuController.selectLocal(owner, track);
        _danmakuStatus.value = '已加载本地 XML 弹幕';
      } finally {
        await document.close();
      }
    } catch (error) {
      if (mounted && session == owner) _danmakuStatus.value = safeError(error);
    }
  }

  Future<void> _showDanmakuSettings() async {
    if (!mounted || locked || exiting) return;
    final owner = session;
    hideTimer?.cancel();
    await showSurface<void>(
      context,
      playerMenu: true,
      anchor: menuAnchor('danmaku'),
      anchorProvider: () => mounted ? menuAnchor('danmaku') : null,
      toggleAnchor: true,
      (context) => Theme(
        data: playerTheme(context),
        child: DanmakuSettings(
          initial: _danmakuPrefs,
          status: _danmakuStatus,
          controller: _danmakuController,
          onChanged: (value) {
            if (mounted &&
                session == owner &&
                !owner.closed &&
                !exiting &&
                owner.api.session == owner.account) {
              _changeDanmaku(value);
            }
          },
          onImport: () => _importDanmaku(owner),
        ),
      ),
    );
    if (mounted && session == owner && !exiting) {
      if (_danmakuSaveTimer != null) _saveDanmaku();
      scheduleHide();
    }
  }

  Future<void> _doubleTapPlayback() async {
    final owner = session;
    final wasPlaying = owner.backend.snapshot.playing;
    await toggle();
    if (!mounted || session != owner || locked || !_playbackInteractive) return;
    _transportFeedbackTimer?.cancel();
    setState(
      () => _transportFeedback = wasPlaying
          ? Icons.play_arrow_rounded
          : Icons.pause_rounded,
    );
    _transportFeedbackTimer = Timer(const Duration(milliseconds: 650), () {
      if (mounted) setState(() => _transportFeedback = null);
    });
  }

  BoxFit fit = BoxFit.contain;
  MediaItem? selectedEpisode;
  EpisodeNeighbors neighbors = const EpisodeNeighbors();
  bool neighborsLoading = false;
  bool switching = false;
  bool switchingNext = false;
  bool retrying = false;
  Future<void>? retryJob;
  Future<void>? deviceRelease;
  Future<void> releaseDevice() =>
      deviceRelease ??= _awake.close().then((_) => Device.release());
  String? neighborWarning, previousSyncWarning;
  EpisodeContinuity? continuity;
  OpeningMetadata? _openingMetadata;
  late final episodeData = EpisodeMenuData(session.api, browse: widget.browse);

  Future<void> showEpisodes() async {
    if (locked || !_playbackInteractive) return;
    final owner = session;
    hideTimer?.cancel();
    final chosen = await showSurface<MediaItem>(
      context,
      playerMenu: true,
      anchor: menuAnchor('episodes'),
      anchorProvider: () => mounted ? menuAnchor('episodes') : null,
      (_) => EpisodeMenu(current: owner.item, data: episodeData),
    );
    if (!mounted || session != owner || owner.closed || exiting) return;
    if (chosen != null && chosen.id != owner.item.id) {
      await switchEpisode(chosen);
    }
    if (mounted) scheduleHide();
  }

  Future<void> loadNeighbors(PlaybackSession owner) async {
    if (widget.createSessionForItem == null) return;
    neighborsLoading = owner.item.type == 'Episode';
    try {
      final value = await EpisodeNeighbors.load(
        owner.api,
        owner.currentMetadata,
        browse: widget.browse,
        allowed: () => mounted && session == owner && !owner.closed && !exiting,
        onCurrent: (episode, continuous) {
          if (!mounted ||
              session != owner ||
              owner.closed ||
              exiting ||
              owner.api.session != owner.account) {
            return;
          }
          setState(() {
            _danmakuMetadataOwner = owner;
            _danmakuEpisode = episode;
            _danmakuContinuous = continuous;
          });
        },
      );
      if (mounted && session == owner && !owner.closed) {
        setState(() {
          neighbors = value;
          neighborWarning = value.warning;
          neighborsLoading = false;
        });
      }
    } catch (e) {
      if (mounted && session == owner && !owner.closed) {
        setState(() {
          neighborWarning = '相邻分集读取失败：${safeError(e)}；可返回选集重试';
          neighborsLoading = false;
        });
      }
    }
  }

  Future<void> switchEpisode(MediaItem target, {bool automatic = false}) async {
    if (switching ||
        exiting ||
        !session.ready ||
        session.loading ||
        target.id == session.item.id ||
        widget.createSessionForItem == null) {
      return;
    }
    final continuing =
        automatic || (session.completed && neighbors.next?.id == target.id);
    setState(() {
      switching = true;
      _clearScreenshotPreview();
      switchingNext = neighbors.next?.id == target.id;
      controls = true;
    });
    if (widget.allowNetwork != null && !await widget.allowNetwork!(context)) {
      if (mounted) {
        setState(() {
          switching = false;
          switchingNext = false;
        });
      }
      return;
    }
    if (!mounted || exiting || session.closed) return;
    if (session.api.session != session.account) {
      setState(() {
        switching = switchingNext = false;
        operationError = '账户已切换，请退出播放器后重新打开影片';
      });
      return;
    }
    hideTimer?.cancel();
    _openingMetadata?.cancel();
    final metadata = OpeningMetadata.begin(session.api, target.id);
    metadata.acceptIntent();
    _openingMetadata = metadata;
    try {
      await act(() async {
        await restoreRate();
        final old = session;
        continuity = old.continuitySnapshot;
        old.removeListener(changed);
        await old.close();
        previousSyncWarning = old.syncWarning ?? previousSyncWarning;
        if (!mounted) return;
        selectedEpisode = target;
        fit = BoxFit.contain;
        scrub = null;
        neighbors = const EpisodeNeighbors();
        neighborWarning = null;
        try {
          await start(
            fromBeginning: false,
            metadata: metadata,
            automatic: continuing,
          );
        } catch (e) {
          old.loading = false;
          old.error = safeError(e);
          rethrow;
        } finally {
          if (session != old) old.dispose();
        }
      });
    } finally {
      metadata.cancel();
      if (_openingMetadata == metadata) _openingMetadata = null;
    }
    if (mounted) {
      setState(() {
        switching = false;
        switchingNext = false;
      });
      _publishMedia();
    }
  }

  Future<void> showInfo() async {
    if (locked) return;
    hideTimer?.cancel();
    await showSurface<void>(
      context,
      playerMenu: true,
      (_) => Theme(
        data: playerTheme(context),
        child: PlaybackInfoPage(session: session),
      ),
    );
    if (mounted) scheduleHide();
  }

  @override
  void initState() {
    super.initState();
    _systemMedia.bind(_mediaCommand);
    PlaybackNetworkRoutes.shared.beginObservation();
    WidgetsBinding.instance.addObserver(this);
    SystemChrome.setEnabledSystemUIMode(SystemUiMode.immersiveSticky);
    Device.channel.setMethodCallHandler((call) async {
      if (call.method == 'pipChanged') {
        final active = call.arguments == true;
        if (!mounted || exiting || session.closed) return;
        setState(() {
          inPip = active;
          if (active) controls = false;
        });
        return;
      }
      if (call.method == 'audioFocus') {
        final kind = call.arguments;
        if (!const {'duck', 'gain', 'transient', 'loss'}.contains(kind) ||
            !mounted ||
            exiting ||
            session.closed) {
          return;
        }
        final owner = session;
        owner.store.log.add(LogArea.player, '音频焦点通知：$kind；仅影响本次播放');
        audioDucked = kind == 'duck';
        if (kind == 'transient' || kind == 'loss') {
          await pause(PauseSource.interruption);
          if (!mounted || exiting || session != owner || owner.closed) return;
          setState(() {
            if (!locked) controls = true;
            overlay = kind == 'transient' ? '音频焦点暂时中断，已暂停' : '音频播放权限已转移，已暂停';
          });
        }
        final backend = owner.backend;
        if (backend is PlaybackDuckingBackend) {
          try {
            await (backend as PlaybackDuckingBackend).setAudioDucked(
              audioDucked,
            );
          } catch (_) {
            if (mounted && !exiting && session == owner && !owner.closed) {
              await pause(PauseSource.interruption);
              owner.store.log.add(
                LogArea.player,
                '音频焦点音量调整失败，已暂停',
                level: LogLevel.warning,
              );
            }
          }
        }
        return;
      }
      if (call.method == 'interruption') {
        await pause(PauseSource.interruption);
        if (mounted) {
          setState(() {
            if (!locked) controls = true;
            overlay = call.arguments?.toString();
          });
        }
      }
    });
    orientationReady = orientation.enter().catchError((Object error) {
      if (mounted) setState(() => operationError = safeError(error));
    });
    start(metadata: widget.initialMetadata);
    final events =
        widget.networkEvents ??
        (Platform.isAndroid
            ? PlaybackNetworkRoutes.channel.receiveBroadcastStream()
            : null);
    _networkSubscription = events?.listen(
      _networkChanged,
      onError: (Object _) {},
    );
  }

  Future<void> start({
    bool? fromBeginning,
    OpeningMetadata? metadata,
    bool automatic = false,
  }) async {
    playerStatus.setActive(false);
    locked = unlockVisible = false;
    sourceNotice = null;
    _noticeWatching = _noticeDismissed = false;
    _pendingFormat = _unknownPresented = false;
    session =
        (selectedEpisode == null
              ? widget.createSession()
              : widget.createSessionForItem!(selectedEpisode!))
          ..addListener(changed);
    final owner = session;
    _systemMedia.renew();
    _systemDismissed = false;
    _reportStart = DateTime.now();
    _networkRecovery?.close();
    _networkRecovery = NetworkPlaybackRecovery(
      eligible: () =>
          mounted &&
          !exiting &&
          !switching &&
          !retrying &&
          foreground &&
          session == owner &&
          !owner.closed &&
          !owner.background &&
          owner.ready &&
          !owner.seeking &&
          owner.error == null &&
          owner.api.session == owner.account &&
          owner.backend.snapshot.playing &&
          owner.backend.snapshot.buffering &&
          !owner.backend.snapshot.completed,
      recover: (current) async {
        final backend = owner.backend;
        if (backend is NetworkRecoveryBackend) {
          await (backend as NetworkRecoveryBackend).recoverNetwork(current);
        }
      },
      onError: (error) {
        owner.store.log.add(
          LogArea.network,
          '网络恢复未完成：${safeError(error)}',
          level: LogLevel.warning,
        );
        if (mounted && session == owner && !exiting && !owner.closed) {
          setState(() => operationError = '网络切换后读取未恢复，请重试');
        }
      },
    );
    neighborsLoading = false;
    owner.skipOpeningIntro = automatic;
    if (mounted) {
      setState(() {
        controls = true;
        operationError = null;
      });
    }
    try {
      if (widget.allowNetwork != null && !await widget.allowNetwork!(context)) {
        owner.loading = false;
        owner.error = '已取消流量播放';
        owner.changed();
        return;
      }
      if (!mounted || exiting || owner.closed || session != owner) return;
      // Read fresh metadata during audio focus. Source negotiation follows
      // network permission and the focus decision.
      metadata ??= OpeningMetadata.begin(owner.api, owner.item.id);
      if (_openingMetadata != metadata) _openingMetadata?.cancel();
      _openingMetadata = metadata;
      if (!await Device.focus()) owner.background = true;
      if (!mounted || exiting || owner.closed || session != owner) return;
      final duckBackend = owner.backend;
      if (audioDucked && duckBackend is PlaybackDuckingBackend) {
        await (duckBackend as PlaybackDuckingBackend).setAudioDucked(true);
      }
      bool current() =>
          mounted &&
          !exiting &&
          !owner.closed &&
          owner.error == null &&
          session == owner &&
          owner.api.session == owner.account;
      Future<bool> prepareVideo() async {
        if (!current()) throw const AppFailure('播放准备已取消');
        final backend = owner.backend;
        if (backend is MpvBackend) {
          backend.observeOpeningDisplay();
          await orientationReady;
          if (!mounted || !current()) throw const AppFailure('播放准备已取消');
          if (orientation.phone) {
            final display = View.of(context).display;
            await backend.configurePhoneViewport(
              display.size.longestSide.round(),
              display.size.shortestSide.round(),
            );
          } else {
            final viewport = View.of(context).physicalSize;
            await backend.configureScreenViewport(
              viewport.width.round(),
              viewport.height.round(),
            );
          }
        }
        if (!current()) throw const AppFailure('播放准备已取消');
        return orientation.phone;
      }

      if (!mounted || exiting || owner.closed || session != owner) return;
      final opening = owner.open(
        metadata: metadata,
        prepareVideo: prepareVideo,
        continuity: continuity,
        fromBeginning:
            fromBeginning ?? (selectedEpisode == null && widget.fromBeginning),
      );
      unawaited(_readGestureLevels(owner));
      await opening;
      if (!mounted || exiting || owner.closed || session != owner) return;
      if (session.ready) {
        unawaited(loadNeighbors(session));
        unawaited(recordBrightness(owner, '画面就绪'));
      }
      if (mounted && session.ready && !session.closed) {
        setState(() {
          _noticeWatching = true;
          refreshSourceNotice();
        });
      }
      scheduleHide();
    } catch (e) {
      if (mounted && !exiting && session == owner && !owner.closed) {
        hideTimer?.cancel();
        setState(() {
          session.loading = false;
          session.error = safeError(e);
          locked = false;
          unlockVisible = false;
          controls = true;
        });
      }
    } finally {
      metadata?.cancel();
      if (_openingMetadata == metadata) _openingMetadata = null;
    }
  }

  Future<void> _readGestureLevels(PlaybackSession owner) async {
    final brightnessEdits = _brightnessEdits, volumeEdits = _volumeEdits;
    try {
      final levels = await Device.levels().timeout(
        const Duration(milliseconds: 600),
      );
      if (!mounted || exiting || owner.closed || session != owner) return;
      final windowLevel = levels['brightness'], deviceVolume = levels['volume'];
      if (_brightnessEdits == brightnessEdits &&
          !(_levelDragActive && leftSide) &&
          windowLevel is num &&
          windowLevel.isFinite) {
        brightness = windowLevel.toDouble().clamp(0.0, 1.0);
      }
      if (_volumeEdits == volumeEdits &&
          !(_levelDragActive && !leftSide) &&
          deviceVolume is num &&
          deviceVolume.isFinite) {
        volume = deviceVolume.toDouble().clamp(0.0, 1.0);
      }
      owner.api.log?.add(
        LogArea.player,
        '进入播放器亮度：${Device.brightnessDescription(levels)}',
      );
    } catch (_) {
      // The HUD can retain its current values if the device read is unavailable.
    }
  }

  Future<void> recordBrightness(PlaybackSession owner, String stage) async {
    if (owner.api.log?.enabled != true) return;
    try {
      final levels = await Device.levels().timeout(
        const Duration(milliseconds: 600),
      );
      if (mounted && session == owner) {
        owner.api.log?.add(
          LogArea.player,
          '$stage 亮度：${Device.brightnessDescription(levels)}',
        );
      }
    } catch (_) {
      // Optional local diagnostics never block opening or change brightness.
    }
  }

  late final _frameRateHints = PlaybackFrameRateHints(
    record: (row) => session.store.log.add(LogArea.player, row),
  );
  void _syncFrameRateHint({required bool controlsVisible}) {
    final backend = session.backend;
    if (backend is! MpvBackend) return;
    _frameRateHints.update(
      owner: session,
      speed: session.speed,
      active:
          foreground &&
          !exiting &&
          session.ready &&
          !session.closed &&
          !session.background &&
          backend.snapshot.playing,
      allowNormalSpeed: !controlsVisible && !(locked && unlockVisible),
      readFps: backend.displaySourceFps,
    );
  }

  void changed() {
    if (!mounted) return;
    _publishMedia();
    if (session.seeking ||
        session.background ||
        !session.backend.snapshot.playing) {
      _networkRecovery?.cancel();
    }
    if (locked && session.error != null) {
      locked = unlockVisible = false;
      controls = true;
      hideTimer?.cancel();
    }
    refreshSourceNotice();
    final chromeVisible =
        !exiting &&
        !locked &&
        !boosted &&
        (controls || session.loading || session.error != null);
    _syncFrameRateHint(controlsVisible: chromeVisible);
    if (_builtState != _pageState) {
      setState(() {});
    } else if (!locked && !boosted && controls) {
      _positionRefresh.value = session.position;
    }
    unawaited(
      _awake.update(session.backend.snapshot.playing).catchError((Object e) {
        if (mounted) setState(() => operationError = safeError(e));
      }),
    );
  }

  Future<void> act(Future<void> Function() work) async {
    try {
      await work();
      if (mounted) setState(() => operationError = null);
    } catch (e) {
      if (mounted) {
        setState(() {
          operationError = safeError(e);
          if (locked) {
            locked = unlockVisible = false;
            controls = true;
            hideTimer?.cancel();
          }
        });
      }
    }
  }

  Future<void> pause([PauseSource source = PauseSource.lifecycle]) async {
    playerStatus.setKeepRateWarm(false);
    playerStatus.setActive(false);
    if (mounted) setState(() => overlay = null);
    await session.pauseForBackground(source: source);
  }

  Future<void> toggle() async {
    if (locked || !_playbackInteractive) return;
    _mediaTransport++;
    _systemDismissed = false;
    if (!session.backend.snapshot.playing) {
      if (!await Device.focus()) throw const AppFailure('暂时无法取得音频播放权限');
      session.foreground();
    }
    await session.toggle();
    scheduleHide();
  }

  Future<void> _setSystemPlaying(bool playing) async {
    final request = ++_mediaTransport;
    final owner = session;
    if (!_playbackInteractive || owner.backend.snapshot.playing == playing) {
      return;
    }
    if (playing) {
      if (!await Device.focus()) throw const AppFailure('暂时无法取得音频播放权限');
      if (!mounted ||
          session != owner ||
          request != _mediaTransport ||
          !_playbackInteractive ||
          !_systemInput ||
          owner.backend.snapshot.playing) {
        return;
      }
      owner.foreground();
    }
    await owner.toggle();
    scheduleHide();
  }

  void _publishMedia() {
    if (!Platform.isAndroid) return;
    if (!_playbackInteractive || session.completed || _systemDismissed) {
      _systemMedia.clear();
      return;
    }
    final state = session.backend.snapshot;
    _systemMedia.update(
      title: session.item.title,
      mode: !_systemInput || !state.playing
          ? 'paused'
          : state.buffering
          ? 'buffering'
          : 'playing',
      position: session.position,
      duration: state.duration,
      speed: session.speed,
      interactive: _systemInput,
    );
  }

  Future<void> _mediaCommand(MethodCall call) async {
    final args = call.arguments;
    if (call.method != 'command' ||
        args is! Map ||
        args['owner'] != _systemMedia.owner ||
        !mounted ||
        !_playbackInteractive ||
        session.completed ||
        session.api.session != session.account) {
      return;
    }
    final command = args['command'];
    if (command == 'stop') {
      // System stop follows the same progress-saving path as closing the player.
      if (_systemInput && (ModalRoute.of(context)?.isCurrent ?? true)) {
        await leave();
      } else {
        _systemDismissed = true;
        await act(() => _setSystemPlaying(false));
        _systemMedia.clear();
      }
    } else if (_systemInput && !session.background) {
      switch (command) {
        case 'play':
          await act(() => _setSystemPlaying(true));
        case 'pause':
          await act(() => _setSystemPlaying(false));
        case 'seek':
          final position = args['position'];
          final duration = session.backend.snapshot.duration.inMilliseconds;
          if (position is int && duration > 0) {
            await act(
              () => session.seek(
                Duration(milliseconds: position.clamp(0, duration)),
                source: SeekSource.menu,
              ),
            );
          }
      }
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    foreground = state == AppLifecycleState.resumed;
    if (!foreground && mounted) setState(_clearScreenshotPreview);
    // Opening the shade makes the activity inactive without backgrounding video.
    if (foreground) {
      _systemInput = true;
      _systemDismissed = false;
    }
    if (state != AppLifecycleState.inactive && !foreground) {
      _systemInput = false;
      _mediaTransport++;
    }
    _publishMedia();
    if (state == AppLifecycleState.inactive) {
      // Notification shade and side panels only take input focus. Stop the
      // hidden status work and release a held gesture, keeping playback intact.
      playerStatus.setKeepRateWarm(false);
      playerStatus.setActive(false);
      unawaited(act(() => session.endSpeedHold()));
    } else if (state != AppLifecycleState.resumed) {
      playerStatus.setActive(false);
      if (!inPip) {
        unawaited(act(pause));
      }
    } else {
      session.foreground();
      if (mounted) {
        setState(() {
          if (!locked && !inPip) controls = true;
        });
        if (!inPip) scheduleHide();
      }
    }
  }

  void scheduleHide() {
    hideTimer?.cancel();
    if (locked) {
      if (!unlockVisible) return;
      hideTimer = Timer(playbackControlVisibility, () {
        if (mounted && locked) setState(() => unlockVisible = false);
      });
      return;
    }
    hideTimer = Timer(playbackControlVisibility, () {
      if (mounted &&
          session.ready &&
          !session.loading &&
          !session.completed &&
          !session.closed &&
          session.error == null &&
          !exiting &&
          !switching &&
          !retrying &&
          (ModalRoute.of(context)?.isCurrent ?? true) &&
          scrub == null) {
        setState(() => controls = false);
      }
    });
  }

  void toggleLock() {
    if (exiting || switching) return;
    hideTimer?.cancel();
    setState(() {
      locked = !locked;
      if (locked) _clearScreenshotPreview();
      if (locked) dismissSourceNotice();
      unlockVisible = locked;
      controls = !locked;
      scrub = null;
      overlay = locked ? '屏幕已锁定' : null;
      dragDx = dragDy = 0;
      _levelDragActive = _seekDirectionFirm = false;
    });
    if (locked) {
      scheduleOverlayHide();
    }
    if (locked) {
      // IgnorePointer blocks new touches, but a different finger may already
      // own a slider or a skip button. Cancel those recognizers as well.
      for (final pointer in _touchPointers.toList()) {
        GestureBinding.instance.cancelPointer(pointer);
      }
      _touchPointers.clear();
      playerStatus.setActive(false);
      unawaited(act(() => restoreRate(SpeedChangeSource.holdCancel)));
    }
    scheduleHide();
  }

  Future<void> retry({bool? fromBeginning}) {
    if (exiting || switching) return Future.value();
    return retryJob ??= retryOnce(
      fromBeginning: fromBeginning,
    ).whenComplete(() => retryJob = null);
  }

  Future<void> retryOnce({bool? fromBeginning}) async {
    setState(() {
      retrying = true;
      _clearScreenshotPreview();
      controls = true;
    });
    final old = session;
    old.removeListener(changed);
    try {
      await restoreRate();
      if (!old.closed) continuity = old.continuitySnapshot;
      await old.close();
      if (!mounted || exiting) return;
      old.dispose();
      await start(
        fromBeginning: fromBeginning,
        automatic: fromBeginning != true && old.skipOpeningIntro,
      );
    } catch (e) {
      if (mounted && !exiting) setState(() => operationError = safeError(e));
    } finally {
      if (mounted) setState(() => retrying = false);
    }
  }

  Future<void> discMenu({int? selectedPlaylist}) async {
    if (locked) return;
    final backend = session.backend;
    if (backend is! DiscNavigationBackend || session.route == null) return;
    final disc = backend as DiscNavigationBackend;
    hideTimer?.cancel();
    final selected =
        selectedPlaylist ??
        (await showSurface<PlayerMenuChoice>(
              context,
              playerMenu: true,
              anchor: menuAnchor('root'),
              anchorProvider: () => mounted ? menuAnchor('root') : null,
              toggleAnchor: true,
              (context) => Theme(
                data: playerTheme(context),
                child: PlayerMenu(
                  session: session,
                  initialPane: 'disc',
                  fit: fit,
                  onToggle: () => act(toggle),
                  onSeek: (target) =>
                      act(() => session.seek(target, source: SeekSource.menu)),
                ),
              ),
            ))?.value
            as int?;
    if (!mounted || selected == null || selected == disc.selectedDiscPlaylist) {
      scheduleHide();
      return;
    }
    await act(() async {
      if (selected < 0) {
        await session.store.saveDiscKind(
          session.account,
          session.item.id,
          session.route!.sourceId,
          selected == -2
              ? DiscKind.iso
              : selected == -3
              ? DiscKind.blurayFolder
              : null,
        );
      } else {
        await session.store.saveDiscPlaylist(
          session.account,
          session.item.id,
          session.route!.sourceId,
          selected,
        );
      }
      await retry(fromBeginning: selected >= 0 ? true : null);
    });
  }

  Future<void> leave() async {
    if (exiting || switching) return;
    overlayHideTimer?.cancel();
    _screenshotPreviewTimer?.cancel();
    if (session.backend is PlaybackDiagnosticLifecycle) {
      (session.backend as PlaybackDiagnosticLifecycle).stopDiagnostics();
    }
    playerStatus.setKeepRateWarm(false);
    playerStatus.setActive(false);
    setState(() {
      exiting = true;
      _clearScreenshotPreview();
      locked = unlockVisible = false;
    });
    _systemMedia.clear();
    final directionStarted = DateTime.now();
    Object? directionFailure;
    final directionRestored = orientation.release().catchError((Object error) {
      directionFailure = error;
    });
    await restoreRate();
    session.removeListener(changed);
    await act(session.close);
    await act(releaseDevice);
    unawaited(recordBrightness(session, '退出恢复后'));
    await act(() async {
      await directionRestored;
      if (directionFailure != null) throw directionFailure!;
    });
    if (orientation.phone) {
      // The browser page must not become visible in the old landscape layout.
      final deadline = DateTime.now().add(const Duration(milliseconds: 900));
      while (mounted &&
          View.of(context).physicalSize.width >
              View.of(context).physicalSize.height &&
          DateTime.now().isBefore(deadline)) {
        await Future<void>.delayed(const Duration(milliseconds: 16));
      }
    }
    // Tablets restore their original automatic orientation policy. Do not
    // issue a temporary portrait request on a landscape tablet.
    final settle =
        const Duration(milliseconds: 350) -
        DateTime.now().difference(directionStarted);
    if (settle > Duration.zero) await Future<void>.delayed(settle);
    if (mounted) {
      await WidgetsBinding.instance.endOfFrame.timeout(
        const Duration(milliseconds: 250),
        onTimeout: () {},
      );
    }
    await act(orientation.finishExit);
    await SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge);
    if (mounted) {
      Navigator.of(context).pop(session.syncWarning ?? previousSyncWarning);
    }
  }

  Future<void> restoreRate([
    SpeedChangeSource source = SpeedChangeSource.holdRestore,
  ]) async {
    if (mounted) setState(() => overlay = null);
    await session.endSpeedHold(source: source);
  }

  @override
  void dispose() {
    _systemMedia.dispose();
    _transportFeedbackTimer?.cancel();
    if (_danmakuSaveTimer != null) _saveDanmaku();
    _danmakuStatus.dispose();
    _danmakuController.dispose();
    _networkRecovery?.close();
    unawaited(_networkSubscription?.cancel());
    overlayHideTimer?.cancel();
    _screenshotPreviewTimer?.cancel();
    unawaited(_frameRateHints.close());
    _openingMetadata?.cancel();
    hideTimer?.cancel();
    _positionRefresh.dispose();
    playerStatus.dispose();
    WidgetsBinding.instance.removeObserver(this);
    Device.channel.setMethodCallHandler(null);
    session.removeListener(changed);
    session.dispose();
    unawaited(
      orientation.release().then((_) => orientation.finishExit()).catchError((
        Object error,
      ) {
        session.api.log?.add(LogArea.app, '退出播放时屏幕方向恢复失败：${safeError(error)}');
      }),
    );
    unawaited(
      releaseDevice().catchError((Object error) {
        session.api.log?.add(LogArea.app, '退出播放时设备状态恢复失败：${safeError(error)}');
      }),
    );
    SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge);
    super.dispose();
  }

  Future<void> _showPlaybackReport() async {
    final report = PlaybackReport(
      log: session.store.log,
      started: _reportStart,
      title: session.item.title,
      position: session.position,
    );
    await showSurface<void>(context, (_) => PlaybackReportPage(report: report));
  }

  Future<void> _saveVideoScreenshot() async {
    final owner = session;
    final backend = owner.backend;
    if (!Platform.isAndroid ||
        locked ||
        !foreground ||
        !_playbackInteractive ||
        retrying ||
        _savingScreenshot ||
        backend is! MpvBackend) {
      return;
    }
    scheduleHide();
    String? message;
    Uint8List? previewBytes;
    _savingScreenshot = true;
    setState(_clearScreenshotPreview);
    final generation = _screenshotGeneration;
    final overlayPixelRatio = View.of(context).devicePixelRatio.clamp(1.0, 2.0);
    bool current() =>
        mounted &&
        generation == _screenshotGeneration &&
        identical(session, owner) &&
        owner.api.session == owner.account &&
        _playbackInteractive &&
        !locked &&
        foreground &&
        !retrying;
    try {
      await owner.finishPictureAdjustments().timeout(
        const Duration(seconds: 4),
      );
      if (!current()) return;
      final args = backend.screenshotSource(fit, _videoViewport);
      if (args == null) {
        message = '当前画面尚不可截图';
      } else {
        // Composite visible Flutter danmaku onto the video frame for true WYSIWYG
        // without capturing any playback controls or toast overlays.
        if (_danmakuPrefs.enabled) {
          final boundary = _danmakuBoundaryKey.currentContext
              ?.findRenderObject();
          if (boundary is RenderRepaintBoundary) {
            try {
              final img = await boundary.toImage(pixelRatio: overlayPixelRatio);
              try {
                final data = await img.toByteData(format: ui.ImageByteFormat.png);
                if (data != null) {
                  args['overlayPng'] = data.buffer.asUint8List(
                    data.offsetInBytes,
                    data.lengthInBytes,
                  );
                }
              } finally {
                img.dispose();
              }
            } catch (_) {}
          }
        }
        if (!current()) return;
        final reply = await const MethodChannel(
          'yingyu/video_screenshot',
        ).invokeMethod<Object?>('save', args);
        if (reply is Map) {
          final location = reply['location'] as String? ?? '';
          final ultra = reply['ultraHdr'] == true;
          final rawPreview = reply['preview'];
          if (rawPreview is Uint8List) previewBytes = rawPreview;
          message = location.isEmpty ? '截图已保存' : '截图已保存到相册 · Yingyu';
          if (ultra) message += '（Ultra HDR）';
        } else if (reply is String) {
          message = reply.isEmpty ? '截图已保存' : '截图已保存到相册 · Yingyu';
        }
      }
    } on TimeoutException {
      message = '画面调整仍在处理，请稍后截图';
    } on PlatformException catch (error) {
      message = error.message ?? '截图保存失败，请重试';
    } on MissingPluginException {
      message = '截图功能在当前设备不可用';
    } finally {
      _savingScreenshot = false;
    }
    if (message != null && current()) {
      _showScreenshotResult(message, previewBytes);
    }
  }

  Future<void> playerMenu([String pane = 'root']) async {
    if (locked) return;
    if (pane == 'rate' && !session.canOpenSpeedMenu) return;
    hideTimer?.cancel();
    if (!mounted) return;
    final chosen = await showSurface<PlayerMenuChoice>(
      context,
      playerMenu: true,
      anchor: menuAnchor(pane),
      anchorProvider: () => mounted ? menuAnchor(pane) : null,
      toggleAnchor: pane == 'root',
      (context) => Theme(
        data: playerTheme(context),
        child: PlayerMenu(
          session: session,
          initialPane: pane,
          fit: fit,
          onToggle: () => act(toggle),
          onSeek: (target) =>
              act(() => session.seek(target, source: SeekSource.menu)),
        ),
      ),
    );
    if (!mounted) return;
    setState(() => controls = true);
    if (chosen != null) {
      switch (chosen.pane) {
        case 'report':
          await _showPlaybackReport();
        case 'danmaku':
          await _showDanmakuSettings();
        case 'subtitleSize':
          await showSurface<void>(
            context,
            playerMenu: true,
            (_) => SubtitleSizeMenu(store: session.store),
          );
        case 'subtitleSearch':
          final owner = session;
          await showSurface<void>(
            context,
            playerMenu: true,
            (_) => SubtitleSearch(session: owner),
          );
        case 'secondarySubtitles':
          await act(() => session.chooseSecondary(chosen.value as TrackOption));
        case 'subtitleImport':
          final owner = session;
          await act(() async {
            final document = await SubtitleImport.pick();
            if (document == null) return;
            if (!mounted ||
                exiting ||
                session != owner ||
                owner.closed ||
                owner.api.session != owner.account) {
              await document.close();
              return;
            }
            await owner.attachSubtitle(document);
          });
        case 'subtitles':
        case 'audio':
          await act(
            () => session.chooseTrack(
              chosen.pane == 'subtitles',
              chosen.value as TrackOption,
            ),
          );
        case 'rate':
          await act(
            () => session.setSpeed(
              chosen.value as double,
              source: SpeedChangeSource.menu,
            ),
          );
        case 'disc':
          await discMenu(selectedPlaylist: chosen.value as int);
        case 'intro':
          final owner = session;
          await showSurface<void>(
            context,
            playerMenu: true,
            anchor: menuAnchor('root'),
            anchorProvider: () => mounted ? menuAnchor('root') : null,
            toggleAnchor: true,
            (_) => Theme(
              data: playerTheme(context),
              child: IntroEditor(session: owner),
            ),
          );
      }
    }
    scheduleHide();
  }

  @override
  Widget build(BuildContext context) {
    _builtState = _pageState;
    final noticeOwner = session;
    final noticeText = sourceNotice, pendingFormat = _pendingFormat;
    final state = session.backend.snapshot;
    final backend = session.backend;
    final duration = state.duration;
    final danmaku = _danmakuPrefs;
    final createDanmakuSource = widget.createDanmakuSource;
    final currentMetadata = session.currentMetadata;
    final lateEpisode = identical(_danmakuMetadataOwner, session)
        ? _danmakuEpisode
        : null;
    final danmakuItem = lateEpisode == null || lateEpisode.id != session.item.id
        ? currentMetadata
        : MediaItem({
            ...currentMetadata.data,
            for (final field in [
              'SeriesName',
              'ParentIndexNumber',
              'IndexNumber',
              'AbsoluteEpisodeNumber',
              'RunTimeTicks',
            ])
              if (lateEpisode.data[field] != null)
                field: lateEpisode.data[field],
          });
    final speedFeedback = boosted && session.ready && session.error == null;
    final feedback =
        overlay ??
        (speedFeedback
            ? '${session.speed.toStringAsFixed(session.speed == session.speed.roundToDouble() ? 0 : 2).replaceFirst(RegExp(r'0$'), '')}倍速'
            : null);
    final showingSpeed = overlay == null && speedFeedback;
    final showingLevel =
        overlay == 'brightness-level' || overlay == 'volume-level';
    final chromeVisible =
        !exiting &&
        !locked &&
        !boosted &&
        (controls || session.loading || session.error != null);
    _syncFrameRateHint(controlsVisible: chromeVisible);
    playerStatus.setKeepRateWarm(
      session.ready &&
          session.backend.snapshot.playing &&
          !session.completed &&
          foreground &&
          !session.background &&
          !exiting &&
          !session.closed &&
          session.error == null,
    );
    playerStatus.setActive(
      foreground &&
          !session.background &&
          !exiting &&
          chromeVisible &&
          (ModalRoute.of(context)?.isCurrent ?? true),
    );
    return PopScope(
      // Only leave()'s final Navigator.pop removes this route. A repeated
      // system back must not bypass asynchronous save/surface/orientation work.
      canPop: false,
      onPopInvokedWithResult: (didPop, _) {
        if (!didPop) leave();
      },
      child: Theme(
        data: playerTheme(context),
        child: Scaffold(
          backgroundColor: Colors.black,
          body: Listener(
            onPointerDown: (event) => _touchPointers.add(event.pointer),
            onPointerUp: (event) => _touchPointers.remove(event.pointer),
            onPointerCancel: (event) {
              _touchPointers.remove(event.pointer);
              // An accepted Flutter drag can finish via onDragEnd even for a
              // raw pointer cancellation. Clear its preview before that call.
              if (_seekDragActive || _levelDragActive) {
                setState(() {
                  _seekDragActive = false;
                  _levelDragActive = _seekDirectionFirm = false;
                  scrub = null;
                  overlay = null;
                });
              }
            },
            child: LayoutBuilder(
              builder: (context, size) {
                _videoViewport = size.biggest;
                resizeCanvas(size);
                return Stack(
                  fit: StackFit.expand,
                  children: [
                    session.closed || exiting
                        ? const ColoredBox(color: Colors.black)
                        : KeyedSubtree(
                            // The pinned Video widget binds dimension streams in
                            // initState. A replacement backend needs a new view.
                            key: ObjectKey(session.backend),
                            child: session.backend.view(fit),
                          ),
                    if (!session.ready ||
                        session.loading ||
                        exiting ||
                        switching ||
                        retrying)
                      const ColoredBox(
                        key: Key('player-opening-cover'),
                        color: Colors.black,
                      ),
                    if (createDanmakuSource != null &&
                        danmaku.enabled &&
                        foreground &&
                        session.ready &&
                        !session.loading &&
                        !session.closed &&
                        session.error == null &&
                        !exiting &&
                        !switching &&
                        !retrying &&
                        session.api.session == session.account)
                      RepaintBoundary(
                        key: _danmakuBoundaryKey,
                        child: DanmakuOverlay(
                          key: ValueKey((session, "danmaku")),
                          createSource: createDanmakuSource,
                          preferences: danmaku,
                          controller: _danmakuController,
                          session: session,
                          identity: danmakuIdentity(
                            danmakuItem,
                            duration,
                            continuous: lateEpisode != null && _danmakuContinuous,
                          ),
                          compatible: DanmakuSources.compatibleAddress(
                            danmaku.compatible,
                          ),
                          status: _danmakuStatus,
                        ),
                      ),
                    GestureDetector(
                      key: const Key('player-touch-surface'),
                      behavior: locked
                          ? HitTestBehavior.opaque
                          : HitTestBehavior.translucent,
                      onTap: () {
                        setState(() {
                          if (locked) {
                            unlockVisible = !unlockVisible;
                          } else {
                            controls = !controls;
                          }
                          overlay = null;
                        });
                        scheduleHide();
                      },
                      onDoubleTap: locked || !_playbackInteractive
                          ? null
                          : () => act(_doubleTapPlayback),
                      onLongPressStart: (details) {
                        if (!locked &&
                            _playbackInteractive &&
                            session.canChangeSpeed &&
                            !exiting &&
                            !switching) {
                          final holdSpeed = session.store.holdSpeed.toDouble();
                          setState(() => overlay = null);
                          act(() => session.beginSpeedHold(holdSpeed));
                        }
                      },
                      onLongPressEnd: (_) {
                        if (boosted) {
                          act(() => restoreRate(SpeedChangeSource.holdEnd));
                        }
                      },
                      onLongPressCancel: () {
                        if (boosted) {
                          act(() => restoreRate(SpeedChangeSource.holdCancel));
                        }
                      },
                      onHorizontalDragDown: (details) => _beginSurfaceDrag(
                        details.localPosition,
                        size.maxWidth,
                      ),
                      onVerticalDragDown: (details) => _beginSurfaceDrag(
                        details.localPosition,
                        size.maxWidth,
                      ),
                      onHorizontalDragStart: (details) {
                        if (locked ||
                            (!_playbackInteractive && !_levelsInteractive)) {
                          return;
                        }
                        _seekDragActive = _playbackInteractive;
                        levelStart = leftSide ? brightness : volume;
                        final total =
                            details.localPosition - _surfaceDragOrigin;
                        _seekDirectionFirm =
                            total.dx.abs() >= _seekFirmDistance &&
                            total.dx.abs() >= total.dy.abs() * 1.5;
                        hideTimer?.cancel();
                        dragStart = session.position;
                        dragDx = 0;
                      },
                      onHorizontalDragUpdate: (details) {
                        if (locked) return;
                        final total =
                            details.localPosition - _surfaceDragOrigin;
                        // Initial lateral drift can win Flutter's horizontal
                        // arena before a fine vertical adjustment becomes clear.
                        // A vertical intent never turns back into a seek.
                        if (_levelDragActive ||
                            (!_seekDirectionFirm &&
                                total.dy.abs() >= kTouchSlop &&
                                total.dy.abs() >= total.dx.abs() * .8 &&
                                _levelsInteractive)) {
                          final dy =
                              total.dy.sign *
                              (total.dy.abs() - kTouchSlop).clamp(
                                0.0,
                                double.infinity,
                              );
                          _applyLevelDrag(dy, size.maxHeight);
                          return;
                        }
                        if (total.dx.abs() >= _seekFirmDistance &&
                            total.dx.abs() >= total.dy.abs() * 1.5) {
                          _seekDirectionFirm = true;
                        }
                        if (locked ||
                            !_seekDragActive ||
                            !_playbackInteractive ||
                            duration == Duration.zero) {
                          return;
                        }
                        dragDx += details.delta.dx;
                        final delta = (dragDx / size.maxWidth * 120000).round();
                        setState(() {
                          scrub = Duration(
                            milliseconds: (dragStart.inMilliseconds + delta)
                                .clamp(0, duration.inMilliseconds),
                          );
                          overlay = clockText(scrub!);
                        });
                      },
                      onHorizontalDragEnd: (_) {
                        if (_levelDragActive) {
                          _finishLevelDrag();
                          return;
                        }
                        final accepted = _seekDragActive;
                        _seekDragActive = false;
                        if (locked) return;
                        if (scrub != null) {
                          final target = scrub!;
                          final commit =
                              accepted &&
                              dragDx.abs() >= _seekCommitDistance &&
                              _playbackInteractive;
                          setState(() {
                            scrub = null;
                            overlay = commit ? clockText(target) : null;
                          });
                          if (commit) {
                            act(
                              () => session.seek(
                                target,
                                source: SeekSource.gesture,
                              ),
                            );
                            scheduleOverlayHide();
                          }
                        }
                        scheduleHide();
                      },
                      onHorizontalDragCancel: () => setState(() {
                        _seekDragActive = false;
                        _levelDragActive = _seekDirectionFirm = false;
                        scrub = null;
                        overlay = null;
                      }),
                      onVerticalDragStart: (details) {
                        if (locked || !_levelsInteractive) return;
                        _levelDragActive = true;
                        _seekDragActive = false;
                        hideTimer?.cancel();
                        dragDy = 0;
                        levelStart = leftSide ? brightness : volume;
                      },
                      onVerticalDragUpdate: (details) {
                        if (locked || !_levelsInteractive) return;
                        _applyLevelDrag(
                          dragDy + details.delta.dy,
                          size.maxHeight,
                        );
                      },
                      onVerticalDragEnd: (_) {
                        _finishLevelDrag();
                      },
                      onVerticalDragCancel: () => setState(() {
                        _levelDragActive = false;
                        overlay = null;
                      }),
                    ),
                    ListenableBuilder(
                      listenable: _positionRefresh,
                      builder: (context, _) => PlayerChrome(
                        statusController: playerStatus,
                        locked: locked,
                        unlockVisible: unlockVisible,
                        onLock: locked || (!exiting && session.error == null)
                            ? toggleLock
                            : null,
                        onScreenshot:
                            Platform.isAndroid &&
                                backend is MpvBackend &&
                                _playbackInteractive &&
                                foreground &&
                                !retrying
                            ? _saveVideoScreenshot
                            : null,
                        onPip:
                            Platform.isAndroid &&
                                InterfacePreferences(
                                  session.store.prefs,
                                ).pipEnabled &&
                                _playbackInteractive &&
                                !locked &&
                                !inPip
                            ? () {
                                final aspect = backend is VideoGeometryBackend
                                    ? (backend as VideoGeometryBackend)
                                          .videoAspectRatio
                                    : null;
                                hideTimer?.cancel();
                                setState(() => controls = false);
                                unawaited(
                                  Device.enterPictureInPicture(
                                    aspectRatio: aspect,
                                  ),
                                );
                              }
                            : null,
                        menuAnchors: menuAnchors,
                        title: playbackTitle(session.item),
                        episode: session.item.type == 'Episode',
                        accountLabel:
                            '${accountName(session.account)} · ${accountServer(session.account)}',
                        visible: !inPip && chromeVisible,
                        ready:
                            session.ready &&
                            !session.loading &&
                            session.error == null,
                        playing: state.playing,
                        position: scrub ?? session.position,
                        duration: duration,
                        onBack: exiting || switching ? null : leave,
                        onPrevious: switching || neighbors.previous == null
                            ? null
                            : () {
                                if (!locked) switchEpisode(neighbors.previous!);
                              },
                        onNext: switching || neighbors.next == null
                            ? null
                            : () {
                                if (!locked) switchEpisode(neighbors.next!);
                              },
                        onDanmakuSettings:
                            createDanmakuSource != null &&
                                {'Movie', 'Episode'}.contains(danmakuItem.type)
                            ? _showDanmakuSettings
                            : null,
                        danmakuFeatured: danmaku.appearance.featured,
                        onDanmakuFeatured: danmaku.enabled
                            ? () {
                                final look = _danmakuPrefs.appearance;
                                _changeDanmaku(
                                  _danmakuPrefs.copyWith(
                                    appearance: look.update(
                                      featured: !look.featured,
                                    ),
                                  ),
                                );
                                scheduleHide();
                              }
                            : null,
                        onInfo: showInfo,
                        onFit: toggleFit,
                        filled: fit == BoxFit.cover,
                        onAudio: () => playerMenu('audio'),
                        onSubtitles: () => playerMenu('subtitles'),
                        onEpisodes:
                            widget.createSessionForItem != null &&
                                session.item.type == 'Episode' &&
                                !switching
                            ? showEpisodes
                            : null,
                        onRate: session.canOpenSpeedMenu
                            ? () => playerMenu('rate')
                            : null,
                        speed: session.speed,
                        onToggle: () => act(toggle),
                        onSeekBack: () {
                          if (locked) return;
                          act(
                            () => session.seek(
                              session.position - const Duration(seconds: 10),
                              source: SeekSource.skip,
                            ),
                          );
                        },
                        onSeekForward: () {
                          if (locked) return;
                          act(
                            () => session.seek(
                              session.position + const Duration(seconds: 10),
                              source: SeekSource.skip,
                            ),
                          );
                        },
                        onMenu: playerMenu,
                        onScrubStart: () {
                          if (!locked) hideTimer?.cancel();
                        },
                        onScrub: (value) {
                          if (!locked) {
                            setState(
                              () =>
                                  scrub = Duration(milliseconds: value.round()),
                            );
                          }
                        },
                        onScrubEnd: (value) {
                          if (locked) return;
                          setState(() => scrub = null);
                          act(
                            () => session.seek(
                              Duration(milliseconds: value.round()),
                              source: SeekSource.slider,
                            ),
                          );
                          scheduleHide();
                        },
                        warning:
                            operationError ??
                            session.trackSelection?.warning ??
                            session.audioBalanceWarning ??
                            neighborWarning,
                      ),
                    ),
                    if (session.loading || exiting || switching || retrying)
                      AbsorbPointer(
                        absorbing: switching,
                        child: PlaybackLoadingFeedback(
                          key: const Key('playback-opening-feedback'),
                          message: exiting
                              ? '正在保存进度'
                              : switching
                              ? '正在切换分集'
                              : retrying
                              ? '正在重新连接'
                              : session.openingMessage,
                        ),
                      ),
                    if (session.error != null && !retrying)
                      Center(
                        child: Container(
                          color: Colors.black87,
                          child: Column(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              MessagePanel(
                                session.error!,
                                retry: exiting ? null : retry,
                              ),
                              if (!exiting)
                                TextButton(
                                  onPressed: _showPlaybackReport,
                                  child: const Text('反馈播放问题'),
                                ),
                              if (!exiting &&
                                  session.route != null &&
                                  session.backend is DiscNavigationBackend)
                                TextButton(
                                  onPressed: discMenu,
                                  child: const Text('原盘读取方式'),
                                ),
                            ],
                          ),
                        ),
                      ),
                    if (state.buffering &&
                        session.ready &&
                        !session.completed &&
                        !session.closed &&
                        session.error == null &&
                        !session.loading &&
                        !exiting &&
                        !switching &&
                        !retrying &&
                        foreground &&
                        !session.background)
                      PlaybackBufferFeedback(
                        key: ValueKey(('buffer-feedback', session)),
                        detail: session.bufferHint,
                      ),
                    Positioned(
                      top: math.max(
                        MediaQuery.paddingOf(context).top +
                            (sourceNotice?.isNotEmpty == true ? 146 : 78),
                        size.maxHeight * .21,
                      ),
                      left: 24,
                      right: 24,
                      child: IgnorePointer(
                        child: Center(
                          child: AnimatedSwitcher(
                            duration: const Duration(milliseconds: 180),
                            reverseDuration: Duration.zero,
                            transitionBuilder: (child, animation) =>
                                FadeTransition(
                                  opacity: animation,
                                  child: child,
                                ),
                            child: showingLevel
                                ? PlaybackLevelFeedback(
                                    key: ValueKey(overlay),
                                    brightness: overlay == 'brightness-level',
                                    level: overlay == 'brightness-level'
                                        ? brightness
                                        : volume,
                                  )
                                : const SizedBox.shrink(),
                          ),
                        ),
                      ),
                    ),
                    if (_transportFeedback != null &&
                        !locked &&
                        _playbackInteractive)
                      IgnorePointer(
                        child: Center(
                          child: Icon(
                            _transportFeedback,
                            key: const Key('player-transport-feedback'),
                            color: Colors.white,
                            size: 56,
                            shadows: const [
                              Shadow(color: Colors.black87, blurRadius: 9),
                            ],
                          ),
                        ),
                      ),
                    if (feedback != null && !showingLevel)
                      IgnorePointer(
                        child: PlaybackFeedback(
                          text: feedback,
                          boosted: showingSpeed,
                          fit: fit,
                          aspectRatio: backend is VideoGeometryBackend
                              ? (backend as VideoGeometryBackend)
                                    .videoAspectRatio
                              : null,
                        ),
                      ),
                    if (_screenshotLabel != null && foreground && !locked)
                      Positioned(
                        right: 20,
                        bottom: 84,
                        child: SafeArea(
                          child: IgnorePointer(
                            child: Container(
                              key: const Key('screenshot-preview-card'),
                              padding: const EdgeInsets.all(6),
                              decoration: BoxDecoration(
                                color: const Color(0xE614181E),
                                borderRadius: BorderRadius.circular(14),
                                border: Border.all(
                                  color: Colors.white.withValues(alpha: 0.24),
                                  width: 0.9,
                                ),
                                boxShadow: [
                                  BoxShadow(
                                    color: Colors.black.withValues(alpha: 0.48),
                                    blurRadius: 16,
                                    offset: const Offset(0, 6),
                                  ),
                                ],
                              ),
                              child: Column(
                                mainAxisSize: MainAxisSize.min,
                                crossAxisAlignment: CrossAxisAlignment.end,
                                children: [
                                  if (_screenshotPreview
                                      case final preview?) ...[
                                    ClipRRect(
                                      borderRadius: BorderRadius.circular(9),
                                      child: Image.memory(
                                        preview,
                                        width: 144,
                                        height: 81,
                                        fit: BoxFit.cover,
                                        gaplessPlayback: true,
                                      ),
                                    ),
                                    const SizedBox(height: 5),
                                  ],
                                  Text(
                                    _screenshotLabel ?? '截图已保存',
                                    style: const TextStyle(
                                      color: Colors.white,
                                      fontSize: 11,
                                      fontWeight: FontWeight.w600,
                                    ),
                                  ),
                                ],
                              ),
                            ),
                          ),
                        ),
                      ),
                    if (sourceNotice?.isNotEmpty == true)
                      Positioned(
                        key: ObjectKey(session),
                        top: showingSpeed
                            ? math.max(
                                phoneValue(context, 40, 76),
                                MediaQuery.sizeOf(context).height * .10 + 28,
                              )
                            : phoneValue(context, 40, 76),
                        left: 20,
                        right: 20,
                        child: IgnorePointer(
                          child: SafeArea(
                            child: Align(
                              alignment: Alignment.topCenter,
                              child: SourceFormatNotice(
                                key: ValueKey((session, _pendingFormat)),
                                text: sourceNotice!,
                                suspended: state.buffering,
                                visible:
                                    session.ready &&
                                    !locked &&
                                    !session.completed &&
                                    session.error == null &&
                                    !exiting &&
                                    !switching &&
                                    !retrying,
                                onDone: () {
                                  if (mounted &&
                                      session == noticeOwner &&
                                      sourceNotice == noticeText &&
                                      _pendingFormat == pendingFormat) {
                                    setState(() {
                                      if (_pendingFormat) {
                                        sourceNotice = null;
                                      } else {
                                        dismissSourceNotice();
                                      }
                                    });
                                  }
                                },
                              ),
                            ),
                          ),
                        ),
                      ),
                    IgnorePointer(
                      ignoring: locked,
                      child: Opacity(
                        opacity: locked ? 0 : 1,
                        child: EpisodeActions(
                          key: ValueKey(('episode-actions', session)),
                          session: session,
                          next: neighbors.next,
                          enabled:
                              !exiting &&
                              !switching &&
                              !retrying &&
                              scrub == null &&
                              (ModalRoute.of(context)?.isCurrent ?? true),
                          controls: controls,
                          onNext: (item) =>
                              switchEpisode(item, automatic: true),
                        ),
                      ),
                    ),
                    ListenableBuilder(
                      listenable: session.store,
                      builder: (context, _) {
                        final next = neighbors.next;
                        final hasNext =
                            next != null && widget.createSessionForItem != null;
                        if (!session.completed ||
                            !session.ready ||
                            session.closed ||
                            session.error != null ||
                            session.loading ||
                            exiting ||
                            switching ||
                            retrying ||
                            !foreground ||
                            session.background ||
                            scrub != null ||
                            session.api.session != session.account ||
                            (session.store.autoNext && hasNext) ||
                            !(ModalRoute.of(context)?.isCurrent ?? true)) {
                          return const SizedBox.shrink();
                        }
                        final episode =
                            session.currentMetadata.type == 'Episode' ||
                            session.item.type == 'Episode';
                        final description = !episode
                            ? '可重播或返回'
                            : neighborsLoading
                            ? '正在读取下一集信息'
                            : neighborWarning != null
                            ? '下一集暂不可用，可返回选集重试'
                            : hasNext
                            ? '自动连播已关闭'
                            : '暂无下一集';
                        return IgnorePointer(
                          ignoring: locked,
                          child: Padding(
                            // Leave the existing connection/progress notice
                            // below the actions, including on short landscapes.
                            padding: const EdgeInsets.only(bottom: 120),
                            child: PlaybackEndedFeedback(
                              key: const Key('playback-ended-feedback'),
                              episode: episode,
                              description: description,
                              onReplay: locked ? null : () => act(toggle),
                              onNext: locked || next == null || !hasNext
                                  ? null
                                  : () => switchEpisode(next),
                            ),
                          ),
                        );
                      },
                    ),
                    Positioned(
                      bottom: 110,
                      left: 8,
                      right: 8,
                      child: IgnorePointer(
                        child: PlaybackConnectionNotice(
                          connection: session.api.connection,
                          warning: session.syncWarning ?? previousSyncWarning,
                        ),
                      ),
                    ),
                  ],
                );
              },
            ),
          ),
        ),
      ),
    );
  }
}
