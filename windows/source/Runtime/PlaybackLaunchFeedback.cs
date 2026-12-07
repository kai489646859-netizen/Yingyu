using System.Diagnostics;
using System.Runtime.CompilerServices;
using EmbyDesktop.Core.Models;
using Microsoft.UI.Xaml.Controls;

namespace Yingyu.Update;

public static class PlaybackLaunchFeedback
{
    static readonly ConditionalWeakTable<object, Pending> Launches = new();
    static readonly ConditionalWeakTable<object, Pending> Sessions = new();
    static readonly ConditionalWeakTable<object, Action<bool>> SpotlightHooks = new();
    static readonly ConditionalWeakTable<object, Button> RestartButtons = new();
    static readonly Task<bool> Rejected = Task.FromResult(false);

    internal static void RegisterSpotlight(object page, Action<bool> onBusyChanged)
    {
        SpotlightHooks.Remove(page);
        SpotlightHooks.Add(page, onBusyChanged);
    }

    internal static void RegisterRestartButton(object page, Button button)
    {
        RestartButtons.Remove(page);
        RestartButtons.Add(page, button);
    }

    public static Task<bool>? Admit(object page, bool waitForTurn, CancellationToken token)
    {
        if (Launches.TryGetValue(page, out var pending) &&
            !(pending.WindowOpened && waitForTurn) &&
            (!pending.Ticket.CanBeCanceled || pending.Ticket != token)) return Rejected;
        var blocked = PlaybackLaunchGuard.Repeated(page, waitForTurn);
        if (blocked is not null) return blocked;
        // Synchronously lock all playback buttons at 0ms before async metadata/route preparation begins.
        LockButtonsImmediately(page);
        return null;
    }

    static void LockButtonsImmediately(object page)
    {
        if (page is not Microsoft.UI.Xaml.FrameworkElement element || !element.DispatcherQueue.HasThreadAccess) return;
        try
        {
            if (Access.Get<Button?>(page, "DetailPlayButton") is { } playBtn) playBtn.IsEnabled = false;
            if (Access.Get<TextBlock?>(page, "DetailPlayButtonText") is { } playText) playText.Text = "等待播放器弹出";
            if (RestartButtons.TryGetValue(page, out var restartBtn)) restartBtn.IsEnabled = false;
            if (SpotlightHooks.TryGetValue(page, out var hook)) hook(true);
        }
        catch { }
    }

    internal static bool CanStartFromPoster(object page)
    {
        if (Launches.TryGetValue(page, out _)) return false;
        try
        {
            if (Access.Call(page, "get_IsPlaybackActive") is true) return false;
            if (Access.Get<SemaphoreSlim>(page, "_playbackStartGate").CurrentCount == 0) return false;
        }
        catch { }
        return true;
    }

    internal static bool Cancel(object page)
    {
        if (!Launches.TryGetValue(page, out var pending)) return false;
        pending.CancelledByUser = true;
        try { pending.TicketSource?.Cancel(); } catch (ObjectDisposedException) { }
        try { pending.Source?.Cancel(); } catch (ObjectDisposedException) { }
        var player = pending.Player;
        if (player is not null && !pending.WindowOpened)
        {
            try
            {
                if (!NativeDolby.IsClosing(player))
                    _ = Access.Call(player, "DisposeAsync");
            }
            catch { }
        }
        End(pending);
        try { PlaybackTransport.Write("Info", "Playback.Start", "用户点击海报取消按钮，已中止本次播放启动。"); } catch { }
        return true;
    }

    internal static async Task FromPoster(object page, EmbyItem item, Func<CancellationToken, Task> play)
    {
        if (!CanStartFromPoster(page)) return;
        using var ticket = new CancellationTokenSource();
        var pending = new Pending(page, item, ticket.Token) { TicketSource = ticket };
        Launches.Add(page, pending);
        try
        {
            Refresh(page);
            await play(ticket.Token);
        }
        finally { if (!pending.WindowOpened) End(pending); }
    }

    // The host already owns the launch semaphore and linked cancellation here.
    public static async Task Prepare(object page, EmbyItem item, Func<EmbyItem, Task> prepare)
    {
        var source = Access.Get<CancellationTokenSource>(page, "_launchCancellation");
        var token = source.Token;
        if (!Launches.TryGetValue(page, out var pending))
        {
            if (Access.Call(page, "get_IsPlaybackActive") is true) { await prepare(item); return; }
            pending = new Pending(page, item, default);
            Launches.Add(page, pending);
        }

        var previous = Access.Get<object?>(page, "_playbackSession");
        pending.Source = source;
        pending.Playable = item;
        try
        {
            Refresh(page);
            pending.CheckCancellation();
            // Cache path validation is local I/O and can overlap the media route.
            pending.ShaderDirectory = Task.Run<string?>(() =>
            {
                if (token.IsCancellationRequested) return null;
                try { return CachePaths.Shaders; }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            });
            await prepare(item);
            if (!pending.WindowOpened) pending.CheckCancellation();
        }
        catch (Exception) when ((token.IsCancellationRequested || pending.CancelledByUser || pending.Ticket.IsCancellationRequested) && !pending.WindowOpened)
        {
            var player = Access.Get<object?>(page, "_playbackSession");
            if (player is not null && !ReferenceEquals(player, previous))
            {
                Access.Set(page, "_playbackSession", null);
                try
                {
                    // Network ISO can already have disposed the partial session.
                    if (!NativeDolby.IsClosing(player))
                        await (ValueTask)Access.Call(player, "DisposeAsync")!;
                }
                catch (Exception error)
                {
                    PlaybackTransport.Write("Warning", "Playback.Start", "取消时释放播放器未完成；" + error.GetType().Name);
                }
            }
            throw new OperationCanceledException(token);
        }
        finally { if (!pending.WindowOpened) End(pending); }
    }

    static void Refresh(object page)
    {
        if (page is not Microsoft.UI.Xaml.FrameworkElement element || element.DispatcherQueue.HasThreadAccess)
        {
            Paint();
            return;
        }
        element.DispatcherQueue.TryEnqueue(Paint);

        void Paint()
        {
            try
            {
                bool blocked = PosterBlocked(page);
                if (RestartButtons.TryGetValue(page, out var restartBtn)) restartBtn.IsEnabled = !blocked;
                if (SpotlightHooks.TryGetValue(page, out var hook)) hook(blocked);
                DesktopCardSurface.RefreshLaunch(page);
                Access.Call(page, "UpdateDetailPlaybackButtonState", false);
            }
            catch (Exception error)
            {
                PlaybackTransport.Write("Warning", "Playback.Start", "播放入口刷新未完成；" + error.GetType().Name);
            }
        }
    }

    static void End(Pending pending)
    {
        var page = pending.Page;
        if (!Launches.TryGetValue(page, out var current) || current != pending) return;
        Launches.Remove(page);
        PlaybackLaunchGuard.Release(page);
        if (pending.Player is { } player) Sessions.Remove(player);
        Refresh(page);
    }

    static bool Same(string? first, string? second) =>
        !string.IsNullOrEmpty(first) && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    internal static bool PosterWaiting(object page, EmbyItem item) =>
        Launches.TryGetValue(page, out var pending) && !pending.WindowOpened && pending.IsSameAccount
            && Same(pending.Item.Id, item.Id);

    internal static void CheckPosterAccount(object page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Launches.TryGetValue(page, out var pending) || pending.Ticket != token || !pending.IsSameAccount)
            throw new OperationCanceledException(token);
    }

    internal static bool PosterBlocked(object page) =>
        Launches.TryGetValue(page, out var pending) && pending.IsSameAccount;

    public static bool ShowWaitingButton(object page)
    {
        if (!Launches.TryGetValue(page, out var pending) || !pending.IsSameAccount) return false;
        var detail = Access.Get<EmbyItem?>(page, "_currentDetailItem");
        var playable = Access.Get<EmbyItem?>(page, "_detailPlayableItem");
        var item = pending.Player is { } player && pending.WindowOpened
            ? Access.Get<EmbyItem>(player, "_item") : pending.Playable ?? pending.Item;
        bool same = Same(item.Id, playable?.Id) || Same(item.Id, detail?.Id) ||
            Same(pending.Item.Id, detail?.Id) || detail is not null &&
            (detail.Type == "Series" && Same(item.SeriesId, detail.Id) ||
             detail.Type == "Season" && Same(item.SeasonId, detail.Id));
        Access.Get<Button>(page, "DetailPlayButton").IsEnabled = false;
        Access.Get<TextBlock>(page, "DetailPlayButtonText").Text = !same ? "正在播放其他影视"
            : pending.WindowOpened ? "正在播放影视" : "等待播放器弹出";
        if (RestartButtons.TryGetValue(page, out var restartBtn)) restartBtn.IsEnabled = false;
        return true;
    }

    public static void BeforePreparationDialog(object page)
    {
        if (Launches.TryGetValue(page, out var pending) && !pending.WindowOpened) End(pending);
    }

    public static void BindPlayer(object player, object page)
    {
        if (!Launches.TryGetValue(page, out var pending)) return;
        pending.CheckCancellation();
        pending.Player = player;
        Sessions.AddOrUpdate(player, pending);
    }

    internal static string ShaderDirectory(object player)
    {
        if (Sessions.TryGetValue(player, out var pending) && pending.IsSameAccount)
        {
            var prepared = Interlocked.Exchange(ref pending.ShaderDirectory, null);
            if (prepared?.GetAwaiter().GetResult() is { } path) return path;
        }
        return CachePaths.Shaders;
    }

    public static void BeforeWindowShow(object player)
    {
        if (Sessions.TryGetValue(player, out var pending)) pending.CheckCancellation();
    }

    public static void WindowShown(object player)
    {
        if (!Sessions.TryGetValue(player, out var pending)) return;
        pending.WindowOpened = true;
        pending.Shown = Stopwatch.GetTimestamp();
        long elapsed = (long)Stopwatch.GetElapsedTime(pending.Started, pending.Shown).TotalMilliseconds;
        PlaybackTransport.Write("Info","Playback.Timing",$"阶段=WindowShown，发起至弹窗={elapsed}ms。");
        Refresh(pending.Page);
    }

    internal static void FirstFrame(object player)
    {
        if (!Sessions.TryGetValue(player, out var pending) || pending.Shown == 0 ||
            Interlocked.Exchange(ref pending.LoggedFrame, 1) != 0) return;
        long shown = (long)Stopwatch.GetElapsedTime(pending.Shown).TotalMilliseconds;
        long total = (long)Stopwatch.GetElapsedTime(pending.Started).TotalMilliseconds;
        PlaybackTransport.Write("Info","Playback.Timing",$"阶段=FirstFrame，弹窗至出画={shown}ms，发起至出画={total}ms。");
    }

    internal static void PlayerClosed(object player)
    {
        if (Sessions.TryGetValue(player, out var pending) && ReferenceEquals(player, pending.Player))
            End(pending);
    }

    sealed class Pending(object page, EmbyItem item, CancellationToken ticket)
    {
        readonly object? account = Access.Get<object?>(page, "_session");
        internal object Page => page;
        internal EmbyItem Item => item;
        internal EmbyItem? Playable;
        internal CancellationToken Ticket => ticket;
        internal CancellationTokenSource? TicketSource;
        internal CancellationTokenSource? Source;
        internal object? Player;
        internal Task<string?>? ShaderDirectory;
        internal bool WindowOpened;
        internal bool CancelledByUser;
        internal readonly long Started = Stopwatch.GetTimestamp();
        internal long Shown;
        internal int LoggedFrame;
        internal bool IsSameAccount => ReferenceEquals(account, Access.Get<object?>(page, "_session"));

        internal void CheckCancellation()
        {
            if (CancelledByUser)
            {
                try { Source?.Cancel(); } catch (ObjectDisposedException) { }
                throw new OperationCanceledException(Ticket.CanBeCanceled ? Ticket : default);
            }
            if (Ticket.IsCancellationRequested)
            {
                try { Source?.Cancel(); } catch (ObjectDisposedException) { }
                Ticket.ThrowIfCancellationRequested();
            }
            if (Source is not { } source) return;
            if (!IsSameAccount) source.Cancel();
            source.Token.ThrowIfCancellationRequested();
        }
    }
}
