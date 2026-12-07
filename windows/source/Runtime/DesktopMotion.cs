using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace Yingyu.Update;

// Native WinUI 3 Composition spring, directional shared-axis, Z-depth, and
// origin-anchored radial reveal/collapse motion engine.
// Every animation executes on the hardware GPU compositor thread, honors
// ReducedMotion, supports instant 0ms interruptibility via generation guards,
// and keeps forward/reverse transitions strictly symmetric.
internal static class DesktopMotion
{
    sealed class MotionState
    {
        internal int Generation;
        internal float LastY = float.NaN;
    }

    static readonly ConditionalWeakTable<UIElement, MotionState> States = new();

    static MotionState StateOf(UIElement element) => States.GetOrCreateValue(element);

    internal static bool AllowMotion(UIElement element)
        => !DesktopTheme.Options.ReducedMotion && element is FrameworkElement { IsLoaded: true };

    internal static void SpringSlideY(UIElement target, float targetY, bool animate)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        var state = StateOf(target);
        state.Generation++;

        if (!animate || !AllowMotion(target))
        {
            visual.StopAnimation("Translation.Y");
            visual.Properties.InsertVector3("Translation", new Vector3(0f, targetY, 0f));
            state.LastY = targetY;
            return;
        }

        var compositor = visual.Compositor;
        var spring = compositor.CreateSpringScalarAnimation();
        spring.FinalValue = targetY;
        spring.DampingRatio = 0.84f;
        spring.Period = TimeSpan.FromMilliseconds(46);
        visual.StartAnimation("Translation.Y", spring);
        state.LastY = targetY;
    }

    internal static void FadeTo(UIElement target, float targetOpacity, int durationMs = 160, bool animate = true)
    {
        var visual = ElementCompositionPreview.GetElementVisual(target);
        if (!animate || !AllowMotion(target))
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = targetOpacity;
            return;
        }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(1.0f, targetOpacity, ease);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        visual.StartAnimation("Opacity", anim);
    }

    internal static void EnterOverlay(UIElement target, float fromOffsetY = -10f, float fromScale = 0.98f)
    {
        var state = StateOf(target);
        state.Generation++;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        if (!AllowMotion(target))
        {
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            return;
        }

        if (target is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.15), 0f);

        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));

        var springY = compositor.CreateSpringScalarAnimation();
        springY.InitialValue = fromOffsetY;
        springY.FinalValue = 0f;
        springY.DampingRatio = 0.86f;
        springY.Period = TimeSpan.FromMilliseconds(44);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0.0f, new Vector3(fromScale, fromScale, 1f));
        scale.InsertKeyFrame(1.0f, Vector3.One, ease);
        scale.Duration = TimeSpan.FromMilliseconds(180);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0.0f, 0f);
        fade.InsertKeyFrame(1.0f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(150);

        visual.StartAnimation("Translation.Y", springY);
        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Opacity", fade);
    }

    internal static void ExitOverlay(UIElement target, Action onCompleted, float toOffsetY = -8f, float toScale = 0.98f)
    {
        var state = StateOf(target);
        int gen = ++state.Generation;
        if (!AllowMotion(target))
        {
            onCompleted();
            return;
        }

        target.IsHitTestVisible = false;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(1.0f, toOffsetY, ease);
        slide.Duration = TimeSpan.FromMilliseconds(140);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(1.0f, new Vector3(toScale, toScale, 1f), ease);
        scale.Duration = TimeSpan.FromMilliseconds(140);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1.0f, 0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(130);

        visual.StartAnimation("Translation.Y", slide);
        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Opacity", fade);
        batch.End();

        batch.Completed += (_, _) =>
        {
            target.IsHitTestVisible = true;
            if (state.Generation != gen) return;
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            onCompleted();
        };
    }

    // Material Shared-Axis vertical directional slide (positive fromOffsetY = enter from bottom;
    // negative fromOffsetY = enter from top). Runs immediately at 0ms on GPU compositor.
    internal static void TransitionView(UIElement target, float fromOffsetY = 24f, int durationMs = 360)
    {
        var state = StateOf(target);
        state.Generation++;
        target.IsHitTestVisible = true;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        visual.Clip = null;
        if (!AllowMotion(target))
        {
            visual.StopAnimation("Translation.X");
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            return;
        }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 0.88f), new Vector2(0.28f, 1.0f));

        visual.StopAnimation("Translation.X");
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;

        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0.0f, fromOffsetY);
        slide.InsertKeyFrame(1.0f, 0f, ease);
        slide.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0.0f, Math.Abs(fromOffsetY) >= 24f ? 0.08f : 0.45f);
        fade.InsertKeyFrame(1.0f, 1.0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(Math.Max(200, durationMs - 40));

        visual.StartAnimation("Translation.Y", slide);
        visual.StartAnimation("Opacity", fade);
    }

    // Horizontal directional slide for sibling tabs (e.g. Cache page tabs).
    internal static void SlideHorizontal(UIElement target, float fromOffsetX, int durationMs = 300)
    {
        var state = StateOf(target);
        state.Generation++;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        if (!AllowMotion(target))
        {
            visual.StopAnimation("Translation.X");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
            return;
        }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 0.88f), new Vector2(0.28f, 1.0f));

        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0.0f, fromOffsetX);
        slide.InsertKeyFrame(1.0f, 0f, ease);
        slide.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0.0f, 0.12f);
        fade.InsertKeyFrame(1.0f, 1.0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(Math.Max(180, durationMs - 40));

        visual.StartAnimation("Translation.X", slide);
        visual.StartAnimation("Opacity", fade);
    }

    // Origin-anchored radial fan reveal (e.g. Settings expanding from bottom-left gear button).
    internal static void RadialFanEnter(FrameworkElement target, Point origin, int durationMs = 480)
    {
        var state = StateOf(target);
        int gen = ++state.Generation;
        target.IsHitTestVisible = true;
        if (target.Clip != null) target.Clip = null;
        var visual = ElementCompositionPreview.GetElementVisual(target);

        if (!AllowMotion(target))
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Clip = null;
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            return;
        }

        double width = target.ActualWidth > 1 ? target.ActualWidth : (target.XamlRoot?.Size.Width ?? 1280);
        double height = target.ActualHeight > 1 ? target.ActualHeight : (target.XamlRoot?.Size.Height ?? 760);
        float ox = (float)Math.Clamp(origin.X, 0, width);
        float oy = (float)Math.Clamp(origin.Y, 0, height);
        float maxR = MaxCornerDistance(ox, oy, (float)width, (float)height) + 18f;

        var compositor = visual.Compositor;
        var ellipse = compositor.CreateEllipseGeometry();
        ellipse.Center = new Vector2(ox, oy);
        ellipse.Radius = new Vector2(16f, 16f);
        var clip = compositor.CreateGeometricClip(ellipse);
        visual.Clip = clip;
        visual.CenterPoint = new Vector3(ox, oy, 0f);

        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.28f, 0.06f), new Vector2(0.18f, 1.0f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
        radiusAnim.InsertKeyFrame(0.0f, new Vector2(16f, 16f));
        radiusAnim.InsertKeyFrame(1.0f, new Vector2(maxR, maxR), ease);
        radiusAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0.0f, new Vector3(0.975f, 0.975f, 1f));
        scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);
        scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.InsertKeyFrame(0.0f, 0.35f);
        fadeAnim.InsertKeyFrame(1.0f, 1.0f, ease);
        fadeAnim.Duration = TimeSpan.FromMilliseconds(Math.Min(260, durationMs));

        ellipse.StartAnimation("Radius", radiusAnim);
        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Opacity", fadeAnim);
        batch.End();

        batch.Completed += (_, _) =>
        {
            if (state.Generation != gen) return;
            visual.Clip = null;
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
        };
    }

    // Symmetric reverse radial fan collapse back into the origin button.
    // Disables hit-testing immediately at 0ms so the user can interact with the underlying page without waiting.
    internal static void RadialFanExit(FrameworkElement target, Point origin, Action onCompleted, int durationMs = 380)
    {
        var state = StateOf(target);
        int gen = ++state.Generation;

        if (!AllowMotion(target) || target.Visibility != Visibility.Visible)
        {
            var v = ElementCompositionPreview.GetElementVisual(target);
            v.Clip = null;
            v.Scale = Vector3.One;
            v.Opacity = 1f;
            target.IsHitTestVisible = true;
            onCompleted();
            return;
        }

        target.IsHitTestVisible = false;
        if (target.Clip != null) target.Clip = null;
        var visual = ElementCompositionPreview.GetElementVisual(target);
        double width = target.ActualWidth > 1 ? target.ActualWidth : (target.XamlRoot?.Size.Width ?? 1280);
        double height = target.ActualHeight > 1 ? target.ActualHeight : (target.XamlRoot?.Size.Height ?? 760);
        float ox = (float)Math.Clamp(origin.X, 0, width);
        float oy = (float)Math.Clamp(origin.Y, 0, height);
        float maxR = MaxCornerDistance(ox, oy, (float)width, (float)height) + 12f;

        var compositor = visual.Compositor;
        var ellipse = compositor.CreateEllipseGeometry();
        ellipse.Center = new Vector2(ox, oy);
        ellipse.Radius = new Vector2(maxR, maxR);
        visual.Clip = compositor.CreateGeometricClip(ellipse);
        visual.CenterPoint = new Vector3(ox, oy, 0f);

        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.34f, 0.0f), new Vector2(0.18f, 1.0f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
        radiusAnim.InsertKeyFrame(0.0f, new Vector2(maxR, maxR));
        radiusAnim.InsertKeyFrame(1.0f, new Vector2(14f, 14f), ease);
        radiusAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0.0f, Vector3.One);
        scaleAnim.InsertKeyFrame(1.0f, new Vector3(0.975f, 0.975f, 1f), ease);
        scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.InsertKeyFrame(0.0f, 1.0f);
        fadeAnim.InsertKeyFrame(0.75f, 0.85f);
        fadeAnim.InsertKeyFrame(1.0f, 0.0f, ease);
        fadeAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        ellipse.StartAnimation("Radius", radiusAnim);
        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Opacity", fadeAnim);
        batch.End();

        batch.Completed += (_, _) =>
        {
            if (state.Generation != gen) return;
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Clip = null;
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            target.IsHitTestVisible = true;
            onCompleted();
        };
    }

    // Z-axis depth zoom enter for DetailView / CollectionView (macOS/Apple TV feel).
    internal static void ZoomDepthEnter(FrameworkElement target, FrameworkElement? backdrop = null, int durationMs = 340)
    {
        var state = StateOf(target);
        state.Generation++;
        target.IsHitTestVisible = true;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        visual.Clip = null;

        if (!AllowMotion(target))
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation.Y");
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        double w = target.ActualWidth > 1 ? target.ActualWidth : (target.XamlRoot?.Size.Width ?? 1280);
        double h = target.ActualHeight > 1 ? target.ActualHeight : (target.XamlRoot?.Size.Height ?? 760);
        visual.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.35), 0f);

        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.24f, 0.86f), new Vector2(0.28f, 1.0f));

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0.0f, new Vector3(0.93f, 0.93f, 1f));
        scale.InsertKeyFrame(1.0f, Vector3.One, ease);
        scale.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0.0f, 0.0f);
        fade.InsertKeyFrame(1.0f, 1.0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(Math.Max(200, durationMs - 40));

        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0.0f, 22f);
        slide.InsertKeyFrame(1.0f, 0f, ease);
        slide.Duration = TimeSpan.FromMilliseconds(durationMs);

        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation.Y", slide);

        if (backdrop is { IsLoaded: true })
        {
            var bgVisual = ElementCompositionPreview.GetElementVisual(backdrop);
            bgVisual.CenterPoint = new Vector3((float)(backdrop.ActualWidth * 0.5), (float)(backdrop.ActualHeight * 0.4), 0f);
            var bgScale = compositor.CreateVector3KeyFrameAnimation();
            bgScale.InsertKeyFrame(1.0f, new Vector3(0.98f, 0.98f, 1f), ease);
            bgScale.Duration = TimeSpan.FromMilliseconds(durationMs);
            bgVisual.StartAnimation("Scale", bgScale);
        }
    }

    // Symmetric Z-axis depth zoom exit (instant 0ms click-through).
    internal static void ZoomDepthExit(FrameworkElement target, FrameworkElement? backdrop, Action onCompleted, int durationMs = 270)
    {
        var state = StateOf(target);
        int gen = ++state.Generation;

        void RestoreBackdrop()
        {
            if (backdrop is not { IsLoaded: true }) return;
            var bgVisual = ElementCompositionPreview.GetElementVisual(backdrop);
            if (!AllowMotion(backdrop))
            {
                bgVisual.StopAnimation("Scale");
                bgVisual.Scale = Vector3.One;
                return;
            }
            var c = bgVisual.Compositor;
            var e = c.CreateCubicBezierEasingFunction(new Vector2(0.24f, 0.86f), new Vector2(0.28f, 1.0f));
            var s = c.CreateVector3KeyFrameAnimation();
            s.InsertKeyFrame(1.0f, Vector3.One, e);
            s.Duration = TimeSpan.FromMilliseconds(durationMs + 50);
            bgVisual.StartAnimation("Scale", s);
        }

        if (!AllowMotion(target) || target.Visibility != Visibility.Visible)
        {
            RestoreBackdrop();
            target.IsHitTestVisible = true;
            onCompleted();
            return;
        }

        target.IsHitTestVisible = false;
        RestoreBackdrop();

        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        double w = target.ActualWidth > 1 ? target.ActualWidth : (target.XamlRoot?.Size.Width ?? 1280);
        double h = target.ActualHeight > 1 ? target.ActualHeight : (target.XamlRoot?.Size.Height ?? 760);
        visual.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.35), 0f);

        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.36f, 0.0f), new Vector2(0.20f, 1.0f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(1.0f, new Vector3(0.94f, 0.94f, 1f), ease);
        scale.Duration = TimeSpan.FromMilliseconds(durationMs);

        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(1.0f, 18f, ease);
        slide.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1.0f, 0.0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(Math.Max(180, durationMs - 30));

        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Translation.Y", slide);
        visual.StartAnimation("Opacity", fade);
        batch.End();

        batch.Completed += (_, _) =>
        {
            if (state.Generation != gen) return;
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            target.IsHitTestVisible = true;
            onCompleted();
        };
    }

    // Smooth 360° GPU rotation for Refresh action button.
    internal static void SpinOnce(FrameworkElement target, int durationMs = 720)
    {
        if (!AllowMotion(target)) return;
        var visual = ElementCompositionPreview.GetElementVisual(target);
        float cx = (float)(target.ActualWidth > 0 ? target.ActualWidth * 0.5 : 12);
        float cy = (float)(target.ActualHeight > 0 ? target.ActualHeight * 0.5 : 12);
        visual.CenterPoint = new Vector3(cx, cy, 0f);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.28f, 0.10f), new Vector2(0.20f, 1.0f));
        var spin = compositor.CreateScalarKeyFrameAnimation();
        spin.InsertKeyFrame(0.0f, 0f);
        spin.InsertKeyFrame(1.0f, 360f, ease);
        spin.Duration = TimeSpan.FromMilliseconds(durationMs);
        visual.StartAnimation("RotationAngleInDegrees", spin);
    }

    // Bounded staggered entrance for freshly rolled cards (caps at maxItems for zero stutter).
    internal static void StaggerFadeUp(IEnumerable<UIElement> items, float fromOffsetY = 22f, int stepMs = 38, int maxItems = 8)
    {
        int i = 0;
        foreach (var item in items)
        {
            if (i >= maxItems) break;
            if (!AllowMotion(item)) continue;
            ElementCompositionPreview.SetIsTranslationEnabled(item, true);
            var visual = ElementCompositionPreview.GetElementVisual(item);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 0.88f), new Vector2(0.28f, 1.0f));
            var delay = TimeSpan.FromMilliseconds(i * stepMs);

            var slide = compositor.CreateScalarKeyFrameAnimation();
            slide.InsertKeyFrame(0.0f, fromOffsetY);
            slide.InsertKeyFrame(1.0f, 0f, ease);
            slide.DelayTime = delay;
            slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            slide.Duration = TimeSpan.FromMilliseconds(300);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0.0f, 0f);
            fade.InsertKeyFrame(1.0f, 1f, ease);
            fade.DelayTime = delay;
            fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            fade.Duration = TimeSpan.FromMilliseconds(250);

            visual.StartAnimation("Translation.Y", slide);
            visual.StartAnimation("Opacity", fade);
            i++;
        }
    }

    internal static float MaxCornerDistance(float ox, float oy, float width, float height)
    {
        static float Dist(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);
        float d1 = Dist(ox, oy);
        float d2 = Dist(width - ox, oy);
        float d3 = Dist(ox, height - oy);
        float d4 = Dist(width - ox, height - oy);
        return MathF.Max(MathF.Max(d1, d2), MathF.Max(d3, d4));
    }
}
