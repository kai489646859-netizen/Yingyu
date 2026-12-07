using System.IO;

namespace Yingyu.LogCenter;

internal sealed record ExportResult(int Files, string FolderName, string FullPath);

internal static class LogExport
{
    internal static async Task<ExportResult> WriteAsync(string targetFolder, CancellationToken token)
    {
        var sources = new List<(string RelativePath, FileStream Stream, long Length)>();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string folderName = $"映屿-原始日志-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}";
        string staging = Path.Combine(targetFolder, "." + folderName + ".tmp");
        string destination = Path.Combine(targetFolder, folderName);
        var stagedFiles = new List<string>();
        bool staged = false;
        try
        {
            // 1. Active rolling logs (映屿.log ~ 映屿.log.15)
            for (int index = 15; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                string name = index == 0 ? "映屿.log" : $"映屿.log.{index}";
                TryOpenSource(name, Path.Combine(LocalLogTail.DirectoryPath, name), sources);
            }
            // 2. 30-day continuous daily archive & crash snapshots
            foreach (var (relative, fullPath) in DailyLogArchive.Default.ListExportableFiles())
            {
                token.ThrowIfCancellationRequested();
                TryOpenSource(relative, fullPath, sources);
            }
            if (sources.Count == 0) throw new FileNotFoundException("没有可导出的本地日志");

            Directory.CreateDirectory(staging);
            staged = true;
            var buffer = new byte[64 * 1024];
            foreach (var (relative, input, length) in sources)
            {
                token.ThrowIfCancellationRequested();
                // Bound each log to its current length so later appends cannot extend the export.
                long remaining = length;
                string path = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, buffer.Length, FileOptions.Asynchronous);
                stagedFiles.Add(path);
                while (remaining > 0)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("日志在导出时发生截断");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    remaining -= read;
                }
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            staged = false;
            return new(sources.Count, folderName, destination);
        }
        finally
        {
            foreach (var (_, stream, _) in sources) stream.Dispose();
            if (staged)
            {
                foreach (string path in stagedFiles)
                    try { File.Delete(path); } catch { }
                try { Directory.Delete(staging, recursive: true); } catch { }
            }
        }
    }

    static void TryOpenSource(string relative, string fullPath, List<(string RelativePath, FileStream Stream, long Length)> sources)
    {
        try
        {
            var stream = new FileStream(fullPath,
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            try { sources.Add((relative, stream, stream.Length)); }
            catch { stream.Dispose(); throw; }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
