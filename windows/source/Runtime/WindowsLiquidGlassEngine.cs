// High-performance GPU DirectComposition + Win2D crystal glass engine for WinUI 3.
//
// Uses a single hardware-accelerated Backdrop -> GaussianBlur ->
// rounded clip per glass host (reducing DWM backdrop passes by 75% compared
// to 4-layer lens/prism stacks) and reuses a shared CompositorBackdropBrush per
// Compositor so scrolling, poster hover, and clicking remain smooth and snappy
// while keeping the exact crisp, luminous liquid-glass look.
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Graphics.Effects;

namespace Yingyu.Update;

internal static class WindowsLiquidGlassEngine
{
    static readonly ConditionalWeakTable<Compositor, CompositorResources> Resources = new();
    static readonly ConditionalWeakTable<FrameworkElement, AttachedVisual> Attached = new();
    static readonly Lazy<Win2dTypes?> Win2d = new(LoadWin2dTypes);

    internal enum Backdrop { Standard, NavigationRail, RaisedButton, NavigationSelection }

    internal static string ActiveMode { get; private set; } = "Uninitialized";

    sealed class Win2dTypes
    {
        internal required Type GaussianBlur;
        internal required Type BorderModeEnum;
    }

    sealed class CompositorResources
    {
        internal CompositionEffectFactory? BaseFactory;
        internal CompositionBackdropBrush? SharedBackdrop;
        internal readonly Dictionary<Backdrop, CompositionEffectFactory?> NavigationFactories = new();
        internal bool Failed;
    }

    sealed class AttachedVisual
    {
        internal ContainerVisual? Root;
        internal SpriteVisual? BaseVisual;
        internal CompositionRoundedRectangleGeometry? ClipGeometry;
        internal CompositionGeometricClip? Clip;
        internal CompositionEffectBrush? BaseBrush;
        internal Backdrop Kind;
        internal double Radius;
        internal bool Active;
        internal bool Hooked;
    }

    static Win2dTypes? LoadWin2dTypes()
    {
        try
        {
            Assembly? asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "Microsoft.Graphics.Canvas.Interop", StringComparison.OrdinalIgnoreCase));
            asm ??= Assembly.Load("Microsoft.Graphics.Canvas.Interop");
            if (asm == null) return null;

            Type? req(string fullName) => asm.GetType(fullName, throwOnError: false);
            var blur = req("Microsoft.Graphics.Canvas.Effects.GaussianBlurEffect");
            var borderMode = req("Microsoft.Graphics.Canvas.Effects.EffectBorderMode");

            if (blur == null || borderMode == null)
                return null;

            return new Win2dTypes
            {
                GaussianBlur = blur,
                BorderModeEnum = borderMode,
            };
        }
        catch
        {
            return null;
        }
    }

    static void SetProp(object target, string name, object? value)
    {
        target.GetType().GetProperty(name)?.SetValue(target, value);
    }

    static IGraphicsEffect BuildGlassGraph(Win2dTypes w, Backdrop kind)
    {
        float blurAmount = kind switch
        {
            Backdrop.NavigationRail => 10f,
            Backdrop.NavigationSelection => 6f,
            Backdrop.RaisedButton => 8f,
            _ => 7f,
        };
        var blur = Activator.CreateInstance(w.GaussianBlur)!;
        SetProp(blur, "Source", new CompositionEffectSourceParameter("Backdrop"));
        SetProp(blur, "BlurAmount", blurAmount);
        SetProp(blur, "BorderMode", Enum.Parse(w.BorderModeEnum, "Hard"));
        return (IGraphicsEffect)blur;
    }

    static void RecordMode(string mode)
    {
        ActiveMode = mode;
        try
        {
            var path = Environment.GetEnvironmentVariable("YINGYU_GLASS_DIAG");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, mode);
        }
        catch { }
    }

    static CompositorResources GetResources(Compositor compositor)
    {
        return Resources.GetValue(compositor, c =>
        {
            var res = new CompositorResources();
            var w = Win2d.Value;
            if (w == null)
            {
                res.Failed = true;
                RecordMode("AcrylicFallback(NoWin2D)");
                return res;
            }

            try
            {
                res.SharedBackdrop = c.CreateBackdropBrush();
                res.BaseFactory = c.CreateEffectFactory(BuildGlassGraph(w, Backdrop.Standard));
                using var probe = res.BaseFactory.CreateBrush();
                probe.SetSourceParameter("Backdrop", res.SharedBackdrop);
                RecordMode("Win2D.SinglePassGPU(Base=True)");
            }
            catch (Exception ex)
            {
                res.Failed = true;
                RecordMode("AcrylicFallback(" + ex.GetType().Name + ": " + ex.Message + ")");
            }
            return res;
        });
    }

    static CompositionEffectFactory? GetFactory(Compositor compositor, CompositorResources resources, Backdrop kind)
    {
        if (kind == Backdrop.Standard) return resources.BaseFactory;
        if (resources.NavigationFactories.TryGetValue(kind, out var cached)) return cached;

        CompositionEffectFactory? factory = null;
        try
        {
            if (Win2d.Value is { } types)
            {
                var graph = BuildGlassGraph(types, kind);
                factory = compositor.CreateEffectFactory(graph);
            }
        }
        catch { }
        resources.NavigationFactories.Add(kind, factory);
        return factory;
    }

    internal static bool Attach(FrameworkElement host, double cornerRadius, Backdrop kind = Backdrop.Standard)
    {
        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(host);
            var compositor = hostVisual.Compositor;
            var res = GetResources(compositor);
            if (res.Failed || res.SharedBackdrop == null || GetFactory(compositor, res, kind) is not { } factory)
            {
                Detach(host);
                return false;
            }

            if (!Attached.TryGetValue(host, out var state))
            {
                state = new AttachedVisual
                {
                    Radius = cornerRadius,
                };
                Attached.Add(host, state);
            }

            state.Active = true;
            state.Radius = cornerRadius;

            if (!state.Hooked)
            {
                state.Hooked = true;
                host.SizeChanged += (_, _) => SyncVisualSize(host, state);
                host.Unloaded += (_, _) => ReleaseVisual(host, state);
                host.Loaded += (_, _) =>
                {
                    if (state.Active && state.Root == null)
                        Attach(host, state.Radius, state.Kind);
                };
            }

            if (state.Root == null)
            {
                var root = compositor.CreateContainerVisual();
                var geo = compositor.CreateRoundedRectangleGeometry();
                var clip = compositor.CreateGeometricClip(geo);
                root.Clip = clip;

                var baseVisual = compositor.CreateSpriteVisual();
                root.Children.InsertAtBottom(baseVisual);

                ElementCompositionPreview.SetElementChildVisual(host, root);
                state.Root = root;
                state.BaseVisual = baseVisual;
                state.ClipGeometry = geo;
                state.Clip = clip;
                state.BaseBrush = null;
            }

            if (state.Kind != kind || state.BaseBrush == null)
            {
                var baseBrush = factory.CreateBrush();
                baseBrush.SetSourceParameter("Backdrop", res.SharedBackdrop);
                state.BaseVisual!.Brush = baseBrush;
                state.BaseBrush?.Dispose();
                state.BaseBrush = baseBrush;
                state.Kind = kind;
            }

            SyncVisualSize(host, state);
            return true;
        }
        catch
        {
            Detach(host);
            return false;
        }
    }

    internal static void Detach(FrameworkElement host)
    {
        if (Attached.TryGetValue(host, out var state))
        {
            state.Active = false;
            ReleaseVisual(host, state);
        }
    }

    static void ReleaseVisual(FrameworkElement host, AttachedVisual state)
    {
        if (state.Root == null && state.BaseBrush == null) return;
        try
        {
            ElementCompositionPreview.SetElementChildVisual(host, null);
            state.BaseBrush?.Dispose();
            state.BaseVisual?.Dispose();
            state.Root?.Dispose();
            state.Clip?.Dispose();
            state.ClipGeometry?.Dispose();
        }
        catch { }
        finally
        {
            state.BaseBrush = null;
            state.BaseVisual = null;
            state.Root = null;
            state.Clip = null;
            state.ClipGeometry = null;
        }
    }

    static void SyncVisualSize(FrameworkElement host, AttachedVisual state)
    {
        if (state.Root == null || state.BaseVisual == null || state.ClipGeometry == null) return;
        float w = (float)Math.Max(0, host.ActualWidth);
        float h = (float)Math.Max(0, host.ActualHeight);
        if (w <= 0.5f || h <= 0.5f) return;
        float r = (float)Math.Clamp(state.Radius, 0, Math.Min(w, h) * 0.5f);
        var size = new Vector2(w, h);
        state.Root.Size = size;
        state.BaseVisual.Size = size;
        state.ClipGeometry.Size = size;
        state.ClipGeometry.CornerRadius = new Vector2(r, r);
    }
}
