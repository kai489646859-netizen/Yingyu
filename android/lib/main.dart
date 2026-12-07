import 'dart:async';
import 'dart:io';
// ignore: depend_on_referenced_packages
import 'package:path_provider/path_provider.dart';
import 'core/image_references.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:liquid_glass_widgets/liquid_glass_widgets.dart';
import 'package:media_kit/media_kit.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'app.dart';
import 'ui/liquid_glass_button.dart';
import 'core/emby.dart';
import 'core/interface_preferences.dart';
import 'core/store.dart';
import 'core/log.dart';
import 'playback/device.dart';
import 'version.dart';
import 'core/process_exit.dart';
import 'core/server_line_privacy.dart';

String _formatRedactedStack(StackTrace? stack) {
  if (stack == null) return '';
  final frames = stack
      .toString()
      .split('\n')
      .map((line) => line.trim())
      .where((line) => line.isNotEmpty)
      .take(16)
      .join(' | ');
  return redactLog(frames);
}

void _installGlobalErrorCapture(DiagnosticLog log) {
  final lastByKey = <String, DateTime>{};
  void record(String source, Object error, StackTrace? stack) {
    final now = DateTime.now();
    final key = '$source:${error.runtimeType}';
    final prev = lastByKey[key];
    if (prev != null && now.difference(prev) < const Duration(seconds: 5)) {
      return;
    }
    if (lastByKey.length >= 32) lastByKey.remove(lastByKey.keys.first);
    lastByKey[key] = now;
    final stackText = _formatRedactedStack(stack);
    final summary =
        '$source：${error.runtimeType}：${redactLog(error.toString())}'
        '${stackText.isEmpty ? '' : '；堆栈=$stackText'}';
    log.add(LogArea.app, summary, level: LogLevel.error);
  }

  final previousFlutterError = FlutterError.onError;
  FlutterError.onError = (FlutterErrorDetails details) {
    record('Flutter 未捕获异常', details.exception, details.stack);
    if (previousFlutterError != null) {
      previousFlutterError(details);
    } else {
      FlutterError.presentError(details);
    }
  };
  PlatformDispatcher.instance.onError = (Object error, StackTrace stack) {
    record('Dart 异步未捕获异常', error, stack);
    return false;
  };
}

Future<void> _recordStartupEnvironment(
  DiagnosticLog log,
  AppStore store,
  int bufferMiB,
) async {
  try {
    final identity = await Device.identity();
    log.add(LogArea.app, identity.diagnostic);
  } catch (_) {}
  try {
    final ui = InterfacePreferences(store.prefs);
    log.add(
      LogArea.app,
      '运行配置摘要（非敏感）：内存缓冲=${bufferMiB}MiB；'
      'HDR测试=${store.nativeHdr ? "开" : "关"}；'
      '前向缓存=${store.playbackCacheGB}GB；'
      '默认倍速=${ui.defaultPlaybackRate}x；'
      '音频直通=${ui.audioPassthrough ? "开" : "关"}；'
      '画中画=${ui.pipEnabled ? "开" : "关"}；'
      '字幕HDR峰值=${ui.subtitleHdrPeak}；'
      '图片限流=${ui.imageRequestLimit}；'
      '减少动态=${ui.reducedMotion ? "开" : "关"}',
    );
  } catch (_) {}
}

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  unawaited(
    LiquidGlassWidgets.initialize(
      enablePerformanceMonitor: false,
    ).catchError((_) {}),
  );
  unawaited(RdevLiquidGlassShader.ensureLoaded());
  LicenseRegistry.addLicense(() async* {
    yield LicenseEntryWithLineBreaks([
      '映屿与 libmpv 原生依赖',
    ], await rootBundle.loadString('assets/OPEN_SOURCE_NOTICES.txt'));
  });
  MediaKit.ensureInitialized();
  final prefs = await SharedPreferences.getInstance();
  ServerLinePrivacy.current = ServerLinePrivacy(prefs);
  final log = await DiagnosticLog.open(prefs, console: false);
  _installGlobalErrorCapture(log);
  ImageReferences images;
  try {
    images = ImageReferences(
      file: File(
        '${(await getApplicationSupportDirectory()).path}/image-references-v1.jsonl',
      ),
    );
    await images.load();
  } catch (_) {
    images = ImageReferences()
      ..healthy = false
      ..warning = '图片引用目录暂不可用，已保留图片缓存';
  }
  final store = AppStore(prefs, log: log, images: images);
  unawaited(recordPreviousExit(log));
  log.add(
    LogArea.app,
    '软件启动；构建=$diagnosticBuild；日志上限=${DiagnosticLog.limit} 条',
  );
  final bufferMiB = await Device.memory();
  unawaited(_recordStartupEnvironment(log, store, bufferMiB));
  PaintingBinding.instance.imageCache.maximumSizeBytes =
      bufferMiB.clamp(32, 96) * 1024 * 1024;
  runApp(
    YingyuApp(
      store: store,
      api: EmbyClient(log: log),
      bufferMiB: bufferMiB,
    ),
  );
}
