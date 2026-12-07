import 'dart:io';
import 'package:flutter/services.dart';

class SystemMedia {
  static const channel = MethodChannel('yingyu/media-control');
  static int _sequence = 0;
  int owner = 0;
  Object? _lastState;
  Duration? _position;
  DateTime? _sentAt;
  double _lastSpeed = 1;
  bool _shown = false;

  void bind(Future<void> Function(MethodCall) command) {
    if (Platform.isAndroid) channel.setMethodCallHandler(command);
  }

  void renew() {
    clear();
    owner = ++_sequence;
  }

  Future<void> _send(String method, Map<String, Object> arguments) async {
    try {
      await channel.invokeMethod<void>(method, arguments);
    } on PlatformException {
      // System UI is optional; a vendor failure must not interrupt playback.
    } on MissingPluginException {
      // No native media integration on this engine.
    }
  }

  void update({
    required String title,
    required String mode,
    required Duration position,
    required Duration duration,
    required double speed,
    required bool interactive,
  }) {
    if (!Platform.isAndroid || owner == 0) return;
    final now = DateTime.now();
    final state = (title, mode, duration.inSeconds, speed, interactive);
    if (_lastState == state && _position != null) {
      if (mode == 'playing' && _sentAt != null) {
        // Android PlaybackState extrapolates position using speed + elapsedRealtime.
        // Only resync on >= 2s drift/seek or a 30s heartbeat instead of 1 Hz IPC.
        final elapsed = now.difference(_sentAt!);
        final expectedMs =
            _position!.inMilliseconds +
            (elapsed.inMilliseconds * _lastSpeed).round();
        final driftMs = (position.inMilliseconds - expectedMs).abs();
        if (elapsed < const Duration(seconds: 30) && driftMs < 2000) {
          return;
        }
      } else if ((position - _position!).abs() < const Duration(seconds: 1)) {
        return;
      }
    }
    _lastState = state;
    _position = position;
    _sentAt = now;
    _lastSpeed = speed;
    _shown = true;
    _send('state', {
      'owner': owner,
      'title': title,
      'mode': mode,
      'position': position.inMilliseconds,
      'duration': duration.inMilliseconds,
      'speed': speed,
      'interactive': interactive,
    });
  }

  void clear() {
    if (!_shown) return;
    _shown = false;
    _lastState = null;
    _position = null;
    _sentAt = null;
    _send('clear', {'owner': owner});
  }

  void dispose() {
    clear();
    if (Platform.isAndroid && owner == _sequence) {
      channel.setMethodCallHandler(null);
    }
  }
}
