using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

internal static class PatchLaunchFeedback
{
    internal static void Run(string root)
    {
        var payload = Path.Combine(root,"payload");
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(payload);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        using var helper = AssemblyDefinition.ReadAssembly(Path.Combine(root,"candidate-helper","Yingyu.Update.dll"));
        using var app = AssemblyDefinition.ReadAssembly(Path.Combine(payload,"Yingyu.dll"),
            new ReaderParameters { ReadSymbols=true, InMemory=true, AssemblyResolver=resolver });
        ModuleDefinition module=app.MainModule;
        var hooks=helper.MainModule.GetType("Yingyu.Update.PlaybackLaunchFeedback");
        MethodReference Hook(string name) => module.ImportReference(hooks.Methods.Single(m=>m.Name==name));
        var page=module.GetType("EmbyDesktop.MainPage");
        var player=module.GetType("EmbyDesktop.Services.MpvPlaybackSession");

        // Extend admission while a poster is looking up its resume position. The existing gate,
        // cancellation source, error dialogs and finally block stay intact.
        var admission = page.Methods.Single(m => m.Name == "StartPlaybackSafelyAsync");
        admission.Body.SimplifyMacros();
        var repeated = admission.Body.Instructions.Single(i => i.Operand is MethodReference m &&
            m.DeclaringType.FullName == "Yingyu.Update.PlaybackLaunchGuard" && m.Name == "Repeated");
        InsertAt(admission, repeated, Instruction.Create(OpCodes.Ldarg, admission.Parameters[2]));
        repeated.Operand = Hook("Admit");

        var start=MoveNext(page,"StartPlaybackSafelyAsync");
        var busyCalls = start.Body.Instructions.Where(i => i.Operand is MethodReference m &&
            m.DeclaringType.FullName == page.FullName && m.Name == "SetPlaybackLaunchBusy").ToArray();
        if (busyCalls.Length != 2) throw new InvalidOperationException("Playback busy transitions changed.");
        for (int index = 0; index < busyCalls.Length; index++)
        {
            // The old busy state disabled the episode section and showed a separate cancel control.
            var busy = busyCalls[index];
            var value = busy.Previous;
            var owner = value.Previous;
            if (value.OpCode != OpCodes.Ldc_I4 || (int)value.Operand != 1 - index || owner.OpCode != OpCodes.Ldloc ||
                ((VariableDefinition)owner.Operand).VariableType.FullName != page.FullName)
                throw new InvalidOperationException("Playback busy instruction layout changed.");
            foreach (var instruction in new[] { owner, value, busy })
            {
                instruction.OpCode = OpCodes.Nop;
                instruction.Operand = null;
            }
        }
        var prepare=FindCall(start,page,"ShowPlaybackPreparationAsync");
        var call=Hook("Prepare");
        var delegateCtor=new MethodReference(".ctor",module.TypeSystem.Void,call.Parameters[2].ParameterType)
        {
            HasThis=true
        };
        delegateCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        delegateCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
        var original=(MethodReference)prepare.Operand;
        InsertAt(start,prepare,LoadOwner(start,page),Instruction.Create(OpCodes.Ldftn,original),
            Instruction.Create(OpCodes.Newobj,delegateCtor));
        prepare.Operand=call;

        var ordinary=MoveNext(page,"ShowPlaybackPreparationAsync");
        var originalAlert=FindCall(ordinary,page,"ShowErrorDialogAsync");
        InsertAt(ordinary,originalAlert,LoadOwner(ordinary,page),Instruction.Create(OpCodes.Call,Hook("BeforePreparationDialog")));
        var iso = MoveNext(page,"StartNetworkIsoPlaybackAsync");
        foreach (var entry in new[]{ ordinary, iso })
        {
            var open=FindCall(entry,player,"StartAsync");
            InsertAt(entry,open,Instruction.Create(OpCodes.Dup),LoadOwner(entry,page),
                Instruction.Create(OpCodes.Call,Hook("BindPlayer")));
        }

        var startup=MoveNext(player,"StartAsync");
        var show=startup.Body.Instructions.Single(i=>i.Operand is MethodReference m &&
            m.DeclaringType.FullName=="Richasy.MpvKernel.WinUI.MpvPlayerWindow" && m.Name=="Show");
        InsertAt(startup,show,LoadOwner(startup,player),Instruction.Create(OpCodes.Call,Hook("BeforeWindowShow")));
        var next=show.Next;
        var il=startup.Body.GetILProcessor();
        il.InsertBefore(next,LoadOwner(startup,player));
        il.InsertBefore(next,Instruction.Create(OpCodes.Call,Hook("WindowShown")));

        var button=page.Methods.Single(m=>m.Name=="UpdateDetailPlaybackButtonState" && m.Parameters.Count==1);
        button.Body.SimplifyMacros();
        var first=button.Body.Instructions[0];
        var buttonIL=button.Body.GetILProcessor();
        buttonIL.InsertBefore(first,Instruction.Create(OpCodes.Ldarg_0));
        buttonIL.InsertBefore(first,Instruction.Create(OpCodes.Call,Hook("ShowWaitingButton")));
        buttonIL.InsertBefore(first,Instruction.Create(OpCodes.Brfalse,first));
        buttonIL.InsertBefore(first,Instruction.Create(OpCodes.Ret));

        foreach (var method in new[]{ admission,start,ordinary,iso,startup,button })
            method.Body.OptimizeMacros();
        // Account changes still wait for the active launch, so the dialog must describe an available action.
        foreach (var name in new[] { "SignOutToAccountPickerAsync", "SwitchServerProfileAsync" })
        {
            var message = page.NestedTypes.Single(t => t.Name.StartsWith("<" + name + ">d__", StringComparison.Ordinal))
                .Methods.Single(m => m.Name == "MoveNext").Body.Instructions
                .Single(i => i.Operand is string value && value.StartsWith("请先关闭播放器或取消播放准备", StringComparison.Ordinal));
            message.Operand = "请等播放器弹出并关闭后，再切换账户。";
        }
        var output=Path.Combine(root,"candidate-host");
        Directory.CreateDirectory(output);
        app.Write(Path.Combine(output,"Yingyu.dll"),new WriterParameters{WriteSymbols=true});
    }

    static MethodDefinition MoveNext(TypeDefinition owner,string name)
    {
        var method=owner.NestedTypes.Single(t=>t.Name.StartsWith("<"+name+">d__",StringComparison.Ordinal))
            .Methods.Single(m=>m.Name=="MoveNext");
        method.Body.SimplifyMacros();
        return method;
    }

    static Instruction FindCall(MethodDefinition host,TypeDefinition owner,string name) =>
        host.Body.Instructions.Single(i=>i.OpCode.Code is Code.Call or Code.Callvirt &&
            i.Operand is MethodReference m && m.DeclaringType.FullName==owner.FullName && m.Name==name);

    static Instruction LoadOwner(MethodDefinition method,TypeDefinition owner) =>
        Instruction.Create(OpCodes.Ldloc,method.Body.Variables.Single(v=>v.VariableType.FullName==owner.FullName));

    static void InsertAt(MethodDefinition method, Instruction at, params Instruction[] instructions)
    {
        var first=instructions[0];
        foreach (var existing in method.Body.Instructions)
        {
            if (ReferenceEquals(existing.Operand,at)) existing.Operand=first;
            else if (existing.Operand is Instruction[] targets)
                for (int index=0;index<targets.Length;index++)
                    if (targets[index]==at) targets[index]=first;
        }
        foreach (var handler in method.Body.ExceptionHandlers)
        {
            if (handler.TryStart==at) handler.TryStart=first;
            if (handler.TryEnd==at) handler.TryEnd=first;
            if (handler.FilterStart==at) handler.FilterStart=first;
            if (handler.HandlerStart==at) handler.HandlerStart=first;
            if (handler.HandlerEnd==at) handler.HandlerEnd=first;
        }
        var il=method.Body.GetILProcessor();
        foreach (var instruction in instructions) il.InsertBefore(at,instruction);
    }
}
