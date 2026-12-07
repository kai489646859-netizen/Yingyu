import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart' show ScrollDirection;
import '../core/emby.dart';
import '../core/background_work.dart';
import '../core/browse_cache.dart';
import '../core/models.dart';
import 'poster.dart';
import 'people.dart';
import '../core/episode_bands.dart';
import 'episode_band_picker.dart';
import 'poster_art.dart';
import 'phone_cinema.dart';
import 'style.dart';
import 'surface.dart';
import '../core/personal_library.dart';
import 'personal_library.dart';
import '../core/store.dart';
import '../core/offline_downloads.dart';
import 'offline_batch_picker.dart';
import 'offline_translation.dart';
import 'watch_progress.dart';
import '../core/personal_sync.dart';
import 'poster_actions.dart';
import 'media_versions.dart';
import 'resource_tags.dart';
import '../core/video_labels.dart';

class DetailPage extends StatefulWidget {
  const DetailPage({
    super.key,
    required this.item,
    required this.api,
    required this.play,
    this.browse,
    this.resumeEpisode,
    this.watchedEpisode,
    this.personal,
    this.store,
    this.personalSync,
  });
  final MediaItem item;
  final PersonalLibrary? personal;
  final PersonalSync? personalSync;
  final AppStore? store;
  final EmbyClient api;
  final BrowseRepository? browse;
  final MediaItem? resumeEpisode;
  final Future<MediaItem?> Function(String)? watchedEpisode;
  final Future<void> Function(MediaItem, String?, bool) play;
  @override
  State<DetailPage> createState() => _DetailPageState();
}

class _DetailPageState extends State<DetailPage> with WidgetsBindingObserver {
  late final personalAccount = widget.api.session;
  MediaItem? item;
  List<MediaItem> seasons = [], episodes = [];
  String? error, episodeError, seasonError, season;
  final selectedSources = <String, String>{};
  final inspectedVideos = <(String, String), Json>{};
  bool busy = true, episodeBusy = false;
  bool episodesPaused = false;
  bool metadataBusy = true;
  String? metadataError;
  int generation = 0, episodeRange = 0;
  int detailGeneration = 0;
  int focusRevision = 0;
  late MediaItem? focusEpisode = widget.resumeEpisode;
  MediaItem? selectedEpisode;
  String? historyError;
  bool historyLoaded = false;
  late bool focusResume = widget.resumeEpisode != null;
  final episodeScroll = ScrollController();
  final rangeScroll = ScrollController();
  static const rangeWidth = 112.0;
  List<MediaItem>? _bandSource;
  EpisodeBands? _bands;
  EpisodeBands get bands {
    if (!identical(_bandSource, episodes)) {
      _bandSource = episodes;
      _bands = EpisodeBands(episodes);
    }
    return _bands!;
  }

  int get rangeCount => bands.count;
  void jumpRange(int band) {
    final entries = bands.inBand(band);
    if (entries.isNotEmpty) {
      jumpEpisode(entries.first);
    } else {
      setState(() => episodeRange = band);
      revealRange();
    }
  }

  double get episodeHeight =>
      116 * (MediaQuery.textScalerOf(context).scale(14) / 14).clamp(1, 2);

  EpisodeDisplay? get focusDisplay {
    final focus = focusEpisode;
    if (focus == null) return null;
    final match = episodes.where((item) => item.id == focus.id).firstOrNull;
    return focus.episodeDisplay(catalogue: match);
  }

  Future<void> _triggerOfflineDownload(MediaItem target) async {
    final store = widget.store;
    final account = personalAccount;
    if (store == null || account == null || widget.api.session != account) {
      return;
    }
    final manager = store.offlineDownloads;
    await manager.ensureLoaded();
    final sourceId = selectedSources[target.id];
    final existing = manager.taskForItem(
      account,
      target.id,
      sourceId: sourceId,
    );
    if (existing != null) {
      if (existing.isCompleted) {
        await play(target);
        return;
      }
      if (existing.isActive) {
        await manager.pause(existing.id);
        if (mounted) {
          ScaffoldMessenger.of(
            context,
          ).showSnackBar(const SnackBar(content: Text('已暂停离线下载')));
        }
        return;
      }
      await manager.resume(existing.id, widget.api, account);
      if (mounted) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(const SnackBar(content: Text('已继续断点续传')));
      }
      return;
    }
    if (target.type == 'Episode' &&
        (target.data['SeriesId']?.toString().isNotEmpty ?? false)) {
      if (!mounted) return;
      final choice = await showCupertinoModalPopup<String>(
        context: context,
        builder: (ctx) => CupertinoActionSheet(
          title: const Text('离线下载剧集'),
          message: Text(target.title),
          actions: [
            CupertinoActionSheetAction(
              onPressed: () => Navigator.pop(ctx, 'batch'),
              child: const Text('批量选集下载（支持按季 / 仅未看 / 区间）'),
            ),
            CupertinoActionSheetAction(
              onPressed: () => Navigator.pop(ctx, 'single'),
              child: const Text('仅下载本集'),
            ),
          ],
          cancelButton: CupertinoActionSheetAction(
            onPressed: () => Navigator.pop(ctx),
            child: const Text('取消'),
          ),
        ),
      );
      if (choice == null || !mounted) return;
      if (choice == 'batch') {
        await triggerSmartOfflineDownload(
          context: context,
          api: widget.api,
          store: store,
          account: account,
          item: target,
          initialSeasonId: target.data['SeasonId']?.toString(),
          anchorEpisodeId: target.id,
          preferBatch: true,
        );
        return;
      }
    }
    try {
      await manager.enqueue(
        api: widget.api,
        account: account,
        item: target,
        sourceId: sourceId,
      );
      if (mounted) {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(content: Text('已加入离线下载：${target.title}（可在账户页管理）')),
        );
      }
    } catch (e) {
      if (mounted) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(SnackBar(content: Text(safeError(e))));
      }
    }
  }

  Widget? _offlineDownloadButton(
    MediaItem target, {
    required bool tablet,
    required bool enabled,
  }) {
    final store = widget.store;
    final account = personalAccount;
    if (store == null || account == null || widget.api.session != account) {
      return null;
    }
    return ListenableBuilder(
      listenable: store.offlineDownloads,
      builder: (context, _) {
        final task = store.offlineDownloads.taskForItem(
          account,
          target.id,
          sourceId: selectedSources[target.id],
        );
        final IconData icon;
        final String label;
        if (task == null) {
          icon = CupertinoIcons.arrow_down_circle;
          label = '下载';
        } else if (task.isCompleted) {
          icon = CupertinoIcons.checkmark_alt_circle_fill;
          label = '已离线';
        } else if (task.isActive) {
          icon = CupertinoIcons.pause_circle;
          final pct = task.progress;
          label = pct != null ? '下载中 ${(pct * 100).round()}%' : '下载中';
        } else {
          icon = CupertinoIcons.arrow_down_circle;
          label = task.status == OfflineDownloadStatus.failed ? '重试下载' : '继续下载';
        }
        final fg = accentColor(context);
        return CupertinoButton(
          key: const Key('detail-offline-download'),
          padding: EdgeInsets.zero,
          minimumSize: tablet ? const Size(48, 48) : const Size(40, 40),
          onPressed: enabled ? () => _triggerOfflineDownload(target) : null,
          child: LiquidGlassButtonSurface(
            radius: tablet ? 24 : 18,
            enabled: enabled,
            padding: tablet
                ? const EdgeInsets.symmetric(horizontal: 18, vertical: 13)
                : const EdgeInsets.symmetric(horizontal: 14, vertical: 8),
            child: Row(
              mainAxisSize: MainAxisSize.min,
              children: [
                Icon(icon, size: tablet ? 15 : 14, color: fg),
                SizedBox(width: tablet ? 7 : 6),
                Text(
                  label,
                  style: TextStyle(
                    fontSize: tablet ? 14 : 13.5,
                    fontWeight: FontWeight.w600,
                    color: fg,
                  ),
                ),
              ],
            ),
          ),
        );
      },
    );
  }

  String? preferredSeason(List<MediaItem> values) {
    final target = focusEpisode;
    if (!focusResume || target == null) return null;
    return values
            .where((s) => s.id == target.data['SeasonId'])
            .firstOrNull
            ?.id ??
        values
            .where(
              (s) =>
                  s.data['IndexNumber'] != null &&
                  s.data['IndexNumber'] == target.data['ParentIndexNumber'],
            )
            .firstOrNull
            ?.id;
  }

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    widget.store?.completions.addListener(progressChanged);
    episodeScroll.addListener(trackRange);
    item =
        widget.browse?.peek('detail:${widget.item.id}')?.items.firstOrNull ??
        (widget.item.series ? widget.item : null);
    seasons = widget.browse?.peek('seasons:${widget.item.id}')?.items ?? [];
    season =
        preferredSeason(seasons) ??
        focusEpisode?.data['SeasonId']?.toString() ??
        seasons.firstOrNull?.id;
    if (season != null) {
      final cached = widget.browse?.peek(
        BrowseRepository.episodeCatalogueKey(widget.item.id, season!),
      );
      episodes = List.of(cached?.items ?? []);
    }
    if (item?.series == true && season != null && focusEpisode != null) {
      unawaited(loadEpisodes(reset: true));
    }
    unawaited(load());
  }

  @override
  void dispose() {
    widget.store?.completions.removeListener(progressChanged);
    tabs.dispose();
    episodeScroll.dispose();
    rangeScroll.dispose();
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  void progressChanged() {
    if (mounted) setState(() {});
  }

  MediaItem episodeProgress(MediaItem entry) {
    final history = focusEpisode;
    if (history == null || history.id != entry.id) return entry;
    final latest = object(history.data['UserData']);
    if (!latest.containsKey('Played') &&
        !latest.containsKey('PlaybackPositionTicks')) {
      return entry;
    }
    final previous = object(entry.data['UserData']);
    final latestAt = DateTime.tryParse('${latest['LastPlayedDate']}');
    final previousAt = DateTime.tryParse('${previous['LastPlayedDate']}');
    if (latestAt != null &&
        previousAt != null &&
        previousAt.isAfter(latestAt)) {
      return entry;
    }
    return MediaItem({
      ...entry.data,
      'UserData': latest,
      if (entry.watchDuration <= Duration.zero &&
          history.watchDuration > Duration.zero)
        'RunTimeTicks': ticks(history.watchDuration),
    });
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed &&
        !busy &&
        !episodeBusy &&
        ModalRoute.of(context)?.isCurrent == true) {
      unawaited(load());
    }
  }

  Future<void> load({bool force = false}) async {
    final revision = ++detailGeneration;
    final focusIntent = focusRevision;
    final personalRevision = widget.personalSync?.revision;
    setState(() {
      busy = true;
      error = null;
      seasonError = null;
      episodesPaused = false;
      metadataBusy = true;
      metadataError = null;
    });
    try {
      // Keep the existing queue, but enqueue detail before optional panels so
      // slow seasons/history cannot delay the first cast/overview response.
      Future<(ItemPage?, Object?)> readSeasons() async {
        try {
          return (
            await (widget.browse?.seasons(widget.item.id) ??
                widget.api.seasons(widget.item.id)),
            null,
          );
        } catch (failure) {
          return (null, failure);
        }
      }

      final detailWork =
          widget.browse?.detail(widget.item.id, force: force) ??
          widget.api.browsingDetail(widget.item.id);
      final seasonWork = widget.item.series ? readSeasons() : null;
      Future<(MediaItem?, String?)> history() async {
        if (!widget.item.series) return (null, null);
        try {
          return (
            await (widget.watchedEpisode?.call(widget.item.id) ??
                    widget.api.lastWatchedEpisode(widget.item.id)) ??
                widget.resumeEpisode,
            null,
          );
        } on BackgroundPaused {
          return (focusEpisode, null);
        } catch (e) {
          return (focusEpisode, '观看记录读取失败：${safeError(e)}');
        }
      }

      String? earlyEpisodeSeason, earlyFocusId;
      final historyWork = history().then((result) {
        var (target, warning) = result;
        if (!mounted ||
            revision != detailGeneration ||
            widget.api.session != personalAccount) {
          return result;
        }
        if (widget.item.series &&
            widget.watchedEpisode == null &&
            widget.store != null &&
            personalAccount != null) {
          final local = widget.store!.completions.latest(
            personalAccount!,
            widget.item.id,
          );
          final remoteAt = DateTime.tryParse(
            '${object(target?.data['UserData'])['LastPlayedDate']}',
          );
          final localAt = DateTime.tryParse(
            '${object(local?.data['UserData'])['LastPlayedDate']}',
          );
          if (local != null &&
              localAt != null &&
              (remoteAt == null || localAt.isAfter(remoteAt))) {
            target = local;
          }
        }
        final move =
            target != null &&
            selectedEpisode == null &&
            focusIntent == focusRevision &&
            (force ||
                target.id != focusEpisode?.id ||
                (!historyLoaded && focusResume));
        final previous = season;
        setState(() {
          historyLoaded = true;
          historyError = warning;
          focusEpisode = target;
          if (move) {
            focusResume = true;
            if (splitDetail) detailTab = 1;
            final targetSeason = target!.data['SeasonId']?.toString() ?? '';
            if (targetSeason.isNotEmpty) season = targetSeason;
          }
        });
        if (move) {
          earlyFocusId = target.id;
          WidgetsBinding.instance.addPostFrameCallback((_) {
            if (mounted &&
                splitDetail &&
                focusIntent == focusRevision &&
                tabs.hasClients) {
              tabs.jumpToPage(1);
            }
          });
          if (season != null &&
              (force ||
                  previous != season ||
                  (!episodeBusy && episodes.isEmpty))) {
            earlyEpisodeSeason = season;
            unawaited(loadEpisodes(reset: true, force: force));
          } else if (focusResume && episodes.isNotEmpty) {
            final at = episodes.indexWhere((e) => e.id == target!.id);
            if (at >= 0) {
              if (!episodeBusy) focusResume = false;
              jumpEpisode(at);
            }
          }
        }
        return (target, warning);
      });
      final detail = await detailWork;
      if (!mounted ||
          revision != detailGeneration ||
          widget.api.session != personalAccount) {
        return;
      }
      // Publish display metadata independently of season/history requests.
      // A failed optional panel must not hide a successfully read cast.
      setState(() {
        item = detail;
        metadataBusy = false;
      });
      final seasonResult = detail.series
          ? await (seasonWork ?? readSeasons())
          : (null, null);
      if (seasonResult.$2 is BackgroundPaused) {
        if (mounted && revision == detailGeneration) {
          setState(() => episodesPaused = true);
        }
        return;
      }
      final seasonFailure = seasonResult.$2;
      final values = seasonResult.$1?.items ?? seasons;
      if (!mounted ||
          revision != detailGeneration ||
          widget.api.session != personalAccount) {
        return;
      }
      final sync = widget.personalSync;
      if (sync != null && sync.current && sync.revision == personalRevision) {
        sync.observed[detail.id] = detail;
      }
      var (target, warning) = await historyWork;
      if (!mounted ||
          revision != detailGeneration ||
          widget.api.session != personalAccount) {
        return;
      }
      // The supplied account-scoped resolver already compares both partial
      // viewing observations and EOF receipts. Do not overwrite its decision
      // with only the most recent completed episode.
      if (detail.series &&
          widget.watchedEpisode == null &&
          widget.store != null &&
          personalAccount != null) {
        try {
          final local = widget.store!.completions.latest(
            personalAccount!,
            detail.id,
          );
          final remoteDate = DateTime.tryParse(
            '${object(target?.data['UserData'])['LastPlayedDate']}',
          );
          final localDate = DateTime.tryParse(
            '${object(local?.data['UserData'])['LastPlayedDate']}',
          );
          if (local != null &&
              (remoteDate == null || localDate!.isAfter(remoteDate))) {
            target = local;
          }
        } catch (e) {
          warning = safeError(e);
        }
      }
      final moveFocus =
          detail.series &&
          target != null &&
          selectedEpisode == null &&
          focusIntent == focusRevision &&
          ((force && earlyFocusId != target.id) ||
              target.id != focusEpisode?.id ||
              (!historyLoaded && focusResume));
      final previousSeason = season;
      setState(() {
        historyLoaded = true;
        historyError = warning;
        focusEpisode = target;
        if (moveFocus) focusResume = true;
        if (moveFocus && splitDetail) detailTab = 1;
        item = detail;
        seasonError = seasonFailure == null
            ? null
            : '季列表读取失败：${safeError(seasonFailure)}';
        seasons = values;
        season =
            preferredSeason(values) ??
            (values.isEmpty
                ? seasonFailure == null
                      ? null
                      : season
                : values.any((value) => value.id == season)
                ? season
                : values.first.id);
      });
      if (moveFocus) {
        WidgetsBinding.instance.addPostFrameCallback((_) {
          if (mounted &&
              splitDetail &&
              focusIntent == focusRevision &&
              tabs.hasClients) {
            tabs.jumpToPage(1);
          }
        });
      }
      if (season != null) {
        if ((force && earlyEpisodeSeason != season) ||
            previousSeason != season ||
            (!episodeBusy && episodes.isEmpty)) {
          await loadEpisodes(reset: true, force: force);
        } else if (focusResume && episodes.isNotEmpty) {
          final at = episodes.indexWhere((e) => e.id == focusEpisode?.id);
          if (at >= 0) {
            if (!episodeBusy) focusResume = false;
            jumpEpisode(at);
          }
        }
      }
    } on BackgroundPaused {
      // Playback/background suspension cancels optional browsing. Keep the
      // last successful display until the existing resume path reloads it.
      if (mounted && revision == detailGeneration) {
        setState(() => episodesPaused = true);
      }
    } catch (e) {
      if (mounted && revision == detailGeneration) {
        setState(() {
          error = safeError(e);
          if (metadataBusy) metadataError = safeError(e);
          metadataBusy = false;
        });
      }
    } finally {
      if (mounted && revision == detailGeneration) setState(() => busy = false);
    }
  }

  Future<void> loadEpisodes({bool reset = false, bool force = false}) async {
    if (season == null || (episodeBusy && !reset)) return;
    final seriesId = item!.id, seasonId = season!;
    if (reset) {
      generation++;
      episodes = List.of(
        widget.browse
                ?.peek(BrowseRepository.episodeCatalogueKey(seriesId, seasonId))
                ?.items ??
            [],
      );
    }
    final revision = generation;
    setState(() {
      episodeBusy = true;
      episodeError = null;
      episodesPaused = false;
    });
    if (focusResume) {
      final cachedAt = episodes.indexWhere((e) => e.id == focusEpisode?.id);
      if (cachedAt >= 0) {
        // This is provisional: a cached season may have fewer following rows.
        // Resolve the same watched ID again once the current catalogue arrives.
        jumpEpisode(cachedAt);
      }
    }
    try {
      bool allowed() =>
          mounted &&
          revision == generation &&
          widget.api.session == personalAccount;
      final page =
          await (widget.browse?.episodeCatalogue(
                seriesId,
                seasonId,
                force: force,
                allowed: allowed,
              ) ??
              widget.api.episodeCatalogue(
                seriesId,
                seasonId,
                allowed: allowed,
              ));
      if (!mounted ||
          revision != generation ||
          widget.api.session != personalAccount) {
        return;
      }
      setState(() {
        episodes = List.of(page.items);
      });
      if (focusResume) {
        focusResume = false;
        final at = episodes.indexWhere((e) => e.id == focusEpisode?.id);
        if (at >= 0) {
          jumpEpisode(at);
        }
      }
    } on BackgroundPaused {
      // A cancelled catalogue is incomplete, rather than a failed response.
      if (mounted && revision == generation) {
        setState(() => episodesPaused = true);
      }
    } catch (e) {
      if (mounted && revision == generation) {
        setState(() => episodeError = safeError(e));
      }
    } finally {
      if (mounted && revision == generation) {
        setState(() => episodeBusy = false);
      }
    }
  }

  void revealRange() {
    if (!rangeScroll.hasClients) return;
    final position = rangeScroll.position;
    final start = episodeRange * rangeWidth;
    final end = start + rangeWidth;
    if (start < position.pixels ||
        end > position.pixels + position.viewportDimension) {
      rangeScroll.jumpTo(
        (start - (position.viewportDimension - rangeWidth) / 2).clamp(
          0,
          position.maxScrollExtent,
        ),
      );
    }
  }

  void trackRange() {
    if (!mounted || episodes.isEmpty || !episodeScroll.hasClients) return;
    final at =
        ((episodeScroll.offset - 8).clamp(0, double.infinity) / episodeHeight)
            .floor();
    final next = bands.bandOf(at.clamp(0, episodes.length - 1));
    if (next == episodeRange) return;
    setState(() => episodeRange = next);
    revealRange();
  }

  void jumpEpisode(int index, {int attempt = 0}) {
    if (!splitDetail && detailTab == 0) {
      pendingEpisodeIndex = index;
      return;
    }
    final revision = generation;
    final intent = focusRevision;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted ||
          revision != generation ||
          intent != focusRevision ||
          index >= episodes.length) {
        return;
      }
      // A phone's episode tab can be attached before its first visible layout.
      // Resolve the scroll extent in that next layout rather than animating 0.
      if (!episodeScroll.hasClients ||
          !episodeScroll.position.hasContentDimensions ||
          episodeScroll.position.viewportDimension <= 0) {
        if (attempt < 3) {
          jumpEpisode(index, attempt: attempt + 1);
          WidgetsBinding.instance.scheduleFrame();
        }
        return;
      }
      final target = (8 + index * episodeHeight).clamp(
        0,
        episodeScroll.position.maxScrollExtent,
      );
      setState(() {
        pendingEpisodeIndex = null;
        locatingEpisode = true;
      });
      unawaited(
        episodeScroll
            .animateTo(
              target.toDouble(),
              duration: const Duration(milliseconds: 360),
              curve: Curves.easeOutCubic,
            )
            .whenComplete(() {
              if (mounted &&
                  revision == generation &&
                  intent == focusRevision) {
                setState(() => locatingEpisode = false);
              }
            }),
      );
      // Near the season end the list cannot scroll the target all the way to
      // the top; still select its range and keep the highlighted row visible.
      setState(() => episodeRange = bands.bandOf(index));
      revealRange();
    });
  }

  MediaItem versionEntry(MediaItem entry) {
    final match = episodes.where((e) => e.id == entry.id).firstOrNull;
    if (match == null) return entry;
    return MediaItem({
      ...entry.data,
      if (match.data['MediaSources'] is List)
        'MediaSources': match.data['MediaSources'],
      if (match.data['MediaStreams'] is List)
        'MediaStreams': match.data['MediaStreams'],
    });
  }

  Json versionVideo(MediaItem entry) {
    final source =
        selectedSources[entry.id] ??
        playableVersions(entry).firstOrNull?['Id']?.toString();
    return inspectedVideos[(entry.id, source ?? '')] ??
        resourceVideo(entry, sourceId: source);
  }

  void rememberInspectedVideo(MediaItem entry, String source, Json video) {
    if (!mounted || widget.api.session != personalAccount) return;
    setState(() => inspectedVideos[(entry.id, source)] = video);
  }

  Future<void> chooseEpisodeVersion(MediaItem entry) async {
    if (openingEntry != null || widget.api.session != personalAccount) return;
    final choice = await showSurface<String>(
      context,
      (context) => SurfacePage(
        title: '选择资源版本',
        heightRatio: .5,
        child: SingleChildScrollView(
          padding: const EdgeInsets.all(16),
          child: MediaVersions(
            item: entry,
            sources: playableVersions(entry),
            selected: selectedSources[entry.id],
            onInspect: (id) => widget.api.inspectMediaSource(entry.id, id),
            onInspected: (id, video) =>
                rememberInspectedVideo(entry, id, video),
            onSelected: (id) {
              if (mounted && widget.api.session == personalAccount) {
                Navigator.pop(context, id);
              }
            },
          ),
        ),
      ),
    );
    if (mounted && widget.api.session == personalAccount && choice != null) {
      setState(() => selectedSources[entry.id] = choice);
    }
  }

  String rangeLabel(int index) => bands.labelAt(index);

  bool get canChooseEpisode =>
      openingEntry == null && widget.api.session == personalAccount;

  void selectEpisode(MediaItem entry) {
    if (!canChooseEpisode) return;
    setState(() {
      selectedEpisode = entry;
      focusRevision++;
      focusResume = false;
      pendingEpisodeIndex = null;
      locatingEpisode = false;
    });
  }

  Widget episodePlayButton(MediaItem entry, String title) => Semantics(
    label: '播放$title',
    child: CupertinoButton(
      key: ValueKey('detail-episode-play-${entry.id}'),
      padding: EdgeInsets.zero,
      minimumSize: const Size.square(44),
      onPressed: canChooseEpisode
          ? () {
              selectEpisode(entry);
              unawaited(play(entry));
            }
          : null,
      child: Icon(
        CupertinoIcons.play_circle,
        size: 24,
        color: secondaryColor(context),
      ),
    ),
  );

  Future<void> play(MediaItem entry, {bool fromBeginning = false}) async {
    if (openingEntry != null || widget.api.session != personalAccount) return;
    setState(() => openingEntry = entry);
    try {
      final versions = playableVersions(versionEntry(entry));
      final selected = selectedSources[entry.id];
      final sourceId =
          selected ??
          (versions.isEmpty ? null : versions.first['Id'].toString());
      await widget.play(entry, sourceId, fromBeginning);
    } finally {
      if (mounted) {
        setState(() {
          openingEntry = null;
          selectedEpisode = null;
        });
        unawaited(load(force: true));
      }
    }
  }

  Duration resumeOf(MediaItem entry) => personalAccount == null
      ? entry.resume
      : widget.store?.resume(personalAccount!, entry).position ?? entry.resume;

  bool splitDetail = false;
  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    splitDetail =
        wideLayout(context) ||
        (tabletCinemaOf(context) && MediaQuery.sizeOf(context).width >= 600);
    if (splitDetail && pendingEpisodeIndex != null) {
      jumpEpisode(pendingEpisodeIndex!);
    }
  }

  int detailTab = 0;
  int? pendingEpisodeIndex;
  bool locatingEpisode = false;
  MediaItem? openingEntry;
  late final tabs = PageController(initialPage: detailTab);

  @override
  Widget build(BuildContext context) {
    final entry = item ?? widget.item;
    final wide = wideLayout(context);
    final immersive = cinemaDetail(entry);
    final tabletBigScreen =
        tabletCinemaOf(context) && MediaQuery.sizeOf(context).width >= 600;
    return SurfacePage(
      title: 'Emby 详情',
      detail: true,
      immersiveDetail: immersive,
      immersiveAction: (immersive || tabletBigScreen)
          ? refreshProgressButton(floating: true)
          : null,
      prioritizeBackground: true,
      backgroundUrl: entry.backdropTag.isNotEmpty
          ? widget.api.imageUrl(entry, backdrop: true)
          : posterUrl(widget.api, entry),
      backgroundKind: entry.backdropTag.isNotEmpty
          ? PosterKind.artwork
          : PosterKind.poster,
      blurBackground: entry.backdropTag.isEmpty,
      child: busy && item == null
          ? const MessagePanel('正在读取详情', busy: true)
          : error != null && item == null
          ? MessagePanel(error!, retry: load)
          : tabletBigScreen
          ? tabletCinemaDetailBody(entry)
          : Column(
              children: [
                if (error != null)
                  Padding(
                    padding: const EdgeInsets.all(12),
                    child: Text(
                      '更新失败，显示本机缓存：$error',
                      style: const TextStyle(fontSize: 12),
                    ),
                  ),
                SizedBox(
                  height: 2,
                  child: busy
                      ? LinearProgressIndicator(
                          color: accentColor(context),
                          minHeight: 2,
                        )
                      : null,
                ),
                if (!immersive)
                  Padding(
                    padding: const EdgeInsets.fromLTRB(16, 12, 16, 0),
                    child: Row(
                      children: [
                        Expanded(
                          child: Text(
                            entry.title,
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(
                              fontSize: wide ? 28 : 22,
                              fontWeight: FontWeight.w700,
                              height: 1.15,
                            ),
                          ),
                        ),
                        const SizedBox(width: 12),
                        Icon(
                          CupertinoIcons.cloud,
                          size: 14,
                          color: secondaryColor(context),
                        ),
                        const SizedBox(width: 4),
                        Text(
                          'Emby',
                          style: TextStyle(
                            fontSize: 12,
                            color: secondaryColor(context),
                          ),
                        ),
                        refreshProgressButton(),
                        if (wide) const SizedBox(width: 28),
                      ],
                    ),
                  ),
                if (entry.series && !wide)
                  Padding(
                    padding: EdgeInsets.fromLTRB(
                      16,
                      immersive ? 48 : 12,
                      16,
                      8,
                    ),
                    child: CinemaGlassPanel(
                      radius: 22,
                      padding: const EdgeInsets.all(4),
                      child: Row(
                        children: [
                          for (final tab in const [
                            (0, '简介', CupertinoIcons.doc_text),
                            (1, '剧集', CupertinoIcons.list_bullet),
                          ])
                            Expanded(
                              child: Semantics(
                                selected: detailTab == tab.$1,
                                button: true,
                                child: CupertinoButton(
                                  padding: EdgeInsets.zero,
                                  minimumSize: const Size(0, 38),
                                  onPressed: () {
                                    setState(() => detailTab = tab.$1);
                                    tabs
                                        .animateToPage(
                                          tab.$1,
                                          duration: const Duration(
                                            milliseconds: 240,
                                          ),
                                          curve: Curves.easeOutCubic,
                                        )
                                        .then((_) {
                                          if (mounted && tab.$1 == 1) {
                                            revealEpisodeTarget();
                                          }
                                        });
                                  },
                                  child: detailTab == tab.$1
                                      ? LiquidGlassButtonSurface(
                                          tone: LiquidGlassButtonTone.selected,
                                          radius: 18,
                                          padding: const EdgeInsets.symmetric(
                                            vertical: 8,
                                          ),
                                          child: Row(
                                            mainAxisAlignment:
                                                MainAxisAlignment.center,
                                            children: [
                                              Icon(
                                                tab.$3,
                                                size: 15,
                                                color: glassSelectedForeground(context),
                                              ),
                                              const SizedBox(width: 6),
                                              Text(
                                                tab.$2,
                                                style: TextStyle(
                                                  fontSize: 13.5,
                                                  fontWeight: FontWeight.w700,
                                                  color: glassSelectedForeground(context),
                                                ),
                                              ),
                                            ],
                                          ),
                                        )
                                      : Padding(
                                          padding: const EdgeInsets.symmetric(
                                            vertical: 8,
                                          ),
                                          child: Row(
                                            mainAxisAlignment:
                                                MainAxisAlignment.center,
                                            children: [
                                              Icon(
                                                tab.$3,
                                                size: 15,
                                                color: secondaryColor(context),
                                              ),
                                              const SizedBox(width: 6),
                                              Text(
                                                tab.$2,
                                                style: TextStyle(
                                                  fontSize: 13.5,
                                                  fontWeight: FontWeight.w500,
                                                  color: secondaryColor(
                                                    context,
                                                  ),
                                                ),
                                              ),
                                            ],
                                          ),
                                        ),
                                ),
                              ),
                            ),
                        ],
                      ),
                    ),
                  ),
                Expanded(
                  child: entry.series
                      ? wide
                            ? Padding(
                                padding: const EdgeInsets.fromLTRB(
                                  14,
                                  6,
                                  14,
                                  14,
                                ),
                                child: Row(
                                  crossAxisAlignment:
                                      CrossAxisAlignment.stretch,
                                  children: [
                                    Expanded(flex: 11, child: info(entry)),
                                    const SizedBox(width: 14),
                                    Expanded(
                                      flex: 10,
                                      child: CinemaGlassPanel(
                                        radius: 22,
                                        child: episodePanel(),
                                      ),
                                    ),
                                  ],
                                ),
                              )
                            : PageView(
                                controller: tabs,
                                onPageChanged: (value) {
                                  setState(() => detailTab = value);
                                  if (value == 1) revealEpisodeTarget();
                                },
                                children: [info(entry), episodePanel()],
                              )
                      : info(entry),
                ),
              ],
            ),
    );
  }

  bool cinemaDetail(MediaItem entry) =>
      phoneCinemaOf(context) &&
      MediaQuery.orientationOf(context) == Orientation.portrait &&
      (entry.playable || entry.series);

  Widget refreshProgressButton({bool floating = false}) {
    final disabled =
        busy ||
        episodeBusy ||
        openingEntry != null ||
        widget.api.session != personalAccount;
    return CupertinoButton(
      key: const Key('refresh-watch-progress'),
      padding: floating
          ? EdgeInsets.zero
          : const EdgeInsets.symmetric(horizontal: 4),
      minimumSize: floating ? const Size(44, 44) : const Size(36, 36),
      onPressed: disabled ? null : () => load(force: true),
      child: Tooltip(
        message: '刷新 Emby 观看进度',
        child: LiquidGlassButtonSurface(
          circular: true,
          radius: floating ? 17 : 16,
          tone: floating
              ? LiquidGlassButtonTone.floating
              : LiquidGlassButtonTone.neutral,
          enabled: !disabled,
          child: SizedBox.square(
            dimension: floating ? 34 : 32,
            child: Icon(
              CupertinoIcons.refresh,
              size: floating ? 17 : 16,
              color: floating
                  ? (Theme.of(context).brightness == Brightness.dark
                        ? Colors.white
                        : const Color(0xFF1C2028))
                  : (disabled ? secondaryColor(context) : accentColor(context)),
            ),
          ),
        ),
      ),
    );
  }

  /// PC-aligned full-screen big-screen Detail stage for Android Tablet Cinema,
  /// preserving mobile touch ergonomics (48dp touch targets, single vertical flow).
  Widget tabletCinemaDetailBody(MediaItem entry) {
    final dark = Theme.of(context).brightness == Brightness.dark;
    final color = labelColor(context);
    final secondary = secondaryColor(context);
    final original = entry.data['OriginalTitle']?.toString() ?? '';
    final genres = (entry.data['Genres'] as List? ?? [])
        .map((e) => '$e')
        .toList();
    final artwork = posterUrl(widget.api, entry);
    final selection = selectedEpisode;
    final target = entry.playable
        ? entry
        : selection != null
        ? episodes.where((e) => e.id == selection.id).firstOrNull ?? selection
        : historyLoaded
        ? focusEpisode ?? episodes.firstOrNull
        : null;
    final resource = target == null ? null : versionEntry(target);
    final continuing =
        target != null &&
        (target.id == focusEpisode?.id || resumeOf(target) > Duration.zero);
    final episodeNumber = target?.id == focusEpisode?.id
        ? focusDisplay?.episode
        : target?.episodeDisplay().episode;
    final playLabel = openingEntry != null
        ? '正在打开'
        : target == null
        ? '正在准备播放信息'
        : continuing
        ? target.type == 'Episode' && episodeNumber != null
              ? '继续观看第 $episodeNumber 集'
              : '继续观看'
        : selection != null && episodeNumber != null
        ? '播放第 $episodeNumber 集'
        : '播放';
    final playDisabled = target == null || openingEntry != null;
    final metaParts = <String>[
      if (entry.year.isNotEmpty) entry.year,
      if (entry.duration.inMinutes > 0) '${entry.duration.inMinutes} 分钟',
      if ((entry.data['OfficialRating']?.toString() ?? '').isNotEmpty)
        entry.data['OfficialRating'].toString(),
    ];
    final bodyStyle = TextStyle(
      color: color.withValues(alpha: .88),
      fontSize: 14.5,
      height: 1.55,
    );
    final portrait = !wideLayout(context);
    final horizontalPad = portrait ? 28.0 : 48.0;
    final posterWidth = portrait ? 124.0 : 156.0;
    final posterHeight = portrait ? 186.0 : 234.0;
    final episodeStageHeight =
        (MediaQuery.sizeOf(context).height * (portrait ? 0.44 : 0.52)).clamp(
          320.0,
          520.0,
        );
    return Column(
      children: [
        if (error != null)
          Padding(
            padding: EdgeInsets.fromLTRB(horizontalPad, 8, horizontalPad, 4),
            child: Text(
              '更新失败，显示本机缓存：$error',
              style: const TextStyle(fontSize: 12),
            ),
          ),
        SizedBox(
          height: 2,
          child: busy
              ? LinearProgressIndicator(
                  color: accentColor(context),
                  minHeight: 2,
                )
              : null,
        ),
        Expanded(
          child: SingleChildScrollView(
            key: const PageStorageKey('detail-info'),
            physics: const BouncingScrollPhysics(),
            padding: EdgeInsets.fromLTRB(
              horizontalPad,
              entry.backdropTag.isNotEmpty
                  ? (MediaQuery.sizeOf(context).height *
                            (portrait ? 0.16 : 0.24))
                        .clamp(120.0, portrait ? 190.0 : 220.0)
                  : 52,
              horizontalPad,
              40,
            ),
            child: Center(
              child: ConstrainedBox(
                constraints: const BoxConstraints(maxWidth: 1180),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Row(
                      crossAxisAlignment: CrossAxisAlignment.end,
                      children: [
                        if (artwork != null)
                          Padding(
                            padding: EdgeInsets.only(right: portrait ? 20 : 28),
                            child: ClipRRect(
                              borderRadius: BorderRadius.circular(16),
                              child: SizedBox(
                                key: const Key('detail-poster'),
                                width: posterWidth,
                                height: posterHeight,
                                child: PosterActionRegion(
                                  item: entry,
                                  externalMenu:
                                      widget.personal != null &&
                                      widget.personalSync != null,
                                  detail: true,
                                  onChanged: () => load(force: true),
                                  child: Poster(url: artwork),
                                ),
                              ),
                            ),
                          ),
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text(
                                entry.title,
                                maxLines: 2,
                                overflow: TextOverflow.ellipsis,
                                style: TextStyle(
                                  fontSize: portrait ? 28 : 34,
                                  fontWeight: FontWeight.w800,
                                  height: 1.12,
                                  letterSpacing: -0.4,
                                  color: color,
                                ),
                              ),
                              if (original.isNotEmpty &&
                                  original != entry.title) ...[
                                const SizedBox(height: 6),
                                Text(
                                  original,
                                  maxLines: 1,
                                  overflow: TextOverflow.ellipsis,
                                  style: TextStyle(
                                    fontSize: 15,
                                    fontStyle: FontStyle.italic,
                                    color: secondary,
                                  ),
                                ),
                              ],
                              const SizedBox(height: 12),
                              Wrap(
                                spacing: 10,
                                runSpacing: 8,
                                crossAxisAlignment: WrapCrossAlignment.center,
                                children: [
                                  if (entry.rating.isNotEmpty)
                                    Row(
                                      mainAxisSize: MainAxisSize.min,
                                      children: [
                                        Icon(
                                          CupertinoIcons.star_fill,
                                          size: 15,
                                          color: dark
                                              ? const Color(0xFFFFD761)
                                              : const Color(0xFF9A6E00),
                                        ),
                                        const SizedBox(width: 4),
                                        Text(
                                          entry.rating,
                                          style: TextStyle(
                                            fontSize: 14.5,
                                            fontWeight: FontWeight.w700,
                                            color: color,
                                          ),
                                        ),
                                      ],
                                    ),
                                  for (final part in metaParts)
                                    Text(
                                      '·  $part',
                                      style: TextStyle(
                                        fontSize: 14,
                                        color: secondary,
                                      ),
                                    ),
                                  for (final genre in genres)
                                    Container(
                                      padding: const EdgeInsets.symmetric(
                                        horizontal: 10,
                                        vertical: 4,
                                      ),
                                      decoration: BoxDecoration(
                                        color: color.withValues(
                                          alpha: dark ? .10 : .07,
                                        ),
                                        borderRadius: BorderRadius.circular(12),
                                        border: Border.all(
                                          color: color.withValues(
                                            alpha: dark ? .18 : .14,
                                          ),
                                          width: .6,
                                        ),
                                      ),
                                      child: Text(
                                        genre,
                                        style: TextStyle(
                                          fontSize: 12.5,
                                          color: color.withValues(alpha: .86),
                                        ),
                                      ),
                                    ),
                                ],
                              ),
                              const SizedBox(height: 12),
                              ResourceTags(
                                key: const Key('detail-resource-tags'),
                                video:
                                    resource == null ||
                                        widget.api.session != personalAccount
                                    ? {}
                                    : versionVideo(resource),
                              ),
                              const SizedBox(height: 14),
                              KeyedSubtree(
                                key: const Key('detail-synopsis'),
                                child:
                                    widget.store != null &&
                                        personalAccount != null
                                    ? SynopsisTranslation(
                                        service: widget.store!.translation,
                                        account: personalAccount!,
                                        item: entry,
                                        style: bodyStyle,
                                        active: true,
                                        currentAccount: () =>
                                            widget.api.session ==
                                            personalAccount,
                                        backgroundWork:
                                            widget.api.backgroundWork,
                                      )
                                    : Text(
                                        entry.overview.isEmpty
                                            ? '暂无简介'
                                            : entry.overview,
                                        style: bodyStyle,
                                      ),
                              ),
                              const SizedBox(height: 22),
                              Wrap(
                                spacing: 12,
                                runSpacing: 10,
                                crossAxisAlignment: WrapCrossAlignment.center,
                                children: [
                                  CupertinoButton(
                                    key: const Key('synopsis-play'),
                                    padding: EdgeInsets.zero,
                                    minimumSize: const Size(156, 48),
                                    onPressed: playDisabled
                                        ? null
                                        : () => play(target),
                                    child: DecoratedBox(
                                      decoration: BoxDecoration(
                                        color: dark
                                            ? Colors.white.withValues(
                                                alpha: playDisabled
                                                    ? 0.35
                                                    : 0.96,
                                              )
                                            : const Color(
                                                0xFF141821,
                                              ).withValues(
                                                alpha: playDisabled
                                                    ? 0.35
                                                    : 0.94,
                                              ),
                                        borderRadius: BorderRadius.circular(24),
                                        boxShadow: [
                                          BoxShadow(
                                            color: Colors.black.withValues(
                                              alpha: dark ? 0.30 : 0.16,
                                            ),
                                            blurRadius: 16,
                                            offset: const Offset(0, 6),
                                          ),
                                        ],
                                      ),
                                      child: Padding(
                                        padding: const EdgeInsets.symmetric(
                                          horizontal: 26,
                                          vertical: 13,
                                        ),
                                        child: Row(
                                          mainAxisSize: MainAxisSize.min,
                                          children: [
                                            Icon(
                                              CupertinoIcons.play_fill,
                                              size: 16,
                                              color: dark
                                                  ? const Color(0xFF10131A)
                                                  : Colors.white,
                                            ),
                                            const SizedBox(width: 8),
                                            Text(
                                              playLabel,
                                              style: TextStyle(
                                                color: dark
                                                    ? const Color(0xFF10131A)
                                                    : Colors.white,
                                                fontSize: 15,
                                                fontWeight: FontWeight.w800,
                                              ),
                                            ),
                                          ],
                                        ),
                                      ),
                                    ),
                                  ),
                                  if (target != null && continuing)
                                    CupertinoButton(
                                      key: const Key('detail-restart'),
                                      padding: EdgeInsets.zero,
                                      minimumSize: const Size(48, 48),
                                      onPressed: playDisabled
                                          ? null
                                          : () => play(
                                              target,
                                              fromBeginning: true,
                                            ),
                                      child: LiquidGlassButtonSurface(
                                        radius: 24,
                                        enabled: !playDisabled,
                                        padding: const EdgeInsets.symmetric(
                                          horizontal: 18,
                                          vertical: 13,
                                        ),
                                        child: Row(
                                          mainAxisSize: MainAxisSize.min,
                                          children: [
                                            Icon(
                                              CupertinoIcons.restart,
                                              size: 15,
                                              color: color,
                                            ),
                                            const SizedBox(width: 7),
                                            Text(
                                              '从头播放',
                                              style: TextStyle(
                                                fontSize: 14,
                                                fontWeight: FontWeight.w600,
                                                color: color,
                                              ),
                                            ),
                                          ],
                                        ),
                                      ),
                                    ),
                                  if (target != null)
                                    ?_offlineDownloadButton(
                                      target,
                                      tablet: true,
                                      enabled: !playDisabled,
                                    ),
                                  if (widget.personal != null &&
                                      personalAccount != null &&
                                      widget.api.session == personalAccount)
                                    SaveMediaButtons(
                                      library: widget.personal!,
                                      account: personalAccount!,
                                      item: entry,
                                      sync: widget.personalSync,
                                      onChanged: () => load(force: true),
                                    ),
                                ],
                              ),
                              if (entry.playable) ...[
                                const SizedBox(height: 14),
                                WatchProgress(
                                  item: entry,
                                  account: personalAccount,
                                  store: widget.store,
                                ),
                              ],
                            ],
                          ),
                        ),
                      ],
                    ),
                    if (entry.series) ...[
                      const SizedBox(height: 28),
                      SizedBox(
                        height: episodeStageHeight,
                        child: CinemaGlassPanel(
                          radius: 22,
                          child: episodePanel(),
                        ),
                      ),
                    ],
                    if (resource != null &&
                        playableVersions(resource).isNotEmpty) ...[
                      const SizedBox(height: 20),
                      MediaVersions(
                        key: ValueKey(resource.id),
                        item: resource,
                        sources: playableVersions(resource),
                        selected: selectedSources[resource.id],
                        onInspect: (id) =>
                            widget.api.inspectMediaSource(resource.id, id),
                        onInspected: (id, video) =>
                            rememberInspectedVideo(resource, id, video),
                        enabled:
                            openingEntry == null &&
                            widget.api.session == personalAccount,
                        onSelected: (id) {
                          if (widget.api.session == personalAccount) {
                            setState(() => selectedSources[resource.id] = id);
                          }
                        },
                      ),
                    ],
                    if (objects(entry.data['People']).isNotEmpty) ...[
                      const SizedBox(height: 24),
                      PeopleRail(
                        api: widget.api,
                        people: objects(entry.data['People']),
                        onItem: (value) async {
                          final actionsScope = PosterActionsScope.maybeOf(
                            context,
                          );
                          await Navigator.push(
                            context,
                            CupertinoPageRoute<void>(
                              builder: (_) {
                                final page = DetailPage(
                                  item: value,
                                  api: widget.api,
                                  play: widget.play,
                                  browse: widget.browse,
                                  store: widget.store,
                                  personal: widget.personal,
                                  personalSync: widget.personalSync,
                                  watchedEpisode: widget.watchedEpisode,
                                );
                                if (actionsScope == null) return page;
                                return PosterActionsScope(
                                  sync: actionsScope.sync,
                                  preferences: actionsScope.preferences,
                                  feed: actionsScope.feed,
                                  onItem: actionsScope.onItem,
                                  onDownload: actionsScope.onDownload,
                                  enabled: actionsScope.enabled,
                                  child: page,
                                );
                              },
                            ),
                          );
                        },
                      ),
                    ],
                  ],
                ),
              ),
            ),
          ),
        ),
      ],
    );
  }

  void revealEpisodeTarget() {
    final at =
        pendingEpisodeIndex ??
        episodes.indexWhere((e) => e.id == focusEpisode?.id);
    if (at >= 0) jumpEpisode(at);
  }

  Widget info(MediaItem entry) {
    final phone = phoneLayout(context);
    final immersive = cinemaDetail(entry);
    final color = labelColor(context);
    final valueStyle = TextStyle(
      color: color.withValues(alpha: .85),
      fontSize: 13,
      height: 1.5,
    );
    final original = entry.data['OriginalTitle']?.toString() ?? '';
    final genres = (entry.data['Genres'] as List? ?? [])
        .map((e) => '$e')
        .toList();
    Widget row(String name, String value) => value.isEmpty
        ? const SizedBox.shrink()
        : Padding(
            padding: const EdgeInsets.only(bottom: 2),
            child: Text.rich(
              TextSpan(
                style: valueStyle.copyWith(height: 1.35),
                children: [
                  TextSpan(
                    text: '$name: ',
                    style: TextStyle(color: color, fontWeight: FontWeight.w600),
                  ),
                  TextSpan(text: value),
                ],
              ),
            ),
          );
    Widget synopsisText() => widget.store != null && personalAccount != null
        ? SynopsisTranslation(
            service: widget.store!.translation,
            account: personalAccount!,
            item: entry,
            style: valueStyle,
            active: !entry.series || wideLayout(context) || detailTab == 0,
            currentAccount: () => widget.api.session == personalAccount,
            backgroundWork: widget.api.backgroundWork,
          )
        : Text(
            entry.overview.isEmpty ? '暂无简介' : entry.overview,
            style: valueStyle,
          );
    // An explicit selection belongs to this detail view. Otherwise wait for
    // the verified history before offering the first episode.
    final selection = selectedEpisode;
    final target = entry.playable
        ? entry
        : selection != null
        ? episodes.where((e) => e.id == selection.id).firstOrNull ?? selection
        : historyLoaded
        ? focusEpisode ?? episodes.firstOrNull
        : null;
    final resource = target == null ? null : versionEntry(target);
    final continuing =
        target != null &&
        (target.id == focusEpisode?.id || resumeOf(target) > Duration.zero);
    final episodeNumber = target?.id == focusEpisode?.id
        ? focusDisplay?.episode
        : target?.episodeDisplay().episode;
    final playLabel = openingEntry != null
        ? '正在打开'
        : target == null
        ? '正在准备播放信息'
        : continuing
        ? target.type == 'Episode' && episodeNumber != null
              ? '继续观看第 $episodeNumber 集'
              : '继续观看'
        : selection != null && episodeNumber != null
        ? '播放第 $episodeNumber 集'
        : '播放';
    final playForeground = Theme.of(context).colorScheme.onSurface;
    Widget playButton() {
      final disabled = target == null || openingEntry != null;
      final radius = immersive ? 24.0 : 18.0;
      return Padding(
        padding: const EdgeInsets.only(top: 6),
        child: Align(
          alignment: immersive ? Alignment.center : Alignment.centerLeft,
          child: CupertinoButton(
            key: const Key('synopsis-play'),
            padding: EdgeInsets.zero,
            minimumSize: Size(
              immersive
                  ? (MediaQuery.sizeOf(context).width - 44).clamp(
                      0.0,
                      double.infinity,
                    )
                  : 0,
              immersive ? 48 : 36,
            ),
            onPressed: disabled ? null : () => play(target),
            child: LiquidGlassButtonSurface(
              tone: LiquidGlassButtonTone.primary,
              radius: radius,
              enabled: !disabled,
              child: ConstrainedBox(
                constraints: BoxConstraints(
                  minWidth: immersive
                      ? (MediaQuery.sizeOf(context).width - 44).clamp(
                          0.0,
                          double.infinity,
                        )
                      : 0,
                  minHeight: immersive ? 48 : 36,
                ),
                child: Padding(
                  padding: EdgeInsets.symmetric(
                    horizontal: immersive ? 18 : 14,
                    vertical: immersive ? 10 : 7,
                  ),
                  child: Row(
                    mainAxisSize: MainAxisSize.min,
                    mainAxisAlignment: MainAxisAlignment.center,
                    children: [
                      Icon(
                        CupertinoIcons.play_fill,
                        size: 14,
                        color: playForeground,
                      ),
                      const SizedBox(width: 6),
                      Flexible(
                        child: Text(
                          playLabel,
                          style: TextStyle(
                            color: playForeground,
                            fontSize: immersive ? 15 : 13,
                            fontWeight: FontWeight.w600,
                          ),
                          maxLines: 2,
                          overflow: TextOverflow.ellipsis,
                        ),
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ),
        ),
      );
    }

    final artwork = posterUrl(widget.api, entry);
    final posterHeight = phoneValue(context, 156.0, 195.0);
    final metadata = Column(
      key: const Key('phone-detail-metadata'),
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        if (!phone) ...[
          if (entry.rating.isNotEmpty) ...[
            Wrap(
              crossAxisAlignment: WrapCrossAlignment.center,
              children: [
                Text(
                  '评分: ',
                  style: valueStyle.copyWith(fontWeight: FontWeight.w600),
                ),
                for (var i = 0; i < 5; i++)
                  Icon(
                    (double.tryParse(entry.rating) ?? 0) >= (i + 1) * 2
                        ? CupertinoIcons.star_fill
                        : (double.tryParse(entry.rating) ?? 0) > i * 2
                        ? CupertinoIcons.star_lefthalf_fill
                        : CupertinoIcons.star,
                    size: 14,
                    color: Theme.of(context).brightness == Brightness.dark
                        ? const Color(0xFFFFD761)
                        : const Color(0xFF876000),
                  ),
                Text(
                  ' ${entry.rating}',
                  style: TextStyle(
                    color: Theme.of(context).brightness == Brightness.dark
                        ? const Color(0xFFFFD761)
                        : const Color(0xFF876000),
                    fontSize: 14,
                    fontWeight: FontWeight.bold,
                  ),
                ),
              ],
            ),
            const SizedBox(height: 6),
          ],
          if (genres.isNotEmpty) ...[
            const SizedBox(height: 8),
            Wrap(
              spacing: 8,
              runSpacing: 8,
              children: [
                for (final genre in genres)
                  Container(
                    padding: const EdgeInsets.symmetric(
                      horizontal: 10,
                      vertical: 4,
                    ),
                    decoration: BoxDecoration(
                      color: color.withValues(alpha: .08),
                      borderRadius: BorderRadius.circular(12),
                      border: Border.all(
                        color: color.withValues(alpha: .12),
                        width: .5,
                      ),
                    ),
                    child: Text(
                      genre,
                      style: TextStyle(
                        fontSize: 12,
                        color: secondaryColor(context),
                      ),
                    ),
                  ),
              ],
            ),
          ],
        ],
        if (phone) row('评分', entry.rating),
        row('年份', entry.year),
        row(
          '时长',
          entry.duration.inMinutes > 0 ? '${entry.duration.inMinutes} 分钟' : '',
        ),
        row('分级', entry.data['OfficialRating']?.toString() ?? ''),
        if (phone) row('类型', genres.join(' / ')),
      ],
    );
    final actions = Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        const SizedBox(height: 4),
        ResourceTags(
          key: const Key('detail-resource-tags'),
          video: resource == null || widget.api.session != personalAccount
              ? {}
              : versionVideo(resource),
        ),
        const SizedBox(height: 6),
        playButton(),
      ],
    );
    // Keep the established poster-aligned button at normal text size. When
    // text is enlarged, let the outer detail page scroll the full metadata.
    final details =
        artwork != null && MediaQuery.textScalerOf(context).scale(13) <= 13
        ? SizedBox(
            height: posterHeight,
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                Expanded(child: SingleChildScrollView(child: metadata)),
                actions,
              ],
            ),
          )
        : ConstrainedBox(
            constraints: BoxConstraints(minHeight: posterHeight),
            child: Column(
              mainAxisAlignment: MainAxisAlignment.spaceBetween,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [metadata, actions],
            ),
          );

    final synopsis = Padding(
      padding: const EdgeInsets.only(top: 16),
      child: CinemaGlassPanel(
        radius: 18,
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Container(
                  width: 3,
                  height: 14,
                  margin: const EdgeInsets.only(right: 8),
                  decoration: BoxDecoration(
                    color: accentColor(context),
                    borderRadius: BorderRadius.circular(2),
                  ),
                ),
                Text(
                  '剧情简介',
                  style: valueStyle.copyWith(
                    fontSize: 15,
                    fontWeight: FontWeight.w700,
                    color: labelColor(context),
                  ),
                ),
              ],
            ),
            const SizedBox(height: 10),
            KeyedSubtree(
              key: Key(phone ? 'phone-detail-synopsis' : 'detail-synopsis'),
              child: synopsisText(),
            ),
          ],
        ),
      ),
    );
    final content = Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        if (original.isNotEmpty && original != entry.title)
          Padding(
            padding: const EdgeInsets.only(bottom: 8),
            child: Text(
              original,
              style: valueStyle.copyWith(
                fontSize: 14,
                fontStyle: FontStyle.italic,
              ),
            ),
          ),
        if (widget.personal != null &&
            personalAccount != null &&
            widget.api.session == personalAccount)
          SaveMediaButtons(
            library: widget.personal!,
            account: personalAccount!,
            item: entry,
            sync: widget.personalSync,
            onChanged: () => load(force: true),
          ),
        if (!immersive)
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              if (artwork != null)
                Padding(
                  padding: const EdgeInsets.only(right: 16, bottom: 8),
                  child: ClipRRect(
                    borderRadius: BorderRadius.circular(
                      phoneValue(context, 13, 15),
                    ),
                    child: SizedBox(
                      key: const Key('detail-poster'),
                      width: phoneValue(context, 104, 130),
                      height: posterHeight,
                      child: PosterActionRegion(
                        item: entry,
                        externalMenu:
                            widget.personal != null &&
                            widget.personalSync != null,
                        detail: true,
                        onChanged: () => load(force: true),
                        child: Poster(url: artwork),
                      ),
                    ),
                  ),
                ),
              Expanded(child: details),
            ],
          ),
        if (resource != null && playableVersions(resource).isNotEmpty)
          MediaVersions(
            key: ValueKey(resource.id),
            item: resource,
            sources: playableVersions(resource),
            selected: selectedSources[resource.id],
            onInspect: (id) => widget.api.inspectMediaSource(resource.id, id),
            onInspected: (id, video) =>
                rememberInspectedVideo(resource, id, video),
            enabled:
                openingEntry == null && widget.api.session == personalAccount,
            onSelected: (id) {
              if (widget.api.session == personalAccount) {
                setState(() => selectedSources[resource.id] = id);
              }
            },
          ),
        if (immersive) synopsis,
        if (objects(entry.data['People']).isNotEmpty) ...[
          const SizedBox(height: 20),
          PeopleRail(
            api: widget.api,
            people: objects(entry.data['People']),
            onItem: (value) async {
              final actionsScope = PosterActionsScope.maybeOf(context);
              await Navigator.push(
                context,
                CupertinoPageRoute<void>(
                  builder: (_) {
                    final page = DetailPage(
                      item: value,
                      api: widget.api,
                      play: widget.play,
                      browse: widget.browse,
                      store: widget.store,
                      personal: widget.personal,
                      personalSync: widget.personalSync,
                      watchedEpisode: widget.watchedEpisode,
                    );
                    if (actionsScope == null) return page;
                    return PosterActionsScope(
                      sync: actionsScope.sync,
                      preferences: actionsScope.preferences,
                      feed: actionsScope.feed,
                      onItem: actionsScope.onItem,
                      onDownload: actionsScope.onDownload,
                      enabled: actionsScope.enabled,
                      child: page,
                    );
                  },
                ),
              );
            },
          ),
        ] else ...[
          const SizedBox(height: 20),
          const Text(
            '演职员',
            style: TextStyle(fontSize: 19, fontWeight: FontWeight.w600),
          ),
          const SizedBox(height: 12),
          Text(
            metadataBusy
                ? '正在读取演职员…'
                : metadataError != null
                ? '演职员读取失败，请重试'
                : 'Emby 未提供演职员信息',
            style: TextStyle(color: secondaryColor(context)),
          ),
          if (metadataError != null)
            CupertinoButton(
              onPressed: () => load(force: true),
              child: const Text('重试演职员'),
            ),
        ],
        if (entry.playable) ...[
          const SizedBox(height: 16),
          Wrap(
            spacing: 12,
            runSpacing: 8,
            crossAxisAlignment: WrapCrossAlignment.center,
            children: [
              if (resumeOf(entry) > Duration.zero)
                CupertinoButton(
                  padding: EdgeInsets.zero,
                  onPressed: () => play(entry, fromBeginning: true),
                  child: LiquidGlassButtonSurface(
                    radius: 18,
                    padding: const EdgeInsets.symmetric(
                      horizontal: 14,
                      vertical: 8,
                    ),
                    child: Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Icon(
                          CupertinoIcons.restart,
                          size: 14,
                          color: accentColor(context),
                        ),
                        const SizedBox(width: 6),
                        Text(
                          '从头播放',
                          style: TextStyle(
                            fontSize: 13.5,
                            fontWeight: FontWeight.w600,
                            color: accentColor(context),
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
              ?_offlineDownloadButton(
                entry,
                tablet: false,
                enabled: openingEntry == null,
              ),
            ],
          ),
          const SizedBox(height: 10),
          WatchProgress(
            item: entry,
            account: personalAccount,
            store: widget.store,
          ),
        ],
        if (!immersive) synopsis,
      ],
    );
    return SingleChildScrollView(
      key: const PageStorageKey('detail-info'),
      padding: immersive
          ? EdgeInsets.zero
          : EdgeInsets.symmetric(
              horizontal: phoneValue(context, 16, 22),
              vertical: 12,
            ),
      physics: const BouncingScrollPhysics(),
      child: immersive
          ? Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                PosterActionRegion(
                  item: entry,
                  externalMenu:
                      widget.personal != null && widget.personalSync != null,
                  detail: true,
                  onChanged: () => load(force: true),
                  child: PhoneCinemaDetailHeader(
                    item: entry,
                    artwork:
                        phoneHeroPortraitUrl(widget.api, entry) ??
                        resumeArtworkUrl(widget.api, entry),
                    logo: mediaLogoUrl(widget.api, entry),
                    actions: actions,
                  ),
                ),
                Padding(
                  padding: const EdgeInsets.fromLTRB(16, 0, 16, 20),
                  child: content,
                ),
              ],
            )
          : content,
    );
  }

  Widget episodePanel() => Listener(
    onPointerDown: (_) {
      focusRevision++;
      focusResume = false;
    },
    child: LayoutBuilder(
      builder: (context, bounds) {
        final focus = focusEpisode;
        final highlight = selectedEpisode ?? focus;
        final narrowEpisodeList = bounds.maxWidth < 360;
        final focusNumbers = focusDisplay;
        final focusLabel = focusNumbers == null
            ? ''
            : episodeDisplayLabel(focusNumbers);
        final headerLimit = bounds.maxHeight > 300
            ? (bounds.maxHeight - episodeHeight).clamp(0.0, bounds.maxHeight)
            : bounds.maxHeight * .55;
        return Column(
          children: [
            ConstrainedBox(
              constraints: BoxConstraints(maxHeight: headerLimit),
              child: SingleChildScrollView(
                key: const Key('episode-header-scroll'),
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    if (locatingEpisode)
                      const Padding(
                        padding: EdgeInsets.all(8),
                        child: Text(
                          '正在定位到上次观看的剧集…',
                          key: Key('episode-locating'),
                        ),
                      ),
                    if (focusEpisode != null)
                      Padding(
                        padding: const EdgeInsets.fromLTRB(16, 8, 16, 4),
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(
                              focusLabel.isEmpty ? '上次观看' : '上次观看：$focusLabel',
                              style: TextStyle(
                                fontSize: 13,
                                color: labelColor(context),
                              ),
                            ),
                            const SizedBox(height: 4),
                            WatchProgress(
                              item: episodeProgress(
                                episodes
                                        .where((e) => e.id == focusEpisode!.id)
                                        .firstOrNull ??
                                    focusEpisode!,
                              ),
                              account: personalAccount,
                              store: widget.store,
                            ),
                          ],
                        ),
                      ),
                    if (seasons.isNotEmpty)
                      Container(
                        height: 44,
                        margin: const EdgeInsets.fromLTRB(14, 10, 14, 8),
                        child: ListView(
                          scrollDirection: Axis.horizontal,
                          children: [
                            for (final entry in seasons)
                              Padding(
                                padding: const EdgeInsets.only(right: 8),
                                child: CupertinoButton(
                                  padding: EdgeInsets.zero,
                                  minimumSize: const Size(0, 38),
                                  onPressed: () {
                                    if (season == entry.id) return;
                                    setState(() {
                                      focusRevision++;
                                      season = entry.id;
                                      focusResume = false;
                                      episodeRange = 0;
                                    });
                                    if (episodeScroll.hasClients) {
                                      episodeScroll.jumpTo(0);
                                    }
                                    if (rangeScroll.hasClients) {
                                      rangeScroll.jumpTo(0);
                                    }
                                    loadEpisodes(reset: true);
                                  },
                                  child: LiquidGlassButtonSurface(
                                    tone: season == entry.id
                                        ? LiquidGlassButtonTone.selected
                                        : LiquidGlassButtonTone.neutral,
                                    radius: 18,
                                    padding: const EdgeInsets.symmetric(
                                      horizontal: 14,
                                      vertical: 7,
                                    ),
                                    child: Text(
                                      entry.title,
                                      style: TextStyle(
                                        fontSize: 13.5,
                                        fontWeight: season == entry.id
                                            ? FontWeight.w700
                                            : FontWeight.w500,
                                        color: season == entry.id
                                            ? glassSelectedForeground(context)
                                            : secondaryColor(context),
                                      ),
                                    ),
                                  ),
                                ),
                              ),
                          ],
                        ),
                      ),
                    const Divider(height: 1, indent: 14, endIndent: 14),
                    if (episodes.isNotEmpty)
                      SizedBox(
                        height: 46,
                        child: Row(
                          children: [
                            Expanded(
                              child: ListView.builder(
                                key: const Key('episode-ranges'),
                                controller: rangeScroll,
                                scrollDirection: Axis.horizontal,
                                padding: const EdgeInsets.symmetric(
                                  horizontal: 10,
                                ),
                                itemExtent: rangeWidth,
                                itemCount: rangeCount,
                                itemBuilder: (context, index) => Padding(
                                  padding: const EdgeInsets.symmetric(
                                    horizontal: 4,
                                    vertical: 5,
                                  ),
                                  child: CupertinoButton(
                                    key: ValueKey('episode-range-$index'),
                                    padding: EdgeInsets.zero,
                                    onPressed: () {
                                      focusRevision++;
                                      focusResume = false;
                                      jumpRange(index);
                                    },
                                    child: LiquidGlassButtonSurface(
                                      tone: episodeRange == index
                                          ? LiquidGlassButtonTone.selected
                                          : LiquidGlassButtonTone.neutral,
                                      radius: 16,
                                      child: Center(
                                        child: Text(
                                          rangeLabel(index),
                                          style: TextStyle(
                                            fontSize: 12.5,
                                            fontWeight: episodeRange == index
                                                ? FontWeight.w700
                                                : FontWeight.w500,
                                            color: episodeRange == index
                                                ? glassSelectedForeground(context)
                                                : secondaryColor(context),
                                          ),
                                        ),
                                      ),
                                    ),
                                  ),
                                ),
                              ),
                            ),
                            EpisodeBandButton(
                              key: const Key('episode-ranges-all'),
                              id: 'detail-episode-ranges',
                              count: rangeCount,
                              selected: episodeRange,
                              label: bands.labelAt,
                              onSelected: jumpRange,
                            ),
                          ],
                        ),
                      ),
                    if (historyError != null)
                      SettingsRow(
                        historyError!,
                        subtitle: '点击重试观看记录',
                        onTap: () => load(force: true),
                      ),
                    if (seasonError != null &&
                        (episodes.isNotEmpty || seasons.isNotEmpty))
                      SettingsRow(
                        seasonError!,
                        subtitle: '点击重试季列表',
                        onTap: () => load(force: true),
                      ),
                    if (episodeError != null && episodes.isNotEmpty)
                      SettingsRow(
                        '更新失败，显示本机缓存',
                        subtitle: episodeError,
                        onTap: () => loadEpisodes(force: true),
                      ),
                    if (focusEpisode != null &&
                        !episodes.any((e) => e.id == focusEpisode!.id) &&
                        (season == focusEpisode!.data['SeasonId'] ||
                            seasons
                                    .where((s) => s.id == season)
                                    .firstOrNull
                                    ?.data['IndexNumber'] ==
                                focusEpisode!.data['ParentIndexNumber']))
                      SettingsRow(
                        '上次观看',
                        subtitle: focusLabel.isEmpty ? null : focusLabel,
                        selected: highlight?.id == focusEpisode!.id,
                        onTap: canChooseEpisode
                            ? () => selectEpisode(focusEpisode!)
                            : null,
                        trailing: episodePlayButton(
                          focusEpisode!,
                          focusLabel.isEmpty ? '上次观看的剧集' : focusLabel,
                        ),
                      ),
                  ],
                ),
              ),
            ),
            Expanded(
              child: NotificationListener<UserScrollNotification>(
                onNotification: (notification) {
                  if (notification.depth == 0 &&
                      notification.direction != ScrollDirection.idle) {
                    focusRevision++;
                    focusResume = false;
                  }
                  return false;
                },
                child: episodes.isEmpty
                    ? MessagePanel(
                        episodeError ??
                            seasonError ??
                            (episodeBusy
                                ? '正在读取剧集'
                                : episodesPaused
                                ? '剧集读取已暂停'
                                : '暂无可用剧集'),
                        busy: episodeBusy,
                        retry: episodeError != null
                            ? loadEpisodes
                            : seasonError != null || episodesPaused
                            ? () => load(force: true)
                            : null,
                        icon: CupertinoIcons.film,
                      )
                    : ListView.builder(
                        key: const PageStorageKey('detail-episodes'),
                        controller: episodeScroll,
                        itemExtent: episodeHeight,
                        padding: const EdgeInsets.only(top: 8, bottom: 24),
                        itemCount: episodes.length,
                        itemBuilder: (context, index) {
                          final entry = episodes[index];
                          final focused = entry.id == focus?.id;
                          final numbers = focused
                              ? focusNumbers ?? entry.episodeDisplay()
                              : entry.episodeDisplay();
                          final title = entry.episodeDisplayTitle(numbers);
                          final ordinal = episodeDisplayLabel(
                            numbers,
                            showSeason: false,
                          );
                          final caption = focused
                              ? (ordinal.isEmpty || ordinal == title
                                    ? '上次观看'
                                    : '上次观看 · $ordinal')
                              : (ordinal == title ? '' : ordinal);
                          final selected = entry.id == highlight?.id;
                          final row = Padding(
                            padding: const EdgeInsets.symmetric(
                              horizontal: 10,
                              vertical: 4,
                            ),
                            child: CinemaGlassPanel(
                              radius: 15,
                              highlighted: selected,
                              child: Stack(
                                children: [
                                  if (selected)
                                    Positioned(
                                      left: 0,
                                      top: 10,
                                      bottom: 10,
                                      width: 3,
                                      child: DecoratedBox(
                                        decoration: BoxDecoration(
                                          color: accentColor(context),
                                          borderRadius:
                                              const BorderRadius.horizontal(
                                                right: Radius.circular(3),
                                              ),
                                        ),
                                      ),
                                    ),
                                  CupertinoButton(
                                    key: ValueKey('detail-episode-${entry.id}'),
                                    padding: const EdgeInsets.fromLTRB(
                                      12,
                                      8,
                                      52,
                                      8,
                                    ),
                                    onPressed: canChooseEpisode
                                        ? () => selectEpisode(entry)
                                        : null,
                                    child: Row(
                                      children: [
                                        ClipRRect(
                                          borderRadius: BorderRadius.circular(
                                            8,
                                          ),
                                          child: SizedBox(
                                            width: 60 * posterAspectRatio,
                                            height: 60,
                                            child: PosterActionRegion(
                                              item: entry,
                                              externalMenu: true,
                                              detail: true,
                                              onChanged: () =>
                                                  load(force: true),
                                              child: Poster(
                                                url: posterUrl(
                                                  widget.api,
                                                  entry,
                                                  series: item,
                                                ),
                                              ),
                                            ),
                                          ),
                                        ),
                                        const SizedBox(width: 14),
                                        Expanded(
                                          child: PosterActionTitle(
                                            item: entry,
                                            detail: true,
                                            onChanged: () => load(force: true),
                                            child: Column(
                                              crossAxisAlignment:
                                                  CrossAxisAlignment.start,
                                              mainAxisAlignment:
                                                  MainAxisAlignment.center,
                                              children: [
                                                Text(
                                                  title,
                                                  maxLines: 1,
                                                  overflow:
                                                      TextOverflow.ellipsis,
                                                  style: TextStyle(
                                                    fontSize: 14,
                                                    fontWeight: selected
                                                        ? FontWeight.w700
                                                        : FontWeight.w500,
                                                    color: labelColor(context),
                                                  ),
                                                ),
                                                const SizedBox(height: 4),
                                                Row(
                                                  children: [
                                                    if (caption.isNotEmpty ||
                                                        !narrowEpisodeList) ...[
                                                      Expanded(
                                                        child: Text(
                                                          caption,
                                                          maxLines: 1,
                                                          overflow: TextOverflow
                                                              .ellipsis,
                                                          style: TextStyle(
                                                            fontSize: 12,
                                                            color:
                                                                secondaryColor(
                                                                  context,
                                                                ),
                                                          ),
                                                        ),
                                                      ),
                                                      const SizedBox(width: 4),
                                                    ],
                                                    Flexible(
                                                      flex: narrowEpisodeList
                                                          ? 2
                                                          : 1,
                                                      child: ResourceTags(
                                                        compact: true,
                                                        key: ValueKey(
                                                          'episode-resource-${entry.id}',
                                                        ),
                                                        video: versionVideo(
                                                          entry,
                                                        ),
                                                      ),
                                                    ),
                                                  ],
                                                ),
                                                const SizedBox(height: 4),
                                                WatchProgress(
                                                  item: episodeProgress(entry),
                                                  account: personalAccount,
                                                  store: widget.store,
                                                ),
                                              ],
                                            ),
                                          ),
                                        ),
                                        const SizedBox(width: 8),
                                        if (playableVersions(entry).length > 1)
                                          CupertinoButton(
                                            key: ValueKey(
                                              'episode-versions-${entry.id}',
                                            ),
                                            padding: EdgeInsets.zero,
                                            minimumSize: const Size(40, 32),
                                            onPressed: openingEntry == null
                                                ? () => chooseEpisodeVersion(
                                                    entry,
                                                  )
                                                : null,
                                            child: LiquidGlassButtonSurface(
                                              radius: 14,
                                              padding:
                                                  const EdgeInsets.symmetric(
                                                    horizontal: 10,
                                                    vertical: 5,
                                                  ),
                                              child: Text(
                                                '版本',
                                                style: TextStyle(
                                                  fontSize: 12,
                                                  fontWeight: FontWeight.w600,
                                                  color: labelColor(context),
                                                ),
                                              ),
                                            ),
                                          ),
                                      ],
                                    ),
                                  ),
                                ],
                              ),
                            ),
                          );
                          return Stack(
                            alignment: Alignment.centerRight,
                            children: [
                              Positioned.fill(
                                child: Semantics(
                                  selected: selected,
                                  child: row,
                                ),
                              ),
                              Padding(
                                padding: const EdgeInsets.only(right: 16),
                                child: episodePlayButton(entry, title),
                              ),
                            ],
                          );
                        },
                      ),
              ),
            ),
          ],
        );
      },
    ),
  );
}
