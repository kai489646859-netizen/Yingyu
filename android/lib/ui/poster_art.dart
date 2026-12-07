import 'dart:convert';
import 'package:flutter/foundation.dart' show VoidCallback;
import 'package:shared_preferences/shared_preferences.dart';
import '../core/emby.dart';
import '../core/models.dart';

// Product contract: every poster wall uses 2:3. Keep 360px / quality 85.
const posterAspectRatio = 2 / 3;
const resumeArtworkAspectRatio = 16 / 9;

({String itemId, String tag})? mediaLogoRef(MediaItem item) {
  final direct = (object(item.data['ImageTags'])['Logo']?.toString() ?? '')
      .trim();
  if (direct.isNotEmpty) return (itemId: item.id, tag: direct);
  final parentTag = (item.data['ParentLogoImageTag']?.toString() ?? '').trim();
  if (parentTag.isNotEmpty) {
    final parentId = (item.data['ParentLogoItemId']?.toString() ?? '').trim();
    final seriesId = (item.data['SeriesId']?.toString() ?? '').trim();
    final owner = parentId.isNotEmpty
        ? parentId
        : (seriesId.isNotEmpty ? seriesId : item.id);
    if (owner.isNotEmpty) return (itemId: owner, tag: parentTag);
  }
  return null;
}

String mediaLogoTag(MediaItem item) => mediaLogoRef(item)?.tag ?? '';

String? mediaLogoUrlForRef(EmbyClient api, String itemId, String tag) {
  final session = api.session;
  if (session == null || itemId.isEmpty || tag.isEmpty) return null;
  // Preserve the account-specific key for Logos and large portrait artwork.
  return api.endpoint(session.base, 'Items/$itemId/Images/Logo', {
    'api_key': session.token,
    'maxWidth': '960',
    'tag': tag,
  }).toString();
}

String? mediaLogoUrl(EmbyClient api, MediaItem? item) {
  if (item == null) return null;
  final ref = mediaLogoRef(item);
  if (ref != null) {
    CinemaLogoTagStore.remember(api.session, item.id, ref.itemId, ref.tag);
    return mediaLogoUrlForRef(api, ref.itemId, ref.tag);
  }
  final cached = CinemaLogoTagStore.lookup(api.session, item);
  if (cached != null) {
    return mediaLogoUrlForRef(api, cached.itemId, cached.tag);
  }
  return null;
}

/// Account-scoped persistent LogoTag store so phone and tablet Cinema Home
/// immediately hit cached Logo artwork on cold launch instead of falling back
/// to plain text while waiting for detail metadata.
class CinemaLogoTagStore {
  static final Map<String, Map<String, ({String itemId, String tag})>> _cache =
      {};
  static final Set<String> _loadingScopes = {};

  static String _scope(Session session) =>
      'yingyu.cinema.logoTags.v1.${session.base.hashCode}.${session.userId}';

  static Future<void> warm(Session? session, {VoidCallback? onReady}) async {
    if (session == null) return;
    final key = _scope(session);
    if (_loadingScopes.contains(key)) return;
    _loadingScopes.add(key);
    try {
      final prefs = await SharedPreferences.getInstance();
      final raw = prefs.getString(key);
      if (raw == null || raw.isEmpty) {
        _cache.remove(key);
      } else {
        final decoded = jsonDecode(raw);
        if (decoded is Map) {
          final map = _cache.putIfAbsent(key, () => {});
          for (final entry in decoded.entries) {
            final k = entry.key.toString();
            final v = entry.value;
            if (v is List && v.length == 2) {
              final id = v[0]?.toString() ?? '';
              final tag = v[1]?.toString() ?? '';
              if (k.isNotEmpty && id.isNotEmpty && tag.isNotEmpty) {
                map.putIfAbsent(k, () => (itemId: id, tag: tag));
              }
            }
          }
        }
      }
      onReady?.call();
    } catch (_) {
      // Optional cache never blocks UI or tests without SharedPreferences.
    } finally {
      _loadingScopes.remove(key);
    }
  }

  static void forget(Session? session, String itemId) {
    if (session == null || itemId.isEmpty) return;
    final key = _scope(session);
    final map = _cache[key];
    if (map == null || map.remove(itemId) == null) return;
    final snapshot = {
      for (final e in map.entries) e.key: [e.value.itemId, e.value.tag],
    };
    SharedPreferences.getInstance()
        .then((prefs) => prefs.setString(key, jsonEncode(snapshot)))
        .catchError((_) => false);
  }

  static ({String itemId, String tag})? lookup(
    Session? session,
    MediaItem item,
  ) {
    if (session == null) return null;
    final map = _cache[_scope(session)];
    if (map == null) return null;
    final direct = map[item.id];
    if (direct != null) return direct;
    final seriesId = (item.data['SeriesId']?.toString() ?? '').trim();
    if (seriesId.isNotEmpty) return map[seriesId];
    return null;
  }

  static void remember(
    Session? session,
    String itemId,
    String logoItemId,
    String tag,
  ) {
    if (session == null ||
        itemId.isEmpty ||
        logoItemId.isEmpty ||
        tag.isEmpty) {
      return;
    }
    final key = _scope(session);
    final map = _cache.putIfAbsent(key, () => {});
    final existing = map[itemId];
    if (existing != null &&
        existing.itemId == logoItemId &&
        existing.tag == tag) {
      return;
    }
    if (map.length >= 256) map.remove(map.keys.first);
    map[itemId] = (itemId: logoItemId, tag: tag);
    final snapshot = {
      for (final e in map.entries) e.key: [e.value.itemId, e.value.tag],
    };
    SharedPreferences.getInstance()
        .then((prefs) => prefs.setString(key, jsonEncode(snapshot)))
        .catchError((_) => false);
  }
}

String? phoneHeroPortraitUrl(EmbyClient api, MediaItem item) {
  final session = api.session;
  if (session == null || item.imageTag.isEmpty) return null;
  return api.endpoint(session.base, 'Items/${item.id}/Images/Primary', {
    'api_key': session.token,
    'maxWidth': '960',
    'quality': '85',
    'tag': item.imageTag,
  }).toString();
}

String? cinemaArtworkUrl(
  EmbyClient api,
  MediaItem item, {
  required bool phone,
}) {
  final artwork = resumeArtworkUrl(api, item);
  if (artwork != posterUrl(api, item)) return artwork;
  return phone ? phoneHeroPortraitUrl(api, item) ?? artwork : null;
}

/// Use already returned artwork metadata. Never add a per-card detail query or
/// guess a missing backdrop. The caller controls how the fallback is framed.
String? resumeArtworkUrl(EmbyClient api, MediaItem item) {
  if (item.backdropTag.isNotEmpty) return api.imageUrl(item, backdrop: true);
  final owner = item.data['ParentBackdropItemId']?.toString() ?? '';
  final tags = item.data['ParentBackdropImageTags'];
  if (owner.isNotEmpty &&
      tags is List &&
      tags.isNotEmpty &&
      '${tags.first}'.isNotEmpty) {
    return api.imageUrl(
      MediaItem({
        'Id': owner,
        'Type': owner == item.data['SeriesId'] ? 'Series' : '',
        if (owner == item.data['SeriesId'])
          'ImageTags': {'Primary': item.data['SeriesPrimaryImageTag'] ?? ''},
        'BackdropImageTags': tags,
      }),
      backdrop: true,
    );
  }
  final thumb = object(item.data['ImageTags'])['Thumb']?.toString() ?? '';
  if (thumb.isNotEmpty) {
    return api.imageUrl(item, thumbnail: true);
  }
  final thumbOwner = item.data['ParentThumbItemId']?.toString() ?? '';
  final thumbTag = item.data['ParentThumbImageTag']?.toString() ?? '';
  if (thumbOwner.isNotEmpty && thumbTag.isNotEmpty) {
    return api.imageUrl(
      MediaItem({
        'Id': thumbOwner,
        'Type': thumbOwner == item.data['SeriesId'] ? 'Series' : '',
        'ImageTags': {
          'Thumb': thumbTag,
          if (thumbOwner == item.data['SeriesId'])
            'Primary': item.data['SeriesPrimaryImageTag'] ?? '',
        },
      }),
      thumbnail: true,
    );
  }
  return posterUrl(api, item);
}

/// Artwork ownership never changes the item's playback ID or progress.
/// Episodes share their series' Primary URL (and therefore the same cache file).
String? posterUrl(EmbyClient api, MediaItem item, {MediaItem? series}) {
  if (item.type == 'Episode' || item.type == 'Season') {
    final id =
        item.data['SeriesId']?.toString() ??
        (series?.series == true ? series!.id : '');
    if (id.isNotEmpty) {
      final ownTag = item.data['SeriesPrimaryImageTag']?.toString() ?? '';
      final tag = ownTag.isNotEmpty
          ? ownTag
          : (series?.id == id ? series!.imageTag : '');
      return api.imageUrl(
        MediaItem({
          'Id': id,
          'Type': 'Series',
          if (series?.id == id) 'ProviderIds': series!.data['ProviderIds'],
          'ImageTags': {'Primary': tag},
        }),
      );
    }
  }
  return item.imageTag.isEmpty ? null : api.imageUrl(item);
}
