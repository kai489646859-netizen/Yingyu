// Copyright (c) Richasy. All rights reserved.
// Licensed under the MIT License.
// Adapted from winui-kernel WindowBase and AppTitleBar.UpdateTheme,
// commit 3f1086f6cfa8c1e0c3a64b930a8577dc5496c616.
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using Windows.UI;
using Windows.Graphics;
using Microsoft.UI;
using System.Numerics;

namespace Yingyu.Update;

internal static class DesktopWindowFoundation
{
    internal const double CaptionHeight=32;
    static readonly ConditionalWeakTable<Window,State> Windows=new();
    internal static void Apply(Window window,Grid root,Brush background,bool reducedTransparency,bool highContrast,bool cinema,bool darkArtwork)
        =>Windows.GetValue(window,w=>new(w,root)).Apply(background,reducedTransparency,highContrast,cinema,darkArtwork);
    internal static void SetCinemaHeader(Window? window, Grid header, Grid fallback, DesktopThemePalette colors, params Button[] controls)
    {
        if (window is not null && Windows.TryGetValue(window, out var state))
            state.SetCinemaHeader(header, fallback, colors, controls);
    }
    internal static void ClearCinemaHeader(Window? window, Grid header)
    {
        if (window is not null && Windows.TryGetValue(window, out var state)) state.ClearCinemaHeader(header);
    }
    internal static void RefreshArtwork(Window? window)
    {
        if (window is not null && Windows.TryGetValue(window, out var state)) state.RefreshArtwork();
    }
    internal static void RefreshTheme(Window? window)
    {
        if (window is not null && Windows.TryGetValue(window, out var state)) state.RefreshTheme();
    }
    sealed class State
    {
        readonly Window window;readonly Grid root;readonly Grid title;readonly Panel titleWrapper;
        readonly Frame? contentFrame;
        readonly int contentRow,contentRowSpan;
        readonly TitleBar original;
        readonly StackPanel titleIdentity;
        readonly Grid floatingHost = new() { Name = "CinemaFloatingHeaderHost", VerticalAlignment = VerticalAlignment.Top };
        readonly Border captionSurface = new() { Name = "CinemaCaptionSurface",
            CornerRadius = new(CinemaNavigation.FloatingHeight / 2), Margin = new(24, 0, 0, 0), Visibility = Visibility.Collapsed };
        readonly Button minimize = WindowButton("CinemaMinimize", "\uE921", "最小化");
        readonly Button maximize = WindowButton("CinemaMaximize", "\uE922", "最大化");
        readonly Button close = WindowButton("CinemaClose", "\uE8BB", "关闭");
        Grid? floatingHeader, fallbackHeader;
        Button[] cinemaControls = [];
        RectInt32[] passthrough = [];
        bool nativeHeaderUnavailable, floatingDrag;
        RectInt32? dragRectangle;
        readonly DesktopTransparentTopEdge topEdge = new();
        bool? material;
        bool highContrast,cinema,darkArtwork,chromeReady,closed,setupQueued;
        bool nativeBindingDirty, nativeFrameDirty;
        XamlRoot? titleRoot;
        double titleScale;
        readonly Grid titleArtwork=new(){IsHitTestVisible=false};
        readonly Grid cinemaBase=new(){Visibility=Visibility.Collapsed,IsHitTestVisible=false};
        ContainerVisual? titleLayers;
        TitleLayer? titleBackdrop,titleContent;
        [DllImport("user32.dll")]
        static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")]
        static extern bool IsIconic(nint hwnd);
        internal State(Window window,Grid root)
        {
            this.window=window;this.root=root;
            original=window.GetType().GetField("AppTitleBar",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(window) as TitleBar
                ??throw new InvalidOperationException("Missing original title bar");
            var parent=original.Parent as Panel??throw new InvalidOperationException("Missing title wrapper");
            titleWrapper=parent;
            contentFrame=root.Children.OfType<Frame>().FirstOrDefault(frame=>frame.Name=="RootFrame");
            if(contentFrame!=null){contentRow=Grid.GetRow(contentFrame);contentRowSpan=Grid.GetRowSpan(contentFrame);}
            Grid.SetRowSpan(cinemaBase,Math.Max(1,root.RowDefinitions.Count));
            Grid.SetColumnSpan(cinemaBase,Math.Max(1,root.ColumnDefinitions.Count));
            Grid.SetRowSpan(floatingHost,Math.Max(1,root.RowDefinitions.Count));
            Grid.SetColumnSpan(floatingHost,Math.Max(1,root.ColumnDefinitions.Count));
            Canvas.SetZIndex(floatingHost, 2);
            Canvas.SetZIndex(cinemaBase,-3);
            root.Children.Insert(0,cinemaBase);
            title=new Grid{Name="DesktopNativeTitleRegion",Height=CaptionHeight,Opacity=0,IsHitTestVisible=false,
                Background=new SolidColorBrush(Colors.Transparent)};
            title.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            title.ColumnDefinitions.Add(new(){Width=new(0)});
            Grid.SetColumnSpan(titleArtwork,2);
            title.Children.Add(titleArtwork);
            var content=titleIdentity=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12,Margin=new(16,0,0,0),VerticalAlignment=VerticalAlignment.Center};
            content.Children.Add(new Image{Source=new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory,"Assets","AppIconSource.png"))),Width=16,Height=16});
            content.Children.Add(new TextBlock{Text=original.Title,FontSize=12,VerticalAlignment=VerticalAlignment.Center});
            if(!string.IsNullOrEmpty(original.Subtitle))content.Children.Add(new TextBlock{Text=original.Subtitle,FontSize=12,VerticalAlignment=VerticalAlignment.Center});
            title.Children.Add(content);
            var captionButtons = new StackPanel { Orientation = Orientation.Horizontal };
            captionButtons.Children.Add(minimize);
            captionButtons.Children.Add(maximize);
            captionButtons.Children.Add(close);
            captionSurface.Child = captionButtons;
            Grid.SetColumn(captionSurface, 2);
            minimize.Click += (_, _) => { if (!FloatingCaption) return; (window.AppWindow.Presenter as OverlappedPresenter)?.Minimize(); };
            maximize.Click += (_, _) =>
            {
                if (!FloatingCaption || window.AppWindow.Presenter is not OverlappedPresenter presenter) return;
                if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
                else presenter.Maximize();
            };
            close.Click += (_, _) => { if (!FloatingCaption) return; window.Close(); };
            parent.Background=new SolidColorBrush(Colors.Transparent);
            foreach(var rule in parent.Children.OfType<Border>()){rule.BorderThickness=new(0);rule.Background=new SolidColorBrush(Colors.Transparent);}
            title.SizeChanged+=TitleSize;title.Loaded+=TitleLoaded;
            root.ActualThemeChanged+=ThemeChanged;window.Activated+=Activated;window.Closed+=Closed;
            window.AppWindow.Changed+=WindowChanged;
            int index=parent.Children.IndexOf(original);
            parent.Children.Insert(index,title);
        }
        internal void Apply(Brush background,bool reducedTransparency,bool highContrast,bool cinema,bool darkArtwork)
        {
            this.highContrast=highContrast;this.cinema=cinema;this.darkArtwork=darkArtwork;
            title.Background=new SolidColorBrush(Colors.Transparent);
            UpdateContentLayout();
            cinemaBase.Background=root.Background;
            cinemaBase.Visibility=cinema?Visibility.Visible:Visibility.Collapsed;
            titleIdentity.Visibility=Visibility.Collapsed;
            title.RequestedTheme=darkArtwork&&!highContrast?ElementTheme.Dark:ElementTheme.Default;
            if(chromeReady&&CanApplyChrome()&&window.ExtendsContentIntoTitleBar)
            {
                PlaceCinemaHeader();
                SyncTitleVisibility();
                UpdateTheme();
                UpdateCinemaInput();
            }
            else QueueChrome();
        }
        bool CanApplyChrome()
        {
            if(closed||!root.IsLoaded||!title.IsLoaded||title.XamlRoot is null)return false;
            var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(window);
            return IsWindow(hwnd)&&!IsIconic(hwnd);
        }
        void QueueChrome()
        {
            if(closed||setupQueued||!title.IsLoaded)return;
            setupQueued=window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal,ApplyChrome);
        }
        void ApplyChrome()
        {
            setupQueued=false;
            try
            {
                if(!CanApplyChrome())return;
                if(!chromeReady)
                {
                    BindNativeTitle();
                    title.IsHitTestVisible=true;
                    title.Opacity=1;
                    if(original.Parent is Panel parent)parent.Children.Remove(original);
                    chromeReady=true;
                }
                var presenter = window.AppWindow.Presenter;
                if (presenter is OverlappedPresenter && (nativeBindingDirty || !window.ExtendsContentIntoTitleBar))
                    BindNativeTitle();
                PlaceCinemaHeader();
                SyncTitleVisibility();
                if(presenter.Kind==AppWindowPresenterKind.FullScreen)
                {
                    topEdge.Reset();
                    return;
                }
                window.AppWindow.TitleBar.IconShowOptions=IconShowOptions.HideIconAndSystemMenu;
                // Never attach MicaBackdrop: it bleeds desktop wallpaper colors through the 32px
                // top strip on non-cinema/actor views and flickers during page transitions.
                if(material!=false || window.SystemBackdrop is not null)
                {
                    topEdge.Reset();
                    window.SystemBackdrop=null;
                    material=false;
                }
                UpdateTheme();
                if (presenter is OverlappedPresenter overlapped)
                    topEdge.Apply(WinRT.Interop.WindowNative.GetWindowHandle(window),
                        extendTopRow: overlapped.State == OverlappedPresenterState.Restored, refresh: nativeFrameDirty);
                else
                    topEdge.Reset();
                nativeFrameDirty = false;
                UpdateCinemaArtwork();
                UpdateCinemaInput();
            }
            catch(COMException e)when(e.HResult==unchecked((int)0x80070006))
            {PlaybackTransport.Write("Warning","Window.Chrome","原生标题栏句柄暂不可用，保留窗口并等待下次激活。");}
        }
        void BindNativeTitle()
        {
            if (!window.ExtendsContentIntoTitleBar) window.ExtendsContentIntoTitleBar = true;
            window.SetTitleBar(floatingDrag ? null : title);
            nativeBindingDirty = false;
        }
        void SyncTitleVisibility()
        {
            var visibility=window.AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen||floatingDrag?Visibility.Collapsed:Visibility.Visible;
            if(title.Visibility!=visibility)title.Visibility=visibility;
        }
        void WindowChanged(AppWindow sender,AppWindowChangedEventArgs args)
        {
            if((args.DidPresenterChange || args.DidSizeChange)&&!closed&&chromeReady)
            {
                if (args.DidPresenterChange)
                    nativeBindingDirty = nativeFrameDirty = true;
                SyncTitleVisibility();
                QueueChrome();
            }
        }
        void TitleLoaded(object sender, RoutedEventArgs args)
        {
            if (titleRoot is not null) titleRoot.Changed -= TitleRootChanged;
            titleRoot = title.XamlRoot;
            if (titleRoot is not null)
            {
                titleScale = titleRoot.RasterizationScale;
                titleRoot.Changed += TitleRootChanged;
            }
            nativeFrameDirty = true;
            QueueChrome();
        }
        void TitleRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            if (titleScale == sender.RasterizationScale) return;
            titleScale = sender.RasterizationScale;
            nativeFrameDirty = true;
            QueueChrome();
        }
        void TitleSize(object sender,SizeChangedEventArgs args)=>QueueChrome();
        // Keep the original transparent Windows title bar (and native top-right
        // window controls) so maximized top-edge dragging & Snap Layouts stay native.
        static readonly bool UseFloatingCaption = false;
        bool FloatingCaption => UseFloatingCaption && cinema && floatingHeader is not null && !nativeHeaderUnavailable;

        void UpdateContentLayout()
        {
            if (contentFrame is null) return;
            // Always extend content behind the transparent title bar on every page so switching
            // views never flashes or shifts the top 32px strip.
            Grid.SetRow(contentFrame, 0);
            Grid.SetRowSpan(contentFrame, Math.Max(1, root.RowDefinitions.Count));
            Canvas.SetZIndex(titleWrapper, 1);
        }

        static Button WindowButton(string name, string glyph, string label)
        {
            var button = new Button { Name = name, Content = new FontIcon { Glyph = glyph, FontSize = 13 },
                Width = 46, Height = CinemaNavigation.FloatingHeight, Padding = new(0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(button, label);
            return button;
        }

        internal void SetCinemaHeader(Grid header, Grid fallback, DesktopThemePalette colors, Button[] controls)
        {
            if (!ReferenceEquals(floatingHeader, header))
            {
                if (floatingHeader is { } previous) ClearCinemaHeader(previous);
                floatingHeader = header;
                header.SizeChanged += HeaderSizeChanged;
                header.Children.Add(captionSurface);
                root.Children.Add(floatingHost);
            }
            fallbackHeader = fallback;
            cinemaControls = controls;
            if (UseFloatingCaption)
            {
                DesktopLiquidGlass.ApplySurface(captionSurface, colors, (colors.Background & 0xFFFFFF) < 0x808080 || (colors.Surface & 0xFFFFFF) < 0x808080);
                var text = DesktopVisuals.Brush(colors.Text);
                foreach (var button in new[] { minimize, maximize, close })
                {
                    DesktopInputBehavior.Toolbar(button, colors);
                    button.CornerRadius = new(CinemaNavigation.FloatingHeight / 2);
                    button.Background = DesktopVisuals.Brush(0);
                    button.Foreground = text;
                    button.Resources["ButtonForegroundDisabled"] = text;
                    button.Resources["ButtonBackgroundDisabled"] = DesktopVisuals.Brush(0);
                    if (button.Content is FontIcon icon) icon.Foreground = text;
                }
                if (!highContrast)
                {
                    close.Resources["ButtonBackgroundPointerOver"] = DesktopVisuals.Brush(0xE8C42B1Cu);
                    close.Resources["ButtonBackgroundPressed"] = DesktopVisuals.Brush(0xFFB22719u);
                    close.Resources["ButtonForegroundPointerOver"] = DesktopVisuals.Brush(0xFFFFFFFFu);
                    close.Resources["ButtonForegroundPressed"] = DesktopVisuals.Brush(0xFFFFFFFFu);
                }
            }
            UpdateContentLayout();
            PlaceCinemaHeader();
            QueueChrome();
        }

        internal void ClearCinemaHeader(Grid header)
        {
            if (!ReferenceEquals(floatingHeader, header)) return;
            header.SizeChanged -= HeaderSizeChanged;
            header.Children.Remove(captionSurface);
            if (fallbackHeader is { } fallback) MoveHeader(header, fallback);
            root.Children.Remove(floatingHost);
            floatingHeader = fallbackHeader = null;
            cinemaControls = [];
            UpdateContentLayout();
            PlaceCinemaHeader();
            QueueChrome();
        }

        void MoveHeader(Grid header, Grid parent)
        {
            if (parent.Children.Contains(header)) return;
            // Moving between presenters can detach the visual tree before the logical child leaves its host.
            floatingHost.Children.Remove(header);
            fallbackHeader?.Children.Remove(header);
            parent.Children.Add(header);
        }

        void PlaceCinemaHeader()
        {
            if (closed || !chromeReady || window.AppWindow is not { } appWindow) return;
            var overlapped = appWindow.Presenter as OverlappedPresenter;
            bool useNative = FloatingCaption && overlapped is not null;
            var bar = appWindow.TitleBar;
            if (bar is null) return;
            if (overlapped is not null)
            {
                try
                {
                    var height = useNative ? TitleBarHeightOption.Collapsed : TitleBarHeightOption.Standard;
                    if (bar.PreferredHeightOption != height) bar.PreferredHeightOption = height;
                    if (useNative && !floatingDrag)
                    {
                        // Keep the drag hit area independent of both the page and the floating controls.
                        window.SetTitleBar(null);
                        floatingDrag = true;
                    }
                }
                catch (Exception error) when (useNative && error is COMException or NotSupportedException or InvalidOperationException)
                {
                    nativeHeaderUnavailable = true;
                    useNative = false;
                    UpdateContentLayout();
                }
            }
            title.ColumnDefinitions[1].Width = new(useNative ? 0 : bar.RightInset / (title.XamlRoot?.RasterizationScale ?? 1));
            captionSurface.Visibility = useNative ? Visibility.Visible : Visibility.Collapsed;
            foreach (var button in new[] { minimize, maximize, close })
            {
                button.IsHitTestVisible = useNative;
                button.IsTabStop = useNative;
            }
            if (overlapped is not null)
            {
                bool restored = overlapped.State != OverlappedPresenterState.Maximized;
                minimize.IsEnabled = useNative && overlapped.IsMinimizable;
                maximize.IsEnabled = useNative && overlapped.IsMaximizable;
                close.IsEnabled = useNative;
                ((FontIcon)maximize.Content).Glyph = restored ? "\uE922" : "\uE923";
                AutomationProperties.SetName(maximize, restored ? "最大化" : "还原");
            }
            if (floatingHeader is { } header && fallbackHeader is { } fallback)
            {
                fallback.Margin = new(0, overlapped is null ? 0 : CaptionHeight, 0, 0);
                header.Margin = useNative ? new(22, CinemaNavigation.FloatingTop, 24, 0) : new(22, 6, 24, 0);
                MoveHeader(header, useNative ? floatingHost : fallback);
            }
            if (!useNative) UpdateCinemaInput();
            if (!useNative && floatingDrag && overlapped is not null)
            {
                window.SetTitleBar(title);
                floatingDrag = false;
            }
            SyncTitleVisibility();
        }

        void HeaderSizeChanged(object sender, SizeChangedEventArgs args) => UpdateCinemaInput();

        void UpdateCinemaInput()
        {
            if (closed || (floatingHeader is null && passthrough.Length == 0 && dragRectangle is null)) return;
            var regions = new List<RectInt32>();
            RectInt32? drag = null;
            if (floatingHeader?.Parent == floatingHost && floatingHost.XamlRoot is { } xaml)
            {
                double scale = xaml.RasterizationScale;
                int top = (int)Math.Ceiling(6 * scale);
                drag = new(0, top, (int)Math.Ceiling(floatingHost.ActualWidth * scale), (int)Math.Ceiling(CaptionHeight * scale) - top);
                foreach (var button in cinemaControls.Concat([minimize, maximize, close]))
                {
                    if (button is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0, Visibility: Visibility.Visible }) continue;
                    var rect = button.TransformToVisual(null).TransformBounds(new global::Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight));
                    int x = (int)Math.Floor(rect.X * scale), y = (int)Math.Floor(rect.Y * scale);
                    regions.Add(new(x, y, (int)Math.Ceiling(rect.Right * scale) - x, (int)Math.Ceiling(rect.Bottom * scale) - y));
                }
            }
            bool dragChanged = !Nullable.Equals(drag, dragRectangle);
            bool passChanged = !regions.SequenceEqual(passthrough);
            if (!dragChanged && !passChanged) return;
            try
            {
                var input = InputNonClientPointerSource.GetForWindowId(window.AppWindow.Id);
                if (dragChanged)
                {
                    if (drag is { } rect) input.SetRegionRects(NonClientRegionKind.Caption, [rect]);
                    else input.ClearRegionRects(NonClientRegionKind.Caption);
                    dragRectangle = drag;
                }
                if (passChanged)
                {
                    var next = regions.ToArray();
                    if (next.Length == 0) input.ClearRegionRects(NonClientRegionKind.Passthrough);
                    else input.SetRegionRects(NonClientRegionKind.Passthrough, next);
                    passthrough = next;
                }
            }
            catch (Exception error) when (error is COMException or NotSupportedException or InvalidOperationException)
            {
                nativeHeaderUnavailable = true;
                passthrough = [];
                dragRectangle = null;
                UpdateContentLayout();
                PlaceCinemaHeader();
                PlaybackTransport.Write("Warning", "Window.Chrome", "标题栏交互区域不可用，保留系统窗口按钮。");
            }
        }
        internal void RefreshArtwork()
        {
            if (chromeReady && CanApplyChrome() && window.ExtendsContentIntoTitleBar
                && window.AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
                UpdateCinemaArtwork();
        }
        void UpdateCinemaArtwork()
        {
            bool sampleArtwork = cinema && !FloatingCaption;
            if (!sampleArtwork)
            {
                titleArtwork.Visibility = Visibility.Collapsed;
                titleBackdrop?.Show(null, Vector2.Zero);
                titleContent?.Show(null, Vector2.Zero);
                return;
            }
            var visibleLayers = root.Children.OfType<Grid>().Where(layer => layer.Visibility == Visibility.Visible);
            var artwork = visibleLayers.FirstOrDefault(layer => layer.Name == "DetailCinemaWindowLayer")
                ?? visibleLayers.FirstOrDefault(layer => layer.Name == "CinemaSpotlightBackdrop");
            // Match the page's layer order. Button contrast may change on scroll
            // without changing the artwork that is visible behind those buttons.
            titleArtwork.Visibility = Visibility.Visible;
            if (titleLayers is null)
            {
                var compositor = ElementCompositionPreview.GetElementVisual(titleArtwork).Compositor;
                titleLayers = compositor.CreateContainerVisual();
                titleBackdrop = new TitleLayer(compositor, titleLayers);
                titleContent = new TitleLayer(compositor, titleLayers);
                ElementCompositionPreview.SetElementChildVisual(titleArtwork, titleLayers);
            }
            // The title can still report zero size immediately after leaving fullscreen.
            var width = title.ActualWidth > 0 ? title.ActualWidth : root.ActualWidth;
            var size = new Vector2((float)width, (float)CaptionHeight);
            titleBackdrop!.Show(artwork ?? cinemaBase, size);
            titleContent!.Show(contentFrame, size);
        }
        sealed class TitleLayer : IDisposable
        {
            readonly CompositionVisualSurface sample;
            readonly CompositionSurfaceBrush brush;
            readonly SpriteVisual picture;
            internal TitleLayer(Compositor compositor,ContainerVisual parent)
            {
                sample=compositor.CreateVisualSurface();
                brush=compositor.CreateSurfaceBrush(sample);
                brush.Stretch=CompositionStretch.None;
                brush.HorizontalAlignmentRatio=brush.VerticalAlignmentRatio=0;
                picture=compositor.CreateSpriteVisual();
                picture.Brush=brush;
                parent.Children.InsertAtTop(picture);
            }
            internal void Show(FrameworkElement? source,Vector2 size)
            {
                sample.SourceVisual=source==null?null:ElementCompositionPreview.GetElementVisual(source);
                sample.SourceSize=picture.Size=size;
                picture.IsVisible=source!=null;
            }
            public void Dispose(){picture.Dispose();brush.Dispose();sample.Dispose();}
        }
        void ThemeChanged(FrameworkElement sender,object args)=>QueueChrome();
        void Activated(object sender, WindowActivatedEventArgs args)
        {
            nativeFrameDirty = true;
            QueueChrome();
        }
        void Closed(object sender,WindowEventArgs args)
        {
            closed=true;
            topEdge.Reset();
            window.AppWindow.Changed-=WindowChanged;
            root.ActualThemeChanged-=ThemeChanged;window.Activated-=Activated;window.Closed-=Closed;
            title.SizeChanged-=TitleSize;title.Loaded-=TitleLoaded;
            if (titleRoot is not null) titleRoot.Changed -= TitleRootChanged;
            titleRoot = null;
            if (floatingHeader is { } header) header.SizeChanged -= HeaderSizeChanged;
            titleContent?.Dispose();titleBackdrop?.Dispose();titleLayers?.Dispose();
        }
        internal void RefreshTheme()
        {
            if (chromeReady && CanApplyChrome() && window.ExtendsContentIntoTitleBar)
                UpdateTheme();
        }
        void UpdateTheme()
        {
            if (ThemeTransition.DeferWindowChrome) return;
            var titleBar=window.AppWindow.TitleBar;
            bool light=!darkArtwork&&root.ActualTheme!=ElementTheme.Dark;
            // The inherited host assigned its own non-client title colors.
            // WindowBase leaves these to the shared system backdrop.
            titleBar.BackgroundColor=Colors.Transparent;titleBar.InactiveBackgroundColor=Colors.Transparent;
            titleBar.ForegroundColor=null;titleBar.InactiveForegroundColor=null;
            titleBar.ButtonBackgroundColor=Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor=Colors.Transparent;
            if(highContrast)
            {
                titleBar.ButtonHoverBackgroundColor=null;titleBar.ButtonPressedBackgroundColor=null;
                titleBar.ButtonForegroundColor=null;titleBar.ButtonHoverForegroundColor=null;
                titleBar.ButtonPressedForegroundColor=null;titleBar.ButtonInactiveForegroundColor=null;
                return;
            }
            titleBar.ButtonHoverBackgroundColor=light?Color.FromArgb(0x18,0x00,0x00,0x00):Color.FromArgb(0x22,0xFF,0xFF,0xFF);
            titleBar.ButtonForegroundColor=light?Colors.Black:Colors.White;
            titleBar.ButtonHoverForegroundColor=light?Colors.Black:Colors.White;
            titleBar.ButtonPressedForegroundColor=light?Colors.Black:Colors.White;
            titleBar.ButtonInactiveForegroundColor=light?Colors.Gray:Colors.LightGray;
            titleBar.ButtonPressedBackgroundColor=light?Color.FromArgb(0x28,0x00,0x00,0x00):Color.FromArgb(0x34,0xFF,0xFF,0xFF);
        }
    }
}

