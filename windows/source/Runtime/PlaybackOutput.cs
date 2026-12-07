using System.Globalization;
using System.Runtime.CompilerServices;
using Richasy.MpvKernel.Core;

namespace Yingyu.Update;

public static class PlaybackOutput
{
    static readonly ConditionalWeakTable<object, Counter> Counts = new();
    sealed class Counter { internal int Restarts; }
    internal static void Configure(object session, MpvClient client)
    {
        ColorDiagnostics.Begin(session,client);
        Counts.Remove(session); Counts.Add(session, new Counter());
        // Hardware decode on integrated and discrete GPUs; mpv keeps its normal
        // software decoder fallback if no safe hardware decoder accepts the file.
        if(PlaybackTransport.Set(client,"hwdec","auto-safe")<0)
            PlaybackTransport.Write("Warning","Playback.Output","GPU 优先解码设置未被接受，沿用原内核策略。");
        // Keep pitch-preserving scaletempo2 warm across speed changes to avoid
        // filter-graph reinit clock jumps when toggling 1x <-> 2x/3x/4x.
        if (string.IsNullOrEmpty(PlaybackTransport.Get(client, "options/af")))
            PlaybackTransport.Set(client, "af", "scaletempo2");
        // --no-config disables MPV's default platform cache directory too.
        // An explicit directory restores MPV's own shader cache without enabling
        // arbitrary user configuration/scripts or changing quality settings.
        string path = PlaybackLaunchFeedback.ShaderDirectory(session);
        if (PlaybackTransport.Set(client, "gpu-shader-cache-dir", path) < 0)
            throw new IOException("无法将播放器着色器缓存保存到安装目录，未改用其他磁盘。");

    }
    internal static string SafeValue(string value) => value.Length is > 0 and <= 40
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? value : "unknown";
    internal static void Snapshot(object session, MpvClient client)
    {
        try
        {
            ColorDiagnostics.Capture(session,"playback-restart");
            if (client.IsDisposed || !Counts.TryGetValue(session, out var count)
                || Interlocked.Increment(ref count.Restarts) > 6) return;
            string Read(string name) => SafeValue(PlaybackTransport.Get(client, name));
            string Number(string name) => double.TryParse(PlaybackTransport.Get(client, name), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
                ? value.ToString("0.###", CultureInfo.InvariantCulture) : "unknown";
            PlaybackTelemetry.Emit(
                $"scope=video; event=output-format; vo={Read("current-vo")}; gpuContext={Read("current-gpu-context")}; " +
                $"hwdec={Read("hwdec-current")}; voDrops={Number("frame-drop-count")}; decoderDrops={Number("decoder-frame-drop-count")}; " +
                $"delayed={Number("vo-delayed-frame-count")}; cacheSeconds={Number("demuxer-cache-duration")}; " +
                $"avDiffSeconds={Number("avsync")}");
            PlaybackTelemetry.Emit(
                $"scope=audio; event=output-format; ao={Read("current-ao")}; codec={Read("audio-codec-name")}; " +
                $"track={Number("aid")}; exclusive={Read("audio-exclusive")}; " +
                $"inputFormat={Read("audio-params/format")}; inputRate={Number("audio-params/samplerate")}; inputChannels={Number("audio-params/channel-count")}; " +
                $"outputFormat={Read("audio-out-params/format")}; outputRate={Number("audio-out-params/samplerate")}; outputChannels={Number("audio-out-params/channel-count")}; " +
                $"bufferSeconds={Number("audio-buffer")}; sync={Read("video-sync")}; pitchCorrection={Read("audio-pitch-correction")}");
        }
        catch (Exception error) { PlaybackTransport.Write("Warning", "Playback.Output", "解码输出诊断未完成；异常类型=" + error.GetType().Name); }
    }
}
