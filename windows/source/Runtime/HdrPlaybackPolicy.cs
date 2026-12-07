using System.Globalization;

namespace Yingyu.Update;

internal enum HdrMedia { Unknown, Sdr, Hdr, Hdr10Plus, Hlg, DolbyVision }
internal enum HdrOutput { Sdr, Hdr10, Hdr10WithDynamicMetadata, ScRgb, SdrWithDynamicMetadata, SdrWithHighlightMapping, SdrToHdr }

internal static class HdrPlaybackPolicy
{
    // This renderer's RGB swap chain cannot preserve HLG directly. A disc
    // conversion may start at HDR10 by policy. Ordinary HLG can only descend.
    internal static bool CanRenderHdr(HdrMedia media, bool preferBase, bool sdrToHdr = false) =>
        media is HdrMedia.Hdr or HdrMedia.Hdr10Plus or HdrMedia.DolbyVision
        || (media == HdrMedia.Hlg && preferBase)
        || (media == HdrMedia.Sdr && sdrToHdr);

    internal static HdrOutput Select(bool requested, HdrMedia media, HdrDisplay display,
        bool fallback, bool baseRejected = false, bool dynamicRejected = false,
        bool preferBase = false, bool scRgbAvailable = false, bool sceneMapperAvailable = true,
        bool manageSdrMapping = false, bool highlightMappingRejected = false,
        int sdrToHdrMode = 0, bool sdrToHdrRejected = false)
    {
        bool mapScenes = (requested || manageSdrMapping) && media == HdrMedia.Hdr10Plus
            && sceneMapperAvailable && !dynamicRejected;
        bool mapHighlights = manageSdrMapping && !highlightMappingRejected && sceneMapperAvailable
            && media is HdrMedia.Hdr or HdrMedia.Hdr10Plus or HdrMedia.Hlg or HdrMedia.DolbyVision;
        var sdr = mapScenes ? HdrOutput.SdrWithDynamicMetadata
            : mapHighlights ? HdrOutput.SdrWithHighlightMapping : HdrOutput.Sdr;
        if (media == HdrMedia.Sdr)
        {
            if (requested && sdrToHdrMode > 0 && !sdrToHdrRejected && sceneMapperAvailable
                && display.HdrActive && !fallback)
                return HdrOutput.SdrToHdr;
            return HdrOutput.Sdr;
        }
        if (!requested || !CanRenderHdr(media,preferBase) || !display.HdrActive || fallback)
            return sdr;
        if (baseRejected) return scRgbAvailable ? HdrOutput.ScRgb : sdr;
        return mapScenes ? HdrOutput.Hdr10WithDynamicMetadata : HdrOutput.Hdr10;
    }

    internal static HdrMedia FromDecoder(string transfer, string matrix, string dvProfile, string sceneAverage)
    {
        if (matrix == "dolbyvision" || int.TryParse(dvProfile, out int profile) && profile is >= 1 and <= 10)
            return HdrMedia.DolbyVision;
        if (transfer is "pq" or "smpte2084")
            return double.TryParse(sceneAverage, NumberStyles.Float, CultureInfo.InvariantCulture, out var luma)
                && double.IsFinite(luma) && luma >= 0 ? HdrMedia.Hdr10Plus : HdrMedia.Hdr;
        if (transfer is "hlg" or "arib-std-b67") return HdrMedia.Hlg;
        return IsSdr(transfer) || transfer is "gamma1.8" or "gamma2.0" or "gamma2.6" or "gamma2.8" or "prophoto" or "st428"
            ? HdrMedia.Sdr : HdrMedia.Unknown;
    }

    internal static bool IsSdr(string transfer)
        => transfer is "srgb" or "bt.1886" or "bt.709" or "gamma2.2" or "gamma2.4";

    internal static bool IsSdr(HdrOutput output)
        => output is HdrOutput.Sdr or HdrOutput.SdrWithDynamicMetadata or HdrOutput.SdrWithHighlightMapping;

    internal static bool ConvertsToSdr(HdrOutput output)
        => output is HdrOutput.SdrWithDynamicMetadata or HdrOutput.SdrWithHighlightMapping;

    internal static bool LiftConvertedSdr(HdrOutput output, HdrMedia media)
        => IsSdr(output) && media is HdrMedia.Hdr or HdrMedia.Hdr10Plus or HdrMedia.Hlg or HdrMedia.DolbyVision;

    internal static bool MapsScenes(HdrOutput output)
        => output is HdrOutput.Hdr10WithDynamicMetadata or HdrOutput.SdrWithDynamicMetadata;

    internal static string TargetPeak(HdrOutput output, HdrDisplay display, int sdrToHdrMode = 0)
    {
        if (IsSdr(output)) return "203";
        if (output == HdrOutput.SdrToHdr)
        {
            int ceiling = sdrToHdrMode == 1 ? 450 : 600;
            if (display is { HdrActive: true, PeakNits: int p } && p is >= 250 and <= 10000)
                return Math.Min(p, ceiling).ToString(CultureInfo.InvariantCulture);
            return ceiling.ToString(CultureInfo.InvariantCulture);
        }
        return display is { HdrActive: true, PeakNits: int peak } && peak is >= 100 and <= 10000
            ? peak.ToString(CultureInfo.InvariantCulture) : "auto";
    }

    // Display-referred SDR uses relative code values. Conflicting HDR peak
    // side data must not reinterpret an otherwise valid SDR transfer.
    internal static bool NeedsSdrLuminanceNormalization(
        HdrMedia media, string transfer, string masteringPeak, string contentPeak)
        => media == HdrMedia.Sdr && transfer != "st428"
            && (OutsideSdrPeak(masteringPeak) || OutsideSdrPeak(contentPeak));

    static bool OutsideSdrPeak(string peak)
        => double.TryParse(peak, NumberStyles.Float, CultureInfo.InvariantCulture, out double nits)
            && double.IsFinite(nits) && nits > 203;

    internal static bool IsUnusableHdrPeak(HdrOutput output,string peak)
        => !IsSdr(output) && double.TryParse(peak,NumberStyles.Float,CultureInfo.InvariantCulture,out var nits)
            && nits is > 0 and < 100;

    internal static bool ConfirmsSdr(string transfer, string primaries)
        => IsSdr(transfer) && primaries == "bt.709";

    internal static bool Confirms(HdrOutput output, string transfer, string primaries)
        => output switch
        {
            HdrOutput.Sdr or HdrOutput.SdrWithDynamicMetadata or HdrOutput.SdrWithHighlightMapping => ConfirmsSdr(transfer,primaries),
            HdrOutput.ScRgb => transfer == "scrgb" && primaries == "bt.709",
            _ => (transfer is "pq" or "smpte2084") && primaries == "bt.2020",
        };

    internal static (string Key, string Value)[] Colors(HdrOutput output, bool useSdrIcc = false,
        bool dolby = false, HdrDisplay display = default, bool liftConvertedSdr = false, int sdrToHdrMode = 0)
    {
        bool hdr = !IsSdr(output);
        bool scRgb = output == HdrOutput.ScRgb;
        bool sdrToHdr = output == HdrOutput.SdrToHdr;
        bool mapScenes = MapsScenes(output);
        return [
            ("target-prim", hdr && !scRgb ? "bt.2020" : "bt.709"),
            ("target-trc", scRgb ? "scrgb" : hdr ? "pq" : "srgb"),
            ("target-peak", TargetPeak(output, display, sdrToHdrMode)),
            // Avoid double-mapping SDR (including transcoded SDR) when Windows HDR desktop is active.
            ("target-colorspace-hint", (!hdr && display.HdrActive) ? "no" : "yes"),
            ("target-colorspace-hint-mode", "target"),
            // Apply libplacebo BT.2446a inverse tone mapping strictly when confirmed SDR -> HDR is active.
            ("inverse-tone-mapping", sdrToHdr ? "yes" : "no"),
            // Apply the scene metadata while rendering to the display target.
            // Re-estimating the peak here would substitute measured scene data.
            ("tone-mapping", mapScenes ? "st2094-40"
                : (output == HdrOutput.SdrWithHighlightMapping || sdrToHdr) ? "bt.2446a" : "bt.2390"),
            ("hdr-compute-peak", (mapScenes || sdrToHdr) ? "no" : "yes"),
            ("hdr-contrast-recovery", "0.0"),
            // Keep neutral gamma=0 so HDR->SDR tone-mapping and SDR->HDR ITM preserve true black floor
            // without washing out HLG, 1080p Blu-ray blacks, or low-peak HDR/transcoded content.
            ("gamma", "0"),
            // For Dolby conversion, compress out-of-gamut colours at constant
            // luminance without the perceptual mapper's optional hue shift.
            ("gamut-mapping-mode", dolby ? "desaturate" : "perceptual"),
            // Use a display-specific profile on an SDR desktop. Auto ICC
            // otherwise applies the generic sRGB fallback, reducing the
            // reference renderer's shadow and midtone levels.
            ("icc-profile-auto", !hdr && useSdrIcc ? "yes" : "no"),
        ];
    }
    // Write file-local settings as a unit and verify what mpv actually kept.
    internal static bool TryApply(HdrOutput output, Func<string,string> read,
        Func<string,string,bool> write, Func<string,string,bool> matches,
        bool useSdrIcc = false, bool dolby = false, bool manageToneMapping = true, HdrDisplay display = default,
        bool liftConvertedSdr = false, int sdrToHdrMode = 0)
    {
        var previous = new List<(string Key, string Value)>();
        foreach (var (key, value) in Colors(output, useSdrIcc, dolby, display, liftConvertedSdr, sdrToHdrMode))
        {
            if (!manageToneMapping && key == "tone-mapping") continue;
            var before = read(key);
            if (matches(before, value)) continue;
            if (before.Length > 0)
            {
                previous.Add((key, before));
                if (write(key, value) && matches(read(key), value)) continue;
            }
            for (int i = previous.Count - 1; i >= 0; i--)
                write(previous[i].Key, previous[i].Value);
            return false;
        }
        return true;
    }
}
