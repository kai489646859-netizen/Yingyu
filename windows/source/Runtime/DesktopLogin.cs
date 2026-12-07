using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace Yingyu.Update;

internal static class DesktopLogin
{
    static readonly ConditionalWeakTable<FrameworkElement,State> Pages=new();
    const BindingFlags Flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    static T? Find<T>(FrameworkElement page,string name) where T:class
        =>page.GetType().GetField(name,Flags)?.GetValue(page) as T??page.FindName(name) as T;
    internal static void Apply(FrameworkElement page,DesktopThemePalette palette)
        =>Pages.GetValue(page,p=>new State(p)).Update(palette);
    sealed class State
    {
        readonly FrameworkElement page;
        readonly Grid? login;
        readonly Grid board=new(){ColumnSpacing=48,RowSpacing=28};
        readonly Grid canvas=new();
        readonly ScrollViewer scroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,HorizontalScrollMode=ScrollMode.Disabled,Padding=new Thickness(32)};
        readonly StackPanel brand=new(){Spacing=18,VerticalAlignment=VerticalAlignment.Center};
        readonly Border form=new(){Name="DesktopLoginAccountSurface",Padding=new Thickness(28),CornerRadius=new(22),BorderThickness=new(1)};
        readonly Border mark=new(){Width=64,Height=64,CornerRadius=new(20),HorizontalAlignment=HorizontalAlignment.Center};
        readonly StackPanel identity=new(){Spacing=18,HorizontalAlignment=HorizontalAlignment.Left};
        readonly TextBlock name=new(){Name="LoginBrandName",HorizontalAlignment=HorizontalAlignment.Center,Text="映屿",FontSize=42,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        readonly TextBlock intro=new(){Text="连接你的媒体库",FontSize=26,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        readonly TextBlock description=new(){Text="选择已保存的账号，或添加服务器。\n从这里，继续你的观影时光。",FontSize=15,LineHeight=25,TextWrapping=TextWrapping.Wrap};
        readonly TextBlock heading=new(){Text="欢迎回来",FontSize=26,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        readonly TextBlock hint=new(){Text="登录 Emby，开始浏览与观看",FontSize=14,TextWrapping=TextWrapping.Wrap};
        readonly TextBlock footer=new(){Text="选择服务器，继续你的观影时光。",FontSize=12,TextWrapping=TextWrapping.Wrap};
        readonly StackPanel serverStep=new(){Spacing=16},accountStep=new(){Spacing=16,Visibility=Visibility.Collapsed};
        readonly TextBlock serverSummary=new(){TextWrapping=TextWrapping.Wrap,FontSize=13};
        readonly TextBlock serverError=new(){TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed};
        readonly Button next=new(){Content="继续登录",HorizontalAlignment=HorizontalAlignment.Stretch},back=new(){Content="更换服务器",HorizontalAlignment=HorizontalAlignment.Left},offline=new(){Content="离线下载",HorizontalAlignment=HorizontalAlignment.Left};
        readonly Image icon=new(){Width=64,Height=64,Stretch=Stretch.Uniform,Source=new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory,"Assets","AppIconSource.png")))};
        readonly bool ready;
        public State(FrameworkElement page)
        {
            this.page=page;login=Find<Grid>(page,"LoginGrid");
            var saved=Find<StackPanel>(page,"SavedLoginAccountsPanel");
            var add=Find<Expander>(page,"NewAccountExpander");var status=Find<TextBlock>(page,"LoginStatusText");
            if(login==null||saved==null||add==null||status==null)return;
            // Move the original bound controls, retaining native event handlers,
            // current busy/error state and the saved-account collection.
            var detachSaved=Removal(login,saved);var detachAdd=Removal(login,add);var detachStatus=Removal(login,status);
            if(detachSaved==null||detachAdd==null||detachStatus==null)return;
            detachStatus();detachAdd();detachSaved();
            mark.Child=icon;identity.Children.Add(mark);identity.Children.Add(name);brand.Children.Add(identity);brand.Children.Add(intro);brand.Children.Add(description);
            var fields=new StackPanel{Spacing=18};fields.Children.Add(heading);fields.Children.Add(hint);
            offline.Click+=async(_,_)=>
            {
                offline.IsEnabled=false;
                try{await OfflineViewing.OpenSaved(page);}
                catch(Exception error)
                {
                    PlaybackTransport.Write("Warning","Downloads.Offline","离线播放未启动："+error.GetType().Name);
                    await (Task)Access.Call(page,"ShowErrorDialogAsync","离线下载","暂时无法打开下载文件，请检查本机文件。")!;
                }
                finally{offline.IsEnabled=true;}
            };
            fields.Children.Add(status);fields.Children.Add(saved);fields.Children.Add(add);fields.Children.Add(footer);form.Child=fields;
            fields.Children.Add(offline);
            add.Header="添加其他账号";add.HorizontalAlignment=HorizontalAlignment.Stretch;
            if(Find<TextBox>(page,"ServerUrlBox") is {} address&&Find<TextBox>(page,"UsernameBox") is {} username&&Find<PasswordBox>(page,"PasswordBox") is {} password&&Find<Button>(page,"LoginButton") is {} loginButton
                &&Removal(add,address) is {} removeAddress&&Removal(add,username) is {} removeUsername&&Removal(add,password) is {} removePassword&&Removal(add,loginButton) is {} removeLogin)
            {
                removeAddress();removeUsername();removePassword();removeLogin();
                address.Header="服务器地址";username.Header="用户名";username.PlaceholderText="支持中文及其他语言";
                password.Header="密码";password.PlaceholderText="服务器允许空密码时可留空";password.PasswordRevealMode=PasswordRevealMode.Peek;
                serverStep.Children.Add(address);serverStep.Children.Add(serverError);serverStep.Children.Add(next);
                accountStep.Children.Add(serverSummary);accountStep.Children.Add(back);accountStep.Children.Add(username);accountStep.Children.Add(password);accountStep.Children.Add(loginButton);
                var steps=new StackPanel{Spacing=16};steps.Children.Add(serverStep);steps.Children.Add(accountStep);
                if(Find<Button>(page,"CancelAddServerButton") is {} cancel&&Removal(add,cancel) is {} removeCancel){removeCancel();steps.Children.Add(cancel);}
                if(Find<ProgressRing>(page,"LoginProgress") is {} progress&&Removal(add,progress) is {} removeProgress){removeProgress();steps.Children.Add(progress);}
                add.Content=steps;add.Header="添加服务器";
                void Advance(){if(!Uri.TryCreate(address.Text,UriKind.Absolute,out var uri)||uri.Scheme is not ("http" or "https")||string.IsNullOrWhiteSpace(uri.Host)){serverError.Text="请输入完整的 HTTP 或 HTTPS 服务器地址。";serverError.Visibility=Visibility.Visible;address.Focus(FocusState.Keyboard);return;}serverError.Visibility=Visibility.Collapsed;serverSummary.Text="登录到 "+uri.Host+(uri.IsDefaultPort?"":":"+uri.Port)+uri.AbsolutePath;serverStep.Visibility=Visibility.Collapsed;accountStep.Visibility=Visibility.Visible;username.Focus(FocusState.Keyboard);}
                next.Click+=(_,_)=>Advance();back.Click+=(_,_)=>{accountStep.Visibility=Visibility.Collapsed;serverStep.Visibility=Visibility.Visible;address.Focus(FocusState.Keyboard);};
                address.PreviewKeyDown+=(_,e)=>{if(e.Key==VirtualKey.Enter){e.Handled=true;Advance();}};
            }
            board.Children.Add(brand);board.Children.Add(form);
            board.VerticalAlignment=VerticalAlignment.Center;canvas.Children.Add(board);scroll.Content=canvas;
            void Center(){canvas.MinHeight=Math.Max(0,scroll.ViewportHeight);}
            scroll.Loaded+=(_,_)=>Center();scroll.SizeChanged+=(_,_)=>Center();
            login.Children.Clear();login.RowDefinitions.Clear();login.ColumnDefinitions.Clear();login.Children.Add(scroll);
            ready=true;
        }
        static Action? Removal(DependencyObject root,FrameworkElement element)
        {
            // Before first layout WinUI can leave Parent unset even while a
            // control belongs to a logical collection. Find the actual owner.
            if(root is Panel panel)
            {
                if(panel.Children.Contains(element))return ()=>panel.Children.Remove(element);
                foreach(var child in panel.Children){var found=Removal(child,element);if(found!=null)return found;}
            }
            DependencyObject? content=root switch {Border border=>border.Child,ContentControl control=>control.Content as DependencyObject,ContentPresenter presenter=>presenter.Content as DependencyObject,_=>null};
            if(ReferenceEquals(content,element))return root switch {Border b=>()=>b.Child=null,ContentControl c=>()=>c.Content=null,ContentPresenter cp=>()=>cp.Content=null,_=>null};
            return content==null?null:Removal(content,element);
        }
        public void Update(DesktopThemePalette p)
        {
            if(!ready)return;
            bool cinema=DesktopTheme.Options.CinemaMode;
            double width=Math.Max(320,page.ActualWidth-80);bool wide=!cinema&&width>=980;
            board.Width=Math.Min(cinema?680:wide?978:560,width);board.HorizontalAlignment=HorizontalAlignment.Center;
            board.ColumnDefinitions.Clear();board.RowDefinitions.Clear();
            board.ColumnDefinitions.Add(new(){Width=wide?new GridLength(420):new GridLength(1,GridUnitType.Star)});
            if(wide)board.ColumnDefinitions.Add(new(){Width=new GridLength(510)});
            board.RowDefinitions.Add(new(){Height=GridLength.Auto});if(!wide)board.RowDefinitions.Add(new(){Height=GridLength.Auto});
            Grid.SetColumn(form,wide?1:0);Grid.SetRow(form,wide?0:1);
            form.MaxWidth=cinema?680:560;form.HorizontalAlignment=HorizontalAlignment.Stretch;
            identity.HorizontalAlignment=cinema?HorizontalAlignment.Center:HorizontalAlignment.Left;
            brand.MaxWidth=wide?440:560;brand.HorizontalAlignment=wide?HorizontalAlignment.Stretch:HorizontalAlignment.Center;
            name.FontSize=cinema?Math.Clamp(width*.055,34,66):wide?42:30;
            intro.Visibility=wide?Visibility.Visible:Visibility.Collapsed;
            description.Visibility=wide?Visibility.Visible:Visibility.Collapsed;
            mark.Visibility=wide||cinema?Visibility.Visible:Visibility.Collapsed;
            form.CornerRadius=new(cinema?26:22);
            form.Padding=cinema?new Thickness(32,24,32,24):new Thickness(28);
            bool dark=(p.Background&0xFFFFFF)<0x808080;
            bool highContrast=DesktopLiquidGlass.IsHighContrast(p);
            login!.Background=DesktopMaterial.Atmosphere(DesktopTheme.Options,p);
            form.Background=highContrast?DesktopVisuals.Brush(p.Surface):DesktopVisuals.Brush(dark?0xCC141B29u:0xEAFFFFFFu);
            form.BorderBrush=highContrast?DesktopVisuals.Brush(p.Text):DesktopVisuals.Brush(dark?0x2CFFFFFFu:0x220F172Au);
            uint primaryFg = highContrast ? p.Background : p.Text;
            void StylePrimary(Button target, double minH, double radius)
            {
                target.Foreground = DesktopVisuals.Brush(primaryFg);
                target.MinHeight = minH;
                target.CornerRadius = new(radius);
                DesktopLiquidGlass.Apply(target, p, GlassButtonVariant.Primary, dark, borderThickness: 1.25);
                if (target.Content is TextBlock direct) direct.Foreground = DesktopVisuals.Brush(primaryFg);
                foreach (var text in UiElements.Descendants(target).OfType<TextBlock>())
                {
                    text.Foreground = DesktopVisuals.Brush(primaryFg);
                    text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                }
                foreach (var suffix in new[] { "", "PointerOver", "Pressed", "Disabled" })
                    target.Resources["ButtonForeground" + suffix] = DesktopVisuals.Brush(primaryFg);
            }
            void StyleSecondary(Button target, double minH, double radius, bool destructive = false)
            {
                uint fg = destructive && !highContrast ? (dark ? 0xFFFFB4B4u : 0xFFB42318u) : p.Text;
                target.Foreground = DesktopVisuals.Brush(fg);
                target.MinHeight = minH;
                target.CornerRadius = new(radius);
                DesktopLiquidGlass.Apply(target, p, GlassButtonVariant.Neutral, dark, borderThickness: 1.2);
                if (destructive && !highContrast)
                {
                    target.BorderBrush = DesktopVisuals.Brush(dark ? 0x88FF8A8Au : 0xB8DC2626u);
                    target.Background = DesktopVisuals.Brush(dark ? 0x1EFF6B6Bu : 0x10DC2626u);
                }
                if (target.Content is TextBlock direct) direct.Foreground = DesktopVisuals.Brush(fg);
                foreach (var text in UiElements.Descendants(target).OfType<TextBlock>()) text.Foreground = DesktopVisuals.Brush(fg);
                foreach (var suffix in new[] { "", "PointerOver", "Pressed", "Disabled" })
                    target.Resources["ButtonForeground" + suffix] = DesktopVisuals.Brush(fg);
            }
            StylePrimary(next, 44, cinema ? 22 : 14);
            StyleSecondary(back, 38, 14);
            StyleSecondary(offline, 38, 14);
            serverSummary.Foreground=DesktopVisuals.Brush(p.Secondary);serverError.Foreground=DesktopVisuals.Brush(0xFFB93E3E);
            mark.Background=DesktopVisuals.Brush(0);
            foreach(var text in new[]{name,intro,heading})text.Foreground=DesktopVisuals.Brush(p.Text);
            foreach(var text in new[]{description,hint,footer})text.Foreground=DesktopVisuals.Brush(p.Secondary);
            foreach(var child in UiElements.Descendants(form))
            {
                if(child is TextBlock text&&text.Name is not ("LoginStatusText" or "LoginButtonText")&&!ReferenceEquals(text,serverError)&&!ReferenceEquals(text,serverSummary)&&!ReferenceEquals(text,description)&&!ReferenceEquals(text,hint)&&!ReferenceEquals(text,footer)&&!IsInButton(text,next))text.Foreground=DesktopVisuals.Brush(p.Text);
            }
            // The expander may never have been opened. Style its original
            // fields directly instead of depending on realized visual children.
            foreach(var key in new[]{"ServerUrlBox","UsernameBox"})
                if(Find<TextBox>(page,key) is {} input){input.MinHeight=44;input.MinWidth=0;input.Width=double.NaN;input.CornerRadius=new(10);input.Background=DesktopVisuals.Brush(p.Hover);input.Foreground=DesktopVisuals.Brush(p.Text);input.BorderBrush=DesktopVisuals.Brush(p.Outline);foreach(var s in new[]{"","PointerOver","Focused","Disabled"}){input.Resources["TextControlBackground"+s]=DesktopVisuals.Brush(p.Hover);input.Resources["TextControlForeground"+s]=DesktopVisuals.Brush(p.Text);input.Resources["TextControlPlaceholderForeground"+s]=DesktopVisuals.Brush(p.Secondary);}}
            if(Find<PasswordBox>(page,"PasswordBox") is {} password){password.MinHeight=44;password.MinWidth=0;password.Width=double.NaN;password.CornerRadius=new(10);password.Background=DesktopVisuals.Brush(p.Hover);password.Foreground=DesktopVisuals.Brush(p.Text);password.BorderBrush=DesktopVisuals.Brush(p.Outline);foreach(var s in new[]{"","PointerOver","Focused","Disabled"}){password.Resources["TextControlBackground"+s]=DesktopVisuals.Brush(p.Hover);password.Resources["TextControlForeground"+s]=DesktopVisuals.Brush(p.Text);password.Resources["TextControlPlaceholderForeground"+s]=DesktopVisuals.Brush(p.Secondary);}}
            if(Find<Expander>(page,"NewAccountExpander") is {} expander)expander.Foreground=DesktopVisuals.Brush(p.Text);
            if(Find<ComboBox>(page,"SavedLoginAccountCombo") is {} combo){combo.MinHeight=44;combo.Width=double.NaN;combo.HorizontalAlignment=HorizontalAlignment.Stretch;combo.CornerRadius=new(10);combo.Foreground=DesktopVisuals.Brush(p.Text);combo.Background=DesktopVisuals.Brush(p.Hover);}
            foreach(var key in new[]{"SavedAccountLoginButton","SavedAccountDeleteButton","LoginButton","CancelAddServerButton"})
            {
                if(Find<Button>(page,key) is not {} button)continue;
                bool primary=key is "SavedAccountLoginButton" or "LoginButton";
                bool destructive=key == "SavedAccountDeleteButton";
                button.Padding=new Thickness(20,10,20,10);
                if (primary) StylePrimary(button, cinema ? 46 : 44, cinema ? 23 : 14);
                else StyleSecondary(button, cinema ? 46 : 44, cinema ? 23 : 14, destructive: destructive);
            }
        }
        static double Brightness(uint c)=>((c>>16)&255)*.2126+((c>>8)&255)*.7152+(c&255)*.0722;
        static bool IsInButton(DependencyObject node,Button target){for(var p=VisualTreeHelper.GetParent(node);p!=null;p=VisualTreeHelper.GetParent(p))if(ReferenceEquals(p,target))return true;return false;}
    }
}
