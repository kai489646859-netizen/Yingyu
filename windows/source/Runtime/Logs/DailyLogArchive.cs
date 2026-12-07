using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Yingyu.Update;

namespace Yingyu.LogCenter;

/// Continuous 30-day multi-file daily archive and crash snapshot store.
///
/// Directory layout under <root>:
/// - 按日归档\yingyu-YYYY-MM-DD.log, yingyu-YYYY-MM-DD.1.log, ... (8 MiB segments)
/// - 崩溃快照\crash-YYYY-MM-DD-HHMMSS.log (independent fatal/error snapshots)
internal sealed class DailyLogArchive
{
    internal const int DefaultRetentionDays = 30;
    internal const long DefaultSegmentBytes = 8L * 1024 * 1024;
    internal const long DefaultMaxTotalBytes = 256L * 1024 * 1024;
    internal const int CrashContextLines = 300;

    internal static readonly DailyLogArchive Default = new(LocalLogTail.DirectoryPath);

    static readonly Regex DailyPattern = new(
        @"^yingyu-(?<y>\d{4})-(?<m>\d{2})-(?<d>\d{2})(?:\.(?<part>\d+))?\.log$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex CrashPattern = new(
        @"^crash-(?<y>\d{4})-(?<m>\d{2})-(?<d>\d{2})-\d{6}(?:-\d+)?\.log$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex LegacyRotatedPattern = new(
        @"^映屿\.log\.(?<idx>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    readonly object _gate = new();
    readonly int _retentionDays;
    readonly long _segmentBytes;
    readonly long _maxTotalBytes;
    string? _lastPruneDate;
    bool _sessionMarked;
    bool _processHooked;
    DateTimeOffset _lastErrorSnapshotAt = DateTimeOffset.MinValue;

    internal string RootDirectory { get; }
    internal string DailyDirectory { get; }
    internal string CrashDirectory { get; }

    internal DailyLogArchive(
        string rootDirectory,
        int retentionDays = DefaultRetentionDays,
        long segmentBytes = DefaultSegmentBytes,
        long maxTotalBytes = DefaultMaxTotalBytes)
    {
        RootDirectory = rootDirectory;
        DailyDirectory = Path.Combine(rootDirectory, "按日归档");
        CrashDirectory = Path.Combine(rootDirectory, "崩溃快照");
        _retentionDays = Math.Max(1, retentionDays);
        _segmentBytes = Math.Max(64, segmentBytes);
        _maxTotalBytes = Math.Max(256, maxTotalBytes);
    }

    static DateTime ToLocal(DateTime? now)
        => now is not { } dt ? DateTime.Now : dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt;

    internal static string DateStamp(DateTime localTime)
        => localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string TimeStamp(DateTime localTime)
        => localTime.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);

    internal void MarkSessionStart(string version, DateTime? now = null)
    {
        lock (_gate)
        {
            if (_sessionMarked) return;
            _sessionMarked = true;
            var at = ToLocal(now);
            string stamp = DateStamp(at);
            string env = SystemEnvironmentFingerprint.Collect();
            string line =
                $"========== SESSION START | 映屿 Windows {version} | {at:yyyy-MM-dd HH:mm:ss} ==========\n" +
                $"{at:yyyy-MM-dd HH:mm:ss} [信息] [系统环境] {env}\n";
            AppendPayloadLocked(stamp, line);
        }
    }

    internal void AppendRows(IReadOnlyList<LogRow> rows, DateTime? now = null)
    {
        if (rows.Count == 0) return;
        lock (_gate)
        {
            var fallback = ToLocal(now);
            int i = 0;
            while (i < rows.Count)
            {
                string stamp = ResolveDateStamp(rows[i], fallback);
                var lines = new List<string>();
                while (i < rows.Count && ResolveDateStamp(rows[i], fallback) == stamp)
                {
                    var row = rows[i++];
                    string cleanResult = StructuredLogRedactor.Redact(row.Result);
                    lines.Add($"{row.FullTime} [{row.Level}] [{row.Place}] {cleanResult}\n");
                }
                AppendLinesLocked(stamp, lines);
            }

            string today = DateStamp(fallback);
            if (!string.Equals(_lastPruneDate, today, StringComparison.Ordinal))
            {
                _lastPruneDate = today;
                PruneLocked(fallback);
            }
        }
    }

    internal string? TryWriteErrorSnapshot(
        IReadOnlyList<LogRow> recentRows,
        string trigger,
        string version,
        DateTime? now = null,
        string? exceptionDetail = null)
    {
        var clock = now is { } dt ? new DateTimeOffset(dt) : DateTimeOffset.Now;
        lock (_gate)
        {
            if (clock - _lastErrorSnapshotAt < TimeSpan.FromSeconds(60)) return null;
            _lastErrorSnapshotAt = clock;
            return WriteCrashSnapshotLocked(recentRows, trigger, version, clock.LocalDateTime, exceptionDetail);
        }
    }

    internal string? WriteCrashSnapshot(
        IReadOnlyList<LogRow> recentRows,
        string trigger,
        string version,
        DateTime? now = null,
        string? exceptionDetail = null)
    {
        lock (_gate)
        {
            return WriteCrashSnapshotLocked(recentRows, trigger, version, ToLocal(now), exceptionDetail);
        }
    }

    internal void HookProcessCrash(Func<IReadOnlyList<LogRow>> recentRowsProvider, string version)
    {
        lock (_gate)
        {
            if (_processHooked) return;
            _processHooked = true;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            try
            {
                string kind = args.ExceptionObject?.GetType().Name ?? "UnknownCrash";
                string detail = SystemEnvironmentFingerprint.FormatExceptionDetail(args.ExceptionObject);
                WriteCrashSnapshot(recentRowsProvider(), $"未捕获异常（{kind}）", version, exceptionDetail: detail);
            }
            catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            try
            {
                var baseEx = args.Exception?.GetBaseException();
                string kind = baseEx?.GetType().Name ?? "TaskException";
                string detail = SystemEnvironmentFingerprint.FormatExceptionDetail(baseEx ?? args.Exception);
                TryWriteErrorSnapshot(recentRowsProvider(), $"后台任务异常（{kind}）", version, exceptionDetail: detail);
            }
            catch { }
        };
        try
        {
            var app = Microsoft.UI.Xaml.Application.Current;
            if (app != null)
            {
                app.UnhandledException += (_, args) =>
                {
                    try
                    {
                        string kind = args.Exception?.GetType().Name ?? "XamlUnhandled";
                        string detail = SystemEnvironmentFingerprint.FormatExceptionDetail(args.Exception);
                        WriteCrashSnapshot(recentRowsProvider(), $"UI 线程未捕获异常（{kind}）", version, exceptionDetail: detail);
                    }
                    catch { }
                };
            }
        }
        catch { }
    }

    internal void Prune(DateTime? now = null)
    {
        lock (_gate)
        {
            var at = ToLocal(now);
            _lastPruneDate = DateStamp(at);
            PruneLocked(at);
        }
    }

    internal IReadOnlyList<(string RelativePath, string FullPath)> ListExportableFiles()
    {
        lock (_gate)
        {
            var list = new List<(string RelativePath, string FullPath)>();
            Collect(DailyDirectory, "按日归档", DailyPattern, list);
            Collect(CrashDirectory, "崩溃快照", CrashPattern, list);
            return list;
        }
    }

    static void Collect(string directory, string folderName, Regex pattern, List<(string RelativePath, string FullPath)> target)
    {
        if (!Directory.Exists(directory)) return;
        foreach (string path in Directory.GetFiles(directory, "*.log").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(path);
            if (pattern.IsMatch(name))
                target.Add((Path.Combine(folderName, name), path));
        }
    }

    static string ResolveDateStamp(LogRow row, DateTime fallback)
    {
        if (row.FullTime is { Length: >= 10 } ft &&
            DateTime.TryParseExact(ft[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return DateStamp(parsed);
        }
        return DateStamp(fallback);
    }

    void AppendPayloadLocked(string stamp, string payload)
    {
        if (string.IsNullOrEmpty(payload)) return;
        AppendLinesLocked(stamp, [payload]);
    }

    void AppendLinesLocked(string stamp, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        try
        {
            Directory.CreateDirectory(DailyDirectory);
            string target = ResolveSegmentPathLocked(stamp, 0);
            long currentSize = File.Exists(target) ? new FileInfo(target).Length : 0;
            var chunk = new StringBuilder();
            long chunkBytes = 0;

            void FlushChunk()
            {
                if (chunkBytes == 0) return;
                byte[] bytes = Encoding.UTF8.GetBytes(chunk.ToString());
                using var stream = new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
                currentSize += bytes.LongLength;
                chunk.Clear();
                chunkBytes = 0;
            }

            foreach (string line in lines)
            {
                long lineBytes = Encoding.UTF8.GetByteCount(line);
                if (currentSize + chunkBytes > 0 && currentSize + chunkBytes + lineBytes > _segmentBytes)
                {
                    FlushChunk();
                    target = ResolveSegmentPathLocked(stamp, lineBytes);
                    currentSize = File.Exists(target) ? new FileInfo(target).Length : 0;
                }
                chunk.Append(line);
                chunkBytes += lineBytes;
            }
            FlushChunk();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    string ResolveSegmentPathLocked(string stamp, long incomingBytes)
    {
        int highest = 0;
        if (Directory.Exists(DailyDirectory))
        {
            foreach (string path in Directory.GetFiles(DailyDirectory, $"yingyu-{stamp}*.log"))
            {
                var match = DailyPattern.Match(Path.GetFileName(path));
                if (!match.Success) continue;
                int part = match.Groups["part"].Success && int.TryParse(match.Groups["part"].Value, out int n) ? n : 0;
                if (part > highest) highest = part;
            }
        }
        string candidate = SegmentPath(stamp, highest);
        if (File.Exists(candidate))
        {
            long currentSize = new FileInfo(candidate).Length;
            if (currentSize > 0 && currentSize + incomingBytes > _segmentBytes)
                candidate = SegmentPath(stamp, highest + 1);
        }
        return candidate;
    }

    string SegmentPath(string stamp, int part)
        => Path.Combine(DailyDirectory, part == 0 ? $"yingyu-{stamp}.log" : $"yingyu-{stamp}.{part}.log");

    string? WriteCrashSnapshotLocked(
        IReadOnlyList<LogRow> recentRows,
        string trigger,
        string version,
        DateTime at,
        string? exceptionDetail = null)
    {
        try
        {
            Directory.CreateDirectory(CrashDirectory);
            string stamp = TimeStamp(at);
            string target = Path.Combine(CrashDirectory, $"crash-{stamp}.log");
            int suffix = 1;
            while (File.Exists(target) && suffix < 100)
                target = Path.Combine(CrashDirectory, $"crash-{stamp}-{suffix++}.log");

            int skip = Math.Max(0, recentRows.Count - CrashContextLines);
            var sb = new StringBuilder();
            sb.AppendLine($"映屿 Windows {version} · 异常现场快照")
              .AppendLine($"捕获时间：{at:yyyy-MM-dd HH:mm:ss}")
              .AppendLine($"触发来源：{StructuredLogRedactor.Redact(trigger)}")
              .AppendLine(SystemEnvironmentFingerprint.Collect())
              .AppendLine($"保留上下文：{recentRows.Count - skip} 条（已脱敏，时间顺序）");
            if (!string.IsNullOrWhiteSpace(exceptionDetail))
            {
                sb.AppendLine("---------------- 异常堆栈 ----------------")
                  .AppendLine(exceptionDetail);
            }
            sb.AppendLine("----------------------------------------");
            for (int i = skip; i < recentRows.Count; i++)
            {
                var row = recentRows[i];
                sb.Append(row.FullTime)
                  .Append(" [").Append(row.Level).Append("] [")
                  .Append(row.Place).Append("] ")
                  .AppendLine(StructuredLogRedactor.Redact(row.Result));
            }
            string temp = target + ".tmp";
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    void PruneLocked(DateTime now)
    {
        var cutoff = now.Date.AddDays(-_retentionDays);
        var kept = new List<(string Path, DateTime Date, bool IsCrash, long Bytes)>();

        PruneDirectory(DailyDirectory, DailyPattern, isCrash: false, cutoff, kept);
        PruneDirectory(CrashDirectory, CrashPattern, isCrash: true, cutoff, kept);

        // Also prune legacy rotated 映屿.log.1..15 older than 30 days (never active 映屿.log).
        if (Directory.Exists(RootDirectory))
        {
            foreach (string path in Directory.GetFiles(RootDirectory, "映屿.log.*"))
            {
                if (!LegacyRotatedPattern.IsMatch(Path.GetFileName(path))) continue;
                try
                {
                    if (File.GetLastWriteTime(path).Date < cutoff)
                        File.Delete(path);
                }
                catch { }
            }
        }

        long totalBytes = kept.Sum(item => item.Bytes);
        if (totalBytes <= _maxTotalBytes) return;

        // Evict oldest daily segments first; keep crash snapshots longest.
        foreach (var item in kept
            .OrderBy(x => x.IsCrash ? 1 : 0)
            .ThenBy(x => x.Date)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (totalBytes <= _maxTotalBytes) break;
            try
            {
                File.Delete(item.Path);
                totalBytes -= item.Bytes;
            }
            catch { }
        }
    }

    static void PruneDirectory(
        string directory,
        Regex pattern,
        bool isCrash,
        DateTime cutoff,
        List<(string Path, DateTime Date, bool IsCrash, long Bytes)> kept)
    {
        if (!Directory.Exists(directory)) return;
        foreach (string path in Directory.GetFiles(directory, "*.log"))
        {
            var match = pattern.Match(Path.GetFileName(path));
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups["y"].Value, out int y) ||
                !int.TryParse(match.Groups["m"].Value, out int m) ||
                !int.TryParse(match.Groups["d"].Value, out int d))
                continue;
            DateTime date;
            try { date = new DateTime(y, m, d); }
            catch (ArgumentOutOfRangeException) { continue; }

            if (date < cutoff)
            {
                try { File.Delete(path); } catch { }
                continue;
            }
            try { kept.Add((path, date, isCrash, new FileInfo(path).Length)); }
            catch { }
        }
    }
}
