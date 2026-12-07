import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data' show BytesBuilder;

class YingyuServices {
  static const cnbRepository = 'yingyu-player/downloads';
  static const defaultCnbUpdatePublicKey =
      'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEMaGrufvtpGJ1TPqAGK03gwpDcbv01lgyjm1c1H9J5VZMsJPFmXrF5H34eiqgl4i04/O0VGEV2/Hhxr8XQ2TMIA==';
  static final Uri cnbOrigin = Uri.https('cnb.cool', '/');
  static final Uri cnbReleasesPage = Uri.https(
    'cnb.cool',
    '/$cnbRepository/-/releases',
  );
  static final Uri cnbLatestAndroidManifest = Uri.https(
    'cnb.cool',
    '/$cnbRepository/-/releases/latest/download/yingyu-android-update-v1.json',
  );

  static final Uri? origin = _origin(
    const String.fromEnvironment('YINGYU_SERVICE_ORIGIN'),
  );
  static final Uri? _customUpdateOrigin =
      _origin(const String.fromEnvironment('YINGYU_UPDATE_ORIGIN')) ?? origin;
  static const _customUpdateKey = String.fromEnvironment(
    'YINGYU_UPDATE_PUBLIC_KEY',
  );

  static bool get usesCustomMirror =>
      _customUpdateOrigin != null && _customUpdateKey.isNotEmpty;
  static Uri? get updateOrigin =>
      usesCustomMirror ? _customUpdateOrigin : cnbOrigin;
  static String get updateKey =>
      usesCustomMirror ? _customUpdateKey : defaultCnbUpdatePublicKey;
  static bool get mirrorAvailable =>
      usesCustomMirror || defaultCnbUpdatePublicKey.isNotEmpty;
  static String get mirrorDisplayName =>
      usesCustomMirror ? '映屿镜像源' : '映屿镜像源（CNB 加速）';

  static Uri get manifestUri => usesCustomMirror
      ? _customUpdateOrigin!.resolve('/updates/v1/android.json')
      : cnbLatestAndroidManifest;

  static Uri cnbTagManifestUri(String tag) => Uri.https(
    'cnb.cool',
    '/$cnbRepository/-/releases/download/$tag/yingyu-android-update-v1.json',
  );

  static Uri mirrorPackageUri(
    String version, {
    bool prerelease = false,
    String? tagName,
  }) {
    final file = 'Yingyu-$version.apk';
    if (usesCustomMirror) {
      return _customUpdateOrigin!.resolve('/packages/$file');
    }
    final tag =
        tagName ??
        (prerelease ? 'android-$version' : 'android-formal-v$version');
    return Uri.https(
      'cnb.cool',
      '/$cnbRepository/-/releases/download/$tag/$file',
    );
  }

  static Uri? _origin(String value) {
    final uri = Uri.tryParse(value);
    return uri != null &&
            uri.scheme == 'https' &&
            uri.host.isNotEmpty &&
            uri.port == 443 &&
            uri.userInfo.isEmpty &&
            !uri.hasQuery &&
            !uri.hasFragment &&
            (uri.path.isEmpty || uri.path == '/')
        ? uri
        : null;
  }

  static bool isCnbAsset(Uri uri) =>
      uri.scheme == 'https' &&
      uri.port == 443 &&
      uri.userInfo.isEmpty &&
      !uri.hasFragment &&
      ((uri.host == 'cnb.cool' &&
              !uri.hasQuery &&
              (uri.path == '/$cnbRepository/-/releases' ||
                  uri.path.startsWith('/$cnbRepository/-/releases/'))) ||
          (uri.host == 'asset.cnb.cool' && uri.path.startsWith('/assets/')));

  static bool isOwnAsset(Uri uri) {
    if (usesCustomMirror) {
      return uri.scheme == 'https' &&
          uri.authority == _customUpdateOrigin!.authority &&
          !uri.hasQuery &&
          !uri.hasFragment &&
          uri.pathSegments.length == 2 &&
          uri.pathSegments.first == 'packages';
    }
    return isCnbAsset(uri);
  }

  static Future<String> submitFeedback(
    String id,
    String report, {
    required String publicDescription,
    List<int>? screenshot,
  }) async {
    final endpoint = origin?.resolve('/feedback/v2');
    if (endpoint == null) throw const FormatException('反馈服务暂未开放');
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    try {
      final request = await client
          .postUrl(endpoint)
          .timeout(const Duration(seconds: 8));
      request.followRedirects = false;
      request.headers.contentType = ContentType.json;
      request.headers.set(HttpHeaders.userAgentHeader, 'Yingyu-Feedback/1.0');
      final payload = utf8.encode(
        jsonEncode({
          'id': id,
          'platform': 'android',
          'report': report,
          'publicDescription': publicDescription,
          if (screenshot != null) 'screenshot': base64Encode(screenshot),
        }),
      );
      request.contentLength = payload.length;
      request.add(payload);
      final response = await request.close().timeout(
        const Duration(seconds: 16),
      );
      if (response.statusCode == 429) {
        throw const FormatException('反馈提交过于频繁，请稍后重试');
      }
      if (response.statusCode == 413) {
        throw const FormatException('反馈内容过大，请减少附件或导出文件');
      }
      if (response.statusCode != 201 && response.statusCode != 200) {
        throw const FormatException('反馈服务暂时不可用，请重试或导出');
      }
      final body = await response
          .fold(BytesBuilder(), (body, chunk) {
            if (body.length + chunk.length > 1024) {
              throw const FormatException();
            }
            return body..add(chunk);
          })
          .timeout(const Duration(seconds: 5));
      final reply = jsonDecode(utf8.decode(body.takeBytes()));
      if (reply is! Map || reply['id'] != id) throw const FormatException();
      return id;
    } on FormatException catch (error) {
      if (error.message.startsWith('反馈')) rethrow;
      throw const FormatException('未收到反馈回执，请重试或导出');
    } on IOException {
      throw const FormatException('反馈连接失败，请重试或导出');
    } on TimeoutException {
      throw const FormatException('反馈连接超时，请重试或导出');
    } finally {
      client.close(force: true);
    }
  }
}
