using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using Microsoft.UI;
using Microsoft.UI.Windowing;

namespace Yingyu.Update;

public static class WindowedCursor
{
    const int WmActivate = 0x0006;
    const int WmPaint = 0x000F;
    const int WmEraseBkgnd = 0x0014;
    const int WmWindowPosChanging = 0x0046;
    const int WmClose = 0x0010;
    const int WmNcDestroy = 0x0082;
    const int WmCtlColorStatic = 0x0138;
    const int WmMouseWheel = 0x020A;
    const int BlackBrushStock = 4;
    const int ShieldHalfExtentPx = 12;
    const uint GaRoot = 2;
    const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpHideWindow = 0x0080;
    const nuint SubclassId = 0x59594357;
    const nuint ShieldWheelSubclassId = 0x59595748;
    static readonly WindowSubclass Procedure = OnOwnerMessage;
    static readonly WindowSubclass ShieldWheelProcedure = OnShieldMessage;
    static readonly ConcurrentDictionary<nint, object> Watches = new();
    sealed record ShieldWheelTarget(nint OwnerHwnd, WeakReference<object> Overlay, Microsoft.UI.Dispatching.DispatcherQueue? Dispatcher);
    static readonly ConcurrentDictionary<nint, ShieldWheelTarget> ShieldWheelWatches = new();

    public static bool HandleVisibility(object session, bool visible)
    {
        if (Access.Get<object?>(session, "_window") is not { } player
            || Access.Get<object?>(session, "_cursorIdleShield") is not { } shield)
            return false;
        var window = (AppWindow)Access.Call(player, "GetWindow")!;
        var hwnd = Win32Interop.GetWindowFromWindowId(window.Id);
        if (!visible) EnsureShieldWheelWatch(hwnd, shield, session);
        if (visible || window.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            RemoveWatch(hwnd);
            return false; // The original fullscreen/show handler still owns its shield.
        }

        if (!TryGetBounds(hwnd, out _, out _, out _, out _)) return true;
        if (!Watches.ContainsKey(hwnd))
        {
            if (!SetWindowSubclass(hwnd, Procedure, SubclassId, 0)) return true;
            Watches[hwnd] = shield;
        }
        Access.Call(shield, "Show");
        EnsureShieldWheelWatch(hwnd, shield, session);
        if (!Access.Get<bool>(shield, "_isArmed")) RemoveWatch(hwnd);
        return true;
    }

    static void EnsureShieldWheelWatch(nint ownerHwnd, object shield, object session)
    {
        var overlay = Access.Get<object?>(session, "_overlay");
        if (overlay == null) return;
        var dispatcher = Access.Get<Microsoft.UI.Dispatching.DispatcherQueue?>(shield, "_dispatcher");
        nint shieldHwnd = Access.Get<nint>(shield, "_windowHandle");
        if (shieldHwnd != 0)
        {
            AttachShieldWheel(shieldHwnd, ownerHwnd, overlay, dispatcher);
            return;
        }
        // In fullscreen mode the host creates _windowHandle right after HandleVisibility returns false.
        dispatcher?.TryEnqueue(() =>
        {
            nint created = Access.Get<nint>(shield, "_windowHandle");
            if (created != 0) AttachShieldWheel(created, ownerHwnd, overlay, dispatcher);
        });
    }

    static void AttachShieldWheel(nint shieldHwnd, nint ownerHwnd, object overlay, Microsoft.UI.Dispatching.DispatcherQueue? dispatcher)
    {
        var target = new ShieldWheelTarget(ownerHwnd, new WeakReference<object>(overlay), dispatcher);
        if (!ShieldWheelWatches.TryAdd(shieldHwnd, target))
        {
            ShieldWheelWatches[shieldHwnd] = target;
            return;
        }
        if (!SetWindowSubclass(shieldHwnd, ShieldWheelProcedure, ShieldWheelSubclassId, 0))
            ShieldWheelWatches.TryRemove(shieldHwnd, out _);
        else
            InvalidateRect(shieldHwnd, 0, true);
    }

    static void RemoveShieldWheelWatchesForOwner(nint ownerHwnd)
    {
        foreach (var pair in ShieldWheelWatches.ToArray())
        {
            if (pair.Value.OwnerHwnd != ownerHwnd) continue;
            if (ShieldWheelWatches.TryRemove(pair.Key, out _))
                RemoveWindowSubclass(pair.Key, ShieldWheelProcedure, ShieldWheelSubclassId);
        }
    }

    static nint OnShieldMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        // Paint the WS_EX_LAYERED STATIC cursor idle shield pure RGB(0,0,0) (0 nit)
        // instead of default system COLOR_BTNFACE light gray/white. Under Windows HDR,
        // 1/255 alpha of 200-300 nit SDR white lifts the entire PQ black floor by ~1 nit
        // ("gray haze") the instant controls hide.
        if (message == WmEraseBkgnd)
        {
            if (wParam != 0 && GetClientRect(hwnd, out var rect))
                FillRect((nint)wParam, ref rect, GetStockObject(BlackBrushStock));
            return 1;
        }
        if (message == WmPaint)
        {
            var hdc = BeginPaint(hwnd, out var ps);
            if (hdc != 0 && GetClientRect(hwnd, out var rect))
                FillRect(hdc, ref rect, GetStockObject(BlackBrushStock));
            EndPaint(hwnd, ref ps);
            return 0;
        }
        if (message == WmCtlColorStatic)
        {
            return GetStockObject(BlackBrushStock);
        }
        if (message == WmMouseWheel && ShieldWheelWatches.TryGetValue(hwnd, out var target))
        {
            short delta = unchecked((short)((wParam >> 16) & 0xFFFF));
            if (delta != 0 && target.Overlay.TryGetTarget(out var overlay))
            {
                // Keep the cursor shield armed (cursor + progress bar stay hidden)
                // while forwarding volume wheel adjustments to the player UI thread.
                if (target.Dispatcher != null)
                    target.Dispatcher.TryEnqueue(() => PlayerShortcuts.HandleExternalWheel(overlay, delta));
                else
                    PlayerShortcuts.HandleExternalWheel(overlay, delta);
                return 0;
            }
        }
        else if (message == WmNcDestroy && ShieldWheelWatches.TryRemove(hwnd, out _))
        {
            RemoveWindowSubclass(hwnd, ShieldWheelProcedure, ShieldWheelSubclassId);
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    public static bool TryGetBounds(nint hwnd, out int left, out int top, out int right, out int bottom)
    {
        left = top = right = bottom = 0;
        if (hwnd == 0 || !GetClientRect(hwnd, out var client)) return false;
        left = client.Left;
        top = client.Top;
        right = client.Right;
        bottom = client.Bottom;
        var window = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        if (window == null) return false;
        bool fullscreen = window.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        if (!fullscreen)
        {
            if (GetForegroundWindow() != hwnd || !GetCursorPos(out var pointer)
                || GetAncestor(WindowFromPoint(pointer), GaRoot) != hwnd
                || !ScreenToClient(hwnd, ref pointer)) return false;
            var titleBar = window.TitleBar;
            if (titleBar.ExtendsContentIntoTitleBar)
                top += titleBar.Height; // AppWindow and HWND coordinates are physical pixels.
            if (pointer.X < left || pointer.X >= right || pointer.Y < top || pointer.Y >= bottom)
                return false;
            // Anchor the 0-nit pure-black shield to a tiny 24x24 patch around the idle cursor
            // so 99.99% of the HDR video viewport remains completely uncovered by any GDI layered HWND.
            left = Math.Max(left, pointer.X - ShieldHalfExtentPx);
            top = Math.Max(top, pointer.Y - ShieldHalfExtentPx);
            right = Math.Min(right, pointer.X + ShieldHalfExtentPx);
            bottom = Math.Min(bottom, pointer.Y + ShieldHalfExtentPx);
            return right > left && bottom > top;
        }
        if (GetCursorPos(out var fsPointer) && ScreenToClient(hwnd, ref fsPointer)
            && fsPointer.X >= left && fsPointer.X < right && fsPointer.Y >= top && fsPointer.Y < bottom)
        {
            left = Math.Max(left, fsPointer.X - ShieldHalfExtentPx);
            top = Math.Max(top, fsPointer.Y - ShieldHalfExtentPx);
            right = Math.Min(right, fsPointer.X + ShieldHalfExtentPx);
            bottom = Math.Min(bottom, fsPointer.Y + ShieldHalfExtentPx);
        }
        return right > left && bottom > top;
    }

    static object? RemoveWatch(nint hwnd)
    {
        if (!Watches.TryRemove(hwnd, out var shield)) return null;
        RemoveWindowSubclass(hwnd, Procedure, SubclassId);
        return shield;
    }

    public static void Unwatch(nint hwnd)
    {
        RemoveWatch(hwnd);
        RemoveShieldWheelWatchesForOwner(hwnd);
    }

    static nint OnOwnerMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        bool deactivate = message == WmActivate && (wParam & 0xffff) == 0;
        bool moveOrHide = false;
        if (message == WmWindowPosChanging && lParam != 0)
        {
            uint flags = Marshal.PtrToStructure<WindowPos>(lParam).Flags;
            moveOrHide = (flags & (SwpNoSize | SwpNoMove)) != (SwpNoSize | SwpNoMove)
                || (flags & SwpHideWindow) != 0;
        }
        bool closing = message is WmClose or WmNcDestroy;
        if ((deactivate || moveOrHide || closing)
            && RemoveWatch(hwnd) is { } shield)
        {
            try
            {
                if (Access.Get<bool>(shield, "_isArmed")) Access.Call(shield, "HideCore", !closing);
            }
            catch (Exception error)
            {
                PlaybackTransport.Write("Warning", "Playback.Cursor", "窗口变化时光标恢复失败：" + error.GetType().Name);
            }
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct WindowPos { public nint Window, InsertAfter; public int X, Y, Width, Height; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct PaintStruct { public nint Hdc; public int Erase; public Rect Paint; public int Restore; public int IncUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[]? Reserved; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate nint WindowSubclass(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern nint BeginPaint(nint hwnd, out PaintStruct lpPaint);
    [DllImport("user32.dll")] static extern bool EndPaint(nint hwnd, ref PaintStruct lpPaint);
    [DllImport("user32.dll")] static extern int FillRect(nint hdc, ref Rect lprc, nint hbr);
    [DllImport("user32.dll")] static extern bool InvalidateRect(nint hwnd, nint lpRect, bool bErase);
    [DllImport("gdi32.dll")] static extern nint GetStockObject(int i);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, WindowSubclass callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclass callback, nuint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
}
