import 'dart:convert';
import 'dart:io';
import 'log_policy.dart';

/// Continuous multi-file daily archive and error/crash snapshot store.
///
/// Layout under `<dir>/`:
/// - `yingyu-YYYY-MM-DD.log`, `yingyu-YYYY-MM-DD.1.log`, ... (8 MiB segments)
/// - `crash-YYYY-MM-DD-HHMMSS.log` (independent error/crash context snapshots)
///
/// Retains files for [retentionDays] (default 30 days) under a bounded total
/// byte cap [maxTotalBytes] (default 64 MiB), evicting oldest daily segments
/// before crash snapshots.
class DailyLogArchive {
  DailyLogArchive(
    this.directory, {
    this.retentionDays = logRetentionDays,
    this.segmentBytes = logDailySegmentBytes,
    this.maxTotalBytes = logArchiveMaxBytes,
  });

  final Directory directory;
  final int retentionDays;
  final int segmentBytes;
  final int maxTotalBytes;
  bool _dirCreated = false;
  String? _cachedStamp;
  File? _cachedFile;
  int _cachedSize = 0;

  void _invalidateSegmentCache() {
    _cachedStamp = null;
    _cachedFile = null;
    _cachedSize = 0;
  }

  static final _dailyPattern = RegExp(
    r'^yingyu-(\d{4})-(\d{2})-(\d{2})(?:\.(\d+))?\.log$',
  );
  static final _crashPattern = RegExp(
    r'^crash-(\d{4})-(\d{2})-(\d{2})-(\d{2})(\d{2})(\d{2})(?:-(\d+))?\.log$',
  );

  static String dateStamp(DateTime time) {
    final local = time.toLocal();
    final y = local.year.toString().padLeft(4, '0');
    final m = local.month.toString().padLeft(2, '0');
    final d = local.day.toString().padLeft(2, '0');
    return '$y-$m-$d';
  }

  static String timeStamp(DateTime time) {
    final local = time.toLocal();
    final h = local.hour.toString().padLeft(2, '0');
    final min = local.minute.toString().padLeft(2, '0');
    final s = local.second.toString().padLeft(2, '0');
    return '${dateStamp(local)}-$h$min$s';
  }

  Future<void> markSessionStart({
    required String version,
    int? buildCode,
    DateTime? now,
  }) async {
    final at = (now ?? DateTime.now()).toLocal();
    final build = buildCode == null ? version : '$version/code$buildCode';
    final line =
        '========== SESSION START | 映屿安卓 $build | ${at.toIso8601String()} ==========';
    await appendDatedLines([(at, line)]);
  }

  /// Appends pre-redacted lines grouped by local date, rolling smoothly to
  /// `.1.log`, `.2.log`, ... whenever a segment reaches [segmentBytes].
  Future<void> appendDatedLines(
    List<(DateTime, String)> records, {
    bool sync = false,
  }) async {
    if (records.isEmpty) return;
    if (!_dirCreated) {
      await directory.create(recursive: true);
      _dirCreated = true;
    }

    var index = 0;
    while (index < records.length) {
      final stamp = dateStamp(records[index].$1);
      File target;
      int currentSize;
      if (_cachedStamp == stamp && _cachedFile != null) {
        target = _cachedFile!;
        currentSize = _cachedSize;
      } else {
        target = await _resolveSegmentFile(stamp, 0);
        currentSize = await target.exists() ? await target.length() : 0;
      }
      var buffer = StringBuffer();
      var bufferBytes = 0;

      Future<void> flushChunk() async {
        if (bufferBytes == 0) return;
        await target.writeAsString(
          buffer.toString(),
          mode: FileMode.append,
          flush: sync,
        );
        currentSize += bufferBytes;
        buffer = StringBuffer();
        bufferBytes = 0;
      }

      while (index < records.length && dateStamp(records[index].$1) == stamp) {
        final line = '${records[index].$2}\n';
        final lineBytes = utf8.encode(line).length;
        if (currentSize + bufferBytes > 0 &&
            currentSize + bufferBytes + lineBytes > segmentBytes) {
          await flushChunk();
          target = await _resolveSegmentFile(stamp, lineBytes);
          currentSize = await target.exists() ? await target.length() : 0;
        }
        buffer.write(line);
        bufferBytes += lineBytes;
        index++;
      }
      await flushChunk();
      _cachedStamp = stamp;
      _cachedFile = target;
      _cachedSize = currentSize;
    }
  }

  Future<File> _resolveSegmentFile(String stamp, int incomingBytes) async {
    var highest = 0;
    if (await directory.exists()) {
      await for (final entity in directory.list(followLinks: false)) {
        if (entity is! File) continue;
        final name = entity.uri.pathSegments.last;
        final match = _dailyPattern.firstMatch(name);
        if (match == null) continue;
        final fileStamp = '${match[1]}-${match[2]}-${match[3]}';
        if (fileStamp != stamp) continue;
        final part = match[4] == null ? 0 : (int.tryParse(match[4]!) ?? 0);
        if (part > highest) highest = part;
      }
    }
    var candidate = _segmentFile(stamp, highest);
    if (await candidate.exists()) {
      final currentSize = await candidate.length();
      if (currentSize > 0 && currentSize + incomingBytes > segmentBytes) {
        candidate = _segmentFile(stamp, highest + 1);
      }
    }
    return candidate;
  }

  File _segmentFile(String stamp, int part) {
    final name = part == 0 ? 'yingyu-$stamp.log' : 'yingyu-$stamp.$part.log';
    return File('${directory.path}/$name');
  }

  /// Writes an independent crash/error context snapshot so subsequent restarts
  /// cannot overwrite the incident record.
  Future<File?> writeCrashSnapshot({
    required List<String> contextLines,
    required String trigger,
    required String version,
    int? buildCode,
    DateTime? now,
  }) async {
    await directory.create(recursive: true);
    final at = (now ?? DateTime.now()).toLocal();
    final stamp = timeStamp(at);
    var target = File('${directory.path}/crash-$stamp.log');
    var suffix = 1;
    while (await target.exists() && suffix < 100) {
      target = File('${directory.path}/crash-$stamp-$suffix.log');
      suffix++;
    }
    final build = buildCode == null ? version : '$version/code$buildCode';
    final content = StringBuffer()
      ..writeln('映屿安卓 $build · 异常现场快照')
      ..writeln('捕获时间：${at.toIso8601String()}')
      ..writeln('触发来源：$trigger')
      ..writeln('保留上下文：${contextLines.length} 条（已脱敏，时间顺序）')
      ..writeln('----------------------------------------');
    for (final line in contextLines) {
      content.writeln(line);
    }
    final temp = File('${target.path}.tmp');
    await temp.writeAsString(content.toString(), flush: true);
    await temp.rename(target.path);
    return target;
  }

  /// Removes managed log & crash files older than [retentionDays] and trims
  /// oldest daily segments if total size exceeds [maxTotalBytes].
  Future<void> prune({DateTime? now}) async {
    _invalidateSegmentCache();
    if (!await directory.exists()) return;
    final clock = (now ?? DateTime.now()).toLocal();
    final cutoff = DateTime(
      clock.year,
      clock.month,
      clock.day,
    ).subtract(Duration(days: retentionDays));

    final kept = <({File file, DateTime date, bool isCrash, int bytes})>[];
    await for (final entity in directory.list(followLinks: false)) {
      if (entity is! File) continue;
      final name = entity.uri.pathSegments.last;
      DateTime? fileDate;
      var isCrash = false;
      final daily = _dailyPattern.firstMatch(name);
      if (daily != null) {
        fileDate = DateTime(
          int.parse(daily[1]!),
          int.parse(daily[2]!),
          int.parse(daily[3]!),
        );
      } else {
        final crash = _crashPattern.firstMatch(name);
        if (crash != null) {
          isCrash = true;
          fileDate = DateTime(
            int.parse(crash[1]!),
            int.parse(crash[2]!),
            int.parse(crash[3]!),
          );
        }
      }
      if (fileDate == null) continue;
      if (fileDate.isBefore(cutoff)) {
        try {
          await entity.delete();
        } catch (_) {}
        continue;
      }
      try {
        kept.add((
          file: entity,
          date: fileDate,
          isCrash: isCrash,
          bytes: await entity.length(),
        ));
      } catch (_) {}
    }

    var totalBytes = kept.fold<int>(0, (sum, item) => sum + item.bytes);
    if (totalBytes <= maxTotalBytes) return;

    // Evict oldest daily files first; keep crash snapshots longest.
    kept.sort((a, b) {
      if (a.isCrash != b.isCrash) return a.isCrash ? 1 : -1;
      final dateCmp = a.date.compareTo(b.date);
      if (dateCmp != 0) return dateCmp;
      return a.file.path.compareTo(b.file.path);
    });
    for (final item in kept) {
      if (totalBytes <= maxTotalBytes) break;
      try {
        await item.file.delete();
        totalBytes -= item.bytes;
      } catch (_) {}
    }
  }

  /// Lists all retained daily logs and crash snapshots in chronological order.
  Future<List<File>> listFiles() async {
    if (!await directory.exists()) return const [];
    final files = <File>[];
    await for (final entity in directory.list(followLinks: false)) {
      if (entity is! File) continue;
      final name = entity.uri.pathSegments.last;
      if (_dailyPattern.hasMatch(name) || _crashPattern.hasMatch(name)) {
        files.add(entity);
      }
    }
    files.sort((a, b) => a.path.compareTo(b.path));
    return files;
  }

  /// Reads the newest crash/error snapshot files (bounded in count and bytes)
  /// so a single exported log document includes preserved crash evidence.
  Future<List<({String name, String content})>> readRecentCrashSnapshots({
    int maxFiles = 3,
    int maxBytesPerFile = 64 * 1024,
  }) async {
    if (!await directory.exists() || maxFiles <= 0) return const [];
    final crashes = <File>[];
    await for (final entity in directory.list(followLinks: false)) {
      if (entity is! File) continue;
      final name = entity.uri.pathSegments.last;
      if (_crashPattern.hasMatch(name)) crashes.add(entity);
    }
    crashes.sort((a, b) => b.path.compareTo(a.path));
    final out = <({String name, String content})>[];
    for (final file in crashes.take(maxFiles)) {
      try {
        final raw = await file.readAsBytes();
        final slice = raw.length <= maxBytesPerFile
            ? raw
            : raw.sublist(0, maxBytesPerFile);
        final text = utf8.decode(slice, allowMalformed: true).trim();
        if (text.isNotEmpty) {
          out.add((name: file.uri.pathSegments.last, content: text));
        }
      } catch (_) {}
    }
    return out;
  }

  Future<void> clear() async {
    _invalidateSegmentCache();
    _dirCreated = false;
    for (final file in await listFiles()) {
      try {
        await file.delete();
      } catch (_) {}
    }
  }
}

/// App-private append journal. Ordinary saves contain only new redacted rows;
/// they do not serialize the entire history through Android preferences/IPC.
class LogFileStorage {
  LogFileStorage(
    this.file, {
    this.limit = logStorageEntries,
    this.byteLimit = logStorageBytes,
    this.archive,
  });
  final File file;
  final int limit;
  final int byteLimit;
  final DailyLogArchive? archive;
  int rows = 0;
  int storedBytes = 0;

  Future<List<String>?> read() => _read(repair: true);

  Future<List<String>?> readSnapshot() => _read(repair: false);

  Future<List<String>?> _read({required bool repair}) async {
    if (!await file.exists()) return null;
    // Read only a bounded tail, even if an older/corrupt journal is oversized.
    final length = await file.length();
    final start = (length - byteLimit).clamp(0, length);
    final bytes = await file
        .openRead(start, length)
        .fold<List<int>>([], (a, b) => a..addAll(b));
    // A killed process can leave one unfinished append. Retain complete lines
    // and truncate only that incomplete tail before the next append.
    final end = bytes.lastIndexOf(10) + 1;
    if (repair && end != bytes.length) {
      final handle = await file.open(mode: FileMode.append);
      try {
        await handle.truncate(start + end);
      } finally {
        await handle.close();
      }
    }
    final lines = const LineSplitter().convert(
      utf8.decode(
        bytes.sublist(
          start == 0 ? 0 : (bytes.indexOf(10) + 1).clamp(0, end),
          end,
        ),
        allowMalformed: true,
      ),
    );
    if (repair) {
      rows = lines.length;
      storedBytes = start + end;
    }
    return lines.skip((lines.length - limit).clamp(0, lines.length)).toList();
  }

  bool syncOnAppend = true;

  Future<void> append(
    List<String> entries,
    List<String> Function() snapshot,
  ) async {
    if (entries.isEmpty) return;
    final content = '${entries.join('\n')}\n';
    final size = utf8.encode(content).length;
    if (rows + entries.length > limit * 2 || storedBytes + size > byteLimit) {
      await replace(snapshot());
      return;
    }
    await file.writeAsString(
      content,
      mode: FileMode.append,
      flush: syncOnAppend,
    );
    rows += entries.length;
    storedBytes += size;
  }

  Future<void> replace(List<String> entries) async {
    await file.parent.create(recursive: true);
    final temporary = File('${file.path}.tmp');
    final content = entries.isEmpty ? '' : '${entries.join('\n')}\n';
    await temporary.writeAsString(content, flush: true);
    // Same-directory rename commits a compaction/clear without a truncated
    // live file. A failed replacement leaves the preceding journal intact.
    await temporary.rename(file.path);
    rows = entries.length;
    storedBytes = utf8.encode(content).length;
  }
}
