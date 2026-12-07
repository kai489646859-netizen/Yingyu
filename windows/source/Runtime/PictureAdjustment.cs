using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core;

namespace Yingyu.Update;

// The picture controls and output changes use this queue. Native requests are submitted
// on the session dispatcher; completion is read from the existing event pump.
// No synchronous MPV getter/setter or product worker is used here.
internal static class PictureAdjustment
{
    internal const double MaxBrightness = 100;
    internal const double MaxShadowPercent = 100;
    static readonly ConditionalWeakTable<MpvClient,State> States=new();
    static long next;
    sealed class Pending(MpvEventId kind)
    {
        internal readonly MpvEventId Kind=kind;
        internal readonly TaskCompletionSource<string?> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    sealed class State
    {
        internal readonly object Sync=new();
        internal readonly Dictionary<ulong,Pending> Pending=new();
        internal readonly SemaphoreSlim Writer = new(1,1);
        internal int Revision;
        internal int Generation = -1;
        internal double Brightness, Shadows;
        internal string Transfer = "";
        internal double? Peak;
        internal long LastRefresh;
        internal volatile bool Closed;
    }
    internal static Task Apply(object session,double brightness,double shadows) =>
        Apply(session,brightness,shadows,refresh:false);

    static async Task Apply(object session,double brightness,double shadows,bool refresh)
    {
        if(!double.IsFinite(brightness)||brightness is < 0 or > MaxBrightness
            ||!double.IsFinite(shadows)||shadows is < 0 or > MaxShadowPercent)throw new InvalidOperationException("画面明暗选项无效。");
        var client=Access.Get<MpvClient>(session,"_mpvClient");
        var dispatcher=Access.Get<DispatcherQueue>(session,"_dispatcher");
        int generation=Access.Get<int>(session,"_mediaGeneration");
        var state=States.GetValue(client,_=>new());int revision=Volatile.Read(ref state.Revision);
        bool Current()=>!state.Closed&&!client.IsDisposed&&revision==Volatile.Read(ref state.Revision)
            &&generation==Access.Get<int>(session,"_mediaGeneration")&&ReferenceEquals(client,Access.Get<MpvClient?>(session,"_mpvClient"))
            &&session.GetType().GetProperty("_isClosing",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(session) is not true;
        if(!Current())throw new InvalidOperationException("播放会话已变化，请重新打开菜单。");
        await state.Writer.WaitAsync().ConfigureAwait(false);
        long began=Environment.TickCount64;
        try
        {
            if(!Current())throw new InvalidOperationException("播放会话已变化，请重新打开菜单。");
            if (refresh)
            {
                if (state.Generation != generation) return;
                // A slider request may have finished while this refresh waited.
                // Reapply that confirmed pair to the new output.
                (brightness, shadows) = (state.Brightness, state.Shadows);
            }
            string before = await Read("options/glsl-shaders").ConfigureAwait(false);
            string cache = Path.Combine(CachePaths.Shaders,"picture-shadow");
            string desired = WithoutPictureShader(before);
            string transfer = "";
            double? peak = null;
            if (brightness > 0 || shadows > 0)
            {
                var properties = await ColorPropertyReader.Read(client,dispatcher,
                    ["video-target-params/gamma","video-target-params/max-luma","current-vo",
                     "options/target-trc","options/target-peak"],Current).ConfigureAwait(false);
                string Output(string key) => properties.TryGetValue(key,out var value) && value.Status >= 0
                    ? value.Value : "";
                transfer = OutputTransfer(Output("video-target-params/gamma"),
                    Output("current-vo"),Output("options/target-trc"));
                if (IsHdrTransfer(transfer))
                    peak = ReadPeak(Output("video-target-params/max-luma"))
                        ?? ReadPeak(Output("options/target-peak"));
                string path = await StoreShadow(cache,transfer,shadows,brightness,peak).ConfigureAwait(false);
                desired = JoinShaders(desired,path);
            }
            if (before != desired)
            {
                await Write(desired,"set-ack").ConfigureAwait(false);
                try
                {
                    if (await Read("options/glsl-shaders").ConfigureAwait(false) != desired)
                        throw new InvalidOperationException("播放器未确认画面明暗设置。");
                }
                catch
                {
                    if (Current()) await Write(before,"restore-ack").ConfigureAwait(false);
                    throw;
                }
                PlaybackFeatureLog.Write(session,"picture-write","readback-confirmed",brightness);
            }
            if (Current())
            {
                state.Generation = generation;
                state.Brightness = brightness;
                state.Shadows = shadows;
                state.Transfer = transfer;
                state.Peak = peak;
            }
        }
        finally{state.Writer.Release();PlaybackFeatureLog.Write(session,"picture-transaction","finished",Environment.TickCount64-began);}

        async Task<string> Read(string name)
            => (await Send(MpvEventId.GetPropertyReply,id=>MpvNative.GetPropertyAsync(client.Handle,id,name,MpvFormat.String),
                "read").ConfigureAwait(false)) ?? "";

        Task<string?> Write(string value,string phase)
            => Send(MpvEventId.CommandReply,id=>MpvNative.SetCommandAsync(client.Handle,id,
                ["set","file-local-options/glsl-shaders",value,null!]),phase);

        async Task<string?> Send(MpvEventId kind,Func<ulong,MpvError> submit,string phase)
        {
            var pending=new Pending(kind);ulong id=0x5959504900000000ul|((ulong)Interlocked.Increment(ref next)&uint.MaxValue);
            long started=Environment.TickCount64;
            if(!dispatcher.TryEnqueue(()=>{
                if(!Current()){pending.Completion.TrySetException(new InvalidOperationException("播放会话已变化，旧画面调整已停止。"));return;}
                lock(state.Sync)
                {
                    if(!Current()){pending.Completion.TrySetException(new InvalidOperationException("播放会话已变化，旧画面调整已停止。"));return;}
                    state.Pending.Add(id,pending);
                    try{var result=submit(id);if(result!=MpvError.Success){state.Pending.Remove(id);pending.Completion.TrySetException(new InvalidOperationException("播放器未接受画面明暗请求。"));}}
                    catch(Exception error){state.Pending.Remove(id);pending.Completion.TrySetException(error);}
                }
            }))throw new InvalidOperationException("播放器界面已退出，未发送画面设置。");
            try{return await pending.Completion.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);}
            catch(TimeoutException)
            {
                lock(state.Sync) state.Pending.Remove(id);
                throw new InvalidOperationException("画面调整未在等待时间内得到播放器确认。");
            }
            finally{PlaybackFeatureLog.Write(session,"picture-"+phase,"settled",Environment.TickCount64-started);}
        }
    }
    internal static string OutputTransfer(string reported,string renderer,string configured)
    {
        string transfer = reported.Trim().ToLowerInvariant();
        if (transfer is not ("" or "unknown" or "auto")) return transfer;
        if (renderer is "gpu" or "gpu-next")
        {
            transfer = configured.Trim().ToLowerInvariant();
            if (transfer is "srgb" or "pq" or "scrgb" or "hlg" or "bt.1886"
                or "gamma2.2" or "gamma2.4") return transfer;
        }
        throw new InvalidOperationException("当前画面输出的传递曲线未确认，暂时无法调整画面明暗。");
    }

    static bool IsHdrTransfer(string transfer) => transfer is "pq" or "smpte2084" or "scrgb";
    static double? ReadPeak(string value) => double.TryParse(value,NumberStyles.Float,
        CultureInfo.InvariantCulture,out var nits) && nits is >= 100 and <= 10000 ? nits : null;

    static bool IsPictureShader(string path) => path.StartsWith(
        Path.Combine(CachePaths.Shaders,"picture-shadow") + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase);

    static string WithoutPictureShader(string shaders) => string.Join(';', shaders.Split(';',
        StringSplitOptions.RemoveEmptyEntries).Where(path => !IsPictureShader(path)));

    internal static string PreserveShader(string shaders, string previous) => JoinShaders(shaders,
        string.Join(';',previous.Split(';',StringSplitOptions.RemoveEmptyEntries).Where(IsPictureShader)));

    static string JoinShaders(string first,string second)
        => first.Length == 0 ? second : second.Length == 0 ? first : first + ";" + second;

    internal static async Task WithStableOutput(MpvClient client, Action capture)
    {
        var state = States.GetValue(client, _ => new());
        if (!await state.Writer.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false))
            throw new TimeoutException("Picture adjustment is still running.");
        try { capture(); }
        finally { state.Writer.Release(); }
    }

    internal static bool IsApplying(MpvClient client) => States.TryGetValue(client,out var state)
        && state.Writer.CurrentCount == 0;

    internal static async Task RefreshOutput(object session,MpvClient client,string transfer,string luminance)
    {
        if (!States.TryGetValue(client,out var state) || transfer is "" or "unknown" or "auto" ||
            state.Generation != Access.Get<int>(session,"_mediaGeneration") ||
            state.Brightness == 0 && state.Shadows == 0 || IsApplying(client)) return;
        var peak = IsHdrTransfer(transfer) ? ReadPeak(luminance) : null;
        if (state.Transfer == transfer && state.Peak == peak) return;
        long now = Environment.TickCount64;
        if (now - state.LastRefresh < 2000) return;
        state.LastRefresh = now;
        try { await Apply(session,0,0,refresh:true); }
        catch (Exception e)
        {
            PlaybackTransport.Write("Warning","Playback.Color","显示输出改变，画面明暗暂未重新应用；"+e.GetType().Name);
        }
    }

    internal static string ShadowShader(string transfer,double shadows,double brightness=0,double? peak=null)
    {
        var (decode,encode,limit) = transfer switch
        {
            "bt.1886" or "gamma2.4" => ("pow(v,2.4)","pow(v,1.0/2.4)","0.18"),
            "gamma2.2" or "bt.709" => ("pow(v,2.2)","pow(v,1.0/2.2)","0.18"),
            "gamma1.8" => ("pow(v,1.8)","pow(v,1.0/1.8)","0.18"),
            "gamma2.0" => ("v*v","sqrt(v)","0.18"),
            "gamma2.6" => ("pow(v,2.6)","pow(v,1.0/2.6)","0.18"),
            "gamma2.8" => ("pow(v,2.8)","pow(v,1.0/2.8)","0.18"),
            "srgb" => ("v<=0.04045?v/12.92:pow((v+0.055)/1.055,2.4)",
                "v<=0.0031308?12.92*v:1.055*pow(v,1.0/2.4)-0.055","0.18"),
            "pq" or "smpte2084" => ("pow(max(pow(v,1.0/(2523.0/32.0))-3424.0/4096.0,0.0)/max(2413.0/128.0-2392.0/128.0*pow(v,1.0/(2523.0/32.0)),0.000001),1.0/(2610.0/16384.0))",
                "pow((3424.0/4096.0+2413.0/128.0*pow(v,2610.0/16384.0))/(1.0+2392.0/128.0*pow(v,2610.0/16384.0)),2523.0/32.0)","0.0064"),
            "hlg" or "arib-std-b67" => ("v<=0.5?v*v/3.0:(exp((v-0.55991073)/0.17883277)+0.28466892)/12.0",
                "v<=1.0/12.0?sqrt(3.0*v):0.17883277*log(12.0*v-0.28466892)+0.55991073","(1.0/12.0)"),
            "scrgb" => ("v","v","0.8"),
            _ => throw new InvalidOperationException("当前画面输出的传递曲线未确认，无法调整暗部。")
        };
        var gain = (shadows*.024).ToString("0.0000",CultureInfo.InvariantCulture);
        var overall = (brightness * .05).ToString("0.0000",CultureInfo.InvariantCulture);
        var white = (transfer switch
        {
            "pq" or "smpte2084" => (peak ?? 203) / 10000,
            "scrgb" => (peak ?? 203) / 80,
            _ => 1
        }).ToString("0.000000",CultureInfo.InvariantCulture);
        return $$"""
            //!HOOK OUTPUT
            //!BIND HOOKED
            //!DESC Yingyu live shadow enhancement
            float shadow_decode(float v) { return {{decode}}; }
            float shadow_encode(float v) { return {{encode}}; }
            vec4 hook() {
                vec4 original=HOOKED_tex(HOOKED_pos);
                float peak=max(original.r,max(original.g,original.b));
                if(original.a<0.999 || peak<=0.0{{(transfer == "scrgb" ? "" : " || min(original.r,min(original.g,original.b))<0.0")}})
                    return original;
                vec3 light=vec3(shadow_decode(original.r),shadow_decode(original.g),shadow_decode(original.b));
                float lightPeak=max(light.r,max(light.g,light.b));
                if(lightPeak>=max({{white}},{{limit}})) return original;
                float weight=max(0.0,1.0-lightPeak/{{limit}});
                float lift=1.0+{{gain}}*weight*weight;
                lightPeak*=lift;
                if(lightPeak<{{white}})
                    lift*=(1.0+{{overall}})/(1.0+{{overall}}*lightPeak/{{white}});
                light*=lift;
                return vec4(shadow_encode(light.r),shadow_encode(light.g),shadow_encode(light.b),original.a);
            }
            """;
    }

    static async Task<string> StoreShadow(string cache,string transfer,double shadows,double brightness,double? peak)
    {
        var body = ShadowShader(transfer,shadows,brightness,peak);
        Directory.CreateDirectory(cache);
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var path = Path.Combine(cache,id+".hook");
        if(!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary,body).ConfigureAwait(false);
                File.Move(temporary,path,true);
            }
            finally { if(File.Exists(temporary))File.Delete(temporary); }
        }
        return path;
    }

    internal static void Notify(MpvClient client,MpvEvent value)
    {
        if(!States.TryGetValue(client,out var state))return;
        if(value.EventId is MpvEventId.StartFile or MpvEventId.EndFile or MpvEventId.Shutdown or MpvEventId.QueueOverflow){Cancel(client,value.EventId==MpvEventId.Shutdown);return;}
        Pending? pending;
        lock(state.Sync){if(!state.Pending.TryGetValue(value.UserData,out pending)||pending.Kind!=value.EventId)return;state.Pending.Remove(value.UserData);}
        if(value.Error!=MpvError.Success){pending.Completion.TrySetException(new InvalidOperationException("画面明暗请求执行失败。"));return;}
        if(value.EventId==MpvEventId.GetPropertyReply)
        {
            // Copy before returning: MPV owns the memory until next wait_event.
            if(value.DataPtr==IntPtr.Zero){pending.Completion.TrySetException(new InvalidOperationException("画面明暗回读为空。"));return;}
            var property=value.GetData<MpvEventProperty>();
            if(property.Format!=MpvFormat.String||property.DataPtr==IntPtr.Zero)
            { pending.Completion.TrySetException(new InvalidOperationException("画面明暗回读类型无效。"));return; }
            var pointer=Marshal.ReadIntPtr(property.DataPtr);
            pending.Completion.TrySetResult(pointer==IntPtr.Zero?"":Marshal.PtrToStringUTF8(pointer));
        }
        else pending.Completion.TrySetResult(null);
    }
    internal static void Cancel(MpvClient client,bool close=true)
    {
        if(!States.TryGetValue(client,out var state))return;
        Pending[] pending;
        lock(state.Sync){if(close)state.Closed=true;Interlocked.Increment(ref state.Revision);pending=state.Pending.Values.ToArray();state.Pending.Clear();}
        foreach(var item in pending)item.Completion.TrySetException(new InvalidOperationException("播放会话已结束或变化，旧画面调整已停止。"));
    }
}
