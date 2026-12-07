import 'dart:async';
import 'dart:collection';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data' show BytesBuilder, Uint8List;
import 'package:crypto/crypto.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import '../version.dart';
import 'update_publication.dart';
import 'yingyu_services.dart';

const _repository = 'kai489646859-netizen/Yingyu';
const _releaseTagPrefix = 'android-formal-v';
final _feed = Uri.https('api.github.com', '/repos/$_repository/releases', {
  'per_page': '30',
});
const _maxApk = 512 * 1024 * 1024;
const _timeout = Duration(seconds: 20);
const _parallelThreshold = 4 * 1024 * 1024;
const _parallelChunkSize = 4 * 1024 * 1024;
const _parallelStreams = 4;
const _parallelWindowChunks = 6;
final _versionPattern = RegExp(r'^([0-9]{1,5})\.([0-9]{1,5})\.([0-9]{1,5})$');
final _betaVersion = RegExp(
  r'^beta\.([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})\.(0|[1-9][0-9]*)$',
);

int? _version(String value) {
  final match = _versionPattern.firstMatch(value);
  if (match == null) return null;
  return int.parse(match[1]!) * 10000000000 +
      int.parse(match[2]!) * 100000 +
      int.parse(match[3]!);
}

int? _installedStableFloor(String value) {
  final beta = _betaVersion.firstMatch(value);
  return _version(beta?[1] ?? value);
}

bool _isNewerBetaVersion(String candidate, String current) {
  final next = _betaVersion.firstMatch(candidate);
  if (next == null) return false;
  final nextBase = _version(next[1]!);
  final nextSeq = next[2]!;
  final installedBeta = _betaVersion.firstMatch(current);
  final installedBase = _version(installedBeta?[1] ?? current);
  final installedSeq = installedBeta?[2];
  if (nextBase == null || installedBase == null) return false;
  if (nextBase != installedBase) return nextBase > installedBase;
  if (installedSeq == null) return true;
  if (nextSeq.length != installedSeq.length) {
    return nextSeq.length > installedSeq.length;
  }
  return nextSeq.compareTo(installedSeq) > 0;
}

class AndroidBetaRelease {
  const AndroidBetaRelease(
    this.version,
    this.tag,
    this.announcement, {
    this.installer,
  });
  final String version, tag, announcement;
  final AndroidRelease? installer;

  static AndroidBetaRelease? newest(
    Object? releases, {
    String current = appVersion,
  }) {
    final installedBeta = _betaVersion.firstMatch(current);
    final installedBase = _version(installedBeta?[1] ?? current);
    var iteration = installedBeta?[2];
    if (installedBase == null || releases is! List) return null;
    var base = installedBase;
    AndroidBetaRelease? best;
    for (final row in releases) {
      if (row is! Map ||
          row['draft'] != false ||
          row['prerelease'] != true ||
          row['tag_name'] is! String ||
          row['assets'] is! List) {
        continue;
      }
      final tag = row['tag_name'] as String;
      final version = tag.startsWith('android-')
          ? tag.substring('android-'.length)
          : tag;
      final beta = _betaVersion.firstMatch(version);
      if (beta == null) continue;
      final number = _version(beta[1]!)!;
      final seq = beta[2]!;
      if (number < base ||
          (number == base &&
              iteration != null &&
              (seq.length < iteration.length ||
                  (seq.length == iteration.length &&
                      seq.compareTo(iteration) <= 0)))) {
        continue;
      }
      final file = 'Yingyu-$version.apk';
      final url =
          'https://github.com/$_repository/releases/download/$tag/$file';
      Map? matchedAsset;
      for (final asset in row['assets'] as List) {
        if (asset is Map &&
            asset['name'] == file &&
            asset['state'] == 'uploaded' &&
            asset['browser_download_url'] == url) {
          matchedAsset = asset;
          break;
        }
      }
      if (matchedAsset == null) continue;
      final rawNotes = row['body'] is String ? row['body'] as String : '';
      AndroidRelease? installer;
      final size = matchedAsset['size'];
      final digest = matchedAsset['digest'];
      if (size is int &&
          size > 0 &&
          size <= _maxApk &&
          digest is String &&
          RegExp(r'^sha256:[0-9a-f]{64}$').hasMatch(digest)) {
        installer = AndroidRelease(
          version,
          Uri.parse(url),
          size,
          digest.substring(7),
          notes: AndroidRelease._cacheAndroidNotes(rawNotes, version),
          prerelease: true,
          tagName: tag,
        );
      }
      best = AndroidBetaRelease(
        version,
        tag,
        platformAnnouncement(rawNotes, 'android', version),
        installer: installer,
      );
      base = number;
      iteration = seq;
    }
    return best;
  }

  static AndroidBetaRelease? fromMirror(
    String payload,
    String envelope, {
    String current = appVersion,
    String? tagName,
  }) {
    final data = jsonDecode(payload);
    if (data is! Map ||
        data['platform'] != 'android' ||
        data['version'] is! String ||
        data['size'] is! int ||
        data['sha256'] is! String ||
        data['notes'] is! String) {
      throw const UpdateFailure('镜像发布信息格式错误');
    }
    if (data['channel'] != 'beta') return null;
    final version = data['version'] as String;
    final size = data['size'] as int;
    final digest = data['sha256'] as String;
    final notes = data['notes'] as String;
    if (!_betaVersion.hasMatch(version) ||
        size <= 0 ||
        size > _maxApk ||
        !RegExp(r'^[0-9a-f]{64}$').hasMatch(digest) ||
        notes.length > 8192) {
      throw const UpdateFailure('镜像测试版校验信息无效');
    }
    if (!_isNewerBetaVersion(version, current)) return null;
    final tag = tagName ?? 'android-$version';
    final installer = AndroidRelease(
      version,
      YingyuServices.mirrorPackageUri(version, prerelease: true, tagName: tag),
      size,
      digest,
      notes: notes,
      mirrorEnvelope: envelope,
      prerelease: true,
      tagName: tag,
    );
    return AndroidBetaRelease(
      version,
      tag,
      platformAnnouncement(notes, 'android', version),
      installer: installer,
    );
  }
}

class AndroidRelease {
  const AndroidRelease(
    this.version,
    this.url,
    this.size,
    this.digest, {
    this.notes = '',
    this.mirrorEnvelope,
    this.prerelease = false,
    this.tagName,
  });
  final String version;
  final Uri url;
  final int size;
  final String digest;
  final String notes;
  final String? mirrorEnvelope;
  final bool prerelease;
  final String? tagName;
  String get announcement => platformAnnouncement(notes, 'android', version);

  bool isNewerThan(String? other) =>
      (_version(version) ?? -1) > (_version(other ?? '') ?? -1);

  static AndroidRelease? fromMirror(
    String payload,
    String envelope, {
    String current = appVersion,
    bool allowBeta = false,
  }) {
    final data = jsonDecode(payload);
    if (data is! Map ||
        data['platform'] != 'android' ||
        data['version'] is! String ||
        data['size'] is! int ||
        data['sha256'] is! String ||
        data['notes'] is! String) {
      throw const UpdateFailure('镜像发布信息格式错误');
    }
    final channel = data['channel'];
    if (channel == 'beta') {
      if (!allowBeta) return null;
      return AndroidBetaRelease.fromMirror(
        payload,
        envelope,
        current: current,
      )?.installer;
    }
    if (channel != 'formal') return null;
    final version = data['version'] as String, size = data['size'] as int;
    final digest = data['sha256'] as String, notes = data['notes'] as String;
    final order = _version(version);
    if (order == null ||
        size <= 0 ||
        size > _maxApk ||
        !RegExp(r'^[0-9a-f]{64}$').hasMatch(digest) ||
        notes.length > 8192) {
      throw const UpdateFailure('镜像发布校验信息无效');
    }
    return order <= _installedStableFloor(current)!
        ? null
        : AndroidRelease(
            version,
            YingyuServices.mirrorPackageUri(version),
            size,
            digest,
            notes: notes,
            mirrorEnvelope: envelope,
            tagName: '$_releaseTagPrefix$version',
          );
  }

  Map<String, Object> get publishedRow => {
    'draft': false,
    'prerelease': prerelease,
    'tag_name': prerelease
        ? (tagName ?? version)
        : '$_releaseTagPrefix$version',
    if (notes.isNotEmpty) 'body': notes,
    'assets': [
      {
        'name': 'Yingyu-$version.apk',
        'state': 'uploaded',
        'browser_download_url': url.toString(),
        'size': size,
        'digest': 'sha256:$digest',
      },
    ],
  };

  static AndroidRelease? newest(
    Object? releases, {
    String current = appVersion,
  }) {
    final installed = _installedStableFloor(current);
    if (releases is! List || installed == null) {
      throw const UpdateFailure('更新列表格式不正确');
    }
    AndroidRelease? best;
    var latest = installed;
    var unverified = installed;
    for (final row in releases) {
      if (row is! Map ||
          row['draft'] != false ||
          row['prerelease'] != false ||
          row['tag_name'] is! String) {
        continue;
      }
      final tag = row['tag_name'] as String;
      if (!tag.startsWith(_releaseTagPrefix)) continue;
      final name = tag.substring(_releaseTagPrefix.length);
      final order = _version(name);
      if (order == null || order <= latest) continue;
      final assets = row['assets'];
      if (assets is! List) continue;
      final file = 'Yingyu-$name.apk';
      for (final asset in assets) {
        if (asset is! Map ||
            asset['name'] != file ||
            asset['state'] != 'uploaded') {
          continue;
        }
        final expected = Uri.https(
          'github.com',
          '/$_repository/releases/download/$tag/$file',
        );
        final size = asset['size'], digest = asset['digest'];
        if (asset['browser_download_url'] != expected.toString() ||
            size is! int ||
            size <= 0 ||
            size > _maxApk ||
            digest is! String ||
            !RegExp(r'^sha256:[0-9a-f]{64}$').hasMatch(digest)) {
          if (order > unverified) unverified = order;
          continue;
        }
        latest = order;
        final notes = row['body'];
        best = AndroidRelease(
          name,
          expected,
          size,
          digest.substring(7),
          notes: notes is String ? _cacheAndroidNotes(notes, name) : '',
        );
        break;
      }
    }
    if (unverified > latest) throw const UpdateFailure('新版缺少有效的 APK 校验信息');
    return best;
  }

  static String _cacheAndroidNotes(String notes, String version) {
    if (notes.length <= 8192) return notes;
    // Keep this platform's sections even when they occur late in a large post.
    final compact = platformAnnouncement(notes, 'android', version);
    final markdown = compact
        .split('\n')
        .map(
          (line) => switch (line) {
            '新增' || '改进' || '修复' => '### $line',
            _ when line.startsWith('• ') => '- ${line.substring(2)}',
            _ => line,
          },
        )
        .join('\n');
    final body = '## Android\n$markdown';
    return body.substring(0, body.length.clamp(0, 8192));
  }
}

class UpdateFailure implements Exception {
  const UpdateFailure(this.message);
  final String message;
}

class _RetryUpdate extends UpdateFailure {
  const _RetryUpdate(super.message, {this.restart = false});
  final bool restart;
}

/// One application-owned transfer. Partial bytes survive page and process exits.
class AndroidAppUpdate extends ChangeNotifier {
  AndroidAppUpdate({
    HttpClient Function()? createClient,
    this.retryDelays = const [
      Duration(seconds: 2),
      Duration(seconds: 5),
      Duration(seconds: 10),
    ],
  }) : _createClient = createClient ?? _client;
  static final shared = AndroidAppUpdate();
  static const channel = MethodChannel('yingyu/app-update');

  static Future<bool> openRepository() => _openBrowser('openRepository');

  static Future<bool> openFeedbackIssue() =>
      _openBrowser('openFeedbackIssue', appVersion);

  static Future<bool> openBetaRelease(AndroidBetaRelease beta) =>
      _openBrowser('openBetaRelease', beta.tag);

  static Future<bool> _openBrowser(String method, [String? tag]) async {
    try {
      await channel.invokeMethod<void>(method, tag);
      return true;
    } on PlatformException {
      return false;
    } on MissingPluginException {
      return false;
    }
  }

  AndroidRelease? release;
  AndroidBetaRelease? betaRelease;
  int bytes = 0;
  double bytesPerSecond = 0;
  String? activeSourceLabel;
  bool checking = false,
      downloading = false,
      verified = false,
      installing = false;
  String? message;
  final Set<HttpClient> _activeTransfers = {};
  Completer<void>? _paused;
  bool _stop = false;
  bool _restored = false;
  final HttpClient Function() _createClient;
  final List<Duration> retryDelays;

  static final _cnbBetaTagPattern = RegExp(
    r'/' +
        RegExp.escape(YingyuServices.cnbRepository) +
        r'/-/releases/tag/(android-beta\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.(?:0|[1-9][0-9]*))',
  );

  static HttpClient _client() => HttpClient()
    ..connectionTimeout = _timeout
    ..autoUncompress = false;

  static bool assetHost(Uri uri) =>
      YingyuServices.isOwnAsset(uri) ||
      uri.scheme == 'https' &&
          uri.userInfo.isEmpty &&
          uri.port == 443 &&
          !uri.hasFragment &&
          const {
            'github.com',
            'release-assets.githubusercontent.com',
            'objects.githubusercontent.com',
          }.contains(uri.host);

  Future<Directory> _directory() async {
    final path = await channel.invokeMethod<String>('directory');
    if (path == null || path.isEmpty) throw const UpdateFailure('无法打开下载目录');
    return Directory(path).create(recursive: true);
  }

  Future<void> restore() async {
    if (_restored || checking || downloading || installing) return;
    _restored = true;
    checking = true;
    notifyListeners();
    try {
      final directory = await _directory();
      final metadata = File('${directory.path}/release.json');
      if (!await metadata.exists() || await metadata.length() > 32768) return;
      final text = await metadata.readAsString();
      final data = jsonDecode(text);
      final candidate = data is Map && data.containsKey('signature')
          ? await _mirrorRecord(text, allowBeta: true)
          : data is Map && data['prerelease'] == true
          ? AndroidBetaRelease.newest([data])?.installer
          : AndroidRelease.newest([data]);
      await _activate(directory, candidate);
    } catch (_) {
      // No network request on open; checking again can replace a stale record.
    } finally {
      checking = false;
      notifyListeners();
    }
  }

  Future<void> _activate(Directory directory, AndroidRelease? selected) async {
    release = selected;
    verified = false;
    bytes = 0;
    await _prune(directory, selected);
    if (selected == null) return;
    final apk = File('${directory.path}/${selected.digest}.apk');
    final partial = File('${directory.path}/${selected.digest}.part');
    verified = await _checkFile(apk, selected);
    if (!verified && await apk.exists()) await apk.delete();
    bytes = verified
        ? selected.size
        : (await partial.exists() ? await partial.length() : 0);
    if (bytes > selected.size) {
      await partial.delete();
      bytes = 0;
    }
  }

  Future<String> _verifyMirrorPayload(String envelope) async {
    if (!YingyuServices.mirrorAvailable) throw const UpdateFailure('镜像未配置');
    final record = jsonDecode(envelope);
    if (record is! Map ||
        record['payload'] is! String ||
        record['signature'] is! String) {
      throw const UpdateFailure('镜像版本清单格式错误');
    }
    final payload = base64Decode(record['payload'] as String);
    final signature = base64Decode(record['signature'] as String);
    final verified = await channel.invokeMethod<bool>('verifyRelease', {
      'payload': payload,
      'signature': signature,
      'key': YingyuServices.updateKey,
    });
    if (verified != true) throw const UpdateFailure('镜像版本签名校验失败');
    return utf8.decode(payload);
  }

  Future<AndroidRelease?> _mirrorRecord(
    String envelope, {
    bool allowBeta = false,
  }) async {
    final payload = await _verifyMirrorPayload(envelope);
    return AndroidRelease.fromMirror(payload, envelope, allowBeta: allowBeta);
  }

  Future<AndroidBetaRelease?> _mirrorBetaRecord(
    String envelope, {
    required String current,
    String? tagName,
  }) async {
    final payload = await _verifyMirrorPayload(envelope);
    return AndroidBetaRelease.fromMirror(
      payload,
      envelope,
      current: current,
      tagName: tagName,
    );
  }

  bool _isAllowedMirrorRedirect(Uri uri) => YingyuServices.usesCustomMirror
      ? uri.scheme == 'https' &&
            uri.authority == YingyuServices.updateOrigin!.authority &&
            uri.port == 443 &&
            uri.userInfo.isEmpty &&
            !uri.hasFragment
      : YingyuServices.isCnbAsset(uri);

  Future<Uint8List> _readMirrorBytes(
    Uri startUri, {
    required int maxBytes,
    required Duration timeout,
    void Function(String)? diagnostic,
    String label = '映屿镜像',
  }) async {
    final client = _createClient();
    try {
      var current = startUri;
      for (var redirects = 0; redirects <= 5; redirects++) {
        if (!_isAllowedMirrorRedirect(current)) {
          throw const UpdateFailure('镜像跳转地址无效');
        }
        final request = await client.getUrl(current).timeout(timeout);
        request.followRedirects = false;
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        request.headers.set(HttpHeaders.cacheControlHeader, 'no-cache');
        request.headers.set('User-Agent', 'Yingyu-Android/$appVersion');
        final response = await request.close().timeout(timeout);
        diagnostic?.call('检查版本 · $label · HTTP ${response.statusCode}');
        if (const {301, 302, 303, 307, 308}.contains(response.statusCode)) {
          final next = response.headers.value(HttpHeaders.locationHeader);
          await response.listen((_) {}).cancel();
          if (next == null) break;
          current = current.resolve(next);
          continue;
        }
        if (response.statusCode != 200) {
          await response.listen((_) {}).cancel();
          throw UpdateFailure('$label暂不可用（HTTP ${response.statusCode}）');
        }
        final buffer = BytesBuilder(copy: false);
        await for (final part in response.timeout(timeout)) {
          if (buffer.length + part.length > maxBytes) {
            throw const UpdateFailure('镜像清单过大');
          }
          buffer.add(part);
        }
        return buffer.takeBytes();
      }
      throw const UpdateFailure('镜像重定向次数过多');
    } finally {
      client.close(force: true);
    }
  }

  Future<AndroidRelease?> _checkMirror(
    void Function(String)? diagnostic,
  ) async {
    final raw = await _readMirrorBytes(
      YingyuServices.manifestUri,
      maxBytes: 32768,
      timeout: const Duration(seconds: 8),
      diagnostic: diagnostic,
      label: YingyuServices.usesCustomMirror ? '映屿镜像' : 'CNB 镜像',
    );
    return await _mirrorRecord(utf8.decode(raw));
  }

  Future<AndroidBetaRelease?> _checkMirrorBeta(
    void Function(String)? diagnostic, {
    required String current,
  }) async {
    if (YingyuServices.usesCustomMirror) return null;
    final htmlBytes = await _readMirrorBytes(
      YingyuServices.cnbReleasesPage,
      maxBytes: 2 * 1024 * 1024,
      timeout: const Duration(seconds: 8),
      diagnostic: diagnostic,
      label: 'CNB 测试版列表',
    );
    final html = utf8.decode(htmlBytes, allowMalformed: true);
    final candidates =
        <({String tag, String version, int base, String seq})>[];
    final seen = <String>{};
    for (final match in _cnbBetaTagPattern.allMatches(html)) {
      final tag = match[1]!;
      if (!seen.add(tag)) continue;
      final version = tag.substring('android-'.length);
      if (!_isNewerBetaVersion(version, current)) continue;
      final parsed = _betaVersion.firstMatch(version);
      if (parsed == null) continue;
      final base = _version(parsed[1]!);
      if (base == null) continue;
      candidates.add((tag: tag, version: version, base: base, seq: parsed[2]!));
    }
    candidates.sort((a, b) {
      final cmp = b.base.compareTo(a.base);
      if (cmp != 0) return cmp;
      if (b.seq.length != a.seq.length) {
        return b.seq.length.compareTo(a.seq.length);
      }
      return b.seq.compareTo(a.seq);
    });
    for (final item in candidates) {
      try {
        final raw = await _readMirrorBytes(
          YingyuServices.cnbTagManifestUri(item.tag),
          maxBytes: 32768,
          timeout: const Duration(seconds: 8),
          diagnostic: diagnostic,
          label: 'CNB 测试版清单',
        );
        final beta = await _mirrorBetaRecord(
          utf8.decode(raw),
          current: current,
          tagName: item.tag,
        );
        if (beta != null) return beta;
      } catch (_) {
        // Try the next candidate or let caller fall back to GitHub.
      }
    }
    return null;
  }

  Future<AndroidRelease?> check({
    void Function(String)? diagnostic,
    bool githubFirst = false,
    bool quiet = false,
    bool includeBeta = false,
  }) async {
    if (checking || downloading || installing) return null;
    checking = true;
    if (!quiet) message = null;
    if (includeBeta) betaRelease = null;
    notifyListeners();
    Future<Object?>? githubRequest;
    Future<Object?> github() => githubRequest ??= _readGitHub(diagnostic);
    Future<AndroidRelease?> fromGitHub() async {
      try {
        final rows = await github();
        if (includeBeta) betaRelease = AndroidBetaRelease.newest(rows);
        final formal = AndroidRelease.newest(rows);
        if (includeBeta && formal != null) {
          betaRelease = AndroidBetaRelease.newest(rows, current: formal.version);
        }
        return formal;
      } catch (apiError) {
        try {
          final formal = await _readGitHubPageFormal(diagnostic);
          if (includeBeta) {
            try {
              betaRelease = await _readGitHubPageBeta(
                diagnostic,
                current: formal?.version ?? appVersion,
              );
            } catch (_) {
              // Keep formal result even if the optional beta HTML query fails.
            }
          }
          return formal;
        } catch (_) {
          throw apiError;
        }
      }
    }

    Future<AndroidRelease?> fromMirror() async {
      final formal = await _checkMirror(diagnostic);
      if (includeBeta && !YingyuServices.usesCustomMirror) {
        final betaFloor = formal?.version ?? appVersion;
        try {
          betaRelease = await _checkMirrorBeta(diagnostic, current: betaFloor);
        } catch (_) {
          diagnostic?.call('检查版本 · CNB 测试版列表不可用，回退 GitHub 检查测试版');
          try {
            final rows = await github();
            betaRelease = AndroidBetaRelease.newest(rows, current: betaFloor);
          } catch (_) {
            try {
              betaRelease = await _readGitHubPageBeta(
                diagnostic,
                current: betaFloor,
              );
            } catch (_) {}
          }
        }
      }
      return formal;
    }

    try {
      final sources = <Future<AndroidRelease?> Function()>[
        if (YingyuServices.mirrorAvailable && !githubFirst) fromMirror,
        fromGitHub,
        if (YingyuServices.mirrorAvailable && githubFirst) fromMirror,
      ];
      AndroidRelease? selected;
      var usedMirror = false;
      for (var i = 0; i < sources.length; i++) {
        try {
          selected = await sources[i]();
          usedMirror = identical(sources[i], fromMirror);
          break;
        } catch (error) {
          if (i == sources.length - 1) rethrow;
          final fallbackLabel = identical(sources[i], fromMirror)
              ? 'CNB 镜像不可用，已自动回退 GitHub 官方源'
              : 'GitHub 不可用，已自动回退映屿镜像源';
          diagnostic?.call('检查版本 · $fallbackLabel');
        }
      }
      if (YingyuServices.usesCustomMirror &&
          (selected?.mirrorEnvelope != null ||
              (includeBeta && githubRequest == null && usedMirror))) {
        try {
          final rows = await github();
          if (includeBeta) {
            betaRelease = AndroidBetaRelease.newest(
              rows,
              current: selected?.version ?? appVersion,
            );
          }
          if (selected case final mirror?
              when mirror.mirrorEnvelope != null && rows is List) {
            final official = AndroidRelease.newest(
              rows
                  .where(
                    (row) =>
                        row is Map &&
                        row['tag_name'] ==
                            '$_releaseTagPrefix${mirror.version}',
                  )
                  .toList(),
            );
            if (official != null &&
                official.digest == mirror.digest &&
                official.size == mirror.size) {
              selected = AndroidRelease(
                mirror.version,
                mirror.url,
                mirror.size,
                mirror.digest,
                notes: official.notes,
                mirrorEnvelope: mirror.mirrorEnvelope,
                tagName: mirror.tagName,
              );
            }
          }
        } catch (_) {
          // Keep a verified mirror offer when GitHub's notes are unavailable.
          if (includeBeta) {
            try {
              betaRelease = await _readGitHubPageBeta(
                diagnostic,
                current: selected?.version ?? appVersion,
              );
            } catch (_) {}
          }
        }
      }
      final directory = await _directory();
      final metadata = File('${directory.path}/release.json');
      var activeSelection = selected;
      if (selected == null) {
        if (!quiet) {
          message = betaRelease != null
              ? '暂无更高正式版，下方已检测到新测试版'
              : (includeBeta ? '当前已是最新版本（已同时检查正式版与测试版）' : '暂无比当前版本新的正式安卓包');
        }
        diagnostic?.call(
          betaRelease != null
              ? '检查版本 · 暂无更高正式版，已检测到新测试版 ${betaRelease!.version}'
              : '检查版本 · 未找到更高版本的正式安卓包',
        );
        final betaInstaller = betaRelease?.installer;
        final keepBeta =
            betaInstaller != null &&
            ((release?.prerelease == true &&
                    release?.digest == betaInstaller.digest) ||
                await File('${directory.path}/${betaInstaller.digest}.part')
                    .exists() ||
                await File('${directory.path}/${betaInstaller.digest}.apk')
                    .exists());
        if (keepBeta) {
          activeSelection = betaInstaller;
          final pending = File('${metadata.path}.tmp');
          await pending.writeAsString(
            betaInstaller.mirrorEnvelope ??
                jsonEncode(betaInstaller.publishedRow),
            flush: true,
          );
          await pending.rename(metadata.path);
        } else if (await metadata.exists()) {
          await metadata.delete();
        }
      } else {
        final pending = File('${metadata.path}.tmp');
        await pending.writeAsString(
          selected.mirrorEnvelope ?? jsonEncode(selected.publishedRow),
          flush: true,
        );
        await pending.rename(metadata.path);
      }
      await _activate(directory, activeSelection);
      return selected;
    } on UpdateFailure catch (error) {
      diagnostic?.call('检查版本 · ${error.message}');
      if (!quiet) message = error.message;
    } catch (error) {
      final reason = _failureKind(error);
      diagnostic?.call('检查版本 · $reason');
      if (!quiet) message = '检查更新失败（$reason）';
    } finally {
      checking = false;
      notifyListeners();
    }
    return null;
  }

  Future<Object?> _readGitHub(void Function(String)? diagnostic) async {
    final client = _createClient();
    try {
      final request = await client.getUrl(_feed).timeout(_timeout);
      request.followRedirects = false;
      // The update client keeps downloaded package bytes unmodified.
      request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
      request.headers.set(HttpHeaders.cacheControlHeader, 'no-cache');
      request.headers.set('Accept', 'application/vnd.github+json');
      request.headers.set('X-GitHub-Api-Version', '2022-11-28');
      request.headers.set('User-Agent', 'Yingyu-Android/$appVersion');
      final response = await request.close().timeout(_timeout);
      diagnostic?.call('检查版本 · GitHub API · HTTP ${response.statusCode}');
      if (response.statusCode != 200) {
        final status = response.statusCode;
        if (status == 429 ||
            (status == 403 &&
                response.headers.value('x-ratelimit-remaining') == '0')) {
          throw UpdateFailure('GitHub 更新查询暂时限流（HTTP $status），请稍后重试');
        }
        throw UpdateFailure('无法读取发布列表（HTTP $status）');
      }
      final buffer = BytesBuilder(copy: false);
      await for (final part in response.timeout(_timeout)) {
        if (buffer.length + part.length > 2 * 1024 * 1024) {
          throw const UpdateFailure('发布列表超出大小限制');
        }
        buffer.add(part);
      }
      return jsonDecode(utf8.decode(buffer.takeBytes()));
    } finally {
      client.close(force: true);
    }
  }

  static final _pageFragment = RegExp(
    r'<include-fragment\b[^>]*\ssrc="https://github\.com/' +
        RegExp.escape(_repository) +
        r'/releases/expanded_assets/(android-formal-v[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})"[^>]*>',
  );
  static final _betaPageFragment = RegExp(
    r'<include-fragment\b[^>]*\ssrc="https://github\.com/' +
        RegExp.escape(_repository) +
        r'/releases/expanded_assets/((?:android-)?beta\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.(?:0|[1-9][0-9]*))"[^>]*>',
  );
  static final _assetRow = RegExp(r'<li\b[^>]*>[\s\S]*?</li>');
  static final _assetHash = RegExp(
    r'<clipboard-copy\b[^>]*\svalue="sha256:([0-9a-fA-F]{64})"[^>]*>',
  );
  static final _releaseBody = RegExp(
    r'<div\b[^>]*\bdata-test-selector="body-content"[^>]*>([\s\S]*?)</div>',
  );
  static final _noteBlock = RegExp(
    r'<(h[1-6]|li)\b[^>]*>([\s\S]*?)</(?:h[1-6]|li)>',
  );
  static final _htmlTags = RegExp(r'<[^>]*>');

  static String _decodeHtml(String value) => value
      .replaceAll('&amp;', '&')
      .replaceAll('&lt;', '<')
      .replaceAll('&gt;', '>')
      .replaceAll('&quot;', '"')
      .replaceAll('&#39;', "'")
      .replaceAll('&#x27;', "'");

  static String _releaseHtmlToMarkdown(String html) {
    final section = _releaseBody.firstMatch(html);
    if (section == null) return '';
    final lines = <String>[];
    for (final block in _noteBlock.allMatches(section[1]!)) {
      final tag = block[1]!;
      final text = _decodeHtml(block[2]!.replaceAll(_htmlTags, ''))
          .replaceAll('\r', ' ')
          .replaceAll('\n', ' ')
          .trim();
      if (text.isEmpty) continue;
      lines.add(tag == 'li' ? '- $text' : '${'#' * int.parse(tag[1])} $text');
    }
    return lines.join('\n');
  }

  Future<String> _readGitHubHtml(Uri uri) async {
    final client = _createClient();
    try {
      final request = await client.getUrl(uri).timeout(const Duration(seconds: 12));
      request.followRedirects = false;
      request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
      request.headers.set(HttpHeaders.acceptHeader, 'text/html');
      request.headers.set('User-Agent', 'Yingyu-Android/$appVersion');
      final response = await request.close().timeout(const Duration(seconds: 12));
      if (response.statusCode != 200) {
        throw UpdateFailure('发布网页暂不可用（HTTP ${response.statusCode}）');
      }
      final buffer = BytesBuilder(copy: false);
      await for (final part in response.timeout(const Duration(seconds: 12))) {
        if (buffer.length + part.length > 2 * 1024 * 1024) {
          throw const UpdateFailure('发布网页超出大小限制');
        }
        buffer.add(part);
      }
      return utf8.decode(buffer.takeBytes(), allowMalformed: true);
    } finally {
      client.close(force: true);
    }
  }

  Future<int> _probeAssetLength(Uri uri) async {
    final client = _createClient();
    try {
      var current = uri;
      for (var redirects = 0; redirects <= 5; redirects++) {
        if (!assetHost(current)) throw const UpdateFailure('发布包跳转地址无效');
        final request = await client
            .getUrl(current)
            .timeout(const Duration(seconds: 10));
        request.followRedirects = false;
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        request.headers.set(HttpHeaders.rangeHeader, 'bytes=0-0');
        final response = await request
            .close()
            .timeout(const Duration(seconds: 10));
        if (const {301, 302, 303, 307, 308}.contains(response.statusCode)) {
          final next = response.headers.value(HttpHeaders.locationHeader);
          await response.listen((_) {}).cancel();
          if (next == null) break;
          current = current.resolve(next);
          continue;
        }
        final range = response.headers.value(HttpHeaders.contentRangeHeader);
        final length = response.contentLength;
        await response.listen((_) {}).cancel();
        if (response.statusCode == 206 && range != null) {
          final m = RegExp(r'^bytes 0-0/([0-9]+)$').firstMatch(range);
          final total = m == null ? null : int.tryParse(m[1]!);
          if (total != null && total > 0 && total <= _maxApk) return total;
        }
        if (response.statusCode == 200 && length > 0 && length <= _maxApk) {
          return length;
        }
        throw const UpdateFailure('无法确认安装包大小');
      }
      throw const UpdateFailure('下载跳转失败');
    } finally {
      client.close(force: true);
    }
  }

  Future<AndroidRelease?> _readGitHubPageFormal(
    void Function(String)? diagnostic, {
    String current = appVersion,
  }) async {
    final installed = _installedStableFloor(current);
    if (installed == null) return null;
    diagnostic?.call('检查版本 · GitHub 网页降级 · 正式版');
    final html = await _readGitHubHtml(
      Uri.https('github.com', '/$_repository/releases', {
        'q': 'prerelease:false draft:false',
      }),
    );
    final matches = _pageFragment.allMatches(html).toList();
    if (matches.isEmpty) {
      throw const UpdateFailure('GitHub 正式发布网页格式已变更');
    }
    final candidates = <({String tag, String version, int order})>[];
    final seen = <String>{};
    for (final m in matches) {
      final tag = m[1]!;
      if (!seen.add(tag)) continue;
      final version = tag.substring(_releaseTagPrefix.length);
      final order = _version(version);
      if (order != null && order > installed) {
        candidates.add((tag: tag, version: version, order: order));
      }
    }
    candidates.sort((a, b) => b.order.compareTo(a.order));
    for (final item in candidates) {
      final assetsHtml = await _readGitHubHtml(
        Uri.https(
          'github.com',
          '/$_repository/releases/expanded_assets/${item.tag}',
        ),
      );
      if (!assetsHtml.contains('<ul')) {
        throw const UpdateFailure('GitHub 安装包列表格式已变更');
      }
      final file = 'Yingyu-${item.version}.apk';
      final href = '/$_repository/releases/download/${item.tag}/$file';
      String? digest;
      for (final row in _assetRow.allMatches(assetsHtml)) {
        final chunk = row[0]!;
        if (!chunk.contains('href="$href"')) continue;
        final hashes = _assetHash.allMatches(chunk).toList();
        if (hashes.length == 1) digest = hashes.single[1]!.toLowerCase();
        break;
      }
      if (digest == null) continue;
      final downloadUri = Uri.https('github.com', href);
      final size = await _probeAssetLength(downloadUri);
      var notes = '';
      try {
        final pageHtml = await _readGitHubHtml(
          Uri.https('github.com', '/$_repository/releases/tag/${item.tag}'),
        );
        notes = _releaseHtmlToMarkdown(pageHtml);
      } catch (_) {
        // Optional release notes should not block a verified formal release.
      }
      return AndroidRelease(
        item.version,
        downloadUri,
        size,
        digest,
        notes: AndroidRelease._cacheAndroidNotes(notes, item.version),
      );
    }
    return null;
  }

  Future<AndroidBetaRelease?> _readGitHubPageBeta(
    void Function(String)? diagnostic, {
    String current = appVersion,
  }) async {
    final installedBeta = _betaVersion.firstMatch(current);
    final installedBase = _version(installedBeta?[1] ?? current);
    final installedIter = installedBeta?[2];
    if (installedBase == null) return null;
    diagnostic?.call('检查版本 · GitHub 网页降级 · 测试版');
    final html = await _readGitHubHtml(
      Uri.https('github.com', '/$_repository/releases', {
        'q': 'prerelease:true draft:false',
      }),
    );
    final candidates =
        <({String tag, String version, int base, String seq})>[];
    final seen = <String>{};
    for (final m in _betaPageFragment.allMatches(html)) {
      final tag = m[1]!;
      if (!seen.add(tag)) continue;
      final version = tag.startsWith('android-')
          ? tag.substring('android-'.length)
          : tag;
      final beta = _betaVersion.firstMatch(version);
      if (beta == null) continue;
      final number = _version(beta[1]!)!;
      final seq = beta[2]!;
      if (number < installedBase ||
          (number == installedBase &&
              installedIter != null &&
              (seq.length < installedIter.length ||
                  (seq.length == installedIter.length &&
                      seq.compareTo(installedIter) <= 0)))) {
        continue;
      }
      candidates.add((tag: tag, version: version, base: number, seq: seq));
    }
    candidates.sort((a, b) {
      final cmp = b.base.compareTo(a.base);
      if (cmp != 0) return cmp;
      if (b.seq.length != a.seq.length) return b.seq.length.compareTo(a.seq.length);
      return b.seq.compareTo(a.seq);
    });
    for (final item in candidates) {
      final assetsHtml = await _readGitHubHtml(
        Uri.https(
          'github.com',
          '/$_repository/releases/expanded_assets/${item.tag}',
        ),
      );
      final file = 'Yingyu-${item.version}.apk';
      final href = '/$_repository/releases/download/${item.tag}/$file';
      if (!assetsHtml.contains('href="$href"')) continue;
      String? digest;
      for (final row in _assetRow.allMatches(assetsHtml)) {
        final chunk = row[0]!;
        if (!chunk.contains('href="$href"')) continue;
        final hashes = _assetHash.allMatches(chunk).toList();
        if (hashes.length == 1) digest = hashes.single[1]!.toLowerCase();
        break;
      }
      var notes = '';
      try {
        final pageHtml = await _readGitHubHtml(
          Uri.https('github.com', '/$_repository/releases/tag/${item.tag}'),
        );
        notes = _releaseHtmlToMarkdown(pageHtml);
      } catch (_) {}
      AndroidRelease? installer;
      if (digest != null) {
        try {
          final downloadUri = Uri.https('github.com', href);
          final size = await _probeAssetLength(downloadUri);
          installer = AndroidRelease(
            item.version,
            downloadUri,
            size,
            digest,
            notes: AndroidRelease._cacheAndroidNotes(notes, item.version),
            prerelease: true,
            tagName: item.tag,
          );
        } catch (_) {
          // Keep page fallback when content-length probe is unavailable.
        }
      }
      return AndroidBetaRelease(
        item.version,
        item.tag,
        platformAnnouncement(notes, 'android', item.version),
        installer: installer,
      );
    }
    return null;
  }

  Future<void> _prune(Directory directory, AndroidRelease? keep) async {
    await for (final file in directory.list(followLinks: false)) {
      final name = file.uri.pathSegments.last;
      if (file is File &&
          RegExp(r'^[0-9a-f]{64}\.(apk|part)$').hasMatch(name) &&
          (keep == null || !name.startsWith(keep.digest))) {
        await file.delete();
      }
    }
  }

  static Future<bool> _checkFile(File file, AndroidRelease asset) async =>
      await file.exists() &&
      await file.length() == asset.size &&
      (await sha256.bind(file.openRead()).first).toString() == asset.digest;

  Future<HttpClientResponse> _response(
    HttpClient client,
    Uri url,
    int start,
    void Function(String)? diagnostic,
  ) async {
    for (var redirects = 0; redirects <= 5; redirects++) {
      if (!assetHost(url)) throw const UpdateFailure('发布包跳转地址无效');
      HttpClientResponse response;
      try {
        final request = await client.getUrl(url).timeout(_timeout);
        request.followRedirects = false;
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        if (start > 0) {
          request.headers.set(HttpHeaders.rangeHeader, 'bytes=$start-');
        }
        response = await request.close().timeout(_timeout);
      } catch (error) {
        diagnostic?.call('下载安装包 · ${url.host} · ${_failureKind(error)}');
        rethrow;
      }
      diagnostic?.call('下载安装包 · ${url.host} · HTTP ${response.statusCode}');
      if (!const {301, 302, 303, 307, 308}.contains(response.statusCode)) {
        return response;
      }
      final next = response.headers.value(HttpHeaders.locationHeader);
      if (next == null) break;
      await response.listen((_) {}).cancel();
      url = url.resolve(next);
    }
    throw const UpdateFailure('下载跳转失败');
  }

  static bool exactRange(String? value, int start, int size) =>
      value == 'bytes $start-${size - 1}/$size';

  static String _failureKind(Object error) => switch (error) {
    TimeoutException() => '连接或响应超时',
    HandshakeException() => 'TLS 握手失败',
    SocketException() => 'DNS 或网络连接失败',
    HttpException() => 'HTTP 连接中断',
    FormatException() => '发布列表格式错误',
    FileSystemException() => '本机存储错误',
    _ => '请求未完成',
  };

  Future<void> startBetaUpdate({void Function(String)? diagnostic}) async {
    final target = betaRelease?.installer;
    if (target == null || checking || downloading || installing) return;
    final directory = await _directory();
    final metadata = File('${directory.path}/release.json');
    final pending = File('${metadata.path}.tmp');
    await pending.writeAsString(
      target.mirrorEnvelope ?? jsonEncode(target.publishedRow),
      flush: true,
    );
    await pending.rename(metadata.path);
    await _activate(directory, target);
    if (verified) {
      await install();
    } else {
      await download(diagnostic: diagnostic);
    }
  }

  Uri? _backupUriFor(AndroidRelease asset) {
    if (!YingyuServices.mirrorAvailable) return null;
    final tag =
        asset.tagName ??
        (asset.prerelease
            ? 'android-${asset.version}'
            : '$_releaseTagPrefix${asset.version}');
    if (YingyuServices.isOwnAsset(asset.url)) {
      return Uri.https(
        'github.com',
        '/$_repository/releases/download/$tag/Yingyu-${asset.version}.apk',
      );
    }
    if (asset.prerelease && YingyuServices.usesCustomMirror) return null;
    return YingyuServices.mirrorPackageUri(
      asset.version,
      prerelease: asset.prerelease,
      tagName: tag,
    );
  }

  String _sourceLabelFor(Uri address) => YingyuServices.isOwnAsset(address)
      ? YingyuServices.mirrorDisplayName
      : 'GitHub 官方源';

  HttpClient _openTrackedClient() {
    final client = _createClient();
    _activeTransfers.add(client);
    return client;
  }

  void _closeTrackedClient(HttpClient client) {
    _activeTransfers.remove(client);
    client.close(force: true);
  }

  Future<void> download({void Function(String)? diagnostic}) async {
    final asset = release;
    if (asset == null || checking || downloading || installing || verified) {
      return;
    }
    downloading = true;
    _stop = false;
    bytesPerSecond = 0;
    message = null;
    final paused = _paused = Completer<void>();
    notifyListeners();
    var serviceRequested = false;
    try {
      if (Platform.isAndroid) {
        serviceRequested = true;
        await channel
            .invokeMethod<void>('startDownloadService', asset.version)
            .timeout(const Duration(seconds: 10));
      }
      if (_stop) return;
      final directory = await _directory();
      final part = File('${directory.path}/${asset.digest}.part');
      final apk = File('${directory.path}/${asset.digest}.apk');
      bytes = await part.exists() ? await part.length() : 0;
      if (bytes > asset.size) {
        await part.delete();
        bytes = 0;
      }
      var retry = 0;
      var restarted = false;
      var backupUsed = false;
      var address = asset.url;
      final backup = _backupUriFor(asset);
      activeSourceLabel = _sourceLabelFor(address);
      notifyListeners();
      while (!_stop) {
        try {
          if (bytes < asset.size) {
            await _downloadFromSource(asset, address, part, diagnostic);
          }
          if (_stop) return;
          bytesPerSecond = 0;
          message = '正在校验安装包…';
          notifyListeners();
          final valid = await _checkFile(part, asset);
          if (_stop) return;
          if (!valid) {
            if (await part.exists()) await part.delete();
            bytes = 0;
            if (backup != null && !backupUsed) {
              backupUsed = true;
              address = backup;
              activeSourceLabel = _sourceLabelFor(address);
              retry = 0;
              restarted = false;
              message = '镜像校验异常，已自动回退 GitHub 官方源重下';
              diagnostic?.call('下载切换 · 校验失败 · 自动回退 ${address.host}');
              notifyListeners();
              continue;
            }
            throw const UpdateFailure('SHA-256 校验失败，安装包已丢弃');
          }
          await part.rename(apk.path);
          verified = true;
          message = '校验通过，可以安装';
          break;
        } catch (error) {
          if (_stop) return;
          bytesPerSecond = 0;
          bytes = await part.exists() ? await part.length() : 0;
          if (bytes > asset.size) {
            await part.delete();
            bytes = 0;
          }
          if (error is _RetryUpdate && error.restart) {
            if (restarted) {
              if (backup != null && !backupUsed) {
                backupUsed = true;
                address = backup;
                activeSourceLabel = _sourceLabelFor(address);
                retry = 0;
                restarted = false;
                if (await part.exists()) await part.delete();
                bytes = 0;
                message = '当前下载源不可用，已自动回退 ${_sourceLabelFor(address)}';
                diagnostic?.call('下载切换 · 自动回退 ${address.host}');
                notifyListeners();
                continue;
              }
              rethrow;
            }
            restarted = true;
            if (await part.exists()) await part.delete();
            bytes = 0;
            message = '续传位置失效，正在从头下载';
            notifyListeners();
            continue;
          }
          if (backup != null &&
              !backupUsed &&
              (error is UpdateFailure ||
                  error is IOException ||
                  error is TimeoutException) &&
              error is! FileSystemException) {
            backupUsed = true;
            address = backup;
            activeSourceLabel = _sourceLabelFor(address);
            retry = 0;
            restarted = false;
            message = '当前下载源不可用，已自动回退 ${_sourceLabelFor(address)}';
            diagnostic?.call('下载切换 · 自动回退 ${address.host} · 保留已落盘 $bytes 字节');
            notifyListeners();
            continue;
          }
          if (error is! _RetryUpdate &&
              error is! SocketException &&
              error is! HttpException &&
              error is! TimeoutException) {
            rethrow;
          }
          final reason = error is _RetryUpdate
              ? error.message
              : _failureKind(error);
          diagnostic?.call('下载重试 · $reason · 已接收 $bytes 字节');
          if (retry >= retryDelays.length) {
            throw UpdateFailure('$reason，已保留可续传的进度');
          }
          message = '$reason，正在准备自动续传（${retry + 1}/${retryDelays.length}）';
          notifyListeners();
        }
        await paused.future.timeout(retryDelays[retry++], onTimeout: () {});
        if (!_stop) {
          message = null;
          notifyListeners();
        }
      }
    } on UpdateFailure catch (error) {
      message = error.message;
    } on PlatformException catch (error) {
      message = error.message ?? '无法启动更新下载，请返回映屿后重试';
    } on FileSystemException {
      message = '无法保存安装包，请检查剩余存储空间';
    } catch (error) {
      final reason = _failureKind(error);
      diagnostic?.call('下载安装包 · $reason');
      message = '下载未完成（$reason），可以继续下载';
    } finally {
      for (final client in _activeTransfers.toList()) {
        client.close(force: true);
      }
      _activeTransfers.clear();
      bytesPerSecond = 0;
      if (serviceRequested) {
        try {
          await channel.invokeMethod<void>('stopDownloadService');
        } on PlatformException {
          // The Activity or system service may already have stopped.
        } on MissingPluginException {
          // The Flutter engine is being detached.
        }
      }
      if (_stop) message = '已暂停，可以继续下载';
      _paused = null;
      downloading = false;
      notifyListeners();
    }
  }

  Future<void> _downloadFromSource(
    AndroidRelease asset,
    Uri address,
    File part,
    void Function(String)? diagnostic,
  ) async {
    if (asset.size - bytes >= _parallelThreshold) {
      final probe = await _probeParallelSupport(address, asset.size, diagnostic);
      if (_stop) return;
      if (probe != null) {
        diagnostic?.call(
          '下载加速 · ${probe.resolvedUrl.host} · $_parallelStreams 通道并发',
        );
        final completed = await _receiveParallel(
          asset,
          address,
          probe.resolvedUrl,
          probe.etag,
          part,
          diagnostic,
        );
        if (completed || _stop) return;
        diagnostic?.call('下载加速 · 并发回退单通道续传');
      }
    }
    final client = _openTrackedClient();
    try {
      await _receive(client, asset, address, part, diagnostic);
    } finally {
      _closeTrackedClient(client);
    }
  }

  static bool _isStrongEtag(String? value) =>
      value != null &&
      value.isNotEmpty &&
      value != '*' &&
      !value.startsWith('W/') &&
      !value.startsWith('w/');

  Future<({Uri resolvedUrl, String etag})?> _probeParallelSupport(
    Uri address,
    int totalSize,
    void Function(String)? diagnostic,
  ) async {
    final client = _openTrackedClient();
    try {
      var current = address;
      for (var redirects = 0; redirects <= 5; redirects++) {
        if (!assetHost(current)) throw const UpdateFailure('发布包跳转地址无效');
        final request = await client.getUrl(current).timeout(_timeout);
        request.followRedirects = false;
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        request.headers.set(HttpHeaders.cacheControlHeader, 'no-cache');
        request.headers.set(HttpHeaders.rangeHeader, 'bytes=0-0');
        final response = await request.close().timeout(_timeout);
        if (const {301, 302, 303, 307, 308}.contains(response.statusCode)) {
          final next = response.headers.value(HttpHeaders.locationHeader);
          await response.listen((_) {}).cancel();
          if (next == null) break;
          current = current.resolve(next);
          continue;
        }
        final status = response.statusCode;
        final contentRange = response.headers.value(
          HttpHeaders.contentRangeHeader,
        );
        final encoding = response.headers.value(
          HttpHeaders.contentEncodingHeader,
        );
        final etag = response.headers.value(HttpHeaders.etagHeader);
        await response.listen((_) {}).cancel();
        diagnostic?.call('下载探针 · ${current.host} · HTTP $status');
        if (status == 429) {
          throw const UpdateFailure('下载服务暂时限流（HTTP 429），请稍后继续');
        }
        if (status == 408 || status == 403 || (status >= 500 && status < 600)) {
          throw _RetryUpdate('下载服务暂时不可用（HTTP $status）');
        }
        if (status == 206 &&
            contentRange == 'bytes 0-0/$totalSize' &&
            (encoding == null || encoding == 'identity') &&
            _isStrongEtag(etag)) {
          return (resolvedUrl: current, etag: etag!);
        }
        return null;
      }
      return null;
    } finally {
      _closeTrackedClient(client);
    }
  }

  /// Ordered multi-stream windowed download: 4 parallel 4 MiB Range workers
  /// commit sequentially to the single `.part` file so pause/resume and
  /// source fallback always preserve an exact contiguous prefix.
  Future<bool> _receiveParallel(
    AndroidRelease asset,
    Uri officialAddress,
    Uri initialResolved,
    String expectedEtag,
    File part,
    void Function(String)? diagnostic,
  ) async {
    final startOffset = bytes;
    var resolvedUrl = initialResolved;
    Future<Uri>? refreshInFlight;

    Future<Uri> refreshResolvedUrl() async {
      final existing = refreshInFlight;
      if (existing != null) return existing;
      final task = () async {
        final refreshed = await _probeParallelSupport(
          officialAddress,
          asset.size,
          diagnostic,
        );
        if (refreshed == null || refreshed.etag != expectedEtag) {
          throw const _RetryUpdate('下载链接刷新失败');
        }
        resolvedUrl = refreshed.resolvedUrl;
        return resolvedUrl;
      }();
      refreshInFlight = task;
      try {
        return await task;
      } finally {
        if (identical(refreshInFlight, task)) refreshInFlight = null;
      }
    }

    final file = await part.open(
      mode: startOffset == 0 ? FileMode.write : FileMode.append,
    );
    var nextWriteOffset = startOffset;
    var nextFetchOffset = startOffset;
    var inFlightChunks = 0;
    var liveReceived = startOffset;
    var lastReportedBytes = startOffset;
    var lastSpeedSampleBytes = startOffset;
    final speedWatch = Stopwatch()..start();
    var lastUiNotifyMs = 0;
    final readyChunks = SplayTreeMap<int, Uint8List>();
    var flushing = false;
    Completer<void>? windowSignal;
    Object? fatalError;
    var fallbackToSingle = false;

    void notifyWindow() {
      final signal = windowSignal;
      if (signal != null && !signal.isCompleted) {
        windowSignal = null;
        signal.complete();
      }
    }

    void recordProgress(int delta) {
      liveReceived = (liveReceived + delta).clamp(0, asset.size);
      final elapsedMs = speedWatch.elapsedMilliseconds;
      if (elapsedMs >= 500) {
        final sampleDelta = liveReceived - lastSpeedSampleBytes;
        final instant = sampleDelta > 0 ? sampleDelta * 1000.0 / elapsedMs : 0.0;
        bytesPerSecond = bytesPerSecond <= 0
            ? instant
            : bytesPerSecond * 0.45 + instant * 0.55;
        lastSpeedSampleBytes = liveReceived;
        speedWatch
          ..reset()
          ..start();
      }
      bytes = liveReceived;
      if (bytes - lastReportedBytes >= 256 * 1024 ||
          elapsedMs - lastUiNotifyMs >= 250) {
        lastReportedBytes = bytes;
        lastUiNotifyMs = elapsedMs;
        notifyListeners();
      }
    }

    Future<void> flushReady() async {
      if (flushing) return;
      flushing = true;
      try {
        while (fatalError == null &&
            !fallbackToSingle &&
            !_stop &&
            readyChunks.containsKey(nextWriteOffset)) {
          final chunk = readyChunks.remove(nextWriteOffset)!;
          await file.writeFrom(chunk);
          nextWriteOffset += chunk.length;
          notifyWindow();
        }
      } catch (error) {
        fatalError ??= error;
        notifyWindow();
      } finally {
        flushing = false;
      }
    }

    Future<Uint8List> fetchChunk(int start, int end) async {
      final expectedLen = end - start + 1;
      for (var attempt = 0; attempt < 3; attempt++) {
        if (_stop || fatalError != null || fallbackToSingle) {
          throw const _RetryUpdate('已中止');
        }
        final client = _openTrackedClient();
        var chunkBytes = 0;
        try {
          final target = resolvedUrl;
          if (!assetHost(target)) throw const UpdateFailure('发布包跳转地址无效');
          final request = await client.getUrl(target).timeout(_timeout);
          request.followRedirects = false;
          request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
          request.headers.set(HttpHeaders.rangeHeader, 'bytes=$start-$end');
          request.headers.set(HttpHeaders.ifRangeHeader, expectedEtag);
          final response = await request.close().timeout(_timeout);
          final status = response.statusCode;
          if (status == 429) {
            await response.listen((_) {}).cancel();
            fallbackToSingle = true;
            throw const _RetryUpdate('并发下载触发限流，已自动降级单通道续传');
          }
          if (status == 200) {
            await response.listen((_) {}).cancel();
            fallbackToSingle = true;
            throw const _RetryUpdate('服务器未返回分片响应');
          }
          if (status == 403 || status == 410 || status == 416) {
            await response.listen((_) {}).cancel();
            if (attempt < 2) {
              await refreshResolvedUrl();
              continue;
            }
            throw _RetryUpdate('下载链接已过期（HTTP $status）');
          }
          if (status == 408 || (status >= 500 && status < 600)) {
            await response.listen((_) {}).cancel();
            if (attempt < 2) {
              await Future<void>.delayed(Duration(milliseconds: 500 * (attempt + 1)));
              continue;
            }
            throw _RetryUpdate('下载服务暂时不可用（HTTP $status）');
          }
          if (status != 206) {
            await response.listen((_) {}).cancel();
            throw UpdateFailure('下载服务响应失败（HTTP $status）');
          }
          final contentRange = response.headers.value(
            HttpHeaders.contentRangeHeader,
          );
          final encoding = response.headers.value(
            HttpHeaders.contentEncodingHeader,
          );
          final etag = response.headers.value(HttpHeaders.etagHeader);
          if (contentRange != 'bytes $start-$end/${asset.size}' ||
              (encoding != null && encoding != 'identity') ||
              (etag != null && etag != expectedEtag)) {
            await response.listen((_) {}).cancel();
            fallbackToSingle = true;
            throw const _RetryUpdate('分片区间或标识不匹配');
          }
          final buffer = Uint8List(expectedLen);
          await for (final partBytes in response.timeout(_timeout)) {
            if (_stop || fatalError != null || fallbackToSingle) break;
            if (chunkBytes + partBytes.length > expectedLen) {
              throw const UpdateFailure('安装包分片超出预期大小');
            }
            buffer.setRange(
              chunkBytes,
              chunkBytes + partBytes.length,
              partBytes,
            );
            chunkBytes += partBytes.length;
            recordProgress(partBytes.length);
          }
          if (_stop || fatalError != null || fallbackToSingle) {
            throw const _RetryUpdate('已中止');
          }
          if (chunkBytes != expectedLen) {
            liveReceived = (liveReceived - chunkBytes).clamp(
              nextWriteOffset,
              asset.size,
            );
            bytes = liveReceived;
            if (attempt < 2) {
              await Future<void>.delayed(Duration(milliseconds: 400 * (attempt + 1)));
              continue;
            }
            throw const _RetryUpdate('分片连接提前结束');
          }
          return buffer;
        } catch (error) {
          if (chunkBytes > 0 && chunkBytes < expectedLen) {
            liveReceived = (liveReceived - chunkBytes).clamp(
              nextWriteOffset,
              asset.size,
            );
            bytes = liveReceived;
          }
          if (_stop ||
              fatalError != null ||
              fallbackToSingle ||
              error is UpdateFailure && error is! _RetryUpdate ||
              attempt >= 2) {
            rethrow;
          }
          await Future<void>.delayed(Duration(milliseconds: 500 * (attempt + 1)));
        } finally {
          _closeTrackedClient(client);
        }
      }
      throw const _RetryUpdate('分片下载重试已耗尽');
    }

    Future<void> worker() async {
      while (!_stop && fatalError == null && !fallbackToSingle) {
        if (nextFetchOffset >= asset.size) return;
        if (readyChunks.length + inFlightChunks >= _parallelWindowChunks &&
            nextFetchOffset > nextWriteOffset) {
          windowSignal ??= Completer<void>();
          await windowSignal!.future;
          continue;
        }
        final start = nextFetchOffset;
        final end = (start + _parallelChunkSize - 1).clamp(start, asset.size - 1);
        nextFetchOffset = end + 1;
        inFlightChunks++;
        try {
          final data = await fetchChunk(start, end);
          if (_stop || fatalError != null || fallbackToSingle) return;
          readyChunks[start] = data;
          await flushReady();
        } catch (error) {
          if (!_stop && !fallbackToSingle) {
            fatalError ??= error;
            notifyWindow();
            for (final client in _activeTransfers.toList()) {
              client.close(force: true);
            }
          }
          return;
        } finally {
          inFlightChunks--;
          notifyWindow();
        }
      }
    }

    try {
      final remainingChunks =
          (asset.size - startOffset + _parallelChunkSize - 1) ~/
          _parallelChunkSize;
      final count = remainingChunks < _parallelStreams
          ? remainingChunks
          : _parallelStreams;
      await Future.wait([for (var i = 0; i < count; i++) worker()]);
      if (!_stop && fatalError == null && !fallbackToSingle) {
        await flushReady();
      }
    } finally {
      await file.flush();
      await file.close();
      bytes = await part.exists() ? await part.length() : 0;
      notifyListeners();
    }

    if (_stop) return true;
    if (fallbackToSingle) return false;
    if (fatalError != null) throw fatalError!;
    return bytes == asset.size;
  }

  Future<void> _receive(
    HttpClient client,
    AndroidRelease asset,
    Uri address,
    File part,
    void Function(String)? diagnostic,
  ) async {
    final response = await _response(client, address, bytes, diagnostic);
    final status = response.statusCode;
    if (status == 429) {
      throw const UpdateFailure('下载服务暂时限流（HTTP 429），请稍后继续');
    }
    if (status == 408 || status == 403 || (status >= 500 && status < 600)) {
      throw _RetryUpdate('下载服务暂时不可用（HTTP $status）');
    }
    if (status == 416 && bytes > 0) {
      throw const _RetryUpdate('续传区间已失效（HTTP 416）', restart: true);
    }
    if (status != 200 && status != 206) {
      throw UpdateFailure('下载服务响应失败（HTTP $status）');
    }
    final encoding = response.headers.value(HttpHeaders.contentEncodingHeader);
    if (encoding != null && encoding != 'identity') {
      throw const UpdateFailure('下载响应使用了不支持的编码');
    }
    final start = status == 200 ? 0 : bytes;
    if (status == 206 &&
        (start == 0 ||
            !exactRange(
              response.headers.value(HttpHeaders.contentRangeHeader),
              start,
              asset.size,
            ))) {
      if (start > 0) {
        throw const _RetryUpdate('服务器未确认续传范围', restart: true);
      }
      throw const UpdateFailure('服务器未返回完整的安装包');
    }
    if (response.contentLength >= 0 &&
        response.contentLength != asset.size - start) {
      throw const UpdateFailure('下载文件大小与发布信息不一致');
    }
    if (_stop) return;
    final file = await part.open(
      mode: start == 0 ? FileMode.write : FileMode.append,
    );
    bytes = start;
    var reported = bytes;
    var sampleBytes = bytes;
    final watch = Stopwatch()..start();
    try {
      await for (final chunk in response.timeout(_timeout)) {
        if (_stop) break;
        if (bytes + chunk.length > asset.size) {
          throw const UpdateFailure('安装包超出预期大小');
        }
        await file.writeFrom(chunk);
        bytes += chunk.length;
        final elapsedMs = watch.elapsedMilliseconds;
        if (elapsedMs >= 500) {
          final delta = bytes - sampleBytes;
          final instant = delta > 0 ? delta * 1000.0 / elapsedMs : 0.0;
          bytesPerSecond = bytesPerSecond <= 0
              ? instant
              : bytesPerSecond * 0.45 + instant * 0.55;
          sampleBytes = bytes;
          watch
            ..reset()
            ..start();
        }
        if (bytes - reported >= 256 * 1024) {
          reported = bytes;
          notifyListeners();
        }
      }
    } finally {
      await file.close();
    }
    if (!_stop && bytes != asset.size) {
      throw const _RetryUpdate('下载连接提前结束');
    }
  }

  void pause() {
    if (!downloading || _stop) return;
    _stop = true;
    _paused?.complete();
    for (final client in _activeTransfers.toList()) {
      client.close(force: true);
    }
  }

  Future<void> discard() async {
    final asset = release;
    if (asset == null || checking || downloading || installing) return;
    checking = true;
    notifyListeners();
    try {
      final directory = await _directory();
      for (final extension in ['apk', 'part']) {
        final file = File('${directory.path}/${asset.digest}.$extension');
        if (await file.exists()) await file.delete();
      }
      bytes = 0;
      verified = false;
      message = '下载已删除';
    } catch (_) {
      message = '暂时无法删除下载';
    } finally {
      checking = false;
      notifyListeners();
    }
  }

  Future<void> install() async {
    final asset = release;
    if (asset == null || !verified || checking || downloading || installing) {
      return;
    }
    installing = true;
    message = '正在准备系统安装…';
    notifyListeners();
    try {
      if (await channel.invokeMethod<bool>('permission') != true) {
        message = '授权后请返回映屿，再点安装';
        await channel.invokeMethod<void>('settings');
      } else {
        await channel.invokeMethod<void>('install', {
          'version': asset.version,
          'digest': asset.digest,
        });
        message = '请在 Android 安装界面确认';
      }
    } on PlatformException catch (error) {
      message = error.message ?? '无法启动系统安装';
    } catch (_) {
      message = '无法启动系统安装';
    } finally {
      installing = false;
      notifyListeners();
    }
  }

  Future<void> refreshInstallState() async {
    try {
      _installState(await channel.invokeMethod<String>('installState'));
    } catch (_) {}
  }

  void observePlatformState(bool active) {
    channel.setMethodCallHandler(
      active
          ? (call) async {
              if (call.method == 'changed') _installState(call.arguments);
              if (call.method == 'downloadServiceStopped') pause();
            }
          : null,
    );
  }

  void _installState(Object? status) {
    final label = switch (status) {
      'cancelled' => '已取消安装，可以再次安装',
      'failed' => '系统安装失败，可以再次安装',
      'installed' => '系统已安装新版',
      _ => null,
    };
    if (!checking && !downloading && !installing && label != null) {
      message = label;
      notifyListeners();
    }
  }
}
