using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Graphics;
using Richasy.MpvKernel.Core;

namespace Yingyu.Update;

public static class PlayerPresentation
{
    static readonly object RestartLock = new();
    static string? restartItemId;
    static long restartExpiresAt;

    internal static void RequestStartFromBeginning(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        lock (RestartLock)
        {
            restartItemId = itemId;
            restartExpiresAt = Environment.TickCount64 + 15000;
        }
    }

    internal static bool ConsumeStartFromBeginning(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return false;
        lock (RestartLock)
        {
            if (restartItemId is not null && Environment.TickCount64 <= restartExpiresAt
                && string.Equals(restartItemId, itemId, StringComparison.OrdinalIgnoreCase))
            {
                restartItemId = null;
                return true;
            }
            if (Environment.TickCount64 > restartExpiresAt) restartItemId = null;
            return false;
        }
    }

    // Both presenters use actual HWND client pixels. Do not mix outer-window
    // dimensions with client dimensions or convert physical pixels through XAML DPI.
    public static void UpdateWindow(object window)
    {
        ColorDiagnostics.WindowChanged(window);
        var handle = (IntPtr)window.GetType().GetProperty("Handle")!.GetValue(window)!;
        if (handle == IntPtr.Zero || !GetClientRect(handle, out var rect)) return;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return;
        var source = Access.Get<DesktopWindowXamlSource>(window, "_xamlSource");
        // MoveAndResize also notifies the native child hierarchy. Media, decoder,
        // current time, pause state and network/cache ownership are never replaced.
        source.SiteBridge.MoveAndResize(new RectInt32(0, 0, width, height));
    }

    public static void Configure(object session)
    {
        var client = Access.Get<MpvClient?>(session, "_mpvClient");
        if (client == null) return;
        foreach (var (key, value) in new (string, string)[]
        {
            ("keepaspect", "yes"), ("keepaspect-window", "no"),
            ("video-aspect-override", "no"), ("video-aspect-method", "container"),
            ("video-unscaled", "no"), ("panscan", "0"), ("video-zoom", "0"),
            ("video-scale-x", "1"), ("video-scale-y", "1"),
            ("video-pan-x", "0"), ("video-pan-y", "0"),
            ("video-align-x", "0"), ("video-align-y", "0"),
            ("video-crop", "0x0+0+0"), ("monitoraspect", "0"), ("monitorpixelaspect", "1")
        })
            if (PlaybackTransport.Set(client, key, value) < 0)
                PlaybackTransport.Write("Warning", "Playback.Presentation", "显示参数未被接受：" + key);

        var options = DesktopTheme.Options.Validate();
        if (Math.Abs(options.DefaultPlaybackSpeed - 1.0) > 0.01)
        {
            string speedText = options.DefaultPlaybackSpeed.ToString("0.##", CultureInfo.InvariantCulture);
            if (PlaybackTransport.Set(client, "speed", speedText) >= 0)
                PlaybackTransport.Write("Info", "Playback.Speed", "已应用默认播放倍速：" + speedText + "x");
        }
        ApplySubtitleStyle(client, options);
        PlaybackTransport.Write("Info", "Playback.Presentation", "窗口/全屏共用片源显示比例与完整画面适配；切换只调整客户区，不重载媒体。 ");
    }

    internal static void ApplySubtitleStyle(MpvClient client, DesktopThemeOptions raw)
    {
        if (client.IsDisposed) return;
        var opts = raw.Validate();
        byte alpha = (byte)Math.Clamp((int)Math.Round(opts.SubtitleOpacityPercent * 255.0 / 100.0), 64, 255);
        byte borderAlpha = (byte)Math.Clamp((int)Math.Round(alpha * 0.85), 48, 255);
        (byte r, byte g, byte b) = opts.SubtitleColorPreset switch
        {
            1 => ((byte)0xD8, (byte)0xD8, (byte)0xDC), // Soft white 85% (HDR comfortable)
            2 => ((byte)0xB4, (byte)0xB8, (byte)0xC0), // Calm gray 70% (HDR anti-glare)
            3 => ((byte)0xF4, (byte)0xDF, (byte)0x98), // Warm soft yellow
            _ => ((byte)0xFF, (byte)0xFF, (byte)0xFF), // Pure white
        };
        string subColor = $"#{alpha:X2}{r:X2}{g:X2}{b:X2}";
        string borderColor = $"#{borderAlpha:X2}000000";
        PlaybackTransport.Set(client, "sub-color", subColor);
        PlaybackTransport.Set(client, "sub-border-color", borderColor);
        bool overrideAss = opts.SubtitleOpacityPercent < 100 || opts.SubtitleColorPreset != 0;
        PlaybackTransport.Set(client, "sub-ass-override", overrideAss ? "force" : "no");
        if (opts.SubtitleHdrPeak > 0)
        {
            PlaybackTransport.Set(client, "sub-hdr-peak", opts.SubtitleHdrPeak.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            PlaybackTransport.Set(client, "sub-hdr-peak", "auto");
        }
    }

    internal static bool IsFillScreen(MpvClient? client)
    {
        if (client is null || client.IsDisposed) return false;
        return double.TryParse(PlaybackTransport.Get(client, "panscan"), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && v > 0.5;
    }

    internal static bool ToggleFillScreen(MpvClient client)
    {
        if (client.IsDisposed) return false;
        // Strictly preserve source aspect ratio (keepaspect=yes) and only adjust panscan (0 <-> 1)
        // so fill-screen zooms proportionally without stretching or distorting faces.
        bool next = !IsFillScreen(client);
        PlaybackTransport.Set(client, "keepaspect", "yes");
        PlaybackTransport.Set(client, "panscan", next ? "1" : "0");
        return next;
    }

    internal static bool IsPictureInPicture(FrameworkElement overlay)
    {
        if (overlay.XamlRoot?.ContentIslandEnvironment is not { } island) return false;
        return AppWindow.GetFromWindowId(island.AppWindowId)?.Presenter.Kind == AppWindowPresenterKind.CompactOverlay;
    }

    internal static bool TogglePictureInPicture(FrameworkElement overlay)
    {
        if (!DesktopTheme.Options.PictureInPictureEnabled) return false;
        if (overlay.XamlRoot?.ContentIslandEnvironment is not { } island) return false;
        var appWindow = AppWindow.GetFromWindowId(island.AppWindowId);
        if (appWindow is null) return false;
        bool next = appWindow.Presenter.Kind != AppWindowPresenterKind.CompactOverlay;
        if (next)
        {
            var compact = CompactOverlayPresenter.Create();
            compact.InitialSize = CompactOverlaySize.Medium;
            appWindow.SetPresenter(compact);
        }
        else
        {
            appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        }
        return next;
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window, out Rect rect);
}
