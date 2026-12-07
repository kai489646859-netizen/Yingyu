using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yingyu.Update;

public static class DesktopSettings
{
    internal const string DefaultSection = "ExperienceSettingsSection";
    static readonly ConditionalWeakTable<object,Selection> Pages=new();
    sealed class Selection
    {
        public string Section = DefaultSection;
        public GridLength? DesktopSidebarWidth;
        public bool LayingOut;
        public bool CloseProxyAttached;
        public Button? OriginalCloseButton;
        public Button? ProxyCloseButton;
        public DanmakuPreferences? Danmaku;
        ScrollViewer? scroll;
        WeakReference<object>? owner;
        bool queued;
        public void Attach(object page,ScrollViewer target)
        {
            if(ReferenceEquals(scroll,target))return;
            if(scroll!=null){scroll.Loaded-=Loaded;scroll.SizeChanged-=Resized;}
            scroll=target;owner=new(page);scroll.Loaded+=Loaded;scroll.SizeChanged+=Resized;
        }
        void Loaded(object sender,RoutedEventArgs args)=>Queue();
        void Resized(object sender,SizeChangedEventArgs args)
        {if(Math.Abs(args.NewSize.Width-args.PreviousSize.Width)>.5)Queue();}
        public void Queue()
        {
            if(queued||scroll==null)return;
            queued=true;
            if(!scroll.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>
            {
                queued=false;
                if(owner?.TryGetTarget(out var page)==true)Layout(page);
            }))queued=false;
        }
    }
    static readonly string[] Names=["ExperienceSettingsSection","AppearanceSettingsSection","CacheSettingsSection","AccountSettingsSection","DiagnosticsSettingsSection","AboutSettingsSection"];
    static FrameworkElement? Find(object page,string name)=>page.GetType().GetField(name,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(page) as FrameworkElement
        ?? (page as FrameworkElement)?.FindName(name) as FrameworkElement;
    internal static Windows.Foundation.Point Origin(FrameworkElement page, FrameworkElement settingsView)
    {
        double h = settingsView.ActualHeight > 1 ? settingsView.ActualHeight : (page.ActualHeight > 1 ? page.ActualHeight : 760);
        try
        {
            if (Find(page, "SettingsButton") is Button { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } btn)
            {
                var pt = btn.TransformToVisual(settingsView).TransformPoint(new Windows.Foundation.Point(btn.ActualWidth * 0.5, btn.ActualHeight * 0.5));
                if (double.IsFinite(pt.X) && double.IsFinite(pt.Y)) return pt;
            }
        }
        catch { }
        return new Windows.Foundation.Point(36, Math.Max(36, h - 36));
    }

    static Button? FindOriginalCloseButton(object page, FrameworkElement? settingsView)
    {
        if (Find(page, "CloseSettingsButton") is Button named && named.Name != "DesktopAnimatedCloseSettingsButton")
            return named;
        if (settingsView is null) return null;
        return UiElements.Descendants(settingsView).OfType<Button>().FirstOrDefault(b =>
            b.Name != "DesktopAnimatedCloseSettingsButton" &&
            (b.Name == "CloseSettingsButton"
             || b.Content is FontIcon { Glyph: "\uE8BB" or "\uE711" }
             || b.Content?.ToString() is "返回首页" or "返回主页" or "关闭设置"
             || UiElements.Descendants(b).OfType<TextBlock>().Any(t => t.Text is "返回首页" or "返回主页")
             || Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) is "关闭当前页面" or "关闭设置"));
    }

    internal static void CloseAnimated(FrameworkElement page, Action? afterClose = null)
    {
        var settingsView = Find(page, "SettingsView");
        var state = Pages.GetValue(page, _ => new());
        var closeBtn = state.OriginalCloseButton ?? FindOriginalCloseButton(page, settingsView);
        void Finish()
        {
            if (closeBtn is not null) Access.Call(page, "CloseSettingsButton_Click", closeBtn, new RoutedEventArgs());
            else if (settingsView is not null) settingsView.Visibility = Visibility.Collapsed;
            ReferenceAppearance.ApplyAfterNavigation(page);
            afterClose?.Invoke();
        }
        if (settingsView is not { Visibility: Visibility.Visible })
        {
            Finish();
            return;
        }
        DesktopMotion.RadialFanExit(settingsView, Origin(page, settingsView), Finish);
    }

    internal static void CloseImmediate(FrameworkElement page)
    {
        var settingsView = Find(page, "SettingsView");
        var state = Pages.GetValue(page, _ => new());
        var closeBtn = state.OriginalCloseButton ?? FindOriginalCloseButton(page, settingsView);
        if (settingsView is not null)
        {
            try
            {
                var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(settingsView);
                visual.Clip = null;
                visual.Opacity = 1f;
            }
            catch { }
        }
        if (closeBtn is not null) Access.Call(page, "CloseSettingsButton_Click", closeBtn, new RoutedEventArgs());
        else if (settingsView is not null) settingsView.Visibility = Visibility.Collapsed;
        ReferenceAppearance.ApplyAfterNavigation(page);
    }

    static void EnsureCloseProxy(object page, Selection state)
    {
        if (page is not FrameworkElement hostPage) return;
        if (state.CloseProxyAttached && state.ProxyCloseButton is { } existing && existing.Parent is Panel)
        {
            DesktopCloseButton.Apply(existing, ReferenceSurfaces.Palette(hostPage));
            return;
        }
        var settingsView = Find(page, "SettingsView");
        if (FindOriginalCloseButton(page, settingsView) is not Button original || original.Parent is not Panel parent) return;
        state.CloseProxyAttached = true;
        state.OriginalCloseButton = original;
        var proxy = new Button
        {
            Name = "DesktopAnimatedCloseSettingsButton",
            Content = new FontIcon { Glyph = "\uE8BB", FontSize = 16, IsTextScaleFactorEnabled = false },
            Style = original.Style,
            Width = 40,
            Height = 40,
            MinWidth = 40,
            MinHeight = 40,
            Padding = new Thickness(0),
            Margin = new Thickness(0, original.Margin.Top, 12, original.Margin.Bottom),
            CornerRadius = new CornerRadius(20),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = original.VerticalAlignment,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        state.ProxyCloseButton = proxy;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(proxy, "关闭设置");
        ToolTipService.SetToolTip(proxy, "关闭设置 (Esc)");
        Grid.SetRow(proxy, Grid.GetRow(original));
        Grid.SetRowSpan(proxy, Grid.GetRowSpan(original));
        if (parent is Grid headerGrid && headerGrid.ColumnDefinitions.Count > 0)
        {
            Grid.SetColumn(proxy, 0);
            Grid.SetColumnSpan(proxy, Math.Max(1, headerGrid.ColumnDefinitions.Count));
        }
        else
        {
            Grid.SetColumn(proxy, Grid.GetColumn(original));
            Grid.SetColumnSpan(proxy, Grid.GetColumnSpan(original));
        }
        Canvas.SetZIndex(proxy, Math.Max(2, Canvas.GetZIndex(original)));
        original.Visibility = Visibility.Collapsed;
        DesktopCloseButton.Apply(proxy, ReferenceSurfaces.Palette(hostPage));
        proxy.Click += (_, _) => CloseAnimated(hostPage);
        int idx = parent.Children.IndexOf(original);
        parent.Children.Insert(idx >= 0 ? idx + 1 : parent.Children.Count, proxy);
    }

    public static void Open(object page)
    {
        Pages.GetValue(page,_=>new()).Section = DefaultSection;
        LogCenterLauncher.Leave(page);
        if(Find(page,"ExperienceSettingsSearch") is TextBox search)search.Text="";
        Apply(page,false);
        if (page is FrameworkElement hostPage && Find(page, "SettingsView") is { } sv)
            DesktopMotion.RadialFanEnter(sv, Origin(hostPage, sv));
    }
    public static void Category(object page)=>Apply(page,true);
    public static void Filter(object page)=>Apply(page,false);
    internal static void OpenUpdate(FrameworkElement page, WindowsReleaseCheck.Release release)
    {
        if (Find(page, "SettingsView")?.Visibility != Visibility.Visible)
            Access.Call(page, "SettingsButton_Click", Find(page, "SettingsButton"), new RoutedEventArgs());
        if (Find(page, "ExperienceSettingsSearch") is TextBox search) search.Text = "";
        Pages.GetValue(page, _ => new()).Section = "AboutSettingsSection";
        Apply(page, false);
        AboutPresentation.Offer(page, release);
    }
    public static void Layout(object page)
    {
        var state=Pages.GetValue(page,_=>new());
        if(state.LayingOut)return;
        state.LayingOut=true;
        try
        {
            // Keep a readable desktop column as the window grows. These are
            // existing section containers; their controls and bindings stay put.
            bool cinema=DesktopTheme.Options.CinemaMode;
            double pageWidth=(page as FrameworkElement)?.ActualWidth??1000;
            bool compact=pageWidth<840;
            double side=cinema?Math.Clamp(pageWidth*.055,compact?16:34,108):24;
            double bodyWidth=cinema?1380:1040;
            if(Find(page,"SettingsView") is Grid { ColumnDefinitions.Count: > 1 } settings)
            {
                if(cinema)
                {
                    state.DesktopSidebarWidth??=settings.ColumnDefinitions[0].Width;
                    settings.ColumnDefinitions[0].Width=new(Math.Clamp(pageWidth*.20,compact?150:210,366));
                }
                else if(state.DesktopSidebarWidth is {} previous)
                {
                    settings.ColumnDefinitions[0].Width=previous;
                    state.DesktopSidebarWidth=null;
                }
            }
            foreach(string name in Names)if(Find(page,name) is {} section)
            {
                section.MaxWidth=bodyWidth;section.HorizontalAlignment=HorizontalAlignment.Stretch;section.Margin=new Thickness(0,0,0,16);
                // The settings row surfaces own the section's inset.
            }
            // Their live replacements are the desktop mode selector and the
            // cache page. Remove only the now-empty legacy label/control row.
            foreach(string name in new[]{"ThemeCombo","ArtworkSizeCombo","PosterRefreshFrequencyCombo"})
                if(Find(page,name) is {Visibility:Visibility.Collapsed,Parent:Grid row} hidden
                    &&row.ColumnDefinitions.Count==2&&row.Children.Contains(hidden)
                    &&row.Children.Where(child=>!ReferenceEquals(child,hidden)).All(child=>child is TextBlock
                        ||child is StackPanel labels&&labels.Children.All(label=>label is TextBlock)))
                    row.Visibility=Visibility.Collapsed;
            if(Find(page,"SettingsContentScrollViewer") is ScrollViewer scroll)
            {
                // Open runs before the previously hidden settings view has its
                // real width. Resolve again when this viewport is laid out,
                // instead of waiting for an unrelated theme change to do it.
                state.Attach(page,scroll);
                double topClear = DesktopWindowSurface.CaptionInset((FrameworkElement)page);
                double cinemaTop = Math.Max(compact ? 20 : 54, topClear + 18);
                scroll.Padding=cinema?new Thickness(compact?16:32,cinemaTop,side,38):new Thickness(24,Math.Max(8,topClear+8),24,24);scroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;scroll.HorizontalScrollMode=ScrollMode.Disabled;
                if(scroll.Content is FrameworkElement content && scroll.ActualWidth>0)
                {
                    content.HorizontalAlignment=HorizontalAlignment.Left;content.MaxWidth=bodyWidth;content.Margin=new Thickness(0);
                    double width=Math.Min(bodyWidth,Math.Max(0,scroll.ActualWidth-scroll.Padding.Left-scroll.Padding.Right));
                    if(!double.IsFinite(content.Width)||Math.Abs(content.Width-width)>.5)content.Width=width;
                }
            }
            if(state.Danmaku is null&&Find(page,"ExperienceSettingsSection") is Border experience
                &&experience.Child is FrameworkElement experienceContent)
            {
                state.Danmaku=new DanmakuPreferences();
                if(experienceContent is StackPanel settingsPanel)settingsPanel.Children.Insert(0,state.Danmaku.View);
                else
                {
                    experience.Child=null;
                    var wrapper=new StackPanel{Spacing=12};
                    wrapper.Children.Add(state.Danmaku.View);wrapper.Children.Add(experienceContent);
                    experience.Child=wrapper;
                }
            }
            HideEpisodeDisplay(page);
            EnsureCloseProxy(page, state);
            DesktopServerPrivacy.Bind((FrameworkElement)page);
            DesktopAccountRemarks.BindSettings((FrameworkElement)page);
            SettingsPresentation.Apply((FrameworkElement)page);
        }
        catch(Exception e){Report(e);}
        finally{state.LayingOut=false;}
    }
    static void Apply(object page,bool category)
    {
        try
        {
            var state=Pages.GetValue(page,_=>new());
            string? previousSection = state.Section;
            if(category&&Access.Get<FrameworkElement?>(page,"_settingsNavigationTarget") is {} target&&Names.Contains(target.Name))state.Section=target.Name;
            string query=(Find(page,"ExperienceSettingsSearch") as TextBox)?.Text.Trim()??"";
            var matches=Names.Where(name=>query.Length==0||Keywords(name).Contains(query,StringComparison.OrdinalIgnoreCase)).ToList();
            string? current=matches.Contains(state.Section)?state.Section:matches.FirstOrDefault();
            FrameworkElement? revealed=null;
            foreach(string name in Names)if(Find(page,name) is {} section)
            {
                bool show=name==current;
                if(show && section.Visibility!=Visibility.Visible) revealed=section;
                section.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            }
            if(Find(page,"SettingsNoResultsText") is {} empty)empty.Visibility=current==null?Visibility.Visible:Visibility.Collapsed;
            if(query.Length==0&&current!=null)state.Section=current;
            if(Find(page,"SettingsContentScrollViewer") is ScrollViewer scroll)scroll.ChangeView(null,0,null,true);
            Layout(page);
            if(current=="ExperienceSettingsSection")state.Danmaku?.Refresh();
            if(revealed is not null)
            {
                int prevIdx = Array.IndexOf(Names, previousSection ?? "");
                int nextIdx = Array.IndexOf(Names, current ?? "");
                float dirY = prevIdx >= 0 && nextIdx >= 0 && nextIdx != prevIdx ? (nextIdx > prevIdx ? 22f : -22f) : 14f;
                SettingsPresentation.AnimateSection(revealed, dirY);
            }
            if (page is FrameworkElement settingsPage) DesktopShellLayout.UpdateSettingsSelection(settingsPage);
            if (category && page is FrameworkElement hostPage)
            {
                // Fast path: category switching only updates the settings sidebar & visible section,
                // avoiding redundant whole-app ReferenceAppearance / DesktopTheme passes.
                LogCenterLauncher.ApplyTheme(hostPage);
            }
            else
            {
                state.Queue();OnlineOnly(page);DesktopPeople.Settings(page);DesktopTheme.Navigation(page);
            }
        }
        catch(Exception e){Report(e);}
    }
    public static string Keywords(string name)=>name switch
    {
        "AccountSettingsSection"=>"账户 账号 备注 服务器 登录 代理 网络 进度 同步 翻译 在线 英文 日语",
        "AppearanceSettingsSection"=>"外观 窗口 主题 配色 海报 密度 圆角 个性化 动画",
        "ExperienceSettingsSection"=>"播放 字幕 音轨 延迟 大小 位置 下一集 选集 首页 栏目 快捷键 弹幕 精选 自动匹配 哔哩哔哩 腾讯 爱奇艺 芒果 弹幕速度 不透明度 显示区域 背景框 时间偏移 自建备用服务 视频渲染 自动 CPU GPU-Next D3D11 兼容模式 HDR SDR 转 HDR 蓝光 原盘 逆色调映射 画质预设 GLSL Shader 音频输出 WASAPI 独占 HDMI 直通 PCM",
        "CacheSettingsSection"=>"缓存 同步 刷新 图片 海报 存储 演员 容量 离线 下载 目录 空间",
        "DiagnosticsSettingsSection"=>"日志 诊断 反馈 导出",
        _=>"关于 版本 检查更新"
    };
    static void HideEpisodeDisplay(object page)
    {
        if(Find(page,"EpisodeDisplayCombo") is not {} editor
            ||Find(page,"ExperienceSettingsSection") is not {} section)return;

        // This preference belongs to the detail-page layout. Keep its saved
        // value and handler, and remove the entire label/description/control.
        editor.Visibility=Visibility.Collapsed;
        for(var node=editor.Parent as FrameworkElement;node is not null&&!ReferenceEquals(node,section);
            node=node.Parent as FrameworkElement)
        {
            if(node is Panel panel&&panel.Children.Contains(editor)
                &&panel.Children.All(child=>ReferenceEquals(child,editor)||child is TextBlock)
                &&panel.Children.OfType<TextBlock>().Any(text=>text.Text=="选集显示方式"))
            {
                panel.Visibility=Visibility.Collapsed;
                break;
            }
        }
        foreach(var text in UiElements.Descendants(section).OfType<TextBlock>())
            if(text.Text=="选集显示方式"||text.Text.StartsWith("选择详情页的选集排列方式",StringComparison.Ordinal))
                text.Visibility=Visibility.Collapsed;
    }

    sealed class DanmakuPreferences
    {
        internal StackPanel View{get;}=new(){Spacing=8,Margin=new(0,0,0,16)};
        readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
        readonly List<Action<DanmakuOptions>> bind=[];
        readonly List<Control> editors=[];
        readonly TextBox api=new(){Header="自建备用服务（选填，每行一个地址）",MaxLength=2600,
            MinHeight=72,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap};
        DanmakuOptions saved=new();
        bool busy;

        readonly StackPanel details = new() { Spacing = 8 };
        internal DanmakuPreferences()
        {
            View.Children.Add(new TextBlock{Text="弹幕",FontSize=20,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            View.Children.Add(new TextBlock{Text="常用开关可直接控制；详细样式、速度与自建源折叠在下方，保持播放设置清爽。",TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=.76});
            Toggle(View,"显示弹幕",o=>o.Enabled,(o,v)=>o.Enabled=v);
            Toggle(View,"自动在线匹配",o=>o.Automatic,(o,v)=>o.Automatic=v);
            Toggle(View,"精选弹幕",o=>o.Featured,(o,v)=>o.Featured=v);

            details.Children.Add(new TextBlock{Text=DanmakuOptions.BuiltInSourcesText,TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=.78});
            Toggle(details,"滚动弹幕",o=>o.Scroll,(o,v)=>o.Scroll=v);
            Toggle(details,"顶部固定弹幕",o=>o.Top,(o,v)=>o.Top=v);
            Toggle(details,"底部固定弹幕",o=>o.Bottom,(o,v)=>o.Bottom=v);
            Toggle(details,"随播放窗口自动适配字号",o=>o.AdaptiveSize,(o,v)=>o.AdaptiveSize=v);
            Toggle(details,"显示文字背景框",o=>o.Background,(o,v)=>o.Background=v);
            Number(details,"不透明度（%）",15,100,5,o=>o.Opacity*100,(o,v)=>o.Opacity=v/100);
            Number(details,"基础字号",14,40,1,o=>o.FontSize,(o,v)=>o.FontSize=v);
            Number(details,"显示区域（%）",20,100,5,o=>o.Area*100,(o,v)=>o.Area=v/100);
            Number(details,"弹幕速度（倍）",.45,2.25,.05,o=>Math.Round(9/o.TravelSeconds,2),(o,v)=>o.TravelSeconds=9/v);
            Number(details,"时间偏移（秒，正数晚出现）",-3600,3600,.1,o=>o.Delay,(o,v)=>o.Delay=v);
            Button(details,"恢复默认显示",async ()=>
            {
                if (!await DesktopConfirm.AskAsync(View, "恢复弹幕默认显示？", "将重置弹幕不透明度、字号、显示区域、速度与位置开关为默认值。", "恢复默认"))
                    return;
                Change(o=>
                {
                    var defaults=new DanmakuOptions();
                    o.Opacity=defaults.Opacity;
                    o.FontSize=defaults.FontSize;
                    o.AdaptiveSize=defaults.AdaptiveSize;
                    o.Background=defaults.Background;
                    o.Area=defaults.Area;
                    o.TravelSeconds=defaults.TravelSeconds;
                    o.Scroll=defaults.Scroll;
                    o.Top=defaults.Top;
                    o.Bottom=defaults.Bottom;
                });
            });

            Add(details,api);
            Button(details,"保存服务地址",()=>
            {
                string text=api.Text;
                Change(o=>o.CompatibleApi=text,refreshApi:true);
            });
            Button(details,"清空弹幕缓存",ClearCache);
            details.Children.Add(new TextBlock
            {
                Text="当前影片的在线搜索、候选选择和本地 XML 导入可在播放器中操作。",
                TextWrapping=TextWrapping.Wrap,Opacity=.72
            });
            View.Children.Add(new Expander
            {
                Header="展开弹幕样式、速度与自建源设置",
                IsExpanded=false,
                HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Stretch,
                Content=details,
            });
            View.Children.Add(status);
            View.Loaded+=(_,_)=>Refresh();
        }

        void Add(StackPanel host, Control control)
        {
            control.IsEnabled=false;
            editors.Add(control);
            host.Children.Add(control);
        }

        void Toggle(StackPanel host, string label,Func<DanmakuOptions,bool> read,Action<DanmakuOptions,bool> write)
        {
            var toggle=new ToggleSwitch{Header=label};
            Add(host,toggle);
            bind.Add(o=>toggle.IsOn=read(o));
            toggle.Toggled+=(_,_)=>
            {
                bool value=toggle.IsOn;
                Change(o=>write(o,value));
            };
        }

        void Number(StackPanel host, string label,double min,double max,double step,Func<DanmakuOptions,double> read,Action<DanmakuOptions,double> write)
        {
            var input=new NumberBox{Header=label,Minimum=min,Maximum=max,SmallChange=step,
                SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact,HorizontalAlignment=HorizontalAlignment.Left};
            Add(host,input);
            bind.Add(o=>input.Value=read(o));
            input.ValueChanged+=(_,args)=>
            {
                double value=args.NewValue;
                if(double.IsFinite(value))Change(o=>write(o,Math.Clamp(value,min,max)));
            };
        }

        void Button(StackPanel host, string label,Action action)
        {
            var button=new Button{Content=label};
            Add(host,button);
            button.Click+=(_,_)=>action();
        }

        void Busy(bool value)
        {
            busy=value;
            foreach(var control in editors)control.IsEnabled=!value;
        }

        void Paint()
        {
            foreach(var apply in bind)apply(saved);
        }

        internal async void Refresh()
        {
            if(busy)return;
            Busy(true);
            try
            {
                saved=await DanmakuStorage.ReadOptions(CancellationToken.None);
                api.Text=saved.CompatibleApi;
                Paint();
                status.Text="";
            }
            catch(Exception e){status.Text="暂时无法读取弹幕设置";Report(e);}
            finally{Busy(false);}
        }

        async void Change(Action<DanmakuOptions> edit,bool refreshApi=false)
        {
            if(busy)return;
            Busy(true);
            try
            {
                await DanmakuStorage.UpdateOptions(edit);
                saved=await DanmakuStorage.ReadOptions(CancellationToken.None);
                PlayerDanmaku.ApplySettings(edit);
                if(refreshApi)api.Text=saved.CompatibleApi;
                Paint();
                status.Text="";
            }
            catch(Exception e){Paint();status.Text="未能保存弹幕设置";Report(e);}
            finally{Busy(false);}
        }

        async void ClearCache()
        {
            if(busy)return;
            if (!await DesktopConfirm.AskAsync(View, "清空弹幕缓存？", "将清空本地缓存的在线弹幕数据，下次播放时会重新匹配加载。", "确认清空"))
                return;
            Busy(true);
            try
            {
                await DanmakuStorage.Clear();
                status.Text="弹幕缓存已清空";
            }
            catch(Exception e){status.Text="暂时无法清空弹幕缓存";Report(e);}
            finally{Busy(false);}
        }
    }
    static void OnlineOnly(object page)
    {
        foreach(string name in new[]{"TranslationModeCombo","OfflineTranslationStatus","ImportOfflineTranslationButton"})if(Find(page,name) is {} element)element.Visibility=Visibility.Collapsed;
        if(Find(page,"AccountSettingsSection") is {} section)
        foreach(var item in UiElements.Descendants(section))
        {
            if(item is Button button&&(button.Content?.ToString()?.Contains("离线")??false))button.Visibility=Visibility.Collapsed;
            if(item is TextBlock text)
            {
                if(text.Text=="翻译方式")text.Visibility=Visibility.Collapsed;
                else if(text.Text.Contains("离线")||text.Text.Contains("语言包"))text.Text="简介使用在线翻译，无需语言包；失败时保留原文，可稍后重试。";
            }
        }
    }
    static void Report(Exception e){try{PlaybackTransport.Write("Warning","Desktop.Settings","设置界面未完全调整，保留可用控件；"+e.GetType().Name);}catch(Exception){}}
}
