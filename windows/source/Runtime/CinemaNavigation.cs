using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using RailPath = Microsoft.UI.Xaml.Shapes.Path;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Yingyu.Update;

internal sealed class CinemaNavigation
{
    static readonly ConditionalWeakTable<FrameworkElement, CinemaNavigation> Registry = new();
    internal static bool TryGoBack(FrameworkElement page) =>
        Registry.TryGetValue(page, out var nav) && nav.GoBack();
    internal static void OpenCacheManager(FrameworkElement page)
    {
        if (Registry.TryGetValue(page, out var nav)) nav.OpenCachePage();
    }
    internal static float ConsumeVerticalOffset(FrameworkElement page)
    {
        if (Registry.TryGetValue(page, out var nav) && nav.pendingVerticalOffset is { } offset)
        {
            nav.pendingVerticalOffset = null;
            return offset;
        }
        return 18f;
    }

    internal const double FloatingTop = 26;
    internal const double FloatingHeight = 42;
    internal const double FloatingBottom = FloatingTop + FloatingHeight;
    const double PrimarySlotSize = 40;
    const double PrimarySlotSpacing = 4;
    const float PrimaryStep = (float)(PrimarySlotSize + PrimarySlotSpacing);
    readonly FrameworkElement page;
    readonly Button search;
    readonly StackPanel? libraries;
    readonly Grid rail = new() { Name = "CinemaNavigationRail", RowSpacing = 8 };
    readonly Grid headerLanding = new() { Name = "CinemaHeaderLanding", VerticalAlignment = VerticalAlignment.Top };
    readonly Grid header = new() { Name = "CinemaFloatingHeader", VerticalAlignment = VerticalAlignment.Top, Margin = new(22, FloatingTop, 24, 0) };
    readonly StackPanel links = new() { Spacing = 3 };
    readonly StackPanel actions = new() { Spacing = 6 };
    readonly Dictionary<Button, object?> railActionContent = new();
    readonly Viewbox linksViewport = new()
    {
        Stretch = Stretch.Uniform,
        StretchDirection = StretchDirection.DownOnly,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    readonly StackPanel primary = new() { Spacing = PrimarySlotSpacing };
    readonly Grid primaryFrame = new() { Width = 48, Height = PrimarySlotSize * 2 + PrimarySlotSpacing + 8 };
    readonly Grid primaryHost = new() { Margin = new(4) };
    readonly Grid primaryBackdrop = new() { IsHitTestVisible = false };
    readonly Grid primaryIndicatorBackdrop = new() { IsHitTestVisible = false };
    readonly Border primaryIndicator = new()
    {
        Name = "CinemaPrimaryIndicator",
        Width = PrimarySlotSize,
        Height = PrimarySlotSize,
        CornerRadius = new(PrimarySlotSize / 2),
        BorderThickness = new(1),
        VerticalAlignment = VerticalAlignment.Top,
        HorizontalAlignment = HorizontalAlignment.Center,
        IsHitTestVisible = false,
        Opacity = 0,
    };
    readonly Border primarySurface = new() { CornerRadius = new(24), Padding = new(0), HorizontalAlignment = HorizontalAlignment.Center };
    readonly Border primaryRim = new() { CornerRadius = new(24), BorderThickness = new(1), IsHitTestVisible = false };
    readonly List<Button> primaryButtons = [];
    readonly Grid refreshSlot = new();
    readonly Grid settingsSlot = new();
    readonly Button homeButton = RoundButton("CinemaHome", "M3.5,10.5 L12,3.5 L20.5,10.5 M5.5,9.2 V20 H10 V14.5 H14 V20 H18.5 V9.2", "首页");
    readonly Button mediaButton = RoundButton("CinemaMediaLibrary", "M12,3.8 A8.2,8.2 0 1 1 11.99,3.8 Z M15.8,8.2 L13.5,13.5 L8.2,15.8 L10.5,10.5 Z", "媒体库");
    readonly Button favoritesButton = RoundButton("CinemaFavorites", "M12,20 C10,18.5 4,14.3 4,9.6 C4,5.4 9.1,4.5 12,8 C14.9,4.5 20,5.4 20,9.6 C20,14.3 14,18.5 12,20 Z", "收藏");
    readonly Button randomButton = RoundButton("CinemaRandomButton", "M4,7 H6 C10,7 13.5,17 17.5,17 H20 M17,14 L20,17 L17,20 M4,17 H6 C10,17 13.5,7 17.5,7 H20 M17,4 L20,7 L17,10", "随机推荐");
    readonly Button cacheButton = RoundButton("CinemaCacheButton", "M12,4 V15 M7.5,10.5 L12,15 L16.5,10.5 M5,16 V20 H19 V16", "缓存管理");
    readonly Button libraryPicker = new() { Name = "CinemaLibraryPicker" };
    readonly CinemaRandomPage randomPage;
    readonly CinemaCachePage cachePage;
    readonly List<(Border Surface, Grid Slot)> circles = [];
    int navSwitchEpoch;
    internal bool IsActive => active;
    internal bool IsRandomOpen => randomPage.IsOpen;
    internal bool IsCacheOpen => cachePage.IsOpen;

    // Top-left context pill + downward glass capsule library expander (Media Library only).
    readonly Grid contextArea = new() { Margin = new(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
    readonly Border contextSurface = FloatingSurface();
    readonly ScrollViewer libraryPillsScroller = new()
    {
        Name = "CinemaLibraryPillsScroller",
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        HorizontalScrollMode = ScrollMode.Disabled,
        VerticalScrollMode = ScrollMode.Auto,
        MaxHeight = 420,
        Margin = new(0, 8, 0, 0),
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
    };
    readonly StackPanel libraryPillsPanel = new()
    {
        Name = "CinemaLibraryPillsPanel",
        Orientation = Orientation.Vertical,
        Spacing = 8,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
    };
    readonly TextBlock location = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    readonly FontIcon pickerArrow = new() { Glyph = "\uE70D", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, RenderTransformOrigin = new(0.5, 0.5) };
    readonly RotateTransform pickerArrowRotate = new();
    readonly FontIcon pickerIcon = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 20 };

    // Top-right glass search box + user avatar quick-switch capsule.
    readonly Border searchSurface = FloatingSurface();
    readonly Grid searchSlot = new();
    readonly StackPanel searchBoxContent = new() { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
    readonly FontIcon searchBoxIcon = new() { Glyph = "\uE721", FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock searchText = new() { Text = "搜索片名、演员或拼音首字母", VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
    readonly Border accountHeaderSurface = new()
    {
        Name = "CinemaAccountHeaderSurface",
        Width = FloatingHeight,
        Height = FloatingHeight,
        CornerRadius = new(FloatingHeight / 2),
        Margin = new(12, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };
    readonly Grid accountHeaderSlot = new()
    {
        Name = "CinemaHeaderAvatarSlot",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    readonly List<(FrameworkElement Element, Panel Parent, Panel Slot, int Index, Thickness Margin, HorizontalAlignment Alignment, int Row, int Column)> positions = [];
    readonly List<(FrameworkElement View, int Column, int Span, Thickness Margin)> viewPositions = [];
    readonly object originalSearchContent;
    object? libraryOwner;
    string? lastLibraryId;
    Visibility? homeHeaderVisibility;
    bool active;
    bool librariesExpanded;
    int libraryAnimEpoch;
    bool primaryIndicatorInitialized;
    int? primarySelectedIndex;
    DesktopThemePalette lastColors;
    bool lastDark = true;
    bool adaptHomeContrast;
    CinemaSpotlight? homeSpotlight;
    readonly Dictionary<Button, (bool Light, bool Selected)> homeButtonBackdrop = new();
    bool surfacesStyled;
    DesktopThemePalette styledColors;
    bool styledDark;
    bool styledNavigationTransparency;
    bool styledNavigationReducedMotion;
    readonly List<(string Nav, string? LibraryId)> navHistory = [];
    string? trackedNav;
    string? trackedLibraryId;
    bool navigatingBack;
    int lastPageIndex;
    float? pendingVerticalOffset;
    bool refreshSpinHooked;
    readonly PointerEventHandler outsideDismissHandler;
    static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal CinemaNavigation(FrameworkElement page, Button search, StackPanel? libraries, KeyEventHandler windowKey, Action showSearch)
    {
        this.page = page;
        randomPage = new CinemaRandomPage(page);
        cachePage = new CinemaCachePage(page);
        Registry.AddOrUpdate(page, this);
        this.search = search;
        this.libraries = libraries;
        originalSearchContent = search.Content;
        outsideDismissHandler = OnPagePointerPressed;
        page.AddHandler(UIElement.PointerPressedEvent, outsideDismissHandler, handledEventsToo: true);
        page.Unloaded += (_, _) => page.RemoveHandler(UIElement.PointerPressedEvent, outsideDismissHandler);
        rail.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        rail.RowDefinitions.Add(new() { Height = GridLength.Auto });
        links.Spacing = 6;
        links.VerticalAlignment = VerticalAlignment.Center;
        AddPrimarySlot(homeButton, "CinemaHomeSlot");
        AddPrimarySlot(mediaButton, "CinemaMediaSlot");
        AddPrimarySlot(favoritesButton, "CinemaFavoritesSlot");
        ToolTipService.SetToolTip(randomButton, "随机推荐多部影视");
        randomButton.Click += (_, _) => OpenRandomPage();
        AddPrimarySlot(randomButton, "CinemaRandomSlot");
        ToolTipService.SetToolTip(cacheButton, "缓存管理与离线影片");
        cacheButton.Click += (_, _) => OpenCachePage();
        AddPrimarySlot(cacheButton, "CinemaCacheSlot");
        ElementCompositionPreview.SetIsTranslationEnabled(primaryIndicator, true);
        primaryIndicator.Child = primaryIndicatorBackdrop;
        primaryHost.Children.Add(primaryIndicator);
        primaryHost.Children.Add(primary);
        primaryFrame.Children.Add(primaryBackdrop);
        primaryFrame.Children.Add(primaryRim);
        primaryFrame.Children.Add(primaryHost);
        primarySurface.Child = primaryFrame;
        links.Children.Add(primarySurface);
        foreach (var slot in new[] { refreshSlot, settingsSlot }) AddCircle(actions, slot);
        linksViewport.Child = links;
        rail.Children.Add(linksViewport);
        Grid.SetRow(actions, 1);
        rail.Children.Add(actions);
        homeButton.Click += (_, _) =>
        {
            bool leavingOverlay = randomPage.IsOpen || cachePage.IsOpen;
            float dir = TrackVerticalDirection(0);
            randomPage.Close();
            cachePage.Close();
            SetLibrariesExpanded(false, animate: false);
            if (!leavingOverlay && Navigation == "Home" && HomePresentation.IsHome(page))
            {
                pendingVerticalOffset = null;
                HomePresentation.ResetSavedScroll(page);
                return;
            }
            PreviewPrimarySelection(PrimaryIndexOf(homeButton));
            location.Text = "首页";
            pickerIcon.Glyph = "\uE80F";
            if (leavingOverlay && Navigation == "Home" && Find<Grid>("LibraryView") is { } lv)
            {
                pendingVerticalOffset = null;
                DesktopMotion.TransitionView(lv, fromOffsetY: dir);
                ReferenceAppearance.Apply(page);
                return;
            }
            ScheduleFastNavigation(() => RunNavigation("HomeButton_Click", "HomeNavButton"));
        };
        mediaButton.Click += (_, _) =>
        {
            bool leavingOverlay = randomPage.IsOpen || cachePage.IsOpen;
            if (!leavingOverlay && ActiveLibraryId is not null) { ToggleLibraries(); return; }
            float dir = TrackVerticalDirection(1);
            randomPage.Close();
            cachePage.Close();
            PreviewPrimarySelection(PrimaryIndexOf(mediaButton));
            location.Text = "媒体库";
            pickerIcon.Glyph = "\uE8B7";
            if (leavingOverlay && ActiveLibraryId is not null && Find<Grid>("LibraryView") is { } lv)
            {
                pendingVerticalOffset = null;
                DesktopMotion.TransitionView(lv, fromOffsetY: dir);
                ReferenceAppearance.Apply(page);
                return;
            }
            ScheduleFastNavigation(OpenLibrary);
        };
        favoritesButton.Click += (_, _) =>
        {
            bool leavingOverlay = randomPage.IsOpen || cachePage.IsOpen;
            float dir = TrackVerticalDirection(2);
            randomPage.Close();
            cachePage.Close();
            SetLibrariesExpanded(false, animate: false);
            PreviewPrimarySelection(PrimaryIndexOf(favoritesButton));
            location.Text = "收藏";
            pickerIcon.Glyph = "\uEB51";
            if (leavingOverlay && Navigation == "Favorites" && Find<Grid>("LibraryView") is { } lv)
            {
                pendingVerticalOffset = null;
                DesktopMotion.TransitionView(lv, fromOffsetY: dir);
                ReferenceAppearance.Apply(page);
                return;
            }
            ScheduleFastNavigation(() => RunNavigation("FavoritesButton_Click", "FavoritesNavButton"));
        };

        pickerArrow.RenderTransform = pickerArrowRotate;
        var pickerLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        pickerLabel.Children.Add(pickerIcon);
        pickerLabel.Children.Add(location);
        pickerLabel.Children.Add(pickerArrow);
        libraryPicker.Content = pickerLabel;
        libraryPicker.MinWidth = 108;
        libraryPicker.MaxWidth = 192;
        libraryPicker.Height = FloatingHeight;
        libraryPicker.Padding = new(18, 0, 18, 0);
        libraryPicker.HorizontalContentAlignment = HorizontalAlignment.Center;
        libraryPicker.VerticalContentAlignment = VerticalAlignment.Center;
        libraryPicker.Click += (_, _) => ToggleLibraries();
        contextSurface.Child = libraryPicker;
        contextSurface.HorizontalAlignment = HorizontalAlignment.Left;

        ElementCompositionPreview.SetIsTranslationEnabled(libraryPillsPanel, true);
        libraryPillsScroller.Content = libraryPillsPanel;
        contextArea.RowDefinitions.Add(new() { Height = GridLength.Auto });
        contextArea.RowDefinitions.Add(new() { Height = GridLength.Auto });
        contextArea.Children.Add(contextSurface);
        Grid.SetRow(libraryPillsScroller, 1);
        contextArea.Children.Add(libraryPillsScroller);

        searchBoxContent.Children.Add(searchBoxIcon);
        searchBoxContent.Children.Add(searchText);
        searchSurface.Child = searchSlot;
        searchSurface.VerticalAlignment = VerticalAlignment.Top;
        accountHeaderSurface.Child = accountHeaderSlot;
        accountHeaderSurface.VerticalAlignment = VerticalAlignment.Top;

        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(contextArea);
        Grid.SetColumn(searchSurface, 1);
        header.Children.Add(searchSurface);
        Grid.SetColumn(accountHeaderSurface, 2);
        header.Children.Add(accountHeaderSurface);
        header.PreviewKeyDown += (sender, args) =>
        {
            if (args.Key == VirtualKey.Escape && librariesExpanded)
            {
                SetLibrariesExpanded(false, animate: true);
                args.Handled = true;
                return;
            }
            if (header.Parent != headerLanding) windowKey(sender, args);
        };
        headerLanding.Children.Add(header);
        Canvas.SetZIndex(rail, 15);
        Canvas.SetZIndex(headerLanding, 30);
    }

    static Border FloatingSurface() => new() { CornerRadius = new(FloatingHeight / 2) };

    static Button RoundButton(string name, string geometry, string label)
    {
        var button = new Button { Name = name, Content = RailGlyph(geometry) };
        AutomationProperties.SetName(button, label);
        return button;
    }

    static Viewbox RailGlyph(string geometry)
    {
        var path = (RailPath)XamlReader.Load($"""
            <Path xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  Width="24" Height="24" Data="{geometry}" Stretch="None"
                  StrokeThickness="1.75" StrokeLineJoin="Round" StrokeStartLineCap="Round" StrokeEndLineCap="Round" />
            """);
        return new Viewbox
        {
            Name = "CinemaRailGlyph", Width = 24, Height = 24, Child = path,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
    }

    void SetRailActionIcon(Button button, bool settings)
    {
        if (button.Content is Viewbox { Name: "CinemaRailGlyph" }) return;
        railActionContent.TryAdd(button, button.Content);
        button.Content = RailGlyph(settings
            ? "M10,3 H14 L14.5,6 L17,7.5 L19.7,6.5 L21.5,10 L19.2,12 L19.1,14 L21.2,16 L19.5,19.5 L16.6,18.5 L14,20 L13.5,22 H10.5 L10,20 L7.4,18.5 L4.5,19.5 L2.8,16 L4.9,14 L4.8,12 L2.5,10 L4.3,6.5 L7,7.5 L9.5,6 Z M15,12.5 A3,3 0 1 1 9,12.5 A3,3 0 1 1 15,12.5"
            : "M19.5,10 A7.8,7.8 0 1 0 19,16 M19.5,5 V10 H14.5");
    }

    void AddCircle(StackPanel group, Grid slot)
    {
        var surface = new Border
        {
            Child = slot,
            Width = 42,
            Height = 42,
            BorderThickness = new(0),
            CornerRadius = new(21),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        group.Children.Add(surface);
        circles.Add((surface, slot));
    }

    T? Find<T>(string name) where T : class
        => page.GetType().GetField(name, Flags)?.GetValue(page) as T ?? page.FindName(name) as T;

    string? Navigation => Find<object>("_activeNavigation")?.ToString();
    string? ActiveLibraryId => Navigation == "Library" ? Find<string>("_activeLibraryId") : null;

    Button[] LibraryButtons() => libraries?.Children.OfType<Button>().Where(button => button.Tag is string).ToArray() ?? [];

    static string LibraryName(Button button) => button.Content switch
    {
        string label when !string.IsNullOrWhiteSpace(label) => label,
        Panel panel when panel.Children.OfType<TextBlock>().FirstOrDefault() is { Text.Length: > 0 } title => title.Text,
        _ => button.Tag as string ?? "媒体库"
    };

    void ScheduleFastNavigation(Action navigate)
    {
        int epoch = ++navSwitchEpoch;
        // Let the current compositor frame commit the sliding pill & header label at 0ms,
        // then run the host navigation with LatestGrid detached during bulk ObservableCollection
        // mutations so FillCollection / Clear run in pure memory (<5ms instead of ~800ms COM storm).
        if (!page.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (epoch != navSwitchEpoch || !active) return;
            RunWithDetachedGrid(navigate);
        }))
        {
            RunWithDetachedGrid(navigate);
        }
    }

    void RunWithDetachedGrid(Action navigate)
    {
        var grid = Find<GridView>("LatestGrid");
        object? items = null;
        bool detached = false;
        if (grid is not null && grid.ItemsSource is { } existing)
        {
            items = existing;
            grid.ItemsSource = null;
            detached = true;
        }
        try
        {
            navigate();
        }
        finally
        {
            if (detached && grid is not null && grid.ItemsSource is null)
            {
                grid.ItemsSource = items;
            }
        }
    }

    void SelectLibrary(Button button)
    {
        if (!active || libraries?.Children.Contains(button) != true) return;
        randomPage.Close();
        lastLibraryId = button.Tag as string;
        SetLibrariesExpanded(false, animate: true);
        RunWithDetachedGrid(() => Access.Call(page, "LibraryNavButton_Click", button, new RoutedEventArgs()));
    }

    void RunNavigation(string handler, string control)
    {
        if (active && Find<Button>(control) is { IsEnabled: true } button)
            Access.Call(page, handler, button, new RoutedEventArgs());
    }

    void OpenLibrary()
    {
        var buttons = LibraryButtons();
        var target = buttons.FirstOrDefault(button => Equals(button.Tag, lastLibraryId)) ?? buttons.FirstOrDefault();
        if (target is null) return;
        SelectLibrary(target);
    }

    int AddPrimarySlot(Button button, string? slotName = null)
    {
        var slot = new Grid { Name = slotName ?? "", Width = PrimarySlotSize, Height = PrimarySlotSize };
        slot.Children.Add(button);
        primary.Children.Add(slot);
        primaryButtons.Add(button);
        int count = primaryButtons.Count;
        primaryFrame.Height = PrimarySlotSize * count + PrimarySlotSpacing * Math.Max(0, count - 1) + 8;
        return count - 1;
    }

    int? PrimaryIndexOf(Button button)
    {
        int idx = primaryButtons.IndexOf(button);
        return idx >= 0 ? idx : null;
    }

    float TrackVerticalDirection(int targetIndex)
    {
        float dir = targetIndex > lastPageIndex ? 72f : targetIndex < lastPageIndex ? -72f : 22f;
        lastPageIndex = targetIndex;
        pendingVerticalOffset = dir;
        return dir;
    }

    int CurrentUnderlyingPageIndex() => Navigation switch
    {
        "Library" => 1,
        "Favorites" => 2,
        _ => 0,
    };

    void OpenRandomPage()
    {
        if (!active || Find<Grid>("ShellGrid") is not { } shell) return;
        SetLibrariesExpanded(false, animate: false);
        cachePage.Close();
        bool alreadyOpen = randomPage.IsOpen;
        float dir = alreadyOpen ? 16f : TrackVerticalDirection(3);
        pendingVerticalOffset = null;
        PreviewPrimarySelection(PrimaryIndexOf(randomButton));
        var palette = ReferenceSurfaces.Palette(page);
        bool dark = ReferenceSurfaces.Dark(page);
        randomPage.Open(shell, palette, dark, dir);
        if (alreadyOpen) randomPage.Roll(animate: true);
        ReferenceAppearance.Apply(page);
    }

    internal void OpenCachePage()
    {
        if (Find<Grid>("SettingsView") is { Visibility: Visibility.Visible })
            DesktopSettings.CloseImmediate(page);
        if (!active && Find<Grid>("DetailView") is { Visibility: Visibility.Visible } && Find<Button>("DetailBackButton") is { } detailBack)
        {
            if (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(detailBack)?.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke) is Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider invoker)
                invoker.Invoke();
            ReferenceAppearance.ApplyAfterNavigation(page);
        }
        if (!active || Find<Grid>("ShellGrid") is not { } shell) return;
        SetLibrariesExpanded(false, animate: false);
        randomPage.Close();
        float dir = cachePage.IsOpen ? 16f : TrackVerticalDirection(4);
        pendingVerticalOffset = null;
        PreviewPrimarySelection(PrimaryIndexOf(cacheButton));
        var palette = ReferenceSurfaces.Palette(page);
        bool dark = ReferenceSurfaces.Dark(page);
        cachePage.Open(shell, palette, dark, dir);
        ReferenceAppearance.Apply(page);
    }

    internal void SuspendFloatingHeaderForSettings(DesktopThemePalette palette)
    {
        if (!active) return;
        SetLibrariesExpanded(false, animate: false);
        rail.IsHitTestVisible = false;
        headerLanding.IsHitTestVisible = false;
        DesktopWindowFoundation.ClearCinemaHeader(DesktopWindowSurface.FindMainWindow(), header);
        bool dark = ReferenceSurfaces.Dark(page);
        if (randomPage.IsOpen) randomPage.ApplyTheme(palette, dark);
        if (cachePage.IsOpen) cachePage.ApplyTheme(palette, dark);
    }

    void ToggleLibraries()
    {
        if (!active || ActiveLibraryId is null || LibraryButtons().Length == 0)
        {
            SetLibrariesExpanded(false, animate: false);
            return;
        }
        SetLibrariesExpanded(!librariesExpanded, animate: true);
    }

    void OnPagePointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!librariesExpanded) return;
        for (DependencyObject? node = args.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, contextSurface) || ReferenceEquals(node, libraryPillsScroller)) return;
        }
        SetLibrariesExpanded(false, animate: true);
    }

    void TrackNavigation(string? nav, string? libId)
    {
        if (string.IsNullOrEmpty(nav)) return;
        if (trackedNav == nav && trackedLibraryId == libId) return;
        if (!navigatingBack && !string.IsNullOrEmpty(trackedNav))
        {
            navHistory.Add((trackedNav, trackedLibraryId));
            if (navHistory.Count > 24) navHistory.RemoveAt(0);
        }
        trackedNav = nav;
        trackedLibraryId = libId;
        navigatingBack = false;
    }

    bool GoBack()
    {
        if (!active) return false;
        if (randomPage.IsOpen || cachePage.IsOpen)
        {
            int targetIdx = CurrentUnderlyingPageIndex();
            float dir = TrackVerticalDirection(targetIdx);
            pendingVerticalOffset = null;
            randomPage.Close();
            cachePage.Close();
            if (Find<Grid>("LibraryView") is { } lv)
                DesktopMotion.TransitionView(lv, fromOffsetY: dir);
            ReferenceAppearance.Apply(page);
            return true;
        }
        if (navHistory.Count == 0) return false;
        var previous = navHistory[^1];
        navHistory.RemoveAt(navHistory.Count - 1);
        int prevTarget = previous.Nav switch { "Library" => 1, "Favorites" => 2, _ => 0 };
        TrackVerticalDirection(prevTarget);
        navigatingBack = true;
        SetLibrariesExpanded(false, animate: false);
        if (previous.Nav == "Home")
        {
            PreviewPrimarySelection(0);
            ScheduleFastNavigation(() => RunNavigation("HomeButton_Click", "HomeNavButton"));
            return true;
        }
        if (previous.Nav == "Favorites")
        {
            PreviewPrimarySelection(null);
            ScheduleFastNavigation(() => RunNavigation("FavoritesButton_Click", "FavoritesNavButton"));
            return true;
        }
        if (previous.Nav == "Library")
        {
            var target = LibraryButtons().FirstOrDefault(b => Equals(b.Tag, previous.LibraryId)) ?? LibraryButtons().FirstOrDefault();
            if (target is not null)
            {
                PreviewPrimarySelection(1);
                ScheduleFastNavigation(() => RunWithDetachedGrid(() => Access.Call(page, "LibraryNavButton_Click", target, new RoutedEventArgs())));
                return true;
            }
        }
        navigatingBack = false;
        return false;
    }

    void RebuildLibraryPills(DesktopThemePalette colors, bool dark)
    {
        libraryPillsPanel.Children.Clear();
        var current = ActiveLibraryId;
        var buttons = LibraryButtons();
        double pillWidth = Math.Max(118, contextSurface.ActualWidth);
        foreach (var source in buttons)
        {
            var target = source;
            bool selected = Equals(target.Tag, current);
            string label = LibraryName(target);
            var pillSurface = new Border
            {
                CornerRadius = new(23),
                HorizontalAlignment = HorizontalAlignment.Left,
                MinWidth = pillWidth,
            };
            var pillButton = new Button
            {
                Content = new TextBlock
                {
                    Text = label,
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                Height = 46,
                MinHeight = 46,
                MinWidth = pillWidth,
                Padding = new(18, 0, 18, 0),
                CornerRadius = new(23),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(pillButton, $"切换到{label}");
            AutomationProperties.SetItemStatus(pillButton, selected ? "当前位置" : "");
            DesktopInputBehavior.Toolbar(pillButton, colors);
            pillButton.CornerRadius = new(23);
            Paint(pillButton, colors, selected, dark, glassSelection: true);
            pillButton.Click += (_, _) => SelectLibrary(target);
            pillSurface.Child = pillButton;
            DesktopLiquidGlass.ApplySurface(pillSurface, colors, dark, selected);
            libraryPillsPanel.Children.Add(pillSurface);
        }
    }

    void SetLibrariesExpanded(bool expanded, bool animate)
    {
        bool allow = active && ActiveLibraryId is not null && LibraryButtons().Length > 0;
        bool next = expanded && allow;
        bool changed = librariesExpanded != next;
        librariesExpanded = next;
        int epoch = ++libraryAnimEpoch;
        pickerArrowRotate.Angle = next ? 180 : 0;

        var visual = ElementCompositionPreview.GetElementVisual(libraryPillsPanel);
        if (!next)
        {
            if (changed && animate && !DesktopTheme.Options.ReducedMotion && libraryPillsScroller.Visibility == Visibility.Visible)
            {
                libraryPillsScroller.IsHitTestVisible = false;
                var compositor = visual.Compositor;
                var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                var slide = compositor.CreateScalarKeyFrameAnimation();
                slide.InsertKeyFrame(1.0f, -12f, ease);
                slide.Duration = TimeSpan.FromMilliseconds(150);
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(1.0f, 0f, ease);
                fade.Duration = TimeSpan.FromMilliseconds(140);
                visual.StartAnimation("Translation.Y", slide);
                visual.StartAnimation("Opacity", fade);
                batch.Completed += (_, _) =>
                {
                    if (epoch != libraryAnimEpoch || librariesExpanded) return;
                    libraryPillsScroller.Visibility = Visibility.Collapsed;
                    libraryPillsScroller.IsHitTestVisible = true;
                    libraryPillsPanel.Children.Clear();
                };
                batch.End();
            }
            else
            {
                visual.StopAnimation("Translation.Y");
                visual.StopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Opacity = 0f;
                libraryPillsScroller.Visibility = Visibility.Collapsed;
                libraryPillsScroller.IsHitTestVisible = true;
                libraryPillsPanel.Children.Clear();
            }
            return;
        }

        RebuildLibraryPills(lastColors, lastDark);
        libraryPillsScroller.IsHitTestVisible = true;
        libraryPillsScroller.Visibility = Visibility.Visible;

        if (changed && animate && !DesktopTheme.Options.ReducedMotion)
        {
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
            var slide = compositor.CreateScalarKeyFrameAnimation();
            slide.InsertKeyFrame(0.0f, -14f);
            slide.InsertKeyFrame(1.0f, 0f, ease);
            slide.Duration = TimeSpan.FromMilliseconds(200);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0.0f, 0f);
            fade.InsertKeyFrame(1.0f, 1f, ease);
            fade.Duration = TimeSpan.FromMilliseconds(170);
            visual.StartAnimation("Translation.Y", slide);
            visual.StartAnimation("Opacity", fade);
        }
        else
        {
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
        }
    }

    void Move(FrameworkElement? element, Panel destination)
    {
        if (element?.Parent is not Panel parent || ReferenceEquals(parent, destination)) return;
        int index = parent.Children.IndexOf(element);
        if (index < 0) return;
        positions.Add((element, parent, destination, index, element.Margin, element.HorizontalAlignment, Grid.GetRow(element), Grid.GetColumn(element)));
        parent.Children.RemoveAt(index);
        Grid.SetRow(element, 0);
        Grid.SetColumn(element, 0);
        destination.Children.Add(element);
    }

    internal void Apply(Grid shell, Border bar, bool home, DesktopThemePalette palette)
    {
        var profile = Find<Button>("ProfileSwitchButton");
        if (!active)
        {
            active = true;
            shell.Children.Add(rail);
            shell.Children.Add(headerLanding);
            var refreshBtn = Find<Button>("GlobalRefreshButton");
            Move(refreshBtn, refreshSlot);
            if (!refreshSpinHooked && refreshBtn is not null)
            {
                refreshSpinHooked = true;
                refreshBtn.Click += (_, _) =>
                {
                    if (refreshBtn.Content is FrameworkElement icon)
                        DesktopMotion.SpinOnce(icon);
                };
            }
            Move(Find<Button>("SettingsButton"), settingsSlot);
            Move(profile, accountHeaderSlot);
            Move(search, searchSlot);
            foreach (var name in new[] { "LibraryView", "CollectionView" })
            {
                if (Find<Grid>(name) is not { } view || !shell.Children.Contains(view)) continue;
                viewPositions.Add((view, Grid.GetColumn(view), Grid.GetColumnSpan(view), view.Margin));
                Grid.SetColumn(view, 1);
                Grid.SetColumnSpan(view, Math.Max(1, shell.ColumnDefinitions.Count - 1));
                if (name == "CollectionView")
                {
                    var margin = view.Margin;
                    view.Margin = new(margin.Left, Math.Max(margin.Top, FloatingBottom + 12), margin.Right, margin.Bottom);
                }
            }
        }

        rail.IsHitTestVisible = true;
        headerLanding.IsHitTestVisible = true;
        bar.Visibility = Visibility.Collapsed;
        shell.RowDefinitions[0].Height = new(0);
        shell.ColumnDefinitions[0].Width = new(72);
        SetHomeHeader(home);
        Grid.SetRowSpan(rail, shell.RowDefinitions.Count);
        Grid.SetRowSpan(headerLanding, shell.RowDefinitions.Count);
        Grid.SetColumnSpan(headerLanding, shell.ColumnDefinitions.Count);
        rail.Margin = new(11, 56, 9, 15);

        var highContrast = palette.Background == palette.Surface && palette.Accent == palette.Text;
        var account = Find<object>("_session");
        if (!ReferenceEquals(account, libraryOwner)) { libraryOwner = account; lastLibraryId = null; navHistory.Clear(); trackedNav = null; trackedLibraryId = null; randomPage.Close(); cachePage.Close(); }
        bool randomOpen = randomPage.IsOpen;
        bool cacheOpen = cachePage.IsOpen;
        bool pageDark = ReferenceSurfaces.Dark(page);
        var dark = (!randomOpen && !cacheOpen && home && !HomePresentation.IsScrolledPastHero(page)) || pageDark;
        bool railDark = pageDark;
        var colors = highContrast ? palette : palette with
        {
            Text = dark ? 0xFFF6F7FA : 0xFF161A24,
            Accent = dark ? 0xFFFFFFFF : 0xFF1E222B,
            Outline = dark ? 0x80FFFFFF : 0x55161A24,
            Hover = dark ? 0xFF262B38 : 0xFFE6E8EF,
            Selection = dark ? 0xFF313848 : 0xFFDCE0E8,
            Surface = dark ? 0xD81B202C : 0xE6FFFFFF
        };
        var railColors = highContrast ? palette : palette with
        {
            Text = railDark ? 0xFFF6F7FA : 0xFF161A24,
            Accent = railDark ? 0xFFFFFFFF : 0xFF1E222B,
            Outline = railDark ? 0x80FFFFFF : 0x66161A24,
            Hover = railDark ? 0xFF262B38 : 0xFFE6E8EF,
            Selection = railDark ? 0xFF313848 : 0xFFDCE0E8,
            Surface = railDark ? 0xD81B202C : 0xE8FFFFFF
        };
        lastColors = railColors;
        lastDark = railDark;
        bool themeChanged = !surfacesStyled || styledColors != colors || styledDark != dark;
        styledColors = colors;
        styledDark = dark;
        surfacesStyled = true;
        bool reducedMotion = DesktopTheme.Options.ReducedMotion;
        bool transparentNavigation = !highContrast && DesktopLiquidGlass.TransparencyEnabled();
        adaptHomeContrast = home && !randomOpen && !cacheOpen && !pageDark && transparentNavigation;
        bool motionChanged = styledNavigationReducedMotion != reducedMotion;
        bool transparencyChanged = styledNavigationTransparency != transparentNavigation;
        if (themeChanged || motionChanged || transparencyChanged)
        {
            DesktopLiquidGlass.ApplyNavigationGlass(primaryRim, primaryBackdrop, railColors, railDark, transparentNavigation);
            DesktopLiquidGlass.ApplyNavigationGlass(primaryIndicator, primaryIndicatorBackdrop, railColors, railDark,
                transparentNavigation, selected: true);
            styledNavigationTransparency = transparentNavigation;
            styledNavigationReducedMotion = reducedMotion;
        }

        if (randomOpen)
            randomPage.Resume(shell, palette, ReferenceSurfaces.Dark(page));
        else
            randomPage.EnsureAttached(shell);

        if (cacheOpen)
            cachePage.Resume(shell, palette, ReferenceSurfaces.Dark(page));
        else
            cachePage.EnsureAttached(shell);

        var foreground = DesktopVisuals.Brush(colors.Text);
        var mutedForeground = DesktopVisuals.Brush(dark ? 0xCCFFFFFF : 0xB8161A24);
        if (themeChanged || transparencyChanged)
        {
            DesktopLiquidGlass.ApplySurface(contextSurface, colors, dark);
            DesktopLiquidGlass.ApplySurface(searchSurface, colors, dark);
        }
        if (profile is not null)
        {
            accountHeaderSurface.Visibility = profile.Visibility;
            if (themeChanged || transparencyChanged) DesktopLiquidGlass.ApplySurface(accountHeaderSurface, colors, dark);
            AccountAvatars.Style(page);
        }
        else
        {
            accountHeaderSurface.Visibility = Visibility.Collapsed;
        }

        var current = ActiveLibraryId;
        if (current is not null) lastLibraryId = current;
        var activeLibrary = LibraryButtons().FirstOrDefault(button => Equals(button.Tag, current));
        var navigation = Navigation;
        bool collection = Find<Grid>("CollectionView")?.Visibility == Visibility.Visible;
        bool settingsOpen = Find<Grid>("SettingsView")?.Visibility == Visibility.Visible;
        if (!collection && !settingsOpen && !randomOpen && !cacheOpen) TrackNavigation(home ? "Home" : navigation, current);
        bool isLibrary = !randomOpen && !cacheOpen && !collection && !settingsOpen && navigation == "Library";
        if (!collection && activeLibrary is not null && Find<TextBlock>("PageTitleText") is { } pageTitle)
        {
            var name = LibraryName(activeLibrary);
            if (pageTitle.Text != name) pageTitle.Text = name;
        }
        location.Text = cacheOpen ? "缓存管理" : randomOpen ? "随机推荐" : settingsOpen ? "设置" : collection ? "合集" : home ? "首页" : navigation switch
        {
            "Library" => "媒体库",
            "Favorites" => "收藏",
            "History" => "观看记录",
            _ => "首页"
        };

        bool canExpandLibraries = isLibrary && LibraryButtons().Length > 0;
        pickerArrow.Visibility = canExpandLibraries ? Visibility.Visible : Visibility.Collapsed;
        libraryPicker.IsHitTestVisible = canExpandLibraries;
        libraryPicker.IsTabStop = canExpandLibraries;
        if (!canExpandLibraries && librariesExpanded)
            SetLibrariesExpanded(false, animate: false);
        else if (librariesExpanded)
            RebuildLibraryPills(colors, dark);

        AutomationProperties.SetName(libraryPicker, canExpandLibraries
            ? (activeLibrary is null ? "媒体库，展开切换" : $"媒体库，当前为{LibraryName(activeLibrary)}，展开切换")
            : location.Text);
        pickerIcon.Glyph = cacheOpen ? "\uE896" : randomOpen ? "\uE8B1" : home ? "\uE80F" : navigation == "Favorites" ? "\uEB51" : "\uE8B7";
        location.Foreground = pickerArrow.Foreground = pickerIcon.Foreground = foreground;
        searchBoxIcon.Foreground = mutedForeground;
        searchText.Foreground = mutedForeground;

        if (themeChanged)
        {
            DesktopInputBehavior.Toolbar(libraryPicker, colors);
            libraryPicker.CornerRadius = new(FloatingHeight / 2);
            libraryPicker.Foreground = foreground;
            libraryPicker.Background = DesktopVisuals.Brush(0);

            // Restore sleek wider/slimmer glass search pill inside searchSurface.
            if (!ReferenceEquals(search.Content, searchBoxContent))
                search.Content = searchBoxContent;
            const double searchHeight = 36;
            searchSurface.Height = searchSurface.MinHeight = searchHeight;
            searchSurface.CornerRadius = new(searchHeight / 2);
            searchSurface.VerticalAlignment = VerticalAlignment.Center;
            search.Width = double.NaN;
            search.MinWidth = 310;
            search.Height = search.MinHeight = searchHeight;
            search.Padding = new(16, 0, 20, 0);
            search.Margin = new(0);
            search.HorizontalContentAlignment = HorizontalAlignment.Left;
            search.VerticalContentAlignment = VerticalAlignment.Center;
            DesktopInputBehavior.Toolbar(search, colors);
            search.CornerRadius = new(searchHeight / 2);
            search.Background = DesktopVisuals.Brush(0);
            search.BorderThickness = new(0);
            search.Foreground = mutedForeground;
        }
        else if (!ReferenceEquals(search.Content, searchBoxContent))
        {
            search.Content = searchBoxContent;
        }

        // Key off Navigation directly rather than HomePresentation.IsHome (which waits for
        // _activeSnapshotKey == "home"), preventing transient null resets that kill upward slides.
        int? targetPrimary = settingsOpen ? null
            : cacheOpen ? PrimaryIndexOf(cacheButton)
            : randomOpen ? PrimaryIndexOf(randomButton)
            : collection ? null
            : (home || navigation == "Home") ? PrimaryIndexOf(homeButton)
            : navigation == "Library" ? PrimaryIndexOf(mediaButton)
            : navigation == "Favorites" ? PrimaryIndexOf(favoritesButton)
            : null;
        AnimatePrimaryIndicator(targetPrimary, animate: primaryIndicatorInitialized && !motionChanged, force: motionChanged);

        for (int index = 0; index < primaryButtons.Count; index++)
        {
            var button = primaryButtons[index];
            bool selected = targetPrimary == index;
            AutomationProperties.SetItemStatus(button, selected ? "当前位置" : "");
            if (themeChanged || button.Width != PrimarySlotSize)
            {
                button.Width = button.MinWidth = PrimarySlotSize;
                button.Height = button.MinHeight = PrimarySlotSize;
                button.Margin = new(0);
                button.Padding = new(0);
                button.HorizontalAlignment = HorizontalAlignment.Center;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                DesktopInputBehavior.Toolbar(button, colors);
                button.CornerRadius = new(PrimarySlotSize / 2);
            }
            Paint(button, railColors, selected, railDark, glassSelection: true);
        }

        var settingsButton = Find<Button>("SettingsButton");
        foreach (var (surface, slot) in circles)
        {
            var button = slot.Children.OfType<Button>().FirstOrDefault();
            surface.Visibility = button?.Visibility ?? Visibility.Collapsed;
            if (button is null) continue;
            bool isSettings = ReferenceEquals(button, settingsButton);
            SetRailActionIcon(button, isSettings);
            bool selected = isSettings && settingsOpen;
            bool prevSelected = Equals(surface.Tag, true);
            AutomationProperties.SetItemStatus(button, selected ? "当前位置" : "");
            if (themeChanged || transparencyChanged || prevSelected != selected || surface.Tag is null)
            {
                surface.Tag = selected;
                DesktopLiquidGlass.ApplySurface(surface, railColors, railDark, selected);
                button.Width = button.MinWidth = 40;
                button.Height = button.MinHeight = 40;
                button.Margin = new(0);
                button.Padding = new(0);
                button.HorizontalAlignment = HorizontalAlignment.Center;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                DesktopInputBehavior.Toolbar(button, railColors);
                button.CornerRadius = new(20);
            }
            Paint(button, railColors, selected, railDark, glassSelection: true);
        }
        DesktopWindowFoundation.SetCinemaHeader(DesktopWindowSurface.FindMainWindow(), header, headerLanding, colors,
            search, libraryPicker);
        if (adaptHomeContrast && homeSpotlight is { } spotlight)
            ApplyHomeContrast(spotlight, force: true);
    }

    internal static void UpdateHomeContrast(FrameworkElement page, CinemaSpotlight spotlight)
    {
        if (!Registry.TryGetValue(page, out var nav)) return;
        nav.homeSpotlight = spotlight;
        if (nav.active && nav.adaptHomeContrast) nav.ApplyHomeContrast(spotlight);
    }

    void ApplyHomeContrast(CinemaSpotlight spotlight, bool force = false)
    {
        if (!spotlight.Scene.IsLoaded || spotlight.Scene.Visibility != Visibility.Visible) return;
        // Left vertical rail & bottom action circles now always carry a Light-mode frosted glass
        // surface in Light theme so their dark icons stay 100% legible over both hero art and white
        // shelves (never flipping to white-on-white when returning from Settings).
        // Adapt only the top floating header pills that sit directly across the hero artwork.
        bool headerLight = spotlight.BackdropAt(contextSurface).Light;
        location.Foreground = pickerArrow.Foreground = pickerIcon.Foreground =
            DesktopLiquidGlass.ContrastInk(headerLight, location.Foreground);
        bool searchLight = spotlight.BackdropAt(searchSurface).Light;
        searchBoxIcon.Foreground = searchText.Foreground =
            DesktopLiquidGlass.ContrastInk(searchLight, searchText.Foreground);
    }

    void PreviewPrimarySelection(int? targetIndex)
    {
        if (!active || !primaryIndicatorInitialized || primarySelectedIndex == targetIndex) return;
        AnimatePrimaryIndicator(targetIndex, animate: true);
        for (int i = 0; i < primaryButtons.Count; i++)
            Paint(primaryButtons[i], lastColors, targetIndex == i, lastDark, glassSelection: true);
        if (adaptHomeContrast && homeSpotlight is { } spotlight) ApplyHomeContrast(spotlight, force: true);
    }

    void AnimatePrimaryIndicator(int? targetIndex, bool animate, bool force = false)
    {
        if (!force && primaryIndicatorInitialized && primarySelectedIndex == targetIndex) return;
        bool allowMotion = animate && !DesktopTheme.Options.ReducedMotion && primaryIndicator.IsLoaded;

        if (targetIndex is int index)
        {
            float targetY = index * PrimaryStep;
            bool slide = allowMotion && primarySelectedIndex.HasValue && primarySelectedIndex.Value != index;
            bool fadeIn = allowMotion && !primarySelectedIndex.HasValue;

            primaryIndicator.Opacity = 1;
            DesktopMotion.SpringSlideY(primaryIndicator, targetY, animate: slide);
            SetPrimaryIndicatorShape(slide);
            DesktopMotion.FadeTo(primaryIndicator, 1f, durationMs: 170, animate: fadeIn);
        }
        else if (allowMotion && primarySelectedIndex.HasValue)
        {
            SetPrimaryIndicatorShape(false);
            DesktopMotion.FadeTo(primaryIndicator, 0f, durationMs: 150, animate: true);
        }
        else
        {
            SetPrimaryIndicatorShape(false);
            DesktopMotion.FadeTo(primaryIndicator, 0f, durationMs: 0, animate: false);
            primaryIndicator.Opacity = 0;
        }

        primarySelectedIndex = targetIndex;
        primaryIndicatorInitialized = true;
    }

    void SetPrimaryIndicatorShape(bool travelling)
    {
        var visual = ElementCompositionPreview.GetElementVisual(primaryIndicator);
        visual.CenterPoint = new Vector3((float)PrimarySlotSize / 2, (float)PrimarySlotSize / 2, 0);
        if (!travelling)
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }

        var scale = visual.Compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0.25f, new Vector3(0.96f, 1.14f, 1));
        scale.InsertKeyFrame(1f, Vector3.One);
        scale.Duration = TimeSpan.FromMilliseconds(210);
        visual.StartAnimation("Scale", scale);
    }

    static void Paint(Button button, DesktopThemePalette colors, bool selected, bool dark, bool glassSelection = false,
        bool? lightBackdrop = null)
    {
        uint iconColor = dark ? 0xD8FFFFFF : 0xCC161A24;
        if (glassSelection && DesktopLiquidGlass.IsHighContrast(colors))
            iconColor = colors.Text;
        else if (selected && glassSelection)
            iconColor = DesktopLiquidGlass.SelectedForeground(colors, lightBackdrop);
        else if (selected)
            iconColor = dark ? 0xFF10131A : 0xFFFFFFFF;
        var text = !selected && lightBackdrop is { } light ? DesktopLiquidGlass.ContrastInk(light) : DesktopVisuals.Brush(iconColor);
        var hoverText = lightBackdrop.HasValue ? text : DesktopVisuals.Brush(selected ? iconColor : colors.Text);
        var hoverBg = DesktopVisuals.Brush(0);
        var pressBg = DesktopVisuals.Brush(0);
        button.Foreground = text;
        button.Background = DesktopVisuals.Brush(0);
        button.BorderThickness = new(0);
        foreach (var part in UiElements.Descendants(button))
        {
            if (part is IconElement icon) icon.Foreground = text;
            if (part is TextBlock label) label.Foreground = text;
        }
        if (button.Content is IconElement symbol) symbol.Foreground = text;
        if (button.Content is Viewbox { Child: RailPath path }) path.Stroke = text;
        button.Resources["ButtonForeground"] = text;
        button.Resources["ButtonForegroundPointerOver"] = hoverText;
        button.Resources["ButtonForegroundPressed"] = hoverText;
        button.Resources["ButtonBackground"] = DesktopVisuals.Brush(0);
        button.Resources["ButtonBackgroundPointerOver"] = hoverBg;
        button.Resources["ButtonBackgroundPressed"] = pressBg;
    }

    void SetHomeHeader(bool home)
    {
        if (Find<Grid>("LibraryHeaderGrid") is not { } libraryHeader) return;
        if (home)
        {
            homeHeaderVisibility ??= libraryHeader.Visibility;
            libraryHeader.Visibility = Visibility.Collapsed;
        }
        else if (homeHeaderVisibility is { } previous)
        {
            libraryHeader.Visibility = previous;
            homeHeaderVisibility = null;
        }
    }

    internal void Restore(bool closeRandom = false)
    {
        if (closeRandom) { randomPage.Close(); cachePage.Close(); }
        else { randomPage.Suspend(); cachePage.Suspend(); }
        if (!active) return;
        active = false;
        rail.IsHitTestVisible = true;
        headerLanding.IsHitTestVisible = true;
        surfacesStyled = false;
        SetLibrariesExpanded(false, animate: false);
        primaryIndicatorInitialized = false;
        primarySelectedIndex = null;
        WindowsLiquidGlassEngine.Detach(primaryBackdrop);
        WindowsLiquidGlassEngine.Detach(primaryIndicatorBackdrop);
        SetHomeHeader(false);
        foreach (var (view, column, span, margin) in viewPositions)
        {
            Grid.SetColumn(view, column);
            Grid.SetColumnSpan(view, span);
            view.Margin = margin;
        }
        viewPositions.Clear();
        foreach (var (element, parent, slot, index, margin, alignment, row, column) in positions.AsEnumerable().Reverse())
        {
            // The logical child can still be in its slot even after a native
            // title or navigation transition disconnects the visual parent.
            slot.Children.Remove(element);
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            element.Margin = margin;
            element.HorizontalAlignment = alignment;
            parent.Children.Insert(Math.Min(index, parent.Children.Count), element);
        }
        positions.Clear();
        foreach (var (button, content) in railActionContent)
            if (button.Content is Viewbox { Name: "CinemaRailGlyph" }) button.Content = content;
        railActionContent.Clear();
        DesktopWindowFoundation.ClearCinemaHeader(DesktopWindowSurface.FindMainWindow(), header);
        (rail.Parent as Panel)?.Children.Remove(rail);
        (headerLanding.Parent as Panel)?.Children.Remove(headerLanding);
        search.Content = originalSearchContent;
        search.ClearValue(FrameworkElement.WidthProperty);
        search.ClearValue(FrameworkElement.MinWidthProperty);
        search.ClearValue(FrameworkElement.HeightProperty);
        search.ClearValue(FrameworkElement.MinHeightProperty);
        search.ClearValue(Control.PaddingProperty);
        search.ClearValue(Control.HorizontalContentAlignmentProperty);
        search.ClearValue(Control.VerticalContentAlignmentProperty);
        AccountAvatars.Style(page);
    }
}
