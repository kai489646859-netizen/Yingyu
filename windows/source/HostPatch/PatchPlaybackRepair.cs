using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

internal static class PatchPlaybackRepair
{
    internal static void Run(string root)
    {
        var payload = Path.Combine(root, "payload");
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(payload);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        using var helper = AssemblyDefinition.ReadAssembly(Path.Combine(root, "candidate-helper", "Yingyu.Update.dll"));
        using var app = AssemblyDefinition.ReadAssembly(Path.Combine(payload, "Yingyu.dll"),
            new ReaderParameters { ReadSymbols = true, InMemory = true, AssemblyResolver = resolver });
        var module = app.MainModule;
        var player = module.GetType("EmbyDesktop.Services.MpvPlaybackSession");
        var page = module.GetType("EmbyDesktop.MainPage");
        var startup = helper.MainModule.GetType("Yingyu.Update.PlaybackStartupFeedback");
        MethodReference Hook(string name) => module.ImportReference(startup.Methods.Single(m => m.Name == name));

        var notify = player.Methods.Single(m => m.Name == "OnMpvDataNotify");
        notify.Body.SimplifyMacros();
        var diagnostics = notify.Body.Instructions.Single(i => Calls(i, "Yingyu.Update.PlaybackTransport", "Notify"));
        diagnostics.Operand = Hook("Notify");
        var position = notify.Body.Instructions.Single(i => Writes(i, "_position"));
        var positionValue = (VariableDefinition)position.Previous.Operand;
        if (positionValue.VariableType.MetadataType != MetadataType.Double)
            throw new InvalidOperationException("Unexpected position storage.");
        Insert(notify, position.Next, Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldloc, positionValue), Instruction.Create(OpCodes.Call, Hook("Position")));

        var play = MoveNext(player, "PlayCurrentItemAsync");
        var reset = play.Body.Instructions.Single(i => Calls(i, player.FullName, "StartFirstFrameTimeout"));
        Insert(play, reset.Previous, LoadOwner(play, player), Instruction.Create(OpCodes.Call, Hook("Reset")));

        // A timeout starts the existing recovery. A delayed native file-loaded,
        // restart or position event must still be able to settle that same load.
        var queue = player.Methods.Single(m => m.Name == "QueueStartupFailure");
        queue.Body.SimplifyMacros();
        var failure = MoveNext(player, "HandleStartupFailureAsync");
        KeepEvents(queue);
        KeepEvents(failure);

        var refresh = failure.Body.Instructions.Single(i => Calls(i, player.FullName, "RefreshPlaybackRouteAsync"));
        refresh.OpCode = OpCodes.Call;
        refresh.Operand = Hook("RefreshIfStillOpening");

        var route = MoveNext(player, "RefreshPlaybackRouteAsync");
        var commit = route.Body.Instructions.Single(i => Writes(i, "_playbackInfo") && i.Previous.OpCode == OpCodes.Ldloc).Previous.Previous;
        var skip = commit.Previous;
        if (skip.OpCode != OpCodes.Leave || !ReferenceEquals(commit, skip.Previous.Operand))
            throw new InvalidOperationException("Route commit guard changed.");
        var check = Instruction.Create(OpCodes.Ldloc, (VariableDefinition)commit.Operand);
        skip.Previous.Operand = check;
        Insert(route, commit, check, Instruction.Create(OpCodes.Call, Hook("MayCommitRefresh")),
            Instruction.Create(OpCodes.Brfalse, skip));

        var finishFailure = failure.Body.Instructions.Where(i =>
            Calls(i, player.FullName, "CompleteEpisodeSwitchReadinessAfterFailure")).ToArray();
        if (finishFailure.Length != 2) throw new InvalidOperationException("Startup failure completion changed.");
        foreach (var call in finishFailure)
        {
            call.OpCode = OpCodes.Call;
            call.Operand = Hook("CompleteIfStillOpening");
        }

        var deferred = failure.Body.Instructions.Where(i =>
            Calls(i, "Microsoft.UI.Dispatching.DispatcherQueue", "TryEnqueue")).ToArray();
        if (deferred.Length != 3) throw new InvalidOperationException("Startup feedback callbacks changed.");
        foreach (var call in deferred)
        {
            Insert(failure, call, LoadOwner(failure, player));
            call.OpCode = OpCodes.Call;
            call.Operand = Hook("DispatchIfStillOpening");
        }

        var prepare = MoveNext(page, "PreparePlaybackWithRetryAsync");
        var strm = prepare.Body.Instructions.Single(i => Calls(i,
            "EmbyDesktop.Core.Services.LocalStrmPlaybackPreparationPolicy", "TryCreate"));
        strm.Operand = module.ImportReference(helper.MainModule.GetType("Yingyu.Update.DesktopStrmStartup")
            .Methods.Single(m => m.Name == "Resolve"));

        foreach (var method in new[] { notify, play, queue, failure, route, prepare }) method.Body.OptimizeMacros();
        string output = Path.Combine(root, "candidate-host");
        Directory.CreateDirectory(output);
        app.Write(Path.Combine(output, "Yingyu.dll"), new WriterParameters { WriteSymbols = true });
    }

    static void KeepEvents(MethodDefinition method)
    {
        var disable = method.Body.Instructions.Single(i => Writes(i, "_acceptPlaybackEvents"));
        if (disable.Previous.OpCode != OpCodes.Ldc_I4 || !Equals(disable.Previous.Operand, 0) ||
            disable.Previous.Previous.OpCode.Code is not (Code.Ldarg or Code.Ldloc))
            throw new InvalidOperationException("Unexpected startup event-gate write.");
        foreach (var instruction in new[] { disable.Previous.Previous, disable.Previous, disable })
        {
            instruction.OpCode = OpCodes.Nop;
            instruction.Operand = null;
        }
    }

    static bool Calls(Instruction instruction, string type, string method) =>
        instruction.Operand is MethodReference reference && reference.DeclaringType.FullName == type && reference.Name == method;

    static bool Writes(Instruction instruction, string name) =>
        instruction.OpCode == OpCodes.Stfld && instruction.Operand is FieldReference field && field.Name == name;

    static MethodDefinition MoveNext(TypeDefinition owner, string name)
    {
        var method = owner.NestedTypes.Single(t => t.Name.StartsWith("<" + name + ">d__", StringComparison.Ordinal))
            .Methods.Single(m => m.Name == "MoveNext");
        method.Body.SimplifyMacros();
        return method;
    }

    static Instruction LoadOwner(MethodDefinition method, TypeDefinition owner) =>
        Instruction.Create(OpCodes.Ldloc, method.Body.Variables.Single(v => v.VariableType.FullName == owner.FullName));

    static void Insert(MethodDefinition method, Instruction at, params Instruction[] instructions)
    {
        var il = method.Body.GetILProcessor();
        foreach (var instruction in instructions) il.InsertBefore(at, instruction);
    }
}

