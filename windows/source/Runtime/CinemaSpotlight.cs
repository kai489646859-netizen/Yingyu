// WinUI adaptation of Selene Spotlight's layout and focus transitions.
// Selene by Matthew Silva, MIT. See Selene-LICENSE.txt.
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Windows.System;

namespace Yingyu.Update;

internal sealed class CinemaSpotlight
{
    internal Grid Scene { get; } = new(){ Name = "CinemaSpotlightBackdrop", IsHitTestVisible = false };
    internal Grid Content { get; } = new(){ Name = "CinemaSpotlight", XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
    readonly FrameworkElement page;
    readonly Action<object, Button> details;
    readonly Action<string>? onBackdropUnusable;
    readonly StackPanel cards = new(){ Orientation = Orientation.Horizontal };
    readonly ScrollViewer strip = new(){ Name = "CinemaFilmstrip", HorizontalScrollMode = ScrollMode.Disabled,
        VerticalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, ZoomMode = ZoomMode.Disabled };
    readonly Button scrollLeft = StripArrow("CinemaFilmstripLeft", "向左滚动海报", "\uE76B", HorizontalAlignment.Left);
    readonly Button scrollRight = StripArrow("CinemaFilmstripRight", "向右滚动海报", "\uE76C", HorizontalAlignment.Right);
    readonly StackPanel info = new(){ Name = "CinemaFilmInfo", HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    readonly Grid titleSlot = new(){ Name = "CinemaTitleSlot" };
    readonly Image logo = new(){ Name = "CinemaFilmLogo", Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
        Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    readonly StackPanel stats = new(){ Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    TextBlock? resourceValue;
    readonly Grid footer = new(){ Name = "CinemaHomeCommands" };
    readonly Button[] footerButtons;
    readonly TextBlock title = new(){ Name = "CinemaFilmTitle", MaxLines = 2, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Visibility = Visibility.Collapsed };
    readonly TextBlock overview = new(){ TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextAlignment = TextAlignment.Center };
    readonly Button play = new(){ Name = "CinemaPlay", Content = "播放" };
    readonly Button open = new(){ Name = "CinemaDetails", Content = "详情" };
    readonly Button more = new(){ Name = "CinemaMore", Content = "更多" };
    readonly Grid art = new();
    readonly Grid scrollingArtwork = new();
    readonly Border bottomShade = new(){ IsHitTestVisible = false };
    ScrollViewer? sceneScroll;
    Image current = new(){ Stretch = Stretch.UniformToFill };
    Image next = new(){ Stretch = Stretch.UniformToFill, Opacity = 0 };
    readonly TranslateTransform infoShift = new();
    static readonly ControlTemplate TileButton = (ControlTemplate)XamlReader.Load("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
          <Grid Background="Transparent">
            <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Grid>
        </ControlTemplate>
        """);
    readonly List<(Button Button, Grid Face, Border Ring, Image Picture, Border Portrait, ScaleTransform Transform)> tiles = [];
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer artDelay;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer carouselTimer;
    readonly PointerEventHandler wheelHandler;
    readonly HashSet<string> unusableBackdrops = new(StringComparer.OrdinalIgnoreCase);
    object[] models = [];
    Image? watched;
    int selected = -1;
    bool selectedByUser;
    bool pointerOverInteractive;
    bool canScrollLeft, canScrollRight;
    double? pendingScrollTarget;
    long stripScrollGuardUntil;
    long scrollGuardUntil;
    long focusGuardUntil;
    double lastScrollOffset = double.NaN;
    bool lightScene;
    bool highContrastScene;
    Windows.Foundation.Point? scrollPointerOrigin;
    Storyboard? fade;
    Storyboard? intro;
    CancellationTokenSource? stripRequest;
    CancellationTokenSource? selectionRequest;
    BitmapImage? selectedBackdrop;
    sealed record FilmMetadata(string? LogoItemId, string? LogoTag, MediaSourceInfo[] Sources, DateTimeOffset Expires);
    sealed record CachedLogoRef(string ItemId, string Tag);
    readonly Dictionary<string, FilmMetadata> filmMetadata = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string Id, string Tag), BitmapImage> decodedLogos = [];
    Dictionary<string, CachedLogoRef> prefetchedLogoTags = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, CachedLogoRef> persistedLogoTags = new(StringComparer.OrdinalIgnoreCase);
    string? persistedLogoScope;
    bool persistedLogoReady;
    bool logoCacheDirty;
    EmbySession? metadataSession;
    EmbyApiClient? metadataClient;
    bool active;
    bool stripPrepared;
    EmbySession? leadSession;
    DateTime leadDay;
    bool leadSettled;
    string? preferredLead, preferredLeadTag;
    BitmapImage? preferredCover;
    bool systemMotion = true;
    double scale = 1;
    bool Animations => systemMotion && !DesktopTheme.Options.ReducedMotion;

    internal CinemaSpotlight(FrameworkElement page, Action<object, Button> details, Action<string>? onBackdropUnusable = null)
    {
        this.page = page;
        this.details = details;
        this.onBackdropUnusable = onBackdropUnusable;
        var settings = new DesktopThemeSystemEvents(_ => {});
        systemMotion = settings.Read().AnimationsEnabled;
        page.ActualThemeChanged += (_, _) => systemMotion = settings.Read().AnimationsEnabled;
        Scene.Background = DesktopVisuals.Brush(0xFF1D2124);
        art.Children.Add(current);
        art.Children.Add(next);
        scrollingArtwork.Children.Add(art);
        scrollingArtwork.Children.Add(Shade(new(0,0), new(1,0), (0,0xCC000000), (.48,0x00000000), (1,0)));
        scrollingArtwork.Children.Add(bottomShade);
        Scene.Children.Add(scrollingArtwork);
        Scene.SizeChanged += (_, _) =>
        {
            Scene.Clip = new RectangleGeometry { Rect = new(0, 0, Scene.ActualWidth, Scene.ActualHeight) };
            RefreshBackdropContrast();
        };

        Content.RowDefinitions.Add(new(){ Height = GridLength.Auto });
        Content.RowDefinitions.Add(new(){ Height = new(1, GridUnitType.Star) });
        Content.RowDefinitions.Add(new(){ Height = GridLength.Auto });
        Content.RowDefinitions.Add(new(){ Height = GridLength.Auto });
        strip.Content = cards;
        ReferenceSurfaces.Row(strip);
        var filmstrip = new Grid { Background = DesktopVisuals.Brush(0) };
        filmstrip.Children.Add(strip);
        Canvas.SetZIndex(scrollLeft, 4);
        Canvas.SetZIndex(scrollRight, 4);
        filmstrip.Children.Add(scrollLeft);
        filmstrip.Children.Add(scrollRight);
        Grid.SetRow(filmstrip, 2);
        Content.Children.Add(filmstrip);
        filmstrip.PointerEntered += (_, _) => pointerOverInteractive = true;
        filmstrip.PointerExited += (_, _) => pointerOverInteractive = false;
        footer.PointerEntered += (_, _) => pointerOverInteractive = true;
        footer.PointerExited += (_, _) => pointerOverInteractive = false;
        wheelHandler = OnWheelActivity;
        Content.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, handledEventsToo: true);
        scrollLeft.Click += (_, _) => { leadSettled = true; ResetCarouselTimer(); ScrollStrip(-1); };
        scrollRight.Click += (_, _) => { leadSettled = true; ResetCarouselTimer(); ScrollStrip(1); };
        strip.ViewChanged += (_, args) => { if (!args.IsIntermediate) pendingScrollTarget = null; UpdateStripArrows(); };
        strip.SizeChanged += (_, _) => UpdateStripArrows();
        cards.SizeChanged += (_, _) => UpdateStripArrows();
        Grid.SetRow(info, 1);
        Content.Children.Add(info);
        info.RenderTransform = infoShift;
        titleSlot.Children.Add(title);
        titleSlot.Children.Add(logo);
        info.Children.Add(titleSlot);
        info.Children.Add(stats);
        info.Children.Add(overview);
        var actions = new StackPanel{ Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(play);actions.Children.Add(open);actions.Children.Add(more);
        footer.Children.Add(actions);
        footerButtons = [play,open,more];
        Grid.SetRow(footer,3);
        Content.Children.Add(footer);
        title.Foreground = DesktopVisuals.Brush(0xFFF6F4FC);
        overview.Foreground = DesktopVisuals.Brush(0xFFE0DCEB);
        ApplyTheme(DesktopThemePalette.Resolve(DesktopTheme.Options, ReferenceSurfaces.Dark(page)));
        footer.Loaded += (_, _) => RefreshBackdropContrast();
        footer.SizeChanged += (_, _) => RefreshBackdropContrast();
        play.Click += async (_, _) =>
        {
            if (!active || selected < 0 || !play.IsEnabled || PlaybackLaunchFeedback.PosterBlocked(page)) return;
            play.IsEnabled = false;
            play.Content = "等待播放器弹出";
            try { await DesktopCardActions.Play(page, models[selected]); }
            finally { SyncPlayButtonState(); }
        };
        PlaybackLaunchFeedback.RegisterSpotlight(page, _ => SyncPlayButtonState());
        open.Click += (_, _) => Open();
        more.Click += (_, _) => {
            if (active && selected >= 0) DesktopCardActions.Menu(page, more, models[selected]).ShowAt(more);
        };
        Content.SizeChanged += (_, _) => Size();
        Content.PreviewKeyDown += Key;
        artDelay = page.DispatcherQueue.CreateTimer();
        artDelay.IsRepeating = false;
        artDelay.Interval = TimeSpan.FromMilliseconds(250);
        artDelay.Tick += (_, _) => Reveal();
        carouselTimer = page.DispatcherQueue.CreateTimer();
        carouselTimer.IsRepeating = true;
        carouselTimer.Interval = TimeSpan.FromSeconds(6.5);
        carouselTimer.Tick += (_, _) => AdvanceCarousel();
        page.Unloaded += (_, _) =>
        {
            Active(false);
            StopArtwork();
            ResetArt();
            carouselTimer.Stop();
            DetachScroll();
            var visual = ElementCompositionPreview.GetElementVisual(scrollingArtwork);
            visual.StopAnimation("Offset.Y");
            visual.Offset = System.Numerics.Vector3.Zero;
            (Scene.Parent as Panel)?.Children.Remove(Scene);
        };
        Size();
    }

    void SyncPlayButtonState()
    {
        bool blocked = PlaybackLaunchFeedback.PosterBlocked(page);
        play.IsEnabled = !blocked;
        if (blocked)
        {
            play.Content = "等待播放器弹出";
            return;
        }
        if (selected >= 0 && selected < models.Length)
        {
            var cur = Item(models[selected]);
            play.Content = cur.UserData?.PlaybackPositionTicks is > 0 ? "继续观看" : "播放";
        }
        else
        {
            play.Content = "播放";
        }
    }

    internal void ApplyTheme(DesktopThemePalette palette)
    {
        Scene.Background = DesktopVisuals.Brush(palette.Background);
        uint bgRgb = palette.Background & 0x00FFFFFFu;
        bool dark = ((palette.Background >> 16) & 255) < 128;
        lightScene = !dark;
        highContrastScene = DesktopLiquidGlass.IsHighContrast(palette);
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        if (dark)
        {
            // Smooth multi-stop vignette into the dark page ground without a harsh cut bar.
            foreach (var (offset, color) in new (double, uint)[]
            {
                (0.00, 0x480A0C10u),
                (0.10, 0x16000000u),
                (0.56, 0x00000000u),
                (0.78, 0x48000000u | bgRgb),
                (0.92, 0xCC000000u | bgRgb),
                (1.00, 0xFF000000u | bgRgb),
            })
                brush.GradientStops.Add(new() { Offset = offset, Color = DesktopMaterial.Color(color) });
        }
        else
        {
            // Keep the full-bleed hero artwork rich and readable for white text/buttons,
            // then dissolve smoothly at the lowest edge into the bright white scroll shelves.
            foreach (var (offset, color) in new (double, uint)[]
            {
                (0.00, 0x480A0C10u),
                (0.10, 0x14000000u),
                (0.56, 0x00000000u),
                (0.76, 0x540B0E14u),
                (0.88, 0x8C0B0E14u),
                (0.95, 0xC8000000u | bgRgb),
                (1.00, 0xFF000000u | bgRgb),
            })
                brush.GradientStops.Add(new() { Offset = offset, Color = DesktopMaterial.Color(color) });
        }
        bottomShade.Background = brush;
        foreach (var button in footerButtons) StylePill(button, button == play, palette, dark);
        RefreshBackdropContrast();
    }

    // The artwork and its fade translate together. Evaluate the area behind a
    // control in artwork coordinates, including fixed controls outside the scroller.
    const double LightFadeCrossover = .918;

    (double Top, double Bottom)? BackdropBounds(FrameworkElement element)
    {
        if (!lightScene || !Scene.IsLoaded || !element.IsLoaded ||
            Scene.XamlRoot != element.XamlRoot || Scene.ActualHeight <= 0)
            return null;

        var origin = element.TransformToVisual(Scene).TransformPoint(new(0, 0));
        double top = (origin.Y + (sceneScroll?.VerticalOffset ?? 0)) / Scene.ActualHeight;
        double bottom = top + element.ActualHeight / Scene.ActualHeight;
        // The light page color takes over between the .88 and .95 fade stops.
        return (top, bottom);
    }

    internal (bool Light, bool Mixed) BackdropAt(FrameworkElement element) =>
        BackdropBounds(element) is { } bounds
            ? ((bounds.Top + bounds.Bottom) / 2 >= LightFadeCrossover, bounds.Top < .947 && bounds.Bottom > .887)
            : (lightScene, false);

    void RefreshBackdropContrast()
    {
        if (!Scene.IsLoaded || Scene.Visibility != Visibility.Visible) return;
        foreach (var button in footerButtons)
        {
            bool light = BackdropAt(button).Light;
            DesktopLiquidGlass.SetButtonContrast(button, lightScene ? light : null);
        }
        bool protectArrows = lightScene && !highContrastScene;
        DesktopLiquidGlass.SetButtonContrast(scrollLeft, protectArrows ? false : null);
        DesktopLiquidGlass.SetButtonContrast(scrollRight, protectArrows ? false : null);
        CinemaNavigation.UpdateHomeContrast(page, this);
    }

    internal void FollowScroll(ScrollViewer scroll)
    {
        if (ReferenceEquals(sceneScroll, scroll)) return;
        DetachScroll();
        sceneScroll = scroll;
        lastScrollOffset = scroll.VerticalOffset;
        scroll.ViewChanged += OnSceneScrollChanged;
        scroll.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, handledEventsToo: true);
        var visual = ElementCompositionPreview.GetElementVisual(scrollingArtwork);
        using var offset = visual.Compositor.CreateExpressionAnimation("Scroll.Translation.Y");
        offset.SetReferenceParameter("Scroll", ElementCompositionPreview.GetScrollViewerManipulationPropertySet(scroll));
        visual.StartAnimation("Offset.Y", offset);
    }

    void DetachScroll()
    {
        if (sceneScroll is null) return;
        sceneScroll.ViewChanged -= OnSceneScrollChanged;
        sceneScroll.RemoveHandler(UIElement.PointerWheelChangedEvent, wheelHandler);
        sceneScroll = null;
        lastScrollOffset = double.NaN;
    }

    void OnWheelActivity(object sender, PointerRoutedEventArgs args)
    {
        scrollGuardUntil = Environment.TickCount64 + 260;
        scrollPointerOrigin = args.GetCurrentPoint(Content).Position;
    }

    void OnSceneScrollChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (sceneScroll is null) return;
        double currentOffset = sceneScroll.VerticalOffset;
        if (double.IsNaN(lastScrollOffset) || Math.Abs(currentOffset - lastScrollOffset) > 0.5)
        {
            lastScrollOffset = currentOffset;
            scrollGuardUntil = Environment.TickCount64 + 260;
        }
        RefreshBackdropContrast();
    }

    bool SuppressPosterHover => Environment.TickCount64 < scrollGuardUntil || Environment.TickCount64 < stripScrollGuardUntil;

    void HandleTilePointerMoved(int index, PointerRoutedEventArgs args)
    {
        if (!active || selected == index || Environment.TickCount64 < stripScrollGuardUntil) return;
        var pos = args.GetCurrentPoint(Content).Position;
        if (scrollPointerOrigin is { } origin)
        {
            double dx = pos.X - origin.X, dy = pos.Y - origin.Y;
            if (dx * dx + dy * dy < 16) return;
            scrollPointerOrigin = null;
        }
        scrollGuardUntil = 0;
        SelectFromInput(index, false);
    }

    static Button StripArrow(string name, string label, string glyph, HorizontalAlignment alignment)
    {
        var button = new Button
        {
            Name = name,
            Content = new FontIcon
            {
                Glyph = glyph,
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = DesktopVisuals.Brush(0xFFFFFFFF),
            },
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new(0),
            Width = 44,
            Height = 44,
            MinWidth = 44,
            MinHeight = 44,
            CornerRadius = new(22),
            Margin = alignment == HorizontalAlignment.Left ? new(14, 0, 0, 0) : new(0, 0, 14, 0),
            AllowFocusOnInteraction = false,
            Foreground = DesktopVisuals.Brush(0xFFFFFFFF),
        };
        var palette = DesktopThemePalette.Resolve(DesktopTheme.Options, true);
        DesktopLiquidGlass.Apply(
            button,
            palette,
            GlassButtonVariant.Primary,
            dark: true,
            borderThickness: 1.25,
            useGpuBackdrop: true);
        foreach (var state in new[] { "PointerOver", "Pressed" })
            button.Resources["ButtonForeground" + state] = button.Foreground;
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    void UpdateStripArrows()
    {
        var visible = strip.ScrollableWidth > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (scrollLeft.Visibility != visible) scrollLeft.Visibility = scrollRight.Visibility = visible;
        canScrollLeft = strip.HorizontalOffset > 1;
        canScrollRight = strip.HorizontalOffset < strip.ScrollableWidth - 1;
        // Keep arrow buttons hit-testable even at rail boundaries so clicks/hover
        // never bleed through onto the underlying edge poster and trigger eviction/reset.
        scrollLeft.IsEnabled = true;
        scrollRight.IsEnabled = true;
        scrollLeft.Opacity = canScrollLeft ? 1.0 : 0.28;
        scrollRight.Opacity = canScrollRight ? 1.0 : 0.28;
    }

    void ScrollStrip(int direction)
    {
        if ((direction < 0 && !canScrollLeft) || (direction > 0 && !canScrollRight)) return;
        stripScrollGuardUntil = Environment.TickCount64 + 480;
        var step = Math.Max(196 * scale, strip.ViewportWidth - 196 * scale);
        double anchor = direction > 0
            ? Math.Max(strip.HorizontalOffset, pendingScrollTarget ?? strip.HorizontalOffset)
            : Math.Min(strip.HorizontalOffset, pendingScrollTarget ?? strip.HorizontalOffset);
        double target = Math.Clamp(anchor + direction * step, 0, strip.ScrollableWidth);
        pendingScrollTarget = target;
        strip.ChangeView(target, null, null, !Animations);
    }

    static Border Shade(Windows.Foundation.Point start, Windows.Foundation.Point end,
        params (double Offset, uint Color)[] stops)
    {
        var brush = new LinearGradientBrush{ StartPoint = start, EndPoint = end };
        foreach (var stop in stops) brush.GradientStops.Add(new(){ Offset = stop.Offset, Color = DesktopMaterial.Color(stop.Color) });
        return new(){ Background = brush };
    }

    static void StylePill(Button button, bool primary, DesktopThemePalette palette, bool dark)
    {
        button.CornerRadius = new(28);
        DesktopLiquidGlass.Apply(button, palette, primary ? GlassButtonVariant.Primary : GlassButtonVariant.Floating, dark, useGpuBackdrop: true);
        DesktopLiquidGlass.SetButtonContrast(button, lightBackdrop: dark ? null : true);
    }

    internal void Set(object[] values, bool preserveSelection = false)
        => SetCards(values,preserveSelection,selectLead:false);

    internal void UpdateModelsInPlace(object[] values)
    {
        if (values.Length != models.Length || values.Length != tiles.Count)
        {
            SetCards(values, preserveSelection: true, selectLead: false);
            return;
        }
        bool anyChanged = false;
        for (int i = 0; i < values.Length; i++)
        {
            if (ReferenceEquals(models[i], values[i])) continue;
            models[i] = values[i];
            var tile = tiles[i];
            tile.Button.DataContext = values[i];
            tile.Picture.SetBinding(Image.SourceProperty, new Binding { Source = values[i], Path = new("Poster"), Mode = BindingMode.OneWay });
            var item = Item(values[i]);
            AutomationProperties.SetName(tile.Button, item.Name);
            ToolTipService.SetToolTip(tile.Button, item.Name);
            anyChanged = true;
        }
        if (anyChanged)
            SyncPlayButtonState();
    }

    int PickNearestLandscapeIndex(int anchor)
    {
        if (models.Length == 0) return 0;
        int clamped = Math.Clamp(anchor, 0, models.Length - 1);
        for (int delta = 0; delta < models.Length; delta++)
        {
            int right = clamped + delta;
            if (right < models.Length && HasCandidateLandscape(Item(models[right]))) return right;
            if (delta > 0)
            {
                int left = clamped - delta;
                if (left >= 0 && HasCandidateLandscape(Item(models[left]))) return left;
            }
        }
        return PickInitialLandscapeIndex();
    }

    void SetCards(object[] values, bool preserveSelection, bool selectLead)
    {
        var session = Access.Get<EmbySession?>(page,"_session");
        if (!ReferenceEquals(leadSession,session) || leadDay != DateTime.Today)
        {
            leadSession = session;
            leadDay = DateTime.Today;
            leadSettled = false;
            preferredLead = preferredLeadTag = null;
            preferredCover = null;
        }
        if (preferredLead is { } lead)
        {
            int at = Array.FindIndex(values,card => StringComparer.OrdinalIgnoreCase.Equals(Item(card).Id,lead));
            if (at > 0) values = [values[at], ..values.Take(at), ..values.Skip(at+1)];
            else if (at < 0 && values.Length > 0)
            {
                preferredLead = preferredLeadTag = null;
                preferredCover = null;
                leadSettled = false;
            }
        }
        int previousSelected = preserveSelection && !selectLead ? selected : -1;
        string? previousId=preserveSelection&&!selectLead&&selected>=0&&selected<models.Length?Item(models[selected]).Id:null;
        double preservedOffset = preserveSelection && !selectLead ? strip.HorizontalOffset : 0;
        int nextIndex=previousId==null?-1:Array.FindIndex(values,card=>string.Equals(Item(card).Id,previousId,StringComparison.OrdinalIgnoreCase));
        if (watched is not null) watched.ImageOpened -= ArtworkReady;
        watched = null;
        StopArtwork(preserveBackdrop: nextIndex >= 0);
        if(nextIndex<0)ResetArt();
        long now = Environment.TickCount64;
        focusGuardUntil = Math.Max(focusGuardUntil, now + 450);
        stripScrollGuardUntil = Math.Max(stripScrollGuardUntil, now + 350);
        models = values;
        selected = -1;
        pendingScrollTarget = null;
        tiles.Clear();
        cards.Children.Clear();
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            var item = Item(values[i]);
            var image = new Image{ Stretch = Stretch.UniformToFill };
            image.SetBinding(Image.SourceProperty, new Binding{ Source = values[i], Path = new("Poster"), Mode = BindingMode.OneWay });
            var transform = new ScaleTransform();
            var cover = new Border{ CornerRadius = new(12), Background = DesktopVisuals.Brush(0xFF292E3E), Child = image };
            var ring = new Border{ CornerRadius = new(12), BorderThickness = new(3), IsHitTestVisible = false };
            var face = new Grid{ RenderTransform = transform, RenderTransformOrigin = new(.5,.5), IsHitTestVisible = false };
            face.Children.Add(cover);
            var portrait = new Border{ CornerRadius = new(12), Visibility = Visibility.Collapsed,
                Child = new Image{ Stretch = Stretch.UniformToFill } };
            if (StringComparer.OrdinalIgnoreCase.Equals(preferredLead,item.Id) &&
                preferredCover is { } prepared && preferredLeadTag == item.ImageTags.GetValueOrDefault("Primary"))
            {
                ((Image)portrait.Child).Source = prepared;
                portrait.Visibility = Visibility.Visible;
            }
            face.Children.Add(portrait);
            face.Children.Add(ring);
            var button = new Button{ Name = "CinemaFilm" + i, Content = face, DataContext = values[i], Padding = new(0),
                Template = TileButton, MinHeight = 0, MinWidth = 0, UseSystemFocusVisuals = false };
            AutomationProperties.SetName(button, item.Name);
            ToolTipService.SetToolTip(button, item.Name);
            button.GotFocus += (_, _) =>
            {
                if (!active || Environment.TickCount64 < focusGuardUntil) return;
                if (button.FocusState != FocusState.Keyboard) return;
                SelectFromInput(index, true);
            };
            button.PointerEntered += (_, _) => { if (active && !SuppressPosterHover) SelectFromInput(index, false); };
            button.PointerMoved += (_, args) => HandleTilePointerMoved(index, args);
            button.Click += (_, _) => { leadSettled = true; selectedByUser = true; ResetCarouselTimer(); Select(index, false); Open(); };
            tiles.Add((button, face, ring, image, portrait, transform));
            cards.Children.Add(button);
        }
        Size();
        UpdateStripArrows();
        footer.Visibility = tiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (tiles.Count > 0)
        {
            int initial = nextIndex >= 0
                ? nextIndex
                : (previousSelected >= 0 ? PickNearestLandscapeIndex(previousSelected) : PickInitialLandscapeIndex());
            selectedByUser = nextIndex >= 0 && selectedByUser;
            Select(initial, false);
            if (preservedOffset > 1)
            {
                double targetOffset = preservedOffset;
                page.DispatcherQueue.TryEnqueue(() =>
                {
                    if (strip.ScrollableWidth > 0)
                    {
                        stripScrollGuardUntil = Math.Max(stripScrollGuardUntil, Environment.TickCount64 + 350);
                        strip.ChangeView(Math.Min(targetOffset, strip.ScrollableWidth), null, null, true);
                    }
                });
            }
            StartStripArtwork();
            SyncCarouselTimer();
        }
        else
        {
            carouselTimer.Stop();
            info.Visibility = Visibility.Collapsed;
            ResetArt();
        }
    }

    bool HasCandidateLandscape(EmbyItem item)
        => !string.IsNullOrWhiteSpace(item.Id) && !unusableBackdrops.Contains(item.Id) && AndroidCacheCards.HasLandscape(item);

    int PickInitialLandscapeIndex()
    {
        if (models.Length == 0) return 0;
        if (HasCandidateLandscape(Item(models[0]))) return 0;
        int random = PickRandomLandscapeIndex(-1);
        return random >= 0 ? random : 0;
    }

    int PickRandomLandscapeIndex(int excludeIndex)
    {
        if (models.Length == 0) return -1;
        var candidates = new List<int>(models.Length);
        for (int i = 0; i < models.Length; i++)
        {
            if (i == excludeIndex) continue;
            if (HasCandidateLandscape(Item(models[i]))) candidates.Add(i);
        }
        if (candidates.Count == 0) return -1;
        return candidates[Random.Shared.Next(candidates.Count)];
    }

    void SyncCarouselTimer()
    {
        if (active && models.Length > 1)
        {
            if (!carouselTimer.IsRunning) carouselTimer.Start();
        }
        else
        {
            carouselTimer.Stop();
        }
    }

    void ResetCarouselTimer()
    {
        if (!active || models.Length <= 1) return;
        carouselTimer.Stop();
        carouselTimer.Start();
    }

    void AdvanceCarousel()
    {
        if (!active || models.Length <= 1 || pointerOverInteractive) return;
        if (sceneScroll is { VerticalOffset: > 24 }) return;
        if (page.XamlRoot is { } xaml && VisualTreeHelper.GetOpenPopupsForXamlRoot(xaml).Any(p => p.IsOpen)) return;

        int start = selected >= 0 ? selected : -1;
        int nextIndex = -1;
        for (int step = 1; step <= models.Length; step++)
        {
            int candidate = (start + step) % models.Length;
            if (candidate == selected) continue;
            if (HasCandidateLandscape(Item(models[candidate])))
            {
                nextIndex = candidate;
                break;
            }
        }
        if (nextIndex < 0)
            nextIndex = (start + 1) % models.Length;
        selectedByUser = false;
        leadSettled = true;
        Select(nextIndex, scroll: true);
    }

    void SelectFromInput(int index, bool scroll)
    {
        if (selected != index)
        {
            leadSettled = true;
            selectedByUser = true;
            ResetCarouselTimer();
        }
        Select(index, scroll);
    }

    bool PreferPreparedCover(int index, BitmapImage image)
    {
        // Never reorder or rebuild the Spotlight strip mid-session: doing so causes
        // a visible flash/jump right after entering Home and resets horizontal scroll.
        leadSettled = true;
        return false;
    }

    void Open()
    {
        if (active && selected >= 0) details(models[selected], tiles[selected].Button);
    }

    static EmbyItem Item(object model) => (EmbyItem)model.GetType().GetProperty("Item")!.GetValue(model)!;

    internal void FreezeBehindOverlay()
    {
        // Keep the hero backdrop and Scene visible while a full-screen overlay
        // (such as SettingsView radial fan enter/exit) animates over Home.
        active = false;
        focusGuardUntil = Environment.TickCount64 + 600;
        carouselTimer.Stop();
        StopArtwork(preserveBackdrop: true);
    }

    internal void Active(bool value)
    {
        if (active != value)
        {
            active = value;
            Scene.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (value)
            {
                // Guard against WinUI focus fallback / synthetic pointer events
                // landing on CinemaFilm0 when closing Settings or another overlay.
                long now = Environment.TickCount64;
                focusGuardUntil = Math.Max(focusGuardUntil, now + 450);
                stripScrollGuardUntil = Math.Max(stripScrollGuardUntil, now + 350);
                Reveal();
                if (current.Source is not BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } || selectedBackdrop == null)
                    StartSelectionArtwork();
                ResetCarouselTimer();
            }
            else
            {
                focusGuardUntil = Environment.TickCount64 + 600;
                carouselTimer.Stop();
                StopArtwork(preserveBackdrop: true);
            }
        }
        if (value && AndroidCacheRuntime.IsPaused)
        {
            stripRequest?.Cancel();
            stripRequest = null;
        }
        StartStripArtwork();
    }

    void Size()
    {
        double width = Content.ActualWidth > 0 ? Content.ActualWidth : 1280;
        double height = Content.ActualHeight > 0 ? Content.ActualHeight : width * 9 / 16;
        scale = Math.Clamp(Math.Min(width / 1920, height / 1040), .36, 1.4);
        Content.RowDefinitions[0].Height = new(76 * scale);
        strip.Margin = new(0);
        cards.Padding = new(64 * scale, 16 * scale, 64 * scale, 16 * scale);
        cards.Spacing = 13 * scale;
        foreach (var tile in tiles)
        {
            tile.Face.Width = 183 * scale;
            tile.Face.Height = 260 * scale;
        }
        info.Margin = new(104 * scale, 0, 0, 8 * scale);
        info.Width = 840 * scale;
        info.Spacing = 13 * scale;
        titleSlot.Height = 212 * scale;
        logo.Width = 600 * scale;
        logo.Height = 204 * scale;
        title.FontSize = 54 * scale;
        overview.FontSize = Math.Max(12, 17 * scale);
        SizeStats();
        footer.Margin = new(64 * scale, 4 * scale, 64 * scale, 18 * scale);
        footer.Height = Math.Max(46, 74 * scale);
        foreach (var button in footerButtons)
        {
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Height = Math.Max(36, 44 * scale);
            button.MinWidth = Math.Max(52, 95 * scale);
            button.FontSize = Math.Max(13, 18 * scale);
            button.Padding = new(15 * scale, 0, 15 * scale, 0);
        }
    }

    void SetStats(EmbyItem item)
    {
        stats.Children.Clear();
        var range = ResourceSourceInfo.CinemaRange([],item,null);
        resourceValue = AddStat("资源",range.Length==0?"未提供":range);
        resourceValue.Name="CinemaFilmResource";
        if(item.RunTimeTicks is > 0)AddStat("片长", $"{TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalMinutes:0} 分钟");
        if(item.CommunityRating is > 0)AddStat("评分", $"{item.CommunityRating:0.0}");
        if(item.ProductionYear is {} year)AddStat("上映", year.ToString(System.Globalization.CultureInfo.InvariantCulture));
        SizeStats();
    }

    TextBlock AddStat(string label, string value)
    {
        if(stats.Children.Count>0)
            stats.Children.Add(new Border{Width=1, Background=DesktopVisuals.Brush(0x57FFFFFF), Margin=new(8,3,8,3)});
        var text = new StackPanel{Spacing=3};
        text.Children.Add(new TextBlock{Text=label, Foreground=DesktopVisuals.Brush(0xB9F4F2FB)});
        var valueText=new TextBlock{Text=value, Foreground=DesktopVisuals.Brush(0xFFF6F4FC),
            FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        text.Children.Add(valueText);
        stats.Children.Add(text);
        return valueText;
    }

    void SizeStats()
    {
        foreach(var text in stats.Children.OfType<StackPanel>())
        {
            ((TextBlock)text.Children[0]).FontSize=Math.Max(10,13*scale);
            ((TextBlock)text.Children[1]).FontSize=Math.Max(12,20*scale);
        }
    }

    void Key(object sender, KeyRoutedEventArgs args)
    {
        int from = tiles.FindIndex(t => t.Button.FocusState != FocusState.Unfocused);
        if (from < 0) return;
        int target = args.Key switch
        {
            VirtualKey.Left or VirtualKey.GamepadDPadLeft or VirtualKey.GamepadLeftThumbstickLeft => Math.Max(0, from - 1),
            VirtualKey.Right or VirtualKey.GamepadDPadRight or VirtualKey.GamepadLeftThumbstickRight => Math.Min(tiles.Count - 1, from + 1),
            VirtualKey.Home or VirtualKey.GamepadLeftTrigger => 0,
            VirtualKey.End or VirtualKey.GamepadRightTrigger => tiles.Count - 1,
            _ => -1
        };
        if (target < 0) return;
        args.Handled = true;
        focusGuardUntil = 0;
        tiles[target].Button.Focus(FocusState.Keyboard);
    }

    void Select(int index, bool scroll)
    {
        if (scroll && index >= 0 && index < tiles.Count)
        {
            var button = tiles[index].Button;
            double leftPad = Math.Max(cards.Padding.Left, 64 * scale);
            double rightPad = Math.Max(cards.Padding.Right, 64 * scale) + 18 * scale;
            double offset;
            if (index == 0)
            {
                offset = 0;
            }
            else if (index == tiles.Count - 1)
            {
                offset = strip.ScrollableWidth;
            }
            else
            {
                double left = button.TransformToVisual(cards).TransformPoint(new(0, 0)).X;
                double cardWidth = button.ActualWidth > 0 ? button.ActualWidth : 183 * scale;
                double desiredLeft = left - leftPad;
                double desiredRight = left + cardWidth + rightPad - strip.ViewportWidth;
                offset = Math.Min(desiredLeft, Math.Max(strip.HorizontalOffset, desiredRight));
            }
            strip.ChangeView(Math.Clamp(offset, 0, strip.ScrollableWidth), null, null, !Animations);
        }
        if (selected == index) return;
        selected = index;
        foreach (var button in footerButtons) button.XYFocusUp=tiles[index].Button;
        for (int i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            tile.Button.XYFocusDown = play;
            bool picked = i == selected;
            tile.Ring.BorderBrush = DesktopVisuals.Brush(picked ? 0xFFF0F3FE : 0);
            tile.Face.Opacity = picked ? 1 : .93;
            AutomationProperties.SetItemStatus(tile.Button, picked ? "当前推荐" : "");
            double target = picked ? 1.10 : 1;
            if (Animations && active && tile.Button.IsLoaded &&
                Math.Abs(tile.Transform.ScaleX - target) > .001)
            {
                var motion = new Storyboard();
                Animate(motion, tile.Transform, nameof(ScaleTransform.ScaleX), tile.Transform.ScaleX, target, 210);
                Animate(motion, tile.Transform, nameof(ScaleTransform.ScaleY), tile.Transform.ScaleY, target, 210);
                motion.Begin();
            }
            else tile.Transform.ScaleX = tile.Transform.ScaleY = target;
        }
        var item = Item(models[index]);
        title.Text = item.Type == "Episode" && !string.IsNullOrWhiteSpace(item.SeriesName) ? item.SeriesName : item.Name;
        AutomationProperties.SetName(logo, title.Text);
        SyncPlayButtonState();
        SetStats(item);
        string genres=string.Join("   ·   ",(item.Genres??[]).Take(4));
        overview.Text = genres.Length>0?genres:item.Overview??"";
        overview.Visibility = string.IsNullOrWhiteSpace(overview.Text) ? Visibility.Collapsed : Visibility.Visible;
        info.Visibility = Visibility.Visible;
        intro?.Stop();
        if (Animations && active && info.IsLoaded)
        {
            intro = new();
            Animate(intro, info, nameof(UIElement.Opacity), .24, 1, 300);
            Animate(intro, infoShift, nameof(TranslateTransform.X), -20 * scale, 0, 400);
            intro.Begin();
        }
        if (watched is not null) watched.ImageOpened -= ArtworkReady;
        watched = tiles[index].Picture;
        watched.ImageOpened += ArtworkReady;
        StartSelectionArtwork();
        artDelay.Stop();
        if (Animations && current.Source is not null && active) artDelay.Start();
        else Reveal();
    }

    void StopArtwork(bool preserveBackdrop = false)
    {
        selectionRequest?.Cancel();
        selectionRequest=null;
        stripRequest?.Cancel();
        stripRequest=null;
        stripPrepared=false;
        if (!preserveBackdrop)
        {
            selectedBackdrop=null;
            ShowLogo(null, false);
        }
    }

    void ShowLogo(BitmapImage? bitmap, bool showTitle)
    {
        logo.Source=bitmap;
        logo.Visibility=bitmap==null?Visibility.Collapsed:Visibility.Visible;
        title.Visibility=showTitle?Visibility.Visible:Visibility.Collapsed;
    }

    void StartStripArtwork()
    {
        if (!active || stripPrepared || stripRequest != null || tiles.Count == 0 ||
            AndroidCacheRuntime.IsPaused ||
            Access.Get<EmbySession?>(page,"_session") is not {} session ||
            Access.Get<EmbyApiClient?>(page,"_client") is not {} client) return;
        var request=stripRequest=new CancellationTokenSource();
        _=LoadStripArtwork(session,client,request);
    }

    async Task LoadStripArtwork(EmbySession session,EmbyApiClient client,CancellationTokenSource request)
    {
        CancellationToken token=request.Token;
        bool Current()=>ReferenceEquals(request,stripRequest)&&!token.IsCancellationRequested&&
            active&&!AndroidCacheRuntime.IsPaused&&
            ReferenceEquals(session,Access.Get<EmbySession?>(page,"_session"))&&
            ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client"));
        try
        {
            for (int i = 0; i < models.Length && Current() && !leadSettled; i++)
            {
                try
                {
                    var image = await AndroidCacheCards.CachedDetailPoster(page,Item(models[i]),token);
                    if (image is not { PixelWidth: > 0, PixelHeight: > 0 } || !Current()) continue;
                    ((Image)tiles[i].Portrait.Child).Source = image;
                    tiles[i].Portrait.Visibility = Visibility.Visible;
                    if (PreferPreparedCover(i,image)) return;
                    break;
                }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException) { }
            }
            for(int i=0;i<tiles.Count&&Current();i++)
            {
                var tile=tiles[i];
                if(tile.Portrait.Visibility==Visibility.Visible)continue;
                var item=Item(models[i]);
                if(!item.ImageTags.TryGetValue("Primary",out var tag)||string.IsNullOrWhiteSpace(tag))continue;
                var image=await GetArtwork(item,"Primary",tag,360,PosterCacheRetention.Browse,Current,token,PosterFetchPriority.Visible);
                if(image is {PixelWidth:>0,PixelHeight:>0}&&Current())
                {
                    ((Image)tile.Portrait.Child).Source=image;
                    tile.Portrait.Visibility=Visibility.Visible;
                    if (PreferPreparedCover(i,image)) return;
                }
            }
            // Use the same cache keys as selection artwork. Keep only one
            // optional load in flight and let the selected film go first.
            var discoveredTags = await MissingLogoTags(session,client,Current,token);
            if (Current())
            {
                foreach (var (id, logoRef) in discoveredTags)
                {
                    prefetchedLogoTags[id] = logoRef;
                    RememberPersistedLogo(session, id, logoRef);
                }
                FlushPersistedLogos(session);
            }
            for (int i = 0; i < models.Length && Current(); i++)
            {
                var item = Item(models[i]);
                try
                {
                    if (i != selected && AndroidCacheCards.HasLandscape(item))
                        await AndroidCacheCards.HomeBitmap(page,item,[],Current,token,
                            PosterFetchPriority.Visible,allowPortraitFallback:false);
                    var logoRef = ResolveLogoRef(session, item);
                    if (Current() && i != selected && logoRef is not null)
                        await ReadLogo(item,logoRef.ItemId,logoRef.Tag,Current,token,PosterFetchPriority.Visible);
                }
                catch (EmbyApiException) { }
            }
            if (Current()) stripPrepared = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if(ReferenceEquals(request,stripRequest))stripRequest=null;
            request.Dispose();
        }
    }

    static string LogoCacheScope(EmbySession session) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{session.ServerUrl}\n{session.UserId}")));

    static string LogoCachePath(string scope) =>
        Path.Combine(CachePaths.Metadata, "CinemaLogoTags-v1", scope + ".json");

    void EnsurePersistedLogosLoaded(EmbySession session)
    {
        string scope = LogoCacheScope(session);
        if (string.Equals(persistedLogoScope, scope, StringComparison.Ordinal)) return;
        persistedLogoScope = scope;
        persistedLogoReady = false;
        persistedLogoTags = new(StringComparer.OrdinalIgnoreCase);
        logoCacheDirty = false;
        _ = Task.Run(() =>
        {
            Dictionary<string, CachedLogoRef>? loaded = null;
            try
            {
                string path = LogoCachePath(scope);
                CacheLayout.RejectLinks(path);
                if (File.Exists(path))
                {
                    var infoFile = new FileInfo(path);
                    if (infoFile.Length > 0 && infoFile.Length <= 2 * 1024 * 1024)
                    {
                        var saved = JsonSerializer.Deserialize<Dictionary<string, CachedLogoRef>>(File.ReadAllBytes(path));
                        if (saved is not null)
                        {
                            loaded = new(StringComparer.OrdinalIgnoreCase);
                            foreach (var (id, entry) in saved)
                            {
                                if (!string.IsNullOrWhiteSpace(id) &&
                                    entry is not null &&
                                    !string.IsNullOrWhiteSpace(entry.ItemId) &&
                                    !string.IsNullOrWhiteSpace(entry.Tag))
                                {
                                    loaded[id] = entry;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
            page.DispatcherQueue.TryEnqueue(() =>
            {
                if (!string.Equals(persistedLogoScope, scope, StringComparison.Ordinal)) return;
                if (loaded is not null)
                {
                    foreach (var (id, entry) in loaded)
                        persistedLogoTags.TryAdd(id, entry);
                }
                persistedLogoReady = true;
                FlushPersistedLogos(session);
                if (active && selected >= 0 && selected < models.Length && logo.Visibility == Visibility.Collapsed)
                    StartSelectionArtwork();
            });
        });
    }

    void RememberPersistedLogo(EmbySession session, string itemId, CachedLogoRef logoRef)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(logoRef.ItemId) || string.IsNullOrWhiteSpace(logoRef.Tag))
            return;
        EnsurePersistedLogosLoaded(session);
        if (persistedLogoTags.TryGetValue(itemId, out var existing) &&
            string.Equals(existing.ItemId, logoRef.ItemId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.Tag, logoRef.Tag, StringComparison.Ordinal))
        {
            return;
        }
        if (persistedLogoTags.Count >= 256)
            persistedLogoTags.Remove(persistedLogoTags.Keys.First());
        persistedLogoTags[itemId] = logoRef;
        logoCacheDirty = true;
    }

    void FlushPersistedLogos(EmbySession session)
    {
        if (!logoCacheDirty || !persistedLogoReady) return;
        string scope = LogoCacheScope(session);
        if (!string.Equals(persistedLogoScope, scope, StringComparison.Ordinal)) return;
        logoCacheDirty = false;
        var snapshot = new Dictionary<string, CachedLogoRef>(persistedLogoTags, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(() =>
        {
            string? temp = null;
            try
            {
                string path = LogoCachePath(scope);
                string dir = Path.GetDirectoryName(path)!;
                CacheLayout.RejectLinks(dir);
                Directory.CreateDirectory(dir);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, overwrite: true);
                temp = null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) { }
            finally
            {
                if (temp != null) try { File.Delete(temp); } catch { }
            }
        });
    }

    CachedLogoRef? ResolveLogoRef(EmbySession session, EmbyItem item)
    {
        EnsurePersistedLogosLoaded(session);
        if (item.ImageTags?.TryGetValue("Logo", out var directTag) == true && !string.IsNullOrWhiteSpace(directTag))
        {
            var direct = new CachedLogoRef(item.Id, directTag);
            RememberPersistedLogo(session, item.Id, direct);
            return direct;
        }
        if (persistedLogoTags.TryGetValue(item.Id, out var persisted)) return persisted;
        if (prefetchedLogoTags.TryGetValue(item.Id, out var prefetched)) return prefetched;
        if (!string.IsNullOrWhiteSpace(item.SeriesId))
        {
            if (persistedLogoTags.TryGetValue(item.SeriesId, out var seriesPersisted)) return seriesPersisted;
            if (prefetchedLogoTags.TryGetValue(item.SeriesId, out var seriesPrefetched)) return seriesPrefetched;
        }
        return null;
    }

    static CachedLogoRef? ExtractLogoRef(JsonElement row, string fallbackItemId)
    {
        string id = EmbyPeopleApi.Text(row, "Id") is { Length: > 0 } rowId ? rowId : fallbackItemId;
        if (EmbyPeopleApi.Property(row, "ImageTags", out var tags) &&
            EmbyPeopleApi.Text(tags, "Logo") is { Length: > 0 } tag)
            return new CachedLogoRef(id, tag);
        if (EmbyPeopleApi.Text(row, "ParentLogoImageTag") is { Length: > 0 } parentTag)
        {
            string parentId = EmbyPeopleApi.Text(row, "ParentLogoItemId") is { Length: > 0 } pId
                ? pId
                : EmbyPeopleApi.Text(row, "SeriesId") is { Length: > 0 } sId ? sId : id;
            return new CachedLogoRef(parentId, parentTag);
        }
        return null;
    }

    async Task<Dictionary<string, CachedLogoRef>> MissingLogoTags(EmbySession session,EmbyApiClient client,
        Func<bool> currentStrip,CancellationToken token)
    {
        var logos = new Dictionary<string, CachedLogoRef>(StringComparer.OrdinalIgnoreCase);
        EnsurePersistedLogosLoaded(session);
        var missing = models.Select(Item)
            .Where(item => ResolveLogoRef(session, item) is null)
            .Select(item => item.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (missing.Count == 0 || !currentStrip()) return logos;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            string ids = Uri.EscapeDataString(string.Join(',',missing));
            string user = Uri.EscapeDataString(session.UserId);
            var json = await new EmbyPeopleApi(client,session.UserId).Get(
                $"Users/{user}/Items?Ids={ids}&Recursive=true&EnableTotalRecordCount=false&EnableImages=true&ImageTypeLimit=1&EnableImageTypes=Logo",deadline.Token);
            if (!currentStrip() || !EmbyPeopleApi.Property(json,"Items",out var items) || items.ValueKind != JsonValueKind.Array)
                return logos;
            foreach (var row in items.EnumerateArray())
            {
                var id = EmbyPeopleApi.Text(row,"Id");
                if (id != null && missing.Contains(id) && ExtractLogoRef(row, id) is { } found)
                    logos.TryAdd(id, found);
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or EmbyApiException or JsonException or OperationCanceledException) { }
        return logos;
    }

    void StartSelectionArtwork()
    {
        selectionRequest?.Cancel();
        selectionRequest=null;
        selectedBackdrop=null;
        ShowLogo(null, false);
        if(!active||selected<0||Access.Get<EmbySession?>(page,"_session") is not {} session||
            Access.Get<EmbyApiClient?>(page,"_client") is not {} client)return;
        if(!ReferenceEquals(session,metadataSession)||!ReferenceEquals(client,metadataClient))
        {
            metadataSession=session;
            metadataClient=client;
            filmMetadata.Clear();
            decodedLogos.Clear();
            prefetchedLogoTags.Clear();
            unusableBackdrops.Clear();
        }
        EnsurePersistedLogosLoaded(session);
        var request=selectionRequest=new CancellationTokenSource();
        _=LoadSelectionArtwork(Item(models[selected]),session,client,request);
    }

    async Task LoadSelectionArtwork(EmbyItem item,EmbySession session,EmbyApiClient client,CancellationTokenSource request)
    {
        CancellationToken token=request.Token;
        bool Current()=>ReferenceEquals(request,selectionRequest)&&!token.IsCancellationRequested&&active&&
            ReferenceEquals(session,Access.Get<EmbySession?>(page,"_session"))&&
            ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client"));
        try
        {
            var knownLogo = ResolveLogoRef(session, item);
            if (knownLogo is not null) FlushPersistedLogos(session);
            bool needsLogo = knownLogo is null;
            var logoTask = needsLogo ? Task.CompletedTask : LoadLogo(knownLogo);
            await Task.WhenAll(logoTask, LoadMetadata(needsLogo, knownLogo), LoadBackdrop());
        }
        catch(OperationCanceledException) {}
        catch(Exception error) when(error is IOException or HttpRequestException or EmbyApiException or System.Text.Json.JsonException or System.Runtime.InteropServices.COMException) {}
        finally
        {
            if(Current()&&logo.Visibility==Visibility.Collapsed)ShowLogo(null,true);
            if(ReferenceEquals(request,selectionRequest))selectionRequest=null;
            request.Dispose();
        }

        async Task LoadMetadata(bool needsLogo, CachedLogoRef? shownLogo)
        {
            if(!Current())return;
            var now=DateTimeOffset.UtcNow;
            if(!filmMetadata.TryGetValue(item.Id,out var metadata)||metadata.Expires<=now)
            {
                if (!needsLogo) await Task.Delay(120,token);
                if(!Current())return;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                var user=Uri.EscapeDataString(session.UserId);
                var id=Uri.EscapeDataString(item.Id);
                var json=await new EmbyPeopleApi(client,session.UserId)
                    .Get($"Users/{user}/Items/{id}?Fields=MediaSources,MediaStreams",deadline.Token);
                if(!Current()||!string.Equals(EmbyPeopleApi.Text(json,"Id"),item.Id,StringComparison.OrdinalIgnoreCase))return;
                var foundLogo = ExtractLogoRef(json, item.Id);
                if (foundLogo is not null)
                {
                    prefetchedLogoTags[item.Id] = foundLogo;
                    RememberPersistedLogo(session, item.Id, foundLogo);
                    FlushPersistedLogos(session);
                }
                metadata=new FilmMetadata(foundLogo?.ItemId, foundLogo?.Tag, ResourceSourceInfo.ReadMetadata(json,item.Id),now.AddMinutes(2));
                if(filmMetadata.Count>=24)filmMetadata.Clear();
                filmMetadata[item.Id]=metadata;
            }
            var scope=Access.Call(page,"get_DesktopScope") as string;
            var versions=Access.Get<DesktopLibraryState>(page,"_desktopState").Versions;
            string? preferred=scope==null?null:versions.GetValueOrDefault(scope+"|"+item.Id);
            string range=ResourceSourceInfo.CinemaRange(metadata.Sources,item,preferred);
            if(resourceValue!=null)resourceValue.Text=range.Length==0?"未提供":range;
            if (!string.IsNullOrWhiteSpace(metadata.LogoItemId) && !string.IsNullOrWhiteSpace(metadata.LogoTag))
            {
                var freshRef = new CachedLogoRef(metadata.LogoItemId, metadata.LogoTag);
                if (needsLogo || logo.Visibility == Visibility.Collapsed ||
                    shownLogo is null ||
                    !string.Equals(shownLogo.ItemId, freshRef.ItemId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(shownLogo.Tag, freshRef.Tag, StringComparison.Ordinal))
                {
                    await LoadLogo(freshRef);
                }
            }
            else if (needsLogo && logo.Visibility == Visibility.Collapsed)
            {
                ShowLogo(null, true);
            }
        }

        async Task LoadLogo(CachedLogoRef? logoRef)
        {
            if(!Current())return;
            if(logoRef is null || string.IsNullOrWhiteSpace(logoRef.Tag))
            {
                if (logo.Visibility == Visibility.Collapsed) ShowLogo(null,true);
                return;
            }
            var bitmap=await ReadLogo(item,logoRef.ItemId,logoRef.Tag,Current,token,PosterFetchPriority.Interactive);
            if(!Current())return;
            if(bitmap != null) ShowLogo(bitmap, false);
            else if (logo.Visibility == Visibility.Collapsed) ShowLogo(null, true);
        }

        async Task LoadBackdrop()
        {
            // Only debounce rapid hover switching when an existing backdrop is already onscreen.
            // Initial hero load should start immediately to eliminate blank-to-image flashing.
            if (current.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 })
                await Task.Delay(120, token);
            if (!Current()) return;
            if (watched?.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } held &&
                ResumeArtwork.IsLandscape(held.PixelWidth, held.PixelHeight))
                return;

            if (AndroidCacheCards.HasLandscape(item))
            {
                var bitmap = await AndroidCacheCards.HomeBitmap(page, item, [], Current, token,
                    PosterFetchPriority.Interactive, allowPortraitFallback: false);
                if (!Current()) return;
                if (bitmap is { PixelWidth: > 0, PixelHeight: > 0 } &&
                    ResumeArtwork.IsLandscape(bitmap.PixelWidth, bitmap.PixelHeight))
                {
                    selectedBackdrop = bitmap;
                    Reveal();
                    return;
                }
            }

            // No usable widescreen backdrop for this item: record it and evict
            // the entire item (including its vertical poster) from the Spotlight
            // filmstrip so HomePresentation replaces it with a real landscape title.
            if (!string.IsNullOrWhiteSpace(item.Id))
            {
                unusableBackdrops.Add(item.Id);
                onBackdropUnusable?.Invoke(item.Id);
            }

            int replacement = PickRandomLandscapeIndex(selected);
            if (replacement < 0 || !Current()) return;
            leadSettled = true;
            bool allowScroll = Environment.TickCount64 >= stripScrollGuardUntil;
            Select(replacement, scroll: allowScroll);
        }
    }

    async Task<BitmapImage?> ReadLogo(EmbyItem item,string logoItemId,string tag,Func<bool> currentSelection,CancellationToken token,PosterFetchPriority priority)
    {
        var key=(logoItemId,tag);
        if(decodedLogos.TryGetValue(key,out var cached))return cached;
        var loaded=await GetArtwork(item,"Logo",logoItemId,tag,960,PosterCacheRetention.Detail,currentSelection,token,priority);
        if(!currentSelection()||loaded is not {PixelWidth:>0,PixelHeight:>0})return null;
        if(!decodedLogos.ContainsKey(key)&&decodedLogos.Count>=14)decodedLogos.Remove(decodedLogos.Keys.First());
        return decodedLogos[key]=loaded;
    }

    Task<BitmapImage?> GetArtwork(EmbyItem item,string type,string tag,int width,PosterCacheRetention retention,
        Func<bool> currentSelection,CancellationToken token,PosterFetchPriority priority=PosterFetchPriority.Interactive) =>
        GetArtwork(item,type,item.Id,tag,width,retention,currentSelection,token,priority);

    async Task<BitmapImage?> GetArtwork(EmbyItem item,string type,string imageItemId,string tag,int width,PosterCacheRetention retention,
        Func<bool> currentSelection,CancellationToken token,PosterFetchPriority priority=PosterFetchPriority.Interactive)
    {
        try
        {
            return await AndroidCacheCards.Bitmap(page,item,type,width,token,imageItemId,tag,
                priority,retention,currentSelection,null);
        }
        catch(Exception error) when(error is IOException or HttpRequestException or EmbyApiException or System.Runtime.InteropServices.COMException or OperationCanceledException)
        {
            return null;
        }
    }

    void ArtworkReady(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, watched) && !artDelay.IsRunning) Reveal();
    }

    void Reveal()
    {
        if (!active) return;
        BitmapSource? source = selectedBackdrop;
        if (source is null &&
            watched?.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } poster &&
            ResumeArtwork.IsLandscape(poster.PixelWidth, poster.PixelHeight))
        {
            source = poster;
        }
        if (source is not { PixelWidth: > 0, PixelHeight: > 0 })
        {
            // Keep existing widescreen backdrop on screen instead of flashing
            // a vertical portrait poster with black pillarboxes.
            if (current.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 }) return;
            if (watched?.Source is not BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } fallback)
            {
                fade?.Stop();
                fade = null;
                current.Source = next.Source = null;
                next.Opacity = 0;
                return;
            }
            if (PickRandomLandscapeIndex(selected) >= 0) return;
            source = fallback;
        }
        if (ReferenceEquals(fade is null ? current.Source : next.Source, source)) return;
        CommitFade();
        if (ReferenceEquals(current.Source, source)) return;
        next.Source = source;
        next.Stretch = source.PixelWidth >= source.PixelHeight ? Stretch.UniformToFill : Stretch.Uniform;
        if (!Animations || current.Source is null) { Swap();return; }
        var transition = fade = new Storyboard();
        Animate(transition, next, nameof(UIElement.Opacity), 0, 1, 420);
        transition.Completed += (_, _) => { if (ReferenceEquals(fade, transition)) CommitFade(); };
        transition.Begin();
    }

    void CommitFade()
    {
        if (fade is null) return;
        var transition = fade;
        fade = null;
        transition.Stop();
        Swap();
    }

    void Swap()
    {
        art.Children.Remove(current);
        art.Children.Add(current);
        (current, next) = (next, current);
        current.Opacity = 1;
        next.Opacity = 0;
        next.Source = null;
    }

    void ResetArt()
    {
        artDelay.Stop();
        fade?.Stop();
        intro?.Stop();
        fade = intro = null;
        current.Source = next.Source = null;
        current.Opacity = 1;next.Opacity = 0;
    }

    static void Animate(Storyboard story, DependencyObject target, string property, double from, double to, double milliseconds)
    {
        var tween = new DoubleAnimation{ From = from, To = to, Duration = TimeSpan.FromMilliseconds(milliseconds),
            EasingFunction = new CubicEase{ EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(tween, target);
        Storyboard.SetTargetProperty(tween, property);
        story.Children.Add(tween);
    }
}

