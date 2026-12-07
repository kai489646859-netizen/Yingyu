using System.Globalization;
using System.Text;
using System.Text.Json;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Richasy.MpvKernel.Core;

namespace Yingyu.Update;

public static class OfflineViewing
{
    public static async Task AddDownloads(object page)
    {
        if (!StorageSpaceGuard.HasRoomFor(StorageSpaceGuard.ActiveDownloadDirectory(), 0, out string? spaceErr))
        {
            await (Task)Access.Call(page, "ShowErrorDialogAsync", "存储空间不足", spaceErr ?? "目标磁盘可用空间低于 5 GB 安全余量，请先清理缓存或更换下载目录。")!;
            return;
        }
        if(!await TrySeason(page)&&!await TryVersion(page))
            await (Task)Access.Call(page,"AddSingleDownloadAsync")!;
    }
    public static EmbyItem ResumeItem(object page,EmbyItem item)
    {
        var state=Access.Get<DesktopLibraryState>(page,"_desktopState");
        var scope=(string)Access.Call(page,"get_DesktopScope")!;
        var version=ReadVersion(item.Id);
        if(version is not null&&version.Scope!=scope)
            throw new IOException("离线片源不属于当前账号。");
        var row=state.PlaybackHistory.GetValueOrDefault(scope)?.FirstOrDefault(candidate=>candidate.Id==(version?.Item??item.Id));
        if(row?.UserData is null &&version is null)return item;
        // Clone the download's metadata before replacing its transient progress.
        var copy=CopyItem(item,version?.Item??item.Id,version?.Name??item.Name);
        if(copy is null)return item;
        copy.UserData=row?.UserData??item.UserData;
        return copy;
    }
    static EmbyItem? CopyItem(EmbyItem item,string id,string name)
    {
        var node=JsonSerializer.SerializeToNode(item)?.AsObject();
        if(node is null)return null;
        node[nameof(EmbyItem.Id)]=id;node[nameof(EmbyItem.Name)]=name;
        return node.Deserialize<EmbyItem>();
    }
    const string VersionPrefix="yingyu-source-v1-";
    internal sealed record Version(string Scope,string Server,string User,string Item,string Name,string Source,string? Container);
    static string VersionPath(string key)=>Path.Combine(CachePaths.UserDataRoot,"Downloads","VersionSelections",key+".json");
    internal static string VersionKey(string scope,string item,string source)=>VersionPrefix+VideoCacheStore.Hash(scope,item,source);
    static Version? ReadVersion(string key)
    {
        if(!key.StartsWith(VersionPrefix,StringComparison.Ordinal))return null;
        var hex=key.AsSpan(VersionPrefix.Length);
        if(hex.Length!=64||!hex.ToString().All(char.IsAsciiHexDigit))throw new IOException("离线片源标识无效。");
        string path=VersionPath(key);CacheLayout.RejectLinks(path);
        if(new FileInfo(path) is not {Exists:true,Length:>0 and <=16384})throw new IOException("离线片源记录缺失。");
        var entry=JsonSerializer.Deserialize<Version>(File.ReadAllText(path));
        return entry is not null&&VersionKey(entry.Scope,entry.Item,entry.Source)==key
            ?entry:throw new IOException("离线片源记录无效。");
    }
    static void PersistVersion(string key,Version version)
    {
        string path=VersionPath(key);CacheLayout.RejectLinks(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string stage=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(stage,JsonSerializer.Serialize(version));File.Move(stage,path,true);}
        finally{File.Delete(stage);}
    }
    public static Uri VersionedDownloadUri(EmbyApiClient client,string key)
    {
        if(ReadVersion(key) is not {} version)return client.BuildDownloadUri(key);
        if(version.Server!=client.ServerUrl||version.User!=Access.Get<string?>(client,"_userId"))
            throw new InvalidOperationException("下载任务与当前账号不一致。");
        return client.BuildPlaybackUri(version.Item,new MediaSourceInfo
        {Id=version.Source,Container=version.Container,SupportsDirectPlay=true},false);
    }
    public static string VersionedSourceId(string key)=>ReadVersion(key)?.Source??key;

    static async Task<bool> TryVersion(object page)
    {
        if(page is not FrameworkElement {XamlRoot:{} root}
            ||Access.Get<EmbyItem?>(page,"_detailPlayableItem") is not {} item
            ||Access.Get<EmbyApiClient?>(page,"_client") is not {} client
            ||Access.Call(page,"get_IsPlaybackActive") is true)return false;
        string scope=(string)Access.Call(page,"get_DesktopScope")!;
        bool Current()=>ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client"))
            &&Access.Get<EmbyItem?>(page,"_detailPlayableItem")?.Id==item.Id
            &&Access.Call(page,"get_IsPlaybackActive") is not true;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var playback=await client.GetDirectPlaybackInfoAsync(item.Id,TimeSpan.FromSeconds(10),timeout.Token,null);
            if(!Current())return true;
            var sources=playback.MediaSources.Where(source=>!string.IsNullOrWhiteSpace(source.Id)
                &&(source.SupportsDirectPlay||source.SupportsDirectStream)&&source.RequiresOpening!=true
                &&source.IsInfiniteStream!=true).DistinctBy(source=>source.Id).ToArray();
            if(playback.MediaSources.Count<=1)return false;
            if(sources.Length==0)throw new InvalidOperationException("这个条目没有可离线保存的原始版本。");
            var list=new ListView{MaxHeight=300,SelectionMode=ListViewSelectionMode.Single};
            string? saved=Access.Get<DesktopLibraryState>(page,"_desktopState").Versions.GetValueOrDefault(scope+"|"+item.Id);
            foreach(var source in sources)
                list.Items.Add(new ListViewItem{Content=source.Name??source.Container??"原始版本",Tag=source});
            list.SelectedIndex=Math.Max(0,Array.FindIndex(sources,source=>source.Id==saved));
            var dialog=new ContentDialog{XamlRoot=root,Title="选择下载版本",PrimaryButtonText="下载",
                CloseButtonText="取消",Content=list};
            if(await ModalProtection.Show(dialog)!=ContentDialogResult.Primary||!Current()
                ||list.SelectedItem is not ListViewItem{Tag:MediaSourceInfo sourceChoice})return true;
            string key=VersionKey(scope,item.Id,sourceChoice.Id);
            var copy=CopyItem(item,key,item.Name+" · "+(sourceChoice.Name??sourceChoice.Container??"指定版本"));
            if(copy is null)throw new IOException("保存版本信息失败。");
            var version=new Version(scope,client.ServerUrl,Access.Get<string>(client,"_userId"),item.Id,item.Name,
                sourceChoice.Id,sourceChoice.Container);
            PersistVersion(key,version);
            var downloads=(OfflineDownloadManager)Access.Call(page,"get_Downloads")!;
            var job=await downloads.AddAsync(scope,copy);
            if(Current()&&job.State!="已完成")await (Task)Access.Call(page,"StartDownloadAsync",job)!;
            else if(Current())Access.Call(page,"ShowLibraryStatus","该版本已下载，可在离线下载中播放。","下载任务",InfoBarSeverity.Success,false);
            return true;
        }
        catch(Exception error)
        {
            if(Current())
                await (Task)Access.Call(page,"ShowErrorDialogAsync","离线下载",error is InvalidOperationException?error.Message:"无法确认下载版本，请稍后重试。")!;
            return true;
        }
    }
    internal static async Task OpenSaved(object page)
    {
        if(page is not FrameworkElement { XamlRoot: {} root })return;
        if(Access.Get<EmbyApiClient?>(page,"_client") is not null
            && Access.Get<EmbySession?>(page,"_session") is not null)
        { await (Task)Access.Call(page,"ShowDownloadsAsync")!;return; }
        var downloads=(OfflineDownloadManager)Access.Call(page,"get_Downloads")!;
        var profiles=await Access.Get<ServerProfileStore>(page,"_serverProfileStore").LoadAsync(CancellationToken.None);
        var owners=profiles.GroupBy(p=>DesktopLibraryStore.Scope(p.Session)).ToDictionary(g=>g.Key,g=>g.First().Session);
        var jobs=(await downloads.ListAsync()).Where(job=>job.State=="已完成"&&owners.ContainsKey(job.Scope)).ToArray();
        if(jobs.Length==0)
        {
            await (Task)Access.Call(page,"ShowErrorDialogAsync","离线下载","已保存的账号没有可离线播放的影片。")!;
            return;
        }
        var list=new ListView{MaxHeight=350,SelectionMode=ListViewSelectionMode.Single};
        foreach(var job in jobs)
        {
            var owner=owners[job.Scope];
            list.Items.Add(new ListViewItem{Content=$"{job.Item.Name} · {owner.UserName}",Tag=job});
        }
        list.SelectedIndex=0;
        var dialog=new ContentDialog{XamlRoot=root,Title="离线下载",Content=list,
            PrimaryButtonText="播放",CloseButtonText="关闭",DefaultButton=ContentDialogButton.Primary};
        if(await ModalProtection.Show(dialog)!=ContentDialogResult.Primary
            || list.SelectedItem is not ListViewItem {Tag:OfflineDownload selected}
            || Access.Get<EmbyApiClient?>(page,"_client") is not null)return;
        var identity=owners[selected.Scope];
        var store=(DesktopLibraryStore)Access.Call(page,"get_DesktopStore")!;
        var local=await store.ReadAsync();
        if(Access.Get<EmbyApiClient?>(page,"_client") is not null)return;
        Access.Set(page,"_desktopState",local);
        var client=(EmbyApiClient)Access.Call(page,"CreateClient",identity.ServerUrl)!;
        client.RestoreSession(identity.UserId,identity.AccessToken);
        var previous=Access.Get<EmbySession?>(page,"_session");
        var previousPlayer=Access.Get<object?>(page,"_playbackSession");
        Access.Set(page,"_client",client);
        Access.Set(page,"_session",identity);
        try
        {
            DurablePlaybackSync.Bind(page);
            await (Task)Access.Call(page,"PlayDownloadAsync",selected)!;
        }
        finally
        {
            if(ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client")))
            {
                Access.Set(page,"_client",null);
                Access.Set(page,"_session",previous);
            }
            if(ReferenceEquals(previousPlayer,Access.Get<object?>(page,"_playbackSession")))
                client.Dispose();
        }
    }
    internal static async Task DownloadItemAsync(object page, EmbyItem item)
    {
        if (page is not FrameworkElement { XamlRoot: { } root }
            || Access.Get<EmbyApiClient?>(page, "_client") is not { } api
            || Access.Call(page, "get_IsPlaybackActive") is true)
            return;

        if (item.Type == "Series" && !string.IsNullOrWhiteSpace(item.Id))
        {
            await OpenSeriesBatchDialogAsync(page, root, api, item.Id, item.Name, preferredSeasonId: null, anchorEpisodeId: null);
            return;
        }
        if (item.Type == "Season" && !string.IsNullOrWhiteSpace(item.SeriesId))
        {
            await OpenSeriesBatchDialogAsync(page, root, api, item.SeriesId, item.SeriesName ?? item.Name, preferredSeasonId: item.Id, anchorEpisodeId: null);
            return;
        }
        if (item.Type == "Episode" && !string.IsNullOrWhiteSpace(item.SeriesId))
        {
            await OpenSeriesBatchDialogAsync(page, root, api, item.SeriesId, item.SeriesName ?? item.Name, preferredSeasonId: item.SeasonId, anchorEpisodeId: item.Id);
            return;
        }
        await DownloadSingleItemAsync(page, root, api, item);
    }

    static async Task DownloadSingleItemAsync(object page, XamlRoot root, EmbyApiClient client, EmbyItem item)
    {
        string scope = (string)Access.Call(page, "get_DesktopScope")!;
        bool Current() => ReferenceEquals(client, Access.Get<EmbyApiClient?>(page, "_client"))
            && Access.Call(page, "get_IsPlaybackActive") is not true;
        try
        {
            EmbyItem target = item;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
            {
                var playback = await client.GetDirectPlaybackInfoAsync(item.Id, TimeSpan.FromSeconds(10), timeout.Token, null);
                if (!Current()) return;
                var sources = playback.MediaSources.Where(source => !string.IsNullOrWhiteSpace(source.Id)
                    && (source.SupportsDirectPlay || source.SupportsDirectStream) && source.RequiresOpening != true
                    && source.IsInfiniteStream != true).DistinctBy(source => source.Id).ToArray();
                if (playback.MediaSources.Count > 1)
                {
                    if (sources.Length == 0) throw new InvalidOperationException("这个条目没有可离线保存的原始版本。");
                    var list = new ListView { MaxHeight = 300, SelectionMode = ListViewSelectionMode.Single };
                    string? saved = Access.Get<DesktopLibraryState>(page, "_desktopState").Versions.GetValueOrDefault(scope + "|" + item.Id);
                    foreach (var source in sources)
                        list.Items.Add(new ListViewItem { Content = source.Name ?? source.Container ?? "原始版本", Tag = source });
                    list.SelectedIndex = Math.Max(0, Array.FindIndex(sources, source => source.Id == saved));
                    var dialog = new ContentDialog
                    {
                        XamlRoot = root,
                        Title = "选择下载版本",
                        PrimaryButtonText = "下载",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                        Content = list
                    };
                    if (await ModalProtection.Show(dialog) != ContentDialogResult.Primary || !Current()
                        || list.SelectedItem is not ListViewItem { Tag: MediaSourceInfo sourceChoice })
                        return;
                    string key = VersionKey(scope, item.Id, sourceChoice.Id);
                    var copy = CopyItem(item, key, item.Name + " · " + (sourceChoice.Name ?? sourceChoice.Container ?? "指定版本"));
                    if (copy is null) throw new IOException("保存版本信息失败。");
                    var version = new Version(scope, client.ServerUrl, Access.Get<string>(client, "_userId"), item.Id, item.Name,
                        sourceChoice.Id, sourceChoice.Container);
                    PersistVersion(key, version);
                    target = copy;
                }
            }
            var downloads = (OfflineDownloadManager)Access.Call(page, "get_Downloads")!;
            var job = await downloads.AddAsync(scope, target);
            if (!Current()) return;
            if (job.State != "已完成")
            {
                await (Task)Access.Call(page, "StartDownloadAsync", job)!;
                Access.Call(page, "ShowLibraryStatus", $"已将《{item.Name}》加入离线下载队列。", "下载任务", InfoBarSeverity.Success, false);
            }
            else
            {
                Access.Call(page, "ShowLibraryStatus", $"《{item.Name}》已离线下载，可在离线下载中播放。", "下载任务", InfoBarSeverity.Success, false);
            }
        }
        catch (Exception error)
        {
            PlaybackTransport.Write("Warning", "Downloads.Single", "离线下载排队未完成：" + error.GetType().Name);
            if (Current())
                await (Task)Access.Call(page, "ShowErrorDialogAsync", "离线下载", error is InvalidOperationException ? error.Message : "无法创建离线下载任务，请检查网络后重试。")!;
        }
    }

    internal static async Task<bool> TrySeason(object page)
    {
        if (Access.Get<EmbyApiClient?>(page, "_client") is not { } api
            || page is not FrameworkElement { XamlRoot: { } root }
            || Access.Call(page, "get_IsPlaybackActive") is true)
            return false;

        var playable = Access.Get<EmbyItem?>(page, "_detailPlayableItem");
        var detailItem = Access.Get<EmbyItem?>(page, "_detailItem");
        var candidate = playable ?? detailItem;
        if (candidate is null) return false;

        if (candidate.Type == "Episode" && !string.IsNullOrWhiteSpace(candidate.SeriesId))
        {
            await OpenSeriesBatchDialogAsync(page, root, api, candidate.SeriesId, candidate.SeriesName ?? detailItem?.Name ?? candidate.Name, candidate.SeasonId, candidate.Id);
            return true;
        }
        if (candidate.Type == "Series" && !string.IsNullOrWhiteSpace(candidate.Id))
        {
            await OpenSeriesBatchDialogAsync(page, root, api, candidate.Id, candidate.Name, preferredSeasonId: null, anchorEpisodeId: null);
            return true;
        }
        if (candidate.Type == "Season" && !string.IsNullOrWhiteSpace(candidate.SeriesId))
        {
            await OpenSeriesBatchDialogAsync(page, root, api, candidate.SeriesId, candidate.SeriesName ?? candidate.Name, preferredSeasonId: candidate.Id, anchorEpisodeId: null);
            return true;
        }
        return false;
    }

    static async Task OpenSeriesBatchDialogAsync(
        object page,
        XamlRoot root,
        EmbyApiClient api,
        string seriesId,
        string seriesTitle,
        string? preferredSeasonId,
        string? anchorEpisodeId)
    {
        bool Current() => ReferenceEquals(api, Access.Get<EmbyApiClient?>(page, "_client"))
            && Access.Call(page, "get_IsPlaybackActive") is not true;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var seasonsRes = await api.GetSeasonsAsync(seriesId, timeout.Token);
            if (!Current()) return;
            var seasons = seasonsRes.Items
                .Where(s => !string.IsNullOrWhiteSpace(s.Id))
                .OrderBy(s => s.IndexNumber ?? int.MaxValue)
                .ToArray();
            if (seasons.Length == 0)
            {
                await (Task)Access.Call(page, "ShowErrorDialogAsync", "选集离线下载", "该剧集暂无可供下载的分季或分集。")!;
                return;
            }

            var downloads = (OfflineDownloadManager)Access.Call(page, "get_Downloads")!;
            var scope = (string)Access.Call(page, "get_DesktopScope")!;
            var existingJobs = await downloads.ListAsync();
            var existingState = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var job in existingJobs.Where(j => j.Scope == scope && !string.IsNullOrWhiteSpace(j.Item?.Id)))
                existingState[job.Item.Id] = job.State ?? "";

            bool dark = page is FrameworkElement fe && ReferenceSurfaces.Dark(fe);
            var palette = page is FrameworkElement fe2 ? ReferenceSurfaces.Palette(fe2) : DesktopThemePalette.Resolve(DesktopTheme.Options, dark);

            var episodesCache = new Dictionary<string, EmbyItem[]>(StringComparer.OrdinalIgnoreCase);
            var selectedMap = new Dictionary<string, EmbyItem>(StringComparer.OrdinalIgnoreCase);
            var orderedSelection = new List<string>();
            int activeChunkIndex = 0;
            const int chunkSize = 50;

            var seasonCombo = new ComboBox { MinWidth = 170, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var season in seasons)
                seasonCombo.Items.Add(new ComboBoxItem { Content = string.IsNullOrWhiteSpace(season.Name) ? $"第 {season.IndexNumber ?? 1} 季" : season.Name, Tag = season });
            int initialIdx = preferredSeasonId is not null
                ? Math.Max(0, Array.FindIndex(seasons, s => string.Equals(s.Id, preferredSeasonId, StringComparison.OrdinalIgnoreCase)))
                : 0;
            seasonCombo.SelectedIndex = initialIdx;

            var summaryText = new TextBlock
            {
                FontSize = 12,
                Foreground = DesktopVisuals.Brush(palette.Secondary),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };

            var topBar = new Grid { ColumnSpacing = 12 };
            topBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            topBar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            topBar.Children.Add(seasonCombo);
            Grid.SetColumn(summaryText, 1);
            topBar.Children.Add(summaryText);

            Button MakeQuickBtn(string label) => new()
            {
                Content = label,
                Height = 30,
                MinHeight = 30,
                Padding = new(10, 0, 10, 0),
                FontSize = 12,
                CornerRadius = new(15),
                Background = DesktopVisuals.Brush(dark ? 0x22FFFFFFu : 0x10161D2Au),
                BorderBrush = DesktopVisuals.Brush(dark ? 0x38FFFFFFu : 0x24161D2Au),
                BorderThickness = new(1),
                Foreground = DesktopVisuals.Brush(palette.Text),
            };

            var btnAll = MakeQuickBtn("全选本季");
            var btnUnwatched = MakeQuickBtn("仅选未看");
            var btnNext5 = MakeQuickBtn("后续 5 集");
            var btnNext10 = MakeQuickBtn("后续 10 集");
            var btnClear = MakeQuickBtn("清空本季");
            var quickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            quickRow.Children.Add(btnAll);
            quickRow.Children.Add(btnUnwatched);
            quickRow.Children.Add(btnNext5);
            quickRow.Children.Add(btnNext10);
            quickRow.Children.Add(btnClear);

            var fromBox = new NumberBox { Minimum = 1, Maximum = 9999, Value = 1, Width = 78, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, PlaceholderText = "起" };
            var toBox = new NumberBox { Minimum = 1, Maximum = 9999, Value = 10, Width = 78, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, PlaceholderText = "止" };
            var btnApplyRange = MakeQuickBtn("选此区间");
            var rangeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            rangeRow.Children.Add(new TextBlock { Text = "自定义集数区间", FontSize = 12, Foreground = DesktopVisuals.Brush(palette.Secondary), VerticalAlignment = VerticalAlignment.Center });
            rangeRow.Children.Add(fromBox);
            rangeRow.Children.Add(new TextBlock { Text = "—", FontSize = 12, Foreground = DesktopVisuals.Brush(palette.Secondary), VerticalAlignment = VerticalAlignment.Center });
            rangeRow.Children.Add(toBox);
            rangeRow.Children.Add(btnApplyRange);

            var chunkPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var chunkScroller = new ScrollViewer
            {
                Content = chunkPanel,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Visibility = Visibility.Collapsed,
                Padding = new(0, 0, 0, 4),
            };

            var loadingText = new TextBlock
            {
                Text = "正在加载分集列表…",
                FontSize = 13,
                Foreground = DesktopVisuals.Brush(palette.Secondary),
                Margin = new(0, 16, 0, 16),
            };
            var episodesGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            var episodesScroller = new ScrollViewer
            {
                MaxHeight = 320,
                MinHeight = 160,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = episodesGrid,
            };

            var contentRoot = new StackPanel { Spacing = 10, MinWidth = 540, MaxWidth = 640 };
            contentRoot.Children.Add(topBar);
            contentRoot.Children.Add(quickRow);
            contentRoot.Children.Add(rangeRow);
            contentRoot.Children.Add(chunkScroller);
            contentRoot.Children.Add(loadingText);
            contentRoot.Children.Add(episodesScroller);

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = $"选集离线下载 · {seriesTitle}",
                Content = contentRoot,
                PrimaryButtonText = "开始离线下载",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
            };

            EmbyItem[] currentEpisodes = [];
            EmbyItem? CurrentSeason() => (seasonCombo.SelectedItem as ComboBoxItem)?.Tag as EmbyItem;
            bool IsDownloaded(EmbyItem ep) => existingState.TryGetValue(ep.Id, out var st) && st == "已完成";

            void ToggleSelect(EmbyItem ep, bool select)
            {
                if (IsDownloaded(ep)) return;
                if (select)
                {
                    if (selectedMap.TryAdd(ep.Id, ep))
                        orderedSelection.Add(ep.Id);
                }
                else
                {
                    if (selectedMap.Remove(ep.Id))
                        orderedSelection.Remove(ep.Id);
                }
            }

            void RefreshSummary()
            {
                int doneCount = currentEpisodes.Count(IsDownloaded);
                int curSelected = currentEpisodes.Count(e => selectedMap.ContainsKey(e.Id));
                int totalSelected = selectedMap.Count;
                summaryText.Text = totalSelected > curSelected
                    ? $"本季 {currentEpisodes.Length} 集 · 已离线 {doneCount} · 本季已选 {curSelected}（跨季共 {totalSelected} 集）"
                    : $"本季 {currentEpisodes.Length} 集 · 已离线 {doneCount} · 已选 {totalSelected} 集";
                dialog.PrimaryButtonText = totalSelected > 0 ? $"开始离线下载 ({totalSelected} 集)" : "开始离线下载";
                dialog.IsPrimaryButtonEnabled = totalSelected > 0;
            }

            void RenderEpisodes()
            {
                episodesGrid.Children.Clear();
                episodesGrid.ColumnDefinitions.Clear();
                episodesGrid.RowDefinitions.Clear();

                int total = currentEpisodes.Length;
                int chunkCount = Math.Max(1, (total + chunkSize - 1) / chunkSize);
                if (activeChunkIndex >= chunkCount) activeChunkIndex = 0;

                chunkPanel.Children.Clear();
                if (chunkCount > 1)
                {
                    chunkScroller.Visibility = Visibility.Visible;
                    for (int c = 0; c < chunkCount; c++)
                    {
                        int startIdx = c * chunkSize;
                        int endIdx = Math.Min(total, startIdx + chunkSize);
                        int capturedC = c;
                        bool active = c == activeChunkIndex;
                        var pillBg = DesktopVisuals.Brush(active ? (dark ? 0xF0FFFFFFu : 0xF0181D27u) : (dark ? 0x1EFFFFFFu : 0x0E161D2Au));
                        var pillHoverBg = DesktopVisuals.Brush(active ? (dark ? 0xFFFFFFFFu : 0xFF283040u) : (dark ? 0x32FFFFFFu : 0x1A161D2Au));
                        var pillFg = DesktopVisuals.Brush(active ? (dark ? 0xFF10131Au : 0xFFFFFFFFu) : palette.Text);
                        var pill = new Button
                        {
                            Content = $"{startIdx + 1}-{endIdx}",
                            Height = 28,
                            MinHeight = 28,
                            Padding = new(10, 0, 10, 0),
                            FontSize = 12,
                            CornerRadius = new(14),
                            Background = pillBg,
                            Foreground = pillFg,
                            BorderBrush = DesktopVisuals.Brush(active ? (dark ? 0xFFFFFFFFu : 0xFF181D27u) : (dark ? 0x30FFFFFFu : 0x20161D2Au)),
                            BorderThickness = new(1),
                        };
                        pill.Resources["ButtonBackground"] = pillBg;
                        pill.Resources["ButtonBackgroundPointerOver"] = pillHoverBg;
                        pill.Resources["ButtonBackgroundPressed"] = pillHoverBg;
                        pill.Resources["ButtonForeground"] = pillFg;
                        pill.Resources["ButtonForegroundPointerOver"] = pillFg;
                        pill.Resources["ButtonForegroundPressed"] = pillFg;
                        pill.Click += (_, _) => { activeChunkIndex = capturedC; RenderEpisodes(); };
                        chunkPanel.Children.Add(pill);
                    }
                    var selectChunkBtn = MakeQuickBtn("选本分段");
                    selectChunkBtn.Height = 28;
                    selectChunkBtn.MinHeight = 28;
                    selectChunkBtn.Click += (_, _) =>
                    {
                        int start = activeChunkIndex * chunkSize;
                        int end = Math.Min(currentEpisodes.Length, start + chunkSize);
                        for (int i = start; i < end; i++) ToggleSelect(currentEpisodes[i], true);
                        RenderEpisodes();
                    };
                    chunkPanel.Children.Add(selectChunkBtn);
                }
                else
                {
                    chunkScroller.Visibility = Visibility.Collapsed;
                }

                const int cols = 4;
                for (int c = 0; c < cols; c++)
                    episodesGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });

                int sliceStart = activeChunkIndex * chunkSize;
                int sliceCount = Math.Min(chunkSize, Math.Max(0, total - sliceStart));
                int rows = (sliceCount + cols - 1) / cols;
                for (int r = 0; r < rows; r++)
                    episodesGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });

                for (int i = 0; i < sliceCount; i++)
                {
                    var ep = currentEpisodes[sliceStart + i];
                    bool downloaded = IsDownloaded(ep);
                    bool queued = !downloaded && existingState.ContainsKey(ep.Id);
                    bool played = ep.UserData?.Played == true;
                    bool chosen = selectedMap.ContainsKey(ep.Id);

                    string epNum = ep.IndexNumber.HasValue ? $"第 {ep.IndexNumber.Value:00} 集" : $"第 {sliceStart + i + 1:00} 集";
                    string epState = downloaded ? "已离线" : queued ? "队列中" : chosen ? "✓ 已选" : played ? "已看" : "未看";
                    uint stateColor = downloaded ? 0xFF22C55Eu : queued ? 0xFF38BDF8u : chosen ? (dark ? 0xFF38BDF8u : 0xFF0284C7u) : palette.Secondary;

                    var tileBody = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
                    var topLine = new Grid();
                    topLine.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                    topLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    topLine.Children.Add(new TextBlock
                    {
                        Text = epNum,
                        FontSize = 12,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = DesktopVisuals.Brush(downloaded ? palette.Secondary : palette.Text),
                    });
                    var badge = new TextBlock
                    {
                        Text = epState,
                        FontSize = 10,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = DesktopVisuals.Brush(stateColor),
                    };
                    Grid.SetColumn(badge, 1);
                    topLine.Children.Add(badge);
                    tileBody.Children.Add(topLine);
                    tileBody.Children.Add(new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(ep.Name) ? epNum : ep.Name,
                        FontSize = 11,
                        Foreground = DesktopVisuals.Brush(palette.Secondary),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                    });

                    var tileBg = DesktopVisuals.Brush(chosen
                        ? (dark ? 0x3638BDF8u : 0x220284C7u)
                        : (dark ? 0x16FFFFFFu : 0x0A161D2Au));
                    var tileHoverBg = DesktopVisuals.Brush(chosen
                        ? (dark ? 0x4C38BDF8u : 0x320284C7u)
                        : (dark ? 0x28FFFFFFu : 0x16161D2Au));
                    var tileBorder = DesktopVisuals.Brush(chosen
                        ? (dark ? 0xCC38BDF8u : 0xCC0284C7u)
                        : (dark ? 0x26FFFFFFu : 0x1E161D2Au));
                    var tile = new Button
                    {
                        Content = tileBody,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new(9, 7, 9, 7),
                        CornerRadius = new(10),
                        IsEnabled = !downloaded && !queued,
                        Background = tileBg,
                        BorderBrush = tileBorder,
                        BorderThickness = new(chosen ? 1.5 : 1),
                    };
                    tile.Resources["ButtonBackground"] = tileBg;
                    tile.Resources["ButtonBackgroundPointerOver"] = tileHoverBg;
                    tile.Resources["ButtonBackgroundPressed"] = tileHoverBg;
                    tile.Resources["ButtonBorderBrush"] = tileBorder;
                    tile.Resources["ButtonBorderBrushPointerOver"] = tileBorder;
                    var capturedEp = ep;
                    tile.Click += (_, _) =>
                    {
                        ToggleSelect(capturedEp, !selectedMap.ContainsKey(capturedEp.Id));
                        RenderEpisodes();
                    };
                    Grid.SetRow(tile, i / cols);
                    Grid.SetColumn(tile, i % cols);
                    episodesGrid.Children.Add(tile);
                }
                RefreshSummary();
            }

            async Task LoadSeasonAsync(EmbyItem season, bool selectAnchor)
            {
                loadingText.Visibility = Visibility.Visible;
                episodesScroller.Visibility = Visibility.Collapsed;
                if (!episodesCache.TryGetValue(season.Id, out var rows))
                {
                    using var epTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    var res = await api.GetEpisodesAsync(seriesId, season.Id, epTimeout.Token);
                    rows = SeasonEpisodes(res.Items, seriesId, season.Id);
                    episodesCache[season.Id] = rows;
                }
                currentEpisodes = rows;
                activeChunkIndex = 0;
                if (rows.Length > 0)
                {
                    int minEp = rows.Min(e => e.IndexNumber ?? 1);
                    int maxEp = rows.Max(e => e.IndexNumber ?? rows.Length);
                    fromBox.Minimum = 1;
                    fromBox.Maximum = Math.Max(1, maxEp);
                    toBox.Minimum = 1;
                    toBox.Maximum = Math.Max(1, maxEp);
                    fromBox.Value = Math.Max(1, minEp);
                    toBox.Value = Math.Min(Math.Max(1, maxEp), Math.Max(1, minEp) + 9);
                }
                if (selectAnchor && anchorEpisodeId is not null)
                {
                    var anchor = rows.FirstOrDefault(e => string.Equals(e.Id, anchorEpisodeId, StringComparison.OrdinalIgnoreCase));
                    if (anchor is not null)
                    {
                        ToggleSelect(anchor, true);
                        int anchorPos = Array.IndexOf(rows, anchor);
                        if (anchorPos >= 0) activeChunkIndex = anchorPos / chunkSize;
                    }
                }
                loadingText.Visibility = Visibility.Collapsed;
                episodesScroller.Visibility = Visibility.Visible;
                RenderEpisodes();
            }

            void SelectNextN(int count)
            {
                if (currentEpisodes.Length == 0) return;
                int startPos = 0;
                if (anchorEpisodeId is not null)
                {
                    int idx = Array.FindIndex(currentEpisodes, e => string.Equals(e.Id, anchorEpisodeId, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) startPos = idx;
                }
                else
                {
                    int firstUnwatched = Array.FindIndex(currentEpisodes, e => e.UserData?.Played != true && !IsDownloaded(e));
                    if (firstUnwatched >= 0) startPos = firstUnwatched;
                }
                int picked = 0;
                for (int i = startPos; i < currentEpisodes.Length && picked < count; i++)
                {
                    var ep = currentEpisodes[i];
                    if (IsDownloaded(ep)) continue;
                    ToggleSelect(ep, true);
                    picked++;
                }
                activeChunkIndex = startPos / chunkSize;
                RenderEpisodes();
            }

            btnAll.Click += (_, _) =>
            {
                foreach (var ep in currentEpisodes) ToggleSelect(ep, true);
                RenderEpisodes();
            };
            btnUnwatched.Click += (_, _) =>
            {
                foreach (var ep in currentEpisodes) ToggleSelect(ep, ep.UserData?.Played != true);
                RenderEpisodes();
            };
            btnNext5.Click += (_, _) => SelectNextN(5);
            btnNext10.Click += (_, _) => SelectNextN(10);
            btnClear.Click += (_, _) =>
            {
                foreach (var ep in currentEpisodes) ToggleSelect(ep, false);
                RenderEpisodes();
            };
            btnApplyRange.Click += (_, _) =>
            {
                int start = (int)Math.Round(double.IsNaN(fromBox.Value) ? 1 : fromBox.Value);
                int end = (int)Math.Round(double.IsNaN(toBox.Value) ? start : toBox.Value);
                if (start > end) (start, end) = (end, start);
                int firstMatched = -1;
                for (int i = 0; i < currentEpisodes.Length; i++)
                {
                    var ep = currentEpisodes[i];
                    int num = ep.IndexNumber ?? (i + 1);
                    if (num >= start && num <= end)
                    {
                        ToggleSelect(ep, true);
                        if (firstMatched < 0) firstMatched = i;
                    }
                }
                if (firstMatched >= 0) activeChunkIndex = firstMatched / chunkSize;
                RenderEpisodes();
            };
            seasonCombo.SelectionChanged += async (_, _) =>
            {
                if (CurrentSeason() is { } s)
                {
                    try { await LoadSeasonAsync(s, selectAnchor: false); }
                    catch (Exception ex) { PlaybackTransport.Write("Warning", "Downloads.Season", "加载分集失败：" + ex.GetType().Name); }
                }
            };

            if (CurrentSeason() is { } firstSeason)
                await LoadSeasonAsync(firstSeason, selectAnchor: true);
            if (!Current()) return;

            var result = await ModalProtection.Show(dialog);
            if (result != ContentDialogResult.Primary || !Current() || selectedMap.Count == 0) return;

            int count = 0;
            foreach (var id in orderedSelection)
            {
                if (!Current()) break;
                if (!selectedMap.TryGetValue(id, out var episode)) continue;
                var job = await downloads.AddAsync(scope, episode);
                if (job.State == "已完成") continue;
                await (Task)Access.Call(page, "StartDownloadAsync", job)!;
                count++;
            }
            Access.Call(page, "ShowLibraryStatus", $"已将《{seriesTitle}》的 {count} 集加入离线下载，可在离线下载管理。", "下载任务", InfoBarSeverity.Success, false);
        }
        catch (Exception error)
        {
            PlaybackTransport.Write("Warning", "Downloads.Season", "选集离线下载未完成：" + error.GetType().Name);
            if (Current())
                await (Task)Access.Call(page, "ShowErrorDialogAsync", "选集离线下载", error is InvalidOperationException ? error.Message : "无法加载分集或排队任务，请检查网络后重试。")!;
        }
    }
    internal static EmbyItem[] SeasonEpisodes(IEnumerable<EmbyItem> items,string series,string season)
        =>items.Where(e=>e.Type=="Episode"&&!string.IsNullOrWhiteSpace(e.Id)
            && (string.IsNullOrEmpty(e.SeriesId)||e.SeriesId==series) && (string.IsNullOrEmpty(e.SeasonId)||e.SeasonId==season))
            .DistinctBy(e=>e.Id).OrderBy(e=>e.IndexNumber??int.MaxValue).ToArray();

    static string DirectoryFor(string media)
    {
        string target=media+".subtitles";
        CacheLayout.RejectLinks(target);
        return target;
    }
    internal static string Extension(string? codec)=>codec?.ToLowerInvariant() switch
    { "srt" or "subrip"=>".srt","ass"=>".ass","ssa"=>".ssa","webvtt" or "vtt"=>".vtt","pgs" or "hdmv_pgs_subtitle" or "sup"=>".sup",_=>"" };

    public static async Task CaptureSubtitles(Task transfer,object page,OfflineDownload job)
    {
        var client=Access.Get<EmbyApiClient?>(page,"_client");
        string scope=(string)Access.Call(page,"get_DesktopScope")!;
        var downloads=(OfflineDownloadManager)Access.Call(page,"get_Downloads")!;
        await transfer;
        if(client is null || job.Scope!=scope || !ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client")))return;
        try
        {
            var saved=(await downloads.ListAsync()).FirstOrDefault(d=>d.Id==job.Id&&d.State=="已完成");
            if(saved is null)return;
            string media=downloads.FilePath(job.Id,false);
            if(!File.Exists(media))return;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
            var version=ReadVersion(job.Item.Id);
            string item=version?.Item??job.Item.Id;
            var metadata=await client.GetDirectPlaybackInfoAsync(item,TimeSpan.FromSeconds(10),timeout.Token,null);
            if(!ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client")))return;
            // The download endpoint supplies the default source. Only use
            // external tracks that can be associated with that same edition.
            var source=version is not null&&version.Scope==scope
                ?metadata.MediaSources.SingleOrDefault(s=>s.Id==version.Source)
                :metadata.MediaSources.Count==1?metadata.MediaSources[0]:null;
            if(source is null || string.IsNullOrWhiteSpace(source.Id))return;
            var tracks=source.MediaStreams.Where(s=>s.Type=="Subtitle"&&s.IsExternal&&s.Index>=0&&Extension(s.Codec)!="")
                .DistinctBy(s=>s.Index).Take(8).ToArray();
            string root=DirectoryFor(media);
            foreach(var track in tracks)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if(!ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client"))||!File.Exists(media))break;
                try
                {
                    string label=string.Concat((track.Language??"und").Take(15).Where(c=>char.IsAsciiLetterOrDigit(c)||c=='-'));
                    string file=Path.Combine(root,track.Index.ToString("0000",CultureInfo.InvariantCulture)+"-"+label+Extension(track.Codec));
                    CacheLayout.RejectLinks(file);
                    if(File.Exists(file))continue;
                    byte[] bytes=await client.GetExternalSubtitleAsync(item,source.Id,track,timeout.Token);
                    if(bytes.Length is 0 or >8*1024*1024 || !File.Exists(media)
                        || !ReferenceEquals(client,Access.Get<EmbyApiClient?>(page,"_client")))continue;
                    Directory.CreateDirectory(root);
                    string stage=Path.Combine(root,Guid.NewGuid().ToString("N")+".part");
                    try { await File.WriteAllBytesAsync(stage,bytes,timeout.Token);File.Move(stage,file,true); }
                    finally { File.Delete(stage); }
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or HttpRequestException or EmbyApiException)
                { PlaybackTransport.Write("Warning","Downloads.Subtitles","外挂字幕暂不可用："+error.GetType().Name); }
            }
        }
        catch(Exception error)
        { PlaybackTransport.Write("Warning","Downloads.Subtitles","外挂字幕下载未完成："+error.GetType().Name); }
    }

    internal static void Append(List<string> options,string media,string? dataRoot=null)
    {
        if(Uri.TryCreate(media,UriKind.Absolute,out var uri)&&uri.IsFile)media=uri.LocalPath;
        if(!Path.IsPathFullyQualified(media))return;
        try
        {
            if(!CacheLayout.IsWithin(Path.Combine(dataRoot??CachePaths.UserDataRoot,"Downloads"),media))return;
            string root=DirectoryFor(media);
            if(!Directory.Exists(root))return;
            string list=string.Join(';',Directory.EnumerateFiles(root).Where(path=>!path.Contains(';')
                && DesktopSubtitles.Supported(path)&&new FileInfo(path) is {Length:>0 and <=8*1024*1024}
                && (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0).Order(StringComparer.OrdinalIgnoreCase).Take(8));
            if(list.Length>0)options.Add(FormattableString.Invariant($"sub-files=%{Encoding.UTF8.GetByteCount(list)}%{list}"));
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException)
        { PlaybackTransport.Write("Warning","Downloads.Subtitles","本机字幕读取失败："+error.GetType().Name); }
    }
}
