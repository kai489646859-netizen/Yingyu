using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Models;

namespace Yingyu.Update;

public static class PlaybackStartupFeedback
{
    sealed class Poll
    {
        internal int Generation;
        internal double? Position;
        internal bool Logged;
    }
    static readonly ConditionalWeakTable<object,Poll> Samples = new();

    public static void Reset(object session)
    {
        Samples.Remove(session);
        Samples.Add(session, new Poll { Generation = Access.Get<int>(session, "_mediaGeneration") });
    }

    public static void Notify(object session, MpvClientNotifyEventArgs args)
    {
        // Keep the session's own state and position listeners live if an
        // optional observer cannot handle a notification.
        try { PlaybackTransport.Notify(session, args); }
        catch (Exception error)
        {
            var state = Samples.GetValue(session, _ => new Poll());
            if (!state.Logged)
            {
                state.Logged = true;
                PlaybackTransport.Write("Warning", "Playback.Feedback", "辅助播放状态通知异常；" + error.GetType().Name);
            }
        }
    }

    public static void Position(object session, double position)
    {
        if (!double.IsFinite(position) || position < 0 ||
            !Samples.TryGetValue(session, out var state) ||
            state.Generation != Access.Get<int>(session, "_mediaGeneration") ||
            !Access.Get<bool>(session, "_currentFileLoaded") ||
            Access.Get<bool>(session, "_hasStartedPlayback") ||
            NativeDolby.IsClosing(session) ||
            Access.Get<MpvClient?>(session, "_mpvClient") is not { IsDisposed:false } client)
            return;

        if (PlaybackTransport.Get(client, "seeking") != "no" ||
            PlaybackTransport.Get(client, "paused-for-cache") != "no" ||
            PlaybackTransport.Get(client, "pause") != "no")
        {
            state.Position = null;
            return;
        }
        double? prior = state.Position;
        state.Position = position;
        if (prior is double previous && position > previous)
            Access.Call(session, "MarkPlaybackStarted");
    }

    static readonly AsyncLocal<object?> AutomaticRefreshOwner = new();

    public static async Task RefreshIfStillOpening(object session)
    {
        if (!StillOpening(session)) return;
        var previous = AutomaticRefreshOwner.Value;
        AutomaticRefreshOwner.Value = session;
        try { await (Task)Access.Call(session,"RefreshPlaybackRouteAsync")!; }
        finally { AutomaticRefreshOwner.Value = previous; }
    }

    public static bool MayCommitRefresh(object session) =>
        !ReferenceEquals(AutomaticRefreshOwner.Value, session) || StillOpening(session);

    public static void CompleteIfStillOpening(object session)
    {
        if (StillOpening(session)) Access.Call(session,"CompleteEpisodeSwitchReadinessAfterFailure");
    }

    public static bool DispatchIfStillOpening(DispatcherQueue dispatcher, DispatcherQueueHandler action, object session)
    {
        int generation = Access.Get<int>(session, "_mediaGeneration");
        return dispatcher.TryEnqueue(() =>
        {
            if (Access.Get<int>(session, "_mediaGeneration") == generation && StillOpening(session)) action();
        });
    }

    static bool StillOpening(object session) =>
        !NativeDolby.IsClosing(session) && !Access.Get<bool>(session,"_hasStartedPlayback");
}
