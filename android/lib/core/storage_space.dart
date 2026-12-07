import 'dart:io';
import 'package:flutter/services.dart';
// Public platform dependency already pinned by the application.
// ignore: depend_on_referenced_packages
import 'package:path_provider/path_provider.dart';

class DiskSpaceSnapshot {
  const DiskSpaceSnapshot({
    required this.availableBytes,
    required this.totalBytes,
  });

  final int availableBytes;
  final int totalBytes;

  bool get valid => availableBytes >= 0 && totalBytes > 0;
  int get usedBytes => valid ? (totalBytes - availableBytes).clamp(0, totalBytes) : 0;
  bool get isLow => valid && availableBytes < StorageSpace.minFreeReserveBytes;
}

class StorageBreakdown {
  const StorageBreakdown({
    required this.offlineVideosBytes,
    required this.videoCacheBytes,
    required this.posterBytes,
    required this.artworkBytes,
    required this.landscapeBytes,
    required this.actorBytes,
    required this.browseBytes,
    required this.otherBytes,
    this.disk,
  });

  final int offlineVideosBytes;
  final int videoCacheBytes;
  final int posterBytes;
  final int artworkBytes;
  final int landscapeBytes;
  final int actorBytes;
  final int browseBytes;
  final int otherBytes;
  final DiskSpaceSnapshot? disk;

  int get totalImagesBytes =>
      posterBytes + artworkBytes + landscapeBytes + actorBytes;
  int get totalTempCacheBytes =>
      videoCacheBytes + totalImagesBytes + browseBytes + otherBytes;
  int get totalAppBytes => offlineVideosBytes + totalTempCacheBytes;
}

class StoragePermissionSnapshot {
  const StoragePermissionSnapshot({
    required this.appStorageReady,
    required this.mediaGranted,
    required this.notificationsGranted,
    required this.sdk,
  });

  final bool appStorageReady;
  final bool mediaGranted;
  final bool notificationsGranted;
  final int sdk;

  bool get allGranted => mediaGranted && notificationsGranted;
}

class StorageSpace {
  static const MethodChannel _channel = MethodChannel('yingyu/storage');

  /// Keep at least 2 GiB free on Android devices so offline downloads or
  /// playback fragment caches never starve the OS or corrupt databases.
  static const int minFreeReserveBytes = 2 * 1024 * 1024 * 1024;

  /// Optional test hook for deterministic disk-space simulation.
  static Future<DiskSpaceSnapshot?> Function()? testOverride;

  static Future<StoragePermissionSnapshot?> permissionStatus() async {
    if (!Platform.isAndroid) return null;
    try {
      final raw = await _channel.invokeMapMethod<Object?, Object?>(
        'permissionStatus',
      );
      return _parsePermissionMap(raw);
    } catch (_) {
      return null;
    }
  }

  static Future<StoragePermissionSnapshot?> requestPermissions() async {
    if (!Platform.isAndroid) return null;
    try {
      final raw = await _channel.invokeMapMethod<Object?, Object?>(
        'requestPermissions',
      );
      return _parsePermissionMap(raw);
    } catch (_) {
      return null;
    }
  }

  static Future<bool> openAppSettings() async {
    if (!Platform.isAndroid) return false;
    try {
      return await _channel.invokeMethod<bool>('openAppSettings') ?? false;
    } catch (_) {
      return false;
    }
  }

  static StoragePermissionSnapshot? _parsePermissionMap(
    Map<Object?, Object?>? raw,
  ) {
    if (raw == null) return null;
    return StoragePermissionSnapshot(
      appStorageReady: raw['appStorageReady'] == true,
      mediaGranted: raw['mediaGranted'] == true,
      notificationsGranted: raw['notificationsGranted'] == true,
      sdk: raw['sdk'] is int ? raw['sdk'] as int : 0,
    );
  }

  static Future<void> clearDiscMetaCache() async {
    try {
      final support = await getApplicationSupportDirectory();
      final dir = Directory('${support.path}/yingyu-disc-meta-v1');
      if (await dir.exists()) {
        await dir.delete(recursive: true);
      }
    } catch (_) {}
  }

  static Future<DiskSpaceSnapshot?> query({String? path}) async {
    final override = testOverride;
    if (override != null) return override();
    if (!Platform.isAndroid) return null;
    try {
      final raw = await _channel.invokeMapMethod<Object?, Object?>(
        'space',
        path == null ? null : <String, Object?>{'path': path},
      );
      if (raw == null) return null;
      final available = raw['availableBytes'];
      final total = raw['totalBytes'];
      if (available is int && total is int && available >= 0 && total > 0) {
        return DiskSpaceSnapshot(availableBytes: available, totalBytes: total);
      }
    } catch (_) {}
    return null;
  }

  /// Checks whether the target partition has room for [additionalBytes] while
  /// still preserving [minFreeReserveBytes]. Returns null if OK, or a
  /// human-friendly Chinese deficit message if insufficient.
  static Future<String?> checkRoomFor(
    int additionalBytes, {
    String? path,
  }) async {
    final snap = await query(path: path);
    if (snap == null || !snap.valid) return null;
    final needed = (additionalBytes > 0 ? additionalBytes : 0) +
        minFreeReserveBytes;
    if (snap.availableBytes >= needed) return null;
    final shortfall = needed - snap.availableBytes;
    return '存储空间不足（还差 ${formatBytes(shortfall)}，系统需保留 2 GB 安全余量），请先清理缓存后继续';
  }

  static Future<bool> hasCacheHeadroom({String? path}) async {
    final snap = await query(path: path);
    if (snap == null || !snap.valid) return true;
    return snap.availableBytes >= minFreeReserveBytes;
  }

  static Future<int> directoryBytes(Directory dir) async {
    try {
      if (!await dir.exists()) return 0;
      var total = 0;
      await for (final entity in dir.list(recursive: true, followLinks: false)) {
        if (entity is File) {
          try {
            total += await entity.length();
          } catch (_) {}
        }
      }
      return total;
    } catch (_) {
      return 0;
    }
  }

  static Future<int> fileBytes(File file) async {
    try {
      if (!await file.exists()) return 0;
      return await file.length();
    } catch (_) {
      return 0;
    }
  }

  static Future<int> _discSpoolBytes(Directory tempDir) async {
    try {
      if (!await tempDir.exists()) return 0;
      var total = 0;
      await for (final entity in tempDir.list(followLinks: false)) {
        final name = entity.uri.pathSegments.isEmpty
            ? ''
            : entity.uri.pathSegments.last;
        if (!name.startsWith('yingyu-disc-spool')) continue;
        if (entity is File) {
          try {
            total += await entity.length();
          } catch (_) {}
        } else if (entity is Directory) {
          total += await directoryBytes(entity);
        }
      }
      return total;
    } catch (_) {
      return 0;
    }
  }

  static Future<StorageBreakdown> scanBreakdown({
    required int offlineVideosBytes,
    required int videoCacheBytes,
    int browseBytes = 0,
    Directory? supportDir,
    Directory? tempDir,
  }) async {
    final disk = await query();
    var offline = offlineVideosBytes;
    var videoCache = videoCacheBytes;
    var posters = 0, artwork = 0, landscape = 0, actors = 0, browse = browseBytes, other = 0;
    try {
      final temp = tempDir ?? await getTemporaryDirectory();
      final support = supportDir ?? await getApplicationSupportDirectory();
      final results = await Future.wait<int>([
        // 0-3: PersistentImageFiles primary locations
        directoryBytes(Directory('${support.path}/yingyu-images/yingyu-posters-v1')),
        directoryBytes(Directory('${support.path}/yingyu-images/yingyu-detail-artwork-v1')),
        directoryBytes(Directory('${support.path}/yingyu-images/yingyu-landscape-v1')),
        directoryBytes(Directory('${support.path}/yingyu-images/yingyu-people-v1')),
        // 4-7: Legacy temp image cache locations (if not yet migrated)
        directoryBytes(Directory('${temp.path}/yingyu-posters-v1')),
        directoryBytes(Directory('${temp.path}/yingyu-detail-artwork-v1')),
        directoryBytes(Directory('${temp.path}/yingyu-landscape-v1')),
        directoryBytes(Directory('${temp.path}/yingyu-people-v1')),
        // 8-9: Playback video cache & offline downloads on disk
        directoryBytes(Directory('${support.path}/yingyu-video-cache-v1')),
        directoryBytes(Directory('${support.path}/yingyu-offline-downloads-v1')),
        // 10: Disc temporary spool files
        _discSpoolBytes(temp),
        // 11: Legacy browse cache directory (if any)
        directoryBytes(Directory('${support.path}/browse_cache')),
        // 12-16: Shaders, danmaku, logs, disc metadata index cache, image refs
        directoryBytes(Directory('${temp.path}/mpv-shaders-v1')),
        directoryBytes(Directory('${temp.path}/danmaku-v2')),
        directoryBytes(Directory('${support.path}/logs')),
        directoryBytes(Directory('${support.path}/yingyu-disc-meta-v1')),
        fileBytes(File('${support.path}/image-references-v1.jsonl')),
      ]);
      posters = results[0] + results[4];
      artwork = results[1] + results[5];
      landscape = results[2] + results[6];
      actors = results[3] + results[7];
      final diskVideoCache = results[8] + results[10];
      if (diskVideoCache > videoCache) videoCache = diskVideoCache;
      if (results[9] > offline) offline = results[9];
      browse = browseBytes + results[11];
      other = results[12] + results[13] + results[14] + results[15] + results[16];
    } catch (_) {}
    return StorageBreakdown(
      offlineVideosBytes: offline,
      videoCacheBytes: videoCache,
      posterBytes: posters,
      artworkBytes: artwork,
      landscapeBytes: landscape,
      actorBytes: actors,
      browseBytes: browse,
      otherBytes: other,
      disk: disk,
    );
  }

  static String formatBytes(int bytes) {
    if (bytes <= 0) return '0 B';
    const kb = 1024.0;
    const mb = kb * 1024;
    const gb = mb * 1024;
    if (bytes >= gb) return '${(bytes / gb).toStringAsFixed(bytes >= 10 * gb ? 1 : 2)} GB';
    if (bytes >= mb) return '${(bytes / mb).toStringAsFixed(bytes >= 100 * mb ? 0 : 1)} MB';
    if (bytes >= kb) return '${(bytes / kb).toStringAsFixed(0)} KB';
    return '$bytes B';
  }
}
