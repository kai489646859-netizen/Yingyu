using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
namespace Yingyu.Update;

// Styling only: the original transport buttons, sliders, hover flyouts and all
// event handlers stay attached. There are no mpv calls or shortcut changes here.
internal static class ReferencePlayerAppearance
{
    static readonly ConditionalWeakTable<object,State> States=new();
    internal static void Apply(object overlay)=>States.GetValue(overlay,o=>new State(o)).Apply();
    sealed class State
    {
        readonly object owner;readonly FrameworkElement element;readonly Grid chrome;
        Grid? controls;TextBlock title;bool moved;
        internal State(object owner){this.owner=owner;element=(FrameworkElement)owner;chrome=Access.Get<Grid>(owner,"ChromeLayer");title=Access.Get<TextBlock>(owner,"TitleText");}
        static SolidColorBrush Brush(uint color)=>DesktopVisuals.Brush(color);
        internal void Apply()
        {
            var position=Access.Get<Slider>(owner,"PositionSlider");
            if(!moved)
            {
                controls=UiElements.Descendants(chrome).OfType<Grid>().FirstOrDefault(g=>g.RowDefinitions.Count>=2&&UiElements.Descendants(g).Contains(position)&&!ReferenceEquals(g,chrome));
                if(controls!=null)
                {
                    controls.RowDefinitions.Insert(0,new(){Height=GridLength.Auto});foreach(var child in controls.Children.OfType<FrameworkElement>())Grid.SetRow(child,Grid.GetRow(child)+1);
                    if(DesktopShellActions.Detach(chrome,title)){Grid.SetRow(title,0);Grid.SetColumn(title,0);Grid.SetColumnSpan(title,Math.Max(1,controls.ColumnDefinitions.Count));controls.Children.Add(title);}
                    moved=true;
                }
            }
            if(controls!=null){controls.Margin=new(Math.Clamp(element.ActualWidth*.025,24,48),0,Math.Clamp(element.ActualWidth*.025,24,48),42);controls.RowSpacing=8;}
            title.HorizontalAlignment=HorizontalAlignment.Left;title.TextAlignment=TextAlignment.Left;title.FontSize=22;title.FontWeight=Microsoft.UI.Text.FontWeights.Bold;title.Foreground=Brush(0xFFFFFFFF);title.Margin=new(0,0,0,12);title.MaxWidth=Math.Max(200,element.ActualWidth-96);
            foreach(string name in new[]{"PositionText","DurationText"}){var text=Access.Get<TextBlock>(owner,name);text.FontSize=15;text.Foreground=Brush(name=="DurationText"?0xCCFFFFFFu:0xFFFFFFFFu);}
            var whiteTrack = Brush(0xF2FFFFFFu);
            var whiteThumb = Brush(0xFFFFFFFFu);
            var glassGroove = Brush(0x42FFFFFFu);
            foreach(var slider in new[]{position,Access.Get<Slider>(owner,"VolumeSlider")})
            {
                slider.Foreground=whiteTrack;
                slider.Background=glassGroove;
                foreach(string key in new[]{"SliderTrackValueFill","SliderTrackValueFillPointerOver","SliderTrackValueFillPressed"})
                    slider.Resources[key]=whiteTrack;
                foreach(string key in new[]{"SliderThumbBackground","SliderThumbBackgroundPointerOver","SliderThumbBackgroundPressed"})
                    slider.Resources[key]=whiteThumb;
                slider.Resources["SliderTrackFill"]=glassGroove;
            }
            foreach(var button in UiElements.Descendants(chrome).OfType<Button>())
            {
                if(button.Name is "PlayerMediaInfoButton" or "DanmakuButton")continue;
                button.Foreground=Brush(0xFFFFFFFF);
                button.MinHeight=Math.Max(button.MinHeight,40);
                double radius = double.IsFinite(button.Height) && button.Height > 0 ? Math.Max(20, button.Height / 2) : 20;
                button.CornerRadius=new(radius);
                foreach(var icon in UiElements.Descendants(button).OfType<FontIcon>()){icon.FontSize=20;icon.Foreground=Brush(0xFFFFFFFF);}
            }
            // Preserve visible speed/track labels: their content carries actual
            // state. Their original hover-only templates remain in use.
            foreach(var band in chrome.Children.OfType<Border>().Where(b=>b.Background is LinearGradientBrush))
            {
                bool bottom=band.VerticalAlignment==VerticalAlignment.Bottom;band.Height=bottom?230:104;
                var gradient=new LinearGradientBrush{StartPoint=new(0,0),EndPoint=new(0,1)};
                gradient.GradientStops.Add(new(){Offset=0,Color=DesktopMaterial.Color(bottom?0x00000000u:0x4E000000u)});
                gradient.GradientStops.Add(new(){Offset=1,Color=DesktopMaterial.Color(bottom?0x7E000000u:0x00000000u)});
                band.Background=gradient;
            }
        }
    }
}
