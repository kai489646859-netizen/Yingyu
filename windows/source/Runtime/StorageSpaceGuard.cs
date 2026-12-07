using System.Diagnostics;

namespace Yingyu.Update;

internal readonly record struct StorageBreakdown(
    long OfflineVideosBytes,
    long VideoCacheBytes,
    long PostersBytes,
    long ArtworkBytes,
    long ActorsBytes,
    long BrowseBytes,
    long OtherBytes,
    long DiskAvailableBytes,
    long DiskTotalBytes,
    string DownloadRoot,
    string CacheRoot)
{
    internal long TotalImagesBytes => PostersBytes + ArtworkBytes + ActorsBytes;
    internal long TotalTempCacheBytes => VideoCacheBytes + TotalImagesBytes + BrowseBytes + OtherBytes;
    internal long TotalAppBytes => OfflineVideosBytes + TotalTempCacheBytes;
    internal bool DiskValid => DiskAvailableBytes >= 0 && DiskTotalBytes > 0;
    internal bool IsLowSpace => DiskValid && DiskAvailableBytes < StorageSpaceGuard.MinFreeReserveBytes;
}

internal static class StorageSpaceGuard
{
    /// Keep at least 5 GiB free on Windows drives so large 4K downloads or
    /// playback caches never starve the OS or corrupt application data.
    internal const long MinFreeReserveBytes = 5L * 1024 * 1024 * 1024;

    static long _lastHeadroomCheckTicks;
    static volatile bool _lastHeadroomOk = true;

    internal static string ActiveDownloadDirectory()
    {
        string custom = DesktopTheme.Options.OfflineDownloadDirectory?.Trim() ?? "";
        if (!string.IsNullOrEmpty(custom) && Path.IsPathFullyQualified(custom))
        {
            try
            {
                string full = Path.GetFullPath(custom);
                string? root = Path.GetPathRoot(full);
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                    return full;
            }
            catch { }
        }
        return Path.Combine(CachePaths.UserDataRoot, "Downloads");
    }

    internal static (long Available, long Total) QueryDrive(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return (-1, 0);
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return (-1, 0);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch
        {
            return (-1, 0);
        }
    }

    internal static bool HasRoomFor(string directory, long additionalBytes, out string? error)
    {
        var (available, total) = QueryDrive(directory);
        if (available < 0 || total <= 0)
        {
            error = null;
            return true;
        }
        long needed = Math.Max(0, additionalBytes) + MinFreeReserveBytes;
        if (available >= needed)
        {
            error = null;
            return true;
        }
        long shortfall = needed - available;
        error = $"目标磁盘空间不足（还差 {FormatBytes(shortfall)}，系统需保留 5 GB 安全余量），请先清理缓存或更换下载目录。";
        return false;
    }

    /// Throttled (every 10 seconds) free-space guard for hot-path playback fragment writes.
    internal static bool HasVideoCacheHeadroom(string directory)
    {
        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref _lastHeadroomCheckTicks);
        if (prev != 0 && (now - prev) < Stopwatch.Frequency * 10)
            return _lastHeadroomOk;
        Interlocked.Exchange(ref _lastHeadroomCheckTicks, now);
        var (available, total) = QueryDrive(directory);
        bool ok = available < 0 || total <= 0 || available >= MinFreeReserveBytes;
        _lastHeadroomOk = ok;
        return ok;
    }

    internal static Task<StorageBreakdown> ScanBreakdownAsync() => Task.Run(() =>
    {
        string dlRoot = ActiveDownloadDirectory();
        string cacheRoot = CachePaths.CacheRoot;
        var (avail, total) = QueryDrive(dlRoot);
        long offline = DirBytes(dlRoot);
        long video = DirBytes(CachePaths.Video);
        long posters = DirBytes(CachePaths.Posters);
        long artwork = DirBytes(CachePaths.Artwork);
        long actors = DirBytes(Path.Combine(cacheRoot, "Actors"));
        long browse = DirBytes(CachePaths.Metadata);
        long other = DirBytes(CachePaths.Shaders) + DirBytes(CachePaths.Temporary)
            + DirBytes(CachePaths.Models) + DirBytes(Path.Combine(CachePaths.UserDataRoot, "日志"));
        return new StorageBreakdown(
            OfflineVideosBytes: offline,
            VideoCacheBytes: video,
            PostersBytes: posters,
            ArtworkBytes: artwork,
            ActorsBytes: actors,
            BrowseBytes: browse,
            OtherBytes: other,
            DiskAvailableBytes: avail,
            DiskTotalBytes: total,
            DownloadRoot: dlRoot,
            CacheRoot: cacheRoot);
    });

    internal static long DirBytes(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return 0;
            long total = 0;
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
            return total;
        }
        catch { return 0; }
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        const double kb = 1024d, mb = kb * 1024, gb = mb * 1024;
        if (bytes >= gb) return (bytes / gb).ToString(bytes >= 10 * gb ? "0.0" : "0.00") + " GB";
        if (bytes >= mb) return (bytes / mb).ToString(bytes >= 100 * mb ? "0" : "0.0") + " MB";
        if (bytes >= kb) return (bytes / kb).ToString("0") + " KB";
        return bytes + " B";
    }
}
