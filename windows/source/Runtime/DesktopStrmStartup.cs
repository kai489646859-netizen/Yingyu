using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;

namespace Yingyu.Update;

public static class DesktopStrmStartup
{
    // A shell/SMB check can take tens of seconds when a server-host path is
    // inaccessible from Windows. Keep the existing server route available.
    static readonly SemaphoreSlim RemoteProbe = new(1);

    public static LocalStrmPlaybackPreparation? Resolve(EmbyItem item)
    {
        if (Path.GetExtension(item.Path) is not { } extension ||
            !extension.Equals(".strm", StringComparison.OrdinalIgnoreCase))
            return null;
        var path = item.Path!;
        bool remote = path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);
        if (!remote && Path.IsPathFullyQualified(path))
        {
            try { remote = new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network; }
            catch (Exception error) when (error is ArgumentException or IOException) { remote = true; }
        }
        if (!remote) return LocalStrmPlaybackPreparationPolicy.TryCreate(item);
        if (!RemoteProbe.Wait(0)) return null;
        var work = Task.Run(() =>
        {
            try { return LocalStrmPlaybackPreparationPolicy.TryCreate(item); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
            finally { RemoteProbe.Release(); }
        });
        if (work.Wait(TimeSpan.FromMilliseconds(200))) return work.GetAwaiter().GetResult();
        PlaybackTransport.Write("Info","Playback.Timing","远程 STRM 本地检查超过 200 ms，继续服务器播放路线。");
        return null;
    }
}
