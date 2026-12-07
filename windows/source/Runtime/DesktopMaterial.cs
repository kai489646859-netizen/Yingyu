using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
namespace Yingyu.Update;

// Local XAML material only. Film pixels and subtitle composition are untouched.
public static class DesktopMaterial
{
    public static Color Color(uint c)=>Windows.UI.Color.FromArgb((byte)(c>>24),(byte)(c>>16),(byte)(c>>8),(byte)c);
    public static Brush Surface(DesktopThemeOptions options,DesktopThemePalette p,bool player=false)
    {
        uint color=player?0xF21B1F23:p.Sidebar;
        return new SolidColorBrush(Color(color));
    }
    public static Brush Atmosphere(DesktopThemeOptions options,DesktopThemePalette p)
    {
        // Keep dark obsidian carbon pure without mixing white grey wash into the backdrop.
        if(p.Background==p.Surface&&p.Accent==p.Text)return new SolidColorBrush(Color(p.Background));
        bool dark = ((p.Background >> 16) & 255) < 64;
        if (dark)
        {
            var darkBrush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
            darkBrush.GradientStops.Add(new() { Offset = 0, Color = Color(p.Sidebar) });
            darkBrush.GradientStops.Add(new() { Offset = 0.35, Color = Color(p.Background) });
            darkBrush.GradientStops.Add(new() { Offset = 1, Color = Color(p.Background) });
            return darkBrush;
        }
        var brush=new LinearGradientBrush{StartPoint=new(1,0),EndPoint=new(0,1)};
        brush.GradientStops.Add(new(){Offset=0,Color=Color(p.Sidebar)});
        brush.GradientStops.Add(new(){Offset=.5,Color=Color(p.Background)});
        brush.GradientStops.Add(new(){Offset=1,Color=Color(Mix(p.Background,p.Surface,.45))});
        return brush;
    }
    internal static uint Mix(uint background,uint foreground,double amount)
    {
        uint Channel(int shift)=>(uint)Math.Round(((background>>shift)&255)*(1-amount)+((foreground>>shift)&255)*amount);
        return 0xFF000000|Channel(16)<<16|Channel(8)<<8|Channel(0);
    }
}
