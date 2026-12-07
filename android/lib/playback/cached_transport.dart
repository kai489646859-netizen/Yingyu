import 'dart:async';
import 'dart:io';
import 'dart:typed_data';
import '../core/models.dart';
import '../core/emby.dart' show newId;
import 'byte_cache.dart';
import 'cached_reader.dart';
import 'disc_cache.dart';
import 'disc_stream.dart';
import 'network_route.dart';
import 'disc_transport.dart' show ExactHttpUri, discByteRange;

/// Opt-in raw-file caching around the original authenticated local transport.
/// Same-origin credentials remain exclusively in that transport. Signed URLs
/// remain byte-exact, and a resolved entry is never requested again this session.
class CachedPlaybackTransport {
  CachedPlaybackTransport({
    required this.address,
    required this.headers,
    required this.cache,
    required this.scope,
    this.deferDiskUntilPlayback = false,
    this.preferProgressiveRange,
    this.allowParallelReadAhead,
    this.preferSequentialReadAhead,
    this.playbackSpeed,
    this.onReadAhead,
  });
  final String address, scope;
  final Map<String, String> headers;
  final PlaybackByteCache cache;
  final bool deferDiskUntilPlayback;
  final bool Function()? preferProgressiveRange,
      allowParallelReadAhead,
      preferSequentialReadAhead;
  final double Function()? playbackSpeed;
  final void Function(String)? onReadAhead;
  late final reader = CachedMediaReader(
    open: _open,
    openRange: _openRange,
    openRangeProgress: (start, end, cancellation, publish) async {
      await _openRange(start, end, cancellation, publish: publish);
    },
    useProgressiveRange: () =>
        _externalRedirect &&
        _validator?.startsWith('etag:') == true &&
        preferProgressiveRange?.call() == true,
    allowParallelReadAhead: allowParallelReadAhead,
    preferSequentialReadAhead: preferSequentialReadAhead,
    deferParallelUntilSequential: () => _externalRedirect && !_resolvedIsLan,
    parallel403TripThreshold: () => _externalRedirect && !_resolvedIsLan ? 1 : 2,
    playbackSpeed: playbackSpeed,
    maxParallelLanes: 8,
    lanMaxParallelLanes: 12,
    isLan: () => _resolvedIsLan,
    cache: cache,
    scope: scope,
    deferDiskUntilPlayback: deferDiskUntilPlayback,
    onReadAhead: onReadAhead,
  );
  HttpServer? _server;
  final _clients = <HttpClient>{};
  HttpClient? _rangeClient;
  final _requests = <DiscReadCancellation>{};
  DiscReadCancellation? _demand;
  HttpResponse? _demandResponse;
  String? _resolved;
  bool _resolvedIsLan = false, _externalRedirect = false;
  String? _reportedReadAhead;
  String? _steadyRangeTiming;
  String? _validator;
  String? failure;
  bool _closed = false;
  bool _bypass = false;
  final _token = newId();
  final _clock = Stopwatch()..start();
  Duration? _lastRenewalAt;
  static const _renewalCooldown = Duration(minutes: 10);

  static bool isLanUrl(String url) {
    final uri = Uri.tryParse(url);
    if (uri == null) return false;
    final host = uri.host.toLowerCase();
    if (host.isEmpty) return false;
    if (host == 'localhost' ||
        host.endsWith('.local') ||
        host.endsWith('.lan')) {
      return true;
    }
    final ip = InternetAddress.tryParse(host);
    if (ip == null) return false;
    if (ip.isLoopback || ip.isLinkLocal) return true;
    if (ip.type == InternetAddressType.IPv4) {
      final b = ip.rawAddress;
      return b[0] == 10 ||
          (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
          (b[0] == 192 && b[1] == 168) ||
          (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }
    final b = ip.rawAddress;
    // IPv6 Unique Local (fc00::/7)
    return (b[0] & 0xfe) == 0xfc;
  }

  HttpClient _pooledRangeClient() {
    return _rangeClient ??= HttpClient()
      ..autoUncompress = false
      ..connectionTimeout = const Duration(seconds: 15)
      ..idleTimeout = const Duration(seconds: 30)
      ..maxConnectionsPerHost = 12;
  }

  Future<String> start() async {
    final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
    if (_closed) {
      await server.close(force: true);
      throw const AppFailure('播放已退出');
    }
    _server = server;
    server.serverHeader = null;
    server.listen((request) => unawaited(_serve(request)));
    return 'http://127.0.0.1:${server.port}/$_token';
  }

  void configureAhead(int bytes) {
    if (!_bypass && reader.canPersist) reader.configureAhead(bytes);
    final state = _bypass
        ? '上游范围不适用，沿用直读'
        : !reader.canPersist
        ? '文件身份未确认，磁盘预读未启用'
        : _externalRedirect
        ? '外部直链已接入既有前向缓存'
        : '当前媒体已接入既有前向缓存';
    if (_reportedReadAhead != state) {
      _reportedReadAhead = state;
      onReadAhead?.call(state);
    }
  }

  void enableSteadyReadAhead() {
    if (!_bypass && reader.canPersist) reader.enableSteadyReadAhead();
  }

  void notifyNormalSpeedStarvation() {
    if (!_bypass && reader.canPersist) reader.notifyNormalSpeedStarvation();
  }

  String get foregroundReadAheadState =>
      '${reader.foregroundReadAheadState}；最近渐进响应=${_steadyRangeTiming ?? '未采样'}';

  Future<DiscStreamSource> _open(
    String path,
    int start,
    DiscReadCancellation cancellation,
  ) async {
    if (failure != null) throw AppFailure(failure!);
    final revision = PlaybackNetworkRoutes.shared.revision;
    final client = HttpClient()
      ..autoUncompress = false
      ..connectionTimeout = const Duration(seconds: 30);
    _clients.add(client);
    void close() {
      _clients.remove(client);
      client.close(force: true);
    }

    cancellation.abort = close;
    try {
      final previousResolved = _resolved;
      var target = _resolved ?? address;
      var refreshed = false;
      var parallelTrippedRetry = false;
      String? expiredTarget;
      int? expiredStatus;
      final visited = <String>{};
      for (var hop = 0; hop < 8; hop++) {
        cancellation.check();
        if (_closed || !visited.add(target)) {
          throw const AppFailure('视频读取已取消或重定向循环');
        }
        final uri = ExactHttpUri(target);
        final request = await client
            .getUrl(uri)
            .timeout(const Duration(seconds: 30));
        request.followRedirects = false;
        // These are source-specified media headers, never Emby account headers.
        headers.forEach(request.headers.set);
        request.headers.set('Accept-Encoding', 'identity');
        request.headers.set('Range', 'bytes=$start-');
        if (_validator != null && _validator!.startsWith('etag:')) {
          request.headers.set('If-Match', _validator!.substring(5));
        }
        final response = await request.close().timeout(
          const Duration(seconds: 30),
        );
        cancellation.check();
        final location = response.headers.value('location');
        if (const {301, 302, 303, 307, 308}.contains(response.statusCode) &&
            location != null) {
          if (_resolved != null) throw const AppFailure('已解析的片源地址发生跳转，请重新打开');
          target =
              RegExp(r'^https?://', caseSensitive: false).hasMatch(location)
              ? location
              : location.startsWith('//')
              ? '${uri.scheme}:$location'
              : uri.resolve(location).toString();
          await response.listen((_) {}).cancel();
          continue;
        }
        if (!parallelTrippedRetry &&
            response.statusCode == 403 &&
            _resolved != null &&
            target != address &&
            !reader.parallelPolicyBlocked &&
            ((_externalRedirect && !_resolvedIsLan) ||
                reader.hasActiveOrRecentParallel)) {
          // Public 302 cloud-drive links often reject concurrent Range connections
          // with HTTP 403 on the primary stream too. Trip parallel prefetch right
          // away, drop all competing lanes, and retry cleanly as a pure single
          // stream without burning the link-renewal cooldown or locking failure.
          await response.drain<void>();
          parallelTrippedRetry = true;
          reader.tripParallelPolicy(
            '主连接 HTTP 403（已熔断并行）',
            notice: '外部直链返回 HTTP 403，已熔断并行预读并切回单流顺序供数',
          );
          await Future<void>.delayed(const Duration(milliseconds: 350));
          cancellation.check();
          visited.remove(target);
          hop--;
          continue;
        }
        final renewalCooldownReady =
            _lastRenewalAt == null ||
            _clock.elapsed - _lastRenewalAt! >= _renewalCooldown;
        if (!refreshed &&
            renewalCooldownReady &&
            _resolved != null &&
            target != address &&
            const {401, 403, 410}.contains(response.statusCode)) {
          // Signed 302 CDN link expired during long playback or pause; refresh
          // from the original Emby entry (bounded by 10-min cooldown) while
          // preserving strict content validator checks.
          expiredStatus = response.statusCode;
          expiredTarget = target;
          await response.drain<void>();
          refreshed = true;
          _resolved = null;
          visited.clear();
          target = address;
          hop = -1;
          continue;
        }
        if (response.statusCode != 206 &&
            !(response.statusCode == 200 && start == 0)) {
          if (response.statusCode == 200) throw const _CacheUnavailable();
          failure = '视频读取返回 HTTP ${response.statusCode}，已停止自动重试';
          throw AppFailure(failure!);
        }
        final range = RegExp(
          r'^bytes (\d+)-(\d+)/(\d+)$',
        ).firstMatch(response.headers.value('content-range') ?? '');
        final total = range == null
            ? response.contentLength
            : int.parse(range[3]!);
        if (total <= start ||
            (response.statusCode == 206 &&
                (range == null ||
                    int.parse(range[1]!) != start ||
                    int.parse(range[2]!) != total - 1)) ||
            !const {
              null,
              'identity',
            }.contains(response.headers.value('content-encoding'))) {
          throw const _CacheUnavailable();
        }
        final type = (response.headers.contentType?.mimeType ?? '')
            .toLowerCase();
        if (response.statusCode == 200 ||
            type.contains('mpegurl') ||
            type.contains('dash+xml')) {
          throw const _CacheUnavailable();
        }
        final tag = response.headers.value('etag');
        final modified = response.headers.value('last-modified');
        var validModified = false;
        try {
          if (modified != null) {
            HttpDate.parse(modified);
            validModified = true;
          }
        } catch (_) {}
        final validator =
            tag != null && tag.startsWith('"') && tag.endsWith('"')
            ? 'etag:$tag'
            : validModified
            ? 'modified:$modified'
            : null;
        if ((_resolved != null || refreshed) &&
            _validator != null &&
            validator != _validator) {
          throw const AppFailure('视频内容校验发生变化，请重新打开');
        }
        final urlChanged = previousResolved != null && previousResolved != target;
        _resolved = target;
        _resolvedIsLan = isLanUrl(target);
        _externalRedirect = uri.origin != ExactHttpUri(address).origin;
        _validator = validator;
        if (refreshed && expiredTarget != null && target != expiredTarget) {
          _lastRenewalAt = _clock.elapsed;
          onReadAhead?.call(
            '检测到直链过期（HTTP ${expiredStatus ?? 403}），已自动刷新片源地址继续播放',
          );
        }
        if (urlChanged) {
          reader.resetParallelPolicy();
        }
        if (validator == null) cache.warning = '此片源没有可靠的文件校验标记，仅使用本次临时缓冲';
        return DiscStreamSource(
          start: start,
          total: total,
          networkRevision: revision,
          bytes: response,
          validator: validator,
          canResume: validator?.startsWith('etag:') == true,
          identity: validator?.startsWith('etag:') == true
              ? DiscStreamIdentity(target, validator!, total)
              : null,
          close: (_) => close(),
        );
      }
      throw const AppFailure('视频重定向次数过多');
    } catch (_) {
      close();
      rethrow;
    }
  }

  Future<Uint8List> _openRange(
    int start,
    int end,
    DiscReadCancellation cancellation, {
    void Function(int start, Uint8List bytes)? publish,
  }) async {
    final target = _resolved;
    final validator = _validator;
    final total = reader.total;
    if (_closed || failure != null || target == null || end < start) {
      throw const AppFailure('并发分段读取暂不可用');
    }
    final client = _pooledRangeClient();
    HttpClientRequest? activeRequest;
    StreamSubscription<List<int>>? activeSub;
    Completer<Uint8List>? activeDone;
    cancellation.abort = () {
      try {
        activeRequest?.abort();
      } catch (_) {}
      final sub = activeSub;
      if (sub != null) {
        unawaited(sub.cancel().catchError((Object _) {}));
      }
      final done = activeDone;
      if (done != null && !done.isCompleted) {
        done.completeError(const AppFailure('原盘读取已取消'));
      }
    };
    try {
      cancellation.check();
      final clock = publish == null ? null : (Stopwatch()..start());
      final uri = ExactHttpUri(target);
      final request = await client
          .getUrl(uri)
          .timeout(const Duration(seconds: 15));
      activeRequest = request;
      request.followRedirects = false;
      request.persistentConnection = true;
      headers.forEach(request.headers.set);
      request.headers.set('Accept-Encoding', 'identity');
      request.headers.set('Range', 'bytes=$start-$end');
      if (validator?.startsWith('etag:') == true) {
        request.headers.set('If-Match', validator!.substring(5));
      }
      final response = await request.close().timeout(
        const Duration(seconds: 15),
      );
      final headerMs = clock?.elapsedMilliseconds;
      if (headerMs != null) {
        _steadyRangeTiming =
            'HTTP ${response.statusCode}，响应头 $headerMs ms，正文未到';
      }
      activeRequest = null;
      if (cancellation.cancelled || _closed) {
        await response.listen((_) {}).cancel();
        throw const AppFailure('视频预读已取消');
      }
      if (response.statusCode == 429 ||
          response.statusCode == 503 ||
          response.statusCode == 403) {
        final minCooldown =
            response.statusCode == 403 && _externalRedirect && !_resolvedIsLan
            ? const Duration(seconds: 15)
            : const Duration(seconds: 5);
        final retryAfter = _retryAfter(
          response.headers.value('retry-after'),
          minimum: minCooldown,
        );
        await response.listen((_) {}).cancel();
        throw CachedRangeRateLimited(
          status: response.statusCode,
          retryAfter: retryAfter,
        );
      }
      if (response.statusCode != 206) {
        await response.listen((_) {}).cancel();
        final status = response.statusCode;
        if (status == 502 || status == 504) throw const CachedRangeIncomplete();
        throw CachedRangeRejected('HTTP $status', tailOnly: status == 416);
      }
      final range = RegExp(
        r'^bytes (\d+)-(\d+)/(\d+)$',
      ).firstMatch(response.headers.value('content-range') ?? '');
      final expectedLength = end - start + 1;
      if (range == null ||
          int.parse(range[1]!) != start ||
          int.parse(range[2]!) != end ||
          int.parse(range[3]!) != total ||
          (publish != null &&
              response.contentLength != -1 &&
              response.contentLength != expectedLength) ||
          !const {
            null,
            'identity',
          }.contains(response.headers.value('content-encoding'))) {
        await response.listen((_) {}).cancel();
        throw CachedRangeRejected(
          '范围或响应长度不匹配',
          tailOnly:
              range != null &&
              int.parse(range[3]!) == total &&
              validator?.startsWith('etag:') == true &&
              response.headers.value('etag') == validator!.substring(5),
        );
      }
      final tag = response.headers.value('etag');
      final modified = response.headers.value('last-modified');
      if (validator?.startsWith('etag:') == true &&
          tag != validator!.substring(5)) {
        await response.listen((_) {}).cancel();
        throw const CachedRangeRejected('文件强标记不匹配');
      }
      if (validator?.startsWith('modified:') == true &&
          modified != null &&
          modified != validator!.substring(9)) {
        await response.listen((_) {}).cancel();
        throw const CachedRangeRejected('文件修改标记不匹配');
      }
      if (publish != null && validator?.startsWith('etag:') != true) {
        await response.listen((_) {}).cancel();
        throw const CachedRangeRejected('缺少文件强标记');
      }
      final out = BytesBuilder(copy: false);
      var received = 0, published = 0;
      final done = activeDone = Completer<Uint8List>();
      activeSub = response
          .timeout(const Duration(seconds: 20))
          .listen(
            (chunk) {
              if (cancellation.cancelled || _closed) {
                if (!done.isCompleted) {
                  done.completeError(const AppFailure('原盘读取已取消'));
                }
                return;
              }
              if (done.isCompleted) return;
              if (received == 0 && chunk.isNotEmpty && headerMs != null) {
                _steadyRangeTiming =
                    'HTTP 206，响应头 $headerMs ms，'
                    '首个正文块 ${clock!.elapsedMilliseconds - headerMs} ms';
              }
              received += chunk.length;
              if (received > expectedLength ||
                  _resolved != target ||
                  _validator != validator ||
                  reader.total != total) {
                done.completeError(const CachedRangeRejected('文件或当前读取目标改变'));
                return;
              }
              if (publish == null) {
                out.add(chunk);
                return;
              }
              // Release each complete block to foreground and disk readers
              // without waiting for the rest of the validated range.
              final input = chunk is Uint8List
                  ? chunk
                  : Uint8List.fromList(chunk);
              for (var at = 0; at < input.length;) {
                final remaining = expectedLength - published;
                final blockSize = remaining < CachedMediaReader.blockBytes
                    ? remaining
                    : CachedMediaReader.blockBytes;
                final missing = blockSize - out.length;
                final endAt =
                    at +
                    (missing < input.length - at ? missing : input.length - at);
                out.add(Uint8List.sublistView(input, at, endAt));
                at = endAt;
                if (out.length == blockSize) {
                  publish(start + published, out.takeBytes());
                  published += blockSize;
                }
              }
            },
            onError: (Object err, StackTrace st) {
              if (!done.isCompleted) done.completeError(err, st);
            },
            onDone: () {
              if (done.isCompleted) return;
              if (received != expectedLength ||
                  (publish != null && published != expectedLength)) {
                done.completeError(const CachedRangeIncomplete());
              } else {
                done.complete(out.takeBytes());
              }
            },
            cancelOnError: true,
          );
      return await done.future;
    } finally {
      cancellation.abort = null;
      final sub = activeSub;
      activeSub = null;
      if (sub != null) {
        unawaited(sub.cancel().catchError((Object _) {}));
      }
    }
  }

  static Duration _retryAfter(
    String? value, {
    Duration minimum = const Duration(seconds: 5),
  }) {
    if (value == null) return minimum;
    final seconds = int.tryParse(value.trim());
    // Long cooldowns effectively disable a probe for this playback session.
    if (seconds != null) {
      return Duration(seconds: seconds.clamp(minimum.inSeconds, 86400));
    }
    try {
      final remaining = HttpDate.parse(value).difference(DateTime.now());
      return remaining > minimum ? remaining : minimum;
    } on HttpException {
      return minimum;
    } on FormatException {
      return minimum;
    }
  }

  Future<void> _serve(HttpRequest request) async {
    final cancellation = DiscReadCancellation();
    _requests.add(cancellation);
    unawaited(
      request.response.done.then(
        (_) => cancellation.cancel(),
        onError: (Object _) => cancellation.cancel(),
      ),
    );
    try {
      if (_closed ||
          request.uri.path != '/$_token' ||
          request.uri.hasQuery ||
          !const {'HEAD', 'GET'}.contains(request.method)) {
        request.response.statusCode = 404;
        await request.response.close();
        return;
      }
      if (_bypass) {
        await _redirect(request);
        return;
      }
      final raw = request.headers.value('range');
      final initial =
          int.tryParse(
            RegExp(r'^bytes=(\d+)-').firstMatch(raw ?? '')?[1] ?? '',
          ) ??
          0;
      await reader.initialize(initial, cancellation);
      final span = discByteRange(raw, reader.total);
      if (span == null) {
        request.response.statusCode = 416;
        request.response.headers.set(
          'Content-Range',
          'bytes */${reader.total}',
        );
        await request.response.close();
        return;
      }
      if (request.method == 'GET') {
        // A decoder's new range replaces its old range. Cancel a blocked old
        // body as well as a blocked socket flush, before reading the new offset.
        _demand?.cancel();
        _demandResponse?.deadline = Duration.zero;
        _demand = cancellation;
        _demandResponse = request.response;
      }
      final response = request.response;
      response.statusCode = raw == null ? 200 : 206;
      response.headers.set('Accept-Ranges', 'bytes');
      if (raw != null) {
        response.headers.set(
          'Content-Range',
          'bytes ${span.start}-${span.end}/${reader.total}',
        );
      }
      response.contentLength = span.end - span.start + 1;
      if (request.method == 'GET') {
        var at = span.start;
        while (at <= span.end) {
          cancellation.check();
          final bytes = await reader.read(
            at,
            (span.end - at + 1).clamp(1, CachedMediaReader.blockBytes),
            cancellation,
          );
          response.add(bytes);
          await response.flush();
          at += bytes.length;
        }
      }
      await response.close();
    } on _CacheUnavailable {
      _bypass = true;
      cache.warning = '此片源不支持可复用的字节缓存，沿用直接播放';
      await _redirect(request);
    } catch (error) {
      if (!_closed && !cancellation.cancelled) {
        failure ??= safeError(error);
      }
      try {
        request.response.statusCode = 502;
        await request.response.close();
      } catch (_) {}
    } finally {
      if (identical(_demand, cancellation)) {
        _demand = null;
        _demandResponse = null;
      }
      _requests.remove(cancellation);
    }
  }

  Future<void> _redirect(HttpRequest request) async {
    request.response.statusCode = 307;
    request.response.headers.set('Location', address);
    request.response.contentLength = 0;
    await request.response.close();
  }

  void seek() {
    // MPV owns cancellation of its old demand connection during seek. Only
    // stop speculation here; closing a demanded socket before the native seek
    // can be misreported as a real media failure.
    reader.stopWarming();
  }

  Future<void> close() async {
    _closed = true;
    for (final request in _requests.toList()) {
      request.cancel();
    }
    for (final client in _clients.toList()) {
      client.close(force: true);
    }
    _rangeClient?.close(force: true);
    _rangeClient = null;
    await reader.close();
    await _server?.close(force: true);
  }
}

class _CacheUnavailable implements Exception {
  const _CacheUnavailable();
}
