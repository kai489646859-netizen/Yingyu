using System.Runtime.InteropServices;

namespace Yingyu.Update;

public enum VideoRendererMode { Automatic, GpuNext, D3D11Compatibility }
internal enum VideoRendererRoute { GpuNext, D3D11Compatibility, Software }

internal static class WindowsVideoRenderer
{
    internal static readonly string[] Labels = ["自动（默认）", "GPU-Next", "D3D11 兼容模式"];
    static readonly Lazy<Hardware> Graphics = new(ProbeGraphics);

    internal static VideoRendererRoute Resolve(VideoRendererMode mode, bool adaptiveHdr)
    {
        if (mode != VideoRendererMode.Automatic || adaptiveHdr)
            return Select(mode, adaptiveHdr, false, default);
        var hardware = Graphics.Value;
        bool portable = GetSystemPowerStatus(out var power) && power.BatteryFlag != 255 &&
            (power.BatteryFlag & 128) == 0;
        return Select(mode, adaptiveHdr, portable, hardware);
    }

    internal static VideoRendererRoute Select(VideoRendererMode mode, bool adaptiveHdr, bool portable, Hardware graphics) =>
        adaptiveHdr || mode == VideoRendererMode.GpuNext ? VideoRendererRoute.GpuNext :
        mode == VideoRendererMode.D3D11Compatibility ? VideoRendererRoute.D3D11Compatibility :
        graphics.Known && graphics.Warp && (!graphics.HasHardware || portable && !graphics.HasDedicated)
            ? VideoRendererRoute.Software : VideoRendererRoute.GpuNext;

    internal readonly record struct Hardware(bool Known, bool HasHardware, bool HasDedicated, bool Warp);

    static Hardware ProbeGraphics()
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(in iid, out var factory) < 0 || factory == 0) return default;
        bool hasHardware = false;
        try
        {
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (uint index = 0; ; index++)
            {
                int result = enumerate(factory, index, out var adapter);
                if (result == unchecked((int)0x887A0002)) break; // DXGI_ERROR_NOT_FOUND
                if (result < 0 || adapter == 0) return default;
                try
                {
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var desc) < 0) return default;
                    if ((desc.Flags & 3) != 0) continue; // remote and software adapters
                    hasHardware = true;
                    // Dedicated memory distinguishes typical discrete adapters from reserved UMA memory.
                    if (desc.DedicatedVideoMemory >= 1024u * 1024 * 1024)
                        return new(true, true, true, false);
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }

        int warp = D3D11CreateDevice(0, 5, 0, 0, 0, 0, 7, out var device, out _, 0);
        if (device != 0) Marshal.Release(device);
        return new(true, hasHardware, false, warp >= 0);
    }

    static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [StructLayout(LayoutKind.Explicit, Size = 312)] // DXGI_ADAPTER_DESC1, Windows x64
    struct AdapterDescription
    {
        [FieldOffset(272)] internal nuint DedicatedVideoMemory;
        [FieldOffset(304)] internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus
    {
        internal byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        internal uint BatteryLifeTime, BatteryFullLifeTime;
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int EnumAdapters1(nint self, uint index, out nint adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetDesc1(nint self, out AdapterDescription description);

    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("dxgi.dll")]
    static extern int CreateDXGIFactory1(in Guid iid, out nint factory);
    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags, nint featureLevels,
        uint featureLevelCount, uint sdkVersion, out nint device, out uint featureLevel, nint immediateContext);
}
