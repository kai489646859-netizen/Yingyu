final _heading = RegExp(r'^ {0,3}(#{1,6})\s+(.+?)\s*#*\s*$');
final _platform = RegExp(
  r'^(Android|安卓|Windows)(?:\s+v?((?:beta\.)?[0-9.]+))?$',
  caseSensitive: false,
);
final _bullet = RegExp(r'^\s*(?:[-+*]|\d+[.)])\s+(.+)$');
final _link = RegExp(r'!?\[([^\]]+)\]\([^)]*\)');
const _categories = {
  '新增': '新增',
  '新功能': '新增',
  '改进': '改进',
  '优化': '改进',
  '修复': '修复',
};

String platformAnnouncement(String markdown, String platform, String version) {
  final groups = <String, List<String>>{
    for (final category in ['新增', '改进', '修复']) category: [],
  };
  final legacy = <String>[];
  int? platformLevel;
  List<String>? group;
  for (final raw in markdown.split('\n')) {
    final line = raw.trimRight();
    final heading = _heading.firstMatch(line);
    if (heading != null) {
      final level = heading[1]!.length;
      final title = heading[2]!.trim();
      final scope = _platform.firstMatch(title);
      if (scope != null) {
        final name = scope[1]!.toLowerCase();
        platformLevel =
            (name == platform || (name == '安卓' && platform == 'android')) &&
                (scope[2] == null || scope[2] == version)
            ? level
            : null;
        group = platformLevel == null ? null : legacy;
      } else if (platformLevel case final parent?) {
        if (level <= parent) {
          platformLevel = null;
          group = null;
        } else {
          group = groups[_categories[title]];
        }
      }
      continue;
    }
    final item = _bullet.firstMatch(line);
    if (item != null && group != null) {
      final text = item[1]!
          .replaceAllMapped(_link, (match) => match[1]!)
          .replaceAll('**', '')
          .replaceAll('`', '')
          .trim();
      if (text.isNotEmpty) group.add('• $text');
    }
  }
  final sections = [
    for (final entry in groups.entries)
      if (entry.value.isNotEmpty) '${entry.key}\n${entry.value.join('\n')}',
  ];
  return sections.isEmpty ? legacy.join('\n') : sections.join('\n\n');
}
