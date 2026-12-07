using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using EmbyDesktop.Core.Models;

namespace Yingyu.Update;

public static class ResourceSourceInfo
{
    internal sealed record Labels(string Resolution, string Range, string Codec, bool Named)
    {
        internal string Title(string fallback)
        {
            var label = string.Join(" · ", new[] { Resolution, Range, Codec }.Where(value => value.Length > 0));
            return label.Length == 0 ? fallback : label;
        }
    }

    static readonly ConditionalWeakTable<MediaSourceInfo, string> DialogLabels = new();
    static readonly Regex NamedPixels = new(@"(?<![0-9])(\d{3,5})\s*[x×]\s*(\d{3,5})(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    static string First(string first, string second) => first.Length == 0 ? second : first;
    static bool VisibleTier(string label) => label is "8K" or "4K" or "2K" or "1080P" or "720P" or "576P" or "540P" or "480P";

    static string Tier(int width, int height)
    {
        var (longSide, shortSide) = (Math.Max(width, height), Math.Min(width, height));
        if ((longSide >= 7600 && longSide <= 8192) || shortSide == 4320) return "8K";
        if (longSide >= 3800 && longSide <= 4096) return "4K";
        if (longSide is 2048 or 2560 || (longSide <= 2560 && shortSide == 1440)) return "2K";
        if (longSide == 1920 || (longSide < 2048 && shortSide == 1080)) return "1080P";
        if (longSide == 1280 || (longSide < 1920 && shortSide == 720)) return "720P";
        return shortSide is 576 or 540 or 480 or 360 ? shortSide + "P" : "";
    }

    static string ResolutionWord(string word) => word switch
    {
        "8k" or "4320p" => "8K",
        "4k" or "2160p" or "uhd" => "4K",
        "2k" or "1440p" => "2K",
        "1k" or "1080p" or "1080i" => "1080P",
        "720p" => "720P",
        "576p" or "540p" or "480p" or "360p" => word.ToUpperInvariant(),
        _ => ""
    };

    static string RangeWord(string word) => word switch
    {
        "dv" or "dovi" or "dvhe" or "dvh1" or "dolbyvision" => "杜比视界",
        "hdr10plus" => "HDR10+",
        "hdr10" => "HDR10",
        "hlg" => "HLG",
        "hdr" => "HDR",
        "sdr" => "SDR",
        _ => ""
    };

    static string CodecWord(string word) => word switch
    {
        "hevc" or "h265" or "x265" or "hev1" or "hvc1" => "HEVC",
        "h264" or "x264" or "avc" or "avc1" => "H264",
        "av1" or "av01" => "AV1",
        "vp9" or "vp09" => "VP9",
        "vp8" => "VP8",
        "vvc" or "h266" or "vvc1" => "VVC",
        _ => ""
    };

    static (string Resolution, string Range, string Codec) Hints(string? label)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > 4096) return ("", "", "");
        string normalized = Regex.Replace(label.ToLowerInvariant(), @"dolby[ ._-]+vision", "dolbyvision");
        normalized = Regex.Replace(normalized, @"hdr10\s*\+", "hdr10plus");
        var tokens = Regex.Split(normalized, @"[^a-z0-9]+");
        var resolutions = tokens.Select(ResolutionWord).Where(value => value.Length > 0).ToHashSet();
        if (resolutions.Count == 0)
            foreach (Match match in NamedPixels.Matches(label))
            {
                var tier = Tier(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
                if (tier.Length > 0) resolutions.Add(tier);
            }
        var ranges = tokens.Select(RangeWord).ToHashSet();
        var range = new[] { "杜比视界", "HDR10+", "HDR10", "HLG", "HDR", "SDR" }.FirstOrDefault(ranges.Contains) ?? "";
        var codecs = tokens.Select(CodecWord).Where(value => value.Length > 0).ToHashSet();
        for (int index = 1; index < tokens.Length; index++)
        {
            string previous = tokens[index - 1];
            if (ResolutionWord(previous).Length == 0 && RangeWord(previous).Length == 0) continue;
            if (tokens[index] is "264" or "265") codecs.Add(tokens[index] == "265" ? "HEVC" : "H264");
        }
        return (resolutions.Count == 1 ? resolutions.Single() : "", range, codecs.Count == 1 ? codecs.Single() : "");
    }

    internal static string? Basename(string? path)
        => path?.Split('?', '#')[0].Split('/', '\\').LastOrDefault();

    internal static MediaStreamInfo? Video(MediaSourceInfo source)
    {
        var videos = (source.MediaStreams ?? []).Where(s => s != null && string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase) && !s.IsExternal).ToArray();
        if (videos.Length == 1) return videos[0];
        var defaults = videos.Where(s => s.IsDefault).ToArray();
        if (defaults.Length == 1) return defaults[0];
        return videos.Length > 0 && videos.All(s => (s.Width, s.Height, s.Codec, s.VideoRange, s.VideoRangeType) == (videos[0].Width, videos[0].Height, videos[0].Codec, videos[0].VideoRange, videos[0].VideoRangeType)) ? videos[0] : null;
    }

    internal static string AudioHint(MediaSourceInfo? source, MediaSourceInfo? supplement = null)
    {
        var streams = (source?.MediaStreams ?? []).Concat(supplement?.MediaStreams ?? [])
            .Where(s => s != null && string.Equals(s.Type, "Audio", StringComparison.OrdinalIgnoreCase) && !s.IsExternal)
            .ToArray();
        if (streams.Length == 0) return "";
        var primary = streams.FirstOrDefault(s => s.IsDefault) ?? streams[0];
        string codec = (primary.Codec ?? "").Trim().ToLowerInvariant();
        string profile = (ReadStringProperty(primary, "DisplayTitle")
            ?? ReadStringProperty(primary, "Title")
            ?? ReadStringProperty(primary, "Profile") ?? "").Trim().ToLowerInvariant();
        if (codec.Contains("truehd") || profile.Contains("atmos"))
            return profile.Contains("atmos") ? "TrueHD Atmos" : "TrueHD";
        if (codec.Contains("dts"))
            return profile.Contains("hd") || profile.Contains("ma") ? "DTS-HD" : "DTS";
        if (codec is "eac3" or "ec-3") return "DD+";
        if (codec == "ac3") return "DD5.1";
        if (codec == "flac") return "FLAC";
        if (codec == "aac") return "AAC";
        return "";
    }

    internal static string FormatTag(MediaSourceInfo? source, MediaSourceInfo? supplement = null)
    {
        string path = (source?.Path ?? supplement?.Path ?? "").ToLowerInvariant();
        string name = (source?.Name ?? supplement?.Name ?? "").ToLowerInvariant();
        string container = (source?.Container ?? supplement?.Container ?? "").Trim().ToLowerInvariant();
        if (path.EndsWith(".iso") || path.EndsWith(".udf") || container is "iso" or "udf") return "蓝光原盘 ISO";
        if (path.Contains("/bdmv") || path.Contains("\\bdmv") || container == "bdmv") return "蓝光原盘";
        if (name.Contains("remux") || path.Contains("remux")) return "REMUX";
        if (name.Contains("web-dl") || name.Contains("webdl")) return "WEB-DL";
        if (container.Length is >= 2 and <= 6 && Regex.IsMatch(container, @"^[a-z0-9]+$")) return container.ToUpperInvariant();
        return "";
    }

    internal static string SizeOrBitrate(MediaSourceInfo? source, MediaSourceInfo? supplement = null)
    {
        long? size = ReadLongProperty(source, "Size") ?? ReadLongProperty(supplement, "Size");
        if (size is > 0)
        {
            double gb = size.Value / (1024d * 1024 * 1024);
            if (gb >= 1.0) return gb.ToString("0.0", CultureInfo.InvariantCulture) + " GB";
            double mb = size.Value / (1024d * 1024);
            if (mb >= 1.0) return mb.ToString("0", CultureInfo.InvariantCulture) + " MB";
        }
        var video = source is null ? null : Video(source);
        var extra = supplement is null ? null : Video(supplement);
        long? bitrate = video?.BitRate ?? extra?.BitRate
            ?? ReadLongProperty(source, "Bitrate") ?? ReadLongProperty(supplement, "Bitrate");
        if (bitrate is > 100_000)
            return (bitrate.Value / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + " Mbps";
        return "";
    }

    static string? ReadStringProperty(object? obj, string propertyName)
        => obj?.GetType().GetProperty(propertyName)?.GetValue(obj) as string;

    static long? ReadLongProperty(object? obj, string propertyName)
    {
        if (obj is null) return null;
        var val = obj.GetType().GetProperty(propertyName)?.GetValue(obj);
        return val switch
        {
            long l when l > 0 => l,
            int i when i > 0 => i,
            _ => null
        };
    }

    static string ServerRange(MediaStreamInfo? video)
    {
        if (video == null) return "";
        string mark = ((video.VideoRangeType ?? "") + " " + (video.VideoRange ?? "")).ToLowerInvariant()
            .Replace(" ", "").Replace("_", "").Replace("-", "");
        if (mark.Contains("dolbyvision") || mark.Contains("dovi") || mark.Contains("dvwith") || mark is "dv" or "dvhe" or "dvh1") return "杜比视界";
        if (mark.Contains("hdr10+") || mark.Contains("hdr10plus")) return "HDR10+";
        if (mark.Contains("hdr10")) return "HDR10";
        if (mark.Contains("hlg")) return "HLG";
        return mark.Contains("hdr") ? "HDR" : "";
    }

    static string ServerCodec(MediaStreamInfo? video)
    {
        var codec = video?.Codec?.Trim().ToLowerInvariant() ?? "";
        return First(CodecWord(codec), codec != "unknown" && Regex.IsMatch(codec, @"^[a-z0-9][a-z0-9_-]{0,19}$")
            ? codec.ToUpperInvariant() : "");
    }

    internal static Labels Describe(MediaSourceInfo? source, MediaSourceInfo? supplement = null, EmbyItem? soleItem = null)
    {
        if (source != null && supplement != null && source.Id != supplement.Id) supplement = null;
        string namedResolution = "", namedRange = "", namedCodec = "";
        foreach (var name in new[] { source?.Name, supplement?.Name, Basename(source?.Path),
            Basename(supplement?.Path), soleItem?.Name, Basename(soleItem?.Path) })
        {
            var hint = Hints(name);
            namedResolution = First(namedResolution, hint.Resolution);
            namedRange = First(namedRange, hint.Range);
            namedCodec = First(namedCodec, hint.Codec);
        }
        var video = source == null ? null : Video(source);
        var extra = supplement == null ? null : Video(supplement);
        // Prefer actual decoded video stream dimensions/codec over filename heuristics.
        var streamResolution = First(Tier(video?.Width ?? 0, video?.Height ?? 0), Tier(extra?.Width ?? 0, extra?.Height ?? 0));
        var resolution = First(streamResolution, namedResolution);
        var streamRange = First(ServerRange(video), ServerRange(extra));
        var range = streamRange == "HDR" && namedRange is "杜比视界" or "HDR10+" or "HDR10" or "HLG"
            ? namedRange
            : First(streamRange, namedRange);
        var codec = First(First(ServerCodec(video), ServerCodec(extra)), namedCodec);
        return new(VisibleTier(resolution) ? resolution : "",
            range,
            codec,
            VisibleTier(namedResolution) || namedRange.Length > 0 || namedCodec.Length > 0);
    }

    internal static int QualityRank(MediaSourceInfo source, MediaSourceInfo? supplement = null)
    {
        var labels = Describe(source, supplement);
        int score = labels.Resolution switch
        {
            "8K" => 500,
            "4K" => 400,
            "2K" => 300,
            "1080P" => 200,
            "720P" => 100,
            _ => 50
        };
        score += labels.Range switch
        {
            "杜比视界" => 50,
            "HDR10+" => 42,
            "HDR10" => 36,
            "HLG" => 30,
            "HDR" => 22,
            _ => 0
        };
        string fmt = FormatTag(source, supplement);
        if (fmt.StartsWith("蓝光原盘", StringComparison.Ordinal)) score += 16;
        else if (fmt == "REMUX") score += 12;
        long? size = ReadLongProperty(source, "Size") ?? ReadLongProperty(supplement, "Size");
        if (size is > 0) score += (int)Math.Min(25, size.Value / (4L * 1024 * 1024 * 1024));
        return score;
    }

    internal static MediaSourceInfo[] SortVersions(IEnumerable<MediaSourceInfo> sources, Func<string, MediaSourceInfo?>? supplementLookup = null)
        => sources
            .OrderByDescending(s => QualityRank(s, supplementLookup?.Invoke(s.Id)))
            .ToArray();

    static readonly JsonSerializerOptions MetadataJson = new() { PropertyNameCaseInsensitive = true };

    internal static MediaSourceInfo[] ReadMetadata(JsonElement json, string item)
    {
        var options = MetadataJson;
        var sources = json.TryGetProperty("MediaSources", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.Deserialize<List<MediaSourceInfo>>(options)?.Where(s => s != null).ToArray() ?? [] : Array.Empty<MediaSourceInfo>();
        if (json.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            var tracks = streams.Deserialize<List<MediaStreamInfo>>(options) ?? [];
            if (sources.Length == 0) sources = [new MediaSourceInfo { Id = item, MediaStreams = tracks }];
            else if (sources.Length == 1)
            {
                var source = sources[0];
                if (source.MediaStreams is { Count: 0 }) source.MediaStreams.AddRange(tracks);
                else if (source.MediaStreams == null)
                    sources[0] = new MediaSourceInfo { Id = source.Id, Name = source.Name, Path = source.Path, Container = source.Container, MediaStreams = tracks };
            }
        }
        return sources;
    }

    internal static string CinemaRange(IEnumerable<MediaSourceInfo> sources, EmbyItem item, string? preferredSource)
    {
        string Range(MediaSourceInfo? source, EmbyItem? soleItem = null)
        {
            var video = source == null ? null : Video(source);
            string declared = ServerRange(video);
            var rangeType = RangeWord(video?.VideoRangeType?.Trim().ToLowerInvariant() ?? "");
            var range = RangeWord(video?.VideoRange?.Trim().ToLowerInvariant() ?? "");
            if (rangeType == "杜比视界" || range == "杜比视界") return "杜比视界";
            if (declared.Length == 0 && (rangeType == "SDR" || range == "SDR")) return "SDR";
            string hint = Describe(source, soleItem: soleItem).Range;
            if (declared.Length == 0) return hint;
            if (declared == "HDR" && hint is "HDR10" or "HDR10+" or "HLG" or "杜比视界") return hint;
            return declared;
        }

        var available = sources.DistinctBy(source => source.Id, StringComparer.Ordinal).ToArray();
        if (preferredSource != null)
            return available.FirstOrDefault(source => source.Id == preferredSource) is { } preferred
                ? Range(preferred, available.Length == 1 ? item : null) : "";
        if (available.Length <= 1) return Range(available.FirstOrDefault(), item);
        var formats = available.Select(source => Range(source)).Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (formats.Length == 0) return $"{available.Length} 个版本";
        if (formats.Length == 1) return formats[0];
        var best = new[] { "杜比视界", "HDR10+", "HDR10", "HLG", "HDR", "SDR" }.FirstOrDefault(formats.Contains) ?? formats[0];
        return formats.Length == 2 ? string.Join(" / ", formats) : $"{best} · {available.Length}版";
    }

    internal static MediaSourceInfo DialogSource(MediaSourceInfo source, MediaSourceInfo? supplement, int index, bool selected = false)
    {
        var choice = new MediaSourceInfo { Id = source.Id };
        var spec = Describe(source, supplement).Title("");
        var fmt = FormatTag(source, supplement);
        var size = SizeOrBitrate(source, supplement);
        var audio = AudioHint(source, supplement);
        var parts = new List<string>(5);
        if (spec.Length > 0) parts.Add(spec);
        if (fmt.Length > 0) parts.Add(fmt);
        if (size.Length > 0) parts.Add(size);
        if (audio.Length > 0) parts.Add(audio);

        // Append trimmed edition/source name so two identically-spec'd encodes remain distinguishable.
        string rawName = (source.Name ?? supplement?.Name ?? Basename(source.Path) ?? "").Trim();
        if (rawName.Length > 0)
        {
            if (rawName.Length > 42) rawName = rawName[..42] + "…";
            parts.Add(rawName);
        }
        string prefix = selected ? "✓ " : "";
        string label = parts.Count == 0 ? $"版本 {index}" : string.Join(" · ", parts);
        DialogLabels.Add(choice, $"{prefix}{index}. {label}");
        return choice;
    }

    public static string VersionLabel(MediaSourceInfo source)
        => DialogLabels.TryGetValue(source, out var label) ? label : Describe(source).Title("原始资源");
}
