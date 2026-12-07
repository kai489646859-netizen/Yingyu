using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Yingyu.Update;

public static class PlayerShortcuts
{
    static readonly ConditionalWeakTable<object, State> States = new();
    public static void Configure(object overlay) => States.GetValue(overlay, x => new State(x));
    public static bool KeyDown(object overlay, KeyRoutedEventArgs e)
    {
        Configure(overlay);
        return States.GetValue(overlay, _ => throw new InvalidOperationException()).KeyDown(e);
    }
    public static void Disconnect(object overlay)
    {
        if (States.TryGetValue(overlay, out var state)) state.Detach();
    }
    internal static bool HandleExternalWheel(object overlay, int delta)
        => States.TryGetValue(overlay, out var state) && state.ExternalWheel(delta);

    sealed class State
    {
        readonly object _overlay;
        readonly FrameworkElement _element;
        readonly DispatcherQueueTimer _hold;
        readonly DispatcherQueueTimer _watch;
        bool _right;
        bool _boosted;
        double _savedSpeed;
        double _unmutedVolume = 100;
        IntPtr _foreground;
        readonly HashSet<VirtualKey> _held = new();
        readonly ConditionalWeakTable<KeyRoutedEventArgs, object> _processed = new();
        UIElement? _keyboardRoot;
        Slider? _volumeKeys;
        int _wheelRemainder;
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

        public State(object overlay)
        {
            _overlay = overlay;
            _element = (FrameworkElement)overlay;
            _hold = _element.DispatcherQueue.CreateTimer();
            _hold.Interval = TimeSpan.FromMilliseconds(350);
            _hold.IsRepeating = false;
            _hold.Tick += (_, _) =>
            {
                if (!_right || (GetAsyncKeyState(0x27) & 0x8000) == 0 || GetForegroundWindow() != _foreground) return;
                if (!Access.Get<bool>(_overlay, "_isPlaying")) return;
                _savedSpeed = Access.Get<double>(_overlay, "_currentSpeed");
                _boosted = true;
                Speed(3);
                Feedback("3倍速");
                PlayerFeedback.Hold(_overlay, true);
            };
            _watch = _element.DispatcherQueue.CreateTimer();
            _watch.Interval = TimeSpan.FromMilliseconds(50);
            _watch.IsRepeating = true;
            _watch.Tick += (_, _) =>
            {
                if (!_right) return;
                if (GetForegroundWindow() != _foreground) Release(false);
                else if ((GetAsyncKeyState(0x27) & 0x8000) == 0) Release(true);
            };
            _element.Loaded += (_, _) => Attach();
            _element.Unloaded += (_, _) => Detach();
            _element.LostFocus += (_, _) =>
            {
                // LostFocus bubbles when focus moves between controls in the same
                // player. Do not cancel a held key for such internal transitions.
                var focused = Focused();
                if (!Within(focused, _keyboardRoot)) { Release(false); _held.Clear(); }
            };
        }

        DependencyObject? Focused()
        {
            // LostFocus can finish bubbling after closing detached the overlay.
            if (_keyboardRoot == null || !_element.IsLoaded || _element.XamlRoot is not { } root) return null;
            try { return FocusManager.GetFocusedElement(root) as DependencyObject; }
            catch (Exception error) when (error is ArgumentException || error is COMException)
            {
                PlaybackTransport.Write("Warning", "Playback.Input", "播放器焦点已离开有效窗口；已释放按键状态，未继续查询失效的XamlRoot。 ");
                return null;
            }
        }

        static bool Within(DependencyObject? child, DependencyObject? parent)
        {
            if (parent == null) return false;
            while (child != null)
            {
                if (ReferenceEquals(child, parent)) return true;
                child = VisualTreeHelper.GetParent(child);
            }
            return false;
        }
        void Attach()
        {
            Detach();
            // The interactive video panel is a sibling of the overlay. Keyboard
            // events from that panel never travel through the overlay itself.
            DependencyObject root = _element;
            while (VisualTreeHelper.GetParent(root) is DependencyObject parent) root = parent;
            _keyboardRoot = root as UIElement ?? _element;
            _keyboardRoot.PreviewKeyDown += Preview;
            _keyboardRoot.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Wheel), true);
            _keyboardRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Bubble), true);
            _keyboardRoot.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(Up), true);
            // A Flyout has a separate event route. Its volume slider must use
            // the same shortcuts and feedback as the main player surface.
            _volumeKeys = Access.Get<Slider>(_overlay, "VolumeSlider");
            _volumeKeys.PreviewKeyDown += Preview;
            _volumeKeys.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Bubble), true);
            _volumeKeys.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(Up), true);
        }
        internal void Detach()
        {
            Release(false);
            KeyboardVolumeFeedback.Hide(_overlay);
            _held.Clear();
            if (_volumeKeys != null)
            {
                _volumeKeys.PreviewKeyDown -= Preview;
                _volumeKeys.RemoveHandler(UIElement.KeyDownEvent, new KeyEventHandler(Bubble));
                _volumeKeys.RemoveHandler(UIElement.KeyUpEvent, new KeyEventHandler(Up));
                _volumeKeys = null;
            }
            if (_keyboardRoot == null) return;
            _keyboardRoot.PreviewKeyDown -= Preview;
            _keyboardRoot.RemoveHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Wheel));
            _wheelRemainder=0;
            _keyboardRoot.RemoveHandler(UIElement.KeyDownEvent, new KeyEventHandler(Bubble));
            _keyboardRoot.RemoveHandler(UIElement.KeyUpEvent, new KeyEventHandler(Up));
            _keyboardRoot = null;
        }
        void Preview(object sender, KeyRoutedEventArgs e) => KeyDown(e);
        void Bubble(object sender, KeyRoutedEventArgs e) => KeyDown(e);
        void Up(object sender, KeyRoutedEventArgs e)
        {
            if (_held.Remove(e.Key)) PlaybackTelemetry.Key(_overlay, (int)e.Key, true);
            if (e.Key == VirtualKey.Right && _right) { Release(true); e.Handled = true; }
        }

        bool IsInput(KeyRoutedEventArgs e, int mapped, int modifiers)
        {
            if (Access.Get<bool>(_overlay, "_desktopDialogOpen")) return true;
            bool volumeCommand = mapped is (int)VirtualKey.Up or (int)VirtualKey.Down;
            var flyouts = PlayerHover.ActiveFlyouts(_overlay);
            if (flyouts.Count != 0 && !(volumeCommand && flyouts.Count == 1
                && flyouts.Contains(Access.Get<Flyout>(_overlay, "VolumeFlyout")))) return true;
            if (Access.Get<Border>(_overlay, "EpisodeDrawer").Visibility == Visibility.Visible) return true;
            var focused = Focused();
            var position = Access.Get<Slider>(_overlay, "PositionSlider");
            bool positionFocused = Within(focused, position) || Within(e.OriginalSource as DependencyObject, position);
            // Keep the usual seek and volume bindings on the timeline.
            if (positionFocused && (volumeCommand || modifiers == 0 && e.Key is VirtualKey.Left or VirtualKey.Right)) return false;
            if (volumeCommand && Within(focused, Access.Get<Slider>(_overlay, "VolumeSlider"))) return false;
            bool sliderInput = (positionFocused || focused is Slider || e.OriginalSource is Slider)
                && e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
                    or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown;
            return sliderInput || focused is TextBox or PasswordBox or NumberBox or ComboBox
                || e.OriginalSource is TextBox or PasswordBox or NumberBox or ComboBox;
        }

        public bool KeyDown(KeyRoutedEventArgs e)
        {
            if (_keyboardRoot == null || !_element.IsLoaded || _element.XamlRoot == null) return true;
            if (_processed.TryGetValue(e, out _) || e.Handled) return true;
            // Stop the old player fallback as well, but leave Handled untouched
            // so editors, dialogs and menus retain their own keyboard behavior.
            if ((GetAsyncKeyState(0x5B)&0x8000)!=0 || (GetAsyncKeyState(0x5C)&0x8000)!=0) return true;
            int modifiers=ShortcutBinding.Modifiers();
            if (modifiers==0 && e.Key == VirtualKey.Escape && !Access.Get<bool>(_overlay, "_desktopDialogOpen")
                && PlayerHover.ActiveFlyouts(_overlay).Count == 0
                && Access.Get<Border>(_overlay, "EpisodeDrawer").Visibility == Visibility.Visible
                && Focused() is not ComboBox { IsDropDownOpen: true }
                && e.OriginalSource is not ComboBox { IsDropDownOpen: true })
            {
                _processed.Add(e, new object());
                _held.Add(VirtualKey.Escape);
                Release(false);
                Access.Call(_overlay, "CloseEpisodeDrawer");
                e.Handled = true;
                return true;
            }
            var key = e.Key;
            var preferences = DesktopTheme.Options;
            int mapped = ShortcutBinding.Command(preferences, (int)key, modifiers);
            if (IsInput(e, mapped, modifiers)) return true;
            // Ctrl+L toggles player control lock even while locked.
            if (modifiers == ShortcutBinding.Ctrl && key == VirtualKey.L)
            {
                if (!e.KeyStatus.WasKeyDown)
                {
                    _processed.Add(e, new object());
                    PlayerLock.Toggle(_overlay);
                    e.Handled = true;
                }
                return true;
            }
            if (PlayerLock.IsLocked(_overlay))
            {
                e.Handled = true;
                return true;
            }
            // S triggers WYSIWYG screenshot + clipboard copy.
            if (mapped == 0 && modifiers == 0 && key == VirtualKey.S)
            {
                if (!e.KeyStatus.WasKeyDown)
                {
                    _processed.Add(e, new object());
                    if (PlayerFeedback.TryGetSession(_overlay, out var session) && session != null)
                        _ = PlayerScreenshot.Save(session, Access.Get<int>(session, "_mediaGeneration"));
                    e.Handled = true;
                }
                return true;
            }
            if(mapped==0&&modifiers==ShortcutBinding.Ctrl&&key==VirtualKey.F8)
            {
                if(!e.KeyStatus.WasKeyDown&&DolbyHdrFallback.CycleQuality(_overlay))
                {_processed.Add(e,new object());e.Handled=true;}
                return true;
            }
            if (key == VirtualKey.Right && modifiers==0)
            {
                _processed.Add(e, new object());
                PlaybackTelemetry.Key(_overlay, (int)key, false);
                if (!_right)
                {
                    _right = true;
                    _boosted = false;
                    _foreground = GetForegroundWindow();
                    _hold.Start();
                    _watch.Start();
                }
                e.Handled = true;
                return true;
            }
            if(mapped==0 && (modifiers!=0 || key is not (VirtualKey.Left or VirtualKey.J or VirtualKey.L or VirtualKey.Back or VirtualKey.Escape) && (int)key is not (219 or 221)))return true;
            var command=mapped==0?key:(VirtualKey)mapped;
            _processed.Add(e, new object());
            bool singlePress = command is VirtualKey.M or VirtualKey.Back or VirtualKey.Space or VirtualKey.F or VirtualKey.Escape || (int)key is 219 or 221;
            // Recover if key-up was delivered to a popup/another window.
            if (!e.KeyStatus.WasKeyDown) _held.Remove(key);
            if (singlePress && !_held.Add(key)) { e.Handled = true; return true; }
            PlaybackTelemetry.Key(_overlay, (int)key, false);
            switch (command)
            {
                case VirtualKey.Left: Seek(-preferences.SeekStepSeconds); break;
                case VirtualKey.J: Seek(-10); break;
                case VirtualKey.L: Seek(10); break;
                case VirtualKey.Up: KeyboardVolume(true); break;
                case VirtualKey.Down: KeyboardVolume(false); break;
                case VirtualKey.M:
                    var slider = Access.Get<Slider>(_overlay, "VolumeSlider");
                    if (slider.Value > 0) { _unmutedVolume = slider.Value; slider.Value = 0; }
                    else slider.Value = Math.Clamp(_unmutedVolume, slider.Minimum, slider.Maximum);
                    Feedback(slider.Value == 0 ? "已静音" : $"音量 {slider.Value:0}%");
                    break;
                case VirtualKey.Space: Raise("TogglePlayRequested", EventArgs.Empty); break;
                case VirtualKey.F: Raise("FullScreenRequested", EventArgs.Empty); break;
                case VirtualKey.Escape: Raise("ExitFullScreenRequested", EventArgs.Empty); break;
                case VirtualKey.Back: Release(false); Speed(1); Feedback("已恢复 1× 倍速"); break;
                default:
                    Release(false);
                    var currentSpeed = Access.Get<double>(_overlay, "_currentSpeed");
                    var speeds = PlaybackSpeedPolicy.UnifiedSpeeds;
                    int idx = Array.FindIndex(speeds, v => Math.Abs(v - currentSpeed) < 0.05);
                    if (idx < 0) idx = Array.FindIndex(speeds, v => v >= currentSpeed);
                    if (idx < 0) idx = speeds.Length - 1;
                    int nextIdx = Math.Clamp(idx + ((int)key == 221 ? 1 : -1), 0, speeds.Length - 1);
                    var speed = speeds[nextIdx];
                    Speed(speed); Feedback($"倍速 {speed:0.##}×"); break;
            }
            if (command is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Space or VirtualKey.Left or VirtualKey.J or VirtualKey.L))
                Access.Call(_overlay, "ShowControlsTemporarily");
            e.Handled = true;
            return true;
        }

        void Release(bool tap)
        {
            if (!_right) return;
            PlaybackTelemetry.Key(_overlay, (int)VirtualKey.Right, true);
            _right = false;
            _hold.Stop();
            _watch.Stop();
            if (_boosted)
            {
                _boosted = false;
                PlayerFeedback.Hold(_overlay, false);
                Speed(_savedSpeed);
                Feedback($"恢复 {_savedSpeed:0.##}× 倍速");
            }
            else if (tap) Seek(DesktopTheme.Options.SeekStepSeconds);
        }

        void Seek(double seconds)
        {
            var slider = Access.Get<Slider>(_overlay, "PositionSlider");
            Raise("SeekRequested", Math.Clamp(slider.Value + seconds, 0, slider.Maximum));
            Feedback(seconds > 0 ? $"快进 {seconds:0} 秒" : $"快退 {-seconds:0} 秒");
            if(Access.Get<bool>(_overlay,"_controlsVisible")) Access.Call(_overlay, "ShowControlsTemporarily");
        }
        void KeyboardVolume(bool up)
        {
            double current=Access.Get<Slider>(_overlay,"VolumeSlider").Value;
            Volume(up ? (current<10?5:10) : -(current<=10?5:10));
        }
        bool WheelAllowed(DependencyObject? source, bool handled)
        {
            if(_keyboardRoot==null||!_element.IsLoaded||PlayerLock.IsLocked(_overlay)||Access.Get<bool>(_overlay,"_desktopDialogOpen")
                ||PlayerHover.ActiveFlyouts(_overlay).Count!=0
                ||Access.Get<Border>(_overlay,"EpisodeDrawer").Visibility==Visibility.Visible)return false;
            // Recover a wheel consumed by the video surface only when the chrome
            // is hidden. Preserve routed input already claimed by a control.
            if (handled && (source == null || Access.Get<bool>(_overlay, "_controlsVisible"))) return false;
            for(var node=source;node!=null&&node!=_keyboardRoot;node=VisualTreeHelper.GetParent(node))
            {
                if (node is TextBox or PasswordBox or NumberBox or ComboBox or ScrollViewer
                    || handled && node is (Slider or ScrollBar or ButtonBase)) return false;
            }
            return true;
        }
        void Wheel(object sender,PointerRoutedEventArgs e)
        {
            var point=e.GetCurrentPoint(_element);
            if (point.Properties.IsHorizontalMouseWheel ||
                !WheelAllowed(e.OriginalSource as DependencyObject, e.Handled)) return;
            if (e.Handled && (point.Position.X < 0 || point.Position.X >= _element.ActualWidth ||
                              point.Position.Y < 0 || point.Position.Y >= _element.ActualHeight)) return;
            WheelVolume(point.Properties.MouseWheelDelta);
            e.Handled = true;
        }
        internal bool ExternalWheel(int delta)
        {
            if (delta == 0 || !WheelAllowed(null, handled: false)) return false;
            WheelVolume(delta);
            return true;
        }
        void WheelVolume(int delta)
        {
            if (Math.Sign(delta) != Math.Sign(_wheelRemainder)) _wheelRemainder = 0;
            long total = (long)_wheelRemainder + delta;
            int steps = (int)(total / 120);
            _wheelRemainder = (int)(total % 120);
            for (int i = 0; i < Math.Abs(steps); i++)
                KeyboardVolume(steps > 0);
        }
        void Volume(double delta)
        {
            var slider = Access.Get<Slider>(_overlay, "VolumeSlider");
            slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
            PlayerHover.ShowVolumeAdjustment(_overlay, slider.Value);
        }
        void Speed(double speed)
        {
            Access.Set(_overlay, "_currentSpeed", speed);
            Access.Get<Button>(_overlay, "SpeedButton").Content = Math.Abs(speed - 1) < .001 ? "倍速" : $"{speed:0.##}×";
            Access.Call(_overlay, "UpdateSpeedOptions");
            Raise("SpeedChanged", speed);
        }
        void Raise(string name, object value) => Access.Get<Delegate?>(_overlay, name)?.DynamicInvoke(_overlay, value);
        void Feedback(string text) => Access.Call(_overlay, "ShowActionFeedback", text, false);
    }
}
