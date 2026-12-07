using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Yingyu.Update;

// Keep the volume indicator visible independently of the playback controls.
// PlayerHover owns dismissal for both the volume flyout and this indicator.
public static class KeyboardVolumeFeedback
{
    static readonly ConditionalWeakTable<object, State> States = new();
    public static void Show(object overlay, double value)
        => States.GetValue(overlay, x => new State(x)).Show(value);
    public static void Hide(object overlay)
    {
        if (States.TryGetValue(overlay, out var state)) state.Hide();
    }
    internal static void HideAnimated(object overlay)
    {
        if (States.TryGetValue(overlay, out var state)) state.HideAnimated();
    }

    sealed class State
    {
        readonly FrameworkElement _overlay;
        readonly Grid _layer = new() { IsHitTestVisible = false };
        readonly TextBlock _text = new()
        {
            FontSize = 24, Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center
        };
        readonly TextBlock _shadow = new()
        {
            FontSize = 24, Foreground = new SolidColorBrush(Color.FromArgb(210, 0, 0, 0)),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, Margin = new Thickness(1, 1, -1, -1)
        };
        readonly Border _panel;
        Grid? _root;
        int _epoch;

        internal State(object overlay)
        {
            _overlay = (FrameworkElement)overlay;
            // A subtle glyph shadow keeps white text readable over bright
            // frames without making the small background panel opaque.
            var label = new Grid();
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(
                _shadow, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            label.Children.Add(_shadow);
            label.Children.Add(_text);
            _panel = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0), Padding = new Thickness(24, 12, 24, 12),
                CornerRadius = new CornerRadius(10), IsHitTestVisible = false,
                Background = new SolidColorBrush(Color.FromArgb(76, 40, 40, 40)),
                Visibility = Visibility.Collapsed, Child = label
            };
            _layer.Children.Add(_panel);
            _overlay.Unloaded += (_, _) => Hide();
        }

        internal void Show(double value)
        {
            if (!_overlay.IsLoaded) return;
            _epoch++;
            if (_root == null)
            {
                _root = Access.Get<Grid>(_overlay, "RootGrid");
                Grid.SetRowSpan(_layer, Math.Max(1, _root.RowDefinitions.Count));
                Grid.SetColumnSpan(_layer, Math.Max(1, _root.ColumnDefinitions.Count));
                _root.Children.Add(_layer);
            }
            var visual = ElementCompositionPreview.GetElementVisual(_panel);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
            _text.Text = $"音量 {value:0}%";
            _shadow.Text = _text.Text;
            _panel.Visibility = Visibility.Visible;
        }

        internal void HideAnimated()
        {
            if (_root == null || _panel.Visibility != Visibility.Visible || DesktopTheme.Options.ReducedMotion)
            {
                Hide();
                return;
            }
            int epoch = ++_epoch;
            var visual = ElementCompositionPreview.GetElementVisual(_panel);
            var compositor = visual.Compositor;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1.0f, 0f);
            fade.Duration = TimeSpan.FromMilliseconds(150);
            visual.StartAnimation("Opacity", fade);
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (_epoch == epoch) Hide();
            };
        }

        internal void Hide()
        {
            _epoch++;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(_panel);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
            }
            catch { }
            _panel.Visibility = Visibility.Collapsed;
            _root?.Children.Remove(_layer);
            _root = null;
        }
    }
}
