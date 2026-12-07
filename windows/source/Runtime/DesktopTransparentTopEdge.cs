using System.Runtime.InteropServices;

namespace Yingyu.Update;

// WinUI leaves the uppermost row to the native window when a custom title bar
// is extended. Suppressing the DWM outline alone can expose its opaque GDI row.
internal sealed class DesktopTransparentTopEdge
{
    const int BorderColor = 34;
    const uint DefaultColor = 0xffffffff, NoColor = 0xfffffffe;
    const uint EraseBackground = 0x0014, Paint = 0x000f;
    const uint Destroy = 0x0082, CompositionChanged = 0x031e;
    const nuint SubclassId = 0x59595445;

    readonly Subclass callback;
    nint handle;
    uint previousColor;
    bool extendTopRow, topRowExtended, refreshPending, refreshing;

    internal DesktopTransparentTopEdge() => callback = ProcessMessage;

    internal void Apply(nint window, bool extendTopRow, bool refresh)
    {
        if (window == 0)
        {
            Reset();
            return;
        }
        if (handle == window)
        {
            if (this.extendTopRow == extendTopRow && !refresh && !refreshPending) return;
            this.extendTopRow = extendTopRow;
            RefreshFrame();
            return;
        }

        Reset();
        previousColor = DwmGetWindowAttribute(window, BorderColor, out uint color, sizeof(uint)) == 0
            ? color : DefaultColor;
        // Older Windows versions can reject the border attribute.
        uint none = NoColor;
        if (DwmSetWindowAttribute(window, BorderColor, ref none, sizeof(uint)) < 0) return;
        if (!SetWindowSubclass(window, callback, SubclassId, 0))
        {
            DwmSetWindowAttribute(window, BorderColor, ref previousColor, sizeof(uint));
            return;
        }
        handle = window;
        this.extendTopRow = extendTopRow;
        RefreshFrame(borderAlreadySuppressed: true);
        if (refreshPending) Reset();
    }

    void RefreshFrame(bool borderAlreadySuppressed = false)
    {
        var window = handle;
        if (window == 0 || refreshing) return;
        refreshing = true;
        try
        {
            refreshPending = true;
            uint none = NoColor;
            if (!borderAlreadySuppressed && DwmSetWindowAttribute(window, BorderColor, ref none, sizeof(uint)) < 0) return;
            if (handle != window) return;
            // Suppress the DWM outline in both windowed states. Only a restored
            // window needs the extra physical pixel of client-area transparency.
            if (extendTopRow || topRowExtended)
            {
                var margins = new Margins { Top = extendTopRow ? 1 : 0 };
                if (DwmExtendFrameIntoClientArea(window, ref margins) < 0)
                {
                    if (extendTopRow && !topRowExtended)
                        DwmSetWindowAttribute(window, BorderColor, ref previousColor, sizeof(uint));
                    return;
                }
                if (handle != window) return;
                topRowExtended = extendTopRow;
                if (topRowExtended) ClearTopRow(window);
                else RedrawWindow(window, 0, 0, 0x0405);
            }
            refreshPending = false;
        }
        finally { refreshing = false; }
    }

    internal void Reset()
    {
        var window = handle;
        if (window == 0) return;
        handle = 0;
        RemoveWindowSubclass(window, callback, SubclassId);
        if (IsWindow(window))
        {
            if (topRowExtended)
            {
                var margins = new Margins();
                DwmExtendFrameIntoClientArea(window, ref margins);
            }
            uint color = previousColor;
            DwmSetWindowAttribute(window, BorderColor, ref color, sizeof(uint));
            RedrawWindow(window, 0, 0, 0x0405); // Invalidate, erase and redraw the native frame.
        }
        topRowExtended = refreshPending = false;
    }

    nint ProcessMessage(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == Destroy)
        {
            handle = 0;
            topRowExtended = refreshPending = false;
            RemoveWindowSubclass(window, callback, SubclassId);
        }
        var result = DefSubclassProc(window, message, wParam, lParam);
        if (handle != window) return result;
        if (message == CompositionChanged)
            RefreshFrame();
        else if (topRowExtended && message == EraseBackground)
            ClearTopRow(window, (nint)wParam);
        else if (topRowExtended && message == Paint)
            ClearTopRow(window);
        return result;
    }

    static void ClearTopRow(nint window, nint dc = 0)
    {
        if (!GetClientRect(window, out var row) || row.Right <= 0 || row.Bottom <= 0) return;
        row.Bottom = 1;
        bool ownsDc = dc == 0;
        if (ownsDc) dc = GetDC(window);
        if (dc == 0) return;
        try { FillRect(dc, ref row, GetStockObject(4)); } // BLACK_BRUSH writes zero alpha in the extended frame.
        finally { if (ownsDc) ReleaseDC(window, dc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Margins { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate nint Subclass(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint window, int attribute, out uint value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window, int attribute, ref uint value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(nint window, ref Margins margins);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint window, Subclass proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint window, Subclass proc, nuint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] static extern nint GetDC(nint window);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32.dll")] static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("user32.dll")] static extern bool RedrawWindow(nint window, nint bounds, nint region, uint flags);
    [DllImport("gdi32.dll")] static extern nint GetStockObject(int index);
}
