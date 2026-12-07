import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';

import '../core/app_update.dart';
import '../core/log.dart';
import '../core/store.dart';
import 'release_notes.dart';

class AndroidUpdateAnnouncement extends StatefulWidget {
  const AndroidUpdateAnnouncement({
    super.key,
    required this.store,
    required this.child,
  });

  final AppStore store;
  final Widget child;

  @override
  State<AndroidUpdateAnnouncement> createState() =>
      _AndroidUpdateAnnouncementState();
}

enum _UpdateChoice { openUpdate, remindLater, skipVersion }

class AndroidUpdateDialog extends StatelessWidget {
  const AndroidUpdateDialog({
    super.key,
    required this.release,
    required this.onSkip,
    required this.onLater,
    required this.onUpdate,
  });

  final AndroidRelease release;
  final VoidCallback onSkip, onLater, onUpdate;

  @override
  Widget build(BuildContext context) {
    final size = (release.size / (1024 * 1024)).toStringAsFixed(1);
    final notes = release.announcement;
    final width = (MediaQuery.sizeOf(context).width - 40).clamp(0.0, 480.0);
    return PopScope(
      canPop: false,
      child: AlertDialog(
        title: const Text('检测到新版本'),
        // Cinema-mode button builders require concrete layout constraints.
        insetPadding: const EdgeInsets.symmetric(horizontal: 20, vertical: 24),
        constraints: BoxConstraints.tightFor(width: width),
        scrollable: true,
        content: Text(
          [
            '映屿 Android ${release.version} 已发布，安装包约 $size MB。',
            if (notes.isNotEmpty) notes,
          ].join('\n\n'),
        ),
        actions: [
          TextButton(onPressed: onSkip, child: const Text('当前版本不再提示')),
          TextButton(onPressed: onLater, child: const Text('稍后提醒')),
          FilledButton(onPressed: onUpdate, child: const Text('前往更新')),
        ],
      ),
    );
  }
}

class _AndroidUpdateAnnouncementState extends State<AndroidUpdateAnnouncement>
    with WidgetsBindingObserver {
  static const _checkedDayKey = 'android.update.announcement.checked_day';
  static const _skippedVersionKey =
      'android.update.announcement.skipped_version';

  final _update = AndroidAppUpdate.shared;
  Timer? _timer;
  String? _openedDay, _checkedDay, _skippedVersion;
  AndroidRelease? _pending;
  bool _checking = false, _showing = false;

  bool get _foreground =>
      WidgetsBinding.instance.lifecycleState == AppLifecycleState.resumed;
  bool get _busy =>
      _update.checking || _update.downloading || _update.installing;

  static String _today() {
    final now = DateTime.now();
    return '${now.year}-${now.month}-${now.day}';
  }

  @override
  void initState() {
    super.initState();
    if (!Platform.isAndroid) return;
    final prefs = widget.store.prefs;
    _checkedDay = prefs.getString(_checkedDayKey);
    _skippedVersion = prefs.getString(_skippedVersionKey);
    _update.observePlatformState(true);
    _update.addListener(_schedule);
    WidgetsBinding.instance.addObserver(this);
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted && _foreground) _onForeground();
    });
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      _onForeground();
    } else {
      _timer?.cancel();
      _timer = null;
    }
  }

  void _onForeground() {
    _openedDay = _today();
    unawaited(_update.refreshInstallState());
    _schedule();
  }

  void _schedule() {
    if (!_foreground || _checking || _showing || _busy || _timer != null) {
      return;
    }
    if (_openedDay == null || (_pending == null && _checkedDay == _openedDay)) {
      return;
    }
    _timer = Timer(
      _pending == null ? const Duration(seconds: 2) : Duration.zero,
      () {
        _timer = null;
        if (mounted && _foreground) unawaited(_checkOrShow());
      },
    );
  }

  Future<void> _checkOrShow() async {
    if (_busy) return;
    if (_openedDay != _checkedDay) _pending = null;
    if (_pending case final release?) {
      await _show(release);
      return;
    }
    if (_checkedDay == _openedDay) return;
    _checking = true;
    try {
      await _update.restore();
      if (!mounted || !_foreground || _busy) return;
      final today = _openedDay!;
      _checkedDay = today;
      unawaited(_save(_checkedDayKey, today));
      final log = widget.store.log;
      final release = await _update.check(
        quiet: true,
        diagnostic: (detail) => log.add(LogArea.app, '应用更新 · $detail'),
      );
      if (mounted && release != null && release.isNewerThan(_skippedVersion)) {
        _pending = release;
      }
    } finally {
      _checking = false;
      if (mounted) _schedule();
    }
  }

  Future<void> _save(String key, String value) async {
    try {
      await widget.store.prefs.setString(key, value);
    } catch (_) {
      // Keep the in-memory choice if the device cannot persist preferences.
    }
  }

  Future<void> _show(AndroidRelease release) async {
    _pending = null;
    if (_update.release?.version != release.version) return;
    _showing = true;
    try {
      final navigator = Navigator.of(context, rootNavigator: true);
      final choice = await showDialog<_UpdateChoice>(
        context: context,
        useRootNavigator: true,
        barrierDismissible: false,
        builder: (context) => AndroidUpdateDialog(
          release: release,
          onSkip: () => navigator.pop(_UpdateChoice.skipVersion),
          onLater: () => navigator.pop(_UpdateChoice.remindLater),
          onUpdate: () => navigator.pop(_UpdateChoice.openUpdate),
        ),
      );
      if (!mounted) return;
      if (choice == _UpdateChoice.skipVersion) {
        _skippedVersion = release.version;
        await _save(_skippedVersionKey, release.version);
      } else if (choice == _UpdateChoice.openUpdate) {
        unawaited(openUpdateSettings(context, widget.store.log));
      }
    } finally {
      _showing = false;
      if (mounted) _schedule();
    }
  }

  @override
  void dispose() {
    if (Platform.isAndroid) {
      _timer?.cancel();
      _update.removeListener(_schedule);
      _update.observePlatformState(false);
      WidgetsBinding.instance.removeObserver(this);
    }
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => widget.child;
}
