using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Yingyu.Update;

// Hardware GPU circular theme transition (Scheme A):
// - Dark -> Light: new light UI expands smoothly as a circle from screen center outward.
// - Light -> Dark: old light UI shrinks smoothly as a circle toward screen center while
//   the new dark UI closes in from all four sides.
// All overlay layers are IsHitTestVisible=false so clicks pass straight through at 0ms.
internal static class ThemeTransition
{
    const int CircleDurationMs = 620;
    const int FadeDurationMs = 340;

    static int _deferChromeCount;
    internal static bool DeferWindowChrome => _deferChromeCount > 0;

    sealed class State
    {
        internal int Epoch;
        internal Image? OverlayImage;
        internal readonly List<FrameworkElement> ClippedTargets = new();
        internal Action? PendingChromeSync;
        internal bool ChromeDeferred;
    }

    static readonly ConditionalWeakTable<FrameworkElement, State> States = new();

    static void ReleaseChromeDefer(State state)
    {
        if (!state.ChromeDeferred) return;
        state.ChromeDeferred = false;
        if (_deferChromeCount > 0) _deferChromeCount--;
    }

    static void FlushPendingChrome(State state)
    {
        ReleaseChromeDefer(state);
        if (state.PendingChromeSync is not { } sync) return;
        state.PendingChromeSync = null;
        try { sync(); } catch { }
    }

    static void Cleanup(State state)
    {
        if (state.ClippedTargets.Count > 0)
        {
            foreach (var clipped in state.ClippedTargets)
            {
                try { ElementCompositionPreview.GetElementVisual(clipped).Clip = null; } catch { }
            }
            state.ClippedTargets.Clear();
        }
        if (state.OverlayImage is { } img)
        {
            try { ElementCompositionPreview.GetElementVisual(img).Clip = null; } catch { }
            img.Source = null;
            if (img.Parent is Panel parent) parent.Children.Remove(img);
            state.OverlayImage = null;
        }
        FlushPendingChrome(state);
    }

    internal static void Immediate(FrameworkElement page, Action apply)
    {
        var state = States.GetValue(page, _ => new());
        ++state.Epoch;
        Cleanup(state);
        apply();
    }

    static Task YieldUiFrame(Microsoft.UI.Dispatching.DispatcherQueue queue, Microsoft.UI.Dispatching.DispatcherQueuePriority priority)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(priority, () => tcs.TrySetResult()))
            tcs.TrySetResult();
        return tcs.Task;
    }

    static FrameworkElement? FindDirectChild(Grid root, FrameworkElement page)
    {
        DependencyObject? cur = page;
        while (cur != null)
        {
            var parent = VisualTreeHelper.GetParent(cur);
            if (ReferenceEquals(parent, root)) return cur as FrameworkElement;
            cur = parent;
        }
        return null;
    }

    internal static async void Change(
        FrameworkElement page,
        Action apply,
        bool animationsEnabled = true,
        bool settleWindowLayout = false,
        bool? toLight = null,
        Action? syncWindowChrome = null)
    {
        var state = States.GetValue(page, _ => new());
        int epoch = ++state.Epoch;
        Grid? root = null;
        for (DependencyObject? at = page; at != null; at = VisualTreeHelper.GetParent(at))
            if (at is Grid grid) root = grid;

        int animDurationMs = toLight.HasValue ? CircleDurationMs : FadeDurationMs;
        bool applied = false;

        void ApplyWithDeferredChrome()
        {
            applied = true;
            if (syncWindowChrome != null)
            {
                state.PendingChromeSync = syncWindowChrome;
                if (!state.ChromeDeferred)
                {
                    state.ChromeDeferred = true;
                    _deferChromeCount++;
                }
                apply();
            }
            else
            {
                apply();
            }
        }

        async Task Deadline()
        {
            await Task.Delay(animDurationMs + 950);
            if (epoch != state.Epoch) return;
            Cleanup(state);
            if (!applied) { applied = true; apply(); }
        }

        try
        {
            if (root == null || !page.IsLoaded || root.ActualWidth < 1 || root.ActualHeight < 1 ||
                !animationsEnabled || DesktopTheme.Options.ReducedMotion ||
                new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            {
                Cleanup(state);
                applied = true;
                apply();
                syncWindowChrome?.Invoke();
                return;
            }

            _ = Deadline();
            Cleanup(state);

            // Fast single-pass snapshot capped at 1280x800 (~15-25ms instead of ~100ms at 4K)
            // so the circular sweep starts virtually immediately after clicking.
            double scale = Math.Min(1, Math.Min(1280 / root.ActualWidth, 800 / root.ActualHeight));
            int renderW = Math.Max(1, (int)(root.ActualWidth * scale));
            int renderH = Math.Max(1, (int)(root.ActualHeight * scale));

            var oldBitmap = new RenderTargetBitmap();
            await oldBitmap.RenderAsync(root, renderW, renderH);
            if (epoch != state.Epoch || applied) return;

            // Cover the ENTIRE window height (y = 0..h, NO top-32px clip) with IsHitTestVisible=false
            // so the circle sweeps seamlessly over the top titlebar while caption clicks pass through at 0ms.
            var oldImage = CreateOverlayImage("DesktopThemeOverlayLayer", oldBitmap, root);
            float w = (float)root.ActualWidth;
            float h = (float)root.ActualHeight;
            float cx = w * 0.5f;
            float cy = h * 0.5f;
            float maxR = MathF.Sqrt(cx * cx + cy * cy) + 18f;

            if (toLight == true)
            {
                // Dark -> Light (Scheme A): place frozen old dark frame behind all foreground layers
                // (ZIndex = -1) and expand synchronized CompositionGeometricClip (0 -> maxR) on EVERY
                // visible foreground direct child of root — including BOTH contentFrame (ZIndex=0) AND
                // titleWrapper (ZIndex=1, which hosts DesktopNativeTitleRegion/titleArtwork).
                // That keeps the top 32px window titlebar dark until the white circle physically sweeps
                // across it, instead of flashing white ahead of the circle.
                var foregroundTargets = root.Children
                    .OfType<FrameworkElement>()
                    .Where(c => !ReferenceEquals(c, oldImage) && c.Visibility == Visibility.Visible && Canvas.GetZIndex(c) >= 0)
                    .ToList();
                var primaryTarget = FindDirectChild(root, page);
                if (primaryTarget != null && !foregroundTargets.Contains(primaryTarget))
                    foregroundTargets.Add(primaryTarget);

                if (foregroundTargets.Count > 0)
                {
                    Canvas.SetZIndex(oldImage, -1);
                    state.OverlayImage = oldImage;
                    root.Children.Insert(0, oldImage);

                    var ellipses = new List<CompositionEllipseGeometry>(foregroundTargets.Count);
                    foreach (var target in foregroundTargets)
                    {
                        if (target.Clip != null) target.Clip = null;
                        float localCx = cx, localCy = cy;
                        try
                        {
                            var offset = target.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
                            if (double.IsFinite(offset.X) && double.IsFinite(offset.Y))
                            {
                                localCx = cx - (float)offset.X;
                                localCy = cy - (float)offset.Y;
                            }
                        }
                        catch { }
                        var visual = ElementCompositionPreview.GetElementVisual(target);
                        var compositor = visual.Compositor;
                        var ellipse = compositor.CreateEllipseGeometry();
                        ellipse.Center = new Vector2(localCx, localCy);
                        ellipse.Radius = new Vector2(0f, 0f);
                        visual.Clip = compositor.CreateGeometricClip(ellipse);
                        state.ClippedTargets.Add(target);
                        ellipses.Add(ellipse);
                    }

                    ApplyWithDeferredChrome();

                    await YieldUiFrame(page.DispatcherQueue, Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal);
                    if (settleWindowLayout) await Task.Delay(40);
                    if (epoch != state.Epoch) return;

                    StartEllipseAnimations(ellipses, fromR: 0f, toR: maxR, durationMs: CircleDurationMs, state, epoch);
                    ScheduleChromeSync(state, epoch, (int)(CircleDurationMs * 0.66));
                }
                else
                {
                    Canvas.SetZIndex(oldImage, 9995);
                    state.OverlayImage = oldImage;
                    root.Children.Add(oldImage);
                    ApplyWithDeferredChrome();
                    await YieldUiFrame(page.DispatcherQueue, Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal);
                    if (epoch != state.Epoch) return;
                    RunFadeOut(oldImage, state, epoch);
                }
            }
            else if (toLight == false)
            {
                // Light -> Dark (Scheme A): freeze old light frame on top across full window (y = 0..h),
                // apply real new dark theme underneath, and shrink old light circle maxR -> 0 inward.
                Canvas.SetZIndex(oldImage, 9995);
                state.OverlayImage = oldImage;
                root.Children.Add(oldImage);

                ApplyWithDeferredChrome();

                await YieldUiFrame(page.DispatcherQueue, Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal);
                if (settleWindowLayout) await Task.Delay(40);
                if (epoch != state.Epoch) return;

                RunCircleClip(oldImage, cx, cy, fromR: maxR, toR: 0f, durationMs: CircleDurationMs, state, epoch);
                ScheduleChromeSync(state, epoch, (int)(CircleDurationMs * 0.22));
            }
            else
            {
                Canvas.SetZIndex(oldImage, 9995);
                state.OverlayImage = oldImage;
                root.Children.Add(oldImage);
                ApplyWithDeferredChrome();
                await YieldUiFrame(page.DispatcherQueue, Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal);
                if (settleWindowLayout) await Task.Delay(40);
                if (epoch != state.Epoch) return;
                RunFadeOut(oldImage, state, epoch);
            }

            // Safety net in case compositor pauses (minimized/backgrounded window).
            await Task.Delay(animDurationMs + 340);
            if (epoch == state.Epoch) Cleanup(state);
        }
        catch
        {
            if (epoch == state.Epoch)
            {
                Cleanup(state);
                if (!applied) apply();
            }
        }
    }

    static async void ScheduleChromeSync(State state, int epoch, int delayMs)
    {
        if (state.PendingChromeSync == null) return;
        await Task.Delay(Math.Max(16, delayMs));
        if (state.Epoch == epoch) FlushPendingChrome(state);
    }

    static Image CreateOverlayImage(string name, RenderTargetBitmap bitmap, Grid root)
    {
        var image = new Image
        {
            Name = name,
            Source = bitmap,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        Grid.SetRowSpan(image, Math.Max(1, root.RowDefinitions.Count));
        Grid.SetColumnSpan(image, Math.Max(1, root.ColumnDefinitions.Count));
        return image;
    }

    static void RunCircleClip(FrameworkElement layer, float cx, float cy, float fromR, float toR, int durationMs, State state, int epoch)
    {
        if (layer.Clip != null) layer.Clip = null;
        var visual = ElementCompositionPreview.GetElementVisual(layer);
        var compositor = visual.Compositor;
        var ellipse = compositor.CreateEllipseGeometry();
        ellipse.Center = new Vector2(cx, cy);
        ellipse.Radius = new Vector2(fromR, fromR);
        visual.Clip = compositor.CreateGeometricClip(ellipse);
        StartEllipseAnimation(ellipse, fromR, toR, durationMs, state, epoch);
    }

    static void StartEllipseAnimation(CompositionEllipseGeometry ellipse, float fromR, float toR, int durationMs, State state, int epoch)
        => StartEllipseAnimations([ellipse], fromR, toR, durationMs, state, epoch);

    static void StartEllipseAnimations(IReadOnlyList<CompositionEllipseGeometry> ellipses, float fromR, float toR, int durationMs, State state, int epoch)
    {
        if (ellipses.Count == 0) return;
        var compositor = ellipses[0].Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.36f, 0.0f), new Vector2(0.20f, 1.0f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        foreach (var ellipse in ellipses)
        {
            var anim = compositor.CreateVector2KeyFrameAnimation();
            anim.InsertKeyFrame(0.0f, new Vector2(fromR, fromR));
            anim.InsertKeyFrame(1.0f, new Vector2(toR, toR), ease);
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            ellipse.StartAnimation("Radius", anim);
        }
        batch.End();

        batch.Completed += (_, _) =>
        {
            if (state.Epoch == epoch) Cleanup(state);
        };
    }

    static void RunFadeOut(FrameworkElement layer, State state, int epoch)
    {
        var visual = ElementCompositionPreview.GetElementVisual(layer);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.85f), new Vector2(0.25f, 1.0f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0.0f, 1f);
        fade.InsertKeyFrame(1.0f, 0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(FadeDurationMs);
        visual.StartAnimation("Opacity", fade);
        batch.End();

        batch.Completed += (_, _) =>
        {
            if (state.Epoch == epoch) Cleanup(state);
        };
    }
}
