using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
namespace Yingyu.Update;

// Layout-only repair for realized chrome. Prunes collapsed views and poster
// grids so tab/library switches never walk thousands of offscreen/card nodes.
internal static class DesktopContentBounds
{
    static int warnings;
    sealed record OriginalMargin(Thickness Value);
    static readonly ConditionalWeakTable<FrameworkElement, OriginalMargin> ExitMargins = new();
    static readonly ConditionalWeakTable<DependencyObject, object> Normalized = new();
    static readonly object Marker = new();

    static IEnumerable<DependencyObject> VisibleChromeNodes(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>(64);
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is UIElement { Visibility: Visibility.Collapsed }) continue;
            if (current is Grid card && DesktopCardSurface.Owns(card)) continue;
            if (current is GridView { Name: "LatestGrid" or "CollectionGrid" or "ResumeGrid" }) continue;
            yield return current;
            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int i = count - 1; i >= 0; i--)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
    }

    internal static void Apply(DependencyObject root)
    {
        try
        {
            foreach (var node in VisibleChromeNodes(root))
            {
                if (node is FontIcon icon)
                {
                    if (!Normalized.TryGetValue(icon, out _))
                    {
                        icon.IsTextScaleFactorEnabled = false;
                        icon.Width = icon.Height = double.NaN;
                        icon.MinWidth = icon.MinHeight = 0;
                        icon.MaxWidth = icon.MaxHeight = double.PositiveInfinity;
                        icon.Margin = new(0);
                        icon.Clip = null;
                        icon.HorizontalAlignment = HorizontalAlignment.Center;
                        icon.VerticalAlignment = VerticalAlignment.Center;
                        Normalized.Add(icon, Marker);
                    }
                    continue;
                }
                if (node is Button button)
                {
                    if (!Normalized.TryGetValue(button, out _))
                    {
                        if (!DesktopCardSurface.Owns(button) && (button.Name is "CloseSettingsButton" or "HistoryBackButton" or "CollectionBackButton"
                            || button.Content?.ToString() is "返回首页" or "返回主页"
                            || UiElements.Descendants(button).OfType<TextBlock>().Any(t => t.Text is "返回首页" or "返回主页")))
                        {
                            if (button.Content is not FontIcon { Glyph: "\uE8BB" })
                                button.Content = new FontIcon { Glyph = "\uE8BB", FontSize = 20, IsTextScaleFactorEnabled = false };
                            button.Width = button.Height = button.MinWidth = button.MinHeight = 40;
                            button.HorizontalAlignment = HorizontalAlignment.Right;
                            button.Margin = new(0, button.Margin.Top, 12, button.Margin.Bottom);
                            if (VisualTreeHelper.GetParent(button) is Grid header)
                            {
                                Canvas.SetZIndex(button, 1);
                                int row = Grid.GetRow(button);
                                Grid.SetColumn(button, 0);
                                Grid.SetColumnSpan(button, Math.Max(1, header.ColumnDefinitions.Count));
                                foreach (var sibling in header.Children.OfType<FrameworkElement>().Where(e => e != button && Grid.GetRow(e) == row && Grid.GetColumn(e) == 0))
                                {
                                    var margin = ExitMargins.GetValue(sibling, e => new(e.Margin)).Value;
                                    sibling.Margin = new(margin.Left, margin.Top, margin.Right + 52, margin.Bottom);
                                }
                            }
                            DesktopCloseButton.Apply(button, ReferenceSurfaces.Palette(button));
                            ToolTipService.SetToolTip(button, "关闭当前页面");
                            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "关闭当前页面");
                        }
                        if (button.Content is IconElement btnIcon)
                        {
                            button.Padding = new(0);
                            button.HorizontalContentAlignment = HorizontalAlignment.Center;
                            button.VerticalContentAlignment = VerticalAlignment.Center;
                            if (btnIcon is FontIcon glyph && double.IsFinite(button.Width) && double.IsFinite(button.Height))
                                glyph.FontSize = Math.Min(glyph.FontSize, Math.Max(12, Math.Min(button.Width, button.Height) - 12));
                        }
                        Normalized.Add(button, Marker);
                    }
                    continue;
                }
                if (node is TextBlock text && text.FontSize >= 18 &&
                    !DesktopCardSurface.Owns(text) && !InSettings(text))
                {
                    if (!Normalized.TryGetValue(text, out _))
                    {
                        Heading(text);
                        Normalized.Add(text, Marker);
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (System.Threading.Interlocked.Increment(ref warnings) <= 4)
                try { PlaybackTransport.Write("Warning", "Desktop.Bounds", "图标或标题边界未完全应用；" + error.GetType().Name); } catch (Exception) { }
        }
    }

    static bool InSettings(DependencyObject element)
    {
        for (DependencyObject? parent = element; parent is not null;
            parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is Grid { Name: "SettingsView" }) return true;
        }
        return false;
    }

    internal static void Heading(TextBlock text)
    {
        text.TextLineBounds = TextLineBounds.Full;
        text.LineStackingStrategy = LineStackingStrategy.MaxHeight;
        text.LineHeight = 0;
        text.OpticalMarginAlignment = OpticalMarginAlignment.None;
        text.Height = double.NaN;
        text.MaxHeight = double.PositiveInfinity;
        text.Padding = new(2, 2, 2, 3);
        text.Clip = null;
    }
}
