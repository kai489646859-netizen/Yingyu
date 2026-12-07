using System.Collections;
using System.Reflection;
using System.Text.Json;
using EmbyDesktop.Core.Services;
using EmbyDesktop.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace Yingyu.Update;
internal static class DesktopCardActions
{
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static object? Call(object page,string name,params object?[] args)=>page.GetType().GetMethod(name,Flags)!.Invoke(page,args);
    static EmbyItem Item(object card)=>(EmbyItem)card.GetType().GetProperty("Item")!.GetValue(card)!;
    internal static async Task Play(object page,object card)
    {
        PosterTap.Cancel(page);
        try
        {
            var item=Item(card);
            bool preferLandscape = card.GetType().GetProperty("PreferLandscapeArtwork")?.GetValue(card) is true;
            await PlayCore(page, item, preferLandscape);
        }
        catch(OperationCanceledException){}
        catch(Exception error){Report(page,error);}
    }

    internal static async Task PlayItem(object page, EmbyItem item)
    {
        PosterTap.Cancel(page);
        try
        {
            await PlayCore(page, item, preferLandscape: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Report(page, error); }
    }

    static async Task PlayCore(object page, EmbyItem item, bool preferLandscape)
    {
        await PlaybackLaunchFeedback.FromPoster(page, item, async token =>
        {
            var target = await Playable(page, item, token);
            PlaybackLaunchFeedback.CheckPosterAccount(page, token);
            if (target is null)
            {
                PlaybackLaunchFeedback.BeforePreparationDialog(page);
                await (Task)Call(page, "ShowErrorDialogAsync", "无法播放", "这个条目没有可播放的分集。")!;
                return;
            }
            if (preferLandscape)
                target = await ResumeSync.RestoreForQuickPlay(page, target);
            PlaybackLaunchFeedback.CheckPosterAccount(page, token);
            await (Task)Call(page, "StartPlaybackSafelyAsync", target, false, token)!;
        });
    }
    static async Task<EmbyItem?> Playable(object page, EmbyItem item, CancellationToken token)
    {
        if (item.Type is not ("Series" or "Season")) return item;
        if (Access.Get<EmbyApiClient?>(page, "_client") is not { } client ||
            Access.Get<EmbySession?>(page, "_session") is not { } session) return null;
        bool season = item.Type == "Season";
        string? series = season ? item.SeriesId : item.Id;
        if (string.IsNullOrEmpty(series)) return null;

        bool InGroup(EmbyItem episode) => episode.Type == "Episode" &&
            string.Equals(episode.SeriesId, series, StringComparison.OrdinalIgnoreCase) &&
            (!season || string.Equals(episode.SeasonId, item.Id, StringComparison.OrdinalIgnoreCase));

        var resume = ((IEnumerable)Access.Call(page, "get_ResumeItems")!).Cast<object>()
            .Select(Item).FirstOrDefault(InGroup);
        if (resume is not null) return resume;

        string user = Uri.EscapeDataString(session.UserId);
        string show = Uri.EscapeDataString(series);
        var api = new EmbyPeopleApi(client, session.UserId);
        const string fields = "&Fields=Path,RunTimeTicks&EnableUserData=true&EnableImages=false";
        async Task<EmbyItem?> First(string route)
        {
            var response = await api.Get(route + fields, token);
            if (!EmbyPeopleApi.Property(response, "Items", out var rows) || rows.ValueKind != JsonValueKind.Array)
                return null;
            return rows.Deserialize<EmbyItem[]>(EpisodeJson)?.FirstOrDefault(InGroup);
        }
        if (!season)
        {
            try
            {
                var next = await First($"Shows/NextUp?UserId={user}&SeriesId={show}&Limit=1&EnableTotalRecordCount=false");
                if (next is not null) return next;
            }
            catch (EmbyApiException error) when (error.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest) { }
        }

        string seasonFilter = season ? "&SeasonId=" + Uri.EscapeDataString(item.Id) : "";
        string episodes = $"Shows/{show}/Episodes?UserId={user}&Limit=1&EnableTotalRecordCount=false{seasonFilter}";
        return await First(episodes + "&Filters=IsUnplayed") ?? await First(episodes);
    }
    static readonly JsonSerializerOptions EpisodeJson = new() { PropertyNameCaseInsensitive = true };

    internal static async Task Watched(object page,object card)
    {PosterTap.Cancel(page);try{var current=Item(card);await (Task)Call(page,"ChangeUserStateAsync",current,null,current.UserData?.Played!=true)!;}catch(Exception error){Report(page,error);}}
    static async Task Detail(object page,object card)
    {
        var item=Item(card);var task=(Task)Call(page,"ResolveDetailTargetAsync",item)!;await task;
        var result=task.GetType().GetProperty("Result")!.GetValue(task)!;var resolved=(EmbyItem)result.GetType().GetField("Item1")!.GetValue(result)!;
        object? bitmap=resolved.Id==item.Id?card.GetType().GetProperty("Poster")!.GetValue(card):null;
        await (Task)Call(page,"ShowDetailAsync",resolved,bitmap,null,result.GetType().GetField("Item2")!.GetValue(result),result.GetType().GetField("Item3")!.GetValue(result))!;
    }
    internal static MenuFlyout MoreMenu(object page,object card)
    {
        var menu=new MenuFlyout();var item=Item(card);
        var details=new MenuFlyoutItem{Text="查看详情"};
        details.Click+=async (_,_)=>{PosterTap.Cancel(page);try{await Detail(page,card);}catch(Exception error){Report(page,error);}};
        menu.Items.Add(details);
        var download=new MenuFlyoutItem{Text=item.Type is "Series" or "Season"?"选集离线下载…":"离线下载"};
        download.Click+=async (_,_)=>{PosterTap.Cancel(page);try{await OfflineViewing.DownloadItemAsync(page,Item(card));}catch(Exception error){Report(page,error);}};
        menu.Items.Add(download);
        var fav=new MenuFlyoutItem{Text=item.UserData?.IsFavorite==true?"取消收藏":"收藏到 Emby"};
        fav.Click+=async (_,_)=>{PosterTap.Cancel(page);try{var current=Item(card);await (Task)Call(page,"ChangeUserStateAsync",current,current.UserData?.IsFavorite!=true,null)!;}catch(Exception error){Report(page,error);}};
        menu.Items.Add(fav);
        var watched=new MenuFlyoutItem{Text=item.UserData?.Played==true?"标为未看":"标为已看"};
        watched.Click+=async (_,_)=>{PosterTap.Cancel(page);try{var current=Item(card);await (Task)Call(page,"ChangeUserStateAsync",current,null,current.UserData?.Played!=true)!;}catch(Exception error){Report(page,error);}};
        menu.Items.Add(watched);
        ReferenceSurfaces.Flyout(menu);return menu;
    }
    internal static MenuFlyout Menu(object page,FrameworkElement root,object card)
    {
        var menu=new MenuFlyout();var item=Item(card);
        void Action(string text,Func<Task> action){var button=new MenuFlyoutItem{Text=text};button.Click+=async (_,_)=>{try{await action();}catch(Exception error){Report(page,error);}};menu.Items.Add(button);}
        Action(item.Type is "Series" or "Season"?"选择集数":"播放／继续观看",()=>Play(page,card));
        Action("查看详情",()=>Detail(page,card));
        Action(item.Type is "Series" or "Season"?"选集离线下载…":"离线下载",()=>OfflineViewing.DownloadItemAsync(page,Item(card)));
        Action(item.UserData?.IsFavorite==true?"取消收藏":"收藏到 Emby",async()=>{var current=Item(card);await (Task)Call(page,"ChangeUserStateAsync",current,current.UserData?.IsFavorite!=true,null)!;});
        Action(item.UserData?.Played==true?"标为未看":"标为已看",async()=>{var current=Item(card);await (Task)Call(page,"ChangeUserStateAsync",current,null,current.UserData?.Played!=true)!;});
        ReferenceSurfaces.Flyout(menu);return menu;
    }
    static void Report(object page,Exception error){try{PlaybackTransport.Write("Warning","Desktop.Card","海报操作未完成；"+error.GetType().Name);}catch(Exception){}try{Call(page,"ShowLibraryStatus","操作未完成，请重试。","操作提示",InfoBarSeverity.Error,false);}catch(Exception){} }
}
