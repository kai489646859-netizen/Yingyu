using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Yingyu.Update;

public static class PlayerMenus
{
    static readonly ConditionalWeakTable<object, State> States = new();
    static readonly ConditionalWeakTable<ContentDialog, Flyout> Tools = new();
    public static void Configure(object overlay) => States.GetValue(overlay, x => new State(x));
    internal static void BindEpisodes(object overlay, Flyout flyout)
    { Configure(overlay); States.GetValue(overlay, _ => throw new InvalidOperationException()).BindEpisodes(flyout); }
    internal static void KeepEpisodePanelAtPointer(object overlay)
    {
        if (States.TryGetValue(overlay, out var state)) state.KeepEpisodePanelAtPointer();
    }

    internal static void CloseTools(object overlay){if(States.TryGetValue(overlay,out var state))state.CloseTools();}
    public static async Task<ContentDialogResult> ShowTools(ContentDialog dialog, object session)
    {
        var overlay = Access.Get<object>(session, "_overlay");
        Configure(overlay);
        return await States.GetValue(overlay, _ => throw new InvalidOperationException()).ShowTools(dialog,session);
    }
    public static void HideTools(ContentDialog dialog)
    {
        if (Tools.TryGetValue(dialog, out var flyout)) flyout.Hide();
        else dialog.Hide();
    }

    sealed class State
    {
        readonly object _overlay;
        readonly FrameworkElement _element;
        readonly List<Menu> _menus = new();
        Menu? _tools;
        bool _attached,_subtitleTools;
        internal State(object overlay)
        {
            _overlay = overlay;
            _element = (FrameworkElement)overlay;
            _element.Loaded += (_, _) => Attach();
            _element.Unloaded += (_, _) => { foreach (var menu in _menus) menu.Close(); };
        }
        void Attach()
        {
            if (_attached) return;
            _attached = true;
            foreach (var name in new[] { "Speed", "AudioTrack", "SubtitleTrack" })
            {
                var button = Access.Get<Button>(_overlay, name + "Button");
                var flyout = Access.Get<Flyout>(_overlay, name + "Flyout");
                var menu = new Menu(this, button, () =>
                {
                    if (!flyout.IsOpen) flyout.ShowAt(button, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
                }, flyout.Hide);
                if (name == "Speed") flyout.Opening += (_, _) =>
                {
                    var panel = flyout.Content as Panel ?? (flyout.Content as ScrollViewer)?.Content as Panel;
                    if (panel is null) return;
                    double current = Access.Get<double>(_overlay, "_currentSpeed");
                    panel.Children.Clear();
                    foreach (double rate in PlaybackSpeedPolicy.UnifiedSpeeds.Reverse())
                    {
                        double r = rate;
                        bool selected = Math.Abs(current - r) < 0.01;
                        var fg = DesktopVisuals.Brush(selected ? 0xFF38BDF8u : 0xFFF4F6FAu);
                        var bg = DesktopVisuals.Brush(selected ? 0x2638BDF8u : 0x00000000u);
                        var hoverBg = DesktopVisuals.Brush(selected ? 0x3838BDF8u : 0x22FFFFFFu);
                        var item = new Button
                        {
                            Content = $"{r:0.##}×",
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            HorizontalContentAlignment = HorizontalAlignment.Left,
                            Padding = new Thickness(12, 7, 12, 7),
                            CornerRadius = new CornerRadius(10),
                            Foreground = fg,
                            Background = bg,
                            BorderThickness = new Thickness(0),
                            FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                        };
                        item.Resources["ButtonForeground"] = fg;
                        item.Resources["ButtonForegroundPointerOver"] = fg;
                        item.Resources["ButtonForegroundPressed"] = fg;
                        item.Resources["ButtonBackground"] = bg;
                        item.Resources["ButtonBackgroundPointerOver"] = hoverBg;
                        item.Resources["ButtonBackgroundPressed"] = hoverBg;
                        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(item, selected ? "当前倍速" : "");
                        item.Click += (_, _) =>
                        {
                            flyout.Hide();
                            Access.Set(_overlay, "_currentSpeed", r);
                            button.Content = Math.Abs(r - 1) < .001 ? "倍速" : $"{r:0.##}×";
                            var evt = _overlay.GetType().GetField("SpeedChanged",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(_overlay) as Delegate;
                            evt?.DynamicInvoke(_overlay, r);
                        };
                        panel.Children.Add(item);
                    }
                };
                if(name=="SubtitleTrack")flyout.Opening+=(_,_)=>
                {
                    var options=Access.Get<StackPanel>(_overlay,"SubtitleTrackOptionsPanel");
                    if(options.Children.OfType<Button>().Any(b=>b.Name=="SubtitleImportEntry"))return;
                    var load=new Button{Name="SubtitleImportEntry",Content="字幕设置与外挂字幕…",HorizontalAlignment=HorizontalAlignment.Stretch};
                    load.Click+=(_,_)=>
                    {
                        flyout.Hide();_subtitleTools=true;
                        if(_tools is not null)Access.Call(_overlay,"DesktopTools_Click",_tools.Button,new RoutedEventArgs());
                    };
                    options.Children.Add(load);
                };
                menu.Bind(flyout);
                _menus.Add(menu);
            }
            var episode = Access.Get<Button>(_overlay, "EpisodeDrawerButton");
            var drawer = Access.Get<Border>(_overlay, "EpisodeDrawer");
            var episodes = new Menu(this, episode, () =>
            {
                if (drawer.Visibility != Visibility.Visible)
                    Access.Call(_overlay, "EpisodeDrawerButton_Click", episode, new RoutedEventArgs());
            }, () => { if (drawer.Visibility == Visibility.Visible) Access.Call(_overlay, "CloseEpisodeDrawer"); });
            episodes.Track(drawer);
            _menus.Add(episodes);
            var toolsButton = Descendants(_element).OfType<Button>().SingleOrDefault(b => b.Content is string label && label == "更多");
            if (toolsButton != null)
            {
                _tools = new Menu(this, toolsButton,
                    () => Access.Call(_overlay, "DesktopTools_Click", toolsButton, new RoutedEventArgs()), () => { },
                    closeDelayMs: 1500);
                _menus.Add(_tools);
            }
            else PlaybackTransport.Write("Warning", "Playback.Menu", "更多按钮暂未找到，保留原点击入口。 ");
            // Existing volume hover remains responsible for its own popup.
            // Attach side floating Screenshot (left-center) and Lock (right-center)
            // buttons directly to ChromeLayer to match Android player ergonomics.
            if (Access.Get<Grid?>(_overlay, "ChromeLayer") is { } chrome)
            {
                int rowSpan = Math.Max(1, chrome.RowDefinitions.Count);
                int colSpan = Math.Max(1, chrome.ColumnDefinitions.Count);
                if (!chrome.Children.OfType<FrameworkElement>().Any(c => c.Name == "DesktopScreenshotButton"))
                {
                    var shot = PlayerScreenshot.CreateToolbarButton(_overlay);
                    Grid.SetRow(shot, 0); Grid.SetColumn(shot, 0);
                    Grid.SetRowSpan(shot, rowSpan); Grid.SetColumnSpan(shot, colSpan);
                    chrome.Children.Add(shot);
                }
                if (!chrome.Children.OfType<FrameworkElement>().Any(c => c.Name == "DesktopLockButton"))
                {
                    var lockBtn = PlayerLock.CreateToolbarButton(_overlay);
                    Grid.SetRow(lockBtn, 0); Grid.SetColumn(lockBtn, 0);
                    Grid.SetRowSpan(lockBtn, rowSpan); Grid.SetColumnSpan(lockBtn, colSpan);
                    chrome.Children.Add(lockBtn);
                }
            }
            var next=Access.Get<Button>(_overlay,"NextButton");
            if((VisualTreeHelper.GetParent(next)??next.Parent) is StackPanel transport)
            {
                var featured=new ToggleButton{Name="FeaturedDanmakuButton"};
                DanmakuToolbarIcon.Configure(featured);
                ToolTipService.SetToolTip(featured,"精选弹幕：减少重复和过密的滚动弹幕");
                PlayerDanmaku.AttachFeatured(_overlay,featured);
                var button=new Button{Name="DanmakuButton"};
                DanmakuToolbarIcon.Configure(button);
                ToolTipService.SetToolTip(button,"弹幕设置");Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,"弹幕设置");
                var panel=new StackPanel{Spacing=8,Width=360};
                var scroll=new ScrollViewer{Content=panel,MaxHeight=480,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
                var flyout=new Flyout{Content=scroll,Placement=FlyoutPlacementMode.TopEdgeAlignedLeft};
                flyout.Opening+=(_,_)=>{panel.Width=Math.Max(180,Math.Min(360,_element.ActualWidth-72));panel.Children.Clear();panel.Children.Add(PlayerDanmaku.OverlayMenu(_overlay));scroll.Height=Math.Max(100,Math.Min(410,_element.ActualHeight-150));};
                NativeDolby.Popup(_overlay,flyout);PlayerDesktopStyle.StyleTools(flyout);
                void Open(){if(!flyout.IsOpen)flyout.ShowAt(button,new FlyoutShowOptions{ShowMode=FlyoutShowMode.Transient});}
                button.Click+=(_,_)=>Open();
                var menu=new Menu(this,button,Open,flyout.Hide);menu.Bind(flyout);_menus.Add(menu);
                int after=transport.Children.IndexOf(next)+1;transport.Children.Insert(after,featured);transport.Children.Insert(after+1,button);
            }
            Access.Get<Flyout>(_overlay, "VolumeFlyout").Opened += (_, _) => CloseOthers(null);
        }
        void CloseOthers(Menu? active)
        {
            foreach (var menu in _menus) if (menu != active) menu.Close();
            if (active != null) Access.Get<Flyout>(_overlay, "VolumeFlyout").Hide();
        }
        internal void KeepEpisodePanelAtPointer()
            => _menus.Single(m => m.Button.Name == "EpisodeDrawerButton").KeepAtPointer();

        internal void BindEpisodes(Flyout flyout)
        {
            Attach();
            _menus.Single(m => ReferenceEquals(m.Button, Access.Get<Button>(_overlay,"EpisodeDrawerButton"))).Bind(flyout);
        }
        internal void CloseTools()=>_tools?.Close();
        internal Task<ContentDialogResult> ShowTools(ContentDialog dialog,object session)
        {
            Attach();
            var result = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dialog.Content is not UIElement content) return ModalProtection.Show(dialog);
            PlayerDesktopStyle.GroupTools(content);SubtitlePlacement.Tools(_overlay,content);
            dialog.Content = null;
            bool subtitlesFirst=_subtitleTools;_subtitleTools=false;
            content=AndroidPlayerTools.Build(session,_overlay,content,subtitlesFirst);
            if (_tools == null){dialog.Content=content;return ModalProtection.Show(dialog);}
            var flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
            NativeDolby.Popup(_overlay,flyout);
            PlayerDesktopStyle.StyleTools(flyout);
            Tools.Add(dialog, flyout);
            _tools.Bind(flyout);
            flyout.Closed += (_, _) =>
            {
                flyout.Content = null;
                Tools.Remove(dialog);
                result.TrySetResult(ContentDialogResult.None);
            };
            try
            {
                CloseOthers(_tools);
                var showOptions = new FlyoutShowOptions
                {
                    ShowMode = FlyoutShowMode.Transient,
                    Placement = FlyoutPlacementMode.TopEdgeAlignedRight,
                };
                if (_tools.Button.ActualWidth > 0)
                    showOptions.Position = new Windows.Foundation.Point(_tools.Button.ActualWidth + 32, -6);
                flyout.ShowAt(_tools.Button, showOptions);
                _tools.CloseSoon();
            }
            catch
            {
                _tools.Unbind();
                Tools.Remove(dialog);
                dialog.Content = content;
                return ModalProtection.Show(dialog);
            }
            return result.Task;
        }
        static IEnumerable<DependencyObject> Descendants(DependencyObject node)
        {
            yield return node;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in Descendants(VisualTreeHelper.GetChild(node, i))) yield return child;
        }

        sealed class Menu
        {
            readonly State _state;
            readonly Action _open;
            Action _close;
            readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
            bool _buttonHover, _panelHover;
            Windows.Foundation.Point? _heldPointer;
            FrameworkElement? _panel;
            Flyout? _flyout;
            internal Button Button { get; }
            internal Menu(State state, Button button, Action open, Action close, int closeDelayMs = 180)
            {
                _state = state; Button = button; _open = open; _close = close;
                _timer = button.DispatcherQueue.CreateTimer();
                _timer.IsRepeating = false;
                _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(180, closeDelayMs));
                _timer.Tick += (_, _) =>
                {
                    // Keep the panel open while interacting with nested ComboBoxes, captured Sliders,
                    // or focused TextBoxes / NumberBoxes inside the tools panel.
                    if (_panel != null && (Descendants(_panel).OfType<ComboBox>().Any(b => b.IsDropDownOpen)
                        || Descendants(_panel).OfType<Control>().Any(c => c is TextBox or NumberBox && c.FocusState != FocusState.Unfocused)
                        || Descendants(_panel).OfType<UIElement>().Any(e => e.PointerCaptures is { Count: > 0 })))
                    { _timer.Start(); return; }
                    if (_flyout?.IsOpen == true)
                    {
                        _buttonHover=PlayerMenuPointer.Contains(Button);
                        _panelHover=PlayerMenuPointer.Contains(_panel);
                    }
                    if (_heldPointer is { } held && PlayerMenuPointer.ScreenPosition() != held)
                        _heldPointer = null;
                    if (!_buttonHover && !_panelHover && _heldPointer is null) Close();
                    else _timer.Start();
                };
                button.PointerEntered += (_, e) =>
                {
                    if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch || !button.IsEnabled) return;
                    _buttonHover = true; _timer.Stop();
                    _state.CloseOthers(this);
                    Access.Call(_state._overlay, "ShowControlsTemporarily");
                    if (_flyout?.IsOpen != true) _open();
                    if (_flyout?.IsOpen == true) _timer.Start();
                };
                button.PointerExited += (_, _) => { _buttonHover = false; CloseSoon(); };
            }
            // A layout change can move the panel away from a stationary cursor.
            // Keep it open until the pointer actually moves again.
            internal void KeepAtPointer()
            {
                if (PlayerMenuPointer.Contains(_panel))
                    _heldPointer = PlayerMenuPointer.ScreenPosition();
            }

            internal void Bind(Flyout flyout)
            {
                Unbind();
                _flyout = flyout; _close = flyout.Hide;
                flyout.Opened += Opened;
                flyout.Closed += Closed;
            }
            internal void Unbind()
            {
                if (_flyout != null) { _flyout.Opened -= Opened; _flyout.Closed -= Closed; _flyout = null; }
                Untrack();
            }
            void Opened(object? sender, object args)
            {
                _state.CloseOthers(this);
                DependencyObject? node = _flyout!.Content as DependencyObject;
                while (node != null)
                {
                    if (node is FlyoutPresenter presenter) { Track(presenter); break; }
                    node = VisualTreeHelper.GetParent(node);
                }
                CloseSoon();
            }
            void Closed(object? sender, object args)
            {
                _timer.Stop(); _panelHover = false; _heldPointer = null; Untrack();
            }
            internal void Track(FrameworkElement panel)
            {
                Untrack(); _panel = panel;
                panel.PointerEntered += Enter;
                panel.PointerExited += Exit;
            }
            void Untrack()
            {
                if (_panel == null) return;
                _panel.PointerEntered -= Enter; _panel.PointerExited -= Exit; _panel = null;
            }
            void Enter(object sender, PointerRoutedEventArgs e) { _panelHover = true; _timer.Start(); }
            void Exit(object sender, PointerRoutedEventArgs e)
            {
                if (_panel != null)
                {
                    var point = e.GetCurrentPoint(_panel).Position;
                    if (point.X >= 0 && point.Y >= 0 && point.X <= _panel.ActualWidth && point.Y <= _panel.ActualHeight) return;
                }
                _panelHover = false; CloseSoon();
            }
            internal void CloseSoon() { _timer.Stop(); if (_flyout?.IsOpen == true || !_buttonHover && !_panelHover) _timer.Start(); }
            internal void Close() { _timer.Stop(); _panelHover = false; _heldPointer = null; _close(); }
        }
    }
}
