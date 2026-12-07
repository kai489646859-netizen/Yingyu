using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Yingyu.Update;

public static class ShortcutBinding
{
    static readonly ConditionalWeakTable<Button,Func<bool>> Recorders=new();
    internal static bool IsRecording(XamlRoot? root)
    {
        if(root==null)return false;
        for(var node=FocusManager.GetFocusedElement(root) as DependencyObject;node!=null;node=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
            if(node is Button button&&Recorders.TryGetValue(button,out var active)&&active())return true;
        return false;
    }
    public const int Ctrl=0x10000,Shift=0x20000,Alt=0x40000;
    [DllImport("user32.dll")] static extern short GetKeyState(int key);
    public static int Modifiers() => ((GetKeyState(17)&0x8000)!=0?Ctrl:0)|((GetKeyState(16)&0x8000)!=0?Shift:0)|((GetKeyState(18)&0x8000)!=0?Alt:0);
    public static bool Valid(int chord)
    {
        int key=chord&0xFFFF,mods=chord&~0xFFFF;
        if((mods&~(Ctrl|Shift|Alt))!=0)return false;
        if(!(key is 32 or 38 or 40 || key is >=48 and <=90 || key is >=96 and <=123 || key is >=186 and <=192 || key is >=219 and <=222))return false;
        if(mods==0&&key is 74 or 76 or 83 or 122 or 219 or 221)return false; // J, L, S(screenshot), F11(window fullscreen), [, ]
        if(mods==Ctrl&&key is 76 or 119)return false; // Ctrl+L(lock), Ctrl+F8(quality)
        if((mods&Alt)!=0&&key==115)return false; // Alt+F4
        return true;
    }
    static bool ValidFor(int chord) => chord==0 || Valid(chord);
    public static int[] Values(DesktopThemeOptions o)=>[o.PauseKey,o.MuteKey,o.FullScreenKey,o.VolumeUpKey,o.VolumeDownKey];
    public static readonly string[] Labels=["播放／暂停","静音","全屏","音量加","音量减"];
    static readonly int[] Defaults=[32,77,70,38,40];
    static DesktopThemeOptions WithValues(DesktopThemeOptions o,int[] values)=>o with
    {
        PauseKey=values[0],MuteKey=values[1],FullScreenKey=values[2],VolumeUpKey=values[3],
        VolumeDownKey=values[4]
    };
    public static DesktopThemeOptions Normalize(DesktopThemeOptions o)
    {
        var values=Values(o);
        if(o.ShortcutVersion<2 && o.CustomShortcutMask==0
            && values.SequenceEqual([32,66,70,38,40])) values[1]=77;
        var used=new HashSet<int>();
        for(int i=0;i<values.Length;i++)
        {
            if(values[i]==0)continue;
            if(ValidFor(values[i])&&used.Add(values[i]))continue;
            int key=Defaults[i];
            values[i]=used.Add(key)?key:0;
        }
        return WithValues(o,values) with{ShortcutVersion=3,RightHoldBoost=true,KeyboardVolumeKeys=true};
    }
    public static string Format(int chord)
    {
        if(chord==0)return "未设置";
        int key=chord&0xFFFF;
        string label=key switch{32=>"Space",38=>"↑",40=>"↓",>=112 and <=123=>"F"+(key-111),>=96 and <=105=>"小键盘 "+(key-96),_=>((VirtualKey)key).ToString()};
        return ((chord&Ctrl)!=0?"Ctrl + ":"")+((chord&Shift)!=0?"Shift + ":"")+((chord&Alt)!=0?"Alt + ":"")+label;
    }
    public static int Command(DesktopThemeOptions o,int key,int modifiers)
    {
        if(key==0)return 0;
        int at=Array.IndexOf(Values(o),key|modifiers);
        return at<0?0:Defaults[at];
    }
    internal static bool TryEdit(DesktopThemeOptions options,int index,int chord,out DesktopThemeOptions next,out string? error)
    {
        next=options;
        if(!ValidFor(chord))
        {
            error="这个按键已由系统或播放器保留。";
            return false;
        }
        var values=Values(options);
        int conflict=chord==0?-1:Array.IndexOf(values,chord);
        if(conflict>=0&&conflict!=index)
        {
            error=Format(chord)+" 已用于「"+Labels[conflict]+"」。";
            return false;
        }
        values[index]=chord;
        next=WithValues(options,values) with{ShortcutVersion=3,CustomShortcutMask=options.CustomShortcutMask|(1<<index)};
        error=null;
        return true;
    }
    internal static void AddEditors(Panel panel,Func<DesktopThemeOptions,bool> save)
    {
        var message=new TextBlock{Text="点击按键即可修改。支持 Ctrl、Shift 和 Alt 组合。按 Esc 取消。",TextWrapping=TextWrapping.Wrap,FontSize=13};
        var messageColor=message.Foreground;
        var errorColor=DesktopVisuals.Brush(0xFFF06C75);
        void Status(string text,bool error=false){message.Text=text;message.Foreground=error?errorColor:messageColor;}
        for(int i=0;i<Labels.Length;i++)
        {
            int index=i;
            var row=new Grid{ColumnSpacing=12};
            row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.Children.Add(new TextBlock{Text=Labels[i],VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap});
            var button=new Button{Name="ShortcutCapture"+i,Content=Format(Values(DesktopTheme.Options)[i]),MinWidth=100,MinHeight=36};
            var normal=button.Foreground;
            var clear=new Button{Name="ShortcutClear"+i,Content="清空",MinHeight=36,IsEnabled=Values(DesktopTheme.Options)[i]!=0};
            Grid.SetColumn(button,1);row.Children.Add(button);
            Grid.SetColumn(clear,2);row.Children.Add(clear);
            bool capturing=false;
            VirtualKey blocked=VirtualKey.None;
            Recorders.Add(button,()=>capturing);
            void Reset()
            {
                capturing=false;
                var current=Values(DesktopTheme.Options)[index];
                button.Content=Format(current);
                button.Foreground=normal;
                clear.IsEnabled=current!=0;
            }
            bool Assign(int chord)
            {
                if(!TryEdit(DesktopTheme.Options,index,chord,out var next,out var error))
                {
                    button.Foreground=errorColor;
                    Status(error!,true);
                    return false;
                }
                if(!save(next))
                {
                    button.Foreground=errorColor;
                    Status("保存失败，请重试。",true);
                    return false;
                }
                Reset();
                Status(chord==0?"已清空「"+Labels[index]+"」。":"已设置「"+Labels[index]+"」为 "+Format(chord)+"。");
                return true;
            }
            button.Click+=(_,_) =>
            {
                capturing=true;
                button.Foreground=normal;
                button.Content="请按键";
                Status("正在设置「"+Labels[index]+"」。按 Esc 取消。");
                button.Focus(FocusState.Programmatic);
            };
            clear.Click+=(_,_)=>Assign(0);
            button.PreviewKeyDown+=(_,e)=>
            {
                if(e.Key==blocked&&e.KeyStatus.WasKeyDown){e.Handled=true;return;}
                if(!capturing)return;
                e.Handled=true;
                if(e.KeyStatus.WasKeyDown)return;
                if(e.Key==VirtualKey.Escape){blocked=e.Key;Reset();Status("已取消。");return;}
                if(e.Key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftControl or VirtualKey.RightControl or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftMenu or VirtualKey.RightMenu)return;
                if(Assign((int)e.Key|Modifiers()))blocked=e.Key;
            };
            button.PreviewKeyUp+=(_,e)=>{if(capturing||e.Key==blocked){e.Handled=true;blocked=VirtualKey.None;}};
            button.LostFocus+=(_,_)=>{if(capturing){Reset();Status("已取消。");}};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,"修改"+Labels[i]+"的按键");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(clear,"清空"+Labels[i]+"的按键");
            panel.Children.Add(row);
        }
        panel.Children.Add(message);
    }
}
