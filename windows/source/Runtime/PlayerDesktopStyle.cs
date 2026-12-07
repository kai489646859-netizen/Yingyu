using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
namespace Yingyu.Update;

public static class PlayerDesktopStyle
{
    static readonly ConditionalWeakTable<object,State> States=new();
    static readonly List<WeakReference<State>> Live=new();
    public static void Configure(object overlay)
    {try{States.GetValue(overlay,o=>{var s=new State(o);Live.Add(new(s));return s;});}catch(Exception e){Warn(e);}}
    public static void RefreshAll(){Live.RemoveAll(x=>!x.TryGetTarget(out _));foreach(var weak in Live.ToArray())if(weak.TryGetTarget(out var state))state.Apply();}
    static void Warn(Exception e){try{PlaybackTransport.Write("Warning","Playback.Desktop","播放器外观或交互未完成；"+e.GetType().Name);}catch(Exception){}}
    public static void CancelClick(object overlay){if(States.TryGetValue(overlay,out var state))state.Cancel();}
    public static void StyleTools(Flyout flyout)
    {var p=DesktopThemePalette.Resolve(DesktopTheme.Options,true);var style=State.Presenter(DesktopTheme.Options,p);flyout.FlyoutPresenterStyle=style;}
    public static void GroupTools(UIElement content)
    {
        if(content is ScrollViewer {Content:UIElement body})content=body;
        if(content is not StackPanel panel)return;
        if(panel.Children.OfType<FrameworkElement>().Any(item=>item.Name=="DesktopTrackTools"))return;
        var items=panel.Children.ToArray();panel.Children.Clear();
        var groups=new[]{new Expander{Header="字幕与轨道",IsExpanded=true},new Expander{Header="片头片尾"},new Expander{Header="定时与窗口"},new Expander{Header="播放信息"}};
        groups[0].Name="DesktopTrackTools";
        var bodies=groups.Select(_=>new StackPanel{Spacing=12}).ToArray();
        for(int i=0;i<groups.Length;i++){groups[i].Content=bodies[i];groups[i].HorizontalAlignment=HorizontalAlignment.Stretch;panel.Children.Add(groups[i]);}
        int section=0;
        foreach(var item in items){string text=item switch{Button b=>b.Content?.ToString()??"",NumberBox n=>n.Header?.ToString()??"",ComboBox c=>c.Header?.ToString()??"",TextBlock t=>t.Text,_=>""};
            if(text.Contains("片头")||text.Contains("片尾")||text.Contains("本剧"))section=1;
            else if(text.Contains("睡眠")||text.Contains("定时")||text.Contains("窗口"))section=2;
            else if(text.StartsWith("播放信息")||text.Contains("实时解码"))section=3;
            bodies[section].Children.Add(item);
        }
    }
    sealed class State
    {
        readonly object overlay;readonly FrameworkElement element;readonly Microsoft.UI.Dispatching.DispatcherQueueTimer click;
        readonly SolidColorBrush accentBrush=DesktopVisuals.Brush(0xFFFFFFFF);
        bool placingEpisodes,placingSubtitle;
        Flyout? episodeFlyout;
        bool pending;long lastDrag;UIElement? pointerRoot;
        int clickRevision;
        Windows.Foundation.Point tapPosition;
        [DllImport("user32.dll")]static extern uint GetDoubleClickTime();
        [DllImport("user32.dll")]static extern int GetSystemMetrics(int index);
        public State(object overlay)
        {
            this.overlay=overlay;element=(FrameworkElement)overlay;
            PlayerMediaInfo.Configure(overlay);
            PlayerLock.Configure(overlay);
            element.RequestedTheme=ElementTheme.Dark;
            accentBrush.Color=DesktopMaterial.Color(0xF2FFFFFFu);
            foreach(string name in new[]{"PositionSlider","VolumeSlider"}){var slider=Access.Get<Slider>(overlay,name);slider.Foreground=accentBrush;slider.Background=DesktopVisuals.Brush(0x42FFFFFFu);foreach(string key in new[]{"SliderTrackValueFill","SliderTrackValueFillPointerOver","SliderTrackValueFillPressed","SliderThumbBackground","SliderThumbBackgroundPointerOver","SliderThumbBackgroundPressed"})slider.Resources[key]=accentBrush;}
            var chrome=Access.Get<Grid>(overlay,"ChromeLayer");
            // Keep the original video-overlay gradients; no second opaque panel.
            click=element.DispatcherQueue.CreateTimer();click.IsRepeating=false;click.Interval=TimeSpan.FromMilliseconds(GetDoubleClickTime()+32);
            click.Tick+=(_,_)=>{
                click.Stop();
                int revision=clickRevision;
                element.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    ()=>{if(revision==clickRevision)CommitClick();});
            };
            element.Loaded+=(_,_)=>{AttachInput();Apply();};element.SizeChanged+=(_,_)=>Apply();element.Unloaded+=(_,_)=>{Cancel();DetachInput();episodeFlyout?.Hide();};
            var episodes=Access.Get<Border>(overlay,"EpisodeDrawer");
            episodes.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,(_,_)=>PlaceEpisodes());
            episodes.SizeChanged+=(_,_)=>PlaceEpisodes();
            Access.Get<Slider>(overlay,"PositionSlider").SizeChanged+=(_,_)=>PlaceEpisodes();
            Access.Get<Button>(overlay,"SubtitleTrackButton").RegisterPropertyChangedCallback(UIElement.VisibilityProperty,(_,_)=>PlaceSubtitle());
            var subtitleLabel=Access.Get<Button>(overlay,"SubtitleTrackButton");
            subtitleLabel.RegisterPropertyChangedCallback(ContentControl.ContentProperty,(_,_)=>{if(!Equals(subtitleLabel.Content,"字幕"))subtitleLabel.Content="字幕";});
            subtitleLabel.Content="字幕";
            Access.Get<Button>(overlay,"EpisodeDrawerButton").SizeChanged+=(_,_)=>PlaceEpisodes();
            foreach(string name in new[]{"PositionSlider","VolumeSlider"}){
                var slider=Access.Get<Slider>(overlay,name);slider.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler((_,_)=>{lastDrag=Environment.TickCount64;Cancel();}),true);
                slider.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler((_,_)=>lastDrag=Environment.TickCount64),true);
            }
            if(element.IsLoaded){AttachInput();Apply();}
        }
        public void Cancel(){pending=false;clickRevision++;click.Stop();}
        void CommitClick(){click.Stop();if(!pending)return;pending=false;try{if(element.IsLoaded&&element.XamlRoot!=null&&DesktopTheme.Options.VideoClickPause&&!VisualTreeHelper.GetOpenPopupsForXamlRoot(element.XamlRoot).Any(p=>p.IsOpen)&&!Access.Get<bool>(overlay,"_desktopDialogOpen")&&Access.Get<Border>(overlay,"EpisodeDrawer").Visibility!=Visibility.Visible)Access.Call(overlay,"PlayPauseButton_Click",Access.Get<Button>(overlay,"PlayPauseButton"),new RoutedEventArgs());}catch(Exception e){Warn(e);}}
        void Press(object sender,PointerRoutedEventArgs e)
        {
            if(!pending||element.XamlRoot is not {} root)return;
            var point=e.GetCurrentPoint(element);
            if(e.Pointer.PointerDeviceType==Microsoft.UI.Input.PointerDeviceType.Mouse&&!point.Properties.IsLeftButtonPressed)return;
            // The second press can arrive while the release is still pending.
            // Clear the queued single tap before the double tap toggles fullscreen.
            double radiusX=Math.Max(4,GetSystemMetrics(36)/root.RasterizationScale);
            double radiusY=Math.Max(4,GetSystemMetrics(37)/root.RasterizationScale);
            if(Math.Abs(point.Position.X-tapPosition.X)<=radiusX&&Math.Abs(point.Position.Y-tapPosition.Y)<=radiusY)Cancel();
        }
        void Key(object sender,KeyRoutedEventArgs e)=>Cancel();
        void AttachInput(){DetachInput();DependencyObject root=element;while(VisualTreeHelper.GetParent(root) is {} parent)root=parent;pointerRoot=root as UIElement??element;pointerRoot.AddHandler(UIElement.RightTappedEvent,new RightTappedEventHandler(RightTap),true);pointerRoot.AddHandler(UIElement.TappedEvent,new TappedEventHandler(Tap),true);pointerRoot.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler(Press),true);pointerRoot.PreviewKeyDown+=Key;}
        void DetachInput(){if(pointerRoot==null)return;pointerRoot.RemoveHandler(UIElement.RightTappedEvent,new RightTappedEventHandler(RightTap));pointerRoot.RemoveHandler(UIElement.TappedEvent,new TappedEventHandler(Tap));pointerRoot.RemoveHandler(UIElement.PointerPressedEvent,new PointerEventHandler(Press));pointerRoot.PreviewKeyDown-=Key;pointerRoot=null;}
        void RightTap(object sender,RightTappedRoutedEventArgs e)
        {
            if (PlayerLock.IsLocked(overlay)) { e.Handled = true; return; }
            if (e.Handled || e.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
                !DesktopTheme.Options.PlayerRightClickMenu) return;
            for (DependencyObject? node=e.OriginalSource as DependencyObject; node!=null && node!=element;
                node=VisualTreeHelper.GetParent(node))
                if (node is ButtonBase or Slider or TextBox or PasswordBox or ComboBox or NumberBox) return;
            var point=e.GetPosition(element);
            if (point.X<0 || point.X>=element.ActualWidth || point.Y<0 || point.Y>=element.ActualHeight) return;
            try { if (PlayerContextMenu.Show(element,point)) e.Handled=true; }
            catch (Exception error) when (error is InvalidOperationException or COMException) { Warn(error); }
        }
        void Tap(object sender,TappedRoutedEventArgs e)
        {
            if (PlayerLock.IsLocked(overlay)) { e.Handled = true; return; }
            if(e.Handled||!DesktopTheme.Options.VideoClickPause||Environment.TickCount64-lastDrag<350)return;
            var point=e.GetPosition(element);var seek=Access.Get<Slider>(overlay,"PositionSlider");var seekTop=seek.TransformToVisual(element).TransformPoint(new Windows.Foundation.Point()).Y;
            if(point.Y<68||point.Y>=seekTop-12)return;
            for(DependencyObject? node=e.OriginalSource as DependencyObject;node!=null&&!ReferenceEquals(node,element);node=VisualTreeHelper.GetParent(node))
                if(node is ButtonBase or Slider or TextBox or PasswordBox or ComboBox or NumberBox||node is FrameworkElement{Name:"TitleText"})return;
            if(VisualTreeHelper.GetOpenPopupsForXamlRoot(element.XamlRoot).Any(p=>p.IsOpen)||Access.Get<Border>(overlay,"EpisodeDrawer").Visibility==Visibility.Visible)return;
            tapPosition=point;pending=true;clickRevision++;click.Stop();click.Start();e.Handled=true;
        }
        public void Apply()
        {
            try{
                if(!element.IsLoaded)return;var options=DesktopTheme.Options;var p=DesktopThemePalette.Resolve(options,true);
                bool cinema=options.CinemaMode;
                bool large=cinema&&element.ActualWidth>=940;
                var chrome=Access.Get<Grid>(overlay,"ChromeLayer");
                var position=Access.Get<Slider>(overlay,"PositionSlider");
                var durationText=Access.Get<TextBlock>(overlay,"DurationText");
                var positionText=Access.Get<TextBlock>(overlay,"PositionText");
                foreach(string name in new[]{"TitleText","PositionText","DurationText"})
                {
                    var text=Access.Get<TextBlock>(overlay,name);
                    text.Foreground=DesktopVisuals.Brush(name=="DurationText"?0xCCFFFFFFu:0xFFFFFFFFu);
                    text.FontSize=name=="TitleText"?(large?22:18):(large?13.5:12.5);
                    if(name=="TitleText") text.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;
                    else text.FontWeight=Microsoft.UI.Text.FontWeights.Medium;
                }
                positionText.VerticalAlignment=VerticalAlignment.Center;
                positionText.Margin=new(0,0,10,0);
                durationText.VerticalAlignment=VerticalAlignment.Center;
                bool narrow = element.ActualWidth > 0 && element.ActualWidth < 820;
                if(Access.Get<TextBlock>(overlay,"QualityLabel") is {} quality)
                {
                    quality.Foreground=DesktopVisuals.Brush(0xCCFFFFFFu);
                    quality.FontSize=large?12.5:11.5;
                    quality.FontWeight=Microsoft.UI.Text.FontWeights.Medium;
                    quality.VerticalAlignment=VerticalAlignment.Center;
                    quality.MaxWidth=narrow?0:double.PositiveInfinity;
                    quality.Margin=narrow?new(0):new(0,0,10,0);
                }

                // Keep the PC timeline row clean & borderless (single floating luminous progress bar,
                // no box/capsule border), seated slightly lower right above the transport strip,
                // and ensure SeekPreviewBubble shows crisp time on hover.
                if(VisualTreeHelper.GetParent(positionText) is Grid timelineRow)
                {
                    double rowHeight = large ? 28 : 26;
                    timelineRow.Height = rowHeight;
                    timelineRow.MinHeight = rowHeight;
                    timelineRow.Background = DesktopVisuals.Brush(0);
                    timelineRow.BorderBrush = DesktopVisuals.Brush(0);
                    timelineRow.BorderThickness = new Thickness(0);
                    timelineRow.CornerRadius = new CornerRadius(0);
                    timelineRow.Padding = new Thickness(0);
                    timelineRow.Margin = new Thickness(0, 6, 0, large ? 3 : 2);
                    timelineRow.Clip = null;
                    timelineRow.VerticalAlignment = VerticalAlignment.Bottom;

                    // Ensure the parent 2-row dock and row-1 control strip never clip tall circular buttons or hover preview.
                    if(VisualTreeHelper.GetParent(timelineRow) is Grid dockGrid)
                    {
                        dockGrid.Height = double.NaN;
                        dockGrid.Clip = null;
                        if(dockGrid.RowDefinitions.Count >= 2)
                        {
                            dockGrid.RowDefinitions[0].Height = GridLength.Auto;
                            dockGrid.RowDefinitions[1].Height = GridLength.Auto;
                        }
                        foreach(var child in dockGrid.Children.OfType<Grid>())
                        {
                            if(ReferenceEquals(child, timelineRow)) continue;
                            child.Height = double.NaN;
                            child.MinHeight = large ? 50 : 44;
                            foreach(var strip in child.Children.OfType<StackPanel>())
                            {
                                strip.Height = double.NaN;
                                strip.MinHeight = large ? 50 : 44;
                                strip.VerticalAlignment = VerticalAlignment.Center;
                                strip.Spacing = Grid.GetColumn(strip) == 0 ? (large ? 8 : narrow ? 4 : 6) : (large ? 6 : narrow ? 4 : 5);
                            }
                        }
                    }
                }
                if(Access.Get<Border?>(overlay,"SeekPreviewBubble") is {} seekBubble)
                {
                    seekBubble.IsHitTestVisible = false;
                    seekBubble.Background = DesktopVisuals.Brush(0xF0181C20u);
                    seekBubble.BorderBrush = DesktopVisuals.Brush(0x48FFFFFFu);
                    seekBubble.BorderThickness = new Thickness(1);
                    seekBubble.CornerRadius = new CornerRadius(8);
                    seekBubble.Padding = new Thickness(10, 5, 10, 5);
                    if(Access.Get<TextBlock?>(overlay,"SeekPreviewText") is {} seekText)
                    {
                        seekText.Foreground = DesktopVisuals.Brush(0xFFFFFFFFu);
                        seekText.FontSize = 13;
                        seekText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                        seekText.HorizontalAlignment = HorizontalAlignment.Center;
                        seekText.TextAlignment = TextAlignment.Center;
                    }
                }

                // Luminous pure-white visionOS-style progress & volume track (matching Image 3).
                var whiteTrack = DesktopVisuals.Brush(0xF5FFFFFFu);
                var whiteThumb = DesktopVisuals.Brush(0xFFFFFFFFu);
                var glassGroove = DesktopVisuals.Brush(0x42FFFFFFu);
                var glassGrooveHover = DesktopVisuals.Brush(0x5CFFFFFFu);
                var clearBrush = DesktopVisuals.Brush(0);
                foreach(var slider in new[]{position,Access.Get<Slider>(overlay,"VolumeSlider")})
                {
                    slider.Foreground=whiteTrack;
                    slider.Background=glassGroove;
                    slider.VerticalAlignment=VerticalAlignment.Center;
                    foreach(string key in new[]{"SliderTrackValueFill","SliderTrackValueFillPointerOver","SliderTrackValueFillPressed"})
                        slider.Resources[key]=whiteTrack;
                    foreach(string key in new[]{"SliderThumbBackground","SliderThumbBackgroundPointerOver","SliderThumbBackgroundPressed"})
                        slider.Resources[key]=whiteThumb;
                    slider.Resources["SliderTrackFill"]=glassGroove;
                    slider.Resources["SliderTrackFillPointerOver"]=glassGrooveHover;
                    slider.Resources["SliderTrackFillPressed"]=glassGrooveHover;
                    StyleSliderVisualParts(slider, whiteTrack, glassGroove, whiteThumb, clearBrush);
                }

                // Locate the unnamed DurationText toggle button so it stays borderless text inside the timeline capsule.
                Button? durationButton = null;
                for(DependencyObject? cur = VisualTreeHelper.GetParent(durationText); cur != null && !ReferenceEquals(cur, chrome); cur = VisualTreeHelper.GetParent(cur))
                {
                    if(cur is Button b) { durationButton = b; break; }
                }

                foreach(var button in UiElements.Descendants(chrome).OfType<Button>())
                {
                    if(ReferenceEquals(button, durationButton))
                    {
                        button.Background = clearBrush;
                        button.BorderBrush = clearBrush;
                        button.BorderThickness = new Thickness(0);
                        button.MinWidth = 0;
                        button.Width = double.NaN;
                        button.MinHeight = 28;
                        button.Height = 30;
                        button.Padding = new Thickness(8, 0, 2, 0);
                        button.CornerRadius = new CornerRadius(15);
                        button.HorizontalAlignment = HorizontalAlignment.Right;
                        button.VerticalAlignment = VerticalAlignment.Center;
                        button.HorizontalContentAlignment = HorizontalAlignment.Right;
                        button.VerticalContentAlignment = VerticalAlignment.Center;
                        foreach(string key in new[]{"ButtonBackground","ButtonBackgroundPointerOver","ButtonBackgroundPressed"})
                            button.Resources[key] = key == "ButtonBackground" ? clearBrush : DesktopVisuals.Brush(0x20FFFFFFu);
                        foreach(string key in new[]{"ButtonBorderBrush","ButtonBorderBrushPointerOver","ButtonBorderBrushPressed"})
                            button.Resources[key] = clearBrush;
                        continue;
                    }

                    if (button.Name is "DesktopScreenshotButton" or "DesktopLockButton")
                    {
                        double sideSize = large ? 44 : 40;
                        button.Width = button.Height = button.MinWidth = button.MinHeight = sideSize;
                        button.CornerRadius = new CornerRadius(sideSize / 2);
                        button.Padding = new Thickness(0);
                        button.VerticalAlignment = VerticalAlignment.Center;
                        button.HorizontalContentAlignment = HorizontalAlignment.Center;
                        button.VerticalContentAlignment = VerticalAlignment.Center;
                        foreach (var icon in UiElements.Descendants(button).OfType<FontIcon>())
                        {
                            icon.Foreground = DesktopVisuals.Brush(0xFFFFFFFFu);
                            icon.FontSize = large ? 20 : 18;
                        }
                        continue;
                    }
                    bool danmaku = button.Name == "DanmakuButton";
                    bool play = button.Name == "PlayPauseButton";
                    bool step = button.Name is "PreviousButton" or "NextButton";
                    bool iconOnly = play || step || danmaku
                        || button.Name is "VolumeButton" or "FullScreenButton" or "PlayerMediaInfoButton";
                    uint ink = 0xFFFFFFFFu;
                    double height = play ? (large ? 48 : 42)
                        : (step || danmaku) ? (large ? 40 : 36)
                        : (large ? 38 : 34);

                    button.Foreground = DesktopVisuals.Brush(ink);
                    button.MinHeight = height;
                    button.Height = height;
                    button.VerticalAlignment = VerticalAlignment.Center;
                    if (iconOnly)
                    {
                        button.MinWidth = height;
                        button.Width = height;
                        button.Padding = new Thickness(0);
                    }
                    else
                    {
                        button.MinWidth = 0;
                        button.Width = double.NaN;
                        button.MaxWidth = narrow && button.Name == "AudioTrackButton" ? 84 : double.PositiveInfinity;
                        button.Padding = new Thickness(large ? 13 : narrow ? 9 : 11, 0, large ? 13 : narrow ? 9 : 11, 0);
                        button.FontSize = large ? 13 : 12;
                        button.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
                    }
                    button.CornerRadius = new CornerRadius(height / 2);
                    button.HorizontalContentAlignment = HorizontalAlignment.Center;
                    button.VerticalContentAlignment = VerticalAlignment.Center;
                    DesktopLiquidGlass.Apply(
                        button,
                        p,
                        play ? GlassButtonVariant.Primary : GlassButtonVariant.Player,
                        dark: true,
                        borderThickness: play ? 1.25 : 1.0,
                        playerStyle: true);
                    foreach(string key in new[]{"ButtonForeground","ButtonForegroundPointerOver","ButtonForegroundPressed"})
                        button.Resources[key]=DesktopVisuals.Brush(ink);
                    foreach(var icon in UiElements.Descendants(button).OfType<FontIcon>())
                    {
                        icon.Foreground = DesktopVisuals.Brush(ink);
                        if (play) icon.FontSize = large ? 21 : 18;
                        else if (step) icon.FontSize = large ? 17 : 15;
                        else icon.FontSize = large ? 16 : 15;
                    }
                }
                foreach(var toggle in UiElements.Descendants(chrome).OfType<ToggleButton>())
                {
                    if (toggle.Name != "FeaturedDanmakuButton") continue;
                    double size = large ? 40 : 36;
                    toggle.Width = toggle.Height = toggle.MinWidth = toggle.MinHeight = size;
                    toggle.VerticalAlignment = VerticalAlignment.Center;
                    toggle.CornerRadius = new CornerRadius(size / 2);
                    toggle.Background = clearBrush;
                    toggle.BorderBrush = DesktopVisuals.Brush(0x28FFFFFFu);
                    toggle.BorderThickness = new Thickness(1);
                    foreach(string key in new[]{"ToggleButtonBackground","ToggleButtonBackgroundChecked"})
                        toggle.Resources[key] = clearBrush;
                    foreach(string key in new[]{"ToggleButtonBackgroundPointerOver","ToggleButtonBackgroundCheckedPointerOver"})
                        toggle.Resources[key] = clearBrush;
                    foreach(string key in new[]{"ToggleButtonBackgroundPressed","ToggleButtonBackgroundCheckedPressed"})
                        toggle.Resources[key] = clearBrush;
                    foreach(string key in new[]{"ToggleButtonBorderBrush","ToggleButtonBorderBrushChecked","ToggleButtonBorderBrushPointerOver","ToggleButtonBorderBrushCheckedPointerOver"})
                        toggle.Resources[key] = DesktopVisuals.Brush(0x2EFFFFFFu);
                }
                var drawer=Access.Get<Border>(overlay,"EpisodeDrawer");drawer.Background=episodeFlyout==null?DesktopMaterial.Surface(options,p,true):DesktopVisuals.Brush(0);drawer.CornerRadius=new(16);
                if(episodeFlyout!=null)episodeFlyout.FlyoutPresenterStyle=PanelPresenter(options,p);
                PlaceSubtitle();PlaceEpisodes();
                foreach(string name in new[]{"AudioTrack","SubtitleTrack","Speed","Volume"}){
                    var flyout=Access.Get<Flyout>(overlay,name+"Flyout");flyout.FlyoutPresenterStyle=PanelPresenter(options,p);
                    if(flyout.Content is Panel list){flyout.Content=null;flyout.Content=new ScrollViewer{Content=list,MaxHeight=Math.Max(160,Math.Min(520,element.ActualHeight-100)),VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};}
                }
                // Style loading/next status pill buttons (siblings of ChromeLayer) so app Light mode
                // global ButtonForeground overrides never turn "关闭播放" / "取消" black on the dark pill.
                if(Access.Get<Border?>(overlay,"PlaybackStatusPanel") is {} statusPanel)
                {
                    statusPanel.RequestedTheme = ElementTheme.Dark;
                    statusPanel.Background = DesktopVisuals.Brush(0xE81C212Bu);
                    statusPanel.BorderBrush = DesktopVisuals.Brush(0x38FFFFFFu);
                    statusPanel.BorderThickness = new Thickness(1);
                }
                if(Access.Get<TextBlock?>(overlay,"PlaybackStatusText") is {} statusText)
                    statusText.Foreground = DesktopVisuals.Brush(0xFFFFFFFFu);
                foreach(string statusBtnName in new[]{"ClosePlaybackButton","CancelNextButton"})
                {
                    if(Access.Get<Button?>(overlay,statusBtnName) is not {} statusBtn) continue;
                    statusBtn.RequestedTheme = ElementTheme.Dark;
                    statusBtn.Foreground = DesktopVisuals.Brush(0xFFFFFFFFu);
                    statusBtn.Background = DesktopVisuals.Brush(0x26FFFFFFu);
                    statusBtn.BorderBrush = DesktopVisuals.Brush(0x66FFFFFFu);
                    statusBtn.BorderThickness = new Thickness(1);
                    statusBtn.CornerRadius = new CornerRadius(10);
                    statusBtn.Padding = new Thickness(14, 6, 14, 6);
                    foreach(string key in new[]{"ButtonForeground","ButtonForegroundPointerOver","ButtonForegroundPressed"})
                        statusBtn.Resources[key] = DesktopVisuals.Brush(0xFFFFFFFFu);
                    statusBtn.Resources["ButtonBackground"] = DesktopVisuals.Brush(0x26FFFFFFu);
                    statusBtn.Resources["ButtonBackgroundPointerOver"] = DesktopVisuals.Brush(0x3EFFFFFFu);
                    statusBtn.Resources["ButtonBackgroundPressed"] = DesktopVisuals.Brush(0x52FFFFFFu);
                    statusBtn.Resources["ButtonBorderBrush"] = DesktopVisuals.Brush(0x66FFFFFFu);
                    statusBtn.Resources["ButtonBorderBrushPointerOver"] = DesktopVisuals.Brush(0x99FFFFFFu);
                    statusBtn.Resources["ButtonBorderBrushPressed"] = DesktopVisuals.Brush(0xB8FFFFFFu);
                    foreach(var tb in UiElements.Descendants(statusBtn).OfType<TextBlock>())
                        tb.Foreground = DesktopVisuals.Brush(0xFFFFFFFFu);
                }
                // Statistics are available from the player context menu.
                Access.Get<Button>(overlay,"PlaybackInfoButton").Visibility=Visibility.Collapsed;
                DesktopContentBounds.Apply(chrome);
                foreach(string name in new[]{"AudioTrack","SubtitleTrack","Speed","Volume"})if(Access.Get<Flyout>(overlay,name+"Flyout").Content is DependencyObject body)DesktopContentBounds.Apply(body);
            }catch(Exception e){Warn(e);}
        }
        static void StyleSliderVisualParts(Slider slider, Brush whiteTrack, Brush glassGroove, Brush whiteThumb, Brush clearBrush)
        {
            slider.ApplyTemplate();
            foreach(var rect in UiElements.Descendants(slider).OfType<Microsoft.UI.Xaml.Shapes.Rectangle>())
            {
                if(rect.Name is "HorizontalTrackRect" or "HorizontalDecreaseRect")
                {
                    rect.Height = 5.5;
                    rect.RadiusX = 2.75;
                    rect.RadiusY = 2.75;
                    rect.Fill = rect.Name == "HorizontalDecreaseRect" ? whiteTrack : glassGroove;
                }
                else if(rect.Name is "VerticalTrackRect" or "VerticalDecreaseRect")
                {
                    rect.Width = 5.5;
                    rect.RadiusX = 2.75;
                    rect.RadiusY = 2.75;
                    rect.Fill = rect.Name == "VerticalDecreaseRect" ? whiteTrack : glassGroove;
                }
            }
            foreach(var thumb in UiElements.Descendants(slider).OfType<Thumb>())
            {
                thumb.Background = clearBrush;
                thumb.BorderBrush = clearBrush;
                foreach(var border in UiElements.Descendants(thumb).OfType<Border>())
                {
                    border.Background = DesktopVisuals.Brush(0x28FFFFFFu);
                    border.BorderBrush = clearBrush;
                    border.CornerRadius = new CornerRadius(11);
                }
                foreach(var dot in UiElements.Descendants(thumb).OfType<Microsoft.UI.Xaml.Shapes.Ellipse>())
                {
                    dot.Fill = whiteThumb;
                    dot.Width = 13;
                    dot.Height = 13;
                }
            }
        }
        void PlaceSubtitle()
        {
            if(placingSubtitle)return;placingSubtitle=true;
            try
            {
                // Honor loading/compact visibility, while keeping a persistent
                // subtitle entry after normal controls return.
                if(Access.Get<System.Collections.IDictionary>(overlay,"_compactVisibility").Count>0)return;
                var subtitle=Access.Get<Button>(overlay,"SubtitleTrackButton");
                var audio=Access.Get<Button>(overlay,"AudioTrackButton");var volume=Access.Get<Button>(overlay,"VolumeButton");
                if(audio.Parent is StackPanel strip&&ReferenceEquals(volume.Parent,strip)&&ReferenceEquals(subtitle.Parent,strip))
                {
                    int at=strip.Children.IndexOf(audio)+1;
                    if(strip.Children.IndexOf(subtitle)!=at){strip.Children.Remove(subtitle);strip.Children.Insert(strip.Children.IndexOf(audio)+1,subtitle);}
                }
                subtitle.Visibility=Visibility.Visible;
            }
            finally{placingSubtitle=false;}
        }
        void PlaceEpisodes()
        {
            if(placingEpisodes)return;placingEpisodes=true;
            try
            {
                var drawer=Access.Get<Border>(overlay,"EpisodeDrawer");
                if(drawer.Visibility!=Visibility.Visible){episodeFlyout?.Hide();return;}
                var button=Access.Get<Button>(overlay,"EpisodeDrawerButton");
                if(!element.IsLoaded||button.ActualWidth<=0||element.XamlRoot==null)return;
                if(episodeFlyout==null)
                {
                    // The original drawer, episode grid and click handlers are
                    // reused inside the same native Flyout as audio/subtitles.
                    if(VisualTreeHelper.GetParent(drawer) is not Panel old)return;
                    old.Children.Remove(drawer);
                    var reference=Access.Get<Flyout>(overlay,"AudioTrackFlyout");
                    episodeFlyout=new Flyout{Content=drawer,Placement=reference.Placement,ShouldConstrainToRootBounds=reference.ShouldConstrainToRootBounds,ShowMode=reference.ShowMode,FlyoutPresenterStyle=PanelPresenter(DesktopTheme.Options,DesktopThemePalette.Resolve(DesktopTheme.Options,true))};
                    PlayerSeasonPanel.Attach(overlay,drawer,episodeFlyout);
                    PlayerMenus.BindEpisodes(overlay,episodeFlyout);
                    episodeFlyout.Closed+=(_,_)=>{
                        try{if(drawer.Visibility==Visibility.Visible)Access.Call(overlay,"CloseEpisodeDrawer");}
                        catch(Exception error){Warn(error);}
                    };
                }
                double width=Math.Min(292,Math.Max(1,element.ActualWidth-32));
                drawer.MinWidth=0;drawer.MaxWidth=width;drawer.Width=width;
                drawer.HorizontalAlignment=HorizontalAlignment.Stretch;drawer.VerticalAlignment=VerticalAlignment.Stretch;
                PlayerSeasonPanel.SizeDrawer(overlay);
                drawer.Margin=new(0);drawer.BorderThickness=new(0);drawer.Background=DesktopVisuals.Brush(0);
                var episodes=Access.Get<GridView>(overlay,"EpisodeGrid");episodes.MaxHeight=Math.Min(PlayerSeasonPanel.OriginalViewportHeight,Math.Max(44,drawer.MaxHeight-116));
                ScrollViewer.SetHorizontalScrollBarVisibility(episodes,ScrollBarVisibility.Disabled);
                if(!episodeFlyout.IsOpen)episodeFlyout.ShowAt(button,new FlyoutShowOptions{ShowMode=FlyoutShowMode.Transient});
            }
            finally{placingEpisodes=false;}
        }
        internal static Style Presenter(DesktopThemeOptions options,DesktopThemePalette p){var style=new Style(typeof(FlyoutPresenter));style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty,ElementTheme.Dark));style.Setters.Add(new Setter(Control.BackgroundProperty,DesktopVisuals.Brush(0xE8131924u)));style.Setters.Add(new Setter(Control.ForegroundProperty,DesktopVisuals.Brush(0xFFFFFFFFu)));style.Setters.Add(new Setter(Control.BorderBrushProperty,DesktopVisuals.Brush(0x36FFFFFFu)));style.Setters.Add(new Setter(Control.BorderThicknessProperty,new Thickness(1)));style.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(12,12,0,12)));style.Setters.Add(new Setter(Control.CornerRadiusProperty,new CornerRadius(20)));return style;}
        static Style PanelPresenter(DesktopThemeOptions options,DesktopThemePalette p){var style=new Style(typeof(FlyoutPresenter));style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty,ElementTheme.Dark));style.Setters.Add(new Setter(Control.BackgroundProperty,DesktopVisuals.Brush(0xE6131924u)));style.Setters.Add(new Setter(Control.ForegroundProperty,DesktopVisuals.Brush(0xFFFFFFFFu)));style.Setters.Add(new Setter(Control.BorderBrushProperty,DesktopVisuals.Brush(0x34FFFFFFu)));style.Setters.Add(new Setter(Control.BorderThicknessProperty,new Thickness(1)));style.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(8)));style.Setters.Add(new Setter(Control.CornerRadiusProperty,new CornerRadius(20)));return style;}
    }
}

