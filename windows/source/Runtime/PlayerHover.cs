using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Microsoft.UI.Input;

namespace Yingyu.Update;

public static class PlayerHover
{
    static readonly ConditionalWeakTable<object, State> States = new();
    public static void Configure(object overlay) => States.GetValue(overlay, x => new State(x));
    public static bool KeepVisible(object overlay) => !PlayerLock.IsLocked(overlay) && States.TryGetValue(overlay, out var state) && (state.InBottomBand || state.InSideButton);

    internal static HashSet<object> ActiveFlyouts(object overlay)
    {
        var flyouts = Access.Get<HashSet<object>>(overlay, "_openControlFlyouts");
        flyouts.RemoveWhere(static item => item is FlyoutBase { IsOpen: false } or Popup { IsOpen: false });
        return flyouts;
    }

    internal static void ShowVolumeAdjustment(object overlay, double value)
        => States.GetValue(overlay, x => new State(x)).ShowVolumeAdjustment(value);

    public static bool PrepareIdleCheck(object overlay)
        => States.TryGetValue(overlay, out var state) && state.PrepareIdleCheck();

    sealed class State
    {
        readonly object _overlay;
        readonly Grid _root;
        readonly Grid _chrome;
        readonly Slider _position;
        readonly Button _volume;
        readonly Flyout _flyout;
        readonly Border? _bubble;
        readonly TextBlock? _label;
        readonly TranslateTransform? _bubbleTransform;
        readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _close;
        readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _volumeFeedbackHide;
        UIElement? _pointerRoot;
        Canvas? _previewCanvas;
        bool _previewHosted;
        bool _resettingTransform;
        double _lastSliderX = double.NaN;
        bool _buttonHover, _popupHover;
        FrameworkElement? _popupPanel;
        public bool InBottomBand { get; private set; }
        public bool InSideButton { get; private set; }
        public State(object overlay)
        {
            _overlay = overlay;
            Access.Get<Microsoft.UI.Dispatching.DispatcherQueueTimer>(overlay,"_autoHideTimer").Interval=TimeSpan.FromSeconds(3.5);
            _root = Access.Get<Grid>(overlay, "RootGrid");
            _chrome = Access.Get<Grid>(overlay, "ChromeLayer");
            _position = Access.Get<Slider>(overlay, "PositionSlider");
            _volume = Access.Get<Button>(overlay, "VolumeButton");
            _flyout = Access.Get<Flyout>(overlay, "VolumeFlyout");
            _bubble = Access.Get<Border?>(overlay, "SeekPreviewBubble");
            _label = Access.Get<TextBlock?>(overlay, "SeekPreviewText");
            _bubbleTransform = Access.Get<TranslateTransform?>(overlay, "SeekPreviewTransform");
            _chrome.Background ??= new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            _close = _root.DispatcherQueue.CreateTimer();
            _close.IsRepeating = false;
            _close.Interval = TimeSpan.FromMilliseconds(180);
            _close.Tick += (_, _) =>
            {
                if (_flyout.IsOpen && (PlayerSliderInput.VolumeDragging(_overlay)
                    || PlayerMenuPointer.Contains(_volume) || PlayerMenuPointer.Contains(_popupPanel)))
                {
                    _close.Start();
                    return;
                }
                _flyout.Hide();
            };
            _volumeFeedbackHide = _root.DispatcherQueue.CreateTimer();
            _volumeFeedbackHide.IsRepeating = false;
            _volumeFeedbackHide.Interval = TimeSpan.FromMilliseconds(500);
            _volumeFeedbackHide.Tick += (_, _) => KeyboardVolumeFeedback.HideAnimated(_overlay);
            if (_bubble != null)
            {
                _bubble.SizeChanged += (_, _) =>
                {
                    if (_bubble.Visibility == Visibility.Visible && double.IsFinite(_lastSliderX))
                        PositionPreview(_bubble, _lastSliderX);
                };
            }
            if (_bubbleTransform != null)
            {
                _bubbleTransform.RegisterPropertyChangedCallback(TranslateTransform.XProperty, (_, _) => OnHostTransformChanged());
                _bubbleTransform.RegisterPropertyChangedCallback(TranslateTransform.YProperty, (_, _) => OnHostTransformChanged());
            }
            ((FrameworkElement)overlay).Loaded += (_, _) => { AttachPointerRoot(); EnsurePreviewHost(); };
            _volume.PointerEntered += (_, e) =>
            {
                if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
                _buttonHover = true;
                _close.Stop();
                Access.Call(_overlay, "ShowControlsTemporarily");
                if (!_flyout.IsOpen) _flyout.ShowAt(_volume, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
            };
            _volume.PointerExited += (_, _) => { _buttonHover = false; CloseSoon(); };
            // Track the presenter, including its padding, so moving between the button
            // and the existing slider does not close the popup while it is being used.
            _flyout.Opened += (_, _) =>
            {
                _volumeFeedbackHide.Stop();
                KeyboardVolumeFeedback.Hide(_overlay);
                DependencyObject node = _flyout.Content;
                while (VisualTreeHelper.GetParent(node) is DependencyObject parent)
                {
                    node = parent;
                    if (node is FlyoutPresenter presenter)
                    {
                        _popupPanel=presenter;
                        presenter.PointerEntered -= PopupEnter;
                        presenter.PointerExited -= PopupExit;
                        presenter.PointerEntered += PopupEnter;
                        presenter.PointerExited += PopupExit;
                        break;
                    }
                }
            };
            _flyout.Closing += (_, e) =>
            {
                if (PlayerSliderInput.VolumeDragging(_overlay)) e.Cancel = true;
            };
            _flyout.Closed += (_, _) => { _popupPanel=null; _popupHover = false; _close.Stop(); };
            ((FrameworkElement)overlay).Unloaded += (_, _) =>
            { PlayerSliderInput.CancelVolumeDrag(_overlay); DetachPointerRoot(); InBottomBand = false; InSideButton = false; _buttonHover = false; _popupPanel=null; _popupHover = false; _close.Stop(); _volumeFeedbackHide.Stop(); KeyboardVolumeFeedback.Hide(_overlay); _flyout.Hide(); };
            if (((FrameworkElement)overlay).IsLoaded) { AttachPointerRoot(); EnsurePreviewHost(); }
        }
        internal void ShowVolumeAdjustment(double value)
        {
            // The flyout already displays the actual slider value while open.
            if (_flyout.IsOpen) return;
            KeyboardVolumeFeedback.Show(_overlay, value);
            _volumeFeedbackHide.Stop();
            _volumeFeedbackHide.Start();
        }

        void EnsurePreviewHost()
        {
            if (_previewHosted || _bubble == null) return;
            DependencyObject? parent = VisualTreeHelper.GetParent(_bubble) ?? _bubble.Parent;
            if (parent is not Panel oldPanel) return;
            oldPanel.Children.Remove(_bubble);
            _previewCanvas ??= new Canvas
            {
                Name = "DesktopSeekPreviewCanvas",
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetRow(_previewCanvas, 0);
            Grid.SetColumn(_previewCanvas, 0);
            Grid.SetRowSpan(_previewCanvas, Math.Max(1, _chrome.RowDefinitions.Count));
            Grid.SetColumnSpan(_previewCanvas, Math.Max(1, _chrome.ColumnDefinitions.Count));
            Canvas.SetZIndex(_previewCanvas, 60);
            if (!_chrome.Children.Contains(_previewCanvas))
                _chrome.Children.Add(_previewCanvas);
            _bubble.IsHitTestVisible = false;
            _bubble.Margin = new Thickness(0);
            _bubble.HorizontalAlignment = HorizontalAlignment.Left;
            _bubble.VerticalAlignment = VerticalAlignment.Top;
            ResetHostTransform();
            _previewCanvas.Children.Add(_bubble);
            _previewHosted = true;
        }
        void ResetHostTransform()
        {
            if (_bubbleTransform == null || _resettingTransform) return;
            _resettingTransform = true;
            try
            {
                if (_bubbleTransform.X != 0) _bubbleTransform.X = 0;
                if (_bubbleTransform.Y != 0) _bubbleTransform.Y = 0;
            }
            finally { _resettingTransform = false; }
        }
        void OnHostTransformChanged()
        {
            if (_resettingTransform || !_previewHosted) return;
            ResetHostTransform();
            if (_bubble != null && _bubble.Visibility == Visibility.Visible && double.IsFinite(_lastSliderX))
                PositionPreview(_bubble, _lastSliderX);
        }
        void AttachPointerRoot()
        {
            DetachPointerRoot();
            // The video panel is a sibling of the overlay. Observe the shared
            // player visual root so leaving the controls for video is not lost.
            DependencyObject root = (FrameworkElement)_overlay;
            while (VisualTreeHelper.GetParent(root) is DependencyObject parent)
                root = parent;
            _pointerRoot = root as UIElement ?? _root;
            _pointerRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Move), true);
            _pointerRoot.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(ExitRoot), true);
        }
        void DetachPointerRoot()
        {
            if (_pointerRoot == null) return;
            _pointerRoot.RemoveHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Move));
            _pointerRoot.RemoveHandler(UIElement.PointerExitedEvent, new PointerEventHandler(ExitRoot));
            _pointerRoot = null;
        }
        void PopupEnter(object sender, PointerRoutedEventArgs e) { _popupHover = true; _close.Start(); }
        void PopupExit(object sender, PointerRoutedEventArgs e) { _popupHover = false; CloseSoon(); }
        void CloseSoon() { _close.Stop(); if (!_buttonHover && !_popupHover) _close.Start(); }
        void Move(object sender, PointerRoutedEventArgs e)
        {
            if (PlayerLock.IsLocked(_overlay)) return;
            if (!((FrameworkElement)_overlay).IsLoaded || e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
            Point p = e.GetCurrentPoint(_root).Position;
            bool within = IsInBottomBand(p);
            bool overSide = IsInSideButton(e);
            bool changed = within != InBottomBand || overSide != InSideButton;
            InBottomBand = within;
            InSideButton = overSide;
            bool seekUpdated = UpdateSeekHover(e);
            if (RefreshHover(e) || changed || seekUpdated)
                Access.Call(_overlay, "ShowControlsTemporarily");
            // Use the original coordinate check and hide timer. If the
            // overlay already received this event, the unchanged point is a no-op.
            Access.Call(_overlay, "RootGrid_PointerMoved", sender, e);
        }

        bool UpdateSeekHover(PointerRoutedEventArgs e)
        {
            if (!IsVisible(_position) || _position.ActualWidth <= 0 || _position.Maximum <= _position.Minimum)
                return false;
            Point local = e.GetCurrentPoint(_position).Position;
            const double padY = 10;
            bool over = local.X >= 0 && local.X <= _position.ActualWidth &&
                        local.Y >= -padY && local.Y <= _position.ActualHeight + padY;
            var bubble = _bubble ?? Access.Get<Border?>(_overlay, "SeekPreviewBubble");
            var label = _label ?? Access.Get<TextBlock?>(_overlay, "SeekPreviewText");
            if (!over)
            {
                if (!Access.Get<bool>(_overlay, "_isSeeking") && Access.Get<bool>(_overlay, "_seekHovering"))
                {
                    HidePreview(bubble);
                    return true;
                }
                return false;
            }
            if (bubble == null || label == null) return false;
            EnsurePreviewHost();
            double seconds = ComputeSeekSeconds(local.X);
            label.Text = FormatClock(seconds);
            bubble.IsHitTestVisible = false;
            bubble.Visibility = Visibility.Visible;
            Access.Set(_overlay, "_seekHovering", true);
            Access.Set(_overlay, "_seekPointerX", local.X);
            _lastSliderX = local.X;
            PositionPreview(bubble, local.X);
            return true;
        }

        double ComputeSeekSeconds(double sliderX)
        {
            double duration = Access.Get<double>(_overlay, "_displayDuration");
            double min = _position.Minimum;
            double max = _position.Maximum;
            double spanSeconds = duration > 0 && double.IsFinite(duration) ? duration : Math.Max(0, max - min);
            if (spanSeconds <= 0) return 0;
            if (Access.Get<bool>(_overlay, "_isSeeking"))
                return Math.Clamp(_position.Value, 0, Math.Max(spanSeconds, max));
            double trackOffset = 0;
            double trackWidth = _position.ActualWidth;
            double thumbWidth = 0;
            foreach (var element in UiElements.Descendants(_position).OfType<FrameworkElement>())
            {
                if (element.Name == "HorizontalTemplate" && element.ActualWidth > 0)
                {
                    trackOffset = element.TransformToVisual(_position).TransformPoint(new Point(0, 0)).X;
                    trackWidth = element.ActualWidth;
                }
                else if (element.Name == "HorizontalThumb" && element.ActualWidth > 0)
                {
                    thumbWidth = element.ActualWidth;
                }
            }
            double usable = trackWidth - thumbWidth;
            double fraction = usable > 1
                ? Math.Clamp((sliderX - trackOffset - thumbWidth / 2.0) / usable, 0, 1)
                : Math.Clamp(sliderX / Math.Max(1, _position.ActualWidth), 0, 1);
            return duration > 0 && double.IsFinite(duration)
                ? fraction * duration
                : min + fraction * (max - min);
        }

        void PositionPreview(Border bubble, double sliderX)
        {
            EnsurePreviewHost();
            ResetHostTransform();
            FrameworkElement? host = _previewCanvas ?? VisualTreeHelper.GetParent(bubble) as FrameworkElement;
            if (host == null || host.ActualWidth <= 0)
                return;
            bubble.Margin = new Thickness(0);
            bubble.HorizontalAlignment = HorizontalAlignment.Left;
            bubble.VerticalAlignment = VerticalAlignment.Top;
            bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = bubble.DesiredSize.Width > 0 ? bubble.DesiredSize.Width : bubble.ActualWidth;
            double bh = bubble.DesiredSize.Height > 0 ? bubble.DesiredSize.Height : bubble.ActualHeight;
            Point anchor = _position.TransformToVisual(host).TransformPoint(new Point(sliderX, 0));
            double left = Math.Clamp(anchor.X - bw / 2.0, 8, Math.Max(8, host.ActualWidth - bw - 8));
            double top = Math.Max(8, anchor.Y - bh - 10);
            if (host is Canvas)
            {
                Canvas.SetLeft(bubble, left);
                Canvas.SetTop(bubble, top);
            }
            else
            {
                bubble.Margin = new Thickness(left, top, 0, 0);
            }
        }

        void HidePreview(Border? bubble)
        {
            _lastSliderX = double.NaN;
            Access.Set(_overlay, "_seekHovering", false);
            if (bubble != null) bubble.Visibility = Visibility.Collapsed;
            try { Access.Call(_overlay, "HideSeekPreview"); } catch { }
        }

        static string FormatClock(double seconds)
        {
            if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
            var ts = TimeSpan.FromSeconds(Math.Round(seconds));
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
        public bool PrepareIdleCheck()
        {
            if (!_root.IsLoaded || Access.Get<bool>(_overlay, "_updateDisconnected")
                || !Access.Get<bool>(_overlay, "_controlsVisible") || !PlayerFeedback.CanIdleHide(_overlay)) return false;

            // Layout changes, pointer capture and native popups can suppress exit events.
            if (InBottomBand)
                InBottomBand = PlayerMenuPointer.PositionIn(_root) is { } point
                    && IsInBottomBand(point);
            InSideButton = IsInSideButtonByCursor();
            Access.Get<HashSet<FrameworkElement>>(_overlay, "_hoveredControlRegions")
                .RemoveWhere(static region => !IsVisible(region) || !PlayerMenuPointer.Contains(region));
            if (!Access.Get<bool>(_overlay, "_isSeeking") && Access.Get<bool>(_overlay, "_seekHovering")
                && (!IsVisible(_position) || !PlayerMenuPointer.Contains(_position)))
                Access.Call(_overlay, "HideSeekPreview");
            ActiveFlyouts(_overlay);
            return true;
        }

        bool IsInBottomBand(Point point)
        {
            double top = _position.TransformToVisual(_root).TransformPoint(new Point()).Y;
            return _position.ActualHeight > 0 && top > 0 && point.X >= 0 && point.X <= _root.ActualWidth
                && point.Y >= top && point.Y <= _root.ActualHeight;
        }

        IEnumerable<FrameworkElement> SideButtons()
        {
            foreach (var child in _chrome.Children)
            {
                if (child is FrameworkElement fe && (fe.Name == "DesktopScreenshotButton" || fe.Name == "DesktopLockButton"))
                    yield return fe;
            }
        }

        bool IsInSideButton(PointerRoutedEventArgs e)
        {
            foreach (var btn in SideButtons())
                if (Contains(btn, e)) return true;
            return false;
        }

        bool IsInSideButtonByCursor()
        {
            foreach (var btn in SideButtons())
                if (IsVisible(btn) && PlayerMenuPointer.Contains(btn)) return true;
            return false;
        }

        bool RefreshHover(PointerRoutedEventArgs e)
        {
            // A collapsed feedback panel or a transition to the sibling video
            // can omit PointerExited. Clear only regions no longer under the
            // actual pointer; never clear drag, dialog or open-flyout guards.
            var regions = Access.Get<HashSet<FrameworkElement>>(_overlay, "_hoveredControlRegions");
            bool changed = regions.RemoveWhere(region => !Contains(region, e)) != 0;
            if (!Access.Get<bool>(_overlay, "_isSeeking") && Access.Get<bool>(_overlay, "_seekHovering")
                && !ContainsWithPad(_position, e, 10))
            {
                HidePreview(_bubble ?? Access.Get<Border?>(_overlay, "SeekPreviewBubble"));
                changed = true;
            }
            return changed;
        }
        static bool ContainsWithPad(FrameworkElement element, PointerRoutedEventArgs e, double padY)
        {
            if (!element.IsLoaded || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
            if (!IsVisible(element)) return false;
            Point p = e.GetCurrentPoint(element).Position;
            return p.X >= 0 && p.X <= element.ActualWidth && p.Y >= -padY && p.Y <= element.ActualHeight + padY;
        }
        static bool Contains(FrameworkElement element, PointerRoutedEventArgs e)
        {
            if (!element.IsLoaded || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
            if (!IsVisible(element)) return false;
            Point p = e.GetCurrentPoint(element).Position;
            return p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight;
        }
        static bool IsVisible(FrameworkElement element)
        {
            for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
                if (node is UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }

        void ExitRoot(object sender, PointerRoutedEventArgs e)
        {
            if (!((FrameworkElement)_overlay).IsLoaded || e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
            Point p = e.GetCurrentPoint(_root).Position;
            if (p.X >= 0 && p.Y >= 0 && p.X <= _root.ActualWidth && p.Y <= _root.ActualHeight) return;
            InBottomBand = false;
            InSideButton = false;
            RefreshHover(e);
            Access.Call(_overlay, "ShowControlsTemporarily");
        }
    }
}

