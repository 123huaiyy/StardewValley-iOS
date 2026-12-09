using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using Mono.Collections.Generic;

namespace SVMono.SmapiPatcher;

public static class MonoGameTickPatcher
{
    /// <summary>
    /// Replaces MonoGame's CPU-burning Sleep(1) + Thread.SpinWait(1) busy-wait loop inside
    /// Microsoft.Xna.Framework.Game::Tick() with a call to MobileTouchController.WaitForNextTick(...),
    /// and removes the redundant post-clamp Sleep(1) loop if present.
    /// Returns true if the SpinWait busy-wait loop was found and replaced.
    /// </summary>
    public static bool PatchGameTick(ModuleDefinition mgModule, TypeDefinition touchCtrlType)
    {
        TypeDefinition? gameType = mgModule.GetType("Microsoft.Xna.Framework.Game");
        MethodDefinition? tickMethod = gameType?.Methods.FirstOrDefault(
            m => m.Name == "Tick" && m.Parameters.Count == 0 && m.HasBody);
        if (gameType == null || tickMethod == null || tickMethod.Body.ExceptionHandlers.Count > 0)
            return false;

        FieldDefinition? accField = gameType.Fields.FirstOrDefault(f => f.Name == "_accumulatedElapsedTime");
        FieldDefinition? timerField = gameType.Fields.FirstOrDefault(f => f.Name == "_gameTimer");
        FieldDefinition? prevTicksField = gameType.Fields.FirstOrDefault(f => f.Name == "_previousTicks");
        MethodDefinition? getTargetElapsed = gameType.Methods.FirstOrDefault(
            m => m.Name == "get_TargetElapsedTime" && m.Parameters.Count == 0);
        MethodDefinition? waitMethod = touchCtrlType.Methods.FirstOrDefault(
            m => m.Name == "WaitForNextTick" && m.Parameters.Count == 4);
        if (accField == null || timerField == null || prevTicksField == null ||
            getTargetElapsed == null || waitMethod == null)
            return false;

        MethodReference waitRef = mgModule.ImportReference(waitMethod);
        tickMethod.Body.SimplifyMacros();
        ILProcessor il = tickMethod.Body.GetILProcessor();
        Collection<Instruction> ins = tickMethod.Body.Instructions;

        // 1. Locate Thread.SpinWait call inside the fixed-timestep wait section.
        int spinIdx = -1;
        for (int i = 0; i < ins.Count; i++)
        {
            if (IsThreadCall(ins[i], "SpinWait"))
            {
                spinIdx = i;
                break;
            }
        }
        if (spinIdx < 0)
        {
            tickMethod.Body.OptimizeMacros();
            return false;
        }

        // 2. Walk backwards from SpinWait to find the enclosing `if (IsFixedTimeStep)` Brfalse -> clampStart.
        int brfalseIdx = -1;
        for (int i = spinIdx - 1; i >= 1; i--)
        {
            if (ins[i].OpCode == OpCodes.Brfalse &&
                ins[i - 1].Operand is MethodReference mr &&
                mr.Name == "get_IsFixedTimeStep")
            {
                brfalseIdx = i;
                break;
            }
        }
        if (brfalseIdx < 0 || ins[brfalseIdx].Operand is not Instruction clampStart)
        {
            tickMethod.Body.OptimizeMacros();
            return false;
        }

        int clampIdx = ins.IndexOf(clampStart);
        if (clampIdx <= spinIdx || HasExternalBranchesInto(ins, brfalseIdx + 1, clampIdx))
        {
            tickMethod.Body.OptimizeMacros();
            return false;
        }

        for (int i = clampIdx - 1; i > brfalseIdx; i--)
            il.Remove(ins[i]);

        // Emit: MobileTouchController.WaitForNextTick(ref _accumulatedElapsedTime, TargetElapsedTime, _gameTimer, ref _previousTicks);
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldflda, accField));
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(clampStart, il.Create(OpCodes.Call, getTargetElapsed));
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldfld, timerField));
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(clampStart, il.Create(OpCodes.Ldflda, prevTicksField));
        il.InsertBefore(clampStart, il.Create(OpCodes.Call, waitRef));

        // 3. Remove MonoGame's redundant second Sleep(1) loop after _maxElapsedTime clamping if present.
        int postClampStart = ins.IndexOf(clampStart);
        int setElapsedIdx = ins.Count;
        for (int i = postClampStart; i < ins.Count; i++)
        {
            if (ins[i].Operand is MethodReference mr && mr.Name == "set_ElapsedGameTime")
            {
                setElapsedIdx = i;
                break;
            }
        }
        if (postClampStart >= 0 && setElapsedIdx > postClampStart)
        {
            int sleep2Idx = -1;
            for (int i = postClampStart; i < setElapsedIdx; i++)
            {
                if (IsThreadCall(ins[i], "Sleep"))
                {
                    sleep2Idx = i;
                    break;
                }
            }
            if (sleep2Idx > postClampStart)
            {
                int brfalse2Idx = -1;
                for (int i = sleep2Idx - 1; i > postClampStart; i--)
                {
                    if (ins[i].OpCode == OpCodes.Brfalse &&
                        ins[i - 1].Operand is MethodReference mr &&
                        mr.Name == "get_IsFixedTimeStep")
                    {
                        brfalse2Idx = i;
                        break;
                    }
                }
                int loopEndIdx = -1;
                for (int i = sleep2Idx + 1; i < setElapsedIdx; i++)
                {
                    if (ins[i].OpCode == OpCodes.Brtrue)
                        loopEndIdx = i;
                }
                if (brfalse2Idx >= 0 && loopEndIdx > brfalse2Idx &&
                    !HasExternalBranchesInto(ins, brfalse2Idx + 1, loopEndIdx + 1))
                {
                    for (int i = loopEndIdx; i > brfalse2Idx; i--)
                        il.Remove(ins[i]);
                }
            }
        }

        tickMethod.Body.OptimizeMacros();
        return true;
    }

    private static bool IsThreadCall(Instruction ins, string methodName)
    {
        if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
            return false;
        return ins.Operand is MethodReference mr &&
               mr.Name == methodName &&
               mr.DeclaringType.FullName == "System.Threading.Thread";
    }

    private static bool HasExternalBranchesInto(Collection<Instruction> ins, int startInclusive, int endExclusive)
    {
        for (int i = 0; i < ins.Count; i++)
        {
            if (i >= startInclusive && i < endExclusive)
                continue;
            object? op = ins[i].Operand;
            if (op is Instruction target)
            {
                int idx = ins.IndexOf(target);
                if (idx >= startInclusive && idx < endExclusive)
                    return true;
            }
            else if (op is Instruction[] targets)
            {
                foreach (Instruction t in targets)
                {
                    int idx = ins.IndexOf(t);
                    if (idx >= startInclusive && idx < endExclusive)
                        return true;
                }
            }
        }
        return false;
    }
}
