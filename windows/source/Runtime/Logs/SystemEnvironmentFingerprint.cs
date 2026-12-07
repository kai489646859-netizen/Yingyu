using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Yingyu.Update;

namespace Yingyu.LogCenter;

/// Collects read-only, privacy-safe hardware, OS, GPU, display, and preference
/// facts at session start, and formats redacted exception stack traces for crash snapshots.
internal static class SystemEnvironmentFingerprint
{
    static readonly Regex UrlPattern = new(@"\b(?:https?|rtsp|ftp|smb|file)://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex WindowsPathPattern = new(@"\b[A-Za-z]:[\\/][^\r\n<>""']+", RegexOptions.CultureInvariant);
    static readonly Regex UncPathPattern = new(@"\\\\[^\s\\]+\\[^\r\n<>""']+", RegexOptions.CultureInvariant);

    internal static string RedactText(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string value = StructuredLogRedactor.Redact(input);
        value = UrlPattern.Replace(value, "[地址已隐藏]");
        value = WindowsPathPattern.Replace(value, "[路径已隐藏]");
        value = UncPathPattern.Replace(value, "[路径已隐藏]");
        return value;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public int ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DevMode devMode);

    [DllImport("user32.dll")]
    static extern uint GetDpiForSystem();

    internal static string Collect()
    {
        var parts = new List<string>();
        try
        {
            var os = Environment.OSVersion.Version;
            parts.Add($"系统=Windows {os.Major}.{os.Minor}.{os.Build}");
            parts.Add($"架构={RuntimeInformation.ProcessArchitecture}/{Environment.ProcessorCount}核");
        }
        catch { }

        try
        {
            var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref mem) && mem.TotalPhys > 0)
            {
                double totalGiB = mem.TotalPhys / (1024.0 * 1024.0 * 1024.0);
                double availGiB = mem.AvailPhys / (1024.0 * 1024.0 * 1024.0);
                parts.Add($"内存={totalGiB:0.0}GiB(可用{availGiB:0.0}GiB)");
            }
        }
        catch { }

        try
        {
            string gpu = ReadPrimaryGpu();
            if (!string.IsNullOrEmpty(gpu)) parts.Add($"显卡={gpu}");
        }
        catch { }

        try
        {
            var dm = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
            if (EnumDisplaySettings(null, -1, ref dm) && dm.PelsWidth > 0 && dm.PelsHeight > 0)
            {
                uint dpi = 96;
                try { dpi = GetDpiForSystem(); } catch { }
                int scale = dpi > 0 ? (int)Math.Round(dpi * 100.0 / 96.0) : 100;
                parts.Add($"主屏={dm.PelsWidth}x{dm.PelsHeight}@{dm.DisplayFrequency}Hz(DPI {scale}%)");
            }
        }
        catch { }

        try
        {
            var theme = DesktopTheme.Options;
            parts.Add($"配置=主题:{theme.Mode}/渲染:{theme.EffectiveRenderer}/HDR:{(theme.HdrExperimental ? "开" : "关")}/音频:{theme.AudioOutputMode}/倍速:{theme.DefaultPlaybackSpeed:0.##}x/画中画:{(theme.PictureInPictureEnabled ? "开" : "关")}/字幕HDR峰值:{theme.SubtitleHdrPeak}/降动效:{(theme.ReducedMotion ? "开" : "关")}");
        }
        catch { }

        return parts.Count == 0
            ? "环境指纹=未提供"
            : "环境指纹（非敏感）：" + StructuredLogRedactor.Redact(string.Join("；", parts));
    }

    static string ReadPrimaryGpu()
    {
        const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        using var root = Registry.LocalMachine.OpenSubKey(classKey);
        if (root == null) return "";
        var gpus = new List<string>();
        foreach (string sub in new[] { "0000", "0001", "0002" })
        {
            using var key = root.OpenSubKey(sub);
            if (key == null) continue;
            string? desc = key.GetValue("DriverDesc")?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(desc)) continue;
            string? ver = key.GetValue("DriverVersion")?.ToString()?.Trim();
            gpus.Add(string.IsNullOrWhiteSpace(ver) ? desc : $"{desc}({ver})");
        }
        return gpus.Count == 0 ? "" : string.Join(" + ", gpus.Take(2));
    }

    internal static string FormatExceptionDetail(object? exceptionObject)
    {
        if (exceptionObject is not Exception ex)
        {
            return exceptionObject == null
                ? "异常对象=null"
                : $"异常对象={StructuredLogRedactor.Redact(exceptionObject.GetType().FullName ?? "Unknown")}";
        }

        var sb = new StringBuilder();
        Exception? current = ex;
        int depth = 0;
        while (current != null && depth < 3)
        {
            if (depth > 0) sb.AppendLine($"--- 内层异常 #{depth} ---");
            string msg = RedactText(current.Message);
            sb.AppendLine($"类型：{current.GetType().FullName}");
            if (!string.IsNullOrWhiteSpace(msg)) sb.AppendLine($"消息：{msg}");
            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                sb.AppendLine("堆栈（已脱敏，最多 25 帧）：");
                int frames = 0;
                foreach (string rawLine in current.StackTrace.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    sb.Append("  ").AppendLine(RedactText(line));
                    if (++frames >= 25) break;
                }
            }
            current = current.InnerException;
            depth++;
        }
        return sb.ToString().TrimEnd();
    }
}
