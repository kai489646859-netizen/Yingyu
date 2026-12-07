using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Numerics;
using Windows.System;
using Windows.Graphics;

namespace Yingyu.Update;

internal sealed class CinemaWindow
{
    readonly FrameworkElement page;
    readonly Func<bool> escapeHome;
    AppWindow? window;
    XamlRoot? xamlRoot;
    OverlappedPresenter? desktop;
    RectInt32? desktopBounds;
    RectInt32? beforeFullscreen;
    bool fullscreenFromMaximized;
    int? desktopMinimumWidth, desktopMinimumHeight;
    bool enabled;
    bool queued;

    internal CinemaWindow(FrameworkElement page,Func<bool> escapeHome)
    {
        this.page = page;
        this.escapeHome = escapeHome;
        page.PreviewKeyDown += Key;
        page.Unloaded += (_,_) => Apply(false);
    }

    internal void Apply(bool value)
    {
        if (enabled == value) return;
        enabled = value;
        if (queued) return;
        queued = page.DispatcherQueue.TryEnqueue(() => {
            queued = false;
            if (enabled && page.IsLoaded) EnterCinema();
            else ExitCinema();
        });
    }

    void EnterCinema()
    {
        if (page.XamlRoot?.ContentIslandEnvironment is not {} island) return;
        window = AppWindow.GetFromWindowId(island.AppWindowId);
        if (window?.Presenter is not OverlappedPresenter presenter) return;
        try
        {
            desktop = presenter;
            desktopBounds = presenter.State == OverlappedPresenterState.Restored ? Bounds(window) : null;
            desktopMinimumWidth = presenter.PreferredMinimumWidth;
            desktopMinimumHeight = presenter.PreferredMinimumHeight;
            window.Changed += WindowChanged;
            xamlRoot = page.XamlRoot;
            xamlRoot.Changed += RootChanged;
            SetMinimum();
            // Do not forcibly maximize here: MainWindow.RestoreWindowPlacement +
            // DesktopPlacement.Restore already enforce first-launch maximize,
            // remembered windowed bounds/state, and maximize-when-remember-disabled.
        }
        catch (Exception error) { Report(error); }
    }

    static RectInt32 Bounds(AppWindow app) => new(app.Position.X, app.Position.Y, app.Size.Width, app.Size.Height);

    void SetMinimum()
    {
        if (window is not {} app || desktop is not {} presenter || !ReferenceEquals(app.Presenter, presenter)) return;
        var work = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest).WorkArea;
        double scale = xamlRoot?.RasterizationScale ?? 1;
        int width = Math.Min(work.Width, Math.Max(desktopMinimumWidth ?? 0, (int)Math.Ceiling(840 * scale)));
        int height = Math.Min(work.Height, Math.Max(desktopMinimumHeight ?? 0, (int)Math.Ceiling(560 * scale)));
        if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
        if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
    }

    void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidPresenterChange) SetMinimum();
    }

    void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SetMinimum();

    void ExitCinema()
    {
        if (desktop is not {} presenter || window is not {} app) return;
        app.Changed -= WindowChanged;
        if (xamlRoot is {} root) root.Changed -= RootChanged;
        xamlRoot = null;
        try
        {
            if (app.Presenter.Kind == AppWindowPresenterKind.FullScreen) LeaveFullscreen();
            presenter.PreferredMinimumWidth = desktopMinimumWidth;
            presenter.PreferredMinimumHeight = desktopMinimumHeight;
            if (desktopBounds is {} bounds)
            {
                presenter.Restore();
                app.MoveAndResize(bounds);
            }
            else if (presenter.State != OverlappedPresenterState.Maximized) presenter.Maximize();
        }
        catch (Exception error) { Report(error); }
        finally
        {
            desktop = null;
            window = null;
        }
    }

    void AnimateFullscreenTransition(bool entering)
    {
        if (DesktopTheme.Options.ReducedMotion || !page.IsLoaded) return;
        page.DispatcherQueue.TryEnqueue(() =>
        {
            if (!page.IsLoaded) return;
            var visual = ElementCompositionPreview.GetElementVisual(page);
            var compositor = visual.Compositor;
            float w = (float)Math.Max(1, page.ActualWidth);
            float h = (float)Math.Max(1, page.ActualHeight);
            visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
            var scale = compositor.CreateVector3KeyFrameAnimation();
            float startScale = entering ? 0.985f : 1.018f;
            scale.InsertKeyFrame(0.0f, new Vector3(startScale, startScale, 1f));
            scale.InsertKeyFrame(1.0f, Vector3.One, ease);
            scale.Duration = TimeSpan.FromMilliseconds(210);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0.0f, 0.78f);
            fade.InsertKeyFrame(1.0f, 1.0f, ease);
            fade.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", fade);
        });
    }

    void LeaveFullscreen()
    {
        if (window is not {} app || desktop is not {} presenter) return;
        app.SetPresenter(presenter);
        if (fullscreenFromMaximized)
        {
            if (presenter.State != OverlappedPresenterState.Maximized) presenter.Maximize();
        }
        else if (beforeFullscreen is {} bounds)
        {
            if (presenter.State != OverlappedPresenterState.Restored) presenter.Restore();
            app.MoveAndResize(bounds);
        }
        AnimateFullscreenTransition(entering: false);
    }

    void Toggle()
    {
        if (!enabled || window is not {} app || desktop is not {} presenter) return;
        try
        {
            if (app.Presenter.Kind == AppWindowPresenterKind.FullScreen) LeaveFullscreen();
            else
            {
                fullscreenFromMaximized = presenter.State == OverlappedPresenterState.Maximized;
                beforeFullscreen = fullscreenFromMaximized ? null : Bounds(app);
                // Restore the native caption before Windows takes ownership of the fullscreen frame.
                if (app.TitleBar.PreferredHeightOption == TitleBarHeightOption.Collapsed)
                    app.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
                app.SetPresenter(AppWindowPresenterKind.FullScreen);
                AnimateFullscreenTransition(entering: true);
            }
        }
        catch (Exception error) { Report(error); }
    }

    internal void Key(object sender, KeyRoutedEventArgs args)
    {
        if (!enabled || args.Handled) return;
        var root=page.XamlRoot;
        if (root!=null&&ShortcutBinding.IsRecording(root)) return;
        if (args.Key == VirtualKey.F11)
        {
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) Toggle();
        }
        else if (args.Key == VirtualKey.Escape && window?.Presenter.Kind == AppWindowPresenterKind.FullScreen
            && (root==null||!VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p=>p.IsOpen)) && escapeHome())
        {
            args.Handled = true;
            Toggle();
        }
    }

    static void Report(Exception error)
    {
        try { PlaybackTransport.Write("Warning", "Desktop.Cinema", "放映厅窗口切换失败；" + error.GetType().Name); }
        catch (Exception) {}
    }
}

