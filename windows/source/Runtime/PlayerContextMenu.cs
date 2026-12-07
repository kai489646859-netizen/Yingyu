using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;

namespace Yingyu.Update;

internal static class PlayerContextMenu
{
    static readonly ConditionalWeakTable<object, WeakReference<object>> Sessions = new();

    internal static void Bind(object session)
    {
        if (Access.Get<object?>(session,"_overlay") is { } overlay)
            Sessions.AddOrUpdate(overlay,new(session));
    }

    internal static bool Show(FrameworkElement overlay, Point at)
    {
        if (!DesktopTheme.Options.PlayerRightClickMenu || !overlay.IsLoaded || overlay.XamlRoot is not { } root ||
            !Sessions.TryGetValue(overlay,out var owner) || !owner.TryGetTarget(out var session) ||
            NativeDolby.IsClosing(session) || Access.Get<bool>(overlay,"_desktopDialogOpen") ||
            Access.Get<Border>(overlay,"EpisodeDrawer").Visibility == Visibility.Visible) return false;

        var visible = PlayerHover.ActiveFlyouts(overlay);
        foreach (var previous in visible.OfType<Popup>().Where(p=>p.Name=="PlayerContextPopup").ToArray())
            previous.IsOpen=false;
        if (PlayerHover.ActiveFlyouts(overlay).Count != 0) return false;

        var transform=overlay.TransformToVisual(root.Content);
        var anchor=transform.TransformPoint(at);
        var video=transform.TransformBounds(new Rect(0,0,overlay.ActualWidth,overlay.ActualHeight));
        var windowId=root.ContentIslandEnvironment.AppWindowId;
        var client=Microsoft.UI.Win32Interop.GetWindowFromWindowId(windowId);
        var playbackWindow=WindowsHdrDisplay.Window(session);
        if (ScreenBounds(video,client,playbackWindow==0?client:playbackWindow,root.RasterizationScale)
            is not { Width: >=48, Height: >=38 } bounds) return false;

        var popup=new Popup
        {
            Name="PlayerContextPopup", XamlRoot=root, IsLightDismissEnabled=true,
            LightDismissOverlayMode=LightDismissOverlayMode.Off
        };
        var panel=Build(session,()=>popup.IsOpen=false,out var layout);
        popup.Child=panel;
        void Position()
        {
            panel.Width=Math.Min(DesktopTheme.Options.CinemaMode?312:248,bounds.Width);
            panel.MaxHeight=bounds.Height;
            panel.Measure(new Size(panel.Width,bounds.Height));
            var position=Place(bounds,anchor,panel.DesiredSize);
            popup.HorizontalOffset=position.X;
            popup.VerticalOffset=position.Y;
        }
        layout(Position);
        Position();

        AppWindow? window=AppWindow.GetFromWindowId(windowId);
        void WindowChanged(AppWindow _,AppWindowChangedEventArgs args)
        {
            if (args.DidPositionChange || args.DidSizeChange) popup.IsOpen=false;
        }
        void RootChanged(XamlRoot _,XamlRootChangedEventArgs args) => popup.IsOpen=false;
        void OverlayUnloaded(object _,RoutedEventArgs args) => popup.IsOpen=false;
        popup.Closed+=(_,_) =>
        {
            if (window is not null) window.Changed-=WindowChanged;
            root.Changed-=RootChanged;
            overlay.Unloaded-=OverlayUnloaded;
            visible.Remove(popup);
        };
        PlayerDesktopStyle.CancelClick(overlay);
        popup.IsOpen=true;
        visible.Add(popup);
        if (window is not null) window.Changed+=WindowChanged;
        root.Changed+=RootChanged;
        overlay.Unloaded+=OverlayUnloaded;
        return true;
    }

    internal static Rect Place(Rect bounds, Point anchor, Size desired)
    {
        double width=Math.Min(bounds.Width,desired.Width), height=Math.Min(bounds.Height,desired.Height);
        double x=anchor.X+width<=bounds.Right?anchor.X:anchor.X-width;
        double y=anchor.Y+height<=bounds.Bottom?anchor.Y:anchor.Y-height;
        return new Rect(Math.Clamp(x,bounds.Left,bounds.Right-width),
            Math.Clamp(y,bounds.Top,bounds.Bottom-height),width,height);
    }

    static Rect? ScreenBounds(Rect video, nint client, nint playbackWindow, double scale)
    {
        var monitor=MonitorFromWindow(playbackWindow,2);
        var info=new MonitorInfo { Size=(uint)Marshal.SizeOf<MonitorInfo>() };
        var origin=new NativePoint();
        if (monitor==0 || !(scale>0) || !GetMonitorInfo(monitor,ref info) || !ClientToScreen(client,ref origin))
            return null;
        return WithinMonitor(video,new Rect(info.Monitor.Left,info.Monitor.Top,
            info.Monitor.Right-info.Monitor.Left,info.Monitor.Bottom-info.Monitor.Top),new Point(origin.X,origin.Y),scale);
    }

    internal static Rect WithinMonitor(Rect video,Rect monitor,Point clientOrigin,double scale)
    {
        double left=Math.Max(video.Left,(monitor.Left-clientOrigin.X)/scale);
        double top=Math.Max(video.Top,(monitor.Top-clientOrigin.Y)/scale);
        double right=Math.Min(video.Right,(monitor.Right-clientOrigin.X)/scale);
        double bottom=Math.Min(video.Bottom,(monitor.Bottom-clientOrigin.Y)/scale);
        return new Rect(left,top,Math.Max(0,right-left),Math.Max(0,bottom-top));
    }

    internal static Border Build(object session, Action close, out Action<Action> place)
    {
        var generation=Access.Get<int>(session,"_mediaGeneration");
        var options=DesktopTheme.Options;
        bool cinema=options.CinemaMode;
        var colors=DesktopThemePalette.Resolve(options,true);
        var body=new StackPanel { Spacing=cinema?4:2 };
        var panel=new Border
        {
            Name="PlayerContextPanel", RequestedTheme=ElementTheme.Dark, CornerRadius=new(cinema?22:14),
            Background=DesktopVisuals.Brush(colors.Surface), BorderBrush=DesktopVisuals.Brush(colors.Outline),
            BorderThickness=new(1), Padding=new(cinema?10:6),
            Child=new ScrollViewer
            {
                Content=body, HorizontalScrollMode=ScrollMode.Disabled,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto
            }
        };
        Action reposition=()=>{};
        place=action=>reposition=action;
        Button Row(string name,string text,Action action)
        {
            var button=new Button
            {
                Name=name, HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Left, Background=DesktopVisuals.Brush(0),
                BorderThickness=new(0), MinHeight=cinema?44:34, CornerRadius=new(cinema?13:8),
                Content=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap }
            };
            button.Click+=(_,_)=>action();
            body.Children.Add(button);
            return button;
        }

        void Home()
        {
            body.Children.Clear();
            Row("ContextMediaInfo","显示／隐藏影视信息",()=>{close();PlayerMediaInfo.Toggle(session);});
            var screenshot=Row("ContextScreenshot","截取当前画面",async ()=>
            {
                close();
                await PlayerScreenshot.Save(session,generation);
            });
            screenshot.IsEnabled=PlayerScreenshot.Available(session);
            var (preset,hdr)=DolbyHdrFallback.QualityForMenu(session);
            var quality=Row("ContextQuality",preset is null?"画质预设":"画质预设  ›",Presets);
            quality.IsEnabled=preset is not null;
            if (preset is null) body.Children.Add(new TextBlock
            {
                Text=hdr?"当前输出为 HDR，使用原画":"等待确认 SDR 输出",
                Margin=new Thickness(12,0,8,6), Foreground=DesktopVisuals.Brush(colors.Secondary),
                FontSize=12,TextWrapping=TextWrapping.Wrap
            });
            reposition();
        }

        void Presets()
        {
            body.Children.Clear();
            Row("ContextBack","‹  画质预设",Home);
            var (current,_) = DolbyHdrFallback.QualityForMenu(session);
            for (int i=0;i<VideoQuality.Labels.Length;i++)
            {
                int preset=i;
                var option=Row("ContextPreset"+i,VideoQuality.Labels[i],
                    ()=>{if(DolbyHdrFallback.SelectQuality(session,generation,preset))Presets();});
                option.IsEnabled=current is not null;
                if (current==preset)
                {
                    var foreground=DesktopVisuals.Brush(colors.Accent);
                    var background=DesktopVisuals.Brush(0x2638BDF8u);
                    var hover=DesktopVisuals.Brush(0x3838BDF8u);
                    ((TextBlock)option.Content).Foreground=foreground;
                    option.Background=background;
                    option.Resources["ButtonBackground"]=background;
                    option.Resources["ButtonBackgroundPointerOver"]=hover;
                    option.Resources["ButtonBackgroundPressed"]=hover;
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(option,"当前画质预设");
                }
            }
            reposition();
        }

        Home();
        return panel;
    }

    [StructLayout(LayoutKind.Sequential)] struct NativePoint { internal int X,Y; }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { internal int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { internal uint Size; internal NativeRect Monitor,Work; internal uint Flags; }
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window,uint flags);
    [DllImport("user32.dll",EntryPoint="GetMonitorInfoW")] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetMonitorInfo(nint monitor,ref MonitorInfo info);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool ClientToScreen(nint window,ref NativePoint point);
}
