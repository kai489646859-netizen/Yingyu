import 'playback/subtitle_size.dart';
import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'core/emby.dart';
import 'core/log.dart';
import 'core/account_controller.dart';
import 'core/accounts.dart';
import 'core/server_line_privacy.dart';
import 'ui/accounts.dart';
import 'ui/account_avatar_scope.dart';
import 'core/home_feed.dart';
import 'core/interface_preferences.dart';
import 'ui/poster.dart';
import 'ui/poster_service.dart';
import 'ui/connection_banner.dart';
import 'ui/home.dart';
import 'core/models.dart';
import 'core/store.dart';
import 'playback/backend.dart';
import 'playback/network_permission.dart';
import 'playback/opening_metadata.dart';
import 'playback/page.dart';
import 'playback/danmaku_sources.dart';
import 'playback/danmaku_storage.dart';
import 'playback/session.dart';
import 'ui/detail.dart';
import 'ui/library.dart';
import 'ui/login.dart';
import 'core/browse_cache.dart';
import 'ui/settings.dart';
import 'ui/style.dart';
import 'ui/tablet_cinema.dart';
import 'ui/scroll_behavior.dart';
import 'ui/surface.dart';
import 'version.dart';
import 'ui/release_notes.dart';
import 'ui/update_announcement.dart';
import 'ui/swipe_pages.dart';
import 'core/personal_library.dart';
import 'core/version_groups.dart';
import 'ui/version_group.dart';
import 'core/personal_sync.dart';
import 'core/offline_downloads.dart';
import 'ui/poster_actions.dart';
import 'ui/personal_status_page.dart';
import 'ui/personal_library.dart';
import 'ui/offline_batch_picker.dart';
import 'ui/offline_downloads_page.dart';
import 'ui/home_visibility.dart';
import 'core/library_events.dart';

class YingyuApp extends StatelessWidget {
  const YingyuApp({
    super.key,
    required this.store,
    required this.api,
    this.bufferMiB = 64,
    this.backendFactory,
  });
  final AppStore store;
  final EmbyClient api;
  final int bufferMiB;
  final PlayerBackend Function()? backendFactory;
  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: Listenable.merge([store, ServerLinePrivacy.current]),
    builder: (_, _) => MaterialApp(
      title: '映屿',
      debugShowCheckedModeBanner: false,
      scrollBehavior: const AppScrollBehavior(),
      theme: appTheme(
        Brightness.light,
        accentChoice: store.accent,
        visualStyle: store.visualStyle,
      ),
      darkTheme: appTheme(
        Brightness.dark,
        accentChoice: store.accent,
        visualStyle: store.visualStyle,
      ),
      themeMode: store.theme,
      themeAnimationDuration: const Duration(milliseconds: 320),
      themeAnimationCurve: Curves.easeInOutCubic,
      locale: const Locale('zh', 'CN'),
      localizationsDelegates: GlobalMaterialLocalizations.delegates,
      supportedLocales: const [Locale('zh', 'CN'), Locale('en')],
      builder: (context, child) {
        final theme = Theme.of(context);
        final tabletCinema = store.tabletCinema && tabletLayout(context);
        final phoneCinema = store.phoneCinema && phoneLayout(context);
        final resolved = tabletCinema || phoneCinema
            ? appTheme(
                theme.brightness,
                accentChoice: store.accent,
                tabletCinema: tabletCinema,
                phoneCinema: phoneCinema,
              )
            : theme;
        return Theme(
          data: resolved,
          child: CupertinoTheme(
            data: MaterialBasedCupertinoThemeData(materialTheme: resolved),
            child: AppVisualBackdrop(
              child: AccountAvatarScope(
                avatars: store.avatars,
                transport: api,
                child: SubtitleSizeScope(
                  scale: store.subtitleScale,
                  child: HomeVisibilityScope(
                    order: store.homeOrder,
                    child: child!,
                  ),
                ),
              ),
            ),
          ),
        );
      },
      home: AndroidUpdateAnnouncement(
        store: store,
        child: SessionGate(
          store: store,
          api: api,
          createBackend:
              backendFactory ??
              () => MpvBackend(
                nativeHdr: store.nativeHdr,
                bufferBytes: bufferMiB * 1024 * 1024,
                log: store.log,
              ),
        ),
      ),
    ),
  );
}

class SessionGate extends StatefulWidget {
  const SessionGate({
    super.key,
    required this.store,
    required this.api,
    required this.createBackend,
  });
  final AppStore store;
  final EmbyClient api;
  final PlayerBackend Function() createBackend;
  @override
  State<SessionGate> createState() => _SessionGateState();
}

class _SessionGateState extends State<SessionGate> {
  late final accounts = AccountController(widget.store, widget.api);
  bool restoring = true;
  EmbyClient? displayedApi;
  MediaItem? searchEntry;
  String? searchAccount;
  int searchRevision = 0;
  Future<void> openSearchItem(SavedAccount source, MediaItem entry) async {
    await accounts.switchTo(source);
    if (!mounted ||
        accounts.api?.session == null ||
        accountKey(accounts.api!.session!) != source.id) {
      return;
    }
    Navigator.of(context).popUntil((route) => route.isFirst);
    setState(() {
      searchEntry = entry;
      searchAccount = source.id;
      searchRevision++;
    });
  }

  @override
  void initState() {
    super.initState();
    accounts.addListener(changed);
    accounts.onExpired = () {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) Navigator.of(context).popUntil((route) => route.isFirst);
      });
    };
    unawaited(restore());
  }

  void changed() {
    if (!mounted) return;
    if (displayedApi != accounts.api) {
      displayedApi = accounts.api;
      PosterDemand.pause(accounts, true);
      WidgetsBinding.instance.addPostFrameCallback((_) {
        PosterDemand.pause(accounts, false);
      });
    }
    setState(() {});
  }

  Future<void> restore() async {
    setState(() => restoring = true);
    try {
      await accounts.restore();
    } finally {
      if (mounted) setState(() => restoring = false);
    }
  }

  @override
  void dispose() {
    PosterDemand.pause(accounts, false);
    accounts.removeListener(changed);
    accounts.dispose();
    super.dispose();
  }

  Future<void> logout() async {
    final account = accounts.selected;
    if (account != null) {
      await accounts.remove(account, switchToRemaining: true);
      if (mounted && accounts.connected && accounts.error != null) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(SnackBar(content: Text(accounts.error!)));
      }
    }
  }

  @override
  Widget build(BuildContext context) {
    if (restoring) {
      return const Scaffold(body: MessagePanel('正在恢复 Emby 登录', busy: true));
    }
    if (accounts.connected) {
      return HomePage(
        key: ObjectKey(accounts.api),
        api: accounts.api!,
        store: widget.store,
        createBackend: widget.createBackend,
        logout: logout,
        openSearchItem: openSearchItem,
        searchEntry: searchAccount == accountKey(accounts.api!.session!)
            ? searchEntry
            : null,
        searchRevision: searchRevision,
        onSearchEntryOpened: () {
          if (mounted) setState(() => searchEntry = null);
        },
        openAccounts: () =>
            showAccountPicker(context, accounts, allowReorder: true),
      );
    }
    if (accounts.switchingAfterLogout) {
      return const Scaffold(body: MessagePanel('正在处理账号', busy: true));
    }
    if (accounts.accounts.isNotEmpty || accounts.error != null) {
      return Scaffold(
        body: SafeArea(
          child: PageList(
            children: [
              const SectionHeading('账户'),
              if (accounts.selected != null)
                Padding(
                  padding: const EdgeInsets.all(20),
                  child: Text(
                    '上次使用：${accounts.selected!.session.username}\n${accountAddress(accounts.selected!.session)}',
                    style: const TextStyle(fontSize: 16),
                  ),
                ),
              Padding(
                padding: const EdgeInsets.all(24),
                child: Text(
                  accounts.error ?? '选择一个已保存的账号，或添加新账号。',
                  style: TextStyle(
                    color: accounts.error == null
                        ? secondaryColor(context)
                        : Theme.of(context).colorScheme.error,
                  ),
                ),
              ),
              SettingsGroup(
                children: [
                  SettingsRow(
                    '选择或管理账号',
                    icon: CupertinoIcons.person_2,
                    onTap: accounts.busy
                        ? null
                        : () => showAccountPicker(context, accounts),
                  ),
                  SettingsRow(
                    '添加账号',
                    icon: CupertinoIcons.person_badge_plus,
                    onTap: accounts.busy
                        ? null
                        : () => showAccountLogin(context, accounts),
                  ),
                  if (accounts.selected != null &&
                      !accounts.selected!.needsLogin)
                    SettingsRow(
                      '重试连接',
                      icon: CupertinoIcons.arrow_clockwise,
                      onTap: accounts.busy ? null : restore,
                    ),
                  if (accounts.selected?.needsLogin == true)
                    SettingsRow(
                      '重新登录',
                      icon: CupertinoIcons.lock,
                      onTap: accounts.busy
                          ? null
                          : () => showAccountLogin(
                              context,
                              accounts,
                              account: accounts.selected,
                            ),
                    ),
                ],
              ),
            ],
          ),
        ),
      );
    }
    return LoginPage(
      login: (s, u, p) => accounts.login(s, u, p),
      loginNamed: (s, u, p, name) => accounts.login(s, u, p, alias: name),
    );
  }
}

class HomePage extends StatefulWidget {
  const HomePage({
    super.key,
    required this.api,
    required this.store,
    required this.createBackend,
    required this.logout,
    this.openAccounts,
    this.openSearchItem,
    this.searchEntry,
    this.searchRevision = 0,
    this.onSearchEntryOpened,
  });
  final EmbyClient api;
  final AppStore store;
  final PlayerBackend Function() createBackend;
  final Future<void> Function() logout;
  final Future<void> Function()? openAccounts;
  final Future<void> Function(SavedAccount, MediaItem)? openSearchItem;
  final MediaItem? searchEntry;
  final int searchRevision;
  final VoidCallback? onSearchEntryOpened;
  @override
  State<HomePage> createState() => _HomePageState();
}

class _HomePageState extends State<HomePage> with WidgetsBindingObserver {
  int index = 0;
  MediaItem? requestedLibrary;
  int libraryRequest = 0;
  Timer? exitTimer;
  bool exitHint = false, exitingApp = false;
  final accountPageStorage = PageStorageBucket();
  final pagePosition = ValueNotifier<double>(0);

  void selectTab(int next) {
    if (next == index) return;
    setState(() {
      clearExitHint();
      index = next;
    });
  }

  void clearExitHint() {
    exitTimer?.cancel();
    exitTimer = null;
    exitHint = false;
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    if (!(ModalRoute.of(context)?.isCurrent ?? true) ||
        MediaQuery.viewInsetsOf(context).bottom > 0) {
      clearExitHint();
    }
  }

  Future<void> backFromMain(bool didPop, Object? result) async {
    final route = ModalRoute.of(context);
    if (didPop || !(route?.isCurrent ?? false) || exitingApp) return;
    // Menus and the keyboard consume Back before the root exit gesture.
    if (route!.willHandlePopInternally) {
      setState(clearExitHint);
      Navigator.of(context).pop();
      return;
    }
    if (MediaQuery.viewInsetsOf(context).bottom > 0) {
      setState(clearExitHint);
      FocusManager.instance.primaryFocus?.unfocus();
      return;
    }
    if (playing || !foreground) return;
    if (exitTimer?.isActive ?? false) {
      setState(clearExitHint);
      exitingApp = true;
      try {
        await SystemNavigator.pop();
      } catch (e) {
        exitingApp = false;
        if (mounted) {
          ScaffoldMessenger.of(
            context,
          ).showSnackBar(SnackBar(content: Text(safeError(e))));
        }
      }
      return;
    }
    setState(() => exitHint = true);
    exitTimer = Timer(const Duration(seconds: 2), () {
      if (mounted) setState(clearExitHint);
    });
  }

  bool playing = false;
  void setPlaying(bool value) {
    if (playing == value) return;
    if (!mounted) {
      playing = value;
      return;
    }
    setState(() => playing = value);
  }

  bool foreground = true;
  late final completionAccount = widget.api.session!;
  Future<void>? completionJob;
  Future<void> retryCompletions() => completionJob ??= runCompletionRetry()
      .whenComplete(() => completionJob = null);
  Future<void> runCompletionRetry() async {
    if (personalSync.busy) return;
    await widget.store.completions.retry(
      widget.api,
      completionAccount,
      allowed: () => mounted && !playing && foreground && !personalSync.busy,
    );
    await widget.store.retryPendingProgress(
      widget.api,
      completionAccount,
      allowed: () => mounted && !playing && foreground && !personalSync.busy,
    );
  }

  Timer? connectionTimer;
  void scheduleConnectionCheck() {
    connectionTimer?.cancel();
    if (!mounted || playing || !foreground) return;
    connectionTimer = Timer(const Duration(seconds: 30), () async {
      final last = widget.api.connection.checkedAt;
      if (!libraryEvents.connected &&
          (last == null ||
              DateTime.now().difference(last) >= const Duration(seconds: 30))) {
        try {
          await widget.api.testConnection();
        } catch (_) {
          /* Visible connection state retains the reason. */
        }
      }
      if (mounted && !playing && foreground) await retryCompletions();
      scheduleConnectionCheck();
    });
  }

  late final interfacePreferences = InterfacePreferences(widget.store.prefs);
  late final preferences = BrowsePreferences(widget.store.prefs);
  late final browse = BrowseRepository(
    widget.api,
    widget.store.browseCache,
    preferences,
    visibility: widget.store.homeOrder,
  );
  late final homeFeed = HomeFeed(
    widget.api,
    widget.store,
    browse: browse,
    preloadSearch: true,
  );
  late final libraryEvents = LibraryEvents(
    widget.api,
    onChanges: (removed, added) async {
      if (!mounted || !identical(completionAccount, widget.api.session)) return;
      await browse.acceptLibraryChanges(removed, added);
      if (!mounted || !identical(completionAccount, widget.api.session)) return;
      await homeFeed.acceptRemovals(removed);
      final warning =
          widget.store.homeOrder.removals.warning ?? browse.cache.warning;
      if (warning != null) throw AppFailure(warning);
    },
  );
  late final personalSync = PersonalSync(
    widget.api,
    widget.store.personal,
    store: widget.store,
    waitForPlaybackSync: () async {
      await completionJob;
    },
    onChanged: (saved) => browse.invalidateProgress(saved.id),
    onWatched: homeFeed.acceptWatchedState,
  );
  Widget posterActions(Widget child) => PosterActionsScope(
    sync: personalSync,
    preferences: interfacePreferences,
    feed: homeFeed,
    onItem: item,
    onDownload: (ctx, target, detail) => triggerSmartOfflineDownload(
      context: ctx,
      api: widget.api,
      store: widget.store,
      account: personalSync.account,
      item: target,
      preferBatch: detail,
    ),
    child: child,
  );

  Future<void> openSearchResult(SavedAccount source, MediaItem entry) async {
    if (source.id == accountKey(widget.api.session!)) {
      await item(entry);
    } else if (widget.openSearchItem != null) {
      await widget.openSearchItem!(source, entry);
    } else {
      throw const AppFailure('请先在账号页面切换到该来源');
    }
  }

  void openPendingSearch() {
    final entry = widget.searchEntry, revision = widget.searchRevision;
    if (entry == null) return;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted && revision == widget.searchRevision) {
        widget.onSearchEntryOpened?.call();
        unawaited(item(entry));
      }
    });
  }

  @override
  void didUpdateWidget(covariant HomePage oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.searchRevision != widget.searchRevision) openPendingSearch();
  }

  Future<void> searchFromHome() => Navigator.push(
    context,
    CupertinoPageRoute<void>(
      builder: (_) => ListenableBuilder(
        listenable: widget.api.backgroundWork,
        builder: (_, _) {
          // A successful account switch retires this client before replacing
          // HomePage. The outgoing route can still animate for another frame.
          if (!mounted ||
              (widget.api.backgroundWork.paused &&
                  widget.store.accounts.selected?.id !=
                      accountKey(widget.api.session!))) {
            return const Scaffold(
              body: Center(child: CupertinoActivityIndicator()),
            );
          }
          return posterActions(
            Scaffold(
              resizeToAvoidBottomInset: false,
              body: SafeArea(
                child: LibraryPage(
                  api: widget.api,
                  browse: browse,
                  onRefreshAll: homeFeed.refreshAll,
                  refreshFeed: homeFeed,
                  searchMode: true,
                  searchStore: widget.store,
                  onSearchItem: openSearchResult,
                  onItem: item,
                  display: phoneLayout(context)
                      ? LibraryDisplay.posters
                      : interfacePreferences.libraryDisplay,
                  reducedMotion: interfacePreferences.reducedMotion,
                ),
              ),
            ),
          );
        },
      ),
    ),
  );
  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    openPendingSearch();
    final imageLog = widget.store.log;
    setImageDiagnosticSink((row) => imageLog.add(LogArea.network, row));
    imageCacheBudget.limitBytes = interfacePreferences.cacheGB * imageGB;
    actorCacheBudget.limitBytes = interfacePreferences.actorCacheGB * imageGB;
    landscapeCacheBudget.limitBytes =
        interfacePreferences.landscapeCacheGB * imageGB;
    imageCacheBudget.references = widget.store.images;
    landscapeCacheBudget.references = widget.store.images;
    widget.store.images.deleteFiles = (hashes, allowed) async {
      await imageCacheBudget.removeUnreferenced(hashes, allowed);
      await landscapeCacheBudget.removeUnreferenced(hashes, allowed);
    };
    browse.onRemoved = homeFeed.acceptRemovals;
    browse.extraItems = () => [
      ...homeFeed.cachedItems,
      for (final list in SavedList.values)
        ...widget.store.personal.items(browse.account, list),
    ];
    imageCacheBudget.autoCleanDays = interfacePreferences.imageAutoCleanDays;
    applyImagePreferences();
    interfacePreferences.addListener(applyImagePreferences);
    scheduleConnectionCheck();
    libraryEvents.setActive(widget.api.liveEvents);
    unawaited(retryCompletions());
  }

  void applyImagePreferences() {
    setImageLoadSpeed(interfacePreferences.imageLoadSpeed);
    setImageRequestLimit(interfacePreferences.imageRequestLimit);
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    setState(() {
      if (exitHint) clearExitHint();
      exitingApp = false;
      foreground = state == AppLifecycleState.resumed;
    });
    libraryEvents.setActive(foreground && widget.api.liveEvents);
    PosterDemand.pause(this, playing || !foreground);
    scheduleConnectionCheck();
    if (state == AppLifecycleState.resumed && !playing) {
      browse.activate();
      homeFeed.activate();
      unawaited(retryCompletions());
    } else {
      browse.suspend();
      homeFeed.suspend();
      if (state == AppLifecycleState.paused) {
        unawaited(widget.store.log.flush());
        PaintingBinding.instance.imageCache.clear();
      }
    }
  }

  @override
  void didHaveMemoryPressure() => PaintingBinding.instance.imageCache.clear();

  @override
  void dispose() {
    exitTimer?.cancel();
    connectionTimer?.cancel();
    libraryEvents.dispose();
    pagePosition.dispose();
    PosterDemand.pause(this, false);
    WidgetsBinding.instance.removeObserver(this);
    browse.dispose();
    preferences.dispose();
    interfacePreferences.removeListener(applyImagePreferences);
    interfacePreferences.dispose();
    homeFeed.dispose();
    personalSync.dispose();
    super.dispose();
  }

  bool loggingOut = false;
  Future<void> resumeDetail(MediaItem entry) => item(entry);

  Future<void> item(MediaItem entry) async {
    final permitted = widget.store.homeOrder.visible(widget.api.session!, [
      entry,
    ]);
    if (permitted.isEmpty) return;
    entry = permitted.single;
    if (entry is VersionGroup) {
      final group = entry;
      if (group.owner != accountKey(widget.api.session!)) return;
      final chosen = await showSurface<MediaItem>(
        context,
        (_) => VersionChooser(group: group, api: widget.api, browse: browse),
      );
      if (!mounted ||
          chosen == null ||
          entry.owner != accountKey(widget.api.session!)) {
        return;
      }
      await item(chosen);
      return;
    }
    if (homeFeed.sections.any((s) => s.library.id == entry.id)) {
      setState(() {
        clearExitHint();
        index = 1;
        requestedLibrary = entry;
        libraryRequest++;
      });
      return;
    }
    if (entry.folder && !entry.series && entry.type != 'Season') {
      await Navigator.push(
        context,
        CupertinoPageRoute<void>(
          builder: (_) => posterActions(
            Scaffold(
              resizeToAvoidBottomInset: false,
              appBar: AppBar(
                title: Text(
                  '${accountName(widget.api.session!)} · ${accountServer(widget.api.session!)}',
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: const TextStyle(fontSize: 13),
                ),
                leading: CupertinoButton(
                  padding: EdgeInsets.zero,
                  onPressed: () => Navigator.pop(context),
                  child: const Icon(CupertinoIcons.back),
                ),
              ),
              body: LibraryPage(
                display: phoneLayout(context)
                    ? LibraryDisplay.posters
                    : interfacePreferences.libraryDisplay,
                api: widget.api,
                browse: browse,
                onRefreshAll: homeFeed.refreshAll,
                refreshFeed: homeFeed,
                onItem: item,
                parent: entry,
                reducedMotion: interfacePreferences.reducedMotion,
              ),
            ),
          ),
        ),
      );
    } else {
      final seriesId = entry.data['SeriesId']?.toString() ?? '';
      final seriesChild =
          (entry.type == 'Episode' || entry.type == 'Season') &&
          seriesId.isNotEmpty;
      final detailEntry = seriesChild
          ? MediaItem({
              'Id': seriesId,
              'Type': 'Series',
              'Name': entry.data['SeriesName'] ?? entry.title,
              'ImageTags': {
                'Primary': entry.data['SeriesPrimaryImageTag'] ?? '',
              },
            })
          : entry;
      await showSurface<void>(
        context,
        (_) => posterActions(
          DetailPage(
            store: widget.store,
            personal: widget.store.personal,
            personalSync: personalSync,
            item: detailEntry,
            resumeEpisode:
                homeFeed.recentEpisode(detailEntry.id) ??
                (entry.type == 'Episode' &&
                        (entry.resume > Duration.zero ||
                            object(entry.data['UserData'])['Played'] == true ||
                            DateTime.tryParse(
                                  '${object(entry.data['UserData'])['LastPlayedDate']}',
                                ) !=
                                null)
                    ? entry
                    : null),
            watchedEpisode: homeFeed.lastWatchedEpisode,
            api: widget.api,
            browse: browse,
            play: play,
          ),
        ),
      );
    }
  }

  Future<void> play(MediaItem entry, String? source, bool beginning) async {
    final account = widget.api.session;
    if (account == null || !widget.store.homeOrder.allows(account, entry)) {
      return;
    }
    if (playing) return;
    if (personalSync.busy) {
      ScaffoldMessenger.of(
        context,
      ).showSnackBar(const SnackBar(content: Text('正在同步个人状态，请稍后播放')));
      return;
    }
    if (homeFeed.removing(entry)) {
      ScaffoldMessenger.of(
        context,
      ).showSnackBar(const SnackBar(content: Text('正在移出继续观看，请稍后播放')));
      return;
    }
    setPlaying(true);
    await widget.store.offlineDownloads.ensureLoaded();
    if (!mounted || widget.api.session != account) {
      setPlaying(false);
      return;
    }
    final localOfflinePath = widget.store.offlineDownloads.completedFilePath(
      account,
      entry.id,
      sourceId: source,
    );
    final networkPermission = PlaybackNetworkPermission(
      allowed: () => widget.store.allowMobilePlayback,
    );
    if (localOfflinePath == null) {
      // No media preparation or player fetch can run before this decision.
      final permitted = await networkPermission.authorize(context);
      if (!mounted || !permitted || widget.api.session != account) {
        setPlaying(false);
        return;
      }
    }
    // The accepted click can fetch fresh details while Flutter builds the
    // player route. Only the player session can negotiate and open media.
    final initialMetadata = localOfflinePath == null
        ? OpeningMetadata.begin(widget.api, entry.id)
        : null;
    connectionTimer?.cancel();
    PosterDemand.pause(this, true);
    homeFeed.suspend();
    browse.suspend();
    MediaItem? lastPlayed;
    bool? lastCompleted;
    PlaybackSession makeSession(MediaItem target) {
      final offlineFile = target.id == entry.id
          ? localOfflinePath
          : widget.store.offlineDownloads.completedFilePath(account, target.id);
      final session = PlaybackSession(
        api: widget.api,
        store: widget.store,
        item: target,
        sourceId: target.id == entry.id ? source : null,
        localFilePath: offlineFile,
        backend: widget.createBackend(),
      );
      void observe() {
        if (session.ready) {
          lastPlayed = target;
          lastCompleted = session.completed;
          personalSync.observed.remove(target.id);
        }
      }

      session.addListener(observe);
      return session;
    }

    String? warning;
    try {
      warning = await Navigator.push<String>(
        context,
        MaterialPageRoute(
          builder: (_) => PlayerPage(
            initialMetadata: initialMetadata,
            createDanmakuSource: () => DanmakuSources(
              storage: DanmakuStorage.local,
              onBilibiliSearchStatus: (status) => widget.store.log.add(
                LogArea.player,
                '弹幕：哔哩哔哩搜索 HTTP $status，尝试公开目录',
              ),
            ),
            allowNetwork: networkPermission.authorize,
            fromBeginning: beginning,
            createSession: () => makeSession(entry),
            createSessionForItem: makeSession,
            browse: browse,
          ),
        ),
      );
    } finally {
      initialMetadata?.cancel();
      setPlaying(false);
      if (mounted && foreground) {
        browse.activate();
        homeFeed.activate();
      }
      PosterDemand.pause(this, !foreground && mounted);
      scheduleConnectionCheck();
    }
    if (mounted && lastPlayed != null) {
      // Publish the episode actually reached (including automatic next) before
      // the underlying detail page refreshes its highlight.
      await homeFeed.afterPlayback(lastPlayed!, actualCompleted: lastCompleted);
    }
    if (mounted && warning != null) {
      ScaffoldMessenger.of(context).showSnackBar(
        SnackBar(content: Text(warning), duration: const Duration(seconds: 8)),
      );
    }
  }

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: interfacePreferences,
    builder: (context, _) => PopScope(
      canPop: false,
      onPopInvokedWithResult: backFromMain,
      child: PageStorage(
        bucket: accountPageStorage,
        child: TickerMode(
          enabled: foreground && !playing,
          child: posterActions(buildHome(context)),
        ),
      ),
    ),
  );

  bool retryingConnection = false;
  Future<void> retryConnection() async {
    if (retryingConnection || playing || !foreground) return;
    connectionTimer?.cancel();
    setState(() => retryingConnection = true);
    try {
      await widget.api.testConnection();
      if (!mounted || playing || !foreground) return;
      if (index == 0) await homeFeed.retry();
    } catch (_) {
      // The banner retains the actual connection failure; do not dismiss it.
    } finally {
      if (mounted) {
        setState(() => retryingConnection = false);
        scheduleConnectionCheck();
      }
    }
  }

  Widget buildHome(BuildContext context) {
    final phone = phoneLayout(context);
    final cinema = tabletCinemaOf(context);
    final phoneCinema = phoneCinemaOf(context);
    final cinemaEdgeToEdge = cinema || phoneCinema;
    final immersiveTop = index == 0 && cinemaEdgeToEdge;
    final glass = liquidGlassOf(context);
    final safePadding = MediaQuery.viewPaddingOf(context);
    final safeBottom = safePadding.bottom;
    final dockSpace =
        (cinema
            ? 64.0
            : phone
            ? (glass ? 80.0 : 70.0)
            : (glass ? 90.0 : 80.0)) +
        safeBottom;
    final keyboard = MediaQuery.viewInsetsOf(context).bottom;
    final session = widget.api.session!;
    final display = widget.store.accountDisplays.read(session);
    final dark = Theme.of(context).brightness == Brightness.dark;
    final overlayStyle = immersiveTop
        ? SystemUiOverlayStyle.light.copyWith(
            statusBarColor: Colors.transparent,
          )
        : (dark ? SystemUiOverlayStyle.light : SystemUiOverlayStyle.dark)
              .copyWith(statusBarColor: Colors.transparent);
    return AnnotatedRegion<SystemUiOverlayStyle>(
      value: overlayStyle,
      child: Scaffold(
        resizeToAvoidBottomInset: false,
        body: SafeArea(
          top: !cinemaEdgeToEdge,
          bottom: false,
          child: Stack(
            children: [
              Positioned.fill(
                child: DecoratedBox(
                  decoration: BoxDecoration(
                    gradient: LinearGradient(
                      begin: phone ? Alignment.topCenter : Alignment.topRight,
                      end: Alignment.bottomLeft,
                      stops: const [0, .36, 1],
                      colors: [
                        groupedColor(context),
                        Color.alphaBlend(
                          accentColor(
                            context,
                          ).withValues(alpha: phone ? .07 : .10),
                          groupedColor(context),
                        ),
                        groupedColor(context),
                      ],
                    ),
                  ),
                ),
              ),
              Positioned.fill(
                child: KeyboardCoveredArea(
                  child: Column(
                    key: const Key('main-browse-content'),
                    children: [
                      Expanded(
                        child: PageHeaderAction(
                          notice: ConnectionBanner(
                            api: widget.api,
                            retry: retryConnection,
                            busy: retryingConnection,
                          ),
                          action: widget.openAccounts == null
                              ? null
                              : AccountSwitchButton(
                                  account: session,
                                  display: display,
                                  onTap: playing ? null : widget.openAccounts,
                                ),
                          child: DockInset(
                            bottom: dockSpace + 12,
                            child: SwipePages(
                              index: index,
                              onChanged: selectTab,
                              onProgress: (value) => pagePosition.value = value,
                              reducedMotion: interfacePreferences.reducedMotion,
                              enabled: !playing && foreground,
                              children: [
                                TickerMode(
                                  enabled: index == 0,
                                  child: HomeDashboard(
                                    feed: homeFeed,
                                    active: index == 0,
                                    connectionRetrying: retryingConnection,
                                    reducedMotion:
                                        interfacePreferences.reducedMotion,
                                    onItem: item,
                                    onSearch: searchFromHome,
                                    onFavorites: () => openPersonalStatus(
                                      PersonalList.favorites,
                                    ),
                                    onPlay: (entry) => play(entry, null, false),
                                    onResumeDetail: resumeDetail,
                                    onResumeAll: () => Navigator.push(
                                      context,
                                      CupertinoPageRoute<void>(
                                        builder: (context) => posterActions(
                                          Scaffold(
                                            resizeToAvoidBottomInset: false,
                                            appBar: AppBar(
                                              title: Text(
                                                '${accountName(widget.api.session!)} · ${accountServer(widget.api.session!)}',
                                                maxLines: 1,
                                                overflow: TextOverflow.ellipsis,
                                                style: const TextStyle(
                                                  fontSize: 13,
                                                ),
                                              ),
                                              leading: CupertinoButton(
                                                padding: EdgeInsets.zero,
                                                onPressed: () =>
                                                    Navigator.pop(context),
                                                child: const Icon(
                                                  CupertinoIcons.back,
                                                ),
                                              ),
                                            ),
                                            body: LibraryPage(
                                              display: phoneLayout(context)
                                                  ? LibraryDisplay.posters
                                                  : interfacePreferences
                                                        .libraryDisplay,
                                              api: widget.api,
                                              browse: browse,
                                              onRefreshAll: homeFeed.refreshAll,
                                              refreshFeed: homeFeed,
                                              resumeFeed: homeFeed,
                                              reducedMotion:
                                                  interfacePreferences
                                                      .reducedMotion,
                                              onItem: resumeDetail,
                                              onPlay: (entry) =>
                                                  play(entry, null, false),
                                            ),
                                          ),
                                        ),
                                      ),
                                    ),
                                  ),
                                ),
                                SafeArea(
                                  top: cinemaEdgeToEdge,
                                  bottom: false,
                                  left: false,
                                  right: false,
                                  child: TickerMode(
                                    enabled: index == 1,
                                    child: LibraryPage(
                                      display: phoneLayout(context)
                                          ? LibraryDisplay.posters
                                          : interfacePreferences.libraryDisplay,
                                      api: widget.api,
                                      browse: browse,
                                      onRefreshAll: homeFeed.refreshAll,
                                      refreshFeed: homeFeed,
                                      onItem: item,
                                      active: index == 1,
                                      searchStore: widget.store,
                                      onSearchItem: openSearchResult,
                                      requestedLibrary: requestedLibrary,
                                      libraryRequest: libraryRequest,
                                      reducedMotion:
                                          interfacePreferences.reducedMotion,
                                    ),
                                  ),
                                ),
                                SafeArea(
                                  top: cinemaEdgeToEdge,
                                  bottom: false,
                                  left: false,
                                  right: false,
                                  child: SettingsPage(
                                    active: index == 2,
                                    homeFeed: homeFeed,
                                    store: widget.store,
                                    browse: browse,
                                    interfacePreferences: interfacePreferences,
                                    onOpenCacheManager: openOfflineDownloads,
                                  ),
                                ),
                                SafeArea(
                                  top: cinemaEdgeToEdge,
                                  bottom: false,
                                  left: false,
                                  right: false,
                                  child: account(),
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
              Positioned(
                key: cinema ? const Key('tablet-cinema-navigation') : null,
                left: 12 + safePadding.left,
                right: 12 + safePadding.right,
                bottom: (glass || cinema ? 10 : 6) + safeBottom,
                child: IgnorePointer(
                  ignoring: keyboard > 0,
                  child: ExcludeSemantics(
                    excluding: keyboard > 0,
                    child: cinema
                        ? TabletCinemaNavigation(
                            index: index,
                            onChanged: selectTab,
                            onSearch: searchFromHome,
                            progress: pagePosition,
                            reducedMotion: interfacePreferences.reducedMotion,
                          )
                        : Center(
                            child: ConstrainedBox(
                              constraints: BoxConstraints(
                                maxWidth: phone ? 460 : 640,
                              ),
                              child: GlassNavigation(
                                progress: pagePosition,
                                overArtwork: immersiveTop,
                                reducedMotion:
                                    interfacePreferences.reducedMotion,
                                index: index,
                                onChanged: selectTab,
                                onSearch: phone ? null : searchFromHome,
                              ),
                            ),
                          ),
                  ),
                ),
              ),
              if (exitHint && (ModalRoute.of(context)?.isCurrent ?? true))
                Positioned(
                  left: 24,
                  right: 24,
                  bottom: phoneValue(context, 82, 94) + safeBottom,
                  child: IgnorePointer(
                    child: Center(
                      child: Semantics(
                        liveRegion: true,
                        child: Material(
                          key: const Key('exit-app-hint'),
                          color: Theme.of(context).colorScheme.inverseSurface,
                          borderRadius: BorderRadius.circular(24),
                          child: Padding(
                            padding: const EdgeInsets.symmetric(
                              horizontal: 20,
                              vertical: 12,
                            ),
                            child: Text(
                              '再按一次退出 app',
                              style: TextStyle(
                                fontSize: 14,
                                color: Theme.of(
                                  context,
                                ).colorScheme.onInverseSurface,
                              ),
                            ),
                          ),
                        ),
                      ),
                    ),
                  ),
                ),
            ],
          ),
        ),
      ),
    );
  }

  Future<void> confirmLogout() async {
    if (loggingOut || playing) return;
    final session = widget.api.session!;
    final yes = await showCupertinoDialog<bool>(
      context: context,
      builder: (context) => CupertinoAlertDialog(
        title: const Text('退出当前账号？'),
        content: Text(
          '${accountName(session)}\n${accountAddress(session)}\n\n仅退出这个账号，其他账号、观看记录和图片缓存保留。再次使用此账号需要登录。',
        ),
        actions: [
          CupertinoDialogAction(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          CupertinoDialogAction(
            isDestructiveAction: true,
            onPressed: () => Navigator.pop(context, true),
            child: const Text('退出登录'),
          ),
        ],
      ),
    );
    if (yes != true || !mounted) return;
    setState(() => loggingOut = true);
    try {
      await widget.logout();
    } catch (e) {
      if (mounted) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(SnackBar(content: Text(safeError(e))));
      }
    } finally {
      if (mounted) setState(() => loggingOut = false);
    }
  }

  Widget collectionTile(
    String id,
    String title,
    String subtitle,
    IconData icon,
    double width,
    VoidCallback open,
  ) => SizedBox(
    width: width,
    child: CinemaInteractiveCard(
      key: ValueKey('personal-entry-$id'),
      radius: 18,
      lightTopSheenOpacity: 0.22,
      padding: EdgeInsets.symmetric(
        horizontal: phoneValue(context, 10, 16),
        vertical: phoneValue(context, 14, 16),
      ),
      onTap: open,
      child: phoneLayout(context)
          ? Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                SettingsIcon(icon),
                const SizedBox(height: 9),
                Text(
                  title,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(
                    fontSize: 13.5,
                    fontWeight: FontWeight.w700,
                    color: labelColor(context),
                  ),
                ),
                const SizedBox(height: 3),
                Text(
                  subtitle,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(
                    fontSize: 10.5,
                    color: secondaryColor(context),
                  ),
                ),
              ],
            )
          : Row(
              children: [
                SettingsIcon(icon),
                const SizedBox(width: 12),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        title,
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(
                          fontSize: 15,
                          fontWeight: FontWeight.w700,
                          color: labelColor(context),
                        ),
                      ),
                      const SizedBox(height: 4),
                      Text(
                        subtitle,
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(
                          fontSize: 11.5,
                          color: secondaryColor(context),
                        ),
                      ),
                    ],
                  ),
                ),
                Icon(
                  CupertinoIcons.chevron_forward,
                  size: 14,
                  color: secondaryColor(context),
                ),
              ],
            ),
    ),
  );

  Future<void> openPersonalStatus(PersonalList list) => Navigator.push(
    context,
    CupertinoPageRoute<void>(
      builder: (_) => posterActions(
        PersonalStatusPage(sync: personalSync, list: list, onItem: item),
      ),
    ),
  );

  Future<void> playOfflineTask(
    OfflineDownloadTask task,
    String localFilePath,
  ) async {
    final account = widget.api.session;
    if (account == null || playing) return;
    final entry = task.toOfflineMediaItem();
    setPlaying(true);
    connectionTimer?.cancel();
    PosterDemand.pause(this, true);
    homeFeed.suspend();
    browse.suspend();
    try {
      await Navigator.push<String>(
        context,
        MaterialPageRoute(
          builder: (_) => PlayerPage(
            createSession: () => PlaybackSession(
              api: widget.api,
              store: widget.store,
              item: entry,
              sourceId: task.sourceId.isEmpty ? null : task.sourceId,
              localFilePath: localFilePath,
              backend: widget.createBackend(),
            ),
            browse: browse,
          ),
        ),
      );
    } finally {
      setPlaying(false);
      if (mounted && foreground) {
        browse.activate();
        homeFeed.activate();
        scheduleConnectionCheck();
      }
      PosterDemand.pause(this, !foreground && mounted);
    }
  }

  Future<void> openOfflineDownloads() {
    final account = widget.api.session;
    if (account == null) return Future.value();
    return Navigator.push(
      context,
      CupertinoPageRoute<void>(
        builder: (_) => OfflineDownloadsPage(
          manager: widget.store.offlineDownloads,
          api: widget.api,
          account: account,
          onPlayOffline: playOfflineTask,
          videoCacheBytes: widget.store.videoCache.usedBytes,
          readVideoCacheBytes: () => widget.store.videoCache.usedBytes,
          onClearVideoCache: widget.store.videoCache.clear,
        ),
      ),
    );
  }

  Widget account() => PageList(
    storageKey: const PageStorageKey('account-page'),
    bottom: browseBottomSpace(context),
    header: const SectionHeading('账户', showPageAction: false),
    children: [
      SettingsGroup(
        children: [
          AccountCard(
            profile: true,
            account: widget.api.session!,
            display: widget.store.accountDisplays.read(widget.api.session!),
            onTap: playing ? null : widget.openAccounts,
          ),
        ],
      ),
      Padding(
        padding: EdgeInsets.fromLTRB(
          phoneValue(context, 16, 20),
          phoneValue(context, 12, 16),
          phoneValue(context, 16, 20),
          phoneValue(context, 4, 8),
        ),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Padding(
              padding: const EdgeInsets.only(left: 4, bottom: 10),
              child: Row(
                children: [
                  Container(
                    width: 3,
                    height: 13,
                    margin: const EdgeInsets.only(right: 8),
                    decoration: BoxDecoration(
                      color: accentColor(context).withValues(alpha: 0.85),
                      borderRadius: BorderRadius.circular(2),
                    ),
                  ),
                  Text(
                    '我的影片',
                    style: TextStyle(
                      fontSize: phoneValue(context, 13, 14),
                      fontWeight: FontWeight.w700,
                      letterSpacing: 0.2,
                      color: labelColor(context).withValues(alpha: 0.9),
                    ),
                  ),
                ],
              ),
            ),
            LayoutBuilder(
              builder: (context, bounds) {
                final columns = phoneLayout(context)
                    ? (MediaQuery.textScalerOf(context).scale(14) <= 18.2
                          ? 3
                          : 2)
                    : bounds.maxWidth >= 580
                    ? 3
                    : 2;
                final width = (bounds.maxWidth - (columns - 1) * 10) / columns;
                return Wrap(
                  spacing: 10,
                  runSpacing: 10,
                  children: [
                    for (final list in const [
                      PersonalList.favorites,
                      PersonalList.played,
                      PersonalList.unplayed,
                      PersonalList.likes,
                    ])
                      collectionTile(
                        list.name,
                        list.label,
                        'Emby 同步',
                        switch (list) {
                          PersonalList.favorites => CupertinoIcons.heart,
                          PersonalList.played =>
                            CupertinoIcons.check_mark_circled,
                          PersonalList.unplayed => CupertinoIcons.play_circle,
                          PersonalList.likes => CupertinoIcons.hand_thumbsup,
                          PersonalList.dislikes =>
                            CupertinoIcons.hand_thumbsdown,
                        },
                        width,
                        () => openPersonalStatus(list),
                      ),
                    ListenableBuilder(
                      listenable: widget.store.personal,
                      builder: (context, _) {
                        final count = widget.store.personal
                            .items(widget.api.session!, SavedList.watchlist)
                            .length;
                        return collectionTile(
                          'watchlist',
                          SavedList.watchlist.label,
                          count > 0 ? '已加入 $count 部' : '本地想看片单',
                          CupertinoIcons.bookmark,
                          width,
                          () => Navigator.push(
                            context,
                            CupertinoPageRoute<void>(
                              builder: (_) => posterActions(
                                SavedMediaPage(
                                  library: widget.store.personal,
                                  account: widget.api.session!,
                                  api: widget.api,
                                  list: SavedList.watchlist,
                                  onItem: item,
                                ),
                              ),
                            ),
                          ),
                        );
                      },
                    ),
                    ListenableBuilder(
                      listenable: widget.store.offlineDownloads,
                      builder: (context, _) {
                        final tasks = widget.store.offlineDownloads
                            .tasksForAccount(widget.api.session!);
                        final completed = tasks
                            .where((t) => t.isCompleted)
                            .length;
                        final active = tasks.where((t) => t.isActive).length;
                        final subtitle = active > 0
                            ? '正在下载 $active 部'
                            : completed > 0
                            ? '已下载 $completed 部'
                            : '本地离线观看';
                        return collectionTile(
                          'offline-downloads',
                          '离线下载',
                          subtitle,
                          CupertinoIcons.arrow_down_circle,
                          width,
                          openOfflineDownloads,
                        );
                      },
                    ),
                  ],
                );
              },
            ),
          ],
        ),
      ),
      SettingsGroup(
        children: [
          SettingsRow(
            '版本',
            key: const Key('app-version-row'),
            icon: CupertinoIcons.info_circle,
            subtitle: '查看更新说明',
            trailing: Row(
              mainAxisSize: MainAxisSize.min,
              children: [
                ConstrainedBox(
                  constraints: const BoxConstraints(maxWidth: 140),
                  child: const Text(
                    appVersion,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(fontSize: 14),
                  ),
                ),
                const SizedBox(width: 8),
                Icon(
                  CupertinoIcons.chevron_forward,
                  size: 15,
                  color: secondaryColor(context),
                ),
              ],
            ),
            onTap: () => showSurface<void>(
              context,
              (_) => ReleaseNotesPage(log: widget.store.log),
            ),
          ),
        ],
      ),
      if (widget.openAccounts != null)
        SettingsGroup(
          footer: '首页、媒体库和设置右上角的头像也可直接切换账号。',
          children: [
            SettingsRow(
              '切换与管理账号',
              key: const Key('manage-accounts-row'),
              icon: CupertinoIcons.person_2,
              subtitle: '切换、添加账号，或设置备注与头像',
              onTap: widget.openAccounts,
            ),
          ],
        ),
      SettingsGroup(
        children: [
          SettingsRow(
            loggingOut ? '正在退出' : '退出当前账号',
            key: const Key('logout-current-account'),
            icon: CupertinoIcons.square_arrow_right,
            destructive: true,
            onTap: loggingOut ? null : confirmLogout,
          ),
        ],
      ),
    ],
  );
}
