using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Models;

namespace Yingyu.Update;

// The session's original skip resolver and EOF/progress/episode switch paths
// remain authoritative. This owns only a cancellable presentation/delay.
public static class PlayerSkipCountdown
{
    static readonly ConditionalWeakTable<object,State> States=new();
    static readonly ConditionalWeakTable<object,State> Overlays=new();
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    public static void Bind(object session)
    {
        if(Access.Get<object?>(session,"_overlay") is not FrameworkElement overlay)return;
        var state=States.GetValue(session,s=>new State(s,overlay));
        state.EnsureMedia();
        Overlays.Remove(overlay);Overlays.Add(overlay,state);
    }
    public static void Observe(object session)
    {
        if(!States.TryGetValue(session,out var state)){Bind(session);if(!States.TryGetValue(session,out state))return;}
        state.Observe();
    }
    public static void Interrupt(object session)
    {
        if (!States.TryGetValue(session, out var state)) return;
        state.ConfirmOpeningIntro();
        state.StopSkip();
        state.RetireSeek();
        state.ExpectedItem = null;
        state.StartAt = 0;
    }
    public static void Ready(object session)
    {
        if(!States.TryGetValue(session,out var state))return;
        state.DispatchReady();
    }
    public static void SeekApplied(object session)
    {
        try{PlayerDanmaku.Sought(session);if(States.TryGetValue(session,out var state))state.Applied();}
        catch(Exception e){PlaybackTransport.Write("Warning","Playback.Skip","定位显示同步未完成；"+e.GetType().Name);}
    }
    public static void BeforeSeek(object session)
    {
        if (!States.TryGetValue(session, out var state) || state.SubmittingCreditsSeek == null)
            Interrupt(session);
    }

    internal static bool IsSubmittingCreditsSeek(object session) =>
        States.TryGetValue(session, out var state) && state.SubmittingCreditsSeek == true;
    public static void RememberNext(object session,string? item)
    {
        if(!States.TryGetValue(session,out var state))return;
        state.ExpectedItem=item??Access.Get<string?>(Access.Get<object>(session,"_nextEpisodeCountdown"),"_itemId");
        state.ExpectedUntil=Environment.TickCount64+60000;
    }
    internal static double? PrepareStart(object session, MpvPlayOptions options)
    {
        if (!States.TryGetValue(session, out var state) || NativeDolby.IsClosing(session)) return null;
        var item = Access.Get<EmbyItem>(session, "_item");
        if (PlayerPresentation.ConsumeStartFromBeginning(item.Id))
        {
            options.StartPosition = 0;
            state.StartAt = 0;
            return null;
        }
        state.EnsureMedia();
        if (!DesktopTheme.Options.AutoSkipIntroCredits)
        {
            state.ExpectedItem = null;
            state.StartAt = 0;
            return null;
        }
        if (state.StartAt > 0)
            return state.StartAt > (options.StartPosition ?? 0) ? state.StartAt : null;
        bool expected = state.ExpectedItem == item.Id && Environment.TickCount64 <= state.ExpectedUntil;
        state.ExpectedItem = null;
        var source = Access.Get<MediaSourceInfo>(session, "_source");
        var desktop = Access.Get<DesktopLibraryState>(session, "_desktopOptions");
        var scope = (string)session.GetType().GetProperty("SkipScope", Flags)!.GetValue(session)!;
        var manual = desktop.Skips.GetValueOrDefault(scope) ?? new SkipPreference();
        var start = SwitchIntroStart(item, source, manual, options.StartPosition, expected || true);
        state.StartAt = start ?? 0;
        return start;
    }

    internal static void ReleaseStart(object session)
    {
        if (States.TryGetValue(session, out var state)) state.StartAt = 0;
    }

    internal static double? SwitchIntroStart(
        EmbyItem item, MediaSourceInfo source, SkipPreference manual, double? savedPosition, bool continuing)
    {
        if (!EpisodeRequests.IsEpisode(item) || source.IsInfiniteStream == true) return null;
        double position = savedPosition ?? 0;
        if (!double.IsFinite(position) || position < 0) return null;
        // Priority 1: User manual intro setting ALWAYS wins.
        if (double.IsFinite(manual.IntroSeconds) && manual.IntroSeconds > 0)
            return position < manual.IntroSeconds - 0.5 ? manual.IntroSeconds : null;

        // Priority 2: Auto-detected Emby MarkerType / chapter title (only jump directly
        // at opening when intro starts within the first 5s so recaps are never swallowed).
        var chapters = (source.Chapters ?? []).Concat(item.Chapters ?? []).ToArray();
        if (chapters.Length > 0)
        {
            double duration = (item.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
            if (!double.IsFinite(duration) || duration < 180) duration = 3600;
            var raw = chapters.Select(c => (c.Name ?? "", c.MarkerType ?? "", c.StartPositionTicks / (double)TimeSpan.TicksPerSecond));
            var (iStart, iEnd, _) = DetectAutoSkipWindows(raw, duration);
            if (iStart is { } s && iEnd is { } e && s <= 5.0 && e > position + 1.0)
                return e;
        }
        return null;
    }
    public static bool AllowsNext(object session)=>!States.TryGetValue(session,out var state)||!state.CancelledCredits;
    public static bool StartNext(object session,string item)
    {
        if(!States.TryGetValue(session,out var state))return false;
        state.EnsureMedia();
        if(state.CancelledCredits)return true;
        if(!state.ReadyForNext||Environment.TickCount64>state.ReadyUntil){state.ReadyForNext=false;return false;}
        state.ReadyForNext=false;
        Access.Call(session,"PlayPendingNextEpisode",item);
        return true;
    }
    public static void ShowNext(object overlay,int seconds)
    {
        if(Overlays.TryGetValue(overlay,out var state))state.ShowNatural(seconds);
    }
    public static void HideNext(object overlay)
    {
        if(Overlays.TryGetValue(overlay,out var state))state.HideNatural();
        Access.Get<Button>(overlay,"PlayNextNowButton").Visibility=Visibility.Collapsed;
        Access.Get<Button>(overlay,"CancelNextButton").Visibility=Visibility.Collapsed;
    }
    static readonly Regex IntroTitleRegex = new(
        @"(^|[\s\-_:：\[\(（【])(op|op\s*\d*|opening|intro|introduction|title\s*sequence|片头|片頭|主题曲|主題曲)($|[\s\-_:：\]\)）】])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CreditsTitleRegex = new(
        @"(^|[\s\-_:：\[\(（【])(ed|ed\s*\d*|ending|outro|credits|end\s*credits|closing|片尾|演职员|演職員|职员表)($|[\s\-_:：\]\)）】])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static (double? IntroStart, double? IntroEnd, double? CreditsStart) DetectAutoSkipWindows(
        IEnumerable<(string Name, string Marker, double Start)> rawEntries,
        double duration)
    {
        if (!double.IsFinite(duration) || duration < 180) return (null, null, null);
        var entries = rawEntries
            .Where(e => double.IsFinite(e.Start) && e.Start >= 0 && e.Start < duration)
            .OrderBy(e => e.Start)
            .ToArray();
        if (entries.Length == 0) return (null, null, null);

        double? introStart = null, introEnd = null, creditsStart = null;
        for (int i = 0; i < entries.Length; i++)
        {
            string marker = (entries[i].Marker ?? "").Trim().ToLowerInvariant();
            if (marker == "introstart" && introStart is null) introStart = entries[i].Start;
            else if (marker == "introend" && introStart is not null && introEnd is null && entries[i].Start > introStart)
                introEnd = entries[i].Start;
            else if (marker == "creditsstart" && creditsStart is null) creditsStart = entries[i].Start;
        }
        if (introStart is { } iStart && introEnd is null)
        {
            var next = entries.FirstOrDefault(e => e.Start > iStart);
            if (next.Start > iStart) introEnd = next.Start;
        }
        if (introStart is null || creditsStart is null)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                string name = (entries[i].Name ?? "").Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (introStart is null && entries[i].Start <= 600 && IntroTitleRegex.IsMatch(name))
                {
                    double nextStart = i + 1 < entries.Length ? entries[i + 1].Start : entries[i].Start + 90;
                    introStart = entries[i].Start;
                    introEnd = nextStart;
                }
                if (creditsStart is null && entries[i].Start >= duration - 600 && entries[i].Start > duration * 0.55 && CreditsTitleRegex.IsMatch(name))
                {
                    creditsStart = entries[i].Start;
                }
            }
        }
        if (introStart is { } s && introEnd is { } e)
        {
            double len = e - s;
            if (s > 600 || len < 5 || len > 600 || e >= duration) { introStart = null; introEnd = null; }
        }
        else { introStart = null; introEnd = null; }

        if (creditsStart is { } cs)
        {
            double rem = duration - cs;
            if (cs <= duration * 0.55 || rem < 5 || rem > 600) creditsStart = null;
        }
        if (introEnd is { } ie && creditsStart is { } c && ie > c) creditsStart = null;
        return (introStart, introEnd, creditsStart);
    }

    sealed class State
    {
        readonly object session;readonly FrameworkElement overlay;
        readonly Grid layer=new(){HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch};
        readonly TextBlock label=new(){TextWrapping=TextWrapping.Wrap,FontSize=14,Foreground=DesktopVisuals.Brush(0xFFFFFFFF),MaxWidth=248};
        readonly Border panel,replay;readonly Button restart;readonly TextBlock replayText;
        readonly DispatcherQueueTimer replayTimer;bool replayOffered,restarting;int restartRevision;
        readonly DispatcherQueueTimer timer;
        int generation=int.MinValue,remaining,skipRevision;
        string? phase;
        double target;
        bool autoChaptersProbed;
        double? autoIntroStart,autoIntroEnd,autoCreditsStart;
        // Leaving the intro range must not clear this playback's skip decision.
        bool introConsumed;
        bool cancelledIntro,natural,issued;
        internal bool CancelledCredits,ReadyForNext;
        internal bool? SubmittingCreditsSeek;
        string? itemId;
        internal bool ChangedItem;
        internal string? ExpectedItem;internal long ExpectedUntil,ReadyUntil;internal double StartAt;
        internal State(object session,FrameworkElement overlay)
        {
            this.session=session;this.overlay=overlay;
            var body=new StackPanel{Spacing=10};body.Children.Add(label);
            var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,HorizontalAlignment=HorizontalAlignment.Right};
            var now=new Button{Content="立刻跳转",Padding=new(12,5,12,5),FontSize=12};
            var cancel=new Button{Content="取消",Padding=new(12,5,12,5),FontSize=12};
            now.Click+=(_,_)=>JumpNow();cancel.Click+=(_,_)=>Cancel();actions.Children.Add(now);actions.Children.Add(cancel);body.Children.Add(actions);
            panel=new Border{Name="PlayerAutoSkipPanel",HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Margin=new(20,20,24,24),Padding=new(16),CornerRadius=new(8),Background=DesktopVisuals.Brush(0xEE202125),BorderBrush=DesktopVisuals.Brush(0x444E5058),BorderThickness=new(1),Child=body,Visibility=Visibility.Collapsed};
            layer.Children.Add(panel);
            var resumeBody=new Grid{ColumnSpacing=10};resumeBody.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});resumeBody.ColumnDefinitions.Add(new(){Width=GridLength.Auto});resumeBody.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            replayText=new TextBlock{FontSize=12,Foreground=DesktopVisuals.Brush(0xFFE6E7EA),VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};resumeBody.Children.Add(replayText);
            restart=new Button{Content="重头播放",FontSize=12,Padding=new(4),MinWidth=0,MinHeight=28,Background=DesktopVisuals.Brush(0),BorderThickness=new(0),Foreground=DesktopVisuals.Brush(0xFF46C3F1)};Grid.SetColumn(restart,1);resumeBody.Children.Add(restart);restart.Click+=async(_,_)=>await Restart();
            var dismiss=new Button{Content="×",FontSize=16,Padding=new(4),MinWidth=24,MinHeight=28,Background=DesktopVisuals.Brush(0),BorderThickness=new(0),Foreground=DesktopVisuals.Brush(0xFFB6B8BE)};Grid.SetColumn(dismiss,2);resumeBody.Children.Add(dismiss);dismiss.Click+=(_,_)=>HideReplay();
            replay=new Border{Name="PlayerReplayNotice",HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Bottom,Padding=new(12,6,8,6),CornerRadius=new(6),Background=DesktopVisuals.Brush(0xEE202125),BorderBrush=DesktopVisuals.Brush(0x444E5058),BorderThickness=new(1),Child=resumeBody,Visibility=Visibility.Collapsed};layer.Children.Add(replay);
            replayTimer=overlay.DispatcherQueue.CreateTimer();replayTimer.IsRepeating=false;replayTimer.Interval=TimeSpan.FromSeconds(8);replayTimer.Tick+=(_,_)=>HideReplay();
            overlay.SizeChanged+=(_,_)=>PlaceReplay();
            timer=overlay.DispatcherQueue.CreateTimer();timer.Interval=TimeSpan.FromSeconds(1);timer.IsRepeating=true;timer.Tick+=Tick;
            overlay.Loaded+=(_,_)=>Attach();
            overlay.Unloaded+=(_,_)=>{StopSkip();RetireSeek();HideReplay();restartRevision++;restarting=false;ExpectedItem=null;natural=false;panel.Visibility=Visibility.Collapsed;};
            overlay.GetType().GetEvent("ControlsVisibilityChanged")!.AddEventHandler(overlay,new EventHandler<bool>((_,visible)=>{panel.Margin=new(20,20,24,visible?116:24);PlaceReplay();}));
            if(overlay.IsLoaded)Attach();
        }
        bool Closing=>(bool)session.GetType().GetProperty("_isClosing",Flags)!.GetValue(session)!;
        bool Current=>overlay.IsLoaded&&!Closing&&!Access.Get<bool>(session,"_switching")&&!Access.Get<bool>(session,"_manualSwitchPending")
            &&generation==Access.Get<int>(session,"_mediaGeneration")&&ReferenceEquals(overlay,Access.Get<object?>(session,"_overlay"));
        void Attach()
        {
            var root=Access.Get<Grid>(overlay,"RootGrid");
            Grid.SetRowSpan(layer,Math.Max(1,root.RowDefinitions.Count));Grid.SetColumnSpan(layer,Math.Max(1,root.ColumnDefinitions.Count));
            if(!root.Children.Contains(layer)){Canvas.SetZIndex(layer,80);root.Children.Add(layer);}
            panel.Margin=new(20,20,24,Access.Get<bool>(overlay,"_controlsVisible")?116:24);PlaceReplay();
        }
        internal void ResetMedia(){StopSkip();RetireSeek();HideReplay();replayOffered=false;restarting=false;restart.IsEnabled=true;restartRevision++;generation=Access.Get<int>(session,"_mediaGeneration");StartAt=0;SubmittingCreditsSeek=null;cancelledIntro=introConsumed=CancelledCredits=ReadyForNext=issued=natural=false;autoChaptersProbed=false;autoIntroStart=autoIntroEnd=autoCreditsStart=null;panel.Visibility=Visibility.Collapsed;}
        internal void EnsureMedia()
        {
            if (generation == Access.Get<int>(session, "_mediaGeneration")) return;
            string next = Access.Get<EmbyItem>(session, "_item").Id;
            ChangedItem = itemId != null && !string.Equals(itemId, next, StringComparison.Ordinal);
            itemId = next;
            ResetMedia();
        }
        void PlaceReplay()
        {
            if(!overlay.IsLoaded)return;
            replay.MaxWidth=Math.Max(120,Math.Min(360,overlay.ActualWidth-40));
            replay.Margin=new(20,20,20,Access.Get<bool>(overlay,"_controlsVisible")?116:24);
        }
        internal void ConfirmOpeningIntro()
        {
            if (introConsumed || StartAt <= 0 || generation != Access.Get<int>(session, "_mediaGeneration") ||
                !Access.Get<bool>(session, "_hasStartedPlayback")) return;
            var position = Access.Get<double>(session, "_position");
            if (Math.Abs(position - StartAt) < 1)
            {
                introConsumed = true;
                return;
            }
            if (Access.Get<MpvClient?>(session, "_mpvClient") is not { IsDisposed: false } client) return;
            try
            {
                // The file-local option can still identify the opening jump after playback advances.
                if (double.TryParse(PlaybackTransport.Get(client, "options/start"), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var applied) && Math.Abs(applied - StartAt) < .05)
                    introConsumed = true;
            }
            catch (InvalidOperationException) { /* An unavailable read must never block a manual seek. */ }
        }
        internal void DispatchReady()
        {
            int expected=Access.Get<int>(session,"_mediaGeneration");
            overlay.DispatcherQueue.TryEnqueue(async ()=>{
                try{
                    if(expected!=Access.Get<int>(session,"_mediaGeneration"))return;EnsureMedia();
                    if(replayOffered||!Current||!Access.Get<bool>(session,"_hasStartedPlayback"))return;
                    AndroidPlayerTools.RestoreAudioBalance(session);
                    ConfirmOpeningIntro();
                    replayOffered=true;double position=Access.Get<double>(session,"_position");
                    // STRM/HLS fallback: if Lua on_preloaded couldn't jump because seekable wasn't ready,
                    // silently seek to StartAt once playback actually starts.
                    if (StartAt > 0 && DesktopTheme.Options.AutoSkipIntroCredits)
                    {
                        double duration = Access.Get<double>(session, "_duration");
                        if (!introConsumed && double.IsFinite(position) && position < StartAt - 1.5 &&
                            (!double.IsFinite(duration) || duration <= 0 || StartAt < duration - 2))
                        {
                            double jumpTo = StartAt;
                            introConsumed = true;
                            try
                            {
                                await (Task)Access.Call(session, "SeekAsync", jumpTo)!;
                                if (!Current || expected != Access.Get<int>(session, "_mediaGeneration")) return;
                            }
                            catch { introConsumed = false; }
                        }
                        if (introConsumed)
                        {
                            replayText.Text = "已跳过片头（" + PlayerInfoData.Clock(StartAt) + "）";
                            PlaceReplay();
                            replay.Visibility = Visibility.Visible;
                            replayTimer.Start();
                            return;
                        }
                    }
                    if (!double.IsFinite(position) || position < 3) return;
                    replayText.Text="当前播放至 "+PlayerInfoData.Clock(position);PlaceReplay();replay.Visibility=Visibility.Visible;replayTimer.Start();
                }catch(Exception e){PlaybackTransport.Write("Warning","Playback.Skip","续播提示未显示；"+e.GetType().Name);}
            });
        }
        void HideReplay(){replayTimer.Stop();replay.Visibility=Visibility.Collapsed;}
        internal void Applied()
        {
            if(!Current)return;HideReplay();
            if(!restarting||Math.Abs(Access.Get<double>(session,"_position"))>.05)return;
            restarting=false;cancelledIntro=CancelledCredits=issued=natural=false;StopSkip();
            // Re-evaluate the original chapter/manual policy at the committed 0.
            // The normal three-second countdown remains cancellable and pauses
            // during pause or buffering; this never uses next-episode StartAt.
            Access.Call(session,"DesktopPlayerTick",(object?)null,(object?)null);
        }
        async Task Restart()
        {
            if(!Current||restarting)return;ConfirmOpeningIntro();HideReplay();restart.IsEnabled=false;
            int expected=generation,revision=++restartRevision;restarting=true;StopSkip();RetireSeek();natural=false;
            cancelledIntro=CancelledCredits=issued=ReadyForNext=false;ExpectedItem=null;StartAt=0;
            try{
                await (Task)Access.Call(session,"RunSafelyAsync",(Func<Task>)(async()=>{
                    if(!Current||expected!=generation||revision!=restartRevision)return;
                    await (Task)Access.Call(session,"SeekAsync",0d)!;
                    if(Current&&expected==generation&&revision==restartRevision&&Access.Get<bool>(session,"_isPaused"))await (Task)Access.Call(session,"TogglePlayAsync")!;
                }))!;
            }catch(Exception e){PlaybackTransport.Write("Warning","Playback.Skip","重头播放未完成；"+e.GetType().Name);}
            finally{if(expected==generation&&revision==restartRevision){restarting=false;restart.IsEnabled=true;}}
        }
        (string? Region, double? Target) ResolveSkipRegion()
        {
            var text=Access.Get<Button>(overlay,"SkipButton").Content?.ToString();
            if(Access.Get<double?>(session,"_skipTarget") is { } hostTarget)
            {
                var hostRegion = text=="跳过片头"?"intro":text=="跳过片尾"?"credits":null;
                if (hostRegion is not null) return (hostRegion, hostTarget);
            }
            if (!Access.Get<bool>(session, "_hasStartedPlayback")) return (null, null);
            double duration = Access.Get<double>(session, "_duration");
            if (!double.IsFinite(duration) || duration < 180) return (null, null);
            EnsureAutoChaptersProbed(duration);
            double position = Access.Get<double>(session, "_position");
            if (!double.IsFinite(position) || position < 0) return (null, null);
            if (autoIntroStart is { } iStart && autoIntroEnd is { } iEnd &&
                position >= iStart && position < iEnd - 0.5)
                return ("intro", iEnd);
            if (autoCreditsStart is { } cStart &&
                position >= cStart && position < duration - 1.0)
                return ("credits", duration);
            return (null, null);
        }
        void EnsureAutoChaptersProbed(double duration)
        {
            if (autoChaptersProbed) return;
            if (Access.Get<MpvClient?>(session, "_mpvClient") is not { IsDisposed: false } client) return;
            autoChaptersProbed = true;
            var entries = new List<(string Name, string Marker, double Start)>();
            try
            {
                if (Access.Get<EmbyItem?>(session, "_item") is { } item &&
                    item.GetType().GetProperty("Chapters", Flags)?.GetValue(item) is System.Collections.IEnumerable embyChapters)
                {
                    foreach (var ch in embyChapters)
                    {
                        if (ch is null) continue;
                        var t = ch.GetType();
                        string name = t.GetProperty("Name", Flags)?.GetValue(ch)?.ToString() ?? "";
                        string marker = t.GetProperty("MarkerType", Flags)?.GetValue(ch)?.ToString() ?? "";
                        if (t.GetProperty("StartPositionTicks", Flags)?.GetValue(ch) is long ticks && ticks >= 0)
                            entries.Add((name, marker, ticks / 10_000_000.0));
                    }
                }
            }
            catch { }
            try
            {
                if (int.TryParse(PlaybackTransport.Get(client, "chapter-list/count"), out var count) && count is > 0 and <= 2048)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (double.TryParse(PlaybackTransport.Get(client, $"chapter-list/{i}/time"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var time) && double.IsFinite(time) && time >= 0)
                        {
                            string title = PlaybackTransport.Get(client, $"chapter-list/{i}/title") ?? "";
                            entries.Add((title, "", time));
                        }
                    }
                }
            }
            catch { }
            (autoIntroStart, autoIntroEnd, autoCreditsStart) = DetectAutoSkipWindows(entries, duration);
        }
        internal void Observe()
        {
            EnsureMedia();
            var (region, nextValue) = ResolveSkipRegion();
            Access.Get<Button>(overlay,"SkipButton").Visibility=Visibility.Collapsed;
            if(!Current){StopSkip();return;}
            if (ReadyForNext && Environment.TickCount64 <= ReadyUntil)
                KeepOpenCompletion.RecheckAfterCredits(session);
            if(natural||restarting)return;
            if (Access.Get<bool>(session,"_endReached")) { StopSkip(); return; }
            if(region==null || nextValue is not { } next){StopSkip();issued=false;return;}
            if (region == "intro" && (cancelledIntro || introConsumed) ||
                region == "credits" && CancelledCredits) { StopSkip(); return; }
            if (phase == region && (region == "credits" || Math.Abs(target - next) < .05))
            {
                target = next;
                return;
            }
            if(issued)return;
            StopSkip();phase=region;target=next;remaining=3;
            panel.Visibility=Visibility.Visible;Paint();
            if (DesktopTheme.Options.AutoSkipIntroCredits) timer.Start();
        }
        void Paint()
        {
            var item=Access.Get<EmbyItem>(session,"_item");
            bool autoNext=(bool)Access.Get<object>(session,"_experience").GetType().GetProperty("AutoNext")!.GetValue(Access.Get<object>(session,"_experience"))!;
            if (!DesktopTheme.Options.AutoSkipIntroCredits)
            {
                label.Text = phase == "intro" ? "片头可跳过" : "片尾可跳过";
                return;
            }
            label.Text=phase=="intro"?$"{remaining} 秒后跳过片头":autoNext&&item.Type.Equals("Episode",StringComparison.OrdinalIgnoreCase)&&!Access.Get<bool>(session,"_sleepAfterEpisode")?$"{remaining} 秒后跳过片尾并自动续播":$"{remaining} 秒后跳过片尾";
        }
        void Tick(DispatcherQueueTimer sender,object args)
        {
            try
            {
                if(!Current||natural){StopSkip();return;}
                var (region, valueOpt) = ResolveSkipRegion();
                if (region != phase || valueOpt is not { } value ||
                    phase != "credits" && Math.Abs(value - target) > .05) { StopSkip(); return; }
                target = value;
                // Pause/buffering never consumes countdown time or launches a seek.
                if(Access.Get<bool>(session,"_isPaused")){Paint();return;}
                var client=Access.Get<Richasy.MpvKernel.Core.MpvClient?>(session,"_mpvClient");
                if (client == null || PlaybackTransport.Get(client,"paused-for-cache") == "yes" ||
                    PlaybackTransport.Get(client,"seeking") == "yes" ||
                    PlaybackTransport.Get(client,"eof-reached") == "yes") return;
                if(--remaining>0){Paint();return;}
                ExecuteSkip();
            }
            catch(Exception){StopSkip();ReadyForNext=false;PlaybackTransport.Write("Warning","Playback.Skip","自动跳过未完成，已保留本集播放。 ");}
        }
        void JumpNow()
        {
            try
            {
                if(!Current)return;
                if(natural)Access.Call(session,"PlayPendingNextEpisode",(object?)null);
                else if(phase!=null && ResolveSkipRegion().Region==phase)ExecuteSkip();
            }
            catch(Exception){StopSkip();ReadyForNext=false;PlaybackTransport.Write("Warning","Playback.Skip","跳转未完成，请重试。 ");}
        }
        void ExecuteSkip()
        {
            bool credits=phase=="credits";double destination=target;
            if (!credits) introConsumed = true;
            issued=true;StopSkip();
            _=Seek(destination,credits,++skipRevision);
        }
        async Task Seek(double destination, bool credits,int revision)
        {
            int requestedGeneration=generation;
            bool Owned() => requestedGeneration == generation && revision == skipRevision;
            try
            {
                if(!Current)return;
                await (Task)Access.Call(session,"RunSafelyAsync",(Func<Task>)(async()=>
                {
                    if(!Owned()||!Current)return;
                    try
                    {
                        var client=Access.Get<Richasy.MpvKernel.Core.MpvClient?>(session,"_mpvClient");
                        if (credits)
                        {
                            if (client == null || ResolveSkipRegion().Region != "credits" ||
                                PlaybackTransport.Get(client,"eof-reached") != "no" ||
                                PlaybackTransport.Get(client,"seeking") == "yes") return;
                            if (!PlaybackEndPolicy.TryCreditsSeekPosition(Access.Get<double>(session,"_position"),
                                destination,PlaybackTransport.Get(client,"duration"),out destination)) return;
                            ReadyForNext = true;
                            ReadyUntil = Environment.TickCount64 + 15000;
                        }
                        // SeekAsync cancels any queued next episode before its first await.
                        // Protect this skip only during that synchronous call. A later
                        // user seek, cancellation or media switch still invalidates it.
                        SubmittingCreditsSeek = credits;
                        Task request;
                        try { request = (Task)Access.Call(session,"SeekAsync",destination)!; }
                        finally { SubmittingCreditsSeek = null; }
                        await request;
                    }
                    catch{if(Owned())ReadyForNext=false;throw;}
                }))!;
            }
            catch(Exception){if(Owned())ReadyForNext=false;PlaybackTransport.Write("Warning","Playback.Skip","自动定位失败，保留本集。 ");}
        }
        internal void RetireSeek()
        {
            skipRevision++;
            ReadyForNext=false;
        }
        internal void StopSkip(){timer.Stop();phase=null;if(!natural)panel.Visibility=Visibility.Collapsed;}
        internal void ShowNatural(int seconds)
        {
            EnsureMedia();StopSkip();natural=true;
            Access.Call(overlay,"UpdatePlayingState",false);
            // Separate from the centered loading/error panel and playback chrome.
            Access.Get<Border>(overlay,"PlaybackStatusPanel").Visibility=Visibility.Collapsed;
            Access.Get<Button>(overlay,"PlayNextNowButton").Visibility=Visibility.Collapsed;
            Access.Get<Button>(overlay,"CancelNextButton").Visibility=Visibility.Collapsed;
            label.Text=$"本集已结束 · {seconds} 秒后播放下一集";
            panel.Visibility=Visibility.Visible;
        }
        internal void HideNatural(){natural=false;panel.Visibility=Visibility.Collapsed;}
        void Cancel()
        {
            if(natural||phase=="credits")CancelledCredits=true;
            else if(phase=="intro")cancelledIntro=true;
            RetireSeek();StopSkip();natural=false;panel.Visibility=Visibility.Collapsed;
            Access.Call(session,"CancelNextEpisode");
        }
    }
}
