using System.Globalization;
using System.Runtime.CompilerServices;
using Richasy.MpvKernel.Core;

namespace Yingyu.Update;

internal static class PlaybackSpeedPolicy
{
    static readonly ConditionalWeakTable<MpvClient, TierState> Tiers = new();

    sealed class TierState
    {
        internal int Tier = 1;
        internal readonly Dictionary<string, string> Saved = new(StringComparer.Ordinal);
    }

    internal static readonly double[] UnifiedSpeeds = [0.5, 1.0, 1.5, 2.0, 3.0, 4.0];

    /// Maps any speed to anti-drop optimization tier (1, 2, 3, or 4).
    /// Intermediate speeds round up (e.g. 1.5x -> tier 2).
    internal static int OptimizationTier(double speed)
    {
        if (!double.IsFinite(speed) || speed <= 1.0) return 1;
        if (speed <= 2.0) return 2;
        if (speed <= 3.0) return 3;
        return 4;
    }

    internal static void ResetTier(MpvClient client)
    {
        if (Tiers.TryGetValue(client, out var state))
        {
            state.Tier = 1;
            state.Saved.Clear();
        }
    }

    internal static void ApplyTier(MpvClient client, double speed)
    {
        if (client.IsDisposed) return;
        int tier = OptimizationTier(speed);
        var state = Tiers.GetOrCreateValue(client);
        if (state.Tier == tier) return;

        (string Key, string? Target)[] desired =
        [
            ("hdr-compute-peak", tier >= 2 ? "no" : null),
            ("framedrop", tier >= 3 ? "decoder+vo" : null),
            ("dither", tier >= 4 ? "no" : null),
            ("correct-downscaling", tier >= 4 ? "no" : null),
        ];

        foreach (var (key, target) in desired)
        {
            try
            {
                if (target != null)
                {
                    if (!state.Saved.ContainsKey(key))
                    {
                        string current = PlaybackTransport.Get(client, "options/" + key);
                        if (!string.IsNullOrEmpty(current))
                            state.Saved[key] = current;
                    }
                    PlaybackTransport.Set(client, "file-local-options/" + key, target);
                }
                else if (state.Saved.Remove(key, out string? original) && !string.IsNullOrEmpty(original))
                {
                    PlaybackTransport.Set(client, "file-local-options/" + key, original);
                }
            }
            catch { }
        }
        state.Tier = tier;
    }

    internal static double WaitSeconds(double original, double speed)
    {
        if (!double.IsFinite(original) || original < 0 || !double.IsFinite(speed) || speed <= 1) return original;
        // Twelve media seconds provide four seconds of actual playback at 3x/4x.
        // Initial/resume/seek still request one media second; only ordinary
        // rebuffer recovery grows, without forcing a pause on a speed change.
        return speed >= 3 && original == 3 ? 12 : original;
    }

    internal static string InitialBlurayWait(List<string> options)
    {
        // Initial speed is already in loadfile's option list. No native polling,
        // seek, extra connection or decode-core change is needed at file start.
        var value = options.LastOrDefault(v => v.StartsWith("speed=", StringComparison.Ordinal));
        double speed = value != null && double.TryParse(value[6..], NumberStyles.Float,
            CultureInfo.InvariantCulture, out double parsed) ? parsed : 1;
        return WaitSeconds(1, speed).ToString("0.###", CultureInfo.InvariantCulture);
    }
}
