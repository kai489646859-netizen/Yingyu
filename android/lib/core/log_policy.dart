/// Storage and presentation have independent limits. Compact in batches to
/// avoid rewriting a multi-megabyte journal for every new diagnostic entry.
const logStorageBytes = 8 * 1024 * 1024;
const logCompactBytes = 7 * 1024 * 1024;
const logStorageEntries = 30000;
const logVisibleEntries = 500;

/// Multi-file daily archive & crash snapshot policy (30-day continuous retention).
const logRetentionDays = 30;
const logDailySegmentBytes = 8 * 1024 * 1024;
const logArchiveMaxBytes = 64 * 1024 * 1024;
const logCrashContextLines = 300;
const logRetentionDescription =
    '按天分卷连续保存最近 30 天日志（单卷 8 MiB 自动续卷、总容量上限 64 MiB，异常自动保留快照；活动缓存约 8 MiB / 最多 30000 条），页面最多显示最近 500 条；导出包含全部保留记录';
