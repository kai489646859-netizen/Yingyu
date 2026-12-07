using System.Collections;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace Yingyu.Update;

// Initial selection uses synchronized metadata. If its artwork no longer
// loads, re-read only the affected selections in the active account.
internal static class HomePresentation
{
    static readonly ConditionalWeakTable<FrameworkElement,State> States=new();
    internal static void Apply(FrameworkElement page,DesktopThemePalette palette)=>States.GetValue(page,p=>new State(p)).Apply(palette);
    internal static void Refresh(FrameworkElement page){if(States.TryGetValue(page,out var state))state.Refresh();}
    internal static void ResetSavedScroll(FrameworkElement page){if(States.TryGetValue(page,out var state))state.ResetSavedScroll();}
    internal static bool IsScrolledPastHero(FrameworkElement page)=>States.TryGetValue(page,out var state)&&state.ScrolledPastHero;
    internal static void Header(FrameworkElement page){if(States.TryGetValue(page,out var state))state.Header();}
    internal static bool HasCinemaViewport(FrameworkElement page,FrameworkElement element)
    {
        if(!States.TryGetValue(page,out var state)||state.CinemaViewport is not {} scroll)return false;
        for(DependencyObject? node=element;node!=null&&node!=page;node=VisualTreeHelper.GetParent(node))
            if(ReferenceEquals(node,scroll))return true;
        return false;
    }
    internal static bool IsHome(FrameworkElement page)
        =>Access.Get<object?>(page,"_activeNavigation")?.ToString()=="Home"&&Access.Get<string?>(page,"_activeSnapshotKey")=="home"
          &&Access.Get<Grid?>(page,"ShellGrid")?.Visibility==Visibility.Visible
          &&!ReferenceAppearance.SearchExpanded(page)
          &&Access.Get<Grid?>(page,"LibraryView")?.Visibility==Visibility.Visible
          &&Access.Get<Grid?>(page,"DetailView")?.Visibility!=Visibility.Visible
          &&Access.Get<Grid?>(page,"SettingsView")?.Visibility!=Visibility.Visible
          &&Access.Get<StackPanel?>(page,"SearchResultsPanel")?.Visibility!=Visibility.Visible;
    internal static bool IsHomeBehindSettings(FrameworkElement page)
        =>Access.Get<object?>(page,"_activeNavigation")?.ToString()=="Home"&&Access.Get<string?>(page,"_activeSnapshotKey")=="home"
          &&Access.Get<Grid?>(page,"ShellGrid")?.Visibility==Visibility.Visible
          &&!ReferenceAppearance.SearchExpanded(page)
          &&Access.Get<Grid?>(page,"LibraryView")?.Visibility==Visibility.Visible
          &&Access.Get<Grid?>(page,"DetailView")?.Visibility!=Visibility.Visible
          &&Access.Get<Grid?>(page,"SettingsView")?.Visibility==Visibility.Visible
          &&Access.Get<StackPanel?>(page,"SearchResultsPanel")?.Visibility!=Visibility.Visible;
    internal static Task<EmbyItem[]> Choose(IEnumerable<EmbyItem> items,string path,CancellationToken token)=>ChooseCached(items,path,token,null);
    internal static Task<EmbyItem[]> ChooseCached(IEnumerable<EmbyItem> items,string path,CancellationToken token,Func<EmbyItem,bool>? cached)=>Task.Run(async()=>{
        token.ThrowIfCancellationRequested();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var picks=new List<EmbyItem>(4);var warm=new List<EmbyItem>(4);int count=0,warmCount=0;
        foreach(var item in items){token.ThrowIfCancellationRequested();if(item.Type is not ("Movie" or "Series")||string.IsNullOrWhiteSpace(item.Id)||!AndroidCacheCards.HasLandscape(item)||!seen.Add(item.Id))continue;bool hit=cached?.Invoke(item)==true;var pool=hit?warm:picks;int total=hit?++warmCount:++count;if(pool.Count<4)pool.Add(item);else{int at=Random.Shared.Next(total);if(at<4)pool[at]=item;}}
        picks=warm.Concat(picks.Take(4-warm.Count)).ToList();
        for(int i=picks.Count-1;i>0;i--){int at=Random.Shared.Next(i+1);(picks[i],picks[at])=(picks[at],picks[i]);}
        string[] previous=[];try{if(File.Exists(path))previous=JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(path,token))??[];}catch(Exception e)when(e is IOException or JsonException or UnauthorizedAccessException){}
        if(picks.Count>1&&picks.Select(i=>i.Id).SequenceEqual(previous,StringComparer.OrdinalIgnoreCase)){var first=picks[0];picks.RemoveAt(0);picks.Add(first);}
        token.ThrowIfCancellationRequested();try{Directory.CreateDirectory(Path.GetDirectoryName(path)!);string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";try{await File.WriteAllTextAsync(temp,JsonSerializer.Serialize(picks.Select(i=>i.Id)),token);token.ThrowIfCancellationRequested();File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        return picks.ToArray();
    },token);
    internal static Func<EmbyItem,bool> CachedInventory(PosterCacheService cache,EmbySession session,CancellationToken token)
    {
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string root in new[]{CachePaths.Artwork,CachePaths.Posters}){
            if(!Directory.Exists(root))continue;
            try{foreach(string file in Directory.EnumerateFiles(root,"*.image",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=true})){
                token.ThrowIfCancellationRequested();var info=new FileInfo(file);if(info.Exists&&info.Length>0){paths.Add(info.FullName);directories.Add(info.DirectoryName!);}
            }}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        }
        return item=>{
            token.ThrowIfCancellationRequested();if(paths.Count==0)return false;
            foreach(var c in MediaArtworkPolicy.GetLandscapeCandidates(item).Where(c=>c.ImageType is "Thumb" or "Backdrop"))
            foreach(int width in new[]{1280,360,480,700,720,960,1920,2560})
            foreach(int quality in new[]{85,90})
            foreach(var retention in new[]{PosterCacheRetention.Detail,PosterCacheRetention.Browse}){
                var request=new PosterCacheRequest(session.ServerId,session.UserId,c.ItemId,c.ImageType,c.ImageTag,width,quality,retention);
                if(!directories.Contains(AndroidCacheImages.DirectoryFor(cache,request)))continue;
                var exact=(string?)Access.Call(cache,"BuildExactPath",request);if(exact!=null&&paths.Contains(exact))return true;
            }
            return false;
        };
    }
    internal static Task WaitForHero(object page,CancellationToken token){
        if(page is not FrameworkElement element)return Task.CompletedTask;
        var state=States.GetValue(element,p=>new State(p));
        state.Apply(DesktopThemePalette.Resolve(DesktopTheme.Options,element.ActualTheme==ElementTheme.Dark));
        return state.WaitForHero(token);
    }
    sealed class State
    {
        const int DisplayCount=6;
        readonly StackPanel recommendation=new(){Name="HomeDailyRecommendation",Spacing=10};
        readonly TextBlock heading=new(){Text="今日精选",FontSize=22,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        readonly HeroCarousel carousel;
        CinemaSpotlight? spotlight;
        bool cinemaLayout;
        DateTime spotlightDay;
        readonly Dictionary<string,string> cinemaRanks = new(StringComparer.OrdinalIgnoreCase);
        (Grid Row,ScrollViewer Strip,double Spacing,double Top)? resumeSpacing;
        (ScrollViewer Scroll,int Row,int Span,Thickness Margin)? homeViewport;
        internal ScrollViewer? CinemaViewport=>homeViewport?.Scroll;
        readonly Microsoft.UI.Dispatching.DispatcherQueueTimer midnight;
        DateTime day=DateTime.Today;
        readonly FrameworkElement page;
        readonly Grid mosaic=new(){Name="HomeCinemaMosaic",ColumnSpacing=14,RowSpacing=14,Margin=new(0,4,0,22),Visibility=Visibility.Collapsed};
        object[] models=[];object[]? discoveries;readonly HashSet<object> owned=new(ReferenceEqualityComparer.Instance);
        CancellationTokenSource? selection,freshLoad;object? selectionOwner;object? owner;DesktopThemePalette last;bool queued;
        bool bootstrapStarted,bootstrapDone,planningStarted,planningRunning,freshRunning,freshAttempted,resetScroll;volatile bool visible;
        double savedHomeScrollOffset;
        int homeRestoreEpoch;
        bool restoringHomeScroll;
        bool scrolledPastHero;
        ScrollViewer? observedScroll;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? restoreTimer;
        readonly HashSet<string> excludedSpotlightIds = new(StringComparer.OrdinalIgnoreCase);
        TaskCompletionSource<bool> heroReady=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task WaitForHero(CancellationToken token){if(!visible)return;try{await heroReady.Task.WaitAsync(TimeSpan.FromSeconds(3),token);}catch(TimeoutException){}}
        void Reset(){heroReady.TrySetResult(true);heroReady=new(TaskCreationOptions.RunContinuationsAsynchronously);}
        void Select(IEnumerable<EmbyItem> items){
            if(discoveries is {Length:>0})return;
            var selected=items.Where(item=>HomeStartupDeck.HasArtwork(item)&&!excludedSpotlightIds.Contains(item.Id)).DistinctBy(i=>i.Id,StringComparer.OrdinalIgnoreCase).Take(DisplayCount).ToArray();
            if(selected.Length==0)return;
            discoveries=selected.Select(item=>Model(item,new Microsoft.UI.Xaml.Media.Imaging.BitmapImage())).ToArray();
            fresh=selected;freshCards=discoveries.Cast<object?>().ToArray();freshAttempted=false;Queue();
        }
        HomeStartupDeck.Entry[] pool=[];EmbyItem[] fresh=[];object?[] freshCards=[];CancellationTokenSource? posterGeneration;EmbyApiClient? posterClient;readonly SemaphoreSlim saveGate=new(1,1);
        T? Find<T>(string name) where T:class=>Access.Get<object?>(page,name) as T;
        IEnumerable<object> Values(string name)=>(Access.Call(page,"get_"+name) as IEnumerable)?.Cast<object>()??[];
        public State(FrameworkElement page)
        {
            this.page=page;
            carousel=new HeroCarousel(page.DispatcherQueue);recommendation.Children.Add(heading);recommendation.Children.Add(mosaic);
            midnight=page.DispatcherQueue.CreateTimer();midnight.IsRepeating=false;
            midnight.Tick+=(_,_)=>{CheckDay();ScheduleMidnight();};

            foreach(string name in new[]{"ResumeItems","HomeLibrarySections"})if(Access.Call(page,"get_"+name) is INotifyCollectionChanged source)source.CollectionChanged+=(_,_)=>Queue();
            page.Unloaded+=(_,_)=>{midnight.Stop();restoreTimer?.Stop();DetachObservedScroll();carousel.Active(false);spotlight?.Active(false);spotlight?.Set([]);ResizeResume(false);RestoreViewport();visible=false;restoringHomeScroll=false;scrolledPastHero=false;heroReady.TrySetResult(true);selection?.Cancel();selection?.Dispose();selection=null;bootstrapStarted=bootstrapDone=planningStarted=planningRunning=freshRunning=freshAttempted=false;discoveries=null;owned.Clear();pool=[];fresh=[];freshCards=[];models=[];mosaic.Children.Clear();mosaic.Visibility=Visibility.Collapsed;owner=selectionOwner=null;};
            page.Loaded+=(_,_)=>{CheckDay();ScheduleMidnight();Queue();};
        }
        void AttachObservedScroll(ScrollViewer scroll)
        {
            if (ReferenceEquals(observedScroll, scroll)) return;
            DetachObservedScroll();
            observedScroll = scroll;
            scroll.ViewChanged += OnHomeScrollViewChanged;
            scroll.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnHomeUserWheel), handledEventsToo: true);
        }
        void DetachObservedScroll()
        {
            if (observedScroll is null) return;
            observedScroll.ViewChanged -= OnHomeScrollViewChanged;
            observedScroll = null;
        }
        void OnHomeUserWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        {
            if (restoringHomeScroll)
            {
                restoringHomeScroll = false;
                homeRestoreEpoch++;
                restoreTimer?.Stop();
            }
        }
        void OnHomeScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            if (observedScroll is null || !visible || !IsHome(page)) return;
            if (!restoringHomeScroll)
            {
                savedHomeScrollOffset = Math.Max(0, observedScroll.VerticalOffset);
            }
            double threshold = Math.Max(180, mosaic.Height * 0.48);
            bool past = observedScroll.VerticalOffset > threshold;
            if (past != scrolledPastHero)
            {
                scrolledPastHero = past;
                if (!ReferenceSurfaces.Dark(page))
                {
                    ReferenceAppearance.Apply(page);
                }
            }
        }
        internal bool ScrolledPastHero => scrolledPastHero;
        void ScheduleMidnight(){midnight.Stop();if(!page.IsLoaded)return;var delay=DateTime.Today.AddDays(1)-DateTime.Now;midnight.Interval=TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds,50,60000));midnight.Start();}
        void CheckDay(){if(day==DateTime.Today)return;day=DateTime.Today;cinemaRanks.Clear();selection?.Cancel();selection?.Dispose();selectionOwner=null;selection=null;carousel.Active(false);Queue();}
        internal void Refresh()=>Queue();
        internal void ResetSavedScroll()
        {
            savedHomeScrollOffset = 0;
            restoringHomeScroll = false;
            homeRestoreEpoch++;
            restoreTimer?.Stop();
            if (visible && Find<ScrollViewer>("MainContentScrollViewer") is { } scroll)
                scroll.ChangeView(null, 0, null, DesktopTheme.Options.ReducedMotion);
        }
        void Queue()
        {
            if(queued||!page.IsLoaded)return;queued=true;
            if(!page.DispatcherQueue.TryEnqueue(()=>{queued=false;if(page.IsLoaded)Apply(last);}))queued=false;
        }
        internal void Header()
        {
            // SizeChanged must only normalize the title, never refresh the page layout.
            if(IsHome(page)&&Find<TextBlock>("PageTitleText") is {} title){
                if(title.Text!="首页")title.Text="首页";
                if(title.FontSize!=34)title.FontSize=34;
            }
        }
        internal void Apply(DesktopThemePalette p)
        {
            CheckDay();ScheduleMidnight();bool home=IsHome(page);heading.Foreground=DesktopVisuals.Brush(p.Text);
            bool paletteChanged=last!=p;last=p;bool wasVisible=visible;bool entered=home&&!visible;visible=home;
            var account=Access.Get<object?>(page,"_session");
            if(!ReferenceEquals(selectionOwner,account)){
                cinemaRanks.Clear();
                excludedSpotlightIds.Clear();
                if (account is EmbySession loadedSession)
                {
                    foreach (var excludedId in HomeStartupDeck.ReadExcluded(loadedSession))
                        excludedSpotlightIds.Add(excludedId);
                }
                savedHomeScrollOffset=0;
                homeRestoreEpoch++;
                resetScroll|=selectionOwner is EmbySession&&account is EmbySession;
                selection?.Cancel();selection?.Dispose();selection=account==null?null:new();selectionOwner=account;Reset();
                bootstrapStarted=bootstrapDone=planningStarted=planningRunning=freshRunning=freshAttempted=false;discoveries=null;owned.Clear();pool=[];fresh=[];freshCards=[];models=[];mosaic.Children.Clear();
            }
            var generation = Access.Get<CancellationTokenSource?>(page,"_posterLoadCts");
            var client = Access.Get<EmbyApiClient?>(page,"_client");
            if (entered || !ReferenceEquals(posterGeneration, generation) || !ReferenceEquals(posterClient, client))
            {
                freshAttempted = false;
                if (home && (discoveries == null || discoveries.Any(card => !Ready(card)))) Reset();
                posterGeneration = generation;
                posterClient = client;
            }
            if(page.IsLoaded&&account is EmbySession session&&selection!=null&&!bootstrapStarted){bootstrapStarted=true;_=Bootstrap(session,selection.Token);}
            var snapshot=(LocalSearchIndexSnapshot?)Access.Call(page,"get__localSearchIndex");
            if(bootstrapDone&&!planningStarted&&!AndroidCacheRuntime.IsPaused&&account is EmbySession planning&&selection!=null&&snapshot is {} local&&local.ServerId==planning.ServerId&&local.UserId==planning.UserId&&local.Entries.Count>0){
                planningStarted=true;_=Plan(local,planning,selection.Token);
            }
            if(!home){
                restoringHomeScroll = false;
                restoreTimer?.Stop();
                if (IsHomeBehindSettings(page) && ReferenceEquals(account, owner) && recommendation.Visibility == Visibility.Visible)
                {
                    // SettingsView is a radial-fan overlay above Home. Keep the Hero
                    // spotlight and layout untouched so the background never jumps
                    // to the lower poster shelves during Settings enter/exit transitions.
                    freshLoad?.Cancel();
                    carousel.Active(false);
                    spotlight?.FreezeBehindOverlay();
                    if (paletteChanged)
                    {
                        spotlight?.ApplyTheme(p);
                        if (Find<StackPanel>("ResumeSection") is { } rs) rs.Background = DesktopVisuals.Brush(p.Background);
                        if (Find<ItemsControl>("HomeLibrarySectionsControl") is { } hs) hs.Background = DesktopVisuals.Brush(p.Background);
                    }
                    heroReady.TrySetResult(true);
                    return;
                }
                scrolledPastHero = false;
                // Do not overwrite savedHomeScrollOffset here: the host resets
                // MainContentScrollViewer.VerticalOffset to 0 before notifying us.
                // ViewChanged already captured the exact last home scroll offset.
                freshLoad?.Cancel();carousel.Active(false);spotlight?.Active(false);ResizeResume(false);RestoreViewport();recommendation.Visibility=Visibility.Collapsed;heroReady.TrySetResult(true);mosaic.Visibility=Visibility.Collapsed;if(!ReferenceEquals(account,owner)){models=[];mosaic.Children.Clear();spotlight?.Set([]);owner=account;}return;
            }
            // Content is available before WinUI establishes the first visual parent.
            // Membership also prevents duplicate insertion during that initial layout.
            if(Find<ScrollViewer>("MainContentScrollViewer") is not {Content:StackPanel host} scroll)return;
            if(resetScroll){resetScroll=false;savedHomeScrollOffset=0;scroll.ChangeView(null,0,null,true);}
            if(!host.Children.Contains(recommendation))
            {
                int anchor=Find<StackPanel>("ResumeSection") is {} resume?host.Children.IndexOf(resume):-1;
                if(anchor<0&&Find<ItemsControl>("HomeLibrarySectionsControl") is {} sections)anchor=host.Children.IndexOf(sections);
                if(anchor>=0)host.Children.Insert(anchor,recommendation);
                else return;
            }
            recommendation.Visibility=Visibility.Visible;
            var available=(Find<StackPanel>("ResumeSection")?.Visibility==Visibility.Visible?Values("ResumeItems"):[]).Concat(Find<ItemsControl>("HomeLibrarySectionsControl")?.Visibility==Visibility.Visible?Values("HomeLibrarySections").SelectMany(section=>(section.GetType().GetProperty("Items")?.GetValue(section) as IEnumerable)?.Cast<object>()??[]):[])
                .Where(card=>card.GetType().GetProperty("Item")?.GetValue(card) is EmbyItem{Type:"Movie" or "Series" or "Episode"})
                .DistinctBy(card=>((EmbyItem)card.GetType().GetProperty("Item")!.GetValue(card)!).Id).ToArray();
            // Commit each slot's identity before loading. No temporary films or later promotion.
            if(bootstrapDone&&!planningRunning&&!Access.Get<bool>(page,"_profileSwitchInProgress")&&discoveries is not {Length:>0}&&available.Length>0){
                // First-use fallback commits the original visible cards once. Later catalogue sync never swaps them.
                var candidates=available.Select(CardItem).Where(i=>i.Type is "Movie" or "Series").OrderBy(_=>Random.Shared.Next()).ToArray();
                Select(candidates);if(account is EmbySession fallback&&selection!=null)_=SaveFallback(fallback,selection.Token);
            }
            if(discoveries!=null&&discoveries.Any(card=>!owned.Contains(card))){
                discoveries=discoveries.Where(card=>owned.Contains(card)||available.Contains(card)).ToArray();
            }
            if (fresh.Length > 0 && !freshRunning && !freshAttempted && account is EmbySession active &&
                client != null && selection != null && generation?.IsCancellationRequested != true && !AndroidCacheRuntime.IsPaused)
            {
                freshRunning = freshAttempted = true;
                _ = LoadFresh(active, client, generation, selection.Token);
            }
            bool cinema=DesktopTheme.Options.CinemaMode;
            var cards=discoveries??[];
            if(cinema && (cards.Length>0 || bootstrapDone || account==null))
                cards=CinemaCards(cards,available,account as EmbySession);
            bool rebuild=!ReferenceEquals(owner,account);owner=account;
            if(cinema!=cinemaLayout){cinemaLayout=cinema;rebuild=true;}
            double captionInset=cinema?DesktopWindowSurface.CaptionInset(page):0;
            if(cinema&&scroll.Parent is Grid library)
            {
                bool enteringViewport=homeViewport==null;
                homeViewport??=(scroll,Grid.GetRow(scroll),Grid.GetRowSpan(scroll),scroll.Margin);
                Grid.SetRow(scroll,0);
                Grid.SetRowSpan(scroll,Math.Max(1,library.RowDefinitions.Count));
                var margin=homeViewport.Value.Margin;
                scroll.Margin=new(margin.Left,0,margin.Right,margin.Bottom);
            }
            else RestoreViewport();
            heading.Visibility=cinema?Visibility.Collapsed:Visibility.Visible;
            recommendation.Margin=cinema?new(0,captionInset+8,0,0):new(0);
            mosaic.Margin=cinema?new(0,0,0,0):new(0,4,0,22);
            double height=Math.Clamp((page.ActualWidth-260)*.22,200,360);
            if(cinema)
            {
                height=cards.Length==0?95:Math.Max(370,page.ActualHeight-captionInset-12);
            }
            if(Math.Abs(mosaic.Height-height)>.5||double.IsNaN(mosaic.Height))mosaic.Height=height;
            if(rebuild){mosaic.Children.Clear();models=[];}
            bool sameIds=!rebuild&&SameCardIds(cards,models);
            bool changed=!cards.SequenceEqual(models);
            if(sameIds&&cinema&&spotlight!=null&&mosaic.Children.Count>0&&spotlightDay==day)
            {
                if(changed)
                {
                    spotlight.UpdateModelsInPlace(cards);
                    models=cards;
                }
            }
            else if(rebuild||changed||mosaic.Children.Count==0){
                mosaic.Children.Clear();
                mosaic.ColumnDefinitions.Clear();
                if(cinema)
                {
                    spotlight??=new CinemaSpotlight(
                        page,
                        (card,button)=>PosterTap.Queue(page,button,card,()=>{_=Open(card,button);},mosaic),
                        unusableId =>
                        {
                            if (!string.IsNullOrWhiteSpace(unusableId) && excludedSpotlightIds.Add(unusableId))
                            {
                                if (discoveries is { Length: > 0 })
                                {
                                    discoveries = discoveries.Where(c => !string.Equals(ItemKey(c), unusableId, StringComparison.OrdinalIgnoreCase)).ToArray();
                                    fresh = fresh.Where(i => !string.Equals(i.Id, unusableId, StringComparison.OrdinalIgnoreCase)).ToArray();
                                    freshCards = discoveries.Cast<object?>().ToArray();
                                }
                                if (pool.Length > 0)
                                    pool = pool.Where(e => !string.Equals(e.Item.Id, unusableId, StringComparison.OrdinalIgnoreCase)).ToArray();
                                if (Access.Get<object?>(page, "_session") is EmbySession currentSession)
                                {
                                    var excludedSnapshot = excludedSpotlightIds.ToArray();
                                    _ = Task.Run(() => HomeStartupDeck.SaveExcluded(currentSession, excludedSnapshot));
                                    if (selection != null) _ = SaveFallback(currentSession, selection.Token);
                                }
                                Queue();
                            }
                        });
                    spotlight.Set(cards,preserveSelection:!rebuild&&spotlightDay==day);
                    spotlightDay=day;
                    mosaic.Children.Add(spotlight.Content);
                }
                else
                {
                    mosaic.Children.Add(cards.Length>0?Tile(cards[0],p,true):new Border{Name="HomeCinemaPlaceholder",CornerRadius=new(14),Background=DesktopVisuals.Brush(p.Surface),IsHitTestVisible=false});
                    if(cards.Length>1){carousel.Set(cards.Skip(1).Select(c=>Tile(c,p,false)).ToArray());mosaic.Children.Add(carousel.Root);}
                    else{carousel.Set([]);mosaic.Children.Add(new Border{Name="HomeCinemaPlaceholder",CornerRadius=new(14),Background=DesktopVisuals.Brush(p.Surface),IsHitTestVisible=false});}
                    mosaic.ColumnDefinitions.Add(new(){Width=new(41,GridUnitType.Star)});mosaic.ColumnDefinitions.Add(new(){Width=new(59,GridUnitType.Star)});
                    Grid.SetColumn((FrameworkElement)mosaic.Children[0],0);Grid.SetColumn((FrameworkElement)mosaic.Children[1],1);
                }
                models=cards;
            }
            foreach(var placeholder in mosaic.Children.OfType<Border>())placeholder.Background=DesktopVisuals.Brush(p.Surface);
            foreach(var tile in UiElements.Descendants(mosaic).OfType<Button>().Where(b=>b.DataContext!=null))tile.CornerRadius=new(Math.Min(DesktopTheme.Options.Radius,14));
            mosaic.Visibility=Visibility.Visible;carousel.Active(!cinema);spotlight?.Active(cinema);
            spotlight?.ApplyTheme(p);
            AttachObservedScroll(scroll);
            if(cinema&&spotlight!=null&&DesktopWindowSurface.FindRoot(page) is {} stage)
            {
                if(!stage.Children.Contains(spotlight.Scene))
                {
                    Canvas.SetZIndex(spotlight.Scene,-2);
                    stage.Children.Insert(0,spotlight.Scene);
                }
                Grid.SetRow(spotlight.Scene,0);
                Grid.SetRowSpan(spotlight.Scene,Math.Max(1,stage.RowDefinitions.Count));
                Grid.SetColumnSpan(spotlight.Scene,Math.Max(1,stage.ColumnDefinitions.Count));
                spotlight.FollowScroll(scroll);
            }
            if(Find<StackPanel>("ResumeSection") is {} resumeSection)
            {
                var margin=resumeSection.Margin;
                if(margin.Bottom>18)resumeSection.Margin=new(margin.Left,margin.Top,margin.Right,18);
                resumeSection.Background=DesktopVisuals.Brush(p.Background);
            }
            if(Find<ItemsControl>("HomeLibrarySectionsControl") is {} homeSections)
            {
                homeSections.Background=DesktopVisuals.Brush(p.Background);
            }
            ResizeResume(cinema);
            if(Find<Grid>("LibraryHeaderGrid") is {} header)header.Margin=new(32,20,32,14);
            if(Find<TextBlock>("PageTitleText") is {} title){title.Text="首页";title.FontSize=34;title.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;}
            if(Find<ScrollViewer>("MainContentScrollViewer") is {} content)
            {
                // Keep ScrollViewer bottom padding at 0 so the viewport never hard-clips
                // the bottom 34px of spotlight buttons or scrolled poster shelves.
                content.Padding=cinema?new(0):new(32,0,32,0);
                if(content.Content is StackPanel innerHost)
                    innerHost.Padding=new(innerHost.Padding.Left,innerHost.Padding.Top,innerHost.Padding.Right,cinema?36:40);
            }
            if(Find<Grid>("ShellGrid") is {} shell&&shell.Children.OfType<Border>().FirstOrDefault(b=>b.Name=="DesktopAccountToolbar") is {} bar){bar.Background=DesktopVisuals.Brush(0);bar.BorderThickness=new(0);}
            if (entered && savedHomeScrollOffset > 1)
            {
                double restoreTarget = savedHomeScrollOffset;
                int restoreEpoch = ++homeRestoreEpoch;
                restoringHomeScroll = true;
                void TryRestore()
                {
                    if (restoreEpoch != homeRestoreEpoch || !visible || !IsHome(page)) return;
                    double clamped = Math.Min(restoreTarget, Math.Max(0, scroll.ScrollableHeight));
                    if (clamped > 1 && Math.Abs(scroll.VerticalOffset - clamped) > 1)
                    {
                        scroll.ChangeView(null, clamped, null, true);
                    }
                }
                TryRestore();
                page.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, TryRestore);
                page.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryRestore);
                restoreTimer ??= page.DispatcherQueue.CreateTimer();
                restoreTimer.Stop();
                restoreTimer.IsRepeating = false;
                int retryStep = 0;
                restoreTimer.Interval = TimeSpan.FromMilliseconds(90);
                void OnRestoreTick(Microsoft.UI.Dispatching.DispatcherQueueTimer t, object a)
                {
                    if (restoreEpoch != homeRestoreEpoch)
                    {
                        t.Tick -= OnRestoreTick;
                        return;
                    }
                    TryRestore();
                    retryStep++;
                    if (retryStep < 2 && visible && IsHome(page))
                    {
                        t.Interval = TimeSpan.FromMilliseconds(140);
                        t.Start();
                    }
                    else
                    {
                        t.Tick -= OnRestoreTick;
                        restoringHomeScroll = false;
                    }
                }
                restoreTimer.Tick += OnRestoreTick;
                restoreTimer.Start();
            }
        }
        void RestoreViewport()
        {
            if(homeViewport is not {} previous)return;
            Grid.SetRow(previous.Scroll,previous.Row);
            Grid.SetRowSpan(previous.Scroll,previous.Span);
            previous.Scroll.Margin=previous.Margin;
            homeViewport=null;
        }
        object[] CinemaCards(object[] daily, object[] available, EmbySession? session)
        {
            // Daily picks are already randomized and saved by HomeStartupDeck.
            // Rank the rest with a stable daily salt so refresh does not reshuffle the rail.
            var scope = session is null ? "" : HomeStartupDeck.Scope(session);
            var salt = $"{scope}:{DateOnly.FromDateTime(day).DayNumber}:";
            string Rank(object card)
            {
                var id = ItemKey(card);
                if (!cinemaRanks.TryGetValue(id, out var rank))
                {
                    rank = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(salt + id.ToUpperInvariant())));
                    cinemaRanks[id] = rank;
                }
                return rank;
            }
            var combined = daily.Concat(
                    available.Where(card => CardItem(card).Type is "Movie" or "Series")
                        .OrderBy(Rank, StringComparer.Ordinal).ThenBy(ItemKey, StringComparer.OrdinalIgnoreCase))
                .DistinctBy(ItemKey, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            // Strictly exclude titles lacking a real widescreen backdrop (including
            // runtime-rejected ones) so the Spotlight strip replaces movie A with movie B.
            var withBackdrop = combined
                .Where(card =>
                {
                    var item = CardItem(card);
                    return AndroidCacheCards.HasLandscape(item) && !excludedSpotlightIds.Contains(ItemKey(card));
                })
                .Take(14)
                .ToArray();
            return withBackdrop.Length > 0 ? withBackdrop : combined.Take(14).ToArray();
        }
        void ResizeResume(bool cinema)
        {
            if(!cinema)
            {
                if(resumeSpacing is not {} previous)return;
                previous.Row.RowSpacing=previous.Spacing;
                var margin=previous.Strip.Margin;
                previous.Strip.Margin=new(margin.Left,previous.Top,margin.Right,margin.Bottom);
                resumeSpacing=null;
                return;
            }
            if(Find<StackPanel>("ResumeSection") is not {} resume)return;
            if(resume.Children.OfType<Grid>().FirstOrDefault(g=>g.RowDefinitions.Count==2) is {} row
                &&row.Children.OfType<ScrollViewer>().FirstOrDefault(v=>Grid.GetRow(v)==1) is {} strip)
            {
                resumeSpacing??=(row,strip,row.RowSpacing,strip.Margin.Top);
                row.RowSpacing=4;
                var margin=strip.Margin;
                strip.Margin=new(margin.Left,0,margin.Right,margin.Bottom);
            }
        }
        static EmbyItem CardItem(object card)=>(EmbyItem)card.GetType().GetProperty("Item")!.GetValue(card)!;
        static string ItemKey(object card){var item=CardItem(card);return item.Type is "Episode" or "Season"&&!string.IsNullOrWhiteSpace(item.SeriesId)?item.SeriesId!:item.Id;}
        static bool SameCardIds(object[] left, object[] right)
        {
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (!StringComparer.OrdinalIgnoreCase.Equals(ItemKey(left[i]), ItemKey(right[i])))
                    return false;
            return true;
        }
        static bool Ready(object card)=>card.GetType().GetProperty("Poster")!.GetValue(card) is Microsoft.UI.Xaml.Media.Imaging.BitmapSource{PixelWidth:>0,PixelHeight:>0};
        bool Current(EmbySession session,CancellationToken token)=>!token.IsCancellationRequested&&ReferenceEquals(session,Access.Get<object?>(page,"_session"))&&page.IsLoaded;
        object Model(EmbyItem item,Microsoft.UI.Xaml.Media.Imaging.BitmapImage image){var card=Activator.CreateInstance(page.GetType().Assembly.GetType("EmbyDesktop.ViewModels.MediaCardViewModel",true)!)!;card.GetType().GetProperty("Item")!.SetValue(card,item);card.GetType().GetProperty("PreferLandscapeArtwork")!.SetValue(card,true);card.GetType().GetProperty("Poster")!.SetValue(card,image);owned.Add(card);return card;}
        void Warn(Exception e){try{PlaybackTransport.Write("Warning","Home.Startup","本地首页准备未完成，保留现有图片；"+e.GetType().Name);}catch(Exception){}}
        async Task Bootstrap(EmbySession session,CancellationToken token){
            try{
                var cache=Access.Get<PosterCacheService>(page,"_posterCache");var ready=await HomeStartupDeck.Read(cache,session,token,excludedSpotlightIds);if(!Current(session,token))return;
                pool=ready.Pool;
                if(ready.SameDay)Select(ready.Picks.Select(e=>e.Item));
                // Prefer the already available catalogue, without waiting for network or decoding.
                var snapshot=(LocalSearchIndexSnapshot?)Access.Call(page,"get__localSearchIndex");
                if(snapshot is {} local&&local.ServerId==session.ServerId&&local.UserId==session.UserId&&local.Entries.Count>0){planningStarted=true;await Plan(local,session,token);}
                else {Select(ready.Picks.Select(e=>e.Item));await Save(session,token);}
            }catch(OperationCanceledException){}catch(Exception e){Warn(e);}
            finally{if(Current(session,token)){bootstrapDone=true;Queue();}}
        }
        async Task Plan(LocalSearchIndexSnapshot snapshot,EmbySession session,CancellationToken token){
            planningRunning=true;
            try{
                var shown=(discoveries??[]).Select(ItemKey).ToHashSet(StringComparer.OrdinalIgnoreCase);var cache=Access.Get<PosterCacheService>(page,"_posterCache");
                var plan=await HomeStartupDeck.Build(cache,session,snapshot,shown,token,excludedSpotlightIds);if(!Current(session,token))return;
                pool=plan.Pool;Select(plan.Fresh);await Save(session,token);Queue();
            }catch(OperationCanceledException){}catch(Exception e){Warn(e);}
            finally{if(Current(session,token)){planningRunning=false;if(discoveries is not {Length:>0})heroReady.TrySetResult(true);Queue();}}
        }
        async Task SaveFallback(EmbySession session,CancellationToken token){try{await Save(session,token);}catch(OperationCanceledException){}catch(Exception e){Warn(e);}}
        async Task Save(EmbySession session,CancellationToken token){
            var cache=Access.Get<PosterCacheService>(page,"_posterCache");var entries=(discoveries??[]).Select(CardItem).Select(HomeStartupDeck.Candidate).OfType<HomeStartupDeck.Entry>().Concat(pool).DistinctBy(e=>e.Item.Id,StringComparer.OrdinalIgnoreCase).Take(64).ToArray();var ids=(discoveries??[]).Select(ItemKey).ToArray();
            await saveGate.WaitAsync(token);try{await HomeStartupDeck.Save(cache,session,entries,ids,token,day);}finally{saveGate.Release();}
        }
        async Task LoadFresh(EmbySession session, EmbyApiClient client, CancellationTokenSource? generation, CancellationToken token)
        {
            using var cancel=CancellationTokenSource.CreateLinkedTokenSource(token,generation?.Token??CancellationToken.None);
            freshLoad=cancel;
            bool Needed()=>visible&&!AndroidCacheRuntime.IsPaused&&!cancel.IsCancellationRequested&&ReferenceEquals(session,Access.Get<object?>(page,"_session"))&&ReferenceEquals(client,Access.Get<object?>(page,"_client"))&&ReferenceEquals(generation,Access.Get<CancellationTokenSource?>(page,"_posterLoadCts"));
            var targets = fresh.ToArray();
            var results = freshCards;
            var checkedMetadata = new bool[targets.Length];
            bool updatedTags = false;
            int index = -1;
            // Two workers give the visible slide and the left hero priority.
            var order = Enumerable.Range(0, targets.Length).OrderBy(i => i == 1 ? -1 : i).ToArray();
            async Task Worker()
            {
                while (Needed())
                {
                    int next = Interlocked.Increment(ref index);
                    if (next >= order.Length) return;
                    int at = order[next];
                    if (results[at] is not {} card || Ready(card)) continue;

                    try
                    {
                        var attempted = new HashSet<MediaArtworkCandidate>();
                        var item = targets[at];
                        var image = await AndroidCacheCards.HomeBitmap(page, item, attempted, Needed, cancel.Token);
                        if (image == null && Needed() && !checkedMetadata[at])
                        {
                            checkedMetadata[at] = true;
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                            timeout.CancelAfter(TimeSpan.FromSeconds(6));
                            var latest = await client.GetItemAsync(item.Id, timeout.Token);
                            if (Needed() && HomeStartupDeck.IsSameSelection(item, latest) && HomeStartupDeck.HasArtwork(latest))
                            {
                                targets[at] = latest;
                                image = await AndroidCacheCards.HomeBitmap(page, latest, attempted, Needed, cancel.Token);
                            }
                        }
                        if (image == null || !Needed() || !Current(session, token) || !(discoveries ?? []).Contains(card)) continue;
                        if (!ReferenceEquals(targets[at], fresh[at]))
                        {
                            fresh[at] = targets[at];
                            Access.Call(card, "UpdateItem", targets[at]);
                            updatedTags = true;
                        }
                        card.GetType().GetProperty("Poster")!.SetValue(card,image);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception error) { Warn(error); }
                }
            }
            try
            {
                var cache=Access.Get<PosterCacheService>(page,"_posterCache");
                for(int retry=0;Needed();retry++)
                {
                    index=-1;
                    await Task.WhenAll(Worker(),Worker());
                    if(Needed())heroReady.TrySetResult(true);
                    if(!Needed()||results.All(card=>card!=null&&Ready(card)))break;
                    var delay=LandscapeRecovery.Delay(retry,cache.GetServerRetryDelay(session.ServerId));
                    if(delay<=TimeSpan.Zero)break;
                    await Task.Delay(delay,cancel.Token);
                }
                if (updatedTags && Needed()) await Save(session, cancel.Token);
            }
            catch(OperationCanceledException){}
            catch(Exception error){Warn(error);}
            finally
            {
                if(ReferenceEquals(freshLoad,cancel))freshLoad=null;
                if(Current(session,token)){freshRunning=false;if(ReferenceEquals(generation,Access.Get<CancellationTokenSource?>(page,"_posterLoadCts")))heroReady.TrySetResult(true);Queue();}
            }
        }
        async Task Open(object card,Button button)
        {
            if(!ReferenceEquals(owner,Access.Get<object?>(page,"_session"))||Access.Get<bool>(page,"_detailOpenInProgress"))return;
            var client=Access.Get<object?>(page,"_client");var session=owner;
            Access.Set(page,"_detailOpenInProgress",true);
            try
            {
                if(card.GetType().GetProperty("Item")?.GetValue(card) is not EmbyItem source)return;
                var target=await (Task<(EmbyItem Detail,string? FocusEpisodeId,string? FocusSeasonId)>)Access.Call(page,"ResolveDetailTargetAsync",source)!;
                if(!button.IsLoaded||!ReferenceEquals(session,Access.Get<object?>(page,"_session"))||!ReferenceEquals(client,Access.Get<object?>(page,"_client"))||Find<Grid>("LibraryView")?.Visibility!=Visibility.Visible||Find<Grid>("SettingsView")?.Visibility==Visibility.Visible)return;
                await (Task)Access.Call(page,"ShowDetailAsync",target.Detail,null,null,target.FocusEpisodeId,target.FocusSeasonId)!;
            }
            catch(Exception e){try{PlaybackTransport.Write("Warning","Home.Presentation","首页详情未打开；"+e.GetType().Name);Access.Call(page,"ShowLibraryStatus","详情暂时无法打开，请稍后重试。");}catch(Exception){}}
            finally{Access.Set(page,"_detailOpenInProgress",false);}
        }
        Button Tile(object card,DesktopThemePalette p,bool lead)
        {
            var item=(EmbyItem)card.GetType().GetProperty("Item")!.GetValue(card)!;
            var button=new Button{Name=lead?"HomeCinemaLead":"HomeCinemaTile",Padding=new(0),BorderThickness=new(0),CornerRadius=new(Math.Min(DesktopTheme.Options.Radius,14)),HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch,DataContext=card};
            var surface=new Grid{Background=DesktopVisuals.Brush(p.Surface)};
            var image=new Image{Stretch=Stretch.UniformToFill};image.SetBinding(Image.SourceProperty,new Binding{Source=card,Path=new("Poster"),Mode=BindingMode.OneWay});surface.Children.Add(image);
            var shade=new LinearGradientBrush{StartPoint=new(0,1),EndPoint=new(1,0)};
            shade.GradientStops.Add(new(){Offset=0,Color=DesktopMaterial.Color(0xD410141B)});
            shade.GradientStops.Add(new(){Offset=.52,Color=DesktopMaterial.Color(0x8310141B)});
            shade.GradientStops.Add(new(){Offset=1,Color=DesktopMaterial.Color(0x0010141B)});
            surface.Children.Add(new Border{Background=shade,IsHitTestVisible=false});
            var words=new Grid{Margin=new(Math.Clamp(page.ActualWidth*.022,18,32))};words.RowDefinitions.Add(new(){Height=new(1,GridUnitType.Star)});words.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var title=new TextBlock{FontSize=Math.Clamp(page.ActualWidth/48,22,38),FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,Foreground=DesktopVisuals.Brush(0xFFFFFFFF),TextWrapping=TextWrapping.Wrap,MaxLines=3,VerticalAlignment=VerticalAlignment.Top,MaxWidth=Math.Clamp(page.ActualWidth*.18,160,350),HorizontalAlignment=HorizontalAlignment.Left};title.SetBinding(TextBlock.TextProperty,new Binding{Source=card,Path=new(item.Type.Equals("Episode",StringComparison.OrdinalIgnoreCase)&&!string.IsNullOrWhiteSpace(item.SeriesName)?"Item.SeriesName":"Item.Name"),Mode=BindingMode.OneWay});
            Grid.SetRow(title,1);words.Children.Add(title);surface.Children.Add(words);
            var frame=new Border{CornerRadius=new(Math.Min(DesktopTheme.Options.Radius,14)),Child=surface};button.Content=frame;
            if(lead)PosterMotion.Attach(button,surface); // Carousel owns one shared hover transform.
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,"查看详情："+item.Name);
            // These two slots own their loading; ordinary viewport loaders must not race them.
            object? displayed=null;
            void Reveal(){
                if(image.Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapSource{PixelWidth:>0,PixelHeight:>0} source||ReferenceEquals(displayed,source))return;
                displayed=source;
                image.Stretch=ResumeArtwork.IsLandscape(source.PixelWidth,source.PixelHeight)?Stretch.UniformToFill:Stretch.Uniform;
                image.Opacity=1;
                if(DesktopTheme.Options.ReducedMotion || !image.IsLoaded) return;
                var fade=new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation{From=0,To=1,Duration=new Duration(TimeSpan.FromMilliseconds(160))};
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade,image);Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade,"Opacity");
                var transition=new Microsoft.UI.Xaml.Media.Animation.Storyboard();transition.Children.Add(fade);transition.Begin();
            }
            image.Opacity=0;image.ImageOpened+=(_,_)=>Reveal();image.Loaded+=(_,_)=>Reveal();
            image.RegisterPropertyChangedCallback(Image.SourceProperty,(_,_)=>Reveal());
            button.Click+=(_,_)=>PosterTap.Queue(page,button,card,()=>{_=Open(card,button);},HeroCarousel.TapAnchor(button));
            return button;
        }

    }
}
