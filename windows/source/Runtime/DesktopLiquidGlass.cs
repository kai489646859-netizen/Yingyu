// Unified WinUI 3 crystal glass button & surface renderer inspired by
// rdev/liquid-glass-react v1.1.1 (MIT) and Windows Fluent Reveal lighting.
//
// Clear body with optical backdrop sampling where available and specular
// edge feedback. Theme contrast is applied to the foreground.
// See LiquidGlass-LICENSE.txt.
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Yingyu.Update;

internal enum GlassButtonVariant
{
    Neutral,
    Primary,
    PrimaryLight,
    Floating,
    Selected,
    Toolbar,
    Player,
}

internal static class DesktopLiquidGlass
{
    static ControlTemplate? template;
    static readonly ConditionalWeakTable<Button, GlassState> Buttons = new();
    static readonly ConditionalWeakTable<Border, SurfaceOverlay> Surfaces = new();

    sealed class SurfaceOverlay
    {
        internal required Grid CompositionHost;
        internal required Border BaseHairline;
        internal required Border DynamicRim;
        internal Brush? DynamicRimBrush;
        internal bool Transparent;
        internal bool Dark;
        internal bool HighContrast;
        internal bool Hooked;
    }

    static readonly Lazy<UISettings?> UiSettings = new(() =>
    {
        try { return new UISettings(); }
        catch { return null; }
    });

    const string TemplateBody = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="Button">
          <Grid>
            <VisualStateManager.VisualStateGroups>
              <VisualStateGroup x:Name="CommonStates">
                <VisualState x:Name="Normal" />
                <VisualState x:Name="PointerOver">
                  <VisualState.Setters>
                    <Setter Target="GlassHoverGlow.Opacity" Value="1" />
                  </VisualState.Setters>
                </VisualState>
                <VisualState x:Name="Pressed">
                  <VisualState.Setters>
                    <Setter Target="GlassHoverGlow.Opacity" Value="1" />
                    <Setter Target="GlassRim.Opacity" Value="1" />
                  </VisualState.Setters>
                </VisualState>
                <VisualState x:Name="Disabled">
                  <VisualState.Setters>
                    <Setter Target="GlassContent.Opacity" Value="0.45" />
                  </VisualState.Setters>
                </VisualState>
              </VisualStateGroup>
            </VisualStateManager.VisualStateGroups>
            <Border x:Name="GlassBody"
                    Background="{TemplateBinding Background}"
                    CornerRadius="{TemplateBinding CornerRadius}" />
            <Grid x:Name="GlassCompositionHost"
                  IsHitTestVisible="False" />
            <Border x:Name="GlassHoverGlow"
                    CornerRadius="{TemplateBinding CornerRadius}"
                    Opacity="0"
                    IsHitTestVisible="False" />
            <Border x:Name="GlassInnerHairline"
                    BorderBrush="{TemplateBinding BorderBrush}"
                    BorderThickness="{TemplateBinding BorderThickness}"
                    CornerRadius="{TemplateBinding CornerRadius}"
                    IsHitTestVisible="False" />
            <Border x:Name="GlassRim"
                    BorderThickness="{TemplateBinding BorderThickness}"
                    CornerRadius="{TemplateBinding CornerRadius}"
                    Opacity="0"
                    IsHitTestVisible="False" />
            <ContentPresenter x:Name="GlassContent"
                              Content="{TemplateBinding Content}"
                              ContentTemplate="{TemplateBinding ContentTemplate}"
                              ContentTemplateSelector="{TemplateBinding ContentTemplateSelector}"
                              ContentTransitions="{TemplateBinding ContentTransitions}"
                              Padding="{TemplateBinding Padding}"
                              HorizontalContentAlignment="{TemplateBinding HorizontalContentAlignment}"
                              VerticalContentAlignment="{TemplateBinding VerticalContentAlignment}"
                              Foreground="{TemplateBinding Foreground}" />
          </Grid>
        </ControlTemplate>
        """;

    sealed class GlassState
    {
        internal Brush? DynamicRimBrush;
        internal Brush? DynamicGlowBrush;
        internal Brush? BaseHairline;
        internal DesktopThemePalette Palette;
        internal bool Dark;
        internal GlassButtonVariant Variant;
        internal bool HighContrast;
        internal bool Transparent;
        internal bool UseGpuBackdrop;
        internal bool PlayerStyle;
        internal bool SettingsControl;
        internal bool Hooked;
        internal bool Hovered;
        internal bool Pressed;
        internal double LastX = double.NaN;
        internal double LastY = double.NaN;
    }

    internal static bool IsHighContrast(DesktopThemePalette palette)
        => palette.Background == palette.Surface && palette.Accent == palette.Text;

    internal static bool TransparencyEnabled()
    {
        try { return UiSettings.Value?.AdvancedEffectsEnabled ?? true; }
        catch { return true; }
    }

    static Color Argb(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);

    /// <summary>
    /// Calm continuous rim brush for lightweight hover/press overlays that do not
    /// host a full pointer-tracking template.
    /// </summary>
    internal static Brush RimBrush(DesktopThemePalette palette, GlassButtonVariant variant)
        => AppRimBrush(palette, variant);

    /// <summary>
    /// Diagonal crystalline specular rim brush that gives liquid glass capsules
    /// and buttons unmistakable top-left & bottom-right optical refraction at rest.
    /// </summary>
    static RadialGradientBrush CreateDynamicRimBrush(bool dark, GlassButtonVariant variant)
    {
        bool forceDark = dark || variant == GlassButtonVariant.Player;
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.55,
            RadiusY = 0.65,
        };
        if (forceDark)
        {
            byte peak = variant is GlassButtonVariant.Primary or GlassButtonVariant.Selected ? (byte)155 : (byte)136;
            byte mid = variant is GlassButtonVariant.Primary or GlassButtonVariant.Selected ? (byte)54 : (byte)44;
            brush.GradientStops.Add(new() { Offset = 0.00, Color = Argb(peak, 255, 255, 255) });
            brush.GradientStops.Add(new() { Offset = 0.48, Color = Argb(mid, 255, 255, 255) });
            brush.GradientStops.Add(new() { Offset = 1.00, Color = Argb(0, 255, 255, 255) });
        }
        else
        {
            brush.GradientStops.Add(new() { Offset = 0.00, Color = Argb(118, 255, 255, 255) });
            brush.GradientStops.Add(new() { Offset = 0.42, Color = Argb(52, 15, 23, 42) });
            brush.GradientStops.Add(new() { Offset = 1.00, Color = Argb(0, 15, 23, 42) });
        }
        return brush;
    }

    static RadialGradientBrush CreateDynamicGlowBrush(bool dark)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.65,
            RadiusY = 0.75,
        };
        if (dark)
        {
            brush.GradientStops.Add(new() { Offset = 0.00, Color = Argb(26, 255, 255, 255) });
            brush.GradientStops.Add(new() { Offset = 0.62, Color = Argb(8, 255, 255, 255) });
            brush.GradientStops.Add(new() { Offset = 1.00, Color = Argb(0, 255, 255, 255) });
        }
        else
        {
            brush.GradientStops.Add(new() { Offset = 0.00, Color = Argb(22, 15, 23, 42) });
            brush.GradientStops.Add(new() { Offset = 0.62, Color = Argb(7, 15, 23, 42) });
            brush.GradientStops.Add(new() { Offset = 1.00, Color = Argb(0, 15, 23, 42) });
        }
        return brush;
    }

    static void UpdateDynamicSpot(
        RadialGradientBrush? rim,
        RadialGradientBrush? glow,
        double localX,
        double localY,
        double width,
        double height)
    {
        if (width <= 1 || height <= 1) return;
        double relX = Math.Clamp(localX / width, -0.15, 1.15);
        double relY = Math.Clamp(localY / height, -0.15, 1.15);
        var pt = new Point(relX, relY);

        if (rim != null)
        {
            rim.Center = pt;
            rim.GradientOrigin = pt;
            // Keep the rim light pool roughly circular in DIPs across circles,
            // wide capsules, vertical rails, and standard rounded buttons.
            rim.RadiusX = Math.Clamp(62.0 / width, 0.24, 0.88);
            rim.RadiusY = Math.Clamp(62.0 / height, 0.30, 0.96);
        }
        if (glow != null)
        {
            glow.Center = pt;
            glow.GradientOrigin = pt;
            glow.RadiusX = Math.Clamp(82.0 / width, 0.34, 0.98);
            glow.RadiusY = Math.Clamp(82.0 / height, 0.40, 1.05);
        }
    }

    static Brush AppRimBrush(DesktopThemePalette palette, GlassButtonVariant variant, bool? isDark = null)
    {
        if (IsHighContrast(palette)) return DesktopVisuals.Brush(palette.Text);
        bool dark = isDark ?? (palette.Background & 0x00FFFFFFu) < 0x00808080u;
        bool lens = variant == GlassButtonVariant.Selected;
        bool primary = variant is GlassButtonVariant.Primary or GlassButtonVariant.PrimaryLight;
        var rim = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        if (variant == GlassButtonVariant.Player)
        {
            rim.GradientStops.Add(new GradientStop { Offset = 0, Color = DesktopMaterial.Color(0x88FFFFFFu) });
            rim.GradientStops.Add(new GradientStop { Offset = .42, Color = DesktopMaterial.Color(0x4EFFFFFFu) });
            rim.GradientStops.Add(new GradientStop { Offset = 1, Color = DesktopMaterial.Color(0x74FFFFFFu) });
            return rim;
        }
        if (dark)
        {
            uint s0 = lens ? 0xE638BDF8u : primary ? 0x94FFFFFFu : 0x6CFFFFFFu;
            uint s1 = lens ? 0xB47DD3FCu : primary ? 0x66CBD5E1u : 0x4CCBD5E1u;
            uint s2 = lens ? 0xCC38BDF8u : primary ? 0x7CE2E8F0u : 0x5EE2E8F0u;
            uint s3 = lens ? 0xE07DD3FCu : primary ? 0x8CFFFFFFu : 0x66FFFFFFu;
            rim.GradientStops.Add(new GradientStop { Offset = 0, Color = DesktopMaterial.Color(s0) });
            rim.GradientStops.Add(new GradientStop { Offset = .36, Color = DesktopMaterial.Color(s1) });
            rim.GradientStops.Add(new GradientStop { Offset = .74, Color = DesktopMaterial.Color(s2) });
            rim.GradientStops.Add(new GradientStop { Offset = 1, Color = DesktopMaterial.Color(s3) });
        }
        else
        {
            uint s0 = lens ? 0xDC0284C7u : primary ? 0xCC1E293Bu : 0xA6475569u;
            uint s1 = lens ? 0xB80369A1u : primary ? 0xB4334155u : 0x8E64748Bu;
            uint s2 = lens ? 0xCC0284C7u : primary ? 0xC41E293Bu : 0xAA334155u;
            uint s3 = lens ? 0xD80369A1u : primary ? 0xCC0F172Au : 0x9C475569u;
            rim.GradientStops.Add(new GradientStop { Offset = 0, Color = DesktopMaterial.Color(s0) });
            rim.GradientStops.Add(new GradientStop { Offset = .36, Color = DesktopMaterial.Color(s1) });
            rim.GradientStops.Add(new GradientStop { Offset = .74, Color = DesktopMaterial.Color(s2) });
            rim.GradientStops.Add(new GradientStop { Offset = 1, Color = DesktopMaterial.Color(s3) });
        }
        return rim;
    }

    static Brush ButtonBodyBrush(DesktopThemePalette palette, GlassButtonVariant variant, bool dark, bool highContrast)
    {
        if (highContrast) return DesktopVisuals.Brush(palette.Surface);
        if (variant == GlassButtonVariant.Player) return DesktopVisuals.Brush(0x1A101622u);
        if (dark)
        {
            return variant switch
            {
                GlassButtonVariant.Selected => DesktopVisuals.Brush(0x2438BDF8u),
                GlassButtonVariant.Primary or GlassButtonVariant.PrimaryLight => DesktopVisuals.Brush(0x1EFFFFFFu),
                _ => DesktopVisuals.Brush(0x12FFFFFFu),
            };
        }
        return variant switch
        {
            GlassButtonVariant.Selected => DesktopVisuals.Brush(0x1C0284C7u),
            GlassButtonVariant.Primary or GlassButtonVariant.PrimaryLight => DesktopVisuals.Brush(0x160F172Au),
            _ => DesktopVisuals.Brush(0x0B0F172Au),
        };
    }

    internal static uint SelectedForeground(DesktopThemePalette palette, bool? lightBackdrop = null)
    {
        if (IsHighContrast(palette)) return palette.Text;
        bool light = lightBackdrop ?? (palette.Background & 0x00FFFFFFu) >= 0x00808080u;
        return light ? 0xFF0284C7u : 0xFF38BDF8u;
    }

    static uint ContrastInkColor(bool lightBackdrop) => lightBackdrop ? 0xFF17222Bu : 0xFFFAF9FCu;

    internal static Brush ContrastInk(bool lightBackdrop, Brush? existing = null)
    {
        uint ink = ContrastInkColor(lightBackdrop);
        return existing is SolidColorBrush solid && solid.Color == DesktopMaterial.Color(ink)
            ? existing : DesktopVisuals.Brush(ink);
    }

    internal static void SetButtonContrast(Button button, bool? lightBackdrop)
    {
        if (!Buttons.TryGetValue(button, out var state) || state.PlayerStyle) return;
        bool? light = state.HighContrast ? null : lightBackdrop;
        uint ink = state.Variant == GlassButtonVariant.Selected
            ? SelectedForeground(state.Palette, light)
            : light is { } value ? ContrastInkColor(value) : state.Palette.Text;
        if (button.Foreground is SolidColorBrush existing && existing.Color == DesktopMaterial.Color(ink)) return;
        var foreground = DesktopVisuals.Brush(ink);
        button.Foreground = foreground;
        button.Resources["ButtonForegroundPointerOver"] = foreground;
        button.Resources["ButtonForegroundPressed"] = foreground;
        if (button.Content is IconElement icon) icon.Foreground = foreground;
    }

    internal static void Apply(
        Button button,
        DesktopThemePalette palette,
        GlassButtonVariant variant,
        bool dark,
        bool allowTransparentBody = true,
        double? borderThickness = null,
        bool useGpuBackdrop = false,
        bool playerStyle = false,
        bool settingsControl = false)
    {
        bool highContrast = IsHighContrast(palette);
        bool transparent = allowTransparentBody && !highContrast && TransparencyEnabled();
        playerStyle |= variant == GlassButtonVariant.Player;
        var targetTemplate = template ??= (ControlTemplate)XamlReader.Load(TemplateBody);
        bool templateChanged = !ReferenceEquals(button.Template, targetTemplate);
        if (templateChanged)
        {
            button.Template = targetTemplate;
            if (button.IsLoaded) button.ApplyTemplate();
        }

        var state = Buttons.GetValue(button, _ => new GlassState());
        bool themeChanged = state.Dark != dark || state.Variant != variant || state.HighContrast != highContrast
            || state.PlayerStyle != playerStyle || state.DynamicRimBrush == null;
        state.Palette = palette;
        state.Dark = dark;
        state.Variant = variant;
        state.HighContrast = highContrast;
        state.Transparent = transparent;
        state.UseGpuBackdrop = !settingsControl && (useGpuBackdrop ||
            variant is GlassButtonVariant.Primary or GlassButtonVariant.PrimaryLight or GlassButtonVariant.Selected);
        state.PlayerStyle = playerStyle;
        state.SettingsControl = settingsControl;
        state.BaseHairline = highContrast
            ? DesktopVisuals.Brush(palette.Text)
            : settingsControl
                ? DesktopVisuals.Brush(dark ? 0x72FFFFFFu : 0xA8475569u)
                : AppRimBrush(palette, variant, dark);
        if (themeChanged)
        {
            state.DynamicRimBrush = highContrast ? null : playerStyle ? CreateDynamicRimBrush(true, variant)
                : DesktopVisuals.Brush(dark ? 0xDCFFFFFFu : variant == GlassButtonVariant.Selected ? 0xE60284C7u : 0xCC1E293Bu);
            state.DynamicGlowBrush = highContrast ? null : playerStyle
                ? CreateDynamicGlowBrush(true)
                : DesktopVisuals.Brush(dark ? 0x16FFFFFFu : 0x120F172Au);
        }

        button.Background = ButtonBodyBrush(palette, variant, dark, highContrast);
        button.BorderBrush = state.BaseHairline;
        button.BorderThickness = new Thickness(borderThickness ?? (highContrast ? 1.5 : 1.15));

        if (!state.Hooked)
        {
            state.Hooked = true;
            button.Loaded += (_, _) => PaintTemplateLayers(button, state);
            button.PointerEntered += (_, e) => OnButtonPointerEntered(button, state, e);
            button.PointerMoved += (_, e) => OnButtonPointerMoved(button, state, e);
            button.PointerExited += (_, _) => OnButtonPointerExited(button, state);
            button.PointerPressed += (_, e) => { state.Pressed = true; OnButtonPointerPressed(button, state, e); };
            button.PointerReleased += (_, _) => { state.Pressed = false; RestoreButtonHoverOrRest(button, state); };
            button.PointerCanceled += (_, _) => { state.Pressed = false; OnButtonPointerExited(button, state); };
            button.PointerCaptureLost += (_, _) => { state.Pressed = false; RestoreButtonHoverOrRest(button, state); };
        }
        PaintTemplateLayers(button, state);
        if (templateChanged && button.IsLoaded)
            button.DispatcherQueue?.TryEnqueue(() => PaintTemplateLayers(button, state));
    }

    static void OnButtonPointerEntered(Button button, GlassState state, PointerRoutedEventArgs e)
    {
        state.Hovered = true;
        if (state.HighContrast || !button.IsLoaded) return;
        UpdateButtonLight(button, state, e, force: true);
        SetButtonRimOpacity(button, state.Pressed ? 1.0 : 0.90);
    }

    static void OnButtonPointerMoved(Button button, GlassState state, PointerRoutedEventArgs e)
    {
        if (state.HighContrast || !button.IsLoaded) return;
        if (!state.Hovered)
        {
            state.Hovered = true;
            SetButtonRimOpacity(button, state.Pressed ? 1.0 : 0.90);
        }
        UpdateButtonLight(button, state, e, force: false);
    }

    static void OnButtonPointerPressed(Button button, GlassState state, PointerRoutedEventArgs e)
    {
        if (state.HighContrast || !button.IsLoaded) return;
        UpdateButtonLight(button, state, e, force: true);
        SetButtonRimOpacity(button, 1.0);
    }

    static void RestoreButtonHoverOrRest(Button button, GlassState state)
    {
        if (!state.HighContrast)
            SetButtonRimOpacity(button, state.Hovered ? 0.90 : 0.0);
    }

    static void OnButtonPointerExited(Button button, GlassState state)
    {
        state.Hovered = false;
        state.LastX = double.NaN;
        state.LastY = double.NaN;
        if (!state.HighContrast) SetButtonRimOpacity(button, 0.0);
    }

    static void UpdateButtonLight(Button button, GlassState state, PointerRoutedEventArgs e, bool force)
    {
        if (!state.PlayerStyle) return;
        var pos = e.GetCurrentPoint(button).Position;
        if (!force && !double.IsNaN(state.LastX)
            && Math.Abs(pos.X - state.LastX) < 0.75
            && Math.Abs(pos.Y - state.LastY) < 0.75)
            return;
        state.LastX = pos.X;
        state.LastY = pos.Y;
        UpdateDynamicSpot(state.DynamicRimBrush as RadialGradientBrush, state.DynamicGlowBrush as RadialGradientBrush,
            pos.X, pos.Y, button.ActualWidth, button.ActualHeight);
    }

    static void SetButtonRimOpacity(Button button, double opacity)
    {
        if (FindPart<Border>(button, "GlassRim") is { } rim)
            rim.Opacity = opacity;
    }

    static T? FindPart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && match.Name == name) return match;
            var nested = FindPart<T>(child, name);
            if (nested != null) return nested;
        }
        return null;
    }

    static void PaintTemplateLayers(Button button, GlassState state)
    {
        if (!button.IsLoaded) return;
        bool useGpuGlass = state.UseGpuBackdrop && state.Transparent && !state.HighContrast && state.Variant != GlassButtonVariant.Player;
        bool gpuAttached = false;
        if (FindPart<Grid>(button, "GlassCompositionHost") is { } compHost)
        {
            if (useGpuGlass)
            {
                double r = Math.Max(button.CornerRadius.TopLeft, button.CornerRadius.BottomRight);
                var kind = state.PlayerStyle ? WindowsLiquidGlassEngine.Backdrop.Standard : state.Variant switch
                {
                    GlassButtonVariant.Selected => WindowsLiquidGlassEngine.Backdrop.NavigationSelection,
                    GlassButtonVariant.Primary or GlassButtonVariant.PrimaryLight => WindowsLiquidGlassEngine.Backdrop.RaisedButton,
                    _ => WindowsLiquidGlassEngine.Backdrop.NavigationRail,
                };
                gpuAttached = WindowsLiquidGlassEngine.Attach(compHost, r, kind);
            }
            else
            {
                WindowsLiquidGlassEngine.Detach(compHost);
            }
        }
        foreach (var border in UiElements.Descendants(button).OfType<Border>())
        {
            switch (border.Name)
            {
                case "GlassBody":
                    border.Opacity = 1.0;
                    break;
                case "GlassHoverGlow":
                    border.Background = state.DynamicGlowBrush;
                    break;
                case "GlassInnerHairline":
                    break;
                case "GlassRim":
                    if (!state.HighContrast)
                        border.BorderBrush = state.DynamicRimBrush;
                    border.Opacity = state.HighContrast ? 1.0 : (state.Pressed ? 1.0 : state.Hovered ? 0.90 : 0.0);
                    break;
            }
        }
    }

    /// <summary>
    /// Applies the unified single-pass GPU frosted glass surface with a calm
    /// continuous 1px edge and dynamic cursor-following specular rim.
    /// </summary>
    internal static void ApplySurface(Border surface, DesktopThemePalette palette, bool dark, bool selected = false)
    {
        bool highContrast = IsHighContrast(palette);
        bool transparent = !highContrast && TransparencyEnabled();
        var variant = selected ? GlassButtonVariant.Selected : GlassButtonVariant.Floating;
        surface.BorderBrush = null;
        surface.BorderThickness = new Thickness(0);

        if (!Surfaces.TryGetValue(surface, out var overlay))
        {
            overlay = new SurfaceOverlay
            {
                CompositionHost = new Grid { IsHitTestVisible = false },
                BaseHairline = new Border { IsHitTestVisible = false, BorderThickness = new Thickness(1.1) },
                DynamicRim = new Border { IsHitTestVisible = false, BorderThickness = new Thickness(1.25), Opacity = 0 },
                Dark = !dark,
            };
            var child = surface.Child;
            surface.Child = null;
            // Keep the material independent of any columns, rows or clipping in the content.
            var host = new Grid();
            host.Children.Add(overlay.CompositionHost);
            if (child != null) host.Children.Add(child);
            host.Children.Add(overlay.BaseHairline);
            host.Children.Add(overlay.DynamicRim);
            surface.Child = host;
            Surfaces.Add(surface, overlay);
        }

        if (!overlay.Hooked)
        {
            overlay.Hooked = true;
            surface.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
            {
                if (overlay.HighContrast || overlay.BaseHairline.Visibility != Visibility.Visible) return;
                overlay.DynamicRim.Opacity = 0.90;
            }), handledEventsToo: true);
            surface.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
            {
                overlay.DynamicRim.Opacity = overlay.HighContrast ? 1.0 : 0.0;
            }), handledEventsToo: true);
        }

        bool themeChanged = overlay.Dark != dark || overlay.HighContrast != highContrast || overlay.DynamicRimBrush == null;
        overlay.Dark = dark;
        overlay.HighContrast = highContrast;
        overlay.Transparent = transparent;
        if (themeChanged)
        {
            overlay.DynamicRimBrush = highContrast ? null : DesktopVisuals.Brush(dark ? 0xD2FFFFFFu : 0xB8334155u);
        }

        double r = Math.Max(surface.CornerRadius.TopLeft, surface.CornerRadius.BottomRight);
        var kind = selected ? WindowsLiquidGlassEngine.Backdrop.NavigationSelection : WindowsLiquidGlassEngine.Backdrop.NavigationRail;
        bool gpuAttached = transparent && WindowsLiquidGlassEngine.Attach(overlay.CompositionHost, r, kind);
        if (!gpuAttached) WindowsLiquidGlassEngine.Detach(overlay.CompositionHost);
        surface.Background = highContrast
            ? DesktopVisuals.Brush(palette.Surface)
            : DesktopVisuals.Brush(dark ? 0x16FFFFFFu : (selected ? 0x240284C7u : 0xD8FFFFFFu));


        overlay.BaseHairline.Visibility = Visibility.Visible;
        overlay.BaseHairline.CornerRadius = surface.CornerRadius;
        overlay.BaseHairline.BorderBrush = AppRimBrush(palette, variant, dark);

        overlay.DynamicRim.Visibility = Visibility.Visible;
        overlay.DynamicRim.CornerRadius = surface.CornerRadius;
        overlay.DynamicRim.BorderBrush = highContrast ? DesktopVisuals.Brush(palette.Text) : (Brush?)overlay.DynamicRimBrush;
        overlay.DynamicRim.BorderThickness = new Thickness(highContrast ? 1.5 : 1.25);
        if (highContrast) overlay.DynamicRim.Opacity = 1.0;
    }

    internal static void ApplyNavigationGlass(Border surface, Grid backdrop, DesktopThemePalette palette, bool dark,
        bool transparent, bool selected = false)
    {
        bool highContrast = IsHighContrast(palette);
        var kind = selected ? WindowsLiquidGlassEngine.Backdrop.NavigationSelection : WindowsLiquidGlassEngine.Backdrop.NavigationRail;
        var variant = selected ? GlassButtonVariant.Selected : GlassButtonVariant.Floating;
        bool gpuAttached = transparent && !highContrast && WindowsLiquidGlassEngine.Attach(backdrop, surface.CornerRadius.TopLeft, kind);
        if (!gpuAttached) WindowsLiquidGlassEngine.Detach(backdrop);
        surface.Background = highContrast
            ? DesktopVisuals.Brush(palette.Surface)
            : DesktopVisuals.Brush(dark ? (selected ? 0x2238BDF8u : 0x16141A24u) : (selected ? 0x260284C7u : 0xD8FFFFFFu));
        surface.BorderBrush = AppRimBrush(palette, variant, dark);
    }

}
