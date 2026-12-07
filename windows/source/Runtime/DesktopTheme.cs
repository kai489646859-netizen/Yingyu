using System.Reflection;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Yingyu.Update;

public static class DesktopTheme
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly ConditionalWeakTable<object, State> Pages = new();
    static readonly List<WeakReference<State>> LivePages = new();
    static DesktopThemeOptions? options;
    public static DesktopThemeOptions Options => options ??= DesktopThemeStore.Load(Path.Combine(CachePaths.UserDataRoot, "desktop-theme.json"));
    static string StorePath => Path.Combine(CachePaths.UserDataRoot, "desktop-theme.json");
    internal static void SaveOptions(DesktopThemeOptions next)
    {
        DesktopThemeStore.Save(StorePath,next);
        options=next.Validate();
    }
    internal static bool SaveQualityPreset(int preset)
    {
        if (Options.VideoQualityPreset==preset) return true;
        try { SaveOptions(Options with { VideoQualityPreset=preset }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Report(error);
            return false;
        }
        foreach (var weak in LivePages.ToArray())
        {
            if (!weak.TryGetTarget(out var page)) continue;
            try { page.SyncQualityPreset(preset); }
            catch (Exception error) { Report(error); }
        }
        return true;
    }
    static void Report(Exception error)
    { try { PlaybackTransport.Write("Warning", "Desktop.Theme", "桌面外观未完全应用，保留可用界面；异常类型=" + error.GetType().Name); } catch (Exception) { } }
    public static void Configure(object page)
    {
        try { if(page is FrameworkElement inputRoot)DesktopInputBehavior.Apply(inputRoot);DesktopPeople.Configure(page);Pages.GetValue(page, key => { var state = new State((FrameworkElement)key); LivePages.Add(new(state)); return state; }); }
        catch (Exception error) { Report(error); }
        try { if (page is FrameworkElement mainPage) WindowsUpdateReminder.Attach(mainPage); }
        catch (Exception error) { Report(error); }
    }
    public static AppThemePreference WindowTheme(AppThemePreference inherited) => Options.Mode switch
    { 1 => AppThemePreference.Light, 2 => AppThemePreference.Dark, _ => AppThemePreference.System };
    public static bool ReduceMotion(bool inherited) => inherited || Options.ReducedMotion;
    public static PosterGridMetrics Metrics(double availableWidth, double rasterizationScale)
    {
        var grid = DesktopThemeGrid.Resolve(Options, availableWidth, rasterizationScale);
        return new(grid.ItemWidth, grid.ItemHeight, grid.CardWidth, grid.ArtworkHeight, grid.Columns);
    }
    public static void Card(object page, object? candidate)
    {
        try
        {
            if (candidate is FrameworkElement element && Pages.TryGetValue(page, out var state)) state.TrackCard(element);
        }
        catch (Exception error) { Report(error); }
    }
    public static void Detail(object page)
    {
        try { if (Pages.TryGetValue(page, out var state)) state.Detail(); }
        catch (Exception error) { Report(error); }
    }
    public static void Navigation(object page)
    {
        try { if (Pages.TryGetValue(page, out var state)) state.Navigation(); }
        catch (Exception error) { Report(error); }
    }
    public static void HomeHeader(object page)
    {
        try { if(page is FrameworkElement element)HomePresentation.Header(element); }
        catch (Exception error) { Report(error); }
    }
    static Color Color(uint value) => Windows.UI.Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    static SolidColorBrush Brush(uint value) => new(Color(value));
    sealed class CardState
    {
        public CardState(FrameworkElement element) => Element = new(element);
        public WeakReference<FrameworkElement> Element;
        
        public INotifyPropertyChanged? Source;
        public PropertyChangedEventHandler? Changed;
        public bool PaintQueued,FullPaint;
    }
    sealed class State
    {
        readonly FrameworkElement page;
        readonly ConditionalWeakTable<FrameworkElement, CardState> registered = new();
        readonly List<CardState> cards = new();
        readonly Dictionary<string, SolidColorBrush> nativeBrushes = new();
        readonly TextBlock status = new() { FontSize = 12, MinHeight = 18, TextWrapping = TextWrapping.Wrap };
        readonly DesktopThemeSystemEvents system = new(Report);
        DesktopThemeSystemSnapshot systemSnapshot;
        bool applying, settingsAttached;
        ComboBox? qualityPreset;
        internal void SyncQualityPreset(int preset)
        {
            if (qualityPreset is { } choice) choice.SelectedIndex=preset;
        }
        DesktopThemePalette palette;
        public State(FrameworkElement page)
        {
            this.page = page;
            palette = DesktopThemePalette.Resolve(Options, Options.Mode == 2);
            // Publish native input colors before their templates are realized.
            // Later updates mutate these same brush instances across theme saves.
            NativeResources(Application.Current.Resources);
            // Each supported callback has its own exception boundary. There is
            // no optional system-event subscription during construction or load.
            system.Run("register-loaded", () => page.Loaded += OnLoaded);
            system.Run("register-unloaded", () => page.Unloaded += OnUnloaded);
            system.Run("register-theme", () => page.ActualThemeChanged += OnActualThemeChanged);
            system.Run("register-size", () => page.SizeChanged += OnSizeChanged);
            system.Run("register-focus", () => page.GotFocus += OnGotFocus);
            system.Run("initial-load", () => { if (page.IsLoaded) OnLoaded(page, null!); });
        }
        void OnLoaded(object sender, RoutedEventArgs args)
        {
            system.Run("loaded-browse-viewport", () =>
            {
                if (Find<GridView>("LatestGrid") is { } latest) PrepareBrowseGrid(latest);
            });
            system.Run("loaded-settings", BuildSettings);
            system.Run("loaded-theme", Apply);
            system.Run("loaded-resume", () => ResumeSync.Home(page));
        }
        void OnUnloaded(object sender, RoutedEventArgs args) => system.Run("unloaded", () =>
        {
            foreach (var card in cards.ToArray()) system.Run("unloaded-card", () => UnbindCard(card));
            cards.Clear();
        });
        void OnActualThemeChanged(FrameworkElement sender, object args) => system.Run("actual-theme", () =>
        { if (!applying && (Options.Mode == 0 || system.Read() != systemSnapshot)) Apply(); });
        readonly ConditionalWeakTable<GridView, object> preparedBrowseGrids = new();
        void PrepareBrowseGrid(GridView latest)
        {
            if (preparedBrowseGrids.TryGetValue(latest, out _)) return;
            preparedBrowseGrids.Add(latest, new object());
            // Clear PosterGridViewItemStyle container margins BEFORE ItemsWrapGrid measures
            // row 1 so the rightmost poster never overflows onto row 2 on first layout.
            latest.ContainerContentChanging += (_, e) =>
            {
                if (e.ItemContainer is GridViewItem gvi)
                {
                    gvi.Margin = new Thickness(0);
                    gvi.Padding = new Thickness(0);
                    gvi.MinWidth = 0;
                    gvi.MinHeight = 0;
                    if (browseMetrics is null) QueueBrowseLayout(latest);
                }
            };
            latest.Loaded += (_, _) => QueueBrowseLayout(latest);
            latest.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (latest.Visibility == Visibility.Visible) QueueBrowseLayout(latest);
            });
            latest.SizeChanged += (_, e) =>
            {
                if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > .1) QueueBrowseLayout(latest);
            };
            QueueBrowseLayout(latest);
        }
        bool browseLayoutQueued;
        PosterGridMetrics? browseMetrics;
        void QueueBrowseLayout(GridView latest)
        {
            if (browseLayoutQueued) return;
            browseLayoutQueued = true;
            if (!latest.DispatcherQueue.TryEnqueue(() =>
            {
                browseLayoutQueued = false;
                if (!latest.IsLoaded || latest.Visibility != Visibility.Visible || latest.ActualWidth <= 0) return;
                system.Run("browse-viewport", () =>
                {
                    Access.Call(page, "ApplyResponsivePosterLayout", BrowseGridWidth(latest));
                    var metrics = Access.Get<PosterGridMetrics>(page, "_posterGridMetrics");
                    if (browseMetrics == metrics) return;
                    browseMetrics = metrics;
                    if (latest.ItemsPanelRoot is not { } panel) return;
                    foreach (var container in panel.Children.OfType<GridViewItem>())
                    {
                        if (UiElements.Descendants(container).OfType<Grid>().FirstOrDefault(grid => grid.Name == "PosterCardRoot") is { } card)
                            SizeBrowsePoster(card, metrics);
                    }
                });
            })) browseLayoutQueued = false;
        }
        static void SizeBrowsePoster(Grid card, PosterGridMetrics metrics)
        {
            card.Width = metrics.CardWidth;
            card.MaxWidth = metrics.CardWidth;
            if (card.RowDefinitions.Count > 0)
                card.RowDefinitions[0].Height = new GridLength(metrics.ArtworkHeight);
        }
        static double BrowseGridWidth(GridView latest)
        {
            double width = latest.ItemsPanelRoot is { ActualWidth: > 0 } panel
                ? panel.ActualWidth
                : Math.Max(1, latest.ActualWidth - latest.Padding.Left - latest.Padding.Right - 16);
            if (UiElements.Descendants(latest).OfType<ScrollViewer>().FirstOrDefault() is { ViewportWidth: > 0 } sv)
            {
                double inner = sv.ViewportWidth - latest.Padding.Left - latest.Padding.Right;
                if (inner > 0 && inner < width) width = inner;
            }
            return width;
        }
        bool resizeQueued;
        void OnSizeChanged(object sender, SizeChangedEventArgs args) => system.Run("page-size", () =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) <= 1) return;
            // Measure the poster viewport after the rails and padding have been laid out.
            if (Find<GridView>("LatestGrid") is { Visibility: Visibility.Visible, ActualWidth: > 0 } latest)
            {
                PrepareBrowseGrid(latest);
                QueueBrowseLayout(latest);
            }
            if (resizeQueued) return;
            resizeQueued = true;
            if (!page.DispatcherQueue.TryEnqueue(() =>
            {
                resizeQueued = false;
                if (!page.IsLoaded) return;
                system.Run("page-size-settled", () =>
                {
                    if (Find<Grid>("LoginGrid")?.Visibility == Visibility.Visible) DesktopLogin.Apply(page, palette);
                    if (Find<Grid>("SettingsView")?.Visibility == Visibility.Visible) DesktopSettings.Layout(page);
                    DesktopNavigation.Update(page);
                    if (Find<Grid>("DetailView")?.Visibility == Visibility.Visible) Detail();
                    else ReferenceAppearance.Apply(page);
                    if (Options.CinemaMode && HomePresentation.IsHome(page))
                    {
                        if (Find<GridView>("ResumeGrid") is { } resume)
                            foreach (var card in UiElements.Descendants(resume).OfType<Grid>().Where(g => g.Name == "PosterCardRoot"))
                                SizeCard(card);
                        if (Find<ItemsControl>("HomeLibrarySectionsControl") is { } sections)
                            foreach (var card in UiElements.Descendants(sections).OfType<Grid>().Where(g => g.Name == "PosterCardRoot"))
                                SizeCard(card);
                    }
                });
            })) resizeQueued = false;
        });
        void OnGotFocus(object sender, RoutedEventArgs args) => system.Run("page-focus", () =>
        { if (!applying && page.IsLoaded) { if (system.Read() != systemSnapshot) Apply(); ResumeSync.Home(page); } });
        T? Find<T>(string name) where T : class => page.GetType().GetField(name, Flags)?.GetValue(page) as T ?? page.FindName(name) as T;
        void SetBrush(ResourceDictionary resources, string key, uint value)
        {
            try
            {
                if (resources.ContainsKey(key) && resources[key] is SolidColorBrush existing) existing.Color = Color(value);
                else resources[key] = Brush(value);
            }
            catch (ArgumentException) { resources[key] = Brush(value); }
        }
        void NativeBrush(ResourceDictionary resources, string key, uint value)
        {
            // Framework theme dictionaries can return frozen system brushes.
            // Own each override locally instead of mutating those shared objects.
            if (nativeBrushes.TryGetValue(key, out var brush)) brush.Color = Color(value);
            else { brush = Brush(value); nativeBrushes.Add(key, brush); }
            // Share one owned brush per semantic key across the theme scopes.
            // A native template may retain a prior dictionary's brush instance.
            resources[key] = brush;
        }
        void NativeResources(ResourceDictionary resources)
        {
            foreach (string prefix in new[] { "ButtonBackground", "ToggleButtonBackground", "ComboBoxBackground" })
                foreach (string state in new[] { "", "PointerOver", "Pressed", "Disabled", "Checked", "CheckedPointerOver", "CheckedPressed", "CheckedDisabled" })
                    NativeBrush(resources, prefix + state, systemSnapshot.HighContrast ? palette.Surface : 0);
            foreach (string prefix in new[] { "Button", "ToggleButton", "ComboBox" })
            {
                foreach (string state in new[] { "", "PointerOver", "Pressed" })
                {
                    NativeBrush(resources, prefix + "Foreground" + state, palette.Text);
                    NativeBrush(resources, prefix + "BorderBrush" + state, palette.Secondary);
                }
            }
            foreach (string name in new[] { "ToggleSwitchFillOn", "ToggleSwitchFillOnPointerOver", "ToggleSwitchFillOnPressed",
                "ToggleSwitchStrokeOn", "ToggleSwitchStrokeOnPointerOver", "ToggleSwitchStrokeOnPressed",
                "ComboBoxBorderBrushFocused", "TextControlBorderBrushFocused", "AutoSuggestBoxBorderBrushFocused",
                "ListViewItemSelectionIndicatorBrush" }) NativeBrush(resources, name, palette.Accent);
            foreach (string name in new[] { "ComboBoxItemBackgroundSelected", "ComboBoxItemBackgroundSelectedPointerOver", "ComboBoxItemBackgroundSelectedPressed" })
                NativeBrush(resources, name, palette.Selection);
            foreach (string name in new[] { "ComboBoxItemForegroundSelected", "ComboBoxItemForegroundSelectedPointerOver", "ComboBoxItemForegroundSelectedPressed" })
                NativeBrush(resources, name, palette.Text);
            foreach (string name in new[] { "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed" })
                NativeBrush(resources, name, systemSnapshot.HighContrast ? palette.Background : Options.Mode == 2 || Options.Mode == 0 && page.ActualTheme == ElementTheme.Dark ? 0xFF16181D : 0xFFFFFFFF);
        }
        void Resources(ResourceDictionary resources)
        {
            NativeResources(resources);
            foreach (var pair in new (string, uint)[]
            {
                ("AppBackgroundBrush",palette.Background),("SettingsBackgroundBrush",palette.Background),
                ("CardBrush",palette.Surface),("PrimaryTextBrush",palette.Text),("SecondaryTextBrush",palette.Secondary),
                ("SidebarSurfaceBrush",palette.Sidebar),("ChromeSurfaceBrush",palette.Sidebar),
                ("ToolbarButtonBrush",palette.Surface),("ToolbarButtonHoverBrush",palette.Hover),
                ("SubtleSurfaceBrush",palette.Hover),("SubtleBorderBrush",palette.Outline),
                ("EpisodeTileBrush",palette.Surface),("EpisodeTileBorderBrush",palette.Outline),
                ("AvatarBrush",palette.Selection),("PanelBrush",palette.Surface),("PanelBorderBrush",palette.Outline),
                ("CardOutlineBrush",palette.Outline),("DetailPrimaryTextBrush",palette.Text),
                ("DetailSecondaryTextBrush",palette.Secondary),("DetailTileBrush",palette.Surface),
                ("DetailTileBorderBrush",palette.Outline),("DetailSubtleSurfaceBrush",palette.Hover),
                ("DetailSectionSurfaceBrush",palette.Surface),("DetailEyebrowBrush",palette.Accent),
                ("LoginCardBrush",palette.Surface),("LoginCardBorderBrush",palette.Outline),
                ("AccentBrush",palette.Accent),("SidebarSelectionBrush",palette.Selection),
                ("SidebarSelectionBorderBrush",palette.Accent),
            }) SetBrush(resources, pair.Item1, pair.Item2);
            foreach (string name in new[] { "AppBackgroundColor", "SurfaceColor" }) resources[name] = Color(name == "SurfaceColor" ? palette.Surface : palette.Background);
            foreach (string prefix in new[] { "DetailGradient", "DetailSideGradient", "LoginGradient" })
            {
                resources[prefix + "StartColor"] = Color(palette.Background);
                resources[prefix + "MiddleColor"] = Color((palette.Background & 0x00FFFFFF) | 0xD9000000);
                resources[prefix + "EndColor"] = Color((palette.Background & 0x00FFFFFF) | 0x30000000);
            }
            resources["DetailBottomFadeStartColor"] = Color(palette.Background & 0x00FFFFFF);
            resources["DetailBottomFadeEndColor"] = Color(palette.Background);
        }
        void Apply() => ApplyThemeAndAppearance(updateLayout: true);

        void ApplyThemeAndAppearance(bool updateLayout)
        {
            if (applying) return;
            applying = true;
            try
            {
                // Set the window's inherited mode before reading ActualTheme.
                // In System mode the page can otherwise still inherit the
                // previous explicit Light/Dark mode during this same callback.
                var app = Application.Current;
                if (!ThemeTransition.DeferWindowChrome)
                    app.GetType().GetMethod("ApplyTheme", Flags)?.Invoke(app, new object[] { WindowTheme(AppThemePreference.System) });
                page.RequestedTheme = Options.Mode switch { 1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default };
                bool dark = Options.Mode == 2 || Options.Mode == 0 && system.IsDark(page.ActualTheme == ElementTheme.Dark);
                palette = DesktopThemePalette.Resolve(Options, dark);
                systemSnapshot = system.Read();
                if (systemSnapshot is { HighContrast: true, Background: { } background, Foreground: { } text })
                {
                    palette = new(background, background, background, text, text, text, text, background, background);
                }
                // Existing XBF ThemeResource and StaticResource users share these
                // objects. No composition effects, bitmap filters or video layers.
                var appResources = Application.Current.Resources;
                Resources(appResources);
                foreach (var dictionary in appResources.ThemeDictionaries.Values.OfType<ResourceDictionary>()) Resources(dictionary);
                Resources(page.Resources);
                // Refresh native title-bar colors after publishing the palette.
                // During circular theme transitions, defer the native caption flip
                // until the circle sweeps across the top edge so the titlebar never flashes early.
                if (!ThemeTransition.DeferWindowChrome)
                    app.GetType().GetMethod("ApplyTheme", Flags)?.Invoke(app, new object[] { WindowTheme(AppThemePreference.System) });
                if (page is Control control) { control.Background = Brush(palette.Background); control.Foreground = Brush(palette.Text); }
                if (Find<Grid>("ShellGrid") is { } shell) shell.Background = DesktopMaterial.Atmosphere(Options,palette);
                if (!Options.CinemaMode && Find<Border>("EpisodesSection") is { } episodes)
                {
                    episodes.Background = Brush(palette.Surface);
                    episodes.BorderBrush = Brush(palette.Outline);
                    episodes.BorderThickness = new Thickness(1);
                    episodes.CornerRadius = new(Options.Radius + (Options.Radius > 0 ? 4 : 0));
                    episodes.Padding = new Thickness(20);
                }
                foreach (string name in new[] { "PageTitleText", "ContentSectionTitle" })
                    if (Find<TextBlock>(name) is { } title) { title.FontSize = name == "PageTitleText" ? 27 : 20; title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.Foreground = Brush(palette.Text); }
                if (Find<TextBlock>("GreetingText") is { } greeting) { greeting.FontSize = 12; greeting.Foreground = Brush(palette.Secondary); }
                foreach (string name in new[] { "AccountPanelUserText", "AccountPanelServerText", "SearchResultsCount", "SidebarVersionText" })
                    if (Find<TextBlock>(name) is { } label)
                    { label.FontSize = name == "AccountPanelUserText" ? 17 : 12; label.Foreground = Brush(name == "AccountPanelUserText" ? palette.Text : palette.Secondary); }
                foreach (string name in new[] { "SettingsButton", "ProfileSwitchButton", "GlobalRefreshButton", "RefreshLibraryButton", "BackToTopButton" })
                    if (Find<Button>(name) is { } button) Button(button, false);
                if (Find<AutoSuggestBox>("SearchBox") is { } search)
                { search.CornerRadius = new(Math.Min(Options.Radius, 10)); search.Height = 36; search.MinWidth = 180; search.MaxWidth = Math.Clamp(page.ActualWidth-720,180,440); search.Width=search.MaxWidth; search.PlaceholderText = "搜索片名或演员…"; search.Background = Brush(palette.Surface); }
                if (updateLayout)
                    Layout();
                else
                {
                    DesktopLogin.Apply(page, palette);
                    DesktopShellLayout.Apply(page, Options, palette);
                    SettingsPresentation.Apply(page);
                    LogCenterLauncher.ApplyTheme(page);
                    ReferenceAppearance.Apply(page);
                }
                Navigation();
                Detail();
                cards.RemoveAll(card => !card.Element.TryGetTarget(out var element) || !element.IsLoaded);
                foreach (var card in cards.ToArray()) if (card.Element.TryGetTarget(out var element)) StyleCard(element);
                // Reuse the host's anchor-preserving responsive grid update.
                if (Find<GridView>("LatestGrid") is { ActualWidth: > 0 } latest)
                {
                    PrepareBrowseGrid(latest);
                    QueueBrowseLayout(latest);
                }
                if (Find<GridView>("CollectionGrid") is { ItemsPanelRoot: ItemsWrapGrid wrap, ActualWidth: > 0 } collection)
                    wrap.ItemWidth = Metrics(collection.ActualWidth - 16, page.XamlRoot?.RasterizationScale ?? 1).ItemWidth;
            }
            catch (Exception error) { Report(error); status.Text = "外观未完全应用，部分控件保留原样。"; }
            finally { applying = false; }
        }
        void Layout()
        {
            DesktopLogin.Apply(page,palette);
            DesktopSettings.Layout(page);
            DesktopNavigation.Update(page);
            if(Find<AutoSuggestBox>("SearchBox") is {} search)
            {search.MaxWidth=Math.Clamp(page.ActualWidth-720,180,440);search.Width=search.MaxWidth;}
            if (Find<Grid>("ShellGrid") is { ColumnDefinitions.Count: > 0 } shell)
                shell.ColumnDefinitions[0].Width = new GridLength(page.ActualWidth is > 0 and < 1080 ? 176 : 204);
            if (Find<Grid>("LibraryHeaderGrid") is { } header) header.Margin = new Thickness(24, 20, 24, 14);
            if (Find<ScrollViewer>("MainContentScrollViewer") is { } scroll) scroll.Padding = new Thickness(24, 0, 24, 28);
            DesktopShellLayout.Apply(page, Options, palette);
            LogCenterLauncher.ApplyTheme(page);
            ReferenceAppearance.Apply(page);
        }
        void Button(Button button, bool selected, DesktopThemePalette? overrideColors=null)
        {
            var colors=overrideColors??palette;
            bool dark=(colors.Background&0xFFFFFF)<0x808080;
            uint ink = selected ? DesktopLiquidGlass.SelectedForeground(colors) : colors.Text;
            foreach(string key in new[]{"ButtonForeground","ButtonForegroundPointerOver","ButtonForegroundPressed"})button.Resources[key]=Brush(ink);
            button.Resources["ButtonBackgroundPointerOver"]=Brush(colors.Hover);button.Resources["ButtonBackgroundPressed"]=Brush(colors.Selection);
            button.CornerRadius = new(Math.Min(Options.Radius, 12));
            button.Foreground = Brush(ink);
            button.Padding = new Thickness(12, 7, 12, 7);
            button.MinHeight = 38;
            DesktopLiquidGlass.Apply(button, colors, selected ? GlassButtonVariant.Selected : GlassButtonVariant.Toolbar, dark);
            foreach(var text in UiElements.Descendants(button).OfType<TextBlock>()){text.Foreground=Brush(ink);text.FontWeight=selected?Microsoft.UI.Text.FontWeights.SemiBold:Microsoft.UI.Text.FontWeights.Normal;}
            foreach(var icon in UiElements.Descendants(button).OfType<IconElement>()) icon.Foreground=button.Foreground;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button,selected?"当前位置":"");
        }
        public void Navigation()
        {
            // Fast path: in Cinema mode the legacy sidebar is collapsed; skip expensive
            // DesktopLiquidGlass rebuilds on invisible sidebar buttons during every click.
            if (!Options.CinemaMode)
            {
                var active = page.GetType().GetField("_activeNavigation", Flags)?.GetValue(page)?.ToString();
                var colors=Options.CinemaMode&&active=="Home"&&!systemSnapshot.HighContrast?DesktopThemePalette.Resolve(Options,true):palette;
                var library= page.GetType().GetField("_activeLibraryId", Flags)?.GetValue(page) as string;
                foreach (string name in new[] { "HomeNavButton", "FavoritesNavButton", "CollectionNavButton" })
                    if (Find<Button>(name) is { } button)
                    { Button(button, name == "HomeNavButton" && active == "Home" || name == "FavoritesNavButton" && active == "Favorites", colors); button.Margin = new Thickness(8, 2, 8, 2); button.HorizontalAlignment = HorizontalAlignment.Stretch; }
                if (Find<StackPanel>("LibraryNavPanel") is { } nav)
                    foreach (var button in nav.Children.OfType<Button>())
                    { Button(button, active == "Library" && Equals(button.Tag, library), colors); button.Margin = new Thickness(8, 2, 8, 2); button.HorizontalAlignment = HorizontalAlignment.Stretch; }
                DesktopShellLayout.Apply(page, Options, palette);
            }
            ReferenceAppearance.ApplyAfterNavigation(page);
            if (Find<GridView>("LatestGrid") is { Visibility: Visibility.Visible } latest)
            {
                PrepareBrowseGrid(latest);
                QueueBrowseLayout(latest);
            }
        }
        public void Detail()
        {
            if(Find<Grid>("DetailView") is {} detailView)
            {
                // The compiled template's literal gradients do not follow the
                // resource color keys. Set the realized layers themselves.
                var layers=UiElements.Descendants(detailView).OfType<Microsoft.UI.Xaml.Shapes.Rectangle>().Where(r=>r.Fill is LinearGradientBrush).ToArray();
                foreach(var layer in layers)
                {
                    var old=(LinearGradientBrush)layer.Fill;
                    var brush=new LinearGradientBrush{StartPoint=old.StartPoint,EndPoint=old.EndPoint};
                    bool bottom=layer.Name=="DetailBackdropFadeLayer";
                    bool horizontal=Math.Abs(old.EndPoint.X-old.StartPoint.X)>Math.Abs(old.EndPoint.Y-old.StartPoint.Y);
                    (double Offset,byte Alpha)[] stops=bottom?new[]{(0d,(byte)0),(.72d,(byte)0),(1d,(byte)255)}
                        :horizontal?new[]{(0d,(byte)255),(.38d,(byte)225),(.70d,(byte)35),(1d,(byte)0)}
                        :new[]{(0d,(byte)0),(.65d,(byte)0),(1d,(byte)210)};
                    foreach(var stop in stops)brush.GradientStops.Add(new GradientStop{Offset=stop.Offset,Color=Color((palette.Background&0x00FFFFFF)|((uint)stop.Alpha<<24))});
                    layer.Fill=brush;layer.IsHitTestVisible=false;
                }
            }
            if (Find<Grid>("DetailPageLayout") is { } layout)
                layout.Padding = new Thickness(page.ActualWidth is > 0 and < 900 ? 28 : 46, 24, 40, 40);
            if (Find<TextBlock>("DetailTitleText") is { } title)
            { title.FontSize = page.ActualWidth is > 0 and < 900 ? 32 : 44; title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.Foreground = Brush(palette.Text); }
            if (Find<TextBlock>("DetailOverviewText") is { } overview)
            { overview.FontSize = 15; overview.LineHeight = 26; overview.MaxWidth = 780; overview.Foreground = Brush(palette.Text); }
            foreach (string name in new[] { "DetailPlayButton", "DetailWatchButton", "DetailFavoriteButton", "DetailMoreButton", "DetailPlayedButton", "DetailUnplayedButton", "DetailSourceButton", "DetailBackButton" })
                if (Find<Button>(name) is { } button)
                {
                    bool primary = name is "DetailPlayButton" or "DetailWatchButton";
                    Button(button, primary);
                    bool dark = Options.Mode == 2 || Options.Mode == 0 && page.ActualTheme == ElementTheme.Dark;
                    DesktopVisuals.Action(button,palette,primary,name is "DetailFavoriteButton" or "DetailMoreButton",dark || systemSnapshot.HighContrast);
                    if(name=="DetailBackButton")DesktopCloseButton.Apply(button,palette);

                }
            if (Find<StackPanel>("DetailDesktopActions") is {} actions)
            { actions.Width=double.NaN;actions.MinWidth=0;actions.MaxWidth=double.PositiveInfinity;actions.Spacing=10; }
            if (Find<StackPanel>("DetailAllActions") is {} all)
            { all.Width=double.NaN;all.MinWidth=0;all.MaxWidth=double.PositiveInfinity;all.Spacing=12;all.Orientation=page.ActualWidth<1100?Orientation.Vertical:Orientation.Horizontal; }
            if (Find<Border>("DetailPosterFallback") is { } poster) poster.CornerRadius = new(Options.Radius);
            ReferenceAppearance.Apply(page);
            DetailArtwork.EnsureSurface(page);
        }
        public void TrackCard(FrameworkElement element)
        {
            if (!registered.TryGetValue(element, out var entry))
            {
                entry = new(element); registered.Add(element, entry); cards.Add(entry);
                element.Unloaded += (_, _) => system.Run("card-unloaded", () => { cards.Remove(entry); UnbindCard(entry); });
                element.Loaded += (_, _) => system.Run("card-loaded", () => { if (!cards.Contains(entry)) cards.Add(entry); BindCard(element, entry); StyleCard(element); });
                element.SizeChanged += (_, _) => system.Run("card-size", () => SizeCard(element));
            }
            BindCard(element, entry);
            StyleCard(element);
        }
        static void UnbindCard(CardState entry)
        {
            if (entry.Source != null && entry.Changed != null) entry.Source.PropertyChanged -= entry.Changed;
            entry.Source = null; entry.Changed = null;
        }
        void BindCard(FrameworkElement element, CardState entry)
        {
            if (ReferenceEquals(entry.Source, element.DataContext)) return;
            UnbindCard(entry);
            if (element.DataContext is not INotifyPropertyChanged source) return;
            entry.Source = source;
            entry.Changed = (_, args) => system.Run("card-notification", () =>
            {
                if (args.PropertyName is not ("Title" or "Progress" or "HasProgress" or "Poster" or "IsFavorite" or "Item") && !string.IsNullOrEmpty(args.PropertyName)) return;
                if(args.PropertyName!="Poster")entry.FullPaint=true;
                if(entry.PaintQueued)return;entry.PaintQueued=true;
                if(!element.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,() => system.Run("card-refresh", () => {
                    entry.PaintQueued=false;if(element.IsLoaded)SizeCard(element);bool full=entry.FullPaint;entry.FullPaint=false;
                    if(element.IsLoaded&&(full||element is not Grid grid||!DesktopCardSurface.PaintPoster(grid,element.DataContext)))StyleCard(element);
                })))entry.PaintQueued=false;
            });
            source.PropertyChanged += entry.Changed;
        }
        void StyleCard(FrameworkElement element)
        {
            // Only this realized template is visited, on load/recycle or a user
            // theme change. No LayoutUpdated handler or offscreen item traversal.
            if(element is Grid cardGrid)DesktopCardSurface.Apply(cardGrid,Options,palette,page);
            SizeCard(element);
            if(element is Grid referenceCard)ReferenceAppearance.Artwork(page,referenceCard);
            // PosterMotion owns the image visual's reduced-motion behavior.
            // Writing XAML transitions here conflicts with composition-backed
            // templates, even when assigning null, and must not block refresh.
        }
        sealed class RowSize { internal double Width; internal bool ApplyingWidth; }
        readonly ConditionalWeakTable<ItemsWrapGrid,RowSize> rowSizes=new();
        readonly ConditionalWeakTable<GridViewItem,RowSize> cellSizes=new();
        Type? cachedCardType;
        PropertyInfo? cachedLandscapeProp, cachedBrowseProp;
        void SizeCard(FrameworkElement element)
        {
            if (element.DataContext is not { } card || element is not Grid grid || grid.RowDefinitions.Count == 0) return;
            var cardType = card.GetType();
            if (!ReferenceEquals(cardType, cachedCardType))
            {
                cachedCardType = cardType;
                cachedLandscapeProp = cardType.GetProperty("PreferLandscapeArtwork");
                cachedBrowseProp = cardType.GetProperty("UsesBrowseViewport");
            }
            bool landscape = cachedLandscapeProp?.GetValue(card) is true;
            bool browse = cachedBrowseProp?.GetValue(card) is true;

            GridViewItem? firstCell = null;
            ItemsWrapGrid? firstWrap = null;
            bool homeRow = false, resumeRow = false, libraryGrid = false;
            for (DependencyObject? node = VisualTreeHelper.GetParent(element); node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (firstCell is null && node is GridViewItem cell) firstCell = cell;
                else if (firstWrap is null && node is ItemsWrapGrid wrap) firstWrap = wrap;
                if (node is FrameworkElement fe)
                {
                    if (fe.Name == "HomeLibrarySectionsControl") { homeRow = true; break; }
                    if (fe.Name == "ResumeGrid") { resumeRow = true; break; }
                    if (fe.Name == "LatestGrid") { libraryGrid = true; browse = true; break; }
                    if (fe.Name is "CollectionGrid" or "LibraryView") break;
                }
            }
            if (firstCell is not null)
            {
                firstCell.Padding = new Thickness(0);
                firstCell.Margin = new Thickness(0);
                firstCell.Background = Brush(0x00000000);
                firstCell.BorderBrush = Brush(0x00000000);
                firstCell.BorderThickness = new Thickness(0);
                firstCell.MinWidth = 0;
                firstCell.MinHeight = 0;
                firstCell.Height = double.NaN;
                firstCell.MaxHeight = double.PositiveInfinity;
                firstCell.Clip = null;
                if (browse && !homeRow && !resumeRow) firstCell.Width = double.NaN;
            }
            if (!browse || homeRow || resumeRow)
            {
                double width;
                if (Options.CinemaMode && resumeRow && landscape)
                {
                    // Generous 16:9 Continue Watching cards (~25% larger than before).
                    width = Math.Clamp((page.ActualWidth - 120) / 3.55, 240, 370);
                }
                else if (landscape)
                {
                    width = Options.PosterWidth * 1.48;
                }
                else
                {
                    // Match Home portrait shelves to the exact same DesktopThemeGrid card width
                    // and 2:3 ratio used by the Media Library grid.
                    double avail = Math.Max(320, page.ActualWidth - 148);
                    double scale = page.XamlRoot?.RasterizationScale ?? 1;
                    width = DesktopThemeGrid.Resolve(Options, avail, scale).CardWidth;
                }
                grid.Width = width; grid.MaxWidth = width;
                double itemWidth = landscape ? width + 12 : width + 8;
                if (firstCell is { } container)
                {
                    if (homeRow || resumeRow)
                    {
                        if (!cellSizes.TryGetValue(container, out var cellSize))
                        {
                            cellSize = new(); cellSizes.Add(container, cellSize);
                            container.RegisterPropertyChangedCallback(FrameworkElement.WidthProperty, (sender, property) =>
                            {
                                var cell = (GridViewItem)sender;
                                if (cellSize.ApplyingWidth || cellSize.Width <= 0 ||
                                    !double.IsNaN(cell.Width) && Math.Abs(cell.Width - cellSize.Width) <= .1) return;
                                cellSize.ApplyingWidth = true;
                                try { cell.Width = cellSize.Width; }
                                finally { cellSize.ApplyingWidth = false; }
                            });
                        }
                        cellSize.Width = itemWidth;
                    }
                    container.MinWidth = landscape ? itemWidth : 0;
                    container.MaxWidth = landscape ? itemWidth : double.PositiveInfinity;
                    container.Width = itemWidth;
                    container.HorizontalContentAlignment = HorizontalAlignment.Left;
                }
                if (firstWrap is { } wrap)
                {
                    if (homeRow || resumeRow)
                    {
                        if (!rowSizes.TryGetValue(wrap, out var row))
                        {
                            row = new(); rowSizes.Add(wrap, row);
                            wrap.RegisterPropertyChangedCallback(ItemsWrapGrid.ItemWidthProperty, (sender, property) =>
                            {
                                var panel = (ItemsWrapGrid)sender; if (row.Width > 0 && Math.Abs(panel.ItemWidth - row.Width) > .1) panel.ItemWidth = row.Width;
                            });
                        }
                        row.Width = itemWidth;
                    }
                    wrap.ItemWidth = itemWidth;
                    wrap.ItemHeight = width * (landscape ? 9.0 / 16 : 1.5) + 64;
                }
            }
            double artworkWidth = double.IsFinite(grid.Width) ? grid.Width : grid.ActualWidth;
            grid.Margin=new Thickness(0);grid.Padding=new Thickness(0);
            if (libraryGrid && browseMetrics is { } metrics) SizeBrowsePoster(grid, metrics);
            else if (artworkWidth > 0) grid.RowDefinitions[0].Height = new GridLength(artworkWidth * (landscape ? 9.0 / 16 : 1.5));
        }
        void BuildSettings()
        {
            if (settingsAttached || Find<Border>("AppearanceSettingsSection") is not { } section) return;
            var oldContent = section.Child;
            var panel = new StackPanel { Spacing = 16 };
            panel.Children.Add(new TextBlock { Text = "桌面个性化", FontSize = 20, LineHeight = 24, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = "调整深浅模式、圆角与动效表现（F11 可随时切换全屏）。", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
            Choice(panel, "明暗模式", new[] { "跟随系统", "浅色", "深色" }, Options.Mode, index => Options with { Mode = index }, card: true);
            Choice(panel, "卡片圆角", new[] { "柔和", "利落", "直角" }, Options.Corners, index => Options with { Corners = index }, card: true);
            const string motionLabel = "减少动态效果";
            var motion = new ToggleSwitch { IsOn = Options.ReducedMotion, MinWidth = 0, MinHeight = 32 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(motion, motionLabel);
            bool revertingMotion = false;
            motion.Toggled += (_, _) => system.Run("motion-toggle", () =>
            {
                if (revertingMotion) return;
                if (!Save(Options with { ReducedMotion = motion.IsOn }))
                { revertingMotion = true; motion.IsOn = Options.ReducedMotion; revertingMotion = false; }
            });
            panel.Children.Add(AppearanceCard(motionLabel, motion));
            if(Find<Border>("ExperienceSettingsSection")?.Child is Panel experience && !experience.Children.OfType<FrameworkElement>().Any(c=>c.Name=="DesktopPlaybackPreferences"))
            {
                var controls=new StackPanel{Name="DesktopPlaybackPreferences",Spacing=16};
                static TextBlock GroupTitle(string title) => new(){Text=title,FontSize=18,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,Margin=new(0,8,0,0)};

                controls.Children.Add(GroupTitle("画面与 HDR"));
                var hdr=new ToggleSwitch{Header="原生 HDR 输出",IsOn=Options.HdrExperimental,OnContent="开启",OffContent="关闭"};
                var autoHdr=new ToggleSwitch{Header="自动切换 Windows HDR",IsOn=Options.HdrAutoSwitchWindows,
                    IsEnabled=hdr.IsOn,OnContent="开启",OffContent="关闭"};
                bool revertingHdr=false;
                void SaveHdr()
                {
                    if(revertingHdr)return;
                    if(!Save(Options with{HdrExperimental=hdr.IsOn,HdrAutoSwitchWindows=autoHdr.IsOn}))
                    {
                        revertingHdr=true;
                        hdr.IsOn=Options.HdrExperimental;
                        autoHdr.IsOn=Options.HdrAutoSwitchWindows;
                        revertingHdr=false;
                    }
                    autoHdr.IsEnabled=hdr.IsOn;
                }
                hdr.Toggled+=(_,_)=>SaveHdr();
                autoHdr.Toggled+=(_,_)=>SaveHdr();
                controls.Children.Add(hdr);
                controls.Children.Add(new TextBlock{Text="开启后优先向支持 HDR 的显示器直出 HDR10 / 杜比映射；非 HDR 屏幕自动柔和映射。",TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=0.78});
                controls.Children.Add(autoHdr);
                controls.Children.Add(new TextBlock{Text="播放 HDR 影片时临时打开 Windows HDR，切回 SDR 或退出播放后自动还原。",TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=0.78});
                Choice(controls,"SDR 增强转 HDR（实验 · 含 1080p 蓝光原盘）",
                    new[]{"关闭（保持原色 SDR）","柔和增强（~450 nit）","标准增强（~600 nit）"},
                    Options.SdrToHdrMode,i=>Options with{SdrToHdrMode=i});
                controls.Children.Add(new TextBlock{Text="使用 libplacebo BT.2446a 逆色调映射温和扩展高光并自动限制字幕峰值，仅在真实 HDR 屏幕且开启原生 HDR 时生效。",TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=0.78});

                // Live subtitle preview strip + grouped subtitle controls
                controls.Children.Add(GroupTitle("字幕与护眼"));
                var previewText = new TextBlock
                {
                    Text = "这是一段实时字幕样式预览 · Subtitle Preview",
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                var previewMeta = new TextBlock
                {
                    FontSize = 11.5,
                    Opacity = 0.65,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = DesktopVisuals.Brush(0xFFFFFFFF),
                };
                void UpdateSubtitlePreview()
                {
                    byte a = (byte)Math.Clamp((int)Math.Round(Options.SubtitleOpacityPercent * 255.0 / 100.0), 40, 255);
                    uint rgb = Options.SubtitleColorPreset switch { 1 => 0xD9D9D9u, 2 => 0xB5B5B5u, 3 => 0xEDE0A8u, _ => 0xFFFFFFu };
                    previewText.Foreground = DesktopVisuals.Brush(((uint)a << 24) | rgb);
                    string peakLabel = Options.SubtitleHdrPeak <= 0 ? "自动" : $"{Options.SubtitleHdrPeak} nit";
                    previewMeta.Text = $"不透明度 {Options.SubtitleOpacityPercent}% · HDR 字幕峰值上限：{peakLabel}";
                }
                UpdateSubtitlePreview();
                var previewStack = new StackPanel { Spacing = 4 };
                previewStack.Children.Add(previewText);
                previewStack.Children.Add(previewMeta);
                controls.Children.Add(new Border
                {
                    CornerRadius = new(12),
                    Padding = new(16, 12, 16, 12),
                    Background = DesktopVisuals.Brush(0xFF12161E),
                    BorderBrush = DesktopVisuals.Brush(0x22FFFFFF),
                    BorderThickness = new(1),
                    Child = previewStack,
                });
                Choice(controls,"字幕透明度",new[]{"100%（不透明）","85%","70%（推荐 HDR）","55%","40%"},
                    Math.Max(0,Array.IndexOf(DesktopThemeOptions.SubtitleOpacityChoices,Options.SubtitleOpacityPercent)),
                    i=>{ var next = Options with{SubtitleOpacityPercent=DesktopThemeOptions.SubtitleOpacityChoices[i]}; return next; }).SelectionChanged += (_, _) => UpdateSubtitlePreview();
                Choice(controls,"字幕亮度与色彩",new[]{"纯白","柔白 85%（防 HDR 刺眼）","护眼灰白 70%","暖柔黄"},
                    Options.SubtitleColorPreset,i=>Options with{SubtitleColorPreset=i}).SelectionChanged += (_, _) => UpdateSubtitlePreview();
                Choice(controls,"HDR 字幕峰值亮度",new[]{"自动","300 nit","203 nit（推荐防晃眼）","150 nit（暗室护眼）"},
                    Math.Max(0,Array.IndexOf(DesktopThemeOptions.SubtitleHdrPeakChoices,Options.SubtitleHdrPeak)),
                    i=>Options with{SubtitleHdrPeak=DesktopThemeOptions.SubtitleHdrPeakChoices[i]}).SelectionChanged += (_, _) => UpdateSubtitlePreview();

                controls.Children.Add(GroupTitle("声音与播放习惯"));
                Choice(controls,"音频输出",HomeCinemaAudio.Labels,Options.AudioOutputMode,index=>Options with{AudioOutputMode=index});
                controls.Children.Add(new TextBlock{Text="普通扬声器/耳机选共享 PCM；外接功放或 eARC 回音壁可选 HDMI 源码直通（支持全景声 / TrueHD / DTS 点灯）。",TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=0.78});
                Choice(controls,"默认播放倍速",new[]{"0.5x","1.0x（默认）","1.5x","2.0x","3.0x","4.0x"},
                    Math.Max(0,Array.IndexOf(DesktopThemeOptions.SpeedChoices,Options.DefaultPlaybackSpeed)),
                    i=>Options with{DefaultPlaybackSpeed=DesktopThemeOptions.SpeedChoices[i]});
                var pip=new ToggleSwitch{Header="画中画播放",IsOn=Options.PictureInPictureEnabled,OnContent="开启",OffContent="关闭"};
                pip.Toggled+=(_,_)=>Save(Options with{PictureInPictureEnabled=pip.IsOn});
                controls.Children.Add(pip);
                var click=new ToggleSwitch{Header="画面单击暂停／继续",IsOn=Options.VideoClickPause};
                click.Toggled+=(_,_)=>Save(Options with{VideoClickPause=click.IsOn});controls.Children.Add(click);
                Choice(controls,"方向键定位步长",new[]{"5 秒","10 秒","30 秒"},Array.IndexOf(new[]{5,10,30},Options.SeekStepSeconds),i=>Options with{SeekStepSeconds=new[]{5,10,30}[i]});
                var rightClickMenu=new ToggleSwitch{Header="播放器右键菜单",IsOn=Options.PlayerRightClickMenu};
                bool restoringRightClick=false;
                rightClickMenu.Toggled+=(_,_) =>
                {
                    if (restoringRightClick || Save(Options with{PlayerRightClickMenu=rightClickMenu.IsOn})) return;
                    restoringRightClick=true;
                    rightClickMenu.IsOn=Options.PlayerRightClickMenu;
                    restoringRightClick=false;
                };
                controls.Children.Add(rightClickMenu);
                var searchHistory=new ToggleSwitch{Header="保存搜索历史",IsOn=Options.SearchHistoryEnabled,OnContent="开启",OffContent="关闭"};
                searchHistory.Toggled+=(_,_)=>Save(Options with{SearchHistoryEnabled=searchHistory.IsOn});
                controls.Children.Add(searchHistory);
                var clearHistory=new Button{Content="清空搜索历史"};
                clearHistory.Click+=async (_,_)=>
                {
                    if (!await DesktopConfirm.AskAsync(page, "清空搜索历史？", "将清除本机保存的全部搜索关键词记录。", "确认清空"))
                        return;
                    DesktopSearchHistory.Clear();
                    clearHistory.Content="已清空搜索历史";
                };
                controls.Children.Add(clearHistory);

                // Power-user rendering, quality preset, GLSL shaders & custom shortcuts neatly collapsed.
                var proPanel = new StackPanel { Spacing = 14 };
                Choice(proPanel,"视频渲染引擎",WindowsVideoRenderer.Labels,(int)Options.EffectiveRenderer,
                    index=>Options with{RendererMode=(VideoRendererMode)index,CompatibilityRenderer=index==2});
                proPanel.Children.Add(new TextBlock{Text="默认自动优先 GPU-Next；老旧显卡或兼容性异常时可切 D3D11 兼容模式。",TextWrapping=TextWrapping.Wrap,FontSize=12.5,Opacity=0.78});
                var quality=qualityPreset=Choice(proPanel,"画质预设（SDR 输出生效）",VideoQuality.Labels,Options.VideoQualityPreset,index=>Options with{VideoQualityPreset=index});
                proPanel.Children.Add(ShaderSettings.Create(()=>Options,Save,out var refreshShaders));
                proPanel.Children.Add(QualityConfiguration.Create(()=>Options,next=>
                {
                    if(!Save(next))return false;
                    quality.SelectedIndex=Options.VideoQualityPreset;
                    refreshShaders();
                    return true;
                }));
                ShortcutBinding.AddEditors(proPanel,Save);
                controls.Children.Add(new Expander
                {
                    Header="专业画质、渲染引擎、Shader 与快捷键（高级）",
                    IsExpanded=false,
                    HorizontalAlignment=HorizontalAlignment.Stretch,
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,
                    Content=proPanel,
                });
                experience.Children.Add(controls);
            }
            var backup = DesktopSettingsTransfer.CreateTransferRow(
                () => page.XamlRoot?.ContentIslandEnvironment is { } env
                    ? Microsoft.UI.Win32Interop.GetWindowFromWindowId(env.AppWindowId)
                    : IntPtr.Zero,
                msg =>
                {
                    status.Text = msg;
                    LogCenterLauncher.SetBackupStatus(page, msg);
                },
                () => system.Run("import-refresh", () =>
                {
                    if (oldContent is FrameworkElement original && original.Parent is Panel parent) parent.Children.Remove(oldContent);
                    panel.Children.Remove(status);
                    section.Child = oldContent; settingsAttached = false; BuildSettings();
                    SettingsPresentation.Invalidate(section);
                    Apply();
                    PlayerDesktopStyle.RefreshAll();
                }));
            LogCenterLauncher.AttachBackupControls(page, backup);
            var reset = new Button { Content = "恢复默认外观" };
            reset.Click += async (_, _) =>
            {
                if (!await DesktopConfirm.AskAsync(page, "恢复默认外观？", "将把明暗模式、卡片圆角、列表密度与动画设置恢复为默认外观，不影响播放设置与账号。", "确认恢复"))
                    return;
                system.Run("reset-click", () =>
                {
                    var defaults = new DesktopThemeOptions();
                    if (!Save(Options with { Mode=defaults.Mode, Preset=defaults.Preset, Accent=defaults.Accent,
                        Density=defaults.Density, Corners=defaults.Corners, ReducedMotion=defaults.ReducedMotion })) return;
                    // Recreate only the appearance controls, preserving the original
                    // window-size preference UI and unrelated playback preferences.
                    if (oldContent is FrameworkElement original && original.Parent is Panel parent) parent.Children.Remove(oldContent);
                    panel.Children.Remove(status);
                    section.Child = oldContent; settingsAttached = false; BuildSettings();
                    SettingsPresentation.Invalidate(section);
                    SettingsPresentation.Apply(page);
                });
            };
            panel.Children.Add(reset); panel.Children.Add(status);
            try
            {
                section.Child = null;
                var layout = new Grid { Name="DesktopAppearanceLayout",ColumnSpacing = 0, RowSpacing = 28 };
                layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
                panel.Name = "DesktopAppearanceOptions";
                panel.Spacing = 14;
                layout.Children.Add(panel);
                var window = new StackPanel { Name="DesktopWindowOptions",Spacing = 14,VerticalAlignment=VerticalAlignment.Top };
                window.Children.Add(new TextBlock { Text = "窗口与浏览", FontSize = 20, LineHeight = 24, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                if (oldContent != null) window.Children.Add(oldContent);
                Grid.SetColumn(window, 0);Grid.SetRow(window,1);layout.ColumnDefinitions[1].Width=new(0);layout.Children.Add(window);
                layout.SizeChanged += (_, args) => system.Run("settings-desktop-width", () =>
                { Grid.SetColumn(window,0);Grid.SetRow(window,1);layout.ColumnDefinitions[1].Width=new(0); });
                section.Child = layout;
                SettingsPresentation.Invalidate(section);
                settingsAttached = true;
                if (Find<ComboBox>("ThemeCombo") is { } oldTheme) oldTheme.Visibility = Visibility.Collapsed;
            }
            catch
            {
                settingsAttached = false;
                if (oldContent is FrameworkElement original && original.Parent is Panel parent) parent.Children.Remove(oldContent);
                panel.Children.Remove(status);
                section.Child = oldContent;
                throw;
            }
        }
        static Border AppearanceCard(string title, Control editor)
        {
            var row = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = new TextBlock { Text = title, FontSize = 15, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center };
            editor.HorizontalAlignment = HorizontalAlignment.Right;
            editor.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            Grid.SetColumn(editor, 1);
            row.Children.Add(editor);
            row.SizeChanged += (_, args) =>
            {
                bool narrow = args.NewSize.Width < 275;
                Grid.SetColumnSpan(label, narrow ? 2 : 1);
                Grid.SetColumn(editor, narrow ? 0 : 1);
                Grid.SetRow(editor, narrow ? 1 : 0);
                editor.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            };
            return SettingsPresentation.CreateRowCard(row);
        }

        ComboBox Choice(StackPanel panel, string title, string[] labels, int selected, Func<int, DesktopThemeOptions> update, bool card = false)
        {
            var combo = new ComboBox { MinWidth = 180, MaxWidth = double.PositiveInfinity, HorizontalAlignment = HorizontalAlignment.Stretch };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(combo, title);
            foreach (string label in labels) combo.Items.Add(label);
            combo.SelectedIndex = selected;
            bool reverting = false;
            combo.SelectionChanged += (_, _) => system.Run("choice-selection", () =>
            {
                if (reverting || combo.SelectedIndex < 0) return;
                var next=update(combo.SelectedIndex);
                if (next==Options||Save(next)) selected = combo.SelectedIndex;
                else { reverting = true; combo.SelectedIndex = selected; reverting = false; }
            });
            if (card)
            {
                combo.MinWidth = 112;
                combo.MaxWidth = 190;
                panel.Children.Add(AppearanceCard(title, combo));
                return combo;
            }
            var row = new Grid { ColumnSpacing = 20, RowSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(168) }); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto }); row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, FontSize = 14 });
            Grid.SetColumn(combo, 1); row.Children.Add(combo);
            row.SizeChanged += (_, args) => system.Run("setting-row-size", () =>
            {
                bool narrow = args.NewSize.Width < 380;
                row.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(168);
                Grid.SetColumn(combo, narrow ? 0 : 1); Grid.SetRow(combo, narrow ? 1 : 0);
            });
            panel.Children.Add(row);
            return combo;
        }
        bool Save(DesktopThemeOptions next)
        {
            var before=Options;next=next.Validate();
            bool transition=before.Mode!=next.Mode||before.Accent!=next.Accent;
            bool visualChanged=transition||before.Corners!=next.Corners||before.ReducedMotion!=next.ReducedMotion;
            try { SaveOptions(next); }
            catch (Exception error) { status.Text = "外观保存失败，已保留原设置：" + error.GetType().Name; return false; }
            if(visualChanged){
                LivePages.RemoveAll(weak => !weak.TryGetTarget(out _));
                bool repainted=false;
                foreach (var weak in LivePages.ToArray()) if (weak.TryGetTarget(out var state))repainted|=state.ApplyPreference(before);
                if(repainted)PlayerDesktopStyle.RefreshAll();
            }
            else if(before.CinemaMode!=next.CinemaMode)
            {
                ThemeTransition.Change(page,()=>{
                    LivePages.RemoveAll(weak=>!weak.TryGetTarget(out _));
                    foreach(var weak in LivePages.ToArray())
                        if(weak.TryGetTarget(out var state))state.Apply();
                    PlayerDesktopStyle.RefreshAll();
                },systemSnapshot.AnimationsEnabled,settleWindowLayout:true);
            }
            status.Text = "已保存并应用"; return true;
        }
        bool ApplyPreference(DesktopThemeOptions before)
        {
            var snapshot=system.Read();
            bool dark=Options.Mode==2||Options.Mode==0&&system.IsDark(page.ActualTheme==ElementTheme.Dark);
            var target=DesktopThemePalette.Resolve(Options,dark);
            if(snapshot is {HighContrast:true,Background:{} background,Foreground:{} text})target=new(background,background,background,text,text,text,text,background,background);
            bool colorsChanged=target!=palette;
            if(!colorsChanged&&before.Corners==Options.Corners&&before.ReducedMotion==Options.ReducedMotion){
                // Persist System/explicit preference and cancel an obsolete
                // queued transition without replacing equal brushes or cards.
                ThemeTransition.Immediate(page,()=>{
                    applying=true;
                    try{var app=Application.Current;app.GetType().GetMethod("ApplyTheme",Flags)?.Invoke(app,new object[]{WindowTheme(AppThemePreference.System)});page.RequestedTheme=Options.Mode switch{1=>ElementTheme.Light,2=>ElementTheme.Dark,_=>ElementTheme.Default};systemSnapshot=snapshot;}
                    finally{applying=false;}
                });
                return false;
            }
            bool updateLayout = before.Corners != Options.Corners ||
                before.ReducedMotion != Options.ReducedMotion;
            bool wasDark = (palette.Background & 0xFFFFFF) < 0x808080;
            bool? toLight = wasDark != dark ? !dark : null;
            if(colorsChanged)ThemeTransition.Change(page,
                () => ApplyThemeAndAppearance(updateLayout),snapshot.AnimationsEnabled&&!snapshot.HighContrast, toLight: toLight,
                syncWindowChrome: () =>
                {
                    if (applying) return;
                    applying = true;
                    try
                    {
                        var app = Application.Current;
                        app.GetType().GetMethod("ApplyTheme", Flags)?.Invoke(app, new object[] { WindowTheme(AppThemePreference.System) });
                        DesktopWindowFoundation.RefreshTheme(DesktopWindowSurface.FindMainWindow());
                    }
                    finally { applying = false; }
                });
            else ThemeTransition.Immediate(page,Apply);
            return true;
        }
    }
}

