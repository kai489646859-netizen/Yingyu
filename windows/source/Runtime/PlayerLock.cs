using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Yingyu.Update;

/// Desktop player screen-lock mode: hides top bar, progress bar, hover time
/// bubble, and all control chrome while blocking mouse/keyboard triggers.
/// Only a single floating glass Unlock button appears briefly on pointer motion.
internal static class PlayerLock
{
    static readonly ConditionalWeakTable<object, State> States = new();

    internal static void Configure(object overlay) => States.GetValue(overlay, x => new State(x));

    internal static bool IsLocked(object overlay) => States.TryGetValue(overlay, out var state) && state.Locked;

    internal static void Toggle(object overlay)
    {
        Configure(overlay);
        if (States.TryGetValue(overlay, out var state)) state.Toggle();
    }

    internal static Button CreateToolbarButton(object overlay)
    {
        Configure(overlay);
        var btn = new Button
        {
            Name = "DesktopLockButton",
            Content = new FontIcon { Glyph = "\uE785", FontSize = 18 },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 24, 0),
            Padding = new Thickness(0),
            MinWidth = 44,
            MinHeight = 44,
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = DesktopVisuals.Brush(0x9914181Eu),
            BorderBrush = DesktopVisuals.Brush(0x45FFFFFFu),
            BorderThickness = new Thickness(1),
            Foreground = DesktopVisuals.Brush(0xFFFFFFFFu),
        };
        btn.Resources["ButtonBackground"] = DesktopVisuals.Brush(0x9914181Eu);
        btn.Resources["ButtonBackgroundPointerOver"] = DesktopVisuals.Brush(0xCC242C3Au);
        btn.Resources["ButtonBackgroundPressed"] = DesktopVisuals.Brush(0xE62D3748u);
        btn.Resources["ButtonForeground"] = DesktopVisuals.Brush(0xFFFFFFFFu);
        btn.Resources["ButtonForegroundPointerOver"] = DesktopVisuals.Brush(0xFFFFFFFFu);
        btn.Resources["ButtonForegroundPressed"] = DesktopVisuals.Brush(0xFFFFFFFFu);
        btn.Resources["ButtonBorderBrush"] = DesktopVisuals.Brush(0x45FFFFFFu);
        btn.Resources["ButtonBorderBrushPointerOver"] = DesktopVisuals.Brush(0x78FFFFFFu);
        btn.Resources["ButtonBorderBrushPressed"] = DesktopVisuals.Brush(0x99FFFFFFu);
        Canvas.SetZIndex(btn, 55);
        ToolTipService.SetToolTip(btn, "锁定播放控制栏（Ctrl+L）");
        btn.Click += (_, _) => Toggle(overlay);
        return btn;
    }

    sealed class State
    {
        readonly object _overlay;
        readonly Grid _root;
        readonly Grid _chrome;
        readonly Border? _bubble;
        readonly Button _unlockButton;
        readonly DispatcherQueueTimer _hideUnlock;
        bool _suppressCallback;
        internal bool Locked { get; private set; }

        internal State(object overlay)
        {
            _overlay = overlay;
            _root = Access.Get<Grid>(overlay, "RootGrid");
            _chrome = Access.Get<Grid>(overlay, "ChromeLayer");
            _bubble = Access.Get<Border?>(overlay, "SeekPreviewBubble");

            _unlockButton = new Button
            {
                Name = "DesktopUnlockButton",
                Content = new FontIcon { Glyph = "\uE72E", FontSize = 18, Foreground = DesktopVisuals.Brush(0xFFFFFFFFu) },
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 24, 0),
                Padding = new Thickness(0),
                MinWidth = 44,
                MinHeight = 44,
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(22),
                Background = DesktopVisuals.Brush(0xCC14181Eu),
                BorderBrush = DesktopVisuals.Brush(0x55FFFFFFu),
                BorderThickness = new Thickness(1),
                Visibility = Visibility.Collapsed,
            };
            Grid.SetRow(_unlockButton, 0);
            Grid.SetColumn(_unlockButton, 0);
            Grid.SetRowSpan(_unlockButton, Math.Max(1, _root.RowDefinitions.Count));
            Grid.SetColumnSpan(_unlockButton, Math.Max(1, _root.ColumnDefinitions.Count));
            _unlockButton.Resources["ButtonBackground"] = DesktopVisuals.Brush(0xCC14181Eu);
            _unlockButton.Resources["ButtonBackgroundPointerOver"] = DesktopVisuals.Brush(0xE8242C3Au);
            _unlockButton.Resources["ButtonBackgroundPressed"] = DesktopVisuals.Brush(0xFF2D3748u);
            _unlockButton.Resources["ButtonForeground"] = DesktopVisuals.Brush(0xFFFFFFFFu);
            _unlockButton.Resources["ButtonForegroundPointerOver"] = DesktopVisuals.Brush(0xFFFFFFFFu);
            _unlockButton.Resources["ButtonForegroundPressed"] = DesktopVisuals.Brush(0xFFFFFFFFu);
            _unlockButton.Resources["ButtonBorderBrush"] = DesktopVisuals.Brush(0x55FFFFFFu);
            _unlockButton.Resources["ButtonBorderBrushPointerOver"] = DesktopVisuals.Brush(0x88FFFFFFu);
            Canvas.SetZIndex(_unlockButton, 95);
            ToolTipService.SetToolTip(_unlockButton, "点击解锁控制栏（Ctrl+L）");
            _unlockButton.Click += (_, _) => SetLocked(false);

            _hideUnlock = _root.DispatcherQueue.CreateTimer();
            _hideUnlock.IsRepeating = false;
            _hideUnlock.Interval = TimeSpan.FromSeconds(3);
            _hideUnlock.Tick += (_, _) => _unlockButton.Visibility = Visibility.Collapsed;

            if (!_root.Children.Contains(_unlockButton))
                _root.Children.Add(_unlockButton);

            _chrome.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => EnforceChromeHidden());
            _chrome.RegisterPropertyChangedCallback(UIElement.OpacityProperty, (_, _) => EnforceChromeHidden());

            _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, _) => OnLockedPointer()), true);
            _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
            {
                if (!Locked) return;
                // Allow clicks on the unlock button itself; absorb everything else.
                for (DependencyObject? n = e.OriginalSource as DependencyObject; n != null; n = VisualTreeHelper.GetParent(n))
                {
                    if (ReferenceEquals(n, _unlockButton)) return;
                }
                OnLockedPointer();
                e.Handled = true;
            }), true);
        }

        void EnforceChromeHidden()
        {
            if (!Locked || _suppressCallback) return;
            _suppressCallback = true;
            try
            {
                if (_chrome.Visibility != Visibility.Collapsed) _chrome.Visibility = Visibility.Collapsed;
                if (_chrome.Opacity != 0) _chrome.Opacity = 0;
                if (_bubble != null && _bubble.Visibility != Visibility.Collapsed) _bubble.Visibility = Visibility.Collapsed;
            }
            finally { _suppressCallback = false; }
        }

        void OnLockedPointer()
        {
            if (!Locked) return;
            _unlockButton.Visibility = Visibility.Visible;
            _hideUnlock.Stop();
            _hideUnlock.Start();
        }

        internal void Toggle() => SetLocked(!Locked);

        void SetLocked(bool value)
        {
            if (Locked == value) return;
            Locked = value;
            _hideUnlock.Stop();
            if (Locked)
            {
                PlayerMenus.CloseTools(_overlay);
                _suppressCallback = true;
                try
                {
                    _chrome.IsHitTestVisible = false;
                    _chrome.Opacity = 0;
                    _chrome.Visibility = Visibility.Collapsed;
                    if (_bubble != null) _bubble.Visibility = Visibility.Collapsed;
                }
                finally { _suppressCallback = false; }
                _unlockButton.Visibility = Visibility.Visible;
                _hideUnlock.Start();
                try { Access.Call(_overlay, "ShowActionFeedback", "已锁定控制栏", false); } catch { }
            }
            else
            {
                _unlockButton.Visibility = Visibility.Collapsed;
                _suppressCallback = true;
                try
                {
                    _chrome.IsHitTestVisible = true;
                    _chrome.Visibility = Visibility.Visible;
                    _chrome.Opacity = 1;
                }
                finally { _suppressCallback = false; }
                try
                {
                    Access.Call(_overlay, "ShowControlsTemporarily");
                    Access.Call(_overlay, "ShowActionFeedback", "已解锁控制栏", false);
                }
                catch { }
            }
        }
    }
}
