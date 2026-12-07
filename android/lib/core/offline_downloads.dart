import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter/foundation.dart';
// Public platform dependency already pinned by the application.
// ignore: depend_on_referenced_packages
import 'package:path_provider/path_provider.dart';
import 'accounts.dart';
import 'emby.dart';
import 'log.dart';
import 'models.dart';
import 'storage_space.dart';

enum OfflineDownloadStatus { queued, downloading, paused, completed, failed }

String offlineAccountScope(Session account) =>
    sha256.convert(utf8.encode(accountKey(account))).toString();

String _taskKey(String scope, String itemId, String sourceId) => sha256
    .convert(utf8.encode(jsonEncode([scope, itemId, sourceId])))
    .toString()
    .substring(0, 24);

String _safeExtension(String? container, String? url) {
  final candidate = (container ?? '').trim().toLowerCase();
  if (RegExp(r'^[a-z0-9]{2,6}$').hasMatch(candidate)) {
    return '.$candidate';
  }
  final path = Uri.tryParse(url ?? '')?.path ?? '';
  final dot = path.lastIndexOf('.');
  if (dot >= 0 && dot < path.length - 1) {
    final ext = path.substring(dot + 1).toLowerCase();
    if (RegExp(r'^[a-z0-9]{2,6}$').hasMatch(ext)) {
      return '.$ext';
    }
  }
  return '.mkv';
}

bool _sameOrigin(Uri a, Uri b) =>
    a.scheme.toLowerCase() == b.scheme.toLowerCase() &&
    a.host.toLowerCase() == b.host.toLowerCase() &&
    a.port == b.port;

int? _parseContentRangeTotal(String? header) {
  if (header == null || header.isEmpty) return null;
  final match = RegExp(r'bytes\s+\d+-\d+/(\d+)').firstMatch(header);
  if (match == null) return null;
  return int.tryParse(match.group(1)!);
}

class OfflineDownloadTask {
  const OfflineDownloadTask({
    required this.id,
    required this.accountScope,
    required this.itemId,
    required this.sourceId,
    required this.title,
    this.subtitle = '',
    this.itemType = 'Movie',
    this.seriesId = '',
    this.seriesName = '',
    this.seasonId = '',
    this.parentIndexNumber,
    this.indexNumber,
    this.container = '.mkv',
    this.sourceLabel = '',
    this.runtimeTicks = 0,
    this.status = OfflineDownloadStatus.queued,
    this.downloadedBytes = 0,
    this.totalBytes = 0,
    this.fileName = '',
    this.error,
    required this.updatedAt,
  });

  final String id;
  final String accountScope;
  final String itemId;
  final String sourceId;
  final String title;
  final String subtitle;
  final String itemType;
  final String seriesId;
  final String seriesName;
  final String seasonId;
  final int? parentIndexNumber;
  final int? indexNumber;
  final String container;
  final String sourceLabel;
  final int runtimeTicks;
  final OfflineDownloadStatus status;
  final int downloadedBytes;
  final int totalBytes;
  final String fileName;
  final String? error;
  final DateTime updatedAt;

  bool get isCompleted => status == OfflineDownloadStatus.completed;
  bool get isActive =>
      status == OfflineDownloadStatus.downloading ||
      status == OfflineDownloadStatus.queued;

  double? get progress {
    if (isCompleted) return 1.0;
    if (totalBytes <= 0) return null;
    return (downloadedBytes / totalBytes).clamp(0.0, 1.0);
  }

  MediaItem toOfflineMediaItem() => MediaItem({
    'Id': itemId,
    'Name': title,
    'Type': itemType.isEmpty ? 'Movie' : itemType,
    if (runtimeTicks > 0) 'RunTimeTicks': runtimeTicks,
    if (seriesId.isNotEmpty) 'SeriesId': seriesId,
    if (seriesName.isNotEmpty) 'SeriesName': seriesName,
    if (seasonId.isNotEmpty) 'SeasonId': seasonId,
    if (parentIndexNumber != null) 'ParentIndexNumber': parentIndexNumber,
    if (indexNumber != null) 'IndexNumber': indexNumber,
  });

  OfflineDownloadTask copyWith({
    OfflineDownloadStatus? status,
    int? downloadedBytes,
    int? totalBytes,
    String? fileName,
    String? error,
    bool clearError = false,
    DateTime? updatedAt,
  }) => OfflineDownloadTask(
    id: id,
    accountScope: accountScope,
    itemId: itemId,
    sourceId: sourceId,
    title: title,
    subtitle: subtitle,
    itemType: itemType,
    seriesId: seriesId,
    seriesName: seriesName,
    seasonId: seasonId,
    parentIndexNumber: parentIndexNumber,
    indexNumber: indexNumber,
    container: container,
    sourceLabel: sourceLabel,
    runtimeTicks: runtimeTicks,
    status: status ?? this.status,
    downloadedBytes: downloadedBytes ?? this.downloadedBytes,
    totalBytes: totalBytes ?? this.totalBytes,
    fileName: fileName ?? this.fileName,
    error: clearError ? null : (error ?? this.error),
    updatedAt: updatedAt ?? this.updatedAt,
  );

  Map<String, dynamic> toJson() => {
    'id': id,
    'accountScope': accountScope,
    'itemId': itemId,
    'sourceId': sourceId,
    'title': title,
    'subtitle': subtitle,
    'itemType': itemType,
    if (seriesId.isNotEmpty) 'seriesId': seriesId,
    if (seriesName.isNotEmpty) 'seriesName': seriesName,
    if (seasonId.isNotEmpty) 'seasonId': seasonId,
    if (parentIndexNumber != null) 'parentIndexNumber': parentIndexNumber,
    if (indexNumber != null) 'indexNumber': indexNumber,
    'container': container,
    'sourceLabel': sourceLabel,
    'runtimeTicks': runtimeTicks,
    'status': status.name,
    'downloadedBytes': downloadedBytes,
    'totalBytes': totalBytes,
    'fileName': fileName,
    if (error != null && error!.isNotEmpty) 'error': error,
    'updatedAt': updatedAt.toUtc().toIso8601String(),
  };

  static OfflineDownloadTask? fromJson(Map<String, dynamic> json) {
    final id = json['id']?.toString() ?? '';
    final scope = json['accountScope']?.toString() ?? '';
    final itemId = json['itemId']?.toString() ?? '';
    if (id.isEmpty || scope.isEmpty || itemId.isEmpty) return null;
    final statusName = json['status']?.toString() ?? '';
    final status =
        OfflineDownloadStatus.values
            .where((v) => v.name == statusName)
            .firstOrNull ??
        OfflineDownloadStatus.paused;
    return OfflineDownloadTask(
      id: id,
      accountScope: scope,
      itemId: itemId,
      sourceId: json['sourceId']?.toString() ?? '',
      title: json['title']?.toString() ?? '未命名影片',
      subtitle: json['subtitle']?.toString() ?? '',
      itemType: json['itemType']?.toString() ?? 'Movie',
      seriesId: json['seriesId']?.toString() ?? '',
      seriesName: json['seriesName']?.toString() ?? '',
      seasonId: json['seasonId']?.toString() ?? '',
      parentIndexNumber: json['parentIndexNumber'] is num
          ? (json['parentIndexNumber'] as num).toInt()
          : null,
      indexNumber: json['indexNumber'] is num
          ? (json['indexNumber'] as num).toInt()
          : null,
      container: json['container']?.toString() ?? '.mkv',
      sourceLabel: json['sourceLabel']?.toString() ?? '',
      runtimeTicks: json['runtimeTicks'] is num
          ? (json['runtimeTicks'] as num).toInt()
          : 0,
      status: status,
      downloadedBytes: json['downloadedBytes'] is num
          ? (json['downloadedBytes'] as num).toInt()
          : 0,
      totalBytes: json['totalBytes'] is num
          ? (json['totalBytes'] as num).toInt()
          : 0,
      fileName: json['fileName']?.toString() ?? '',
      error: json['error']?.toString(),
      updatedAt:
          DateTime.tryParse(json['updatedAt']?.toString() ?? '') ??
          DateTime.now().toUtc(),
    );
  }
}

class _ActiveDownload {
  bool cancelled = false;
  HttpClient? client;
  StreamSubscription<List<int>>? subscription;
  void cancel() {
    cancelled = true;
    unawaited(subscription?.cancel());
    client?.close(force: true);
  }
}

class _PendingDownload {
  _PendingDownload(this.task, this.route);
  final OfflineDownloadTask task;
  final PlaybackRoute route;
}

/// Account-scoped resumable offline media downloader and local file registry.
/// Never writes server URLs, tokens, cookies, or credentials to disk.
class OfflineDownloadManager extends ChangeNotifier {
  static const int maxConcurrent = 2;

  OfflineDownloadManager({
    Future<Directory> Function()? directory,
    HttpClient Function()? httpClientFactory,
    this.log,
  }) : _directory =
           directory ??
           (() async => Directory(
             '${(await getApplicationSupportDirectory()).path}/yingyu-offline-downloads-v1',
           )),
       _httpClientFactory = httpClientFactory ?? HttpClient.new;

  final Future<Directory> Function() _directory;
  final HttpClient Function() _httpClientFactory;
  final DiagnosticLog? log;

  Directory? _root;
  bool _loaded = false;
  Future<void>? _loading;
  Future<void>? _saveChain;
  final Map<String, OfflineDownloadTask> _tasks = {};
  final Map<String, _ActiveDownload> _active = {};
  final List<_PendingDownload> _pending = [];
  final Set<String> _pausedDuringPrepare = {};
  final Map<String, double> _speeds = {};

  bool get loaded => _loaded;

  Future<Directory> _ensureRoot() async {
    final cached = _root;
    if (cached != null) return cached;
    final dir = await _directory();
    await dir.create(recursive: true);
    await Directory('${dir.path}/files').create(recursive: true);
    _root = dir;
    return dir;
  }

  File _manifestFile(Directory root) => File('${root.path}/manifest.json');

  String? resolvedFilePath(OfflineDownloadTask task) {
    final root = _root;
    if (root == null || task.fileName.isEmpty) return null;
    return '${root.path}/files/${task.fileName}';
  }

  double speedBytesPerSecond(String taskId) => _speeds[taskId] ?? 0;

  Future<void> ensureLoaded() => _loading ??= _loadManifest();

  Future<void> _loadManifest() async {
    try {
      final root = await _ensureRoot();
      final manifest = _manifestFile(root);
      if (await manifest.exists()) {
        final decoded = jsonDecode(await manifest.readAsString());
        if (decoded is Map && decoded['tasks'] is List) {
          var dirty = false;
          for (final raw in decoded['tasks'] as List) {
            if (raw is! Map) continue;
            final task = OfflineDownloadTask.fromJson(
              Map<String, dynamic>.from(raw),
            );
            if (task == null) continue;
            final finalFile = File('${root.path}/files/${task.fileName}');
            final partialFile = File(
              '${root.path}/files/${task.fileName}.partial',
            );
            if (task.status == OfflineDownloadStatus.completed) {
              if (await finalFile.exists()) {
                _tasks[task.id] = task;
              } else {
                // Local file was externally evicted; downgrade to paused cleanly.
                _tasks[task.id] = task.copyWith(
                  status: OfflineDownloadStatus.paused,
                  downloadedBytes: 0,
                  error: '本地离线文件已缺失，请重新下载',
                );
                dirty = true;
              }
            } else {
              final partialBytes = await partialFile.exists()
                  ? await partialFile.length()
                  : 0;
              final recoveredStatus =
                  (task.status == OfflineDownloadStatus.downloading ||
                      task.status == OfflineDownloadStatus.queued)
                  ? OfflineDownloadStatus.paused
                  : task.status;
              _tasks[task.id] = task.copyWith(
                status: recoveredStatus,
                downloadedBytes: partialBytes,
              );
              if (recoveredStatus != task.status ||
                  partialBytes != task.downloadedBytes) {
                dirty = true;
              }
            }
          }
          if (dirty) await _saveManifest();
        }
      }
    } catch (e) {
      log?.add(
        LogArea.player,
        '离线下载清单读取失败：${safeError(e)}',
        level: LogLevel.warning,
      );
    } finally {
      _loaded = true;
      notifyListeners();
    }
  }

  Future<void> _saveManifest() {
    final previous = _saveChain;
    Future<void> run() async {
      if (previous != null) {
        try {
          await previous;
        } catch (_) {}
      }
      final root = await _ensureRoot();
      final manifest = _manifestFile(root);
      final staging = File(
        '${manifest.path}.${DateTime.now().microsecondsSinceEpoch}.tmp',
      );
      final payload = jsonEncode({
        'version': 1,
        'tasks': _tasks.values.map((t) => t.toJson()).toList(),
      });
      await staging.writeAsString(payload, flush: true);
      await staging.rename(manifest.path);
    }

    final next = run();
    _saveChain = next;
    return next;
  }

  void _pumpQueue() {
    while (_active.length < maxConcurrent && _pending.isNotEmpty) {
      final next = _pending.removeAt(0);
      final current = _tasks[next.task.id];
      if (current == null ||
          current.status == OfflineDownloadStatus.paused ||
          current.isCompleted ||
          _active.containsKey(next.task.id)) {
        continue;
      }
      final started = current.copyWith(
        status: OfflineDownloadStatus.downloading,
        updatedAt: DateTime.now().toUtc(),
      );
      _tasks[next.task.id] = started;
      notifyListeners();
      unawaited(_runDownload(started, next.route));
    }
  }

  List<OfflineDownloadTask> tasksForAccount(Session account) {
    final scope = offlineAccountScope(account);
    final list = _tasks.values.where((t) => t.accountScope == scope).toList();
    list.sort((a, b) => b.updatedAt.compareTo(a.updatedAt));
    return list;
  }

  int totalStorageBytesForAccount(Session account) => tasksForAccount(
    account,
  ).fold(0, (sum, t) => sum + t.downloadedBytes);

  OfflineDownloadTask? taskForItem(
    Session account,
    String itemId, {
    String? sourceId,
  }) {
    final scope = offlineAccountScope(account);
    final matches = _tasks.values
        .where(
          (t) =>
              t.accountScope == scope &&
              t.itemId == itemId &&
              (sourceId == null || sourceId.isEmpty || t.sourceId == sourceId),
        )
        .toList();
    if (matches.isEmpty) return null;
    matches.sort((a, b) {
      if (a.isCompleted != b.isCompleted) return a.isCompleted ? -1 : 1;
      return b.updatedAt.compareTo(a.updatedAt);
    });
    return matches.first;
  }

  String? completedFilePath(
    Session account,
    String itemId, {
    String? sourceId,
  }) {
    final task = taskForItem(account, itemId, sourceId: sourceId);
    if (task == null || !task.isCompleted) return null;
    final path = resolvedFilePath(task);
    if (path == null || !File(path).existsSync()) return null;
    return path;
  }

  /// Resolves a direct stream route from Emby and starts a resumable download.
  Future<OfflineDownloadTask> enqueue({
    required EmbyClient api,
    required Session account,
    required MediaItem item,
    String? sourceId,
    String? sourceLabel,
  }) async {
    await ensureLoaded();
    final route = await api.preparePlayback(item, sourceId: sourceId);
    if (route.discKind == DiscKind.blurayFolder) {
      throw const AppFailure('暂不支持蓝光原盘目录离线下载');
    }
    return enqueueWithRoute(
      account: account,
      item: item,
      route: route,
      sourceLabel: sourceLabel,
    );
  }

  /// Starts or resumes a download for an already-resolved [PlaybackRoute].
  Future<OfflineDownloadTask> enqueueWithRoute({
    required Session account,
    required MediaItem item,
    required PlaybackRoute route,
    String? sourceLabel,
  }) async {
    await ensureLoaded();
    if (route.discKind == DiscKind.blurayFolder) {
      throw const AppFailure('暂不支持蓝光原盘目录离线下载');
    }
    final root = await _ensureRoot();
    final scope = offlineAccountScope(account);
    final effectiveSourceId = route.sourceId.isNotEmpty
        ? route.sourceId
        : item.id;
    final id = _taskKey(scope, item.id, effectiveSourceId);
    final existing = _tasks[id];
    if (existing != null && existing.isCompleted) {
      final path = resolvedFilePath(existing);
      if (path != null && await File(path).exists()) {
        return existing;
      }
    }
    if (_active.containsKey(id) || _pending.any((p) => p.task.id == id)) {
      return _tasks[id]!;
    }
    _pausedDuringPrepare.remove(id);

    final sources = objects(item.data['MediaSources']);
    final matchedSource = sources
        .where((s) => s['Id']?.toString() == effectiveSourceId)
        .firstOrNull;
    final ext = _safeExtension(
      matchedSource?['Container']?.toString(),
      route.url,
    );
    final fileName = '$id$ext';
    final partialFile = File('${root.path}/files/$fileName.partial');
    final existingBytes = await partialFile.exists()
        ? await partialFile.length()
        : 0;

    final runtimeTicks =
        integer(matchedSource?['RunTimeTicks']) > 0
        ? integer(matchedSource?['RunTimeTicks'])
        : integer(item.data['RunTimeTicks']);

    final task = OfflineDownloadTask(
      id: id,
      accountScope: scope,
      itemId: item.id,
      sourceId: effectiveSourceId,
      title: item.title,
      subtitle: item.subtitle,
      itemType: item.type.isEmpty ? 'Movie' : item.type,
      seriesId: item.data['SeriesId']?.toString() ?? '',
      seriesName: item.data['SeriesName']?.toString() ?? '',
      seasonId: item.data['SeasonId']?.toString() ?? '',
      parentIndexNumber: item.data['ParentIndexNumber'] is num
          ? (item.data['ParentIndexNumber'] as num).toInt()
          : null,
      indexNumber: item.data['IndexNumber'] is num
          ? (item.data['IndexNumber'] as num).toInt()
          : null,
      container: ext,
      sourceLabel: sourceLabel ?? existing?.sourceLabel ?? '',
      runtimeTicks: runtimeTicks,
      status: _active.length < maxConcurrent
          ? OfflineDownloadStatus.downloading
          : OfflineDownloadStatus.queued,
      downloadedBytes: existingBytes,
      totalBytes: existing?.totalBytes ?? 0,
      fileName: fileName,
      updatedAt: DateTime.now().toUtc(),
    );
    _tasks[id] = task;
    await _saveManifest();
    notifyListeners();

    if (_active.length < maxConcurrent) {
      unawaited(_runDownload(task, route));
    } else {
      _pending.add(_PendingDownload(task, route));
    }
    return task;
  }

  Future<void> resume(String taskId, EmbyClient api, Session account) async {
    await ensureLoaded();
    final task = _tasks[taskId];
    if (task == null ||
        _active.containsKey(taskId) ||
        _pending.any((p) => p.task.id == taskId) ||
        task.isCompleted) {
      return;
    }
    _pausedDuringPrepare.remove(taskId);
    _tasks[taskId] = task.copyWith(
      status: OfflineDownloadStatus.queued,
      clearError: true,
      updatedAt: DateTime.now().toUtc(),
    );
    notifyListeners();
    try {
      final detail = await api.openingDetail(task.itemId);
      if (_pausedDuringPrepare.remove(taskId)) return;
      final route = await api.preparePlayback(
        detail,
        sourceId: task.sourceId.isEmpty ? null : task.sourceId,
      );
      if (_pausedDuringPrepare.remove(taskId)) return;
      await enqueueWithRoute(
        account: account,
        item: detail,
        route: route,
        sourceLabel: task.sourceLabel,
      );
    } catch (e) {
      if (_pausedDuringPrepare.remove(taskId)) return;
      final latest = _tasks[taskId];
      if (latest != null) {
        _tasks[taskId] = latest.copyWith(
          status: OfflineDownloadStatus.failed,
          error: safeError(e),
          updatedAt: DateTime.now().toUtc(),
        );
        await _saveManifest();
        notifyListeners();
      }
    }
  }

  Future<void> pause(String taskId) async {
    _pausedDuringPrepare.add(taskId);
    _pending.removeWhere((p) => p.task.id == taskId);
    final active = _active.remove(taskId);
    active?.cancel();
    _speeds.remove(taskId);
    final task = _tasks[taskId];
    if (task == null || task.isCompleted) return;
    _tasks[taskId] = task.copyWith(
      status: OfflineDownloadStatus.paused,
      updatedAt: DateTime.now().toUtc(),
    );
    _pumpQueue();
    await _saveManifest();
    notifyListeners();
  }

  Future<void> remove(String taskId) async {
    _pausedDuringPrepare.add(taskId);
    _pending.removeWhere((p) => p.task.id == taskId);
    final active = _active.remove(taskId);
    active?.cancel();
    _speeds.remove(taskId);
    final task = _tasks.remove(taskId);
    _pumpQueue();
    if (task != null) {
      final root = await _ensureRoot();
      final finalFile = File('${root.path}/files/${task.fileName}');
      final partialFile = File('${root.path}/files/${task.fileName}.partial');
      if (await finalFile.exists()) {
        try {
          await finalFile.delete();
        } catch (_) {}
      }
      if (await partialFile.exists()) {
        try {
          await partialFile.delete();
        } catch (_) {}
      }
      await _saveManifest();
      notifyListeners();
    }
  }

  Future<void> _runDownload(
    OfflineDownloadTask initial,
    PlaybackRoute route,
  ) async {
    final active = _ActiveDownload();
    _active[initial.id] = active;
    IOSink? sink;
    try {
      final root = await _ensureRoot();
      final finalFile = File('${root.path}/files/${initial.fileName}');
      final partialFile = File(
        '${root.path}/files/${initial.fileName}.partial',
      );
      var offset = await partialFile.exists() ? await partialFile.length() : 0;

      final client = _httpClientFactory();
      client.connectionTimeout = const Duration(seconds: 20);
      active.client = client;

      var uri = Uri.parse(route.url);
      final originBase = route.serverBase ?? uri;
      HttpClientResponse? response;

      for (var hop = 0; hop < 8; hop++) {
        if (active.cancelled) return;
        final request = await client.getUrl(uri);
        request.followRedirects = false;
        route.headers.forEach(request.headers.set);
        if (_sameOrigin(uri, originBase)) {
          route.sameOriginHeaders.forEach(request.headers.set);
        }
        if (offset > 0) {
          request.headers.set(HttpHeaders.rangeHeader, 'bytes=$offset-');
        }
        final res = await request.close();
        if (res.isRedirect ||
            (res.statusCode >= 300 && res.statusCode < 400)) {
          final location = res.headers.value(HttpHeaders.locationHeader);
          await res.drain<void>();
          if (location == null || location.isEmpty) {
            throw const AppFailure('下载重定向缺少目标地址');
          }
          uri = uri.resolve(location);
          continue;
        }
        response = res;
        break;
      }

      if (response == null) {
        throw const AppFailure('下载重定向次数过多');
      }
      if (active.cancelled) {
        await response.drain<void>();
        return;
      }

      if (response.statusCode == 416 && offset > 0) {
        // Already downloaded completely on disk.
        await response.drain<void>();
        await partialFile.rename(finalFile.path);
        _tasks[initial.id] = (_tasks[initial.id] ?? initial).copyWith(
          status: OfflineDownloadStatus.completed,
          downloadedBytes: offset,
          totalBytes: offset,
          clearError: true,
          updatedAt: DateTime.now().toUtc(),
        );
        _speeds.remove(initial.id);
        await _saveManifest();
        notifyListeners();
        return;
      }

      if (response.statusCode != 200 && response.statusCode != 206) {
        await response.drain<void>();
        throw AppFailure('服务器拒绝离线下载', status: response.statusCode);
      }

      final isPartial = response.statusCode == 206;
      if (!isPartial && offset > 0) {
        // Server ignored Range header; restart cleanly from 0.
        offset = 0;
      }
      var totalBytes = initial.totalBytes;
      if (isPartial) {
        totalBytes =
            _parseContentRangeTotal(
              response.headers.value(HttpHeaders.contentRangeHeader),
            ) ??
            (response.contentLength > 0
                ? offset + response.contentLength
                : totalBytes);
      } else if (response.contentLength > 0) {
        totalBytes = response.contentLength;
      }

      // Pre-download free-space safety check: ensure device keeps at least 2 GiB reserve.
      final remaining = totalBytes > offset ? totalBytes - offset : 0;
      final spaceError = await StorageSpace.checkRoomFor(
        remaining,
        path: root.path,
      );
      if (spaceError != null) {
        await response.drain<void>();
        _tasks[initial.id] = (_tasks[initial.id] ?? initial).copyWith(
          status: OfflineDownloadStatus.paused,
          downloadedBytes: offset,
          totalBytes: totalBytes,
          error: spaceError,
          updatedAt: DateTime.now().toUtc(),
        );
        _speeds.remove(initial.id);
        await _saveManifest();
        notifyListeners();
        return;
      }

      sink = partialFile.openWrite(
        mode: isPartial ? FileMode.append : FileMode.write,
      );

      var downloaded = offset;
      var windowBytes = 0;
      var bytesSinceSpaceCheck = 0;
      var checkingSpace = false;
      var pausedForSpace = false;
      final windowWatch = Stopwatch()..start();
      var lastPersistAt = DateTime.now();

      final completer = Completer<void>();
      active.subscription = response.listen(
        (chunk) {
          if (active.cancelled || pausedForSpace) return;
          sink?.add(chunk);
          downloaded += chunk.length;
          windowBytes += chunk.length;
          bytesSinceSpaceCheck += chunk.length;
          if (!checkingSpace && bytesSinceSpaceCheck >= 64 * 1024 * 1024) {
            bytesSinceSpaceCheck = 0;
            checkingSpace = true;
            unawaited(
              StorageSpace.hasCacheHeadroom(path: root.path).then((ok) {
                checkingSpace = false;
                if (!ok && !active.cancelled && !pausedForSpace) {
                  pausedForSpace = true;
                  active.cancelled = true;
                  _tasks[initial.id] = (_tasks[initial.id] ?? initial).copyWith(
                    status: OfflineDownloadStatus.paused,
                    downloadedBytes: downloaded,
                    totalBytes: totalBytes,
                    error: '存储空间低于 2 GB 安全余量，已自动暂停，请清理缓存后继续',
                    updatedAt: DateTime.now().toUtc(),
                  );
                  _speeds.remove(initial.id);
                  unawaited(_saveManifest());
                  notifyListeners();
                  active.subscription?.cancel();
                  if (!completer.isCompleted) completer.complete();
                }
              }),
            );
          }
          final elapsedMs = windowWatch.elapsedMilliseconds;
          if (elapsedMs >= 250) {
            _speeds[initial.id] = windowBytes * 1000.0 / elapsedMs;
            windowBytes = 0;
            windowWatch.reset();
            final cur = _tasks[initial.id];
            if (cur != null) {
              _tasks[initial.id] = cur.copyWith(
                status: OfflineDownloadStatus.downloading,
                downloadedBytes: downloaded,
                totalBytes: totalBytes,
                updatedAt: DateTime.now().toUtc(),
              );
              notifyListeners();
            }
            if (DateTime.now().difference(lastPersistAt).inSeconds >= 5) {
              lastPersistAt = DateTime.now();
              unawaited(_saveManifest());
            }
          }
        },
        onError: (Object error, StackTrace stack) {
          if (!completer.isCompleted) completer.completeError(error, stack);
        },
        onDone: () {
          if (!completer.isCompleted) completer.complete();
        },
        cancelOnError: true,
      );

      await completer.future;
      await sink.flush();
      await sink.close();
      sink = null;

      if (active.cancelled) return;
      if (totalBytes > 0 && downloaded < totalBytes) {
        throw const AppFailure('下载连接提前中断，可点击继续断点续传');
      }

      if (await finalFile.exists()) {
        await finalFile.delete();
      }
      await partialFile.rename(finalFile.path);
      final finalSize = await finalFile.length();
      _tasks[initial.id] = (_tasks[initial.id] ?? initial).copyWith(
        status: OfflineDownloadStatus.completed,
        downloadedBytes: finalSize,
        totalBytes: finalSize,
        clearError: true,
        updatedAt: DateTime.now().toUtc(),
      );
      _speeds.remove(initial.id);
      await _saveManifest();
      notifyListeners();
      log?.add(
        LogArea.player,
        '离线下载完成：${initial.title}（${formatOfflineBytes(finalSize)}）',
      );
    } catch (e) {
      try {
        await sink?.close();
      } catch (_) {}
      if (!active.cancelled) {
        final cur = _tasks[initial.id];
        if (cur != null) {
          _tasks[initial.id] = cur.copyWith(
            status: OfflineDownloadStatus.failed,
            error: safeError(e),
            updatedAt: DateTime.now().toUtc(),
          );
          await _saveManifest();
          notifyListeners();
        }
        log?.add(
          LogArea.player,
          '离线下载失败：${initial.title}；${safeError(e)}',
          level: LogLevel.warning,
        );
      }
    } finally {
      active.client?.close(force: true);
      if (identical(_active[initial.id], active)) {
        _active.remove(initial.id);
      }
      _speeds.remove(initial.id);
      _pumpQueue();
    }
  }
}

String formatOfflineBytes(int bytes) {
  if (bytes <= 0) return '0 B';
  if (bytes >= 1024 * 1024 * 1024) {
    return '${(bytes / (1024 * 1024 * 1024)).toStringAsFixed(2)} GB';
  }
  if (bytes >= 1024 * 1024) {
    return '${(bytes / (1024 * 1024)).toStringAsFixed(1)} MB';
  }
  if (bytes >= 1024) {
    return '${(bytes / 1024).toStringAsFixed(0)} KB';
  }
  return '$bytes B';
}
