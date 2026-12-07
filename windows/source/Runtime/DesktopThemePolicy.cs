using System.Text.Json;

namespace Yingyu.Update;

// Desktop preferences; HdrExperimental is captured at the next media load.
public sealed record DesktopThemeOptions
{
    public int Mode { get; init; } = 2; // 0 system, 1 light, 2 dark
    public int Preset { get; init; }
    public int Accent { get; init; } = 5;
    public int Density { get; init; } = 1; // Legacy field retained; always comfortable.
    public int Corners { get; init; } // soft, crisp, square
    public bool ReducedMotion { get; init; }
    public bool CinemaMode { get; init; } = true;
    public bool HdrExperimental { get; init; } // Missing in older settings => false (SDR).
    public bool HdrAutoSwitchWindows { get; init; }
    public int SdrToHdrMode { get; init; } // 0 off (default), 1 gentle (~450 nit), 2 standard (~600 nit)
    public string OfflineDownloadDirectory { get; init; } = ""; // Optional custom PC offline download root
    public bool CompatibilityRenderer { get; init; }
    public VideoRendererMode? RendererMode { get; init; }
    internal VideoRendererMode EffectiveRenderer => RendererMode ??
        (CompatibilityRenderer ? VideoRendererMode.D3D11Compatibility : VideoRendererMode.Automatic);
    public int AudioOutputMode { get; init; }
    public int VideoQualityPreset { get; init; }
    public bool CustomShadersEnabled { get; init; }
    public string[] ShaderFiles { get; init; } = [];
    public string QualityMpvOptions { get; init; } = "";
    public bool QualityAutoReduce { get; init; }
    public bool VideoClickPause { get; init; } = true;
    public int SeekStepSeconds { get; init; } = 10;
    public bool KeyboardVolumeKeys { get; init; } = true;
    public bool RightHoldBoost { get; init; } = true;
    public int PauseKey { get; init; } = 32;
    public int FullScreenKey { get; init; } = 70;
    public int MuteKey { get; init; } = 77;
    public int VolumeUpKey { get; init; } = 38;
    public int VolumeDownKey { get; init; } = 40;
    public bool PlayerRightClickMenu { get; init; } = true;
    public bool SearchHistoryEnabled { get; init; } = true;
    public bool PictureInPictureEnabled { get; init; } = true;
    public double DefaultPlaybackSpeed { get; init; } = 1.0;
    public int SubtitleOpacityPercent { get; init; } = 100;
    public int SubtitleColorPreset { get; init; } // 0 pure white, 1 soft white (85%), 2 calm gray (70%), 3 warm yellow
    public int SubtitleHdrPeak { get; init; } // 0 auto, 150, 203, 300 nit
    public bool AutoSkipIntroCredits { get; init; } = true; // default auto, optional manual-only
    public int AudioBalanceMode { get; init; } // 0 original, 1 gentle, 2 standard, 3 night
    public int ShortcutVersion { get; init; }
    public int CustomShortcutMask { get; init; }
    public static readonly double[] SpeedChoices = [0.5, 1.0, 1.5, 2.0, 3.0, 4.0];
    public static readonly int[] SubtitleOpacityChoices = [100, 85, 70, 55, 40];
    public static readonly int[] SubtitleHdrPeakChoices = [0, 300, 203, 150];
    internal static double NormalizeSpeed(double value)
    {
        if (!double.IsFinite(value)) return 1.0;
        if (SpeedChoices.Any(v => Math.Abs(v - value) < 0.01))
            return SpeedChoices.First(v => Math.Abs(v - value) < 0.01);
        if (value < 0.75) return 0.5;
        if (value <= 1.1) return 1.0;
        if (value <= 1.6) return 1.5;
        if (value <= 2.5) return 2.0;
        if (value <= 3.5) return 3.0;
        return 4.0;
    }
    public DesktopThemeOptions Validate() => ShortcutBinding.Normalize(this with
    {
        Mode = Mode is >= 0 and <= 2 ? Mode : 2,
        Preset = 0, // Unified achromatic cinema palette only.
        Accent = 0, // All colored theme accents removed.
        CinemaMode = true, // Legacy default non-cinema theme removed.
        Density = 1,
        Corners = Corners is >= 0 and <= 2 ? Corners : 0,
        SeekStepSeconds = SeekStepSeconds is 5 or 10 or 30 ? SeekStepSeconds : 10,
        RendererMode = Enum.IsDefined(EffectiveRenderer) ? EffectiveRenderer : VideoRendererMode.Automatic,
        VideoQualityPreset = VideoQuality.NormalizePreset(VideoQualityPreset),
        AudioOutputMode = AudioOutputMode is >=0 and <=2 ? AudioOutputMode : 0,
        DefaultPlaybackSpeed = NormalizeSpeed(DefaultPlaybackSpeed),
        SubtitleOpacityPercent = SubtitleOpacityChoices.Contains(SubtitleOpacityPercent) ? SubtitleOpacityPercent : 100,
        SubtitleColorPreset = SubtitleColorPreset is >= 0 and <= 3 ? SubtitleColorPreset : 0,
        SubtitleHdrPeak = SubtitleHdrPeakChoices.Contains(SubtitleHdrPeak) ? SubtitleHdrPeak : 0,
        SdrToHdrMode = SdrToHdrMode is >= 0 and <= 2 ? SdrToHdrMode : 0,
        AudioBalanceMode = AudioBalanceMode is >= 0 and <= 3 ? AudioBalanceMode : 0,
        ShaderFiles = VideoQuality.NormalizeShaders(ShaderFiles),
        QualityMpvOptions = QualityConfiguration.Sanitize(QualityMpvOptions),
    });
    public double Radius => Corners switch { 1 => 8, 2 => 0, _ => 16 };
    public double PosterWidth => 182;
}

public readonly record struct DesktopThemeGrid(double ItemWidth, double ItemHeight, double CardWidth, double ArtworkHeight, int Columns)
{
    public static DesktopThemeGrid Resolve(DesktopThemeOptions options, double availableWidth, double rasterizationScale)
    {
        double preferred = options.Validate().PosterWidth;
        double width = double.IsFinite(availableWidth) && availableWidth > 0 ? Math.Min(availableWidth, 32768) : preferred + 8;
        // Reserve a fixed 16 DIP row safety margin (instead of 6 DIP/column) while keeping
        // the original 8 DIP card slot spacing so ItemsWrapGrid never wraps the rightmost
        // poster onto row 2 and aligns cleanly beside the alphabet rail at every width/DPI.
        double usable = Math.Max(preferred + 8, width - 16);
        int columns = Math.Max(1, (int)Math.Floor(usable / (preferred + 8)));
        double scale = double.IsFinite(rasterizationScale) ? Math.Clamp(rasterizationScale, 1, 8) : 1;
        double item = Math.Max(1, Math.Floor((usable / columns - 0.5) * scale) / scale);
        double card = Math.Max(1, item - 8), artwork = card * 1.5;
        return new(item, artwork + 78, card, artwork, columns);
    }
}

public readonly record struct DesktopThemePalette(uint Background, uint Surface, uint Sidebar,
    uint Text, uint Secondary, uint Outline, uint Accent, uint Selection, uint Hover)
{
    public static DesktopThemePalette Resolve(DesktopThemeOptions raw, bool dark)
    {
        _ = raw.Validate();
        // Pure achromatic cinema obsidian-carbon palette (matching #1D2124/#202528 reference):
        // rich deep carbon black in Dark mode (never washed-out grey), crisp frost in Light mode,
        // and zero colored theme accents anywhere.
        uint cinemaAccent = dark ? 0xFFFFFFFF : 0xFF1C2024;
        return new DesktopThemePalette(
            Background: dark ? 0xFF1D2124 : 0xFFF9FAFC,
            Surface: dark ? 0xFF24292D : 0xFFFFFFFF,
            Sidebar: dark ? 0xFF181B1E : 0xFFF0F2F6,
            Text: dark ? 0xFFF5F7F9 : 0xFF161A1E,
            Secondary: dark ? 0xFF9EA6AE : 0xFF5A626A,
            Outline: dark ? 0xFF343A40 : 0xFFDCE0E7,
            Accent: cinemaAccent,
            Selection: dark ? 0xFF30363C : 0xFFE5E8EE,
            Hover: dark ? 0xFF282D32 : 0xFFEDF0F5
        );
    }
}

public static class DesktopThemeStore
{
    public static DesktopThemeOptions Load(string path)
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: <= 65536 })
                return (JsonSerializer.Deserialize<DesktopThemeOptions>(File.ReadAllText(path)) ?? new()).Validate();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }
    // Publish preferences only after the complete file has been written. A failed
    // save leaves the previous on-disk preferences and the active UI unchanged.
    public static void Save(string path, DesktopThemeOptions value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value.Validate()));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
