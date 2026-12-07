import 'dart:async';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart' show Scaffold;
import '../core/accounts.dart';
import '../core/emby.dart';
import '../core/federated_search.dart';
import '../core/models.dart';
import '../core/store.dart';
import 'library_layout.dart';
import '../core/interface_preferences.dart';
import 'confirm.dart';
import 'style.dart';
import 'poster_actions.dart';

class FederatedSearchPage extends StatefulWidget {
  const FederatedSearchPage({
    super.key,
    required this.api,
    required this.store,
    required this.onOpen,
    this.initialQuery = '',
  }) : embedded = false,
       active = true;

  /// Additional account results in the ordinary search scroll view. The
  /// current account is already searched by LibraryPage, with its filters.
  const FederatedSearchPage.sliver({
    super.key,
    required this.api,
    required this.store,
    required this.onOpen,
    required String query,
    required this.active,
  }) : initialQuery = query,
       embedded = true;
  final EmbyClient api;
  final AppStore store;
  final String initialQuery;
  final bool embedded, active;
  final Future<void> Function(SavedAccount, MediaItem) onOpen;
  @override
  State<FederatedSearchPage> createState() => _FederatedSearchPageState();
}

class _FederatedSearchPageState extends State<FederatedSearchPage>
    with WidgetsBindingObserver {
  late final text = TextEditingController(text: widget.initialQuery);
  FederatedSearch? search;
  Timer? debounce;
  bool opening = false, foreground = true;
  String? openingError;
  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    widget.api.backgroundWork.addListener(workChanged);
    unawaited(initialize());
  }

  Future<void> initialize() async {
    await widget.store.accounts.load(widget.store.deviceId);
    if (!mounted) return;
    final accounts = [...widget.store.accounts.accounts];
    final current = widget.api.session;
    if (current != null && !accounts.any((a) => a.id == accountKey(current))) {
      accounts.insert(0, SavedAccount(current));
    }
    if (widget.embedded && current != null) {
      accounts.removeWhere((a) => a.id == accountKey(current));
    }
    search = FederatedSearch(widget.api, accounts)..addListener(changed);
    setState(() {});
    submit();
  }

  void changed() {
    if (mounted) setState(() {});
  }

  @override
  void didUpdateWidget(covariant FederatedSearchPage oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (widget.embedded && oldWidget.initialQuery != widget.initialQuery) {
      text.text = widget.initialQuery;
      search?.cancel();
      debounce?.cancel();
      debounce = Timer(const Duration(milliseconds: 350), submit);
    } else if (!widget.active) {
      debounce?.cancel();
      search?.cancel();
    } else if (!oldWidget.active) {
      // Keep completed results and scroll position after opening a detail.
      if (search?.query != text.text.trim()) {
        submit();
      } else {
        for (final source in search?.sources ?? <SearchSource>[]) {
          if (source.error == '搜索已暂停，点击重试') {
            unawaited(search!.retry(source));
          }
        }
      }
    }
  }

  void workChanged() {
    if (widget.api.backgroundWork.paused) {
      debounce?.cancel();
      search?.cancel();
    } else if (foreground) {
      submit();
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    foreground = state == AppLifecycleState.resumed;
    if (!foreground) {
      debounce?.cancel();
      search?.cancel();
    } else {
      submit();
    }
  }

  void submit({bool recordHistory = false}) {
    debounce?.cancel();
    if (!foreground ||
        !widget.active ||
        widget.api.backgroundWork.paused ||
        opening) {
      return;
    }
    final clean = text.text.trim();
    if (recordHistory && clean.isNotEmpty) {
      unawaited(_recordHistory(clean));
    }
    unawaited(search?.search(text.text));
  }

  String get _historyAccountId {
    final session = widget.api.session;
    return session == null ? 'default' : accountKey(session);
  }

  Future<void> _recordHistory(String query) async {
    final prefs = InterfacePreferences(widget.store.prefs);
    await prefs.recordSearchHistory(_historyAccountId, query);
    if (mounted) setState(() {});
  }

  Future<void> _clearHistory() async {
    final ok = await confirmDestructiveAction(
      context,
      title: '清空搜索历史？',
      message: '将清除当前账号在本机保存的全部搜索关键词记录。',
      confirmLabel: '确认清空',
    );
    if (!ok || !mounted) return;
    final prefs = InterfacePreferences(widget.store.prefs);
    await prefs.clearSearchHistory(_historyAccountId);
    if (mounted) setState(() {});
  }

  Future<void> open(SearchSource source, MediaItem item) async {
    if (opening) return;
    final clean = text.text.trim();
    if (clean.isNotEmpty) {
      unawaited(_recordHistory(clean));
    }
    setState(() {
      opening = true;
      openingError = null;
    });
    search?.cancel();
    try {
      await widget.onOpen(source.account, item);
    } catch (error) {
      if (mounted) setState(() => openingError = safeError(error));
    } finally {
      if (mounted) setState(() => opening = false);
    }
  }

  @override
  void dispose() {
    debounce?.cancel();
    search?.dispose();
    text.dispose();
    widget.api.backgroundWork.removeListener(workChanged);
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => widget.embedded
      ? SliverLayoutBuilder(
          builder: (context, constraints) {
            if (text.text.trim().isEmpty) return const SliverToBoxAdapter();
            final results = SliverMainAxisGroup(
              slivers: [
                if (opening)
                  const SliverToBoxAdapter(child: CupertinoActivityIndicator()),
                if (openingError != null)
                  SliverToBoxAdapter(child: Text(openingError!)),
                for (final source in search?.sources ?? <SearchSource>[])
                  ...sourceSlivers(
                    context,
                    source,
                    constraints.crossAxisExtent,
                  ),
              ],
            );
            final scope = PosterActionsScope.maybeOf(context);
            if (scope == null) return results;
            // These items belong to other accounts. Their personal actions
            // become available after opening the matching account's detail.
            return PosterActionsScope(
              sync: scope.sync,
              preferences: scope.preferences,
              feed: scope.feed,
              onItem: scope.onItem,
              enabled: false,
              child: results,
            );
          },
        )
      : Scaffold(
          body: SafeArea(
            child: Column(
              children: [
                CinemaStageHeader(
                  title: '聚合搜索',
                  subtitle: '同时检索全部已保存服务器与账号',
                  leading: CupertinoButton(
                    padding: EdgeInsets.zero,
                    minimumSize: const Size(42, 42),
                    onPressed: () => Navigator.maybePop(context),
                    child: LiquidGlassButtonSurface(
                      circular: true,
                      radius: 21,
                      child: SizedBox.square(
                        dimension: 40,
                        child: Icon(
                          CupertinoIcons.back,
                          size: 19,
                          color: labelColor(context),
                        ),
                      ),
                    ),
                  ),
                ),
                Padding(
                  padding: EdgeInsets.fromLTRB(
                    contentInset(context),
                    4,
                    contentInset(context),
                    10,
                  ),
                  child: CinemaGlassPanel(
                    radius: 18,
                    padding: const EdgeInsets.symmetric(
                      horizontal: 6,
                      vertical: 4,
                    ),
                    child: CupertinoSearchTextField(
                      key: const Key('federated-search'),
                      controller: text,
                      backgroundColor: CupertinoColors.transparent,
                      placeholder: '搜索全部已保存账号的影视',
                      prefixIcon: Icon(
                        CupertinoIcons.search,
                        color: accentColor(context),
                      ),
                      onChanged: (_) {
                        search?.cancel();
                        debounce?.cancel();
                        debounce = Timer(
                          const Duration(milliseconds: 350),
                          submit,
                        );
                      },
                      onSubmitted: (_) => submit(recordHistory: true),
                      onSuffixTap: () {
                        text.clear();
                        setState(() {});
                        submit();
                      },
                    ),
                  ),
                ),
                if (opening) const CupertinoActivityIndicator(),
                if (openingError != null)
                  Padding(
                    padding: const EdgeInsets.symmetric(horizontal: 16),
                    child: Text(openingError!),
                  ),
                Expanded(
                  child: search == null
                      ? const Center(child: CupertinoActivityIndicator())
                      : LayoutBuilder(
                          builder: (context, constraints) {
                            final prefs = InterfacePreferences(
                              widget.store.prefs,
                            );
                            final history = prefs.readSearchHistory(
                              _historyAccountId,
                            );
                            return CustomScrollView(
                              slivers: [
                                if (text.text.trim().isEmpty &&
                                    history.isNotEmpty)
                                  SliverToBoxAdapter(
                                    child: Padding(
                                      padding: EdgeInsets.fromLTRB(
                                        contentInset(context),
                                        4,
                                        contentInset(context),
                                        8,
                                      ),
                                      child: CinemaGlassPanel(
                                        key: const Key('search-history-panel'),
                                        radius: 20,
                                        padding: const EdgeInsets.fromLTRB(
                                          18,
                                          14,
                                          14,
                                          16,
                                        ),
                                        child: Column(
                                          crossAxisAlignment:
                                              CrossAxisAlignment.start,
                                          children: [
                                            Row(
                                              children: [
                                                Icon(
                                                  CupertinoIcons.clock,
                                                  size: 15,
                                                  color: secondaryColor(
                                                    context,
                                                  ),
                                                ),
                                                const SizedBox(width: 6),
                                                Expanded(
                                                  child: Text(
                                                    '搜索历史',
                                                    style: TextStyle(
                                                      fontSize: 13.5,
                                                      fontWeight:
                                                          FontWeight.w700,
                                                      color: labelColor(
                                                        context,
                                                      ),
                                                    ),
                                                  ),
                                                ),
                                                CupertinoButton(
                                                  key: const Key(
                                                    'search-history-clear',
                                                  ),
                                                  padding:
                                                      const EdgeInsets.symmetric(
                                                        horizontal: 10,
                                                        vertical: 4,
                                                      ),
                                                  minimumSize: Size.zero,
                                                  onPressed: _clearHistory,
                                                  child: Text(
                                                    '清空',
                                                    style: TextStyle(
                                                      fontSize: 12.5,
                                                      color: secondaryColor(
                                                        context,
                                                      ),
                                                    ),
                                                  ),
                                                ),
                                              ],
                                            ),
                                            const SizedBox(height: 10),
                                            Wrap(
                                              spacing: 8,
                                              runSpacing: 8,
                                              children: [
                                                for (final term in history)
                                                  CupertinoButton(
                                                    padding: EdgeInsets.zero,
                                                    minimumSize: Size.zero,
                                                    onPressed: () {
                                                      text.text = term;
                                                      text.selection =
                                                          TextSelection.collapsed(
                                                            offset: term.length,
                                                          );
                                                      setState(() {});
                                                      submit(
                                                        recordHistory: true,
                                                      );
                                                    },
                                                    child:
                                                        LiquidGlassButtonSurface(
                                                          radius: 16,
                                                          padding:
                                                              const EdgeInsets.symmetric(
                                                                horizontal: 13,
                                                                vertical: 7,
                                                              ),
                                                          child: Text(
                                                            term,
                                                            style: TextStyle(
                                                              fontSize: 13,
                                                              color: labelColor(
                                                                context,
                                                              ),
                                                            ),
                                                          ),
                                                        ),
                                                  ),
                                              ],
                                            ),
                                          ],
                                        ),
                                      ),
                                    ),
                                  ),
                                if (text.text.trim().isEmpty)
                                  SliverToBoxAdapter(
                                    child: Padding(
                                      padding: EdgeInsets.all(
                                        contentInset(context),
                                      ),
                                      child: CinemaGlassPanel(
                                        radius: 20,
                                        padding: const EdgeInsets.all(22),
                                        child: Row(
                                          children: [
                                            const SettingsIcon(
                                              CupertinoIcons.search,
                                            ),
                                            const SizedBox(width: 14),
                                            Expanded(
                                              child: Text(
                                                '输入片名，同时搜索不同服务器和账号。结果按来源展示。',
                                                style: TextStyle(
                                                  fontSize: 13.5,
                                                  height: 1.45,
                                                  color: secondaryColor(
                                                    context,
                                                  ),
                                                ),
                                              ),
                                            ),
                                          ],
                                        ),
                                      ),
                                    ),
                                  ),
                                for (final source in search!.sources)
                                  ...sourceSlivers(
                                    context,
                                    source,
                                    constraints.maxWidth,
                                  ),
                              ],
                            );
                          },
                        ),
                ),
              ],
            ),
          ),
        );
  List<Widget> sourceSlivers(
    BuildContext context,
    SearchSource source,
    double width,
  ) {
    final session = source.account.session;
    final items = widget.store.homeOrder.visible(session, source.items);
    final metrics = LibraryGridMetrics(
      width,
      MediaQuery.textScalerOf(context).scale(14) / 14,
      LibraryDisplay.posters,
      phone: phoneLayout(context),
    );
    return [
      SliverToBoxAdapter(
        child: Padding(
          padding: EdgeInsets.fromLTRB(
            contentInset(context),
            12,
            contentInset(context),
            8,
          ),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Wrap(
                spacing: 8,
                runSpacing: 6,
                crossAxisAlignment: WrapCrossAlignment.center,
                children: [
                  CinemaStageBadge(
                    icon: CupertinoIcons.cloud,
                    label:
                        '${widget.store.accountDisplays.read(session).name(session)} · ${accountServer(session)}',
                    accent: true,
                  ),
                  if (!source.busy && source.error == null && items.isNotEmpty)
                    CinemaStageBadge(label: '${items.length} 项'),
                ],
              ),
              if (source.busy)
                const Padding(
                  padding: EdgeInsets.all(8),
                  child: CupertinoActivityIndicator(),
                ),
              if (source.error != null)
                Padding(
                  padding: const EdgeInsets.only(top: 8),
                  child: CupertinoButton(
                    padding: EdgeInsets.zero,
                    onPressed: opening || source.busy || source.account.needsLogin
                        ? null
                        : () => search!.retry(source),
                    child: LiquidGlassButtonSurface(
                      radius: 16,
                      padding: const EdgeInsets.symmetric(
                        horizontal: 12,
                        vertical: 7,
                      ),
                      child: Text(
                        '${source.error}${source.account.needsLogin ? '' : ' · 点击重试'}',
                        style: TextStyle(
                          fontSize: 13,
                          color: accentColor(context),
                        ),
                      ),
                    ),
                  ),
                ),
              if (!source.busy &&
                  source.error == null &&
                  items.isEmpty &&
                  search!.query.isNotEmpty)
                Padding(
                  padding: const EdgeInsets.only(top: 8),
                  child: Text(
                    '该来源没有匹配结果',
                    style: TextStyle(
                      fontSize: 12.5,
                      color: secondaryColor(context),
                    ),
                  ),
                ),
            ],
          ),
        ),
      ),
      SliverPadding(
        padding: EdgeInsets.only(
          left: metrics.inset,
          right: metrics.rightInset,
        ),
        sliver: SliverGrid(
          gridDelegate: SliverGridDelegateWithFixedCrossAxisCount(
            crossAxisCount: metrics.columns,
            mainAxisExtent: metrics.rowHeight,
            crossAxisSpacing: metrics.spacing,
            mainAxisSpacing: 12,
          ),
          delegate: SliverChildBuilderDelegate(
            (context, i) => LibraryPosterCard(
              key: ValueKey('${source.account.id}:${items[i].id}'),
              item: items[i],
              api: source.api,
              active:
                  widget.active &&
                  foreground &&
                  !opening &&
                  !widget.api.backgroundWork.paused,
              onTap: () => open(source, items[i]),
            ),
            childCount: items.length,
          ),
        ),
      ),
      if (source.more)
        SliverToBoxAdapter(
          child: CupertinoButton(
            onPressed: source.busy || opening
                ? null
                : () => search!.more(source),
            child: const Text('加载该来源更多结果'),
          ),
        ),
    ];
  }
}
