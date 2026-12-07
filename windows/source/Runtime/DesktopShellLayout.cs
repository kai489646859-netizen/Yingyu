using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Yingyu.Update;

// Styles the existing shell and settings navigation.
internal static class DesktopShellLayout
{
    sealed class SettingsRailState : DependencyObject
    {
        internal static readonly DependencyProperty OriginalPadding=DependencyProperty.RegisterAttached(
            "OriginalSettingsRailPadding",typeof(object),typeof(SettingsRailState),new PropertyMetadata(null));
    }
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    internal const string LogCenterTag = "YingyuLogCenter";
    static readonly (string Tag, string Label, string Icon)[] SettingsCategories =
    [
        ("ExperienceSettingsSection", "观影与播放", SettingsCategoryIcons.Playback),
        ("AppearanceSettingsSection", "界面与外观", SettingsCategoryIcons.Appearance),
        ("CacheSettingsSection", "存储与缓存", SettingsCategoryIcons.Storage),
        ("AccountSettingsSection", "账号与网络", SettingsCategoryIcons.Network),
        (LogCenterTag, "高级与备份", SettingsCategoryIcons.Advanced),
        ("AboutSettingsSection", "关于映屿", SettingsCategoryIcons.About),
    ];
    static readonly ConditionalWeakTable<Button, RailCategory> RailCategories = new();

    sealed class RailCategory
    {
        internal readonly Border Marker = new()
        {
            Width = 3, Height = 18, CornerRadius = new(2), VerticalAlignment = VerticalAlignment.Center,
        };
        internal readonly Microsoft.UI.Xaml.Shapes.Path Icon;
        internal readonly TextBlock Label;

        internal RailCategory(Button button, string label, string geometry)
        {
            Icon = SettingsCategoryIcons.Create(geometry);
            Icon.Width = Icon.Height = 17;
            Icon.VerticalAlignment = VerticalAlignment.Center;
            Label = new TextBlock
            {
                Text = label, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var content = new Grid();
            content.ColumnDefinitions.Add(new() { Width = new(12) });
            content.ColumnDefinitions.Add(new() { Width = new(32) });
            content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            content.Children.Add(Marker);
            Grid.SetColumn(Icon, 1); content.Children.Add(Icon);
            Grid.SetColumn(Label, 2); content.Children.Add(Label);
            button.Content = content;
            AutomationProperties.SetName(button, label);
        }
    }

    static T? Find<T>(FrameworkElement page,string name) where T:class
        =>page.GetType().GetField(name,Flags)?.GetValue(page) as T??page.FindName(name) as T;

    static bool? GetSettingsSelection(FrameworkElement page, Button button, bool logCenterActive)
    {
        if (button.Tag is not string target) return null;
        if (target == LogCenterTag) return logCenterActive;
        if (!target.EndsWith("SettingsSection", StringComparison.Ordinal) ||
            Find<FrameworkElement>(page, target) is not { } section) return null;
        return !logCenterActive && section.Visibility == Visibility.Visible;
    }

    static void PaintSettingsSelection(Button button, DesktopThemePalette palette, bool dark, bool selected)
    {
        DesktopLiquidGlass.Apply(button, palette, selected ? GlassButtonVariant.Selected : GlassButtonVariant.Toolbar, dark,
            settingsControl: true);
        button.Foreground = DesktopVisuals.Brush(selected ? DesktopLiquidGlass.SelectedForeground(palette) : palette.Text);
        var category = SettingsCategories.FirstOrDefault(item => Equals(button.Tag, item.Tag));
        if (category.Tag == null && Equals(button.Tag, "DiagnosticsSettingsSection"))
            category = SettingsCategories[4];
        if (category.Tag != null)
        {
            var item = RailCategories.GetValue(button, control => new RailCategory(control, category.Label, category.Icon));
            item.Marker.Background = DesktopVisuals.Brush(palette.Text);
            item.Marker.Opacity = selected ? 1 : 0;
            item.Icon.Fill = selected ? button.Foreground : DesktopVisuals.Brush(palette.Secondary);
            item.Label.Foreground = button.Foreground;
            item.Label.FontSize = button.FontSize;
            item.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Medium;
        }
        foreach (string key in new[] { "ButtonForeground", "ButtonForegroundPointerOver", "ButtonForegroundPressed" })
            button.Resources[key] = button.Foreground;
        button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        AutomationProperties.SetItemStatus(button, selected ? "当前位置" : "");
    }

    static int CategoryOrder(Button button)
        => Equals(button.Tag, "DiagnosticsSettingsSection")
            ? 4 : Array.FindIndex(SettingsCategories, item => Equals(button.Tag, item.Tag));

    static Button[] OrderedSettingsButtons(Border sidebar)
    {
        var buttons = UiElements.Descendants(sidebar).OfType<Button>()
            .Where(button => CategoryOrder(button) >= 0).ToArray();
        if (buttons.Any(button => Equals(button.Tag, LogCenterTag)))
        {
            foreach (var duplicate in buttons.Where(button => Equals(button.Tag, "DiagnosticsSettingsSection")))
                duplicate.Visibility = Visibility.Collapsed;
            buttons = buttons.Where(button => !Equals(button.Tag, "DiagnosticsSettingsSection")).ToArray();
        }
        foreach (var group in buttons.GroupBy(button => VisualTreeHelper.GetParent(button)).Where(g => g.Key is StackPanel))
        {
            var panel = (StackPanel)group.Key!;
            panel.Spacing = 8;
            var sorted = group.OrderBy(CategoryOrder).ToArray();
            int first = group.Min(panel.Children.IndexOf);
            for (int i = 0; i < sorted.Length; i++)
            {
                if (panel.Children[first + i] == sorted[i]) continue;
                panel.Children.Remove(sorted[i]);
                panel.Children.Insert(first + i, sorted[i]);
            }
        }
        return buttons;
    }

    internal static void UpdateSettingsSelection(FrameworkElement page)
    {
        if (Find<Grid>(page, "SettingsView") is not { } grid) return;
        var palette = ReferenceSurfaces.Palette(page);
        bool dark = (palette.Background & 0xFFFFFF) < 0x808080;
        bool logCenterActive = LogCenterLauncher.IsActive(page);
        foreach (var sidebar in grid.Children.OfType<Border>().Where(border => Grid.GetColumn(border) == 0 && border.Name != "DesktopAccountToolbar"))
        {
            foreach (var button in OrderedSettingsButtons(sidebar))
            {
                if (GetSettingsSelection(page, button, logCenterActive) is { } selected)
                    PaintSettingsSelection(button, palette, dark, selected);
            }
        }
    }

    internal static void Apply(FrameworkElement page,DesktopThemeOptions options,DesktopThemePalette palette)
    {
        DesktopShellActions.Apply(page,options,palette);
        foreach(string name in new[]{"ShellGrid","SettingsView"})
        {
            if(Find<Grid>(page,name) is not {} grid)continue;
            foreach(var sidebar in grid.Children.OfType<Border>().Where(border=>Grid.GetColumn(border)==0&&border.Name!="DesktopAccountToolbar"))
            {
                sidebar.Margin=new Thickness(0);sidebar.CornerRadius=new CornerRadius(0);
                sidebar.BorderThickness=new Thickness(0,0,1,0);
                sidebar.BorderBrush=DesktopVisuals.Brush(palette.Outline);sidebar.Background=DesktopMaterial.Surface(options,palette);
                if(name!="SettingsView")continue;
                bool cinema=options.CinemaMode;
                bool logCenterActive = LogCenterLauncher.IsActive(page);
                double width=page.ActualWidth;
                double scale=Math.Clamp(width/1920,.65,1.25);
                if(cinema)
                {
                    if(sidebar.GetValue(SettingsRailState.OriginalPadding) is null)
                        sidebar.SetValue(SettingsRailState.OriginalPadding,sidebar.Padding);
                    sidebar.Margin=new Thickness(width<840?10:Math.Clamp(width*.035,20,64),
                        width<840?18:56*scale,width<840?6:12*scale,24);
                    sidebar.Padding=new Thickness(width<840?10:14,18,width<840?10:14,18);
                    sidebar.CornerRadius=new CornerRadius(24);
                    sidebar.BorderThickness=new Thickness(0);
                    sidebar.Background=DesktopVisuals.Brush(0);
                }
                else if(sidebar.GetValue(SettingsRailState.OriginalPadding) is Thickness original)
                {
                    sidebar.Padding=original;
                    sidebar.Margin=new Thickness(0);
                    sidebar.CornerRadius=new CornerRadius(0);
                    sidebar.ClearValue(SettingsRailState.OriginalPadding);
                }
                foreach(var button in OrderedSettingsButtons(sidebar))
                {
                    if (GetSettingsSelection(page, button, logCenterActive) is not { } selected) continue;
                    bool dark=(palette.Background&0xFFFFFF)<0x808080;
                    button.CornerRadius=new CornerRadius(cinema?16:Math.Min(options.Radius,12));
                    double height=cinema?Math.Max(46,46*scale):44;
                    button.Height=height;button.MinHeight=height;
                    button.Padding=new Thickness(14,7,14,7);
                    button.FontSize=cinema?Math.Max(15,15*scale):15;
                    button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                    PaintSettingsSelection(button, palette, dark, selected);
                }
            }
        }
    }
}
