using System.Collections;
using System.Diagnostics;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Yingyu.Update;

/// <summary>
/// Dedicated PC Cache Management view hosted inside ShellGrid (spanning Column 0..N
/// so zero home backdrop bleeds behind the floating rail). Lets users inspect disk
/// headroom, manage downloaded offline videos, switch download drives, and clean
/// temporary caches from one clear place.
/// </summary>
internal sealed class CinemaCachePage
{
    enum TabKind { Videos, Queue, TempCaches }

    readonly FrameworkElement page;
    readonly Grid root = new()
    {
        Name = "CinemaCacheView",
        Visibility = Visibility.Collapsed,
    };
    readonly ScrollViewer scroller = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollMode = ScrollMode.Disabled,
    };
    readonly StackPanel body = new() { Spacing = 18 };
    readonly TextBlock titleText = new()
    {
        Text = "缓存管理",
        FontSize = 34,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
    };
    readonly TextBlock subtitleText = new()
    {
        Text = "集中管理已缓存的离线影片、下载队列与临时缓存，自动保留至少 5 GB 磁盘安全余量",
        FontSize = 13,
    };
    readonly Border storageCard = new()
    {
        CornerRadius = new(18),
        Padding = new(20),
        BorderThickness = new(1),
    };
    readonly StackPanel storageBody = new() { Spacing = 12 };
    readonly TextBlock diskHeadline = new() { FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    readonly TextBlock diskSubline = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    readonly Grid barHost = new() { Height = 10, CornerRadius = new(5) };
    readonly StackPanel legendRow = new() { Orientation = Orientation.Horizontal, Spacing = 16 };
    readonly TextBlock pathLine = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock statusBanner = new() { FontSize = 12.5, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    readonly StackPanel tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly StackPanel listHost = new() { Spacing = 10 };
    readonly Dictionary<TabKind, Button> tabButtons = new();

    TabKind activeTab = TabKind.Videos;
    bool sortBySize = true;
    StorageBreakdown? lastBreakdown;
    DesktopThemePalette lastPalette;
    bool lastDark = true;
    bool attached;
    bool open;
    bool themeApplied;
    double lastAppliedWidth;

    internal bool IsOpen => open;

    internal CinemaCachePage(FrameworkElement page)
    {
        this.page = page;

        var headerRow = new Grid { ColumnSpacing = 12 };
        headerRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var headingStack = new StackPanel { Spacing = 4 };
        headingStack.Children.Add(titleText);
        headingStack.Children.Add(subtitleText);
        headerRow.Children.Add(headingStack);

        var refreshBtn = new Button
        {
            Content = "刷新统计",
            Height = 38,
            Padding = new(16, 0, 16, 0),
            CornerRadius = new(19),
            VerticalAlignment = VerticalAlignment.Center,
        };
        refreshBtn.Click += async (_, _) => await RefreshAsync();
        Grid.SetColumn(refreshBtn, 1);
        headerRow.Children.Add(refreshBtn);

        var storageActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var changeDirBtn = new Button { Content = "更改下载目录", Height = 34, Padding = new(14, 0, 14, 0), CornerRadius = new(17) };
        changeDirBtn.Click += async (_, _) => await PickDownloadFolderAsync();
        var openDirBtn = new Button { Content = "打开下载目录", Height = 34, Padding = new(14, 0, 14, 0), CornerRadius = new(17) };
        openDirBtn.Click += (_, _) => OpenDownloadFolder();
        var clearTempBtn = new Button { Content = "一键清理临时缓存", Height = 34, Padding = new(14, 0, 14, 0), CornerRadius = new(17) };
        clearTempBtn.Click += async (_, _) => await ClearAllTempCachesAsync();
        storageActions.Children.Add(changeDirBtn);
        storageActions.Children.Add(openDirBtn);
        storageActions.Children.Add(clearTempBtn);

        storageBody.Children.Add(diskHeadline);
        storageBody.Children.Add(barHost);
        storageBody.Children.Add(legendRow);
        storageBody.Children.Add(diskSubline);
        storageBody.Children.Add(pathLine);
        storageBody.Children.Add(storageActions);
        storageBody.Children.Add(statusBanner);
        storageCard.Child = storageBody;

        foreach (var (kind, label) in new[]
        {
            (TabKind.Videos, "已缓存影片"),
            (TabKind.Queue, "下载队列"),
            (TabKind.TempCaches, "临时缓存明细"),
        })
        {
            var btn = new Button
            {
                Content = label,
                Height = 36,
                MinHeight = 36,
                Padding = new(16, 0, 16, 0),
                CornerRadius = new(18),
            };
            var captured = kind;
            btn.Click += (_, _) =>
            {
                if (activeTab == captured) return;
                int prevIdx = (int)activeTab;
                int nextIdx = (int)captured;
                activeTab = captured;
                PaintTabs();
                RenderList();
                DesktopMotion.SlideHorizontal(listHost, nextIdx > prevIdx ? 54f : -54f);
            };
            tabButtons[kind] = btn;
            tabBar.Children.Add(btn);
        }

        var sortBtn = new Button
        {
            Content = "按体积 ↓",
            Height = 36,
            MinHeight = 36,
            Padding = new(14, 0, 14, 0),
            CornerRadius = new(18),
            Margin = new(8, 0, 0, 0),
        };
        sortBtn.Click += (_, _) =>
        {
            sortBySize = !sortBySize;
            sortBtn.Content = sortBySize ? "按体积 ↓" : "按名称 ↓";
            RenderList();
        };
        tabBar.Children.Add(sortBtn);

        body.Children.Add(headerRow);
        body.Children.Add(storageCard);
        body.Children.Add(tabBar);
        body.Children.Add(listHost);
        scroller.Content = body;
        root.Children.Add(scroller);
    }

    internal void EnsureAttached(Grid shell)
    {
        if (!attached || !shell.Children.Contains(root))
        {
            attached = true;
            Grid.SetRow(root, 0);
            Grid.SetRowSpan(root, Math.Max(1, shell.RowDefinitions.Count));
            Grid.SetColumn(root, 0);
            Grid.SetColumnSpan(root, Math.Max(1, shell.ColumnDefinitions.Count));
            Canvas.SetZIndex(root, 12);
            shell.Children.Add(root);
        }
        else
        {
            Grid.SetRowSpan(root, Math.Max(1, shell.RowDefinitions.Count));
            Grid.SetColumn(root, 0);
            Grid.SetColumnSpan(root, Math.Max(1, shell.ColumnDefinitions.Count));
        }
    }

    internal void Open(Grid shell, DesktopThemePalette palette, bool dark, float fromOffsetY = 42f)
    {
        EnsureAttached(shell);
        open = true;
        root.Visibility = Visibility.Visible;
        ApplyTheme(palette, dark);
        DesktopMotion.TransitionView(root, fromOffsetY: fromOffsetY);
        scroller.ChangeView(null, 0, null, true);
        _ = RefreshAsync();
    }

    internal void Resume(Grid shell, DesktopThemePalette palette, bool dark)
    {
        if (!open) return;
        EnsureAttached(shell);
        if (root.Visibility != Visibility.Visible)
        {
            root.Visibility = Visibility.Visible;
            ApplyTheme(palette, dark);
            _ = RefreshAsync();
        }
        else
        {
            ApplyTheme(palette, dark);
        }
    }

    internal void Suspend()
    {
        if (root.Visibility != Visibility.Collapsed)
            root.Visibility = Visibility.Collapsed;
    }

    internal void Close()
    {
        open = false;
        root.Visibility = Visibility.Collapsed;
    }

    internal void ApplyTheme(DesktopThemePalette palette, bool dark)
    {
        bool sameTheme = themeApplied && lastPalette == palette && lastDark == dark;
        double currentWidth = page.ActualWidth;
        bool sameWidth = Math.Abs(currentWidth - lastAppliedWidth) < 1;
        if (sameTheme && sameWidth) return;

        lastPalette = palette;
        lastDark = dark;
        themeApplied = true;
        lastAppliedWidth = currentWidth;
        root.Background = DesktopVisuals.Brush(palette.Background);
        double inset = Math.Clamp(currentWidth * 0.04, 24, 74);
        body.Padding = new(72 + inset, CinemaNavigation.FloatingBottom + 24, inset, 42);
        titleText.Foreground = DesktopVisuals.Brush(palette.Text);
        subtitleText.Foreground = DesktopVisuals.Brush(palette.Secondary);
        storageCard.Background = DesktopVisuals.Brush(palette.Surface);
        storageCard.BorderBrush = DesktopVisuals.Brush(palette.Outline);
        diskHeadline.Foreground = DesktopVisuals.Brush(palette.Text);
        diskSubline.Foreground = DesktopVisuals.Brush(palette.Secondary);
        pathLine.Foreground = DesktopVisuals.Brush(palette.Secondary);
        barHost.Background = DesktopVisuals.Brush(dark ? 0x1EFFFFFFu : 0x140F172Au);

        PaintTabs();
        RenderList();
    }

    void PaintTabs()
    {
        foreach (var (kind, btn) in tabButtons)
        {
            bool selected = kind == activeTab;
            uint fg = selected ? DesktopLiquidGlass.SelectedForeground(lastPalette) : lastPalette.Text;
            btn.Foreground = DesktopVisuals.Brush(fg);
            DesktopLiquidGlass.Apply(btn, lastPalette, selected ? GlassButtonVariant.Selected : GlassButtonVariant.Neutral, lastDark);
            btn.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
    }

    async Task RefreshAsync()
    {
        try
        {
            var snap = await StorageSpaceGuard.ScanBreakdownAsync();
            lastBreakdown = snap;
            PaintBreakdown(snap);
            RenderList();
        }
        catch { }
    }

    void PaintBreakdown(StorageBreakdown s)
    {
        string freeText = s.DiskValid ? StorageSpaceGuard.FormatBytes(s.DiskAvailableBytes) : "未知";
        diskHeadline.Text = $"映屿本地占用 {StorageSpaceGuard.FormatBytes(s.TotalAppBytes)} · 当前磁盘剩余可用 {freeText}";
        diskSubline.Text = s.IsLowSpace
            ? "警告：当前磁盘可用空间低于 5 GB 安全余量，新下载与播放片段落盘已自动保护，请先清理缓存或更换大容量磁盘。"
            : "离线下载影片与临时缓存分开统计；一键清理临时缓存绝不删除您手动下载的离线影片与观看进度。";
        diskSubline.Foreground = DesktopVisuals.Brush(s.IsLowSpace ? 0xFFFF9F0Au : lastPalette.Secondary);
        pathLine.Text = $"离线影片目录：{s.DownloadRoot}    |    临时缓存目录：{s.CacheRoot}";

        barHost.Children.Clear();
        barHost.ColumnDefinitions.Clear();
        long totalRef = s.DiskValid ? s.DiskTotalBytes : Math.Max(1, s.TotalAppBytes);
        var segs = new (long Bytes, uint Color, string Label)[]
        {
            (s.OfflineVideosBytes, 0xFF4C9BFFu, "离线影片 " + StorageSpaceGuard.FormatBytes(s.OfflineVideosBytes)),
            (s.VideoCacheBytes, 0xFF34C759u, "播放片段 " + StorageSpaceGuard.FormatBytes(s.VideoCacheBytes)),
            (s.TotalImagesBytes, 0xFFFFB340u, "图片海报 " + StorageSpaceGuard.FormatBytes(s.TotalImagesBytes)),
            (s.BrowseBytes + s.OtherBytes, 0xFFAF7CFFu, "其他缓存 " + StorageSpaceGuard.FormatBytes(s.BrowseBytes + s.OtherBytes)),
        };
        legendRow.Children.Clear();
        int col = 0;
        long usedPctSum = 0;
        foreach (var (bytes, color, label) in segs)
        {
            var dot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            dot.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new(4), Background = DesktopVisuals.Brush(color), VerticalAlignment = VerticalAlignment.Center });
            dot.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = DesktopVisuals.Brush(lastPalette.Secondary) });
            legendRow.Children.Add(dot);
            if (bytes > 0)
            {
                long weight = Math.Clamp(bytes * 1000 / Math.Max(1, totalRef), 4, 1000);
                usedPctSum += weight;
                barHost.ColumnDefinitions.Add(new() { Width = new(weight, GridUnitType.Star) });
                var block = new Border { Background = DesktopVisuals.Brush(color) };
                Grid.SetColumn(block, col++);
                barHost.Children.Add(block);
            }
        }
        long remainder = Math.Max(40, 1000 - usedPctSum);
        barHost.ColumnDefinitions.Add(new() { Width = new(remainder, GridUnitType.Star) });
    }

    void RenderList()
    {
        listHost.Children.Clear();
        if (activeTab == TabKind.TempCaches)
        {
            RenderTempCaches();
            return;
        }
        var items = ReadOfflineEntries();
        var filtered = activeTab == TabKind.Videos
            ? items.Where(x => x.Completed).ToList()
            : items.Where(x => !x.Completed).ToList();
        if (sortBySize) filtered.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        else filtered.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));

        if (filtered.Count == 0)
        {
            listHost.Children.Add(new TextBlock
            {
                Text = activeTab == TabKind.Videos
                    ? "暂无已完成的离线缓存影片。在影片详情页点击“离线下载”后，可在此集中播放或释放空间。"
                    : "当前没有进行中或暂停的下载任务。",
                FontSize = 13.5,
                Foreground = DesktopVisuals.Brush(lastPalette.Secondary),
                Margin = new(4, 18, 4, 0),
            });
            return;
        }

        foreach (var entry in filtered)
        {
            var card = new Border
            {
                Background = DesktopVisuals.Brush(lastPalette.Surface),
                BorderBrush = DesktopVisuals.Brush(lastPalette.Outline),
                BorderThickness = new(1),
                CornerRadius = new(14),
                Padding = new(16, 12, 16, 12),
            };
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 3 };
            info.Children.Add(new TextBlock { Text = entry.Title, FontSize = 14.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = DesktopVisuals.Brush(lastPalette.Text), TextTrimming = TextTrimming.CharacterEllipsis });
            info.Children.Add(new TextBlock { Text = $"{entry.State} · {StorageSpaceGuard.FormatBytes(entry.Bytes)}", FontSize = 12, Foreground = DesktopVisuals.Brush(lastPalette.Secondary) });
            grid.Children.Add(info);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (entry.Completed && entry.Job is not null)
            {
                var playBtn = new Button { Content = "离线播放", Height = 32, Padding = new(12, 0, 12, 0), CornerRadius = new(16) };
                var job = entry.Job;
                playBtn.Click += async (_, _) =>
                {
                    try { await (Task)Access.Call(page, "PlayOfflineDownloadAsync", job)!; }
                    catch { ShowStatus("无法启动离线播放，请检查本地文件是否仍在原目录。"); }
                };
                btns.Children.Add(playBtn);
            }
            if (!string.IsNullOrEmpty(entry.FilePath) && File.Exists(entry.FilePath))
            {
                var delBtn = new Button { Content = "删除文件", Height = 32, Padding = new(12, 0, 12, 0), CornerRadius = new(16) };
                var path = entry.FilePath;
                var titleText = entry.Title;
                var sizeText = StorageSpaceGuard.FormatBytes(entry.Bytes);
                delBtn.Click += async (_, _) =>
                {
                    if (!await DesktopConfirm.AskAsync(root,
                        "删除离线影片？",
                        $"将永久删除本地离线文件“{titleText}”（约 {sizeText}），不影响 Emby 服务器上的原片与观看进度。",
                        "确认删除"))
                        return;
                    try
                    {
                        File.Delete(path);
                        ShowStatus($"已删除本地文件：{titleText}");
                        await RefreshAsync();
                    }
                    catch (Exception ex) { ShowStatus("删除失败：" + ex.Message); }
                };
                btns.Children.Add(delBtn);
            }
            Grid.SetColumn(btns, 1);
            grid.Children.Add(btns);
            card.Child = grid;
            listHost.Children.Add(card);
        }
    }

    sealed record OfflineEntry(string Title, string State, long Bytes, bool Completed, string? FilePath, object? Job);

    List<OfflineEntry> ReadOfflineEntries()
    {
        var list = new List<OfflineEntry>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Access.Call(page, "get_Downloads") is { } dm
                && dm.GetType().GetProperty("Items")?.GetValue(dm) is IEnumerable jobs)
            {
                foreach (var job in jobs)
                {
                    if (job is null) continue;
                    var t = job.GetType();
                    string title = t.GetProperty("Title")?.GetValue(job)?.ToString()
                        ?? t.GetProperty("Name")?.GetValue(job)?.ToString() ?? "离线影片";
                    string state = t.GetProperty("State")?.GetValue(job)?.ToString() ?? "";
                    string? path = t.GetProperty("LocalPath")?.GetValue(job)?.ToString()
                        ?? t.GetProperty("FilePath")?.GetValue(job)?.ToString();
                    long bytes = 0;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        try { bytes = new FileInfo(path).Length; seenPaths.Add(path); } catch { }
                    }
                    else if (t.GetProperty("DownloadedBytes")?.GetValue(job) is long dl && dl > 0)
                    {
                        bytes = dl;
                    }
                    bool done = state.Contains("完成", StringComparison.Ordinal) || (!string.IsNullOrEmpty(path) && File.Exists(path));
                    list.Add(new OfflineEntry(title, done ? "已缓存" : (string.IsNullOrEmpty(state) ? "进行中" : state), bytes, done, path, job));
                }
            }
        }
        catch { }

        // Also surface any standalone downloaded video files in ActiveDownloadDirectory.
        try
        {
            string dir = StorageSpaceGuard.ActiveDownloadDirectory();
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext is not (".mkv" or ".mp4" or ".mov" or ".m4v" or ".ts" or ".m2ts" or ".iso" or ".avi" or ".webm"))
                        continue;
                    if (!seenPaths.Add(file)) continue;
                    long len = 0;
                    try { len = new FileInfo(file).Length; } catch { }
                    list.Add(new OfflineEntry(Path.GetFileNameWithoutExtension(file), "本地离线文件", len, true, file, null));
                }
            }
        }
        catch { }
        return list;
    }

    void RenderTempCaches()
    {
        var s = lastBreakdown;
        var rows = new (string Name, string Desc, long Bytes, Func<Task> Clear)[]
        {
            ("播放片段缓存", "边看边留的视频加速片段，清理不影响已下载影片", s?.VideoCacheBytes ?? 0, () => { VideoCacheSettings.Clear(); return Task.CompletedTask; }),
            ("海报墙缓存", "首页与媒体库海报缩略图", s?.PostersBytes ?? 0, async () => { await AndroidCacheImages.ClearPosters(new object(), CancellationToken.None); Access.Call(page, "ResetPosterLoads"); }),
            ("详情大图缓存", "影片详情页背景大图与剧照", s?.ArtworkBytes ?? 0, () => AndroidCacheImages.ClearArtwork()),
            ("演员图片缓存", "演职员头像与人物写真", s?.ActorsBytes ?? 0, () => DesktopPeople.ClearActorsCacheAsync()),
            ("浏览资料缓存", "媒体库目录与本地搜索文字缓存", s?.BrowseBytes ?? 0, () => BrowseCachePolicy.ClearAsync()),
        };

        foreach (var (name, desc, bytes, clear) in rows)
        {
            var card = new Border
            {
                Background = DesktopVisuals.Brush(lastPalette.Surface),
                BorderBrush = DesktopVisuals.Brush(lastPalette.Outline),
                BorderThickness = new(1),
                CornerRadius = new(14),
                Padding = new(16, 12, 16, 12),
            };
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

            var textCol = new StackPanel { Spacing = 3 };
            textCol.Children.Add(new TextBlock { Text = $"{name}  ·  {StorageSpaceGuard.FormatBytes(bytes)}", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = DesktopVisuals.Brush(lastPalette.Text) });
            textCol.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = DesktopVisuals.Brush(lastPalette.Secondary) });
            grid.Children.Add(textCol);

            var btn = new Button
            {
                Content = "清理",
                Height = 32,
                Padding = new(14, 0, 14, 0),
                CornerRadius = new(16),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = bytes > 0,
            };
            var clearAction = clear;
            var label = name;
            var sizeLabel = StorageSpaceGuard.FormatBytes(bytes);
            btn.Click += async (_, _) =>
            {
                if (Access.Call(page, "get_IsPlaybackActive") is true)
                {
                    ShowStatus("请在播放结束后再清理缓存。");
                    return;
                }
                if (!await DesktopConfirm.AskAsync(root,
                    $"清理{label}？",
                    $"将清理 {label}（当前约 {sizeLabel}），清理后对应内容会在浏览或播放时重新加载。已下载的离线影片、账号与观看进度将完整保留。",
                    "确认清理"))
                    return;
                btn.IsEnabled = false;
                try
                {
                    await clearAction();
                    ShowStatus($"已清理{label}");
                    await RefreshAsync();
                }
                catch (Exception ex) { ShowStatus($"清理{label}失败：{ex.Message}"); }
                finally { btn.IsEnabled = true; }
            };
            Grid.SetColumn(btn, 1);
            grid.Children.Add(btn);
            card.Child = grid;
            listHost.Children.Add(card);
        }
    }

    async Task ClearAllTempCachesAsync()
    {
        if (Access.Call(page, "get_IsPlaybackActive") is true)
        {
            ShowStatus("请在播放结束后再清理缓存。");
            return;
        }
        long tempBytes = lastBreakdown is { } s
            ? s.VideoCacheBytes + s.TotalImagesBytes + s.BrowseBytes
            : 0;
        string sizeHint = tempBytes > 0 ? $"（当前约 {StorageSpaceGuard.FormatBytes(tempBytes)}）" : "";
        if (!await DesktopConfirm.AskAsync(root,
            "一键清理临时缓存？",
            $"将清理海报墙、详情大图、演员图片、浏览资料与播放片段等全部临时缓存{sizeHint}。已下载的离线影片、账号与观看进度会完整保留。",
            "确认清理"))
            return;
        try
        {
            try { VideoCacheSettings.Clear(); } catch { }
            await AndroidCacheImages.ClearPosters(new object(), CancellationToken.None);
            await AndroidCacheImages.ClearArtwork();
            await DesktopPeople.ClearActorsCacheAsync();
            await BrowseCachePolicy.ClearAsync();
            Access.Call(page, "ResetPosterLoads");
            ShowStatus("已一键清理所有临时缓存（已下载离线影片、账号与进度均已保留）。");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus("部分临时缓存未清理完成：" + ex.Message);
        }
    }

    async Task PickDownloadFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
            picker.FileTypeFilter.Add("*");
            var mainWin = DesktopWindowSurface.FindMainWindow();
            if (mainWin is not null)
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(mainWin));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            DesktopTheme.SaveOptions(DesktopTheme.Options with { OfflineDownloadDirectory = folder.Path });
            ShowStatus($"已将离线下载目录更新为：{folder.Path}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus("更改目录失败：" + ex.Message);
        }
    }

    void OpenDownloadFolder()
    {
        try
        {
            string dir = StorageSpaceGuard.ActiveDownloadDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus("无法打开目录：" + ex.Message);
        }
    }

    void ShowStatus(string text)
    {
        statusBanner.Text = text;
        statusBanner.Foreground = DesktopVisuals.Brush(lastPalette.Text);
        statusBanner.Visibility = Visibility.Visible;
    }
}
