using System.Collections;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Yingyu.Update;

/// <summary>
/// Dedicated Random Discovery view hosted inside ShellGrid so users can browse
/// multiple randomized movies/series side-by-side and re-roll in place without
/// bouncing in and out of detail pages.
/// </summary>
internal sealed class CinemaRandomPage
{
    enum FilterKind { All, Unwatched, Movies, Series }

    readonly FrameworkElement page;
    readonly Grid root = new()
    {
        Name = "CinemaRandomView",
        Visibility = Visibility.Collapsed,
    };
    readonly ScrollViewer scroller = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollMode = ScrollMode.Disabled,
    };
    readonly StackPanel body = new() { Spacing = 18 };
    readonly Grid headerRow = new() { ColumnSpacing = 14 };
    readonly TextBlock titleText = new()
    {
        Text = "随机推荐",
        FontSize = 34,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
    };
    readonly TextBlock subtitleText = new()
    {
        Text = "每次精选多部影视供挑选，点击“换一批”原地刷新",
        FontSize = 13,
    };
    readonly StackPanel filterBar = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        VerticalAlignment = VerticalAlignment.Center,
    };
    readonly Button rerollButton = new() { Name = "CinemaRandomRerollButton" };
    readonly Grid cardsGrid = new() { ColumnSpacing = 14, RowSpacing = 22 };
    readonly TextBlock emptyText = new()
    {
        Text = "当前筛选下暂无可随机的影视，试试切换筛选或刷新媒体库。",
        FontSize = 14,
        Visibility = Visibility.Collapsed,
        Margin = new(0, 32, 0, 0),
    };
    readonly Dictionary<FilterKind, Button> filterButtons = new();
    readonly Queue<string> recentIds = new();
    readonly HashSet<string> recentSet = new(StringComparer.OrdinalIgnoreCase);

    FilterKind activeFilter = FilterKind.All;
    EmbyItem[] currentBatch = [];
    DesktopThemePalette lastPalette;
    bool lastDark = true;
    object? batchOwner;
    CancellationTokenSource? posterCts;
    bool attached;
    bool open;
    bool themeApplied;
    double lastAppliedWidth;
    CancellationTokenSource? serverRollCts;

    internal bool IsOpen => open;

    internal CinemaRandomPage(FrameworkElement page)
    {
        this.page = page;
        headerRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var headingStack = new StackPanel { Spacing = 4 };
        headingStack.Children.Add(titleText);
        headingStack.Children.Add(subtitleText);
        headerRow.Children.Add(headingStack);

        var rerollRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        rerollRow.Children.Add(new FontIcon { Glyph = "\uE8B1", FontSize = 16 });
        rerollRow.Children.Add(new TextBlock { Text = "换一批", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        rerollButton.Content = rerollRow;
        rerollButton.Height = rerollButton.MinHeight = 42;
        rerollButton.Padding = new(20, 0, 20, 0);
        rerollButton.CornerRadius = new(21);
        rerollButton.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(rerollButton, "换一批随机影视");
        rerollButton.Click += (_, _) => Roll(animate: true);
        Grid.SetColumn(rerollButton, 1);
        headerRow.Children.Add(rerollButton);

        foreach (var (kind, label) in new[]
        {
            (FilterKind.All, "全部"),
            (FilterKind.Unwatched, "仅未看"),
            (FilterKind.Movies, "电影"),
            (FilterKind.Series, "剧集"),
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
                if (activeFilter == captured) return;
                activeFilter = captured;
                PaintFilters();
                Roll(animate: true);
            };
            filterButtons[kind] = btn;
            filterBar.Children.Add(btn);
        }

        body.Children.Add(headerRow);
        body.Children.Add(filterBar);
        body.Children.Add(emptyText);
        body.Children.Add(cardsGrid);
        scroller.Content = body;
        root.Children.Add(scroller);
        root.SizeChanged += (_, _) => RelayoutCards();
        page.Unloaded += (_, _) => CancelPosters();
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
            Canvas.SetZIndex(root, 11);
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
        var session = Access.Get<object?>(page, "_session");
        if (!ReferenceEquals(session, batchOwner))
        {
            batchOwner = session;
            currentBatch = [];
            recentIds.Clear();
            recentSet.Clear();
        }
        bool wasOpen = open && root.Visibility == Visibility.Visible;
        open = true;
        root.Visibility = Visibility.Visible;
        ApplyTheme(palette, dark);
        if (currentBatch.Length == 0 || !wasOpen)
        {
            if (currentBatch.Length == 0) Roll(animate: false);
            else RenderBatch();
            DesktopMotion.TransitionView(root, fromOffsetY: fromOffsetY);
        }
        scroller.ChangeView(null, 0, null, true);
    }

    internal void Resume(Grid shell, DesktopThemePalette palette, bool dark)
    {
        if (!open) return;
        EnsureAttached(shell);
        if (root.Visibility != Visibility.Visible)
        {
            root.Visibility = Visibility.Visible;
            ApplyTheme(palette, dark);
            if (currentBatch.Length == 0) Roll(animate: false);
            else RenderBatch();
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
        CancelPosters();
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
        emptyText.Foreground = DesktopVisuals.Brush(palette.Secondary);

        if (!sameTheme)
        {
            uint ctaFg = palette.Text;
            rerollButton.Foreground = DesktopVisuals.Brush(ctaFg);
            DesktopLiquidGlass.Apply(rerollButton, palette, GlassButtonVariant.Primary, dark);
            foreach (var t in UiElements.Descendants(rerollButton).OfType<TextBlock>()) t.Foreground = DesktopVisuals.Brush(ctaFg);
            foreach (var i in UiElements.Descendants(rerollButton).OfType<FontIcon>()) i.Foreground = DesktopVisuals.Brush(ctaFg);
            PaintFilters();
            if (IsOpen && currentBatch.Length > 0) RenderBatch();
        }
    }

    void PaintFilters()
    {
        foreach (var (kind, btn) in filterButtons)
        {
            bool selected = kind == activeFilter;
            uint fg = selected ? DesktopLiquidGlass.SelectedForeground(lastPalette) : lastPalette.Text;
            var fgBrush = DesktopVisuals.Brush(fg);
            btn.Foreground = fgBrush;
            btn.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            DesktopLiquidGlass.Apply(btn, lastPalette, selected ? GlassButtonVariant.Selected : GlassButtonVariant.Neutral, lastDark);
            foreach (var t in UiElements.Descendants(btn).OfType<TextBlock>()) t.Foreground = fgBrush;
        }
    }

    List<EmbyItem> CollectPool()
    {
        var pool = new List<EmbyItem>(256);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(EmbyItem? item)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id)) return;
            if (item.Type is not ("Movie" or "Series")) return;
            if (seen.Add(item.Id)) pool.Add(item);
        }

        if (Access.Call(page, "get__localSearchIndex") is LocalSearchIndexSnapshot local)
            foreach (var entry in local.Entries) Add(entry.Item);
        if (Access.Call(page, "GetCurrentlyCachedEntries") is IEnumerable cached)
            foreach (var entry in cached)
                Add(entry?.GetType().GetProperty("Item")?.GetValue(entry) as EmbyItem);
        if (Access.Call(page, "get_HomeLibrarySections") is IEnumerable sections)
            foreach (var sec in sections)
                if (sec?.GetType().GetProperty("Items")?.GetValue(sec) is IEnumerable cards)
                    foreach (var card in cards)
                        Add(card?.GetType().GetProperty("Item")?.GetValue(card) as EmbyItem);
        if (Access.Call(page, "get_LatestItems") is IEnumerable latest)
            foreach (var card in latest)
                Add(card?.GetType().GetProperty("Item")?.GetValue(card) as EmbyItem);

        var excluded = Access.Get<HashSet<string>?>(page, "_unavailableMediaKeys");
        if (excluded is { Count: > 0 })
            pool.RemoveAll(i => UnavailableMediaItemPolicy.IsExcluded(i, excluded));

        return activeFilter switch
        {
            FilterKind.Unwatched => pool.Where(i => i.UserData?.Played != true).ToList(),
            FilterKind.Movies => pool.Where(i => i.Type == "Movie").ToList(),
            FilterKind.Series => pool.Where(i => i.Type == "Series").ToList(),
            _ => pool,
        };
    }

    internal void Roll(bool animate)
    {
        var candidates = CollectPool();
        int desired = Math.Clamp(ResolveColumns() * 2, 8, 12);
        if (candidates.Count == 0)
        {
            currentBatch = [];
            RenderBatch();
            _ = FetchServerRandomFallbackAsync(desired, animate);
            return;
        }
        var fresh = candidates.Where(i => !recentSet.Contains(i.Id)).ToList();
        if (fresh.Count < Math.Min(desired, candidates.Count))
        {
            recentIds.Clear();
            recentSet.Clear();
            fresh = candidates;
        }
        for (int i = fresh.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (fresh[i], fresh[j]) = (fresh[j], fresh[i]);
        }
        currentBatch = fresh.Take(desired).ToArray();
        foreach (var item in currentBatch)
        {
            if (recentSet.Add(item.Id))
            {
                recentIds.Enqueue(item.Id);
                while (recentIds.Count > 48)
                {
                    var old = recentIds.Dequeue();
                    recentSet.Remove(old);
                }
            }
        }
        RenderBatch();
        if (animate) DesktopMotion.StaggerFadeUp(cardsGrid.Children, fromOffsetY: 22f, stepMs: 38, maxItems: 8);
    }

    int ResolveColumns()
    {
        double avail = Math.Max(320, (root.ActualWidth > 100 ? root.ActualWidth : page.ActualWidth - 72) - body.Padding.Left - body.Padding.Right);
        double scale = page.XamlRoot?.RasterizationScale ?? 1;
        return Math.Clamp(DesktopThemeGrid.Resolve(DesktopTheme.Options, avail, scale).Columns, 3, 6);
    }

    async Task FetchServerRandomFallbackAsync(int desired, bool animate)
    {
        serverRollCts?.Cancel();
        serverRollCts?.Dispose();
        var cts = serverRollCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            if (Access.Get<EmbyApiClient?>(page, "_client") is not { } client ||
                Access.Get<EmbySession?>(page, "_session") is not { } session)
                return;
            emptyText.Text = "正在从媒体库随机挑选影片…";
            var api = new EmbyPeopleApi(client, session.UserId);
            string types = activeFilter switch
            {
                FilterKind.Movies => "Movie",
                FilterKind.Series => "Series",
                _ => "Movie,Series",
            };
            string extra = activeFilter == FilterKind.Unwatched ? "&Filters=IsUnplayed" : "";
            string route = $"Users/{Uri.EscapeDataString(session.UserId)}/Items?Recursive=true&SortBy=Random&IncludeItemTypes={types}{extra}&Limit={Math.Max(desired * 2, 24)}&EnableTotalRecordCount=false&Fields=PrimaryImageAspectRatio,Overview,Genres,CommunityRating,ProductionYear,UserData";
            var response = await api.Get(route, cts.Token);
            if (cts.IsCancellationRequested || !open) return;
            if (!EmbyPeopleApi.Property(response, "Items", out var rows) || rows.ValueKind != System.Text.Json.JsonValueKind.Array)
                return;
            var items = System.Text.Json.JsonSerializer.Deserialize<EmbyItem[]>(rows.GetRawText(), new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            var valid = items.Where(i => !string.IsNullOrWhiteSpace(i.Id) && i.Type is "Movie" or "Series").Take(desired).ToArray();
            if (valid.Length == 0)
            {
                emptyText.Text = "当前筛选下暂无可随机的影视，试试切换筛选或刷新媒体库。";
                return;
            }
            currentBatch = valid;
            emptyText.Text = "当前筛选下暂无可随机的影视，试试切换筛选或刷新媒体库。";
            RenderBatch();
            if (animate) DesktopMotion.StaggerFadeUp(cardsGrid.Children, fromOffsetY: 22f, stepMs: 38, maxItems: 8);
        }
        catch
        {
            emptyText.Text = "当前筛选下暂无可随机的影视，试试切换筛选或刷新媒体库。";
        }
    }

    void RelayoutCards()
    {
        if (!IsOpen || currentBatch.Length == 0) return;
        int cols = ResolveColumns();
        if (cardsGrid.ColumnDefinitions.Count == cols) return;
        RenderBatch();
    }

    void CancelPosters()
    {
        posterCts?.Cancel();
        posterCts?.Dispose();
        posterCts = null;
    }

    void RenderBatch()
    {
        CancelPosters();
        cardsGrid.Children.Clear();
        cardsGrid.ColumnDefinitions.Clear();
        cardsGrid.RowDefinitions.Clear();
        emptyText.Visibility = currentBatch.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (currentBatch.Length == 0) return;

        int cols = ResolveColumns();
        int rows = (int)Math.Ceiling(currentBatch.Length / (double)cols);
        for (int c = 0; c < cols; c++) cardsGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++) cardsGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });

        var cts = posterCts = new CancellationTokenSource();
        double avail = Math.Max(320, (root.ActualWidth > 100 ? root.ActualWidth : page.ActualWidth) - body.Padding.Left - body.Padding.Right);
        double cardW = Math.Max(130, (avail - (cols - 1) * 14) / cols);
        double artH = cardW * 1.5;

        for (int idx = 0; idx < currentBatch.Length; idx++)
        {
            var item = currentBatch[idx];
            var tile = BuildTile(item, cardW, artH, cts.Token);
            Grid.SetRow(tile, idx / cols);
            Grid.SetColumn(tile, idx % cols);
            cardsGrid.Children.Add(tile);
        }
    }

    FrameworkElement BuildTile(EmbyItem item, double cardW, double artH, CancellationToken token)
    {
        var panel = new StackPanel { Spacing = 8 };
        double radius = Math.Min(DesktopTheme.Options.Radius, 14);
        var artHost = new Grid { Height = artH, Background = DesktopVisuals.Brush(lastPalette.Hover) };
        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 28,
            Foreground = DesktopVisuals.Brush(lastPalette.Secondary),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var img = new Image { Stretch = Stretch.UniformToFill };
        artHost.Children.Add(placeholder);
        artHost.Children.Add(img);

        if (item.CommunityRating is >= 0 and <= 10)
        {
            artHost.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new(8),
                Padding = new(7, 3, 7, 3),
                CornerRadius = new(7),
                Background = DesktopVisuals.Brush(0xCC10141B),
                Child = new TextBlock
                {
                    Text = "★ " + item.CommunityRating.Value.ToString("0.0"),
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = DesktopVisuals.Brush(0xFFF8E4AB),
                },
            });
        }

        artHost.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new(8),
            Padding = new(7, 3, 7, 3),
            CornerRadius = new(7),
            Background = DesktopVisuals.Brush(0xCC10141B),
            Child = new TextBlock
            {
                Text = item.Type == "Series" ? "剧集" : "电影",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = DesktopVisuals.Brush(0xFFFFFFFF),
            },
        });

        var hoverBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var hoverShade = new Border
        {
            Background = DesktopVisuals.Brush(0x72000000),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var playBtn = new Button
        {
            Width = 46,
            Height = 46,
            CornerRadius = new(23),
            Padding = new(0),
            Content = new FontIcon { Glyph = "\uE768", FontSize = 18, Foreground = DesktopVisuals.Brush(0xFFFFFFFF) },
        };
        DesktopLiquidGlass.Apply(playBtn, lastPalette, GlassButtonVariant.Floating, dark: true);
        playBtn.Click += async (_, _) => await DesktopCardActions.PlayItem(page, item);
        playBtn.Tapped += (_, e) => e.Handled = true;

        var dlBtn = new Button
        {
            Width = 38,
            Height = 38,
            CornerRadius = new(19),
            Padding = new(0),
            Content = new FontIcon { Glyph = "\uE896", FontSize = 16, Foreground = DesktopVisuals.Brush(0xFFFFFFFF) },
        };
        DesktopLiquidGlass.Apply(dlBtn, lastPalette, GlassButtonVariant.Floating, dark: true);
        dlBtn.Click += async (_, _) => await OfflineViewing.DownloadItemAsync(page, item);
        dlBtn.Tapped += (_, e) => e.Handled = true;

        hoverBar.Children.Add(playBtn);
        hoverBar.Children.Add(dlBtn);
        artHost.Children.Add(hoverShade);
        artHost.Children.Add(hoverBar);

        var frame = new Border
        {
            CornerRadius = new(radius),
            Child = artHost,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var visual = ElementCompositionPreview.GetElementVisual(artHost);
        var geo = visual.Compositor.CreateRoundedRectangleGeometry();
        visual.Clip = visual.Compositor.CreateGeometricClip(geo);
        artHost.SizeChanged += (_, _) =>
        {
            geo.Size = new((float)artHost.ActualWidth, (float)artHost.ActualHeight);
            geo.CornerRadius = new((float)radius, (float)radius);
        };
        PosterMotion.Attach(frame, artHost);

        frame.PointerEntered += (_, _) =>
        {
            hoverShade.Opacity = 1;
            hoverBar.Opacity = 1;
            hoverBar.IsHitTestVisible = true;
        };
        frame.PointerExited += (_, _) =>
        {
            hoverShade.Opacity = 0;
            hoverBar.Opacity = 0;
            hoverBar.IsHitTestVisible = false;
        };
        frame.Tapped += async (_, _) =>
        {
            try { await (Task)Access.Call(page, "ShowDetailAsync", item, img.Source as BitmapImage, null, null, null)!; }
            catch (Exception error) { PlaybackTransport.Write("Warning", "Desktop.Random", "打开随机详情失败；" + error.GetType().Name); }
        };

        var title = new TextBlock
        {
            Text = item.Name,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = DesktopVisuals.Brush(lastPalette.Text),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var metaParts = new List<string>(2);
        if (item.ProductionYear is > 1800) metaParts.Add(item.ProductionYear.Value.ToString());
        if (item.Genres is { Count: > 0 }) metaParts.Add(string.Join(" / ", item.Genres.Take(2)));
        var sub = new TextBlock
        {
            Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : (item.Type == "Series" ? "剧集" : "电影"),
            FontSize = 12,
            Foreground = DesktopVisuals.Brush(lastPalette.Secondary),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        panel.Children.Add(frame);
        panel.Children.Add(title);
        panel.Children.Add(sub);
        _ = LoadPosterAsync(item, img, placeholder, token);
        return panel;
    }

    async Task LoadPosterAsync(EmbyItem item, Image target, FontIcon placeholder, CancellationToken token)
    {
        try
        {
            var bmp = await BackgroundArtwork.CachedPosterAsync(page, item, "Primary", 360, token, null, null, PosterCacheRetention.Browse);
            if (bmp == null && !token.IsCancellationRequested
                && Access.Get<EmbyApiClient?>(page, "_client") is { } client
                && Access.Get<EmbySession?>(page, "_session") is { } session
                && Access.Get<PosterCacheService?>(page, "_posterCache") is { } cache)
            {
                string? tag = item.ImageTags?.GetValueOrDefault("Primary");
                if (!string.IsNullOrEmpty(tag))
                {
                    var req = new PosterCacheRequest(session.ServerId, session.UserId, item.Id, "Primary", tag, 360, 85, PosterCacheRetention.Browse);
                    var uri = client.BuildImageUri(item.Id, tag, 360);
                    var file = await cache.GetOrDownloadAsync(req, uri, token, PosterFetchPriority.Interactive, false, () => !token.IsCancellationRequested);
                    if (file != null && !token.IsCancellationRequested)
                        bmp = await (Task<BitmapImage?>)Access.Call(page, "LoadBitmapFromFileAsync", file.FilePath, token)!;
                }
            }
            if (bmp != null && !token.IsCancellationRequested)
            {
                target.Source = bmp;
                placeholder.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }
}
