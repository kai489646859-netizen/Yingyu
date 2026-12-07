using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Data;

namespace Yingyu.Update;

// Keep each existing control instance, binding, Header and event handler.
internal static class SettingsPresentation
{
    static readonly ConditionalWeakTable<FrameworkElement,object> Wrapped=new();
    static readonly ConditionalWeakTable<Border,CardHoverState> CardStates=new();
    static readonly ConditionalWeakTable<Border,SectionStamp> SectionStamps=new();
    static readonly ConditionalWeakTable<Grid,ChromeStamp> ChromeStamps=new();
    sealed class SectionStamp
    {
        internal DesktopThemePalette Palette;
        internal bool Cinema;
        internal int ScaleBucket;
    }
    sealed class ChromeStamp
    {
        internal DesktopThemePalette Palette;
        internal bool Cinema;
    }
    sealed class CardHoverState
    {
        internal Brush? NormalBg, HoverBg, NormalBorder, HoverBorder;
        internal bool Hooked;
    }
    internal static void AnimateSection(FrameworkElement? section, float fromOffsetY = 32f)
    {
        if (section is null || !section.IsLoaded || DesktopTheme.Options.ReducedMotion) return;
        DesktopMotion.TransitionView(section, fromOffsetY: fromOffsetY, durationMs: 300);
    }
    sealed class LabelState : DependencyObject
    {
        internal static readonly DependencyProperty OriginalSize=DependencyProperty.RegisterAttached(
            "OriginalSettingsLabelSize",typeof(double),typeof(LabelState),new PropertyMetadata(double.NaN));
        internal static readonly DependencyProperty OriginalVisibility=DependencyProperty.RegisterAttached(
            "OriginalSettingsHeadingVisibility",typeof(int),typeof(LabelState),new PropertyMetadata(-1));
    }
    internal static void Invalidate(Border? section)
    {
        if (section is not null) SectionStamps.Remove(section);
    }

    static IEnumerable<Panel> LogicalPanels(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is Panel panel)
            {
                yield return panel;
                foreach (var child in panel.Children) queue.Enqueue(child);
            }
            else if (current is Border { Child: { } borderChild })
            {
                queue.Enqueue(borderChild);
            }
            else if (current is ContentControl { Content: DependencyObject content } && current is not ComboBox and not Button and not ToggleSwitch)
            {
                queue.Enqueue(content);
            }
        }
    }

    static IEnumerable<Border> LogicalRowCards(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is Border border)
            {
                if (border.Name == "SettingsRowSurface")
                {
                    yield return border;
                    continue;
                }
                if (border.Child is not null) queue.Enqueue(border.Child);
            }
            else if (current is Panel panel)
            {
                foreach (var child in panel.Children) queue.Enqueue(child);
            }
            else if (current is ContentControl { Content: DependencyObject content } && current is not ComboBox and not Button and not ToggleSwitch)
            {
                queue.Enqueue(content);
            }
        }
    }

    static readonly DataTemplate HiddenHeader=(DataTemplate)XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Grid Visibility='Collapsed'/></DataTemplate>");
    static readonly ConditionalWeakTable<Control, Dictionary<string, SolidColorBrush>> ControlBrushes = new();

    static void ControlBrush(Control control, string key, uint color)
    {
        var brushes = ControlBrushes.GetOrCreateValue(control);
        if (brushes.TryGetValue(key, out var existing))
            existing.Color = DesktopMaterial.Color(color);
        else
        {
            var brush = DesktopVisuals.Brush(color);
            brushes.Add(key, brush);
            control.Resources[key] = brush;
        }
    }

    static void PaintSettingsInputs(Border section, DesktopThemePalette palette, bool dark)
    {
        var highContrast = DesktopLiquidGlass.IsHighContrast(palette);
        var switchBlue = highContrast ? palette.Accent : dark ? 0xFF0EA5E9u : 0xFF0284C7u;
        foreach (var toggle in UiElements.Descendants(section).OfType<ToggleSwitch>())
        {
            foreach (var suffix in new[] { "", "PointerOver", "Pressed" })
            {
                ControlBrush(toggle, "ToggleSwitchFillOn" + suffix, switchBlue);
                ControlBrush(toggle, "ToggleSwitchStrokeOn" + suffix, switchBlue);
                ControlBrush(toggle, "ToggleSwitchKnobFillOn" + suffix, highContrast ? palette.Background : 0xFFFFFFFFu);
            }
        }
        foreach (var combo in UiElements.Descendants(section).OfType<ComboBox>())
        {
            combo.CornerRadius = new CornerRadius(16);
            combo.Background = DesktopVisuals.Brush(highContrast ? palette.Surface : 0);
            combo.BorderBrush = DesktopVisuals.Brush(highContrast ? palette.Text : 0xDD748090u);
            foreach (var suffix in new[] { "", "PointerOver", "Pressed" })
            {
                ControlBrush(combo, "ComboBoxBackground" + suffix, highContrast ? palette.Surface : 0);
                ControlBrush(combo, "ComboBoxBorderBrush" + suffix, highContrast ? palette.Text : 0xDD748090u);
            }
        }
    }

    internal static void Apply(FrameworkElement page)
    {
        var p=ReferenceSurfaces.Palette(page);
        bool cinema=DesktopTheme.Options.CinemaMode;
        double scale=Math.Clamp(page.ActualWidth/1920,.64,1.2);
        int scaleBucket=(int)Math.Round(scale*20);
        // The retained XBF settings close button is unnamed and uses E711.
        // Color that existing control without changing its handler or geometry.
        if(Access.Get<object?>(page,"SettingsView") is Grid settings)
        {
            bool chromeDirty = !ChromeStamps.TryGetValue(settings, out var chromeStamp)
                || chromeStamp.Palette != p || chromeStamp.Cinema != cinema;
            if (chromeDirty)
            {
                chromeStamp = ChromeStamps.GetValue(settings, _ => new ChromeStamp());
                chromeStamp.Palette = p;
                chromeStamp.Cinema = cinema;
                settings.Background = DesktopVisuals.Brush(p.Background);
                var rail=settings.Children.OfType<Border>().FirstOrDefault(border=>Grid.GetColumn(border)==0);
                var railTitle=rail==null?null:UiElements.Descendants(rail).OfType<TextBlock>().FirstOrDefault(text=>text.Text=="设置");
                foreach(var title in UiElements.Descendants(settings).OfType<TextBlock>().Where(text=>text.Text=="设置"&&text!=railTitle))
                {
                    if(cinema&&railTitle!=null)
                    {
                        if((int)title.GetValue(LabelState.OriginalVisibility)<0)
                            title.SetValue(LabelState.OriginalVisibility,(int)title.Visibility);
                        title.Visibility=Visibility.Collapsed;
                    }
                    else if((int)title.GetValue(LabelState.OriginalVisibility) is >=0 and var original)
                    {
                        title.Visibility=(Visibility)original;
                        title.ClearValue(LabelState.OriginalVisibility);
                    }
                }
                bool dark=(p.Background&0xFFFFFF)<0x808080;
                double topClear = DesktopWindowSurface.CaptionInset(page);
                foreach(var close in UiElements.Descendants(settings).OfType<Button>().Where(b=>b.Content is FontIcon{Glyph:"\uE711"}))
                {
                    close.CornerRadius=new(20);
                    if (topClear > 0 && close.Margin.Top < topClear + 8)
                        close.Margin = new Thickness(close.Margin.Left, topClear + 8, close.Margin.Right, close.Margin.Bottom);
                    close.Foreground=DesktopVisuals.Brush(p.Text);
                    if(close.Content is FontIcon closeIcon) closeIcon.Foreground=DesktopVisuals.Brush(p.Text);
                    DesktopLiquidGlass.Apply(close,p,GlassButtonVariant.Toolbar,dark,settingsControl:true);
                }
                if(Access.Get<object?>(page,"ExperienceSettingsSearch") is TextBox settingsSearch)
                {
                    settingsSearch.CornerRadius=new(18);
                    settingsSearch.MinHeight=38;
                    settingsSearch.Padding=new Thickness(14,7,14,7);
                    settingsSearch.BorderBrush=DesktopVisuals.Brush(p.Outline);
                    settingsSearch.Background=DesktopVisuals.Brush(0);
                    settingsSearch.Foreground=DesktopVisuals.Brush(p.Text);
                    foreach(var suffix in new[]{"","PointerOver","Focused","Disabled"})
                    {
                        settingsSearch.Resources["TextControlBackground"+suffix]=DesktopVisuals.Brush(0);
                        settingsSearch.Resources["TextControlForeground"+suffix]=DesktopVisuals.Brush(p.Text);
                        settingsSearch.Resources["TextControlPlaceholderForeground"+suffix]=DesktopVisuals.Brush(p.Secondary);
                    }
                }
            }
        }
        if(Access.Get<object?>(page,"AlphabeticalLibraryNavigationToggle") is ToggleSwitch alphabetical && alphabetical.Visibility!=Visibility.Collapsed){
            alphabetical.Visibility=Visibility.Collapsed;
            for(var parent=VisualTreeHelper.GetParent(alphabetical);parent!=null;parent=VisualTreeHelper.GetParent(parent))
                if(parent is Border{Name:"SettingsRowSurface"} card){card.Visibility=Visibility.Collapsed;break;}
        }
        if(Access.Get<object?>(page,"AboutSettingsSection") is Border { Visibility: Visibility.Visible } aboutSection)
        {
            if(!SectionStamps.TryGetValue(aboutSection,out var aboutStamp)||aboutStamp.Palette!=p||aboutStamp.Cinema!=cinema||aboutStamp.ScaleBucket!=scaleBucket)
            {
                AboutPresentation.Apply(page,p);
            }
        }
        foreach(var name in new[]{"AccountSettingsSection","AppearanceSettingsSection","ExperienceSettingsSection","CacheSettingsSection","DiagnosticsSettingsSection","AboutSettingsSection"})
        {
            if(Access.Get<object?>(page,name) is not Border section || section.Visibility != Visibility.Visible)continue;
            if(SectionStamps.TryGetValue(section,out var stamp)&&stamp.Palette==p&&stamp.Cinema==cinema&&stamp.ScaleBucket==scaleBucket)continue;
            bool buildRows = stamp is null;
            stamp=SectionStamps.GetValue(section,_=>new SectionStamp());
            stamp.Palette=p;stamp.Cinema=cinema;stamp.ScaleBucket=scaleBucket;
            bool darkSection=(p.Background&0xFFFFFF)<0x808080;
            foreach(var action in UiElements.Descendants(section).OfType<Button>().Where(b=>b.Tag is not string t||!t.EndsWith("SettingsSection",StringComparison.Ordinal)))
            {
                if(action.Content is FontIcon{Glyph:"\uE711"})continue;
                if(InInputControl(action,section))continue;
                action.CornerRadius=new(20);
                action.MinHeight=Math.Max(action.MinHeight,36);
                action.Padding=action.Padding==default?new Thickness(16,8,16,8):action.Padding;
                action.Foreground=DesktopVisuals.Brush(p.Text);
                DesktopLiquidGlass.Apply(action,p,GlassButtonVariant.Neutral,darkSection,settingsControl:true);
            }
            section.Background=DesktopVisuals.Brush(0);section.BorderThickness=new(0);section.Padding=new(0);section.CornerRadius=new(0);
            if(name=="DiagnosticsSettingsSection")
                foreach(var label in HeaderTexts(section))
                {
                    label.TextWrapping=TextWrapping.Wrap;
                    label.TextTrimming=TextTrimming.None;
                }
            foreach(var panel in buildRows ? LogicalPanels(section).ToArray() : [])
            {
                if(InControl(panel,section))continue;
                foreach(var child in panel.Children.OfType<FrameworkElement>().ToArray())
                {
                    if(child.Visibility==Visibility.Collapsed||Wrapped.TryGetValue(child,out _))continue;
                    FrameworkElement? row=null;
                    if(child is Grid grid&&grid.Children.Any(IsEditor)&&grid.Children.Any(c=>c is TextBlock or StackPanel)){
                        row=child;var editor=grid.Children.OfType<FrameworkElement>().First(IsEditor);int column=Grid.GetColumn(editor);
                        if(grid.ColumnDefinitions.Count==2&&Grid.GetColumnSpan(editor)==1){grid.ColumnDefinitions[column].Width=new(230);grid.ColumnDefinitions[1-column].Width=new(1,GridUnitType.Star);grid.ColumnSpacing=20;editor.HorizontalAlignment=HorizontalAlignment.Stretch;grid.SizeChanged+=(_,e)=>{bool narrow=e.NewSize.Width<480;grid.RowSpacing=narrow?8:0;editor.HorizontalAlignment=narrow?HorizontalAlignment.Left:HorizontalAlignment.Right;grid.ColumnDefinitions[1-column].Width=new(1,GridUnitType.Star);grid.ColumnDefinitions[column].Width=new(narrow?0:230);Grid.SetColumn(editor,narrow?1-column:column);Grid.SetRow(editor,narrow?1:0);if(narrow&&grid.RowDefinitions.Count<2){grid.RowDefinitions.Add(new(){Height=GridLength.Auto});grid.RowDefinitions.Add(new(){Height=GridLength.Auto});}};}
                    }
                    else if(child is StackPanel block&&block.Children.Count>1&&block.Children.Count(c=>c is ComboBox or NumberBox or Slider)==1&&block.Children.All(c=>c is TextBlock or ComboBox or NumberBox or Slider))
                    {
                        var editor=block.Children.OfType<Control>().Single();var labels=block.Children.OfType<TextBlock>().ToArray();
                        if(editor.Visibility==Visibility.Collapsed)continue;
                        block.Children.Clear();var layout=new Grid{ColumnSpacing=20,RowSpacing=0};layout.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});layout.ColumnDefinitions.Add(new(){Width=new(230)});layout.RowDefinitions.Add(new(){Height=GridLength.Auto});layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
                        var text=new StackPanel{Spacing=4,VerticalAlignment=VerticalAlignment.Center};foreach(var label in labels){label.TextWrapping=TextWrapping.Wrap;text.Children.Add(label);}layout.Children.Add(text);Grid.SetColumn(editor,1);editor.VerticalAlignment=VerticalAlignment.Center;layout.Children.Add(editor);block.Children.Add(layout);
                        layout.SizeChanged+=(_,e)=>{bool narrow=e.NewSize.Width<500;layout.RowSpacing=narrow?8:0;layout.ColumnDefinitions[1].Width=new(narrow?0:230);Grid.SetColumn(editor,narrow?0:1);Grid.SetRow(editor,narrow?1:0);};row=block;
                    }
                    else if(child is ToggleSwitch toggle&&toggle.Header is {} headerValue)
                    {
                        var layout=new Grid{Name="SettingsToggleRow",ColumnSpacing=20,RowSpacing=0};
                        layout.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});layout.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
                        var text=new StackPanel{Spacing=4,VerticalAlignment=VerticalAlignment.Center};
                        var headers=headerValue is DependencyObject node?HeaderTexts(node).ToArray():[];
                        if(headers.Any(t=>t.Inlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>().Any()))continue;
                        if(headers.Length==0)text.Children.Add(new TextBlock{Text=headerValue.ToString(),FontSize=15,TextWrapping=TextWrapping.Wrap});
                        else foreach(var original in headers){var label=new TextBlock{FontSize=Math.Clamp(original.FontSize,12,15),FontWeight=original.FontWeight,TextWrapping=TextWrapping.Wrap};label.SetBinding(TextBlock.TextProperty,new Binding{Source=original,Path=new("Text"),Mode=BindingMode.OneWay});text.Children.Add(label);}
                        layout.Children.Add(text);
                        int at=panel.Children.IndexOf(toggle);panel.Children.RemoveAt(at);panel.Children.Insert(at,layout);toggle.HeaderTemplate=HiddenHeader;toggle.Loaded+=(_,_)=>HideHeader(toggle);HideHeader(toggle);toggle.Height=double.NaN;toggle.MinHeight=32;toggle.MinWidth=0;toggle.Margin=new(0);toggle.Padding=new(0);toggle.VerticalAlignment=VerticalAlignment.Center;Grid.SetColumn(toggle,1);layout.Children.Add(toggle);
                        layout.SizeChanged+=(_,e)=>{bool narrow=e.NewSize.Width<480;layout.RowSpacing=narrow?8:0;Grid.SetColumn(toggle,narrow?0:1);Grid.SetRow(toggle,narrow?1:0);toggle.HorizontalAlignment=narrow?HorizontalAlignment.Left:HorizontalAlignment.Right;};
                        row=layout;
                    }
                    if(row==null)continue;
                    row.Margin=new(0);row.MinHeight=0;row.Height=double.NaN;if(row is Grid rowGrid)rowGrid.Padding=new(0);
                    foreach(var editor in UiElements.Descendants(row).OfType<Control>().Where(c=>c is ComboBox or NumberBox or TextBox or PasswordBox)){editor.Height=editor is TextBox or PasswordBox?double.NaN:32;editor.MinHeight=editor is TextBox or PasswordBox?36:32;if(editor is TextBox or PasswordBox){editor.Width=double.NaN;editor.Padding=new(10,6,10,6);}editor.Margin=new(0);editor.MaxWidth=230;editor.MinWidth=0;editor.HorizontalAlignment=HorizontalAlignment.Right;}
                    foreach(var toggle in UiElements.Descendants(row).OfType<ToggleSwitch>().Where(t=>t.Header==null||ReferenceEquals(t.HeaderTemplate,HiddenHeader))){toggle.Height=double.NaN;toggle.MinHeight=32;toggle.MinWidth=0;toggle.HorizontalAlignment=HorizontalAlignment.Right;toggle.Margin=new(0);toggle.Padding=new(0);HideHeader(toggle);}
                    int index=panel.Children.IndexOf(row);panel.Children.RemoveAt(index);
                    int rowIndex=Grid.GetRow(row),columnIndex=Grid.GetColumn(row),rowSpan=Grid.GetRowSpan(row),columnSpan=Grid.GetColumnSpan(row);Grid.SetRow(row,0);Grid.SetRowSpan(row,1);Grid.SetColumnSpan(row,1);
                    var card=CreateRowCard(row);
                    if (panel is Grid { RowDefinitions.Count: > 0 } rowParent)
                    {
                        rowParent.RowSpacing = 0;
                        card.Margin = new Thickness(0, 0, 0, 12);
                    }
                    card.SetBinding(UIElement.VisibilityProperty,new Binding{Source=row,Path=new("Visibility"),Mode=BindingMode.OneWay});
                    Grid.SetRow(card,rowIndex);Grid.SetColumn(card,columnIndex);Grid.SetRowSpan(card,rowSpan);Grid.SetColumnSpan(card,columnSpan);
                    panel.Children.Insert(index,card);
                }
            }
            PaintSettingsInputs(section, p, darkSection);
            bool darkCards=darkSection;
            bool highContrast=DesktopLiquidGlass.IsHighContrast(p);
            var settingsSurface = DesktopVisuals.Brush(darkCards ? 0xE0171D2Au : 0xF2FFFFFFu);
            foreach(var card in LogicalRowCards(section).ToArray())
            {
                foreach(var toggle in UiElements.Descendants(card).OfType<ToggleSwitch>().Where(t=>t.Header==null||ReferenceEquals(t.HeaderTemplate,HiddenHeader)))HideHeader(toggle);
                card.MinHeight=cinema?Math.Max(66,78*scale):58;
                card.Padding=cinema?new Thickness(20*scale,13,20*scale,13):new Thickness(16,11,16,11);
                card.CornerRadius=new(cinema?20:14);
                var normalBg=highContrast?DesktopVisuals.Brush(p.Surface):settingsSurface;
                var hoverBg=highContrast?DesktopVisuals.Brush(p.Hover):DesktopVisuals.Brush(darkCards?0xF2232B3Bu:0xFFF2F6FCu);
                var normalBorder=highContrast?DesktopVisuals.Brush(p.Text):DesktopVisuals.Brush(darkCards?0x1CFFFFFFu:0x140F172Au);
                var hoverBorder=highContrast?DesktopVisuals.Brush(p.Accent):normalBorder;
                card.Background=normalBg;
                card.BorderBrush=normalBorder;
                var state=CardStates.GetValue(card,_=>new CardHoverState());
                state.NormalBg=normalBg;state.HoverBg=hoverBg;state.NormalBorder=normalBorder;state.HoverBorder=hoverBorder;
                if(!state.Hooked)
                {
                    state.Hooked=true;
                    card.PointerEntered+=(_,_)=>{if(state.HoverBg!=null)card.Background=state.HoverBg;if(state.HoverBorder!=null)card.BorderBrush=state.HoverBorder;};
                    card.PointerExited+=(_,_)=>{if(state.NormalBg!=null)card.Background=state.NormalBg;if(state.NormalBorder!=null)card.BorderBrush=state.NormalBorder;};
                }
                if(card.Child is Grid frame)
                {
                    frame.ColumnSpacing=cinema?18*scale:16;
                    frame.ColumnDefinitions[0].Width=new(cinema?Math.Max(38,44*scale):36);
                }
                foreach(var badge in UiElements.Descendants(card).OfType<Border>().Where(b=>b.Name=="SettingsIconBadge"))
                {
                    badge.Width=badge.Height=cinema?Math.Max(36,40*scale):34;
                    badge.CornerRadius=new(cinema?12:10);
                    badge.Background=highContrast?DesktopVisuals.Brush(p.Surface):DesktopVisuals.Brush((p.Accent&0xFFFFFF)|(darkCards?0x28_000000u:0x14_000000u));
                    badge.BorderBrush=highContrast?DesktopVisuals.Brush(p.Text):DesktopVisuals.Brush(0);
                }
                foreach(var icon in UiElements.Descendants(card).OfType<FontIcon>().Where(i=>i.Name=="SettingsCardIcon"))
                {
                    icon.Foreground=DesktopVisuals.Brush(highContrast?p.Text:p.Accent);
                    icon.FontSize=cinema?Math.Max(18,20*scale):18;
                }
                bool firstLabel=true;
                // Read the label elements even while a window resize or
                // category change is rebuilding their visual parents.
                foreach(var text in HeaderTexts(card))
                {
                    if (text.Text == "记住窗口大小")
                        text.Text = "记住窗口大小与位置";
                    else if (text.Text == "下次打开时恢复上次的大小和最大化状态。")
                        text.Text = "下次打开时恢复上次的窗口大小、位置和最大化状态；关闭后每次默认以最大化窗口启动。";
                    text.Foreground=DesktopVisuals.Brush(firstLabel?p.Text:p.Secondary);
                    // Keep the original size on the XAML object so the value
                    // survives collection of its managed WinRT projection.
                    double original=(double)text.GetValue(LabelState.OriginalSize);
                    if(double.IsNaN(original))text.SetValue(LabelState.OriginalSize,original=text.FontSize);
                    text.FontSize=cinema?Math.Clamp(original+2,firstLabel?17:14,firstLabel?23:17):original;
                    text.TextWrapping=TextWrapping.Wrap;
                    text.TextTrimming=TextTrimming.None;
                    firstLabel=false;
                }
            }
        }
    }

    internal static Border CreateRowCard(FrameworkElement row)
    {
        Own(row);
        var frame = new Grid { Name = "SettingsCardLayout", ColumnSpacing = 18 };
        frame.ColumnDefinitions.Add(new() { Width = new(38) });
        frame.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var icon = new FontIcon { Name = "SettingsCardIcon", Glyph = Glyph(Labels(row)), FontSize = 18,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var badge = new Border { Name = "SettingsIconBadge", Width = 36, Height = 36, CornerRadius = new(11),
            BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Child = icon };
        frame.Children.Add(badge);
        Grid.SetColumn(row, 1);
        frame.Children.Add(row);
        return new Border { Name = "SettingsRowSurface", Child = frame, Padding = new(18, 12, 18, 12),
            MinHeight = 60, CornerRadius = new(18), BorderThickness = new(1),
            HorizontalAlignment = HorizontalAlignment.Stretch };
    }

    static void HideHeader(ToggleSwitch toggle){
        toggle.ApplyTemplate();foreach(var header in UiElements.Descendants(toggle).OfType<ContentPresenter>().Where(p=>p.Name=="HeaderContentPresenter"))header.Visibility=Visibility.Collapsed;
        // The retained WinUI template has fixed 10-DIP top/bottom switch gutters.
        // Compact only that recognized template; keep its states and hit targets.
        foreach(var grid in UiElements.Descendants(toggle).OfType<Grid>().Where(g=>g.RowDefinitions.Count==3&&g.RowDefinitions[0].Height.IsAbsolute&&g.RowDefinitions[2].Height.IsAbsolute&&g.RowDefinitions[0].Height.Value==10&&g.RowDefinitions[2].Height.Value==10&&UiElements.Descendants(g).OfType<FrameworkElement>().Any(e=>e.Name=="SwitchKnobBounds"))){grid.RowDefinitions[0].Height=new(6);grid.RowDefinitions[2].Height=new(6);}
    }
    static void Own(FrameworkElement element)
    {
        Wrapped.GetValue(element,_=>new object());
        if(element is Panel panel)foreach(var child in panel.Children.OfType<FrameworkElement>())Own(child);
        else if(element is Border{Child:FrameworkElement child})Own(child);
    }
    static bool IsEditor(UIElement element)=>element is ComboBox or NumberBox or Slider or ToggleSwitch or TextBox or PasswordBox || element is Button b&&b.Name.StartsWith("ShortcutCapture",StringComparison.Ordinal);
    static IEnumerable<TextBlock> HeaderTexts(DependencyObject node)
    {
        if(node is TextBlock text)yield return text;
        else if(node is Panel panel)foreach(var child in panel.Children)foreach(var label in HeaderTexts(child))yield return label;
        else if(node is Border{Child:{} child})foreach(var label in HeaderTexts(child))yield return label;
    }
    static string Labels(DependencyObject node)=>node switch
    {
        TextBlock text=>text.Text,
        Panel panel=>string.Join(" ",panel.Children.Select(Labels)),
        Border border when border.Child!=null=>Labels(border.Child),
        _=>""
    };
    static string Glyph(string label)=>label.Contains("主题")||label.Contains("配色")?"\uE790":label.Contains("音")?"\uE767":label.Contains("字幕")?"\uE8D2":label.Contains("缓存")?"\uE8B7":label.Contains("窗口")?"\uE737":label.Contains("播放")||label.Contains("倍速")?"\uE714":"\uE713";
    static bool InInputControl(DependencyObject element,DependencyObject boundary)
    {
        for(DependencyObject? n=VisualTreeHelper.GetParent(element);n!=null&&!ReferenceEquals(n,boundary);n=VisualTreeHelper.GetParent(n))
            if(n is TextBox or PasswordBox or NumberBox or AutoSuggestBox or ComboBox)return true;
        return false;
    }
    static bool InControl(DependencyObject element,DependencyObject boundary)
    {
        for(DependencyObject? n=element;n!=null&&!ReferenceEquals(n,boundary);n=(n as FrameworkElement)?.Parent??VisualTreeHelper.GetParent(n))
        {
            if(n is FrameworkElement fe&&(Wrapped.TryGetValue(fe,out _)||fe.Name is "SettingsRowSurface" or "SettingsCardLayout"))return true;
            if(!ReferenceEquals(n,element)&&n is Control)return true;
        }
        return false;
    }
}
