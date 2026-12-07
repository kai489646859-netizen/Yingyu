using System.Numerics;
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using EmbyDesktop.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;

namespace Yingyu.Update;
internal static class DesktopCardSurface
{
    static readonly ConditionalWeakTable<Grid,Surface> Surfaces=new();
    static readonly ConditionalWeakTable<object,ResumeWatch> ResumeWatches=new();
    sealed class ResumeWatch
    {
        readonly FrameworkElement page;bool queued;
        internal ResumeWatch(object owner)
        {
            page=(FrameworkElement)owner;
            if(Access.Call(owner,"get_ResumeItems") is INotifyCollectionChanged collection)collection.CollectionChanged+=(_,_)=>Queue();
        }
        internal void Queue()
        {
            if(queued)return;queued=true;
            if(!page.DispatcherQueue.TryEnqueue(()=>{queued=false;try{if(page.IsLoaded)RefreshUserState(page);}catch(Exception e){PlaybackTransport.Write("Warning","Library.Resume","卡片进度显示暂未刷新；"+e.GetType().Name);}}))queued=false;
        }
    }
    static EmbyItem? ResumeFor(object? page,EmbyItem item)
    {
        if(page is null||Access.Get<object?>(page,"_session") is null||Access.Call(page,"get_ResumeItems") is not IEnumerable cards)return null;
        foreach(var card in cards)
        {
            if(card?.GetType().GetProperty("Item")?.GetValue(card) is not EmbyItem resume)continue;
            if(string.Equals(item.Id,resume.Id,StringComparison.OrdinalIgnoreCase)
                ||item.Type=="Series"&&!string.IsNullOrEmpty(resume.SeriesId)&&string.Equals(item.Id,resume.SeriesId,StringComparison.OrdinalIgnoreCase)
                ||item.Type=="Season"&&!string.IsNullOrEmpty(resume.SeasonId)&&string.Equals(item.Id,resume.SeasonId,StringComparison.OrdinalIgnoreCase))return resume;
        }
        return null;
    }
    internal static void Apply(Grid root,DesktopThemeOptions options,DesktopThemePalette palette)
        => Surfaces.GetValue(root,g=>new Surface(g)).Update(options,palette);
    internal static void Apply(Grid root,DesktopThemeOptions options,DesktopThemePalette palette,object page)
    {if(page is FrameworkElement)ResumeWatches.GetValue(page,p=>new ResumeWatch(p));var surface=Surfaces.GetValue(root,g=>new Surface(g));surface.Owner=page;surface.Update(options,palette);}
    internal static bool Ready(Grid root,object card)=>Surfaces.TryGetValue(root,out var surface)&&surface.Current(card);
    internal static bool PaintPoster(Grid root,object card)=>Surfaces.TryGetValue(root,out var surface)&&surface.PaintPoster(card);
    internal static void RefreshAfterScroll(object page)
    {
        foreach(var pair in Surfaces)
            if(pair.Key.IsLoaded&&ReferenceEquals(pair.Value.Owner,page)&&pair.Value.Deferred)
                pair.Value.Update(DesktopTheme.Options,ReferenceSurfaces.Palette(pair.Key));
    }
    internal static void RefreshUserState(object page)
    {
        foreach(var pair in Surfaces){
            if(!ReferenceEquals(pair.Value.Owner,page))continue;
            try{
                if(pair.Key.IsLoaded)pair.Value.Update(DesktopTheme.Options,ReferenceSurfaces.Palette(pair.Key));
            }catch(ObjectDisposedException){
                // WinUI can release a recycled native element before its managed
                // weak-table entry is collected. It no longer needs repainting.
                Surfaces.Remove(pair.Key);
            }
        }
    }
    internal static void RefreshLaunch(object page)
    {
        foreach (var pair in Surfaces)
        {
            if (!ReferenceEquals(pair.Value.Owner, page)) continue;
            try
            {
                if (pair.Key.IsLoaded) pair.Value.PaintLaunch();
            }
            catch (ObjectDisposedException) { Surfaces.Remove(pair.Key); }
        }
    }
    internal static bool Owns(DependencyObject node)
    {for(DependencyObject? current=node;current!=null;current=VisualTreeHelper.GetParent(current))if(current is Grid grid&&Surfaces.TryGetValue(grid,out _))return true;return false;}
    sealed class Surface
    {
        readonly Grid root,frame=new(),picture=new();
        readonly Image image=new(){Stretch=Stretch.UniformToFill};
        readonly Border shade=new(){Background=DesktopVisuals.Brush(0xFF000000),Opacity=0,IsHitTestVisible=false};
        readonly StackPanel footer=new(){Orientation=Orientation.Horizontal,Spacing=6,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Margin=new(8,8,8,12),Opacity=0,IsHitTestVisible=false};
        readonly Border rounded=new(),track=new(){Height=6,VerticalAlignment=VerticalAlignment.Bottom},fill=new(){Height=6,HorizontalAlignment=HorizontalAlignment.Left};
        readonly FontIcon missing=new(){Glyph="\uEB9F",FontSize=28};
        readonly TextBlock title=new(){FontSize=14,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis},subtitle=new(){FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis};
        readonly Border stateBadge=new(){Name="PosterUserState",HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,Margin=new(10),Padding=new(6,4,6,4),CornerRadius=new(7),IsHitTestVisible=false};
        readonly Border rating=new(){HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Margin=new(10,10,10,12),Padding=new(7,4,7,4),CornerRadius=new(7)},count=new(){HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,Margin=new(10),Padding=new(8,4,8,4),CornerRadius=new(7)};
        readonly Microsoft.UI.Composition.CompositionRoundedRectangleGeometry geometry;
        double radius,percentage;
        bool landscape;
        INotifyPropertyChanged? resumeModel;
        ImageSource? paintedSource;
        bool missingVisible=true;
        bool hovered,pressed;
        DesktopThemeOptions? styledOptions;DesktopThemePalette styledPalette;bool styled;object? paintedModel;
        internal bool PaintPoster(object card)
        {
            if(!styled||!ReferenceEquals(paintedModel,card)||!ReferenceEquals(root.DataContext,card))return false;
            image.Source=card.GetType().GetProperty("Poster")?.GetValue(card) as BitmapImage;
            bool loaded=image.Source is BitmapImage{PixelWidth:>0,PixelHeight:>0};
            missing.Visibility=loaded?Visibility.Collapsed:Visibility.Visible;
            rounded.Background=DesktopVisuals.Brush(loaded?0x00000000:styledPalette.Hover);
            return true;
        }
        object? menuOwner,menuCard;string? menuType;bool menuPlayed,menuFavorite;
        readonly Button? favorite;
        internal object? Owner;
        internal bool Deferred;
        readonly Button play=new(){Name="PosterQuickPlay",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Width=52,Height=52,Opacity=0,IsHitTestVisible=false},more=new(){Name="PosterMore",Width=32,Height=32},watched=new(){Name="PosterWatched",Width=32,Height=32};
        readonly Grid launchOverlay=new(){Name="PosterPlaybackOverlay",Width=56,Height=56,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Visibility=Visibility.Collapsed};
        readonly ProgressRing launchRing=new(){Name="PosterPlaybackProgress",Width=52,Height=52,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Foreground=DesktopVisuals.Brush(0xFFFFFFFF),IsHitTestVisible=false,IsTabStop=false,IsActive=false};
        readonly Button launchCancel=new(){Name="PosterPlaybackCancel",Width=30,Height=30,MinWidth=0,MinHeight=0,Padding=new(0),CornerRadius=new(15),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,BorderThickness=new(0)};
        bool launchWaiting, playHovered;
        internal bool Current(object card)=>ReferenceEquals(paintedSource,card.GetType().GetProperty("Poster")?.GetValue(card))&&!missingVisible;
        public Surface(Grid root)
        {
            this.root=root;
            // Track dependency-property changes once instead of crossing into
            // WinUI getters on every viewport/scroll readiness check. External
            // rebinding still invalidates the cached state synchronously.
            image.RegisterPropertyChangedCallback(Image.SourceProperty,(_,_)=>paintedSource=image.Source);
            missing.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,(_,_)=>missingVisible=missing.Visibility!=Visibility.Collapsed);
            image.ImageOpened+=(_,_)=>{missing.Visibility=Visibility.Collapsed;Fit();};
            image.ImageFailed+=(_,_)=>{missing.Visibility=Visibility.Visible;};
            // Keep the actual favorite control and its original events/bindings.
            favorite=Logical(root).Concat(UiElements.Descendants(root)).OfType<Button>().FirstOrDefault(b=>b.Name=="PosterFavoriteButton");
            // A XBF template can own the control before FrameworkElement.Parent
            // is populated. Detach from the actual logical collection first.
            if(favorite!=null&&!Detach(root,favorite))throw new InvalidOperationException("海报收藏控件仍属于旧容器。");
            root.Children.Clear();root.RowDefinitions.Clear();root.ColumnDefinitions.Clear();
            root.RowDefinitions.Add(new(){Height=new GridLength(1)});root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=GridLength.Auto});
            root.Margin=new Thickness(0);root.Padding=new Thickness(0);root.MinWidth=0;root.HorizontalAlignment=HorizontalAlignment.Left;
            root.Clip=null;root.Height=double.NaN;root.MinHeight=0;root.MaxHeight=double.PositiveInfinity;root.BorderThickness=new Thickness(0);root.Background=null;
            picture.Children.Add(image);picture.Children.Add(shade);picture.Children.Add(track);track.Child=fill;rounded.Child=picture;frame.Children.Add(rounded);frame.Children.Add(missing);root.Children.Add(frame);
            picture.Children.Add(rating);picture.Children.Add(count);
            picture.Children.Add(stateBadge);
            play.Content=new Microsoft.UI.Xaml.Shapes.Polygon{Width=16,Height=18,Margin=new(3,0,0,0),Stretch=Stretch.Uniform,Fill=DesktopVisuals.Brush(0xFFFFFFFF),Points=new PointCollection{new(0,0),new(0,18),new(15,9)}};
            more.Content=new FontIcon{Glyph="\uE712",FontSize=22,Foreground=DesktopVisuals.Brush(0xFFFFFFFF)};
            watched.Content=new Border{Width=18,Height=18,CornerRadius=new(9),BorderThickness=new(2),BorderBrush=DesktopVisuals.Brush(0xFFFFFFFF),Child=new FontIcon{Glyph="\uE73E",FontSize=12,Foreground=DesktopVisuals.Brush(0xFFFFFFFF)}};
            launchCancel.Background=DesktopVisuals.Brush(0x00000000);
            launchCancel.BorderBrush=DesktopVisuals.Brush(0x00000000);
            launchCancel.Foreground=DesktopVisuals.Brush(0xFFFFFFFF);
            launchCancel.Resources["ButtonBackground"]=DesktopVisuals.Brush(0x00000000);
            launchCancel.Resources["ButtonBackgroundPointerOver"]=DesktopVisuals.Brush(0x3DFFFFFF);
            launchCancel.Resources["ButtonBackgroundPressed"]=DesktopVisuals.Brush(0x5CFFFFFF);
            launchCancel.Resources["ButtonBorderBrush"]=DesktopVisuals.Brush(0x00000000);
            launchCancel.Resources["ButtonBorderBrushPointerOver"]=DesktopVisuals.Brush(0x00000000);
            launchCancel.Resources["ButtonBorderBrushPressed"]=DesktopVisuals.Brush(0x00000000);
            launchCancel.Resources["ButtonForeground"]=DesktopVisuals.Brush(0xFFFFFFFF);
            launchCancel.Resources["ButtonForegroundPointerOver"]=DesktopVisuals.Brush(0xFFFFFFFF);
            launchCancel.Resources["ButtonForegroundPressed"]=DesktopVisuals.Brush(0xFFFFFFFF);
            launchCancel.Content=new FontIcon{Glyph="\uE711",FontSize=12,Foreground=DesktopVisuals.Brush(0xFFFFFFFF)};
            ToolTipService.SetToolTip(launchCancel,"取消播放");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(launchCancel,"取消播放");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(launchRing,"等待播放器弹出");
            launchOverlay.Children.Add(new Border{Width=52,Height=52,CornerRadius=new(26),Background=DesktopVisuals.Brush(0x78000000),IsHitTestVisible=false});
            launchOverlay.Children.Add(launchRing);
            launchOverlay.Children.Add(launchCancel);
            launchCancel.Click+=(_,_)=>{if(Owner is {} owner)PlaybackLaunchFeedback.Cancel(owner);SetLaunchWaiting(false);PaintHover();};
            footer.Children.Add(watched);if(favorite!=null){Grid.SetRow(favorite,0);Grid.SetColumn(favorite,0);footer.Children.Add(favorite);}footer.Children.Add(more);
            frame.Children.Add(play);frame.Children.Add(launchOverlay);frame.Children.Add(footer);
            play.PointerEntered += (_, e) =>
            {
                if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
                    SetPlayHighlight(true);
            };
            play.PointerExited += (_, _) => SetPlayHighlight(false);
            play.Click += async (_, _) =>
            {
                if (Owner is not { } owner || root.DataContext is not { } card) return;
                if (!PlaybackLaunchFeedback.CanStartFromPoster(owner)) return;
                // Show spinner + cancel immediately at 0ms before any async metadata or player launch work begins.
                SetLaunchWaiting(true);
                PaintHover();
                var request = DesktopCardActions.Play(owner, card);
                PaintLaunch();
                await request;
            };
            more.Click+=(_,_)=>{if(Owner!=null&&root.DataContext!=null)DesktopCardActions.MoreMenu(Owner,root.DataContext).ShowAt(more);};
            watched.Click+=async(_,_)=>{if(Owner==null||root.DataContext==null)return;watched.IsEnabled=false;try{await DesktopCardActions.Watched(Owner,root.DataContext);}finally{watched.IsEnabled=true;}};
            foreach(var button in new[]{play,launchCancel,more,watched,favorite}.Where(b=>b!=null))button!.Tapped+=(_,e)=>e.Handled=true;
            root.PointerEntered+=(_,e)=>{if(e.Pointer.PointerDeviceType==Microsoft.UI.Input.PointerDeviceType.Mouse)SetHovered(true);};
            root.AddHandler(UIElement.PointerExitedEvent,new PointerEventHandler((_,e)=>{if(!ReferenceEquals(e.OriginalSource,root)&&Inside(e))return;SetHovered(false);}),true);
            root.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler((_,e)=>{if(e.Pointer.PointerDeviceType==Microsoft.UI.Input.PointerDeviceType.Mouse&&e.GetCurrentPoint(root).Properties.IsLeftButtonPressed)SetPressed(true);}),true);
            root.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler((_,_)=>{
                if(!Deferred||root.DataContext is not {} card||card.GetType().GetProperty("Item")?.GetValue(card) is not EmbyItem item)return;
                try{EnsureMenu(card,item);}catch(Exception error){try{PlaybackTransport.Write("Warning","Poster.Menu","卡片菜单未完成；"+error.GetType().Name);}catch(Exception){}}
            }),true);
            root.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler((_,e)=>{pressed=false;hovered=Inside(e);PaintHover();}),true);
            root.PointerCanceled+=(_,_)=>ResetHover();root.PointerCaptureLost+=(_,_)=>{pressed=false;PaintHover();};
            root.GotFocus+=(_,_)=>PaintHover();root.LostFocus+=(_,_)=>PaintHover();root.Unloaded+=(_,_)=>{ResetHover();WatchResumeModel(null);SetLaunchWaiting(false);};
            root.Loaded+=(_,_)=>{WatchResumeModel(root.DataContext);PaintLaunch();};
            root.DataContextChanged+=(_,_)=>{ResetHover();WatchResumeModel(root.DataContext);PaintLaunch();};
            ResetHover();
            Grid.SetRow(title,1);title.Margin=new(0,8,0,0);root.Children.Add(title);
            Grid.SetRow(subtitle,2);subtitle.Margin=new(0,4,0,10);root.Children.Add(subtitle);
            var visual=ElementCompositionPreview.GetElementVisual(rounded);geometry=visual.Compositor.CreateRoundedRectangleGeometry();visual.Clip=visual.Compositor.CreateGeometricClip(geometry);
            PosterMotion.Attach(frame,rounded);
            PosterPointerScope.Watch(root,()=>SetHovered(false));
            frame.SizeChanged+=(_,_)=>Fit();
        }
        bool Inside(PointerRoutedEventArgs e){var p=e.GetCurrentPoint(root).Position;return p.X>=0&&p.Y>=0&&p.X<root.ActualWidth&&p.Y<root.ActualHeight;}
        void SetHovered(bool value){hovered=value;if(!value)pressed=false;PaintHover();}
        void SetPressed(bool value){pressed=value;PaintHover();}
        void ResetHover(){hovered=pressed=false;SetPlayHighlight(false);PaintHover(true);}
        void SetPlayHighlight(bool value)
        {
            playHovered = value;
            play.BorderThickness = new Thickness(value && play.IsEnabled ? 1.5 : 1.0);
        }
        void PaintHover(bool reset=false)
        {
            bool focused=play.FocusState==FocusState.Keyboard||launchCancel.FocusState==FocusState.Keyboard||more.FocusState==FocusState.Keyboard||watched.FocusState==FocusState.Keyboard||favorite?.FocusState==FocusState.Keyboard;
            bool show=!reset&&Owner!=null&&(hovered||pressed||focused);
            shade.Opacity=launchWaiting?.46:(show?(pressed ? .55 : .38):0);
            play.Opacity=launchWaiting?0:(show?1:0);
            play.IsHitTestVisible=!launchWaiting&&show;
            footer.Opacity=show?1:0;footer.IsHitTestVisible=show;
            rating.Opacity=show?0:1;
            if(favorite!=null){favorite.Opacity=show?1:0;favorite.IsHitTestVisible=show;}
        }
        internal void PaintLaunch()
        {
            var card = root.DataContext;
            var item = card?.GetType().GetProperty("Item")?.GetValue(card) as EmbyItem;
            SetLaunchWaiting(Owner is { } owner && item is not null && PlaybackLaunchFeedback.PosterWaiting(owner, item));
            bool enabled = Owner is not { } page || !PlaybackLaunchFeedback.PosterBlocked(page);
            if (play.IsEnabled != enabled)
            {
                play.IsEnabled = enabled;
                SetPlayHighlight(false);
            }
        }
        void SetLaunchWaiting(bool waiting)
        {
            if (waiting == launchWaiting) return;
            launchWaiting = waiting;
            play.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
            SetPlayHighlight(false);
            launchOverlay.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
            launchRing.IsActive = waiting;
            PaintHover();
        }
        static IEnumerable<DependencyObject> Logical(DependencyObject node)
        {
            yield return node;
            IEnumerable<DependencyObject> children=node switch{Panel p=>p.Children,Border b when b.Child!=null=>new[]{b.Child},ContentControl c when c.Content is DependencyObject d=>new[]{d},ContentPresenter c when c.Content is DependencyObject d=>new[]{d},_=>Array.Empty<DependencyObject>()};
            foreach(var child in children)foreach(var nested in Logical(child))yield return nested;
        }
        static bool Detach(DependencyObject node,UIElement target)
        {
            if(node is Panel p){if(p.Children.Contains(target)){p.Children.Remove(target);return true;}foreach(var child in p.Children.ToArray())if(Detach(child,target))return true;}
            DependencyObject? content=node switch{Border b=>b.Child,ContentControl c=>c.Content as DependencyObject,ContentPresenter c=>c.Content as DependencyObject,_=>null};
            if(ReferenceEquals(content,target)){if(node is Border b)b.Child=null;else if(node is ContentControl c)c.Content=null;else if(node is ContentPresenter cp)cp.Content=null;return true;}
            return content!=null&&Detach(content,target);
        }
        void Fit()
        {
            double inset=PosterMotion.Inset(frame.ActualWidth,frame.ActualHeight);
            double width=Math.Max(0,frame.ActualWidth-2*inset),height=Math.Max(0,frame.ActualHeight-2*inset);
            // Horizontal strips measure with unbounded available width. Give
            // ellipsis a real boundary instead of letting a long title overflow.
            // A row has one aperture, independent of each server image's ratio.
            // Loading a different source must never shrink one card in the row.
            var fit=CardFit.Resolve(width,height,landscape?16:2,landscape?9:3);
            title.MaxWidth=subtitle.MaxWidth=fit.Width;
            title.HorizontalAlignment=subtitle.HorizontalAlignment=landscape?HorizontalAlignment.Center:HorizontalAlignment.Left;
            rounded.Width=fit.Width;rounded.Height=fit.Height;geometry.Size=new((float)fit.Width,(float)fit.Height);geometry.CornerRadius=new((float)Math.Min(radius,Math.Min(fit.Width,fit.Height)/2));
            picture.Width=image.Width=fit.Width;picture.Height=image.Height=fit.Height;
            footer.Spacing=12;
            footer.Margin=new(inset+10,inset+10,inset+10,inset+9);
            fill.Width=fit.Width*percentage/100;
        }
        void EnsureMenu(object card,EmbyItem item)
        {
            bool played=item.UserData?.Played==true,favorited=item.UserData?.IsFavorite==true;
            if(Owner==null||ReferenceEquals(menuOwner,Owner)&&ReferenceEquals(menuCard,card)&&menuType==item.Type&&menuPlayed==played&&menuFavorite==favorited)return;
            root.ContextFlyout=DesktopCardActions.Menu(Owner,root,card);
            menuOwner=Owner;menuCard=card;menuType=item.Type;menuPlayed=played;menuFavorite=favorited;
        }
        void WatchResumeModel(object? card)
        {
            var next = root.IsLoaded && card?.GetType().GetProperty("PreferLandscapeArtwork")?.GetValue(card) is true
                ? card as INotifyPropertyChanged : null;
            if (ReferenceEquals(resumeModel,next)) return;
            if (resumeModel != null) resumeModel.PropertyChanged -= ResumeChanged;
            resumeModel = next;
            if (resumeModel != null) resumeModel.PropertyChanged += ResumeChanged;
        }

        void ResumeChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is "ResumeLabel" or "Progress" or "Item" or null or "")
            {
                if (Owner != null && ResumeWatches.TryGetValue(Owner,out var watcher)) watcher.Queue();
            }
        }

        public void Update(DesktopThemeOptions options,DesktopThemePalette palette)
        {
            if(root.DataContext is not {} card)return;
            var item=card.GetType().GetProperty("Item")?.GetValue(card) as EmbyItem;if(item==null)return;
            // Respect the active light/dark palette for scrolled home shelves so
            // scrolling down below the hero spotlight shows crisp light cards & ink.
            landscape=card.GetType().GetProperty("PreferLandscapeArtwork")?.GetValue(card) is true;
            WatchResumeModel(card);
            bool animating=Owner!=null&&DesktopScroll.IsAnimating(Owner);Deferred=animating;
            string playLabel=item.Type is "Series" or "Season"?"选择集数":"播放／继续观看";
            ToolTipService.SetToolTip(play,playLabel);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(play,playLabel);
            ToolTipService.SetToolTip(more,"更多");Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more,"更多");string watchLabel=item.UserData?.Played==true?"标为未看":"标为已看";ToolTipService.SetToolTip(watched,watchLabel);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(watched,watchLabel);
            if(!animating)EnsureMenu(card,item);
            else if(!ReferenceEquals(menuCard,card))root.ContextFlyout=null;
            bool themeChanged=!styled||styledOptions!=options||styledPalette!=palette;
            if(themeChanged)foreach(var button in new[]{play,more,watched,favorite}.Where(b=>b!=null)){
                button!.Foreground=DesktopVisuals.Brush(0xFFFFFFFF);button.CornerRadius=new(button==play?26:16);button.Padding=new(0);button.MinHeight=button.MinWidth=button==play?52:32;if(button!=play){button.Width=button.Height=32;}
                DesktopLiquidGlass.Apply(button,palette,GlassButtonVariant.Floating,dark:true,borderThickness:button==play && playHovered && play.IsEnabled ? 1.5 : 1.0);
                foreach(string suffix in new[]{"","PointerOver","Pressed","Disabled"})button.Resources["ButtonForeground"+suffix]=DesktopVisuals.Brush(0xFFFFFFFF);
                foreach(var icon in UiElements.Descendants(button).OfType<IconElement>())icon.Foreground=DesktopVisuals.Brush(0xFFFFFFFF);
                foreach(var text in UiElements.Descendants(button).OfType<TextBlock>())text.Foreground=DesktopVisuals.Brush(0xFFFFFFFF);
            }
            bool isPlayed=item.Type is not ("Series" or "Season")&&item.UserData?.Played==true&&!(landscape&&item.UserData.PlaybackPositionTicks>0),isFavorite=item.UserData?.IsFavorite==true;
            stateBadge.Visibility=isPlayed||isFavorite?Visibility.Visible:Visibility.Collapsed;
            stateBadge.Background=DesktopVisuals.Brush(palette.Selection);
            if(stateBadge.Child is not TextBlock stateText){stateText=new TextBlock{FontSize=11,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};stateBadge.Child=stateText;}
            stateText.Text=(isPlayed?"✓":"")+(isPlayed&&isFavorite?" ":"")+(isFavorite?"♥":"");stateText.Foreground=DesktopVisuals.Brush(palette.Text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(stateBadge,(isPlayed?"已观看 ":"")+(isFavorite?"已收藏":""));
            watched.Background=DesktopVisuals.Brush(isPlayed?0xFF367555:0xCC101820);
            if(watched.Content is Border check){check.Background=DesktopVisuals.Brush(isPlayed?0xFF367555:0);check.BorderBrush=DesktopVisuals.Brush(0xFFFFFFFF);}
            if(favorite!=null){favorite.Background=DesktopVisuals.Brush(isFavorite?0xFF8A5752:0xCC101820);foreach(var icon in UiElements.Descendants(favorite).OfType<FontIcon>())icon.Glyph=isFavorite?"\uEB52":"\uEB51";}
            styled=true;styledOptions=options;styledPalette=palette;
            rating.VerticalAlignment=VerticalAlignment.Bottom;rating.Margin=new(10,10,10,12);
            image.Stretch=Stretch.UniformToFill;
            paintedModel=card;radius=options.Radius;image.Source=card.GetType().GetProperty("Poster")?.GetValue(card) as BitmapImage;
            bool loaded=image.Source is BitmapImage{PixelWidth:>0,PixelHeight:>0};missing.Visibility=loaded?Visibility.Collapsed:Visibility.Visible;
            missing.Foreground=DesktopVisuals.Brush(palette.Secondary);rounded.Background=DesktopVisuals.Brush(loaded?0x00000000:palette.Hover);
            if(!animating)ReferenceSurfaces.Ancestors(root);
            title.Text=card.GetType().GetProperty(landscape?"ResumeTitle":"Title")?.GetValue(card)?.ToString()??item.Name;
            subtitle.Text=card.GetType().GetProperty(landscape?"ResumeLabel":"Subtitle")?.GetValue(card)?.ToString()??"";
            bool history=Owner is {} owner&&Access.Get<object?>(owner,"HistoryBackButton") is Button{Visibility:Visibility.Visible};
            if(landscape||history){subtitle.Text=ResumeServerHistory.Caption(item,subtitle.Text);if(ResumeSync.IsPending(item))subtitle.Text+=" · 待同步";}
            title.Foreground=DesktopVisuals.Brush(palette.Text);subtitle.Foreground=DesktopVisuals.Brush(palette.Secondary);
            title.TextAlignment=subtitle.TextAlignment=landscape?TextAlignment.Center:TextAlignment.Left;
            ToolTipService.SetToolTip(title,title.Text);ToolTipService.SetToolTip(subtitle,subtitle.Text);
            var progressItem=landscape||history?item:ResumeFor(Owner,item);
            bool completed=(landscape||history)&&!ResumeServerHistory.Show(item);
            percentage=completed?100:progressItem is not null?DesktopReadability.Percentage(progressItem,0,true)
                :item.Type is "Series" or "Season"?0:DesktopReadability.Percentage(item,(double?)card.GetType().GetProperty("Progress")?.GetValue(card)??0,false);
            track.Visibility=completed||(!(landscape||history)||!ResumeServerHistory.Waiting(item))&&(progressItem?.UserData?.PlaybackPositionTicks>0||progressItem?.RunTimeTicks is >0||percentage>0&&percentage<100)?Visibility.Visible:Visibility.Collapsed;
            bool unknownRatio = !completed && progressItem?.UserData?.PlaybackPositionTicks > 0 && percentage == 0;
            track.Background=DesktopVisuals.Brush(unknownRatio?0xAA92929E:0xEE101018);track.BorderBrush=DesktopVisuals.Brush(0);track.BorderThickness=new Thickness(0);fill.Background=DesktopVisuals.Brush(DesktopReadability.Progress(palette));
            string progressLabel=(landscape||history)&&ResumeServerHistory.Waiting(item)?"待播放"
                :completed?"已看完"
                :unknownRatio?subtitle.Text:$"已观看 {percentage:0}%";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(frame,$"{title.Text}，{progressLabel}");
            rating.Visibility=!landscape&&item.CommunityRating is >=0 and <=10?Visibility.Visible:Visibility.Collapsed;
            if(themeChanged)rating.Background=DesktopVisuals.Brush(palette.Selection);
            if(rating.Child is not TextBlock ratingText){ratingText=new TextBlock{Foreground=DesktopVisuals.Brush(0xFFF8E4AB),FontSize=11,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};rating.Child=ratingText;}
            ratingText.Text="★ "+(item.CommunityRating?.ToString("0.0")??"");ratingText.Foreground=DesktopVisuals.Brush(palette.Text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(rating,"Emby 社区评分 "+ratingText.Text+"，满分 10 分");
            bool hasCount=!landscape&&card.GetType().GetProperty("HasEpisodeCount")?.GetValue(card) is true;
            count.Visibility=hasCount?Visibility.Visible:Visibility.Collapsed;
            if(themeChanged)count.Background=DesktopVisuals.Brush(0xD91A2028);
            if(count.Child is not TextBlock countText){countText=new TextBlock{Foreground=DesktopVisuals.Brush(0xFFFFFFFF),FontSize=11,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};count.Child=countText;}
            countText.Text=card.GetType().GetProperty("EpisodeCountLabel")?.GetValue(card)?.ToString()??"";
            PaintLaunch();
            Fit();if(themeChanged)DesktopContentBounds.Apply(root);
        }
    }
}
