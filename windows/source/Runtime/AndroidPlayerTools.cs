using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Richasy.MpvKernel.Core;

namespace Yingyu.Update;

// Android menu.dart order; original desktop actions retain their event handlers.
internal static class AndroidPlayerTools
{
    static readonly ConditionalWeakTable<object, AudioState> Audio = new();
    static readonly ConditionalWeakTable<object, PictureState> Pictures = new();
    sealed class PictureState
    {
        internal int Generation, PendingGeneration;
        internal double Brightness, Shadows;
        internal Task Pending = Task.CompletedTask;
    }

    internal static async Task WaitForPictureMenu(object session, int generation)
    {
        if (!Pictures.TryGetValue(session, out var picture)) return;
        while (picture.PendingGeneration == generation)
        {
            var pending = picture.Pending;
            await pending;
            if (ReferenceEquals(pending, picture.Pending)) return;
        }
    }
    sealed class AudioState { internal int Generation; internal string? Written; internal int Mode; }
    internal static UIElement Build(object session, object overlay, UIElement original,bool subtitlesFirst=false)
        => new Menu(session, overlay, original,subtitlesFirst).Root;

    internal static void RestoreAudioBalance(object session)
    {
        int desired = DesktopTheme.Options.AudioBalanceMode;
        if (desired is <= 0 or > 3) return;
        try
        {
            if (Access.Get<MpvClient?>(session, "_mpvClient") is not { IsDisposed: false } client) return;
            int gen = Access.Get<int>(session, "_mediaGeneration");
            var state = Audio.GetOrCreateValue(session);
            if (state.Generation == gen && state.Mode == desired) return;
            if (PlaybackTransport.Get(client, "audio-out-params/format").StartsWith("spdif", StringComparison.OrdinalIgnoreCase)) return;
            string before = PlaybackTransport.Get(client, "af");
            var prior = Menu.Filters(before);
            var other = prior.Where(f => !f.StartsWith("@yingyu_balance:", StringComparison.Ordinal)).ToList();
            var p = desired switch { 1 => ("0.125", "2", "1.4", "300"), 2 => ("0.09", "3", "2", "350"), _ => ("0.063", "5", "2.4", "450") };
            string graph = $"acompressor=threshold={p.Item1}:ratio={p.Item2}:attack=8:release={p.Item4}:makeup={p.Item3}:knee=2.828:link=maximum:detection=rms,alimiter=limit=0.94:attack=5:release=80:level=false:latency=true";
            other.Add($"@yingyu_balance:lavfi=graph=%{Encoding.UTF8.GetByteCount(graph)}%{graph}");
            if (PlaybackTransport.Set(client, "file-local-options/af", string.Join(',', other)) >= 0)
            {
                state.Generation = gen;
                state.Written = PlaybackTransport.Get(client, "af");
                state.Mode = desired;
            }
        }
        catch { }
    }

    sealed class Menu
    {
        readonly object session, overlay;
        readonly MpvClient client;
        readonly int generation;
        readonly FrameworkElement element;
        readonly StackPanel body = new() { Spacing=6, Padding=new Thickness(0,0,12,4) };
        readonly StackPanel footer = new() { Spacing=6, Margin=new Thickness(0,0,12,0), Visibility=Visibility.Collapsed };
        readonly TextBlock title = new() { Text="播放器菜单",FontSize=14,TextWrapping=TextWrapping.Wrap };
        readonly TextBlock status = new() { FontSize=13,TextWrapping=TextWrapping.Wrap };
        readonly Button back = new() { Content="返回",Visibility=Visibility.Collapsed,MinWidth=64 };
        readonly List<(string Label,UIElement View)> pages = new();
        readonly List<UIElement> originalStatus = new();
        internal Grid Root { get; } = new() { MinWidth=0,MaxWidth=360,RowSpacing=6,Margin=new(0),RequestedTheme=ElementTheme.Dark };
        void SyncFooterVisibility()
        {
            bool anyText = !string.IsNullOrWhiteSpace(status.Text)
                || originalStatus.OfType<TextBlock>().Any(t => !string.IsNullOrWhiteSpace(t.Text));
            footer.Visibility = anyText ? Visibility.Visible : Visibility.Collapsed;
        }
        bool Current => client is {IsDisposed:false} && generation==Access.Get<int>(session,"_mediaGeneration")
            && ReferenceEquals(client,Access.Get<MpvClient?>(session,"_mpvClient"))
            && !(bool)session.GetType().GetProperty("_isClosing",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.GetValue(session)!;
        internal Menu(object session,object overlay,UIElement original,bool subtitlesFirst)
        {
            this.session=session;this.overlay=overlay;client=Access.Get<MpvClient>(session,"_mpvClient");generation=Access.Get<int>(session,"_mediaGeneration");element=(FrameworkElement)overlay;
            Root.Width=Math.Max(1,Math.Min(348,element.ActualWidth-72));
            double availableHeight = element.ActualHeight > 260 ? element.ActualHeight : 720;
            Root.MaxHeight=Math.Max(220,Math.Min(640,availableHeight-76));
            Root.RowDefinitions.Add(new(){Height=GridLength.Auto});Root.RowDefinitions.Add(new(){Height=new(1,GridUnitType.Star)});Root.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var header=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12,Margin=new Thickness(0,0,12,0)};header.Children.Add(back);header.Children.Add(title);Root.Children.Add(header);
            var scroll=new ScrollViewer{Content=body,MaxHeight=Math.Max(180,Math.Min(580,availableHeight-116)),VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};Grid.SetRow(scroll,1);Root.Children.Add(scroll);
            footer.Children.Add(status);Grid.SetRow(footer,2);Root.Children.Add(footer);
            status.RegisterPropertyChangedCallback(TextBlock.TextProperty,(_, _)=>SyncFooterVisibility());
            var source=new List<UIElement>();
            void Extract(UIElement view)
            {
                if(view is ScrollViewer{Content:UIElement child}){((ScrollViewer)view).Content=null;Extract(child);}
                else if(view is StackPanel panel){var entries=panel.Children.ToArray();panel.Children.Clear();foreach(var item in entries)Extract(item);}
                else if(view is Expander expander && expander.Header?.ToString()!="字幕位置" && expander.Content is UIElement content){expander.Content=null;Extract(content);}
                else source.Add(view);
            }
            Extract(original);
            var intro=Pane();var subtitles=Pane();var extras=Pane();var windows=Pane();var information=Pane();UIElement? position=null;
            int section=0;
            foreach(var item in source)
            {
                string text=item switch{Button b=>b.Content?.ToString()??"",NumberBox n=>n.Header?.ToString()??"",ComboBox c=>c.Header?.ToString()??"",TextBlock label=>label.Text,_=>""};
                if(item is Expander e&&e.Header?.ToString()=="字幕位置"){position=e;e.IsExpanded=true;continue;}
                if(item is NumberBox&&text.StartsWith("字幕",StringComparison.Ordinal))continue;
                if(item is NumberBox skipNumber && (text.Contains("片头") || text.Contains("片尾")))
                {
                    intro.Children.Add(SkipTimeEditor.Build(skipNumber,text.Contains("片尾"),()=>
                    {
                        if(!Current)throw new InvalidOperationException("播放会话已改变，请重新打开菜单。");
                        var raw=Read("time-pos");
                        if(!double.TryParse(raw,NumberStyles.Float,CultureInfo.InvariantCulture,out double current)||!double.IsFinite(current)||current<0)
                            current=Access.Get<double>(session,"_position");
                        return (current,Access.Get<double>(session,"_duration"));
                    },message=>status.Text=message));section=1;continue;
                }
                if(item is Button actionButton){StyleRow(actionButton);string category=text.Contains("字幕")?"desktop-subtitles":text.Contains("跳过")?"intro-save":text.Contains("定时")?"sleep":text.Contains("窗口")?"window":"desktop-action";actionButton.Click+=(_,_)=>PlaybackFeatureLog.Write(session,category,"requested");}
                if(item is Button save && text=="记住本剧跳过时间")
                {
                    save.Content="保存片头片尾";
                    save.HorizontalAlignment=HorizontalAlignment.Stretch;
                    save.HorizontalContentAlignment=HorizontalAlignment.Center;
                    save.MinHeight=42;
                    save.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;
                    save.Background=DesktopVisuals.Brush(0xFF5059BD);
                    save.Foreground=DesktopVisuals.Brush(0xFFFFFFFF);
                    save.Resources["ButtonBackgroundPointerOver"]=DesktopVisuals.Brush(0xFF5C66CF);
                    save.Resources["ButtonBackgroundPressed"]=DesktopVisuals.Brush(0xFF414AA3);
                    intro.Children.Add(save);
                    section=1;
                    continue;
                }
                if(item is TextBlock metadata&&text.StartsWith("播放信息",StringComparison.Ordinal))metadata.Text="片源信息（服务器提供）\n"+text;
                if(text.Contains("片头")||text.Contains("片尾")||text.Contains("本剧"))section=1;
                else if(text.Contains("睡眠")||text.Contains("定时")||text.Contains("窗口"))section=2;
                else if(text.StartsWith("播放信息")||text.Contains("实时解码"))section=3;
                if(item is TextBlock t&&string.IsNullOrEmpty(t.Text)){originalStatus.Add(item);continue;}
                (text.Contains("窗口")?windows:section switch{0=>subtitles,1=>intro,2=>extras,_=>information}).Children.Add(item);
            }
            foreach(var item in originalStatus)
            {
                footer.Children.Add(item);
                if(item is TextBlock tb)tb.RegisterPropertyChangedCallback(TextBlock.TextProperty,(_, _)=>SyncFooterVisibility());
            }
            SyncFooterVisibility();
            var outputFact=new TextBlock{TextWrapping=TextWrapping.Wrap};information.Children.Insert(0,outputFact);information.Loaded+=(_,_)=>{if(Current)outputFact.Text="当前播放方式："+MediaNotice.PlaybackMessage(session,NetworkBluray.MenuTitles(session).Count>0);};
            var autoSkipToggle = new ToggleSwitch
            {
                Header = "跳过方式（默认自动，关闭则为仅手动点击）",
                OnContent = "自动跳过",
                OffContent = "仅手动点击",
                IsOn = DesktopTheme.Options.AutoSkipIntroCredits,
            };
            autoSkipToggle.Toggled += (_, _) =>
            {
                DesktopTheme.SaveOptions(DesktopTheme.Options with { AutoSkipIntroCredits = autoSkipToggle.IsOn });
                status.Text = autoSkipToggle.IsOn ? "片头片尾已设为自动跳过（开播直跳 + 片尾 3 秒确认）" : "片头片尾已设为仅手动点击跳过";
            };
            intro.Children.Insert(0, autoSkipToggle);
            pages.Add(("片头片尾",intro));
            pages.Add(("章节选择",Chapters()));
            pages.Add(("弹幕",PlayerDanmaku.Menu(session)));
            subtitles.Children.Insert(0,Action("选择本地字幕文件…",()=>DesktopSubtitles.Pick(session)));
            subtitles.Children.Insert(1,new TextBlock{Text="也可将字幕文件直接拖入播放画面",FontSize=12,TextWrapping=TextWrapping.Wrap});
            subtitles.Children.Insert(2,Action("在线字幕搜索…",()=>DesktopSubtitles.Search(session)));
            subtitles.Children.Add(new Expander{Header="字幕延迟",HorizontalAlignment=HorizontalAlignment.Stretch,Content=Adjustment("sub-delay","_liveSubtitleDelay",-3600,3600,0.1,0,"字幕延迟（秒；正数晚出现）",new[]{-1d,-.1,.1,1})});
            if(position!=null)subtitles.Children.Add(position);
            subtitles.Children.Add(new Expander{Header="字幕大小",HorizontalAlignment=HorizontalAlignment.Stretch,Content=Adjustment("sub-scale","_liveSubtitleScale",.6,2,.1,1,"字幕大小（倍）",new[]{-.1,.1})});
            subtitles.Children.Add(new Expander{Header="字幕样式与 HDR 防刺眼",HorizontalAlignment=HorizontalAlignment.Stretch,Content=SubtitleStylePanel()});
            pages.Add(("画面明暗",Picture()));pages.Add(("音量均衡",Balance()));
            pages.Add(("音频同步",Adjustment("audio-delay",null,-10,10,.05,0,
                "音频延迟（秒，正数使声音延后）",new[]{-.5,-.05,.05,.5})));
            if(NetworkBluray.MenuTitles(session).Count>0)pages.Add(("原盘播放",Disc()));
            pages.Insert(0,("字幕",subtitles));
            if(extras.Children.Count>0)pages.Add(("定时停止",extras));
            if(windows.Children.Count>0)pages.Add(("窗口",windows));
            pages.Add(("跳到指定时间",TimeJump()));
            back.Click+=(_,_)=>Home();Home();
            if(subtitlesFirst)
            {
                var entry=pages.FirstOrDefault(p=>p.Label=="字幕");
                if(entry.View is not null){body.Children.Clear();title.Visibility=Visibility.Visible;title.Text=entry.Label;back.Visibility=Visibility.Visible;body.Children.Add(entry.View);}
            }
        }
        UIElement SubtitleStylePanel()
        {
            var pane = Pane();
            var opts = DesktopTheme.Options.Validate();
            void ApplyAndSave(DesktopThemeOptions next)
            {
                var normalized = next.Validate();
                DesktopTheme.SaveOptions(normalized);
                if (Current) PlayerPresentation.ApplySubtitleStyle(client, normalized);
                status.Text = "字幕样式已实时生效";
            }
            var opacity = new ComboBox { Header = "透明度", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var label in new[] { "100%（不透明）", "85%", "70%（推荐 HDR）", "55%", "40%" }) opacity.Items.Add(label);
            opacity.SelectedIndex = Math.Max(0, Array.IndexOf(DesktopThemeOptions.SubtitleOpacityChoices, opts.SubtitleOpacityPercent));
            opacity.SelectionChanged += (_, _) =>
            {
                if (opacity.SelectedIndex >= 0 && opacity.SelectedIndex < DesktopThemeOptions.SubtitleOpacityChoices.Length)
                    ApplyAndSave(DesktopTheme.Options with { SubtitleOpacityPercent = DesktopThemeOptions.SubtitleOpacityChoices[opacity.SelectedIndex] });
            };
            pane.Children.Add(opacity);

            var color = new ComboBox { Header = "亮度与色彩", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var label in new[] { "纯白", "柔白 85%（防刺眼）", "护眼灰白 70%", "暖柔黄" }) color.Items.Add(label);
            color.SelectedIndex = opts.SubtitleColorPreset;
            color.SelectionChanged += (_, _) =>
            {
                if (color.SelectedIndex >= 0)
                    ApplyAndSave(DesktopTheme.Options with { SubtitleColorPreset = color.SelectedIndex });
            };
            pane.Children.Add(color);

            var peak = new ComboBox { Header = "HDR 字幕峰值限制", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var label in new[] { "自动", "300 nit", "203 nit（推荐）", "150 nit（暗室护眼）" }) peak.Items.Add(label);
            peak.SelectedIndex = Math.Max(0, Array.IndexOf(DesktopThemeOptions.SubtitleHdrPeakChoices, opts.SubtitleHdrPeak));
            peak.SelectionChanged += (_, _) =>
            {
                if (peak.SelectedIndex >= 0 && peak.SelectedIndex < DesktopThemeOptions.SubtitleHdrPeakChoices.Length)
                    ApplyAndSave(DesktopTheme.Options with { SubtitleHdrPeak = DesktopThemeOptions.SubtitleHdrPeakChoices[peak.SelectedIndex] });
            };
            pane.Children.Add(peak);
            return pane;
        }
        static StackPanel Pane()=>new(){Spacing=12};
        static void StyleRow(Button button)
        {
            button.Background=DesktopVisuals.Brush(0);button.BorderThickness=new(0);button.CornerRadius=new(5);button.Padding=new(10,8,10,8);button.MinHeight=34;button.FontSize=13;
            button.Resources["ButtonBackgroundPointerOver"]=DesktopVisuals.Brush(0xFF40444D);button.Resources["ButtonBackgroundPressed"]=DesktopVisuals.Brush(0xFF4C515D);
        }
        string Read(string key){if(!Current)throw new InvalidOperationException("播放会话已改变，请重新打开菜单。");return PlaybackTransport.Get(client,key);}
        static bool Equal(string a,string b)=>a==b||double.TryParse(a,NumberStyles.Float,CultureInfo.InvariantCulture,out var x)&&double.TryParse(b,NumberStyles.Float,CultureInfo.InvariantCulture,out var y)&&double.IsFinite(x)&&double.IsFinite(y)&&Math.Abs(x-y)<.0001;
        void Write(string key,string value,bool fileLocal=false)
        {
            string before=Read(key);string property=fileLocal?"file-local-options/"+key:key;
            try{if(PlaybackTransport.Set(client,property,value)<0||!Equal(Read(key),value))throw new InvalidOperationException("播放器未确认该设置。");PlaybackFeatureLog.Write(session,"set-"+key,"readback-confirmed",double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?n:null);}
            catch{if(Current&&(PlaybackTransport.Set(client,property,before)<0||!Equal(Read(key),before)))throw new InvalidOperationException("设置恢复未被确认，请退出本次播放后重试。");throw;}
        }
        Button Action(string label,Func<Task> action)
        {
            var button=new Button{Content=label,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Left};StyleRow(button);
            button.Click+=async(_,_)=>{if(!button.IsEnabled)return;button.IsEnabled=false;long began=Environment.TickCount64;string pane=title.Text switch{"章节选择"=>"chapters","字幕延迟"=>"subtitle-delay","字幕大小"=>"subtitle-size","字幕位置"=>"subtitle-position","原盘播放"=>"disc-list","画面明暗"=>"picture","音量均衡"=>"audio-balance",_=>"menu"};try{if(!Current)throw new InvalidOperationException("播放会话已改变。");PlaybackFeatureLog.Write(session,pane,"started");await action();PlaybackFeatureLog.Write(session,pane,"accepted",Environment.TickCount64-began);}catch(Exception e){status.Text=e is InvalidOperationException?e.Message:"操作未完成，请重新打开菜单。";PlaybackFeatureLog.Write(session,pane,"failed",Environment.TickCount64-began,e.GetType().Name);}finally{button.IsEnabled=Current;}};return button;
        }
        void Home()
        {
            body.Children.Clear();status.Text="";title.Visibility=Visibility.Visible;title.Text="播放设置";back.Visibility=Visibility.Collapsed;
            var screenshot=Action("截取当前画面",async ()=>
            {
                PlayerMenus.CloseTools(overlay);
                await PlayerScreenshot.Save(session,generation);
            });
            screenshot.IsEnabled=PlayerScreenshot.Available(session);
            body.Children.Add(screenshot);
            bool filled=PlayerPresentation.IsFillScreen(client);
            var fillBtn=Action(filled?"画面比例：铺满（点击还原原比例）":"画面比例：完整（点击原比例铺满）",()=>
            {
                bool nowFilled=PlayerPresentation.ToggleFillScreen(client);
                status.Text=nowFilled?"已按原比例放大铺满屏幕（不拉伸变形）":"已恢复完整原比例显示";
                Home();
                return Task.CompletedTask;
            });
            body.Children.Add(fillBtn);
            if(DesktopTheme.Options.PictureInPictureEnabled)
            {
                bool inPip=PlayerPresentation.IsPictureInPicture(element);
                body.Children.Add(Action(inPip?"退出画中画小窗":"画中画置顶小窗",()=>
                {
                    PlayerMenus.CloseTools(overlay);
                    PlayerPresentation.TogglePictureInPicture(element);
                    return Task.CompletedTask;
                }));
            }
            body.Children.Add(Action("播放诊断详情  ›",()=>
            {
                body.Children.Clear();title.Text="播放诊断详情";back.Visibility=Visibility.Visible;
                var snapshot=new TextBlock{Text=PlayerMediaInfo.Snapshot(session),
                    TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true};
                var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
                buttons.Children.Add(Action("刷新",()=>
                {
                    snapshot.Text=PlayerMediaInfo.Snapshot(session);
                    status.Text="";
                    return Task.CompletedTask;
                }));
                buttons.Children.Add(Action("复制技术信息",()=>
                {
                    var data=new Windows.ApplicationModel.DataTransfer.DataPackage();
                    data.SetText(PlayerMediaInfo.TechnicalSnapshot(session));
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    status.Text="已复制播放技术信息";
                    return Task.CompletedTask;
                }));
                body.Children.Add(buttons);body.Children.Add(snapshot);
                return Task.CompletedTask;
            }));
            var grid=new Grid{ColumnSpacing=8,RowSpacing=6};grid.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            int index=0;
            int activeBalance = Audio.TryGetValue(session, out var aState) && aState.Generation == generation
                ? aState.Mode
                : DesktopTheme.Options.AudioBalanceMode;
            var picState = Pictures.TryGetValue(session, out var pState) && pState.Generation == generation ? pState : null;
            foreach(var page in pages)
            {
                var entry=page;
                (string? badge, bool active) = entry.Label switch
                {
                    "音量均衡" => activeBalance switch
                    {
                        1 => ("轻柔均衡", true),
                        2 => ("标准均衡", true),
                        3 => ("夜间模式", true),
                        _ => ((string?)"原始声音", false),
                    },
                    "画面明暗" => picState is not null && (picState.Brightness > 0 || picState.Shadows > 0)
                        ? ($"+{picState.Brightness:0}% / +{picState.Shadows:0}%", true)
                        : (null, false),
                    "片头片尾" => (DesktopTheme.Options.AutoSkipIntroCredits ? "自动跳过" : "仅手动", DesktopTheme.Options.AutoSkipIntroCredits),
                    _ => (null, false),
                };
                var button=Action(entry.Label,()=>{body.Children.Clear();title.Visibility=Visibility.Visible;title.Text=entry.Label;back.Visibility=Visibility.Visible;body.Children.Add(entry.View);return Task.CompletedTask;});
                var tileStack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                tileStack.Children.Add(new TextBlock
                {
                    Text = entry.Label,
                    FontSize = 13,
                    FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = DesktopVisuals.Brush(active ? 0xFF38BDF8u : 0xFFEAEFF8u),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
                if (!string.IsNullOrEmpty(badge))
                {
                    tileStack.Children.Add(new TextBlock
                    {
                        Text = badge,
                        FontSize = 11,
                        FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = DesktopVisuals.Brush(active ? 0xFF38BDF8u : 0x99FFFFFFu),
                        HorizontalAlignment = HorizontalAlignment.Center,
                    });
                }
                button.Content = tileStack;
                button.MinHeight=46;button.Padding=new Thickness(8,6,8,6);button.HorizontalContentAlignment=HorizontalAlignment.Center;
                button.CornerRadius = new(10);
                var colors = ReferenceSurfaces.Palette(button);
                DesktopLiquidGlass.Apply(button, colors, active ? GlassButtonVariant.Selected : GlassButtonVariant.Neutral, dark: true);
                int row=index/2;if(row>=grid.RowDefinitions.Count)grid.RowDefinitions.Add(new(){Height=GridLength.Auto});Grid.SetRow(button,row);Grid.SetColumn(button,index++%2);grid.Children.Add(button);
            }
            body.Children.Add(grid);
        }
        UIElement Adjustment(string property,string? field,double min,double max,double step,double reset,string caption,double[] deltas)
        {
            var pane=Pane();var value=new TextBlock{TextWrapping=TextWrapping.Wrap};pane.Children.Add(value);
            NumberBox? editor=null;bool painting=false;
            double Get(){if(!double.TryParse(Read(property),NumberStyles.Float,CultureInfo.InvariantCulture,out var n)||!double.IsFinite(n))throw new InvalidOperationException("等待轨道就绪后再调整。");return n;}
            void Set(double n){n=Math.Clamp(n,min,max);Write(property,n.ToString("0.###",CultureInfo.InvariantCulture),field==null);if(field!=null)Access.Set(session,field,n);value.Text=caption+"："+Get().ToString("0.##",CultureInfo.InvariantCulture);if(editor!=null){painting=true;try{editor.Value=Get();}finally{painting=false;}}}
            var steps=new Grid{ColumnSpacing=6};int stepColumn=0;
            foreach(double delta in deltas){double d=delta;steps.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});var change=Action((d>0?"+":"")+d.ToString("0.##",CultureInfo.InvariantCulture),()=>{Set(Get()+d);return Task.CompletedTask;});change.MinWidth=0;change.Padding=new(4,6,4,6);change.HorizontalContentAlignment=HorizontalAlignment.Center;Grid.SetColumn(change,stepColumn++);steps.Children.Add(change);}pane.Children.Add(steps);
            pane.Children.Add(Action("恢复默认",()=>{Set(reset);return Task.CompletedTask;}));
            var number=new NumberBox{Header=caption,Minimum=min,Maximum=max,SmallChange=step,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline};
            editor=number;
            try{number.Value=Get();value.Text=caption+"："+number.Value.ToString("0.##",CultureInfo.InvariantCulture);}catch(InvalidOperationException e){value.Text=e.Message;}
            number.ValueChanged+=(_,e)=>{if(painting||!double.IsFinite(e.NewValue))return;try{Set(e.NewValue);}catch(Exception error){status.Text=error.Message;PlaybackFeatureLog.Write(session,"set-"+property,"failed",null,error.GetType().Name);painting=true;try{if(Current)number.Value=Get();}catch(Exception){}finally{painting=false;}}};pane.Children.Add(number);return pane;
        }
        UIElement TimeJump()
        {
            var pane=Pane();var input=new TextBox{Header="时间（时:分:秒 或 分:秒）",PlaceholderText="01:23:45"};pane.Children.Add(input);
            pane.Children.Add(Action("跳转",async()=>{
                double duration=Access.Get<double>(session,"_duration");
                if(!DesktopTime.TryParse(input.Text,out var seconds)||!double.IsFinite(duration)||duration<=0||seconds>duration)throw new InvalidOperationException("请输入影片时长内的有效时间。");
                await (Task)Access.Call(session,"SeekAsync",seconds)!;status.Text="已请求定位到 "+PlayerInfoData.Clock(seconds);
            }));return pane;
        }
        UIElement Chapters()
        {
            var pane=Pane();var list=new StackPanel{Spacing=4};pane.Children.Add(list);
            void Refresh()
            {
                list.Children.Clear();var chapters=new List<(string,double)>();
                if(int.TryParse(Read("chapter-list/count"),out var count)&&count is >0 and <=2048)for(int i=0;i<count;i++)if(double.TryParse(Read($"chapter-list/{i}/time"),NumberStyles.Float,CultureInfo.InvariantCulture,out var time)&&double.IsFinite(time)&&time>=0)chapters.Add((Read($"chapter-list/{i}/title"),time));
                if(chapters.Count==0)chapters.AddRange(NetworkBluray.MenuChapters(session).Select(c=>(c.Name,c.Seconds)));
                double curPos = Access.Get<double>(session, "_position");
                int curIndex = -1;
                for (int i = 0; i < chapters.Count; i++)
                    if (double.IsFinite(curPos) && curPos >= chapters[i].Item2 - 0.5) curIndex = i;
                foreach(var entry in chapters.Select((c,i)=>(c,i))){
                    var chapter=entry.c;
                    string name=string.IsNullOrWhiteSpace(chapter.Item1)?$"第 {entry.i+1} 章":chapter.Item1;
                    string display = PlayerInfoData.Clock(chapter.Item2)+"  "+name;
                    var btn = Action(display,async()=>{await (Task)Access.Call(session,"SeekAsync",chapter.Item2)!;status.Text="已请求精确定位到 "+name;Refresh();});
                    PaintChoice(btn, display, entry.i == curIndex);
                    list.Children.Add(btn);
                }
                if(chapters.Count==0)list.Children.Add(new TextBlock{Text="当前资源未提供章节",TextWrapping=TextWrapping.Wrap});
            }
            pane.Children.Add(Action("刷新章节",()=>{Refresh();return Task.CompletedTask;}));pane.Loaded+=(_,_)=>{try{Refresh();}catch(Exception){status.Text="章节未能读取，请刷新或重新打开菜单。";}};return pane;
        }
        static void PaintChoice(Button button,string label,bool selected)
        {
            button.Content = new TextBlock
            {
                Text = label,
                FontSize = 13,
                FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = DesktopVisuals.Brush(selected ? 0xFF38BDF8u : 0xFFEAEFF8u),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.CornerRadius = new(10);
            var colors = ReferenceSurfaces.Palette(button);
            DesktopLiquidGlass.Apply(button, colors, selected ? GlassButtonVariant.Selected : GlassButtonVariant.Neutral, dark: true);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button,selected?"当前选项":"");
        }
        UIElement Picture()
        {
            var pane=Pane();
            var brightness = SliderFor("整体亮度增强",PictureAdjustment.MaxBrightness,1);
            var shadows = SliderFor("暗部增强",PictureAdjustment.MaxShadowPercent,1);
            var reset = new Button { Content="恢复原画" };
            StyleRow(reset);
            pane.Children.Add(reset);
            pane.Children.Add(new TextBlock {
                Text="拖动时实时预览，暂停也可调整。仅作用于当前影片。",
                TextWrapping=TextWrapping.Wrap
            });
            bool updating = false, applying = false;
            long revision = 0;
            long? failedRevision = null;
            TaskCompletionSource? idle = null;
            var confirmed = (Brightness: 0d, Shadows: 0d);
            var desired = confirmed;

            Slider SliderFor(string label,double maximum,double step)
            {
                var slider = new Slider { Header=label, Minimum=0, Maximum=maximum,
                    StepFrequency=step, SmallChange=step, LargeChange=step*5,
                    HorizontalAlignment=HorizontalAlignment.Stretch };
                PlayerSliderInput.ConfigurePicture(slider);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider,label);
                pane.Children.Add(slider);
                return slider;
            }

            void Display((double Brightness,double Shadows) value)
            {
                updating=true;
                brightness.Value=value.Brightness;
                shadows.Value=value.Shadows;
                updating=false;
                RefreshLabels();
            }

            void RefreshLabels()
            {
                brightness.Header = $"整体亮度增强    {brightness.Value:0}%";
                shadows.Header = $"暗部增强    {shadows.Value:0}%";
                reset.IsEnabled = desired != (0d, 0d) || confirmed != (0d, 0d);
            }

            void Queue()
            {
                if (updating || !Current) return;
                desired = (brightness.Value, shadows.Value);
                revision++;
                RefreshLabels();
                status.Text = "";
                if (!applying) ApplyLatest();
            }

            void CompleteQueue()
            {
                idle?.TrySetResult();
                idle = null;
            }

            void ApplyLatest()
            {
                if (!Current || desired == confirmed || failedRevision == revision)
                {
                    CompleteQueue();
                    return;
                }

                var saved = Pictures.GetOrCreateValue(session);
                if (idle is null)
                {
                    idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    saved.PendingGeneration = generation;
                    saved.Pending = idle.Task;
                }
                var completion = idle;
                var next = desired;
                long request = revision;
                applying = true;
                _ = Complete();

                async Task Complete()
                {
                    Exception? failure = null;
                    try { await PictureAdjustment.Apply(session, next.Brightness, next.Shadows).ConfigureAwait(false); }
                    catch (Exception error) { failure = error; }

                    if (!element.DispatcherQueue.TryEnqueue(() =>
                    {
                        applying = false;
                        if (!Current)
                        {
                            CompleteQueue();
                            return;
                        }
                        if (failure is null)
                        {
                            confirmed = next;
                            saved.Generation = generation;
                            saved.Brightness = next.Brightness;
                            saved.Shadows = next.Shadows;
                            status.Text = "";
                        }
                        else
                        {
                            PlaybackFeatureLog.Write(session, "picture", "failed", null, failure.GetType().Name);
                            if (revision == request)
                            {
                                failedRevision = request;
                                status.Text = $"画面调整未应用，当前实际为亮度 {confirmed.Brightness:0}%、暗部 {confirmed.Shadows:0}%。调整滑块可重试。";
                            }
                        }
                        if (pane.IsLoaded) RefreshLabels();
                        ApplyLatest();
                    })) completion.TrySetResult();
                }
            }

            pane.Loaded += async (_, _) =>
            {
                if (applying || failedRevision == revision) return;
                brightness.IsEnabled = shadows.IsEnabled = reset.IsEnabled = false;
                await WaitForPictureMenu(session, generation);
                if (!Current || !pane.IsLoaded) return;
                confirmed = Pictures.TryGetValue(session, out var state) && state.Generation == generation
                    ? (state.Brightness, state.Shadows) : (0d, 0d);
                desired = confirmed;
                Display(desired);
                brightness.IsEnabled = shadows.IsEnabled = true;
            };
            brightness.ValueChanged+=(_,_)=>Queue();
            shadows.ValueChanged+=(_,_)=>Queue();
            reset.Click += (_, _) =>
            {
                Display((0d, 0d));
                Queue();
            };
            return pane;
        }
        UIElement Balance()
        {
            var pane=Pane();var choices=new List<(Button Button,int Value,string Label)>();
            void Refresh()
            {
                int mode=Audio.TryGetValue(session,out var state)&&state.Generation==generation?state.Mode:DesktopTheme.Options.AudioBalanceMode;
                foreach(var choice in choices)PaintChoice(choice.Button,choice.Label,choice.Value==mode);
            }
            foreach(var (mode,label) in new[]{(0,"原始声音"),(1,"轻柔均衡"),(2,"标准均衡"),(3,"夜间模式")})
            {
                var button=Action(label,()=>{SetBalance(mode);Refresh();status.Text="音量均衡已切换为："+label;return Task.CompletedTask;});
                button.MinHeight=40;choices.Add((button,mode,label));pane.Children.Add(button);
            }
            Refresh();pane.Loaded+=(_,_)=>Refresh();return pane;
        }
        internal static List<string> Filters(string text)
        {
            if(text.Length==0)return new();var bytes=Encoding.UTF8.GetBytes(text);var result=new List<string>();int start=0;
            for(int i=0;i<bytes.Length;i++){if(bytes[i]==37){int end=Array.IndexOf(bytes,(byte)37,i+1);if(end<0||!int.TryParse(Encoding.ASCII.GetString(bytes,i+1,end-i-1),out int count)||count<0||end+1L+count>bytes.Length)throw new InvalidOperationException("当前音频滤镜无法确认。");i=end+count;}
                else if(bytes[i]==44){result.Add(Encoding.UTF8.GetString(bytes,start,i-start));start=i+1;}}
            result.Add(Encoding.UTF8.GetString(bytes,start,bytes.Length-start));if(result.Any(string.IsNullOrEmpty))throw new InvalidOperationException("当前音频滤镜无法确认。");return result;
        }
        void SetBalance(int mode)
        {
            if(Read("audio-out-params/format").StartsWith("spdif",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("音频直通时无法应用均衡，请使用解码输出。");
            var state=Audio.GetOrCreateValue(session);if(state.Generation!=generation){state.Generation=generation;state.Written=null;state.Mode=0;}
            string before=Read("af");if(mode==state.Mode)return;
            if(state.Written!=null&&before!=state.Written)throw new InvalidOperationException("音频设置已改变，请重新打开影片后调整。");
            var prior=Filters(before);if(state.Written==null&&prior.Any(f=>f.StartsWith("@yingyu_balance:",StringComparison.Ordinal)))throw new InvalidOperationException("已有均衡设置的状态未确认。");
            var other=prior.Where(f=>!f.StartsWith("@yingyu_balance:",StringComparison.Ordinal)).ToList();var desired=other.ToList();
            if(mode!=0){var p=mode switch{1=>("0.125","2","1.4","300"),2=>("0.09","3","2","350"),_=>("0.063","5","2.4","450")};string graph=$"acompressor=threshold={p.Item1}:ratio={p.Item2}:attack=8:release={p.Item4}:makeup={p.Item3}:knee=2.828:link=maximum:detection=rms,alimiter=limit=0.94:attack=5:release=80:level=false:latency=true";desired.Add($"@yingyu_balance:lavfi=graph=%{Encoding.UTF8.GetByteCount(graph)}%{graph}");}
            try{if(PlaybackTransport.Set(client,"file-local-options/af",string.Join(',',desired))<0)throw new InvalidOperationException("播放器未接受音量均衡。");string actual=Read("af");var entries=Filters(actual);if(!entries.Where(f=>!f.StartsWith("@yingyu_balance:",StringComparison.Ordinal)).SequenceEqual(other)||entries.Count(f=>f.StartsWith("@yingyu_balance:",StringComparison.Ordinal))!=(mode==0?0:1))throw new InvalidOperationException("音量均衡未被完整确认。");state.Written=actual;state.Mode=mode;DesktopTheme.SaveOptions(DesktopTheme.Options with { AudioBalanceMode = mode });}
            catch{if(Current&&(PlaybackTransport.Set(client,"file-local-options/af",before)<0||Read("af")!=before))throw new InvalidOperationException("音量均衡恢复失败，请退出本次播放后重试。");throw;}
        }
        UIElement Disc()
        {
            var pane=Pane();var all=new CheckBox{Content="显示全部播放列表（含不足 3 分钟的短片）"};var list=Pane();pane.Children.Add(new TextBlock{Text="选择其他播放列表将从头播放",TextWrapping=TextWrapping.Wrap});pane.Children.Add(all);pane.Children.Add(list);
            void Refresh()
            {
                list.Children.Clear();
                foreach (var title in NetworkBluray.MenuTitles(session).Where(t => all.IsChecked == true || t.Selected || t.Seconds >= 180))
                {
                    string label = $"播放列表 {title.Playlist:00000} · {PlayerInfoData.Clock(title.Seconds)}";
                    var option = Action(label, async () =>
                    {
                        await NetworkBluray.SelectMenuTitle(session, title.Index);
                        Refresh();
                        status.Text = "已请求播放所选列表。";
                    });
                    PaintChoice(option, label, title.Selected);
                    list.Children.Add(option);
                }
            }
            all.Checked+=(_,_)=>Refresh();all.Unchecked+=(_,_)=>Refresh();Refresh();return pane;
        }
    }
}
