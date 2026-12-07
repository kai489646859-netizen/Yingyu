using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yingyu.Update;

public static class AndroidCacheRuntime
{
    static readonly ConditionalWeakTable<object, State> Pages = new();
    static readonly HashSet<object> Pauses = new();
    static readonly object Sync = new();
    static AndroidImageOptions? settings;
    public static AndroidImageOptions Options
    {
        get
        {
            lock (Sync)
            {
                if (settings != null) return settings;
                try { settings = JsonSerializer.Deserialize<AndroidImageOptions>(File.ReadAllText(PolicyPath))?.Validate(); }
                catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
                return settings ??= new();
            }
        }
    }
    static string PolicyPath => Path.Combine(CachePaths.UserDataRoot, "image-policy.json");
    public static bool IsPaused { get { lock (Sync) return Pauses.Count > 0; } }
    public static void Pause(object owner, bool value)
    {
        bool paused;
        lock (Sync) { if (value) Pauses.Add(owner); else Pauses.Remove(owner); paused = Pauses.Count > 0; }
        AndroidCacheImages.Scheduler.Pause(paused);
        BrowseCachePolicy.Pause(paused);
    }
    public static void Save(AndroidImageOptions value)
    {
        var next = value.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(PolicyPath)!);
        string temporary = PolicyPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next)); File.Move(temporary, PolicyPath, true);
        lock (Sync) settings = next;
    }
    public static void Configure(object page) => Pages.GetValue(page, key => new State(key));
    public static Task DisabledInitialization() => Task.CompletedTask;
    sealed class State
    {
        readonly object page;
        readonly FrameworkElement element;
        readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
        bool wasPaused, attached;
        readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        public State(object page)
        {
            this.page = page; element = (FrameworkElement)page;
            timer = element.DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromMilliseconds(100); timer.IsRepeating = true;
            timer.Tick += (_, _) => Check();
            element.Loaded += (_, _) => { Attach(); timer.Start(); Check(); };
            // A discarded page must release its owner. Its existing unload
            // path cancels page requests; keeping this owner would pause a
            // subsequently created page forever.
            element.Unloaded += (_, _) => { timer.Stop(); Pause(this, false); };
            if (element.IsLoaded) { Attach(); timer.Start(); Check(); }
        }
        bool ActivePlayback => (bool)(page.GetType().GetProperty("IsPlaybackActive", Flags)?.GetValue(page) ?? false);
        void Check()
        {
            // Closing a window can detach XamlRoot before Unloaded stops this
            // timer. A queued tick must release its owner without consulting
            // the host's MainWindowHandle getter or resuming poster requests.
            var root = element.XamlRoot;
            if (!element.IsLoaded || root?.ContentIslandEnvironment is not { } island)
            {
                timer.Stop(); Pause(this, false); return;
            }
            var handle = Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId);
            bool paused = ActivePlayback || (handle != IntPtr.Zero && IsIconic(handle));
            Pause(this, paused);
            if (wasPaused == paused) return;
            wasPaused = paused;
            var cache = Access.Get<PosterCacheService>(page, "_posterCache");
            if (paused) cache.PauseNetworkRequests();
            else
            {
                cache.ResumeNetworkRequests(); Access.Call(page, "ResetPosterLoads"); Access.Call(page, "ReloadMissingPosters");CachedArtwork.WarmCurrent(page);
            }
            if (DesktopTheme.Options.CinemaMode) HomePresentation.Refresh(element);
        }
        void Attach()
        {
            if (attached) return; attached = true;
            foreach (string name in new[] { "ArtworkInitializationOverlay", "ArtworkInitializationModeCombo", "InitializeArtworkCacheButton", "ArtworkInitializationSettingsText", "ArtworkSizeCombo", "PosterRefreshFrequencyCombo", "CacheSyncIntervalCombo" })
                if (page.GetType().GetField(name, Flags)?.GetValue(page) is FrameworkElement old) old.Visibility = Visibility.Collapsed;
            var section = Access.Get<Border>(page, "CacheSettingsSection");
            var panel = new StackPanel { Spacing = 16 };
            panel.Children.Add(new TextBlock { Text = "存储与缓存", FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

            // Top visual storage overview card (auto-populated asynchronously).
            var overviewCard = new Border { CornerRadius = new(14), Padding = new(16), BorderThickness = new(1) };
            var overviewStack = new StackPanel { Spacing = 10 };
            var overviewHeadline = new TextBlock { Text = "正在统计本机存储与缓存占用…", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            var barGrid = new Grid { Height = 8, CornerRadius = new(4) };
            var legendPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var overviewHint = new TextBlock { Text = "离线下载影片与临时缓存分开统计；一键清理临时缓存绝不删除已下载的离线影片、账号与进度。", FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
            var primaryActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var openManagerBtn = new Button { Content = "管理缓存视频 ›" };
            openManagerBtn.Click += (_, _) =>
            {
                if (page is FrameworkElement fe) CinemaNavigation.OpenCacheManager(fe);
            };
            var clearAllBtn = new Button { Content = "一键清理临时缓存" };
            primaryActions.Children.Add(openManagerBtn);
            primaryActions.Children.Add(clearAllBtn);
            overviewStack.Children.Add(overviewHeadline);
            overviewStack.Children.Add(barGrid);
            overviewStack.Children.Add(legendPanel);
            overviewStack.Children.Add(overviewHint);
            overviewStack.Children.Add(primaryActions);
            overviewCard.Child = overviewStack;
            panel.Children.Add(overviewCard);

            // 4 clean, merged user-facing core controls.
            Choice(panel, "图片总缓存上限（海报 · 大图 · 演员照统一管理）",
                new[] { ("1 GB", 1), ("5 GB（推荐）", 5), ("10 GB", 10) }, Options.CacheGB,
                value =>
                {
                    Save(Options with { CacheGB = value });
                    _ = ApplyLimit();
                    _ = DesktopPeople.SetActorsCacheGBAsync(value);
                });

            int currentProfile = Options.RequestLimit == 0 ? 2 : (Options.SpacingMilliseconds >= 2000 || Options.RequestLimit <= 1 ? 0 : 1);
            Choice(panel, "图片加载策略",
                new[] { ("省流温和（低并发）", 0), ("均衡推荐", 1), ("极速多并发", 2) }, currentProfile,
                profile =>
                {
                    var next = profile switch
                    {
                        0 => Options with { SpacingMilliseconds = 2000, RequestLimit = 1 },
                        2 => Options with { SpacingMilliseconds = 400, RequestLimit = 0 },
                        _ => Options with { SpacingMilliseconds = 400, RequestLimit = 3 },
                    };
                    Save(next);
                });

            Choice(panel, "播放片段缓存上限（自动保留至少 5 GB 磁盘余量）",
                VideoCacheSettings.Choices.Where(p => p.Key != -1).Select(pair => (pair.Value, pair.Key)).ToArray(),
                VideoCacheSettings.LimitGB == -1 ? 50 : VideoCacheSettings.LimitGB,
                VideoCacheSettings.Configure);

            Choice(panel, "冷图自动清理",
                new[] { ("从不自动清理", 0), ("15 天未使用", 15), ("30 天未使用", 30), ("60 天未使用", 60) }, Options.AutoCleanDays,
                value => { Save(Options with { AutoCleanDays = value }); _ = ApplyLimit(); });

            // Collapsible advanced details & per-category cleanup.
            var advancedPanel = new StackPanel { Spacing = 10 };
            var pathsInfo = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
            advancedPanel.Children.Add(pathsInfo);
            Choice(advancedPanel, "浏览资料自动刷新间隔",
                new[] { ("5 分钟", 5), ("15 分钟", 15), ("30 分钟", 30) }, BrowseCachePolicy.RefreshMinutes,
                value => BrowseCachePolicy.RefreshMinutes = value);
            var breakdownHost = new StackPanel { Spacing = 8 };
            advancedPanel.Children.Add(breakdownHost);
            var expander = new Expander
            {
                Header = "存储位置与按分类精细清理（高级）",
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = advancedPanel,
            };
            panel.Children.Add(expander);
            panel.Children.Add(status);

            async Task RefreshOverviewAsync()
            {
                try
                {
                    var s = await StorageSpaceGuard.ScanBreakdownAsync();
                    var p = ReferenceSurfaces.Palette(element);
                    overviewCard.Background = DesktopVisuals.Brush(p.Surface);
                    overviewCard.BorderBrush = DesktopVisuals.Brush(s.IsLowSpace ? 0xFFFF9F0Au : p.Outline);
                    barGrid.Background = DesktopVisuals.Brush(0x1E808080u);
                    string freeText = s.DiskValid ? StorageSpaceGuard.FormatBytes(s.DiskAvailableBytes) : "未知";
                    overviewHeadline.Text = $"映屿占用 {StorageSpaceGuard.FormatBytes(s.TotalAppBytes)} · 磁盘剩余可用 {freeText}";
                    if (s.IsLowSpace)
                        overviewHint.Text = "警告：目标磁盘可用空间低于 5 GB 安全余量，建议前往“管理缓存视频”释放空间或更换大容量下载盘。";
                    pathsInfo.Text = $"离线影片目录：{s.DownloadRoot}\n应用缓存根目录：{s.CacheRoot}（海报、详情大图与演员照均在内部自动分层管理）";

                    barGrid.Children.Clear();
                    barGrid.ColumnDefinitions.Clear();
                    legendPanel.Children.Clear();
                    long totalRef = s.DiskValid ? s.DiskTotalBytes : Math.Max(1, s.TotalAppBytes);
                    int col = 0;
                    long usedWeight = 0;
                    foreach (var (bytes, color, label) in new (long, uint, string)[]
                    {
                        (s.OfflineVideosBytes, 0xFF4C9BFFu, "离线影片 " + StorageSpaceGuard.FormatBytes(s.OfflineVideosBytes)),
                        (s.VideoCacheBytes, 0xFF34C759u, "播放片段 " + StorageSpaceGuard.FormatBytes(s.VideoCacheBytes)),
                        (s.TotalImagesBytes, 0xFFFFB340u, "图片海报 " + StorageSpaceGuard.FormatBytes(s.TotalImagesBytes)),
                        (s.BrowseBytes + s.OtherBytes, 0xFFAF7CFFu, "其他 " + StorageSpaceGuard.FormatBytes(s.BrowseBytes + s.OtherBytes)),
                    })
                    {
                        var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                        item.Children.Add(new Border { Width = 7, Height = 7, CornerRadius = new(4), Background = DesktopVisuals.Brush(color), VerticalAlignment = VerticalAlignment.Center });
                        item.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = 0.8 });
                        legendPanel.Children.Add(item);
                        if (bytes > 0)
                        {
                            long w = Math.Clamp(bytes * 1000 / Math.Max(1, totalRef), 6, 1000);
                            usedWeight += w;
                            barGrid.ColumnDefinitions.Add(new() { Width = new(w, GridUnitType.Star) });
                            var seg = new Border { Background = DesktopVisuals.Brush(color) };
                            Grid.SetColumn(seg, col++);
                            barGrid.Children.Add(seg);
                        }
                    }
                    barGrid.ColumnDefinitions.Add(new() { Width = new(Math.Max(60, 1000 - usedWeight), GridUnitType.Star) });

                    breakdownHost.Children.Clear();
                    Action(breakdownHost, $"清理海报墙缓存（{StorageSpaceGuard.FormatBytes(s.PostersBytes)}）", async () => { await AndroidCacheImages.ClearPosters(new object(), CancellationToken.None); Access.Call(page, "ResetPosterLoads"); await RefreshOverviewAsync(); }, true);
                    Action(breakdownHost, $"清理详情大图（{StorageSpaceGuard.FormatBytes(s.ArtworkBytes)}）", async () => { await AndroidCacheImages.ClearArtwork(); await RefreshOverviewAsync(); }, true);
                    Action(breakdownHost, $"清理演员图片（{StorageSpaceGuard.FormatBytes(s.ActorsBytes)}）", async () => { await DesktopPeople.ClearActorsCacheAsync(); await RefreshOverviewAsync(); }, true);
                    Action(breakdownHost, $"清理浏览资料（{StorageSpaceGuard.FormatBytes(s.BrowseBytes)}）", async () => { await BrowseCachePolicy.ClearAsync(); await RefreshOverviewAsync(); }, true);
                    Action(breakdownHost, $"清理播放片段（{StorageSpaceGuard.FormatBytes(s.VideoCacheBytes)}）", async () => { VideoCacheSettings.Clear(); await RefreshOverviewAsync(); }, true);
                }
                catch { }
            }

            clearAllBtn.Click += async (_, _) =>
            {
                if (ActivePlayback) { status.Text = "请在播放结束后清理缓存。"; return; }
                clearAllBtn.IsEnabled = false;
                try
                {
                    var dialog = new ContentDialog
                    {
                        XamlRoot = element.XamlRoot,
                        Title = "一键清理临时缓存？",
                        Content = "将清理海报/大图/演员图片、浏览资料与播放片段缓存。已下载的离线影片、账号与观看进度会完整保留。",
                        PrimaryButtonText = "确认清理",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Close,
                    };
                    if (await ModalProtection.Show(dialog) != ContentDialogResult.Primary) return;
                    try { VideoCacheSettings.Clear(); } catch { }
                    await AndroidCacheImages.ClearPosters(new object(), CancellationToken.None);
                    await AndroidCacheImages.ClearArtwork();
                    await DesktopPeople.ClearActorsCacheAsync();
                    await BrowseCachePolicy.ClearAsync();
                    Access.Call(page, "ResetPosterLoads");
                    status.Text = "已一键清理所有临时缓存（离线影片与进度已保留）。";
                    await RefreshOverviewAsync();
                }
                catch (Exception ex) { status.Text = "清理未完成：" + ex.Message; }
                finally { clearAllBtn.IsEnabled = true; }
            };

            section.Child = panel;
            section.Loaded += (_, _) => _ = RefreshOverviewAsync();
            _ = RefreshOverviewAsync();
        }
        async Task ApplyLimit()
        { try { await AndroidCacheImages.Enforce(new object(), CancellationToken.None); } catch (Exception error) { status.Text = "图片缓存调整失败：" + error.Message; } }
        void Choice(StackPanel parent, string title, (string Label, int Value)[] choices, int selected, Action<int> save)
        {
            var combo = new ComboBox { Header = title, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var choice in choices) combo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Value });
            combo.SelectedIndex = Math.Max(0, Array.FindIndex(choices, item => item.Value == selected));
            combo.SelectionChanged += (_, _) =>
            {
                try { save((int)((ComboBoxItem)combo.SelectedItem).Tag); status.Text = "设置已保存"; }
                catch (Exception error) { status.Text = "设置保存失败：" + error.Message; }
            };
            parent.Children.Add(combo);
        }
        void Action(StackPanel parent, string title, Func<Task> action, bool confirm)
        {
            var button = new Button { Content = title };
            button.Click += async (_, _) =>
            {
                if (!button.IsEnabled) return;
                button.IsEnabled = false;
                try
                {
                    if (confirm && ActivePlayback) { status.Text = "请在播放结束后清理缓存。"; return; }
                    if (confirm)
                    {
                        var dialog = new ContentDialog { XamlRoot = element.XamlRoot, Title = title,
                            Content = "只删除所选缓存，账号、设置和观看进度保留。", PrimaryButtonText = "清理", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                        if (await ModalProtection.Show(dialog) != ContentDialogResult.Primary) return;
                        if (ActivePlayback) { status.Text = "请在播放结束后清理缓存。"; return; }
                    }
                    await action(); if (confirm) status.Text = "已完成";
                }
                catch (Exception error) { status.Text = "操作未完成：" + error.Message; }
                finally { button.IsEnabled = true; }
            };
            parent.Children.Add(button);
        }
    }
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr handle);
}
