// Build-time & local-packaging Mono.Cecil patcher for Stardew Valley 1.6.15 + SMAPI 4.5.2 on iOS.
// Usage:
//   SVMono.SmapiPatcher patch-smapi <StardewModdingAPI.dll> <SVMono.GameFixes.dll> <output.dll>
//   SVMono.SmapiPatcher patch-game  <pcGameDir> <SVMono.GameFixes.dll> <outDir>

using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using SVMono.SmapiPatcher;

if (args.Length == 4 && args[0] == "patch-smapi")
{
    return PatchSmapi(args[1], args[2], args[3]);
}
if (args.Length == 4 && args[0] == "patch-game")
{
    return PatchGame(args[1], args[2], args[3]);
}

Console.Error.WriteLine("Usage:");
Console.Error.WriteLine("  SVMono.SmapiPatcher patch-smapi <StardewModdingAPI.dll> <SVMono.GameFixes.dll> <output.dll>");
Console.Error.WriteLine("  SVMono.SmapiPatcher patch-game  <pcGameDir> <SVMono.GameFixes.dll> <outDir>");
return 2;

static int PatchSmapi(string smapiPath, string fixesPath, string outputPath)
{
    using var resolver = new TolerantResolver();
    AddDir(resolver, Path.GetDirectoryName(Path.GetFullPath(smapiPath)));
    AddDir(resolver, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(smapiPath))!, "smapi-internal"));
    AddDir(resolver, Path.GetDirectoryName(Path.GetFullPath(fixesPath)));

    using var smapi = AssemblyDefinition.ReadAssembly(smapiPath, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
    using var fixes = AssemblyDefinition.ReadAssembly(fixesPath, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
    ModuleDefinition mod = smapi.MainModule;

    TypeDefinition hooksType = fixes.MainModule.GetType("SVMono.GameFixes.SmapiRuntimeHooks")
        ?? throw new InvalidOperationException("SmapiRuntimeHooks not found");
    TypeDefinition desktopType = fixes.MainModule.GetType("SVMono.GameFixes.CompatDesktopStubs")
        ?? throw new InvalidOperationException("CompatDesktopStubs not found");

    // 1. Unify 0Harmony assembly reference to interpreter-patched 2.4.2.0
    foreach (AssemblyNameReference ar in mod.AssemblyReferences)
    {
        if (string.Equals(ar.Name, "0Harmony", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  0Harmony ref: {ar.Version} -> 2.4.2.0");
            ar.Version = new Version(2, 4, 2, 0);
        }
    }

    // 2. Replace ALL iOS-unsupported System.Console.* calls across StardewModdingAPI.dll
    //    (ReadLine / ReadKey / ForegroundColor / BackgroundColor / ResetColor / Title / WindowWidth / Clear / Beep)
    MethodReference noopTitle = mod.ImportReference(RequireMethod(desktopType, "NoOpSetConsoleTitle", 1));
    MethodReference safeWidth = mod.ImportReference(RequireMethod(desktopType, "SafeGetConsoleWindowWidth", 0));
    MethodReference safeHeight = mod.ImportReference(RequireMethod(desktopType, "SafeGetConsoleWindowHeight", 0));
    MethodReference safeReadLine = mod.ImportReference(RequireMethod(desktopType, "SafeReadLine", 0));
    MethodReference safeReadKey0 = mod.ImportReference(RequireMethod(desktopType, "SafeReadKey0", 0));
    MethodReference safeReadKey1 = mod.ImportReference(RequireMethod(desktopType, "SafeReadKey", 1));
    MethodReference safeGetColor = mod.ImportReference(RequireMethod(desktopType, "SafeGetConsoleColor", 0));
    MethodReference noopSetColor = mod.ImportReference(RequireMethod(desktopType, "NoOpSetConsoleColor", 1));
    MethodReference noopResetColor = mod.ImportReference(RequireMethod(desktopType, "NoOpResetConsoleColor", 0));
    MethodReference noopBool = mod.ImportReference(RequireMethod(desktopType, "NoOpBool", 1));
    int consoleEdits = 0;

    foreach (TypeDefinition t in AllTypes(mod))
    {
        foreach (MethodDefinition m in t.Methods)
        {
            if (!m.HasBody) continue;
            bool touched = false;
            var instrs = m.Body.Instructions;
            for (int i = 0; i < instrs.Count; i++)
            {
                Instruction ins = instrs[i];
                if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr)
                    continue;
                if (mr.DeclaringType?.FullName != "System.Console")
                    continue;

                MethodReference? target = mr.Name switch
                {
                    "set_Title" when mr.Parameters.Count == 1 => noopTitle,
                    "get_WindowWidth" or "get_BufferWidth" when mr.Parameters.Count == 0 => safeWidth,
                    "get_WindowHeight" or "get_BufferHeight" when mr.Parameters.Count == 0 => safeHeight,
                    "ReadLine" when mr.Parameters.Count == 0 => safeReadLine,
                    "ReadKey" when mr.Parameters.Count == 0 => safeReadKey0,
                    "ReadKey" when mr.Parameters.Count == 1 => safeReadKey1,
                    "get_ForegroundColor" or "get_BackgroundColor" when mr.Parameters.Count == 0 => safeGetColor,
                    "set_ForegroundColor" or "set_BackgroundColor" when mr.Parameters.Count == 1 => noopSetColor,
                    "ResetColor" or "Clear" or "Beep" when mr.Parameters.Count == 0 => noopResetColor,
                    "set_CursorVisible" when mr.Parameters.Count == 1 => noopBool,
                    _ => null,
                };
                if (target != null)
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = target;
                    consoleEdits++;
                    touched = true;
                }
            }
            if (touched) m.Body.OptimizeMacros();
        }
    }
    Console.WriteLine($"  Console iOS guards: {consoleEdits} call sites");

    // 3. Bypass Program.AssertDepsJson, Program.PressAnyKeyToExit, and LogManager.RunConsoleInputLoop / PressAnyKeyToExit
    TypeDefinition? progType = mod.GetType("StardewModdingAPI.Program");
    if (progType != null)
    {
        foreach (string methodName in new[] { "AssertDepsJson", "PressAnyKeyToExit" })
        {
            foreach (MethodDefinition m in progType.Methods.Where(x => x.Name == methodName && x.HasBody))
            {
                MakeVoidNoOp(m);
                Console.WriteLine($"  Neutralized StardewModdingAPI.Program::{methodName}({m.Parameters.Count})");
            }
        }
    }
    TypeDefinition? logMgrType = mod.GetType("StardewModdingAPI.Framework.Logging.LogManager");
    if (logMgrType != null)
    {
        foreach (string methodName in new[] { "RunConsoleInputLoop", "PressAnyKeyToExit" })
        {
            foreach (MethodDefinition m in logMgrType.Methods.Where(x => x.Name == methodName && x.HasBody))
            {
                MakeVoidNoOp(m);
                Console.WriteLine($"  Neutralized LogManager::{methodName}({m.Parameters.Count})");
            }
        }
    }

    // 4. Redirect Constants.DataPath to Documents/StardewValley in Constants..cctor
    TypeDefinition? constType = mod.GetType("StardewModdingAPI.Constants");
    MethodDefinition? constCctor = constType?.Methods.FirstOrDefault(m => m.Name == ".cctor");
    if (constCctor != null && constCctor.HasBody)
    {
        MethodReference getDocs = mod.ImportReference(RequireMethod(fixes.MainModule.GetType("SVMono.GameFixes.ModControlStore")!, "get_DocumentsDir", 0));
        int pathEdits = 0;
        foreach (Instruction ins in constCctor.Body.Instructions)
        {
            if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr
                && mr.DeclaringType?.FullName == "System.Environment"
                && mr.Name == "GetFolderPath" && mr.Parameters.Count == 1)
            {
                // Pop the SpecialFolder enum argument and replace with DocumentsDir.
                ILProcessor il = constCctor.Body.GetILProcessor();
                il.InsertBefore(ins, il.Create(OpCodes.Pop));
                ins.Operand = getDocs;
                pathEdits++;
                break;
            }
        }
        Console.WriteLine($"  Redirected Constants.DataPath ({pathEdits} site)");
    }

    // 4b. Force Constants.GetContentFolderPath() -> Path.Combine(EarlyConstants.GamePath, "Content")
    //     On macOS/Darwin, upstream SMAPI looks for ../../Resources/Content instead of GamePath/Content!
    MethodDefinition? getContentFolder = constType?.Methods.FirstOrDefault(m => m.Name == "GetContentFolderPath" && m.Parameters.Count == 0);
    TypeDefinition? earlyConstType = mod.GetType("StardewModdingAPI.EarlyConstants");
    MethodDefinition? getGamePath = earlyConstType?.Methods.FirstOrDefault(m => m.Name == "get_GamePath");
    if (getContentFolder != null && getContentFolder.HasBody && getGamePath != null)
    {
        MethodReference pathCombine2 = mod.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) })!);
        var body = getContentFolder.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        body.InitLocals = false;
        ILProcessor il = body.GetILProcessor();
        il.Emit(OpCodes.Call, getGamePath);
        il.Emit(OpCodes.Ldstr, "Content");
        il.Emit(OpCodes.Call, pathCombine2);
        il.Emit(OpCodes.Ret);
        Console.WriteLine("  Redirected Constants.GetContentFolderPath -> GamePath/Content");
    }

    // 5. Intercept AssemblyLoader.Load -> SmapiRuntimeHooks.LoadModAssemblyFromBytes2 & LoadModAssemblyFromFile
    TypeDefinition loaderType = mod.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyLoader")
        ?? throw new InvalidOperationException("AssemblyLoader not found in StardewModdingAPI.dll");
    MethodDefinition loadMethod = loaderType.Methods.FirstOrDefault(m => m.Name == "Load" && m.Parameters.Count == 3)
        ?? throw new InvalidOperationException("AssemblyLoader.Load(3) not found");

    MethodReference loadBytesRef = mod.ImportReference(RequireMethod(hooksType, "LoadModAssemblyFromBytes2", 2));
    MethodReference loadFileRef = mod.ImportReference(RequireMethod(hooksType, "LoadModAssemblyFromFile", 1));
    int loadHooks = 0;
    foreach (Instruction ins in loadMethod.Body.Instructions)
    {
        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr && mr.DeclaringType?.FullName == "System.Reflection.Assembly")
        {
            if (mr.Name == "Load" && mr.Parameters.Count == 2
                && mr.Parameters[0].ParameterType.FullName == "System.Byte[]"
                && mr.Parameters[1].ParameterType.FullName == "System.Byte[]")
            {
                ins.Operand = loadBytesRef;
                loadHooks++;
            }
            else if (mr.Name == "UnsafeLoadFrom" && mr.Parameters.Count == 1
                && mr.Parameters[0].ParameterType.FullName == "System.String")
            {
                ins.Operand = loadFileRef;
                loadHooks++;
            }
        }
    }
    if (loadHooks < 2)
        throw new InvalidOperationException($"Expected >=2 AssemblyLoader hooks, found {loadHooks}");
    Console.WriteLine($"  Hooked AssemblyLoader.Load ({loadHooks} load sites -> AutoCompat + .svcompat_cache)");

    // 6. Hook SCore.TryLoadMod entry + all returns (Crash Sentinel + ModControlStore skip + CompatReport)
    TypeDefinition scoreType = mod.GetType("StardewModdingAPI.Framework.SCore")
        ?? throw new InvalidOperationException("SCore not found in StardewModdingAPI.dll");
    MethodDefinition tryLoadMod = scoreType.Methods.FirstOrDefault(m => m.Name == "TryLoadMod")
        ?? throw new InvalidOperationException("SCore.TryLoadMod not found");

    MethodReference onEnter = mod.ImportReference(RequireMethod(hooksType, "OnTryLoadModEnter", 1));
    MethodReference onExit = mod.ImportReference(RequireMethod(hooksType, "OnTryLoadModExit", 2));
    HookTryLoadMod(tryLoadMod, onEnter, onExit);
    Console.WriteLine("  Hooked SCore.TryLoadMod (Crash Sentinel + ModControlStore + CompatReport)");

    // 6b. Hook SCore.InitializeBeforeFirstAssetLoaded & SCore.LoadMods for live progress bar (5% -> 58%)
    MethodDefinition? initBeforeFirst = scoreType.Methods.FirstOrDefault(m => m.Name == "InitializeBeforeFirstAssetLoaded" && m.HasBody);
    if (initBeforeFirst != null)
    {
        HookInitializeProgress(mod, initBeforeFirst, hooksType);
        Console.WriteLine("  Hooked SCore.InitializeBeforeFirstAssetLoaded (manifest scan progress)");
    }

    MethodDefinition? loadMods = scoreType.Methods.FirstOrDefault(m => m.Name == "LoadMods" && m.Parameters.Count == 4 && m.HasBody);
    if (loadMods != null)
    {
        HookLoadModsProgress(mod, loadMods, hooksType);
        Console.WriteLine("  Hooked SCore.LoadMods (live mod/Entry/ready progress bar)");
    }

    // 6c. Hook SCore.OnLoadStageChanged & SCore.OnNewDayAfterFade so New Game, Save Load, and Overnight transitions
    //     display a live progress HUD instead of a silent multi-minute black screen.
    MethodDefinition? onLoadStage = scoreType.Methods.FirstOrDefault(m => m.Name == "OnLoadStageChanged" && m.Parameters.Count == 1 && m.HasBody);
    if (onLoadStage != null)
    {
        MethodReference hookStage = mod.ImportReference(RequireMethod(hooksType, "OnLoadStageChanged", 1));
        onLoadStage.Body.SimplifyMacros();
        ILProcessor il = onLoadStage.Body.GetILProcessor();
        Instruction first = onLoadStage.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Call, hookStage));
        onLoadStage.Body.OptimizeMacros();
        Console.WriteLine("  Hooked SCore.OnLoadStageChanged (in-game load/save transition banner)");
    }

    MethodDefinition? onNewDay = scoreType.Methods.FirstOrDefault(m => m.Name == "OnNewDayAfterFade" && m.Parameters.Count == 0 && m.HasBody);
    if (onNewDay != null)
    {
        MethodReference hookDay = mod.ImportReference(RequireMethod(hooksType, "OnNewDayTransition", 0));
        onNewDay.Body.SimplifyMacros();
        ILProcessor il = onNewDay.Body.GetILProcessor();
        il.InsertBefore(onNewDay.Body.Instructions[0], il.Create(OpCodes.Call, hookDay));
        onNewDay.Body.OptimizeMacros();
        Console.WriteLine("  Hooked SCore.OnNewDayAfterFade (overnight transition banner)");
    }

    // 6d. Hook Monitor.LogImpl to rate-limit per-frame identical mod error storms (e.g. 15 NRE/sec during cutscenes)
    //     without losing unique errors or stack traces.
    TypeDefinition? monitorType = mod.GetType("StardewModdingAPI.Framework.Monitor");
    MethodDefinition? logImpl = monitorType?.Methods.FirstOrDefault(m => m.Name == "LogImpl" && m.Parameters.Count == 3 && m.HasBody);
    if (logImpl != null)
    {
        MethodReference allowLog = mod.ImportReference(RequireMethod(hooksType, "ShouldAllowSmapiLog", 3));
        logImpl.Body.SimplifyMacros();
        ILProcessor il = logImpl.Body.GetILProcessor();
        Instruction first = logImpl.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_3));
        il.InsertBefore(first, il.Create(OpCodes.Call, allowLog));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
        logImpl.Body.OptimizeMacros();
        Console.WriteLine("  Hooked Monitor.LogImpl (duplicate-log storm throttle)");
    }

    // 7. Replace BaseContentManager.RawLoad<T>'s GetFunctionPointer + Activator.CreateInstance(Func<string,T>)
    //    hack with a direct non-virtual CIL `call ContentManager::Load<T>(string)`.
    //    On Mono 9 Interpreter (MONO_AOT_MODE_INTERP), MethodHandle.GetFunctionPointer() returns a native AOT
    //    pointer rather than an InterpMethod*, causing ves_icall_mono_delegate_ctor_interp to SIGSEGV.
    TypeDefinition? baseCmType = mod.GetType("StardewModdingAPI.Framework.ContentManagers.BaseContentManager");
    MethodDefinition? rawLoad = baseCmType?.Methods.FirstOrDefault(m => m.Name == "RawLoad" && m.HasGenericParameters && m.Parameters.Count == 2);
    if (rawLoad == null || !rawLoad.HasBody)
        throw new InvalidOperationException("BaseContentManager.RawLoad<T>(IAssetName, bool) not found");
    PatchBaseContentManagerRawLoad(mod, rawLoad, hooksType);
    Console.WriteLine("  Patched BaseContentManager.RawLoad<T> (direct CIL call ContentManager::Load<T> + startup asset progress)");

    // 8. Force SConfig.UseCaseInsensitivePaths -> true on iOS APFS!
    //    macOS APFS is usually case-insensitive so SMAPI disables CaseInsensitiveFileLookup for Platform.Mac,
    //    but iOS APFS is strictly case-sensitive — forcing true fixes hundreds of Windows ContentPatcher FromFile errors!
    TypeDefinition? sconfigType = mod.GetType("StardewModdingAPI.Framework.Models.SConfig");
    MethodDefinition? getCaseInsensitive = sconfigType?.Methods.FirstOrDefault(m => m.Name == "get_UseCaseInsensitivePaths" && m.Parameters.Count == 0);
    if (getCaseInsensitive != null && getCaseInsensitive.HasBody)
    {
        var b = getCaseInsensitive.Body;
        b.Instructions.Clear();
        b.ExceptionHandlers.Clear();
        b.Variables.Clear();
        b.InitLocals = false;
        ILProcessor il = b.GetILProcessor();
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        Console.WriteLine("  Forced SConfig.UseCaseInsensitivePaths = true (iOS APFS case-insensitive mod asset lookup)");
    }

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
    resolver.SynthesizeMissing(mod);
    smapi.Write(outputPath);
    Console.WriteLine($"Successfully wrote patched SMAPI -> {outputPath}");
    return 0;
}

static void HookTryLoadMod(MethodDefinition method, MethodReference onEnter, MethodReference onExit)
{
    var body = method.Body;
    body.SimplifyMacros();
    ILProcessor il = body.GetILProcessor();

    // Entry: SmapiRuntimeHooks.OnTryLoadModEnter(mod)
    Instruction first = body.Instructions[0];
    il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
    il.InsertBefore(first, il.Create(OpCodes.Call, onEnter));

    // Exit: rewrite every `ret` into storing bool result, calling OnTryLoadModExit(mod, res), returning res.
    var retLocal = new VariableDefinition(method.ReturnType);
    body.Variables.Add(retLocal);
    var rets = body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
    foreach (Instruction ret in rets)
    {
        // Keep `ret` instruction object as first op of epilogue so branches targeting it still land cleanly!
        ret.OpCode = OpCodes.Stloc;
        ret.Operand = retLocal;
        Instruction ldArg = il.Create(OpCodes.Ldarg_1);
        Instruction ldRes1 = il.Create(OpCodes.Ldloc, retLocal);
        Instruction callExit = il.Create(OpCodes.Call, onExit);
        Instruction ldRes2 = il.Create(OpCodes.Ldloc, retLocal);
        Instruction realRet = il.Create(OpCodes.Ret);

        il.InsertAfter(ret, ldArg);
        il.InsertAfter(ldArg, ldRes1);
        il.InsertAfter(ldRes1, callExit);
        il.InsertAfter(callExit, ldRes2);
        il.InsertAfter(ldRes2, realRet);
    }

    body.OptimizeMacros();
}

static void HookInitializeProgress(ModuleDefinition mod, MethodDefinition initMethod, TypeDefinition hooksType)
{
    var body = initMethod.Body;
    body.SimplifyMacros();
    ILProcessor il = body.GetILProcessor();

    MethodReference onScanStart = mod.ImportReference(RequireMethod(hooksType, "OnMetadataScanStart", 0));
    MethodReference onReadDone = mod.ImportReference(RequireMethod(hooksType, "OnMetadataReadDone", 0));

    var instrs = body.Instructions.ToList();
    for (int i = 0; i < instrs.Count; i++)
    {
        if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand as string == "Loading mod metadata...")
        {
            for (int j = i + 1; j < Math.Min(instrs.Count, i + 5); j++)
            {
                if (instrs[j].OpCode == OpCodes.Callvirt && instrs[j].Operand is MethodReference logMr && logMr.Name == "Log")
                {
                    il.InsertAfter(instrs[j], il.Create(OpCodes.Call, onScanStart));
                    break;
                }
            }
        }
        else if (instrs[i].OpCode == OpCodes.Callvirt && instrs[i].Operand is MethodReference mr
            && mr.Name == "ValidateManifests" && mr.DeclaringType?.Name == "ModResolver")
        {
            il.InsertAfter(instrs[i], il.Create(OpCodes.Call, onReadDone));
            break;
        }
    }

    body.OptimizeMacros();
}

static void HookLoadModsProgress(ModuleDefinition mod, MethodDefinition loadMods, TypeDefinition hooksType)
{
    var body = loadMods.Body;
    body.SimplifyMacros();
    ILProcessor il = body.GetILProcessor();

    MethodReference onBegin = mod.ImportReference(RequireMethod(hooksType, "OnLoadModsBegin", 1));
    MethodReference onEntriesBegin = mod.ImportReference(RequireMethod(hooksType, "OnModEntriesBegin", 1));
    MethodReference onEntryStart = mod.ImportReference(RequireMethod(hooksType, "OnModEntryStart", 1));
    MethodReference onReady = mod.ImportReference(RequireMethod(hooksType, "OnModsLoadedReady", 0));

    // 1. Entry: OnLoadModsBegin(mods.Length)
    Instruction first = body.Instructions[0];
    il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
    il.InsertBefore(first, il.Create(OpCodes.Ldlen));
    il.InsertBefore(first, il.Create(OpCodes.Conv_I4));
    il.InsertBefore(first, il.Create(OpCodes.Call, onBegin));

    // 2. "Launching mods..." -> find following stloc storing code-mod IModMetadata[] array -> OnModEntriesBegin(arr.Length)
    var instrs = body.Instructions.ToList();
    for (int i = 0; i < instrs.Count; i++)
    {
        if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand as string == "Launching mods...")
        {
            for (int j = i + 1; j < Math.Min(instrs.Count, i + 10); j++)
            {
                if (instrs[j].OpCode == OpCodes.Stloc && instrs[j].Operand is VariableDefinition arrVar
                    && arrVar.VariableType.IsArray)
                {
                    Instruction anchor = instrs[j];
                    Instruction i1 = il.Create(OpCodes.Ldloc, arrVar);
                    Instruction i2 = il.Create(OpCodes.Ldlen);
                    Instruction i3 = il.Create(OpCodes.Conv_I4);
                    Instruction i4 = il.Create(OpCodes.Call, onEntriesBegin);
                    il.InsertAfter(anchor, i1);
                    il.InsertAfter(i1, i2);
                    il.InsertAfter(i2, i3);
                    il.InsertAfter(i3, i4);
                    break;
                }
            }
        }
        else if (instrs[i].OpCode == OpCodes.Callvirt && instrs[i].Operand is MethodReference mr
            && mr.Name == "Entry" && mr.DeclaringType?.FullName == "StardewModdingAPI.IMod")
        {
            // Find the Stack<IModMetadata>::Push(metaVar) right above IMod::Entry and insert OnModEntryStart(metaVar) right after Push.
            for (int j = i - 1; j >= Math.Max(0, i - 10); j--)
            {
                if (instrs[j].OpCode == OpCodes.Callvirt && instrs[j].Operand is MethodReference pushMr && pushMr.Name == "Push"
                    && j > 0 && instrs[j - 1].OpCode == OpCodes.Ldloc && instrs[j - 1].Operand is VariableDefinition metaVar)
                {
                    Instruction pushCall = instrs[j];
                    Instruction l1 = il.Create(OpCodes.Ldloc, metaVar);
                    Instruction l2 = il.Create(OpCodes.Call, onEntryStart);
                    il.InsertAfter(pushCall, l1);
                    il.InsertAfter(l1, l2);
                    break;
                }
            }
        }
        else if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand as string == "Mods loaded and ready!")
        {
            for (int j = i + 1; j < Math.Min(instrs.Count, i + 5); j++)
            {
                if (instrs[j].OpCode == OpCodes.Callvirt && instrs[j].Operand is MethodReference logMr && logMr.Name == "Log")
                {
                    il.InsertAfter(instrs[j], il.Create(OpCodes.Call, onReady));
                    break;
                }
            }
        }
    }

    body.OptimizeMacros();
}

static void PatchBaseContentManagerRawLoad(ModuleDefinition mod, MethodDefinition rawLoad, TypeDefinition hooksType)
{
    var body = rawLoad.Body;
    body.SimplifyMacros();

    // Find the existing `call ContentManager::ReadAsset<T>(...)` and `IAssetName::get_Name()` references
    // already present in RawLoad so we preserve exact assembly/scope references.
    GenericInstanceMethod? readAssetGim = body.Instructions
        .Select(i => i.Operand as GenericInstanceMethod)
        .FirstOrDefault(g => g != null && g.ElementMethod.Name == "ReadAsset");
    if (readAssetGim == null)
        throw new InvalidOperationException("ContentManager::ReadAsset<T> reference not found in RawLoad");

    MethodReference? getNameRef = body.Instructions
        .Select(i => i.Operand as MethodReference)
        .FirstOrDefault(r => r != null && r.Name == "get_Name" && r.DeclaringType?.FullName == "StardewModdingAPI.IAssetName");
    if (getNameRef == null)
        throw new InvalidOperationException("IAssetName::get_Name reference not found in RawLoad");

    // Locate the `useCache == false` branch target (`brfalse <target>` at the very start of RawLoad).
    Instruction? brFalse = body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S);
    if (brFalse?.Operand is not Instruction fallbackStart)
        throw new InvalidOperationException("useCache branch not found in BaseContentManager.RawLoad");

    // Preserve the entire `useCache == false` tail instructions (ReadAsset<T> path).
    int fallbackIdx = body.Instructions.IndexOf(fallbackStart);
    var fallbackTail = body.Instructions.Skip(fallbackIdx).ToList();

    // Build direct non-virtual reference to `!!0 Microsoft.Xna.Framework.Content.ContentManager::Load<T>(string)`.
    TypeReference contentManagerType = readAssetGim.ElementMethod.DeclaringType;
    var loadDef = new MethodReference("Load", mod.TypeSystem.Void, contentManagerType)
    {
        HasThis = true,
        ExplicitThis = false,
        CallingConvention = MethodCallingConvention.Generic,
    };
    var gp = new GenericParameter("T", loadDef);
    loadDef.GenericParameters.Add(gp);
    loadDef.ReturnType = gp;
    loadDef.Parameters.Add(new ParameterDefinition("assetName", ParameterAttributes.None, mod.TypeSystem.String));

    var loadGim = new GenericInstanceMethod(loadDef);
    loadGim.GenericArguments.Add(rawLoad.GenericParameters[0]);

    FieldReference trackLoadsField = mod.ImportReference(hooksType.Fields.First(f => f.Name == "TrackAssetLoads"));
    MethodReference onAssetLoaded = mod.ImportReference(RequireMethod(hooksType, "OnStartupAssetLoaded", 1));

    body.Instructions.Clear();
    body.ExceptionHandlers.Clear();
    body.Variables.Clear();
    body.InitLocals = false;

    ILProcessor il = body.GetILProcessor();
    Instruction afterProgress = il.Create(OpCodes.Ldarg_2);
    il.Append(il.Create(OpCodes.Ldsfld, trackLoadsField));
    il.Append(il.Create(OpCodes.Brfalse, afterProgress));
    il.Append(il.Create(OpCodes.Ldarg_1));
    il.Append(il.Create(OpCodes.Callvirt, getNameRef));
    il.Append(il.Create(OpCodes.Call, onAssetLoaded));
    il.Append(afterProgress);
    il.Append(il.Create(OpCodes.Brfalse, fallbackTail[0]));
    il.Append(il.Create(OpCodes.Ldarg_0));
    il.Append(il.Create(OpCodes.Ldarg_1));
    il.Append(il.Create(OpCodes.Callvirt, getNameRef));
    il.Append(il.Create(OpCodes.Call, loadGim));
    il.Append(il.Create(OpCodes.Ret));
    foreach (Instruction ins in fallbackTail)
        il.Append(ins);

    body.OptimizeMacros();
}

static int PatchGame(string pcGameDir, string fixesPath, string outDir)
{
    Directory.CreateDirectory(outDir);
    using var resolver = new TolerantResolver();
    AddDir(resolver, pcGameDir);
    AddDir(resolver, Path.GetDirectoryName(Path.GetFullPath(fixesPath)));

    using var fixes = AssemblyDefinition.ReadAssembly(fixesPath, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

    // 1. Patch MonoGame.Framework.dll: RenderApi.ES + safe SetIcon/SetPosition
    string mgSrc = Path.Combine(pcGameDir, "MonoGame.Framework.dll");
    string mgDst = Path.Combine(outDir, "MonoGame.Framework.dll");
    using (var mg = AssemblyDefinition.ReadAssembly(mgSrc, new ReaderParameters { AssemblyResolver = resolver, InMemory = true }))
    {
        TypeDefinition glType = mg.MainModule.GetType("MonoGame.OpenGL.GL")
            ?? throw new InvalidOperationException("MonoGame.OpenGL.GL not found");
        MethodDefinition loadPlat = glType.Methods.First(m => m.Name == "LoadPlatformEntryPoints");
        int esPatched = 0;
        foreach (Instruction ins in loadPlat.Body.Instructions)
        {
            if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int val && val == 12450)
            {
                ins.Operand = 12448; // RenderApi.ES
                esPatched++;
            }
        }
        if (esPatched != 1)
            throw new InvalidOperationException($"Expected 1 RenderApi.GL constant in LoadPlatformEntryPoints, got {esPatched}");
        Console.WriteLine("  MonoGame.Framework.dll: BoundApi = RenderApi.ES (12448)");

        // Unlock OpenGL ES 3.0 core HalfFloat (GL_RGBA16F), Float, and Normalized textures/render targets on Apple GPUs
        // (fixes SDV-Radiance HalfVector4 Radiance Cascades & any shader mod using HalfVector4/Vector4/Normalized RTs).
        TypeDefinition? capsType = mg.MainModule.GetType("Microsoft.Xna.Framework.Graphics.GraphicsCapabilities");
        MethodDefinition? capsInit = capsType?.Methods.FirstOrDefault(m => m.Name == "PlatformInitialize" && m.HasBody);
        if (capsInit != null)
        {
            int floatCapsPatched = 0;
            var instrs = capsInit.Body.Instructions;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Call && instrs[i].Operand is MethodReference mr
                    && (mr.Name == "set_SupportsFloatTextures"
                        || mr.Name == "set_SupportsHalfFloatTextures"
                        || mr.Name == "set_SupportsNormalized"))
                {
                    for (int back = i - 1; back >= Math.Max(0, i - 16); back--)
                    {
                        if (instrs[back].OpCode == OpCodes.Ldc_I4 && instrs[back].Operand is int v && v == 12450)
                        {
                            instrs[back].Operand = 12448; // RenderApi.ES
                            floatCapsPatched++;
                            break;
                        }
                    }
                }
            }
            if (floatCapsPatched > 0)
                Console.WriteLine($"  MonoGame.Framework.dll: GraphicsCapabilities Float/HalfFloat/Normalized enabled for GLES 3.0 ({floatCapsPatched} sites)");
        }

        // Hook GraphicsDevice.PlatformCreateRenderTarget -> CompatGraphicsShims.OnRenderTargetCreated(rt.GLTexture)
        // Guarantees gl_shim marks every RenderTarget2D/RenderTargetCube as non-compressible BEFORE any SetData/FBO use!
        TypeDefinition? graphicsShimsType = fixes.MainModule.GetType("SVMono.GameFixes.CompatGraphicsShims");
        TypeDefinition? gdType = mg.MainModule.GetType("Microsoft.Xna.Framework.Graphics.GraphicsDevice");
        TypeDefinition? iRtType = mg.MainModule.GetType("Microsoft.Xna.Framework.Graphics.IRenderTarget");
        MethodDefinition? createRt = gdType?.Methods.FirstOrDefault(m => m.Name == "PlatformCreateRenderTarget" && m.Parameters.Count == 8 && m.HasBody);
        MethodDefinition? getGlTex = iRtType?.Methods.FirstOrDefault(m => m.Name == "get_GLTexture" && m.Parameters.Count == 0);
        if (createRt != null && getGlTex != null && graphicsShimsType != null)
        {
            MethodReference onRtCreated = mg.MainModule.ImportReference(RequireMethod(graphicsShimsType, "OnRenderTargetCreated", 1));
            createRt.Body.SimplifyMacros();
            ILProcessor il = createRt.Body.GetILProcessor();
            Instruction first = createRt.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1)); // IRenderTarget renderTarget
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, getGlTex));
            il.InsertBefore(first, il.Create(OpCodes.Call, onRtCreated));
            createRt.Body.OptimizeMacros();
            Console.WriteLine("  MonoGame.Framework.dll: GraphicsDevice.PlatformCreateRenderTarget -> CompatGraphicsShims.OnRenderTargetCreated");
        }

        // Hook Effect..ctor(GraphicsDevice, byte[], int, int) -> CompatGraphicsShims.AuditEffectBytes(effectCode)
        // Gives clear Chinese diagnostics if a mod bundles a DirectX11-only MGFX shader on iOS/OpenGL ES.
        TypeDefinition? effectType = mg.MainModule.GetType("Microsoft.Xna.Framework.Graphics.Effect");
        MethodDefinition? effectCtor = effectType?.Methods.FirstOrDefault(m =>
            m.Name == ".ctor" && m.Parameters.Count == 4 && m.Parameters[1].ParameterType.FullName == "System.Byte[]" && m.HasBody);
        if (effectCtor != null && graphicsShimsType != null)
        {
            MethodReference auditEff = mg.MainModule.ImportReference(RequireMethod(graphicsShimsType, "AuditEffectBytes", 1));
            effectCtor.Body.SimplifyMacros();
            ILProcessor il = effectCtor.Body.GetILProcessor();
            Instruction first = effectCtor.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2)); // byte[] effectCode
            il.InsertBefore(first, il.Create(OpCodes.Call, auditEff));
            effectCtor.Body.OptimizeMacros();
            Console.WriteLine("  MonoGame.Framework.dll: Effect..ctor(4) -> CompatGraphicsShims.AuditEffectBytes");
        }

        MethodDefinition? setIcon = mg.MainModule.GetType("Microsoft.Xna.Framework.SdlGameWindow")?.Methods.FirstOrDefault(m => m.Name == "SetIcon");
        if (setIcon != null && setIcon.HasBody)
        {
            MakeVoidNoOp(setIcon);
            Console.WriteLine("  MonoGame.Framework.dll: SdlGameWindow.SetIcon -> no-op");
        }

        // Keep Mouse.SetPosition active so hardware gamepads can move the virtual cursor
        // and snap D-pad selections in menus via our shimmed SDL_WarpMouseInWindow.
        Console.WriteLine("  MonoGame.Framework.dll: Mouse.SetPosition preserved for controller cursor");

        // Hook Texture2D.PlatformConstruct(width, height, ...) -> MemoryPressureGuard.OnTextureAllocating(width, height)
        // Reclaims Mono SGen Large Object Space buffers between giant HD/animated mod textures on iOS!
        TypeDefinition? tex2dType = mg.MainModule.GetType("Microsoft.Xna.Framework.Graphics.Texture2D");
        MethodDefinition? texCtor = tex2dType?.Methods.FirstOrDefault(m => m.Name == "PlatformConstruct" && m.Parameters.Count == 6 && m.HasBody);
        TypeDefinition? memGuardType = fixes.MainModule.GetType("SVMono.GameFixes.MemoryPressureGuard");
        if (texCtor != null && memGuardType != null)
        {
            MethodReference onTexAlloc = mg.MainModule.ImportReference(RequireMethod(memGuardType, "OnTextureAllocating", 2));
            texCtor.Body.SimplifyMacros();
            ILProcessor il = texCtor.Body.GetILProcessor();
            Instruction first = texCtor.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1)); // width
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2)); // height
            il.InsertBefore(first, il.Create(OpCodes.Call, onTexAlloc));
            texCtor.Body.OptimizeMacros();
            Console.WriteLine("  MonoGame.Framework.dll: Texture2D.PlatformConstruct -> MemoryPressureGuard.OnTextureAllocating");
        }

        // Replace MonoGame Game.Tick() Thread.Sleep(1) + SpinWait(1) busy-wait loop with kernel-sleep /
        // CADisplayLink-aware WaitForNextTick to eliminate ~4ms/frame CPU core spin heat on iOS.
        TypeDefinition? mgTouchCtrlType = fixes.MainModule.GetType("SVMono.GameFixes.MobileTouchController");
        if (mgTouchCtrlType != null && MonoGameTickPatcher.PatchGameTick(mg.MainModule, mgTouchCtrlType))
        {
            Console.WriteLine("  MonoGame.Framework.dll: Game.Tick -> MobileTouchController.WaitForNextTick (de-spinwait)");
        }
        else
        {
            Console.WriteLine("  WARNING: MonoGame.Framework.dll Game.Tick SpinWait pattern not found/patched");
        }

        mg.Write(mgDst);
    }

    // 2. Patch Stardew Valley.dll: preserve EmbeddedPortablePdb (required by SpaceCore.GatherLocals!),
    //    NullSDKHelper, iOS AppData path, KeyboardInput no-op, UIPasteboard clipboard, Vanilla touch hook.
    string svSrc = Path.Combine(pcGameDir, "Stardew Valley.dll");
    string svDst = Path.Combine(outDir, "Stardew Valley.dll");
    bool preserveEmbeddedPdb = false;
    var svReadParams = new ReaderParameters { AssemblyResolver = resolver, InMemory = true };
    try
    {
        using var probe = AssemblyDefinition.ReadAssembly(svSrc, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        if (probe.MainModule.HasDebugHeader &&
            probe.MainModule.GetDebugHeader().Entries.Any(e => e.Directory.Type == ImageDebugType.EmbeddedPortablePdb))
        {
            preserveEmbeddedPdb = true;
            svReadParams.ReadSymbols = true;
            svReadParams.SymbolReaderProvider = new EmbeddedPortablePdbReaderProvider();
        }
    }
    catch
    {
        preserveEmbeddedPdb = false;
    }

    using (var sv = AssemblyDefinition.ReadAssembly(svSrc, svReadParams))
    {
        ModuleDefinition mod = sv.MainModule;
        TypeDefinition prog = mod.GetType("StardewValley.Program")
            ?? throw new InvalidOperationException("StardewValley.Program not found");

        // Program.get_sdk() -> always return NullSDKHelper
        MethodDefinition? getSdk = prog.Methods.FirstOrDefault(m => m.Name == "get_sdk");
        FieldDefinition? sdkField = prog.Fields.FirstOrDefault(f => f.Name == "_sdk");
        TypeDefinition? nullSdk = mod.GetType("StardewValley.SDKs.NullSDKHelper");
        MethodDefinition? nullSdkCtor = nullSdk?.Methods.FirstOrDefault(m => m.Name == ".ctor" && m.Parameters.Count == 0);
        if (getSdk != null && sdkField != null && nullSdkCtor != null)
        {
            ClearDebugInfo(getSdk);
            var body = getSdk.Body;
            body.Instructions.Clear();
            body.ExceptionHandlers.Clear();
            body.Variables.Clear();
            ILProcessor il = body.GetILProcessor();
            Instruction retLoad = il.Create(OpCodes.Ldsfld, sdkField);
            il.Append(il.Create(OpCodes.Ldsfld, sdkField));
            il.Append(il.Create(OpCodes.Brtrue_S, retLoad));
            il.Append(il.Create(OpCodes.Newobj, nullSdkCtor));
            il.Append(il.Create(OpCodes.Stsfld, sdkField));
            il.Append(retLoad);
            il.Append(il.Create(OpCodes.Ret));
            Console.WriteLine("  Stardew Valley.dll: Program.get_sdk() -> NullSDKHelper");
        }

        // Program.GetAppDataFolder & GetLocalAppDataFolder -> Documents/StardewValley/...
        MethodReference getDocs = mod.ImportReference(RequireMethod(fixes.MainModule.GetType("SVMono.GameFixes.ModControlStore")!, "get_DocumentsDir", 0));
        foreach (string folderMethod in new[] { "GetAppDataFolder", "GetLocalAppDataFolder" })
        {
            MethodDefinition? gm = prog.Methods.FirstOrDefault(m => m.Name == folderMethod);
            if (gm != null && gm.HasBody)
            {
                gm.Body.SimplifyMacros();
                ILProcessor il = gm.Body.GetILProcessor();
                foreach (Instruction ins in gm.Body.Instructions.ToList())
                {
                    if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr
                        && mr.DeclaringType?.FullName == "System.Environment"
                        && mr.Name == "GetFolderPath")
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Pop));
                        ins.Operand = getDocs;
                        Console.WriteLine($"  Stardew Valley.dll: Program.{folderMethod} -> DocumentsDir");
                        break;
                    }
                }
                gm.Body.OptimizeMacros();
            }
        }

        // KeyboardInput.Initialize -> safe no-op (prevents Imm32/user32 hook on iOS)
        TypeDefinition? kbInput = mod.GetType("StardewValley.KeyboardInput");
        MethodDefinition? kbInit = kbInput?.Methods.FirstOrDefault(m => m.Name == "Initialize");
        if (kbInit != null && kbInit.HasBody)
        {
            MakeVoidNoOp(kbInit);
            Console.WriteLine("  Stardew Valley.dll: KeyboardInput.Initialize -> no-op");
        }

        // GameRunner.Update & GameRunner.Draw -> MobileTouchController 120 FPS (60Hz logic + 120Hz interpolated draw)
        // + 1-frame press latch consumption + touch/HUD tick (covers both SMAPI and vanilla DISABLE_SMAPI modes).
        TypeDefinition? gr = mod.GetType("StardewValley.GameRunner");
        TypeDefinition touchCtrlType = fixes.MainModule.GetType("SVMono.GameFixes.MobileTouchController")!;
        MethodDefinition? grUpdate = gr?.Methods.FirstOrDefault(m => m.Name == "Update" && m.Parameters.Count == 1);
        if (grUpdate != null && grUpdate.HasBody)
        {
            MethodReference onBeforeUpdate = mod.ImportReference(RequireMethod(touchCtrlType, "OnBeforeGameUpdate", 2));
            MethodReference onAfterUpdate = mod.ImportReference(RequireMethod(touchCtrlType, "OnAfterGameUpdate", 0));
            grUpdate.Body.SimplifyMacros();
            ILProcessor il = grUpdate.Body.GetILProcessor();

            // Rewrite existing returns in-place first so branch targets & EH HandlerEnd stay 100% valid.
            foreach (Instruction retIns in grUpdate.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                retIns.OpCode = OpCodes.Call;
                retIns.Operand = onAfterUpdate;
                il.InsertAfter(retIns, il.Create(OpCodes.Ret));
            }

            // Insert entry guard: if (!MobileTouchController.OnBeforeGameUpdate(this, gameTime)) return;
            Instruction origFirst = grUpdate.Body.Instructions[0];
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, onBeforeUpdate));
            il.InsertBefore(origFirst, il.Create(OpCodes.Brtrue, origFirst));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ret));

            grUpdate.Body.OptimizeMacros();
            Console.WriteLine("  Stardew Valley.dll: GameRunner.Update -> MobileTouchController.OnBeforeGameUpdate/OnAfterGameUpdate");
        }

        MethodDefinition? grDraw = gr?.Methods.FirstOrDefault(m => m.Name == "Draw" && m.Parameters.Count == 1);
        if (grDraw != null && grDraw.HasBody)
        {
            MethodReference onBeforeDraw = mod.ImportReference(RequireMethod(touchCtrlType, "OnBeforeGameDraw", 0));
            MethodReference onAfterDraw = mod.ImportReference(RequireMethod(touchCtrlType, "OnAfterGameDraw", 0));
            grDraw.Body.SimplifyMacros();
            ILProcessor il = grDraw.Body.GetILProcessor();

            foreach (Instruction retIns in grDraw.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                retIns.OpCode = OpCodes.Call;
                retIns.Operand = onAfterDraw;
                il.InsertAfter(retIns, il.Create(OpCodes.Ret));
            }

            Instruction origFirst = grDraw.Body.Instructions[0];
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, onBeforeDraw));

            grDraw.Body.OptimizeMacros();
            Console.WriteLine("  Stardew Valley.dll: GameRunner.Draw -> MobileTouchController.OnBeforeGameDraw/OnAfterGameDraw");
        }

        // DesktopClipboard.GetText/SetText -> native iOS UIPasteboard (eliminates TextCopy AppKit / pbpaste crashes)
        TypeDefinition? desktopClip = mod.GetType("StardewValley.DesktopClipboard");
        TypeDefinition? compatStubs = fixes.MainModule.GetType("SVMono.GameFixes.CompatDesktopStubs");
        if (desktopClip != null && compatStubs != null)
        {
            MethodDefinition? getClip = desktopClip.Methods.FirstOrDefault(m => m.Name == "GetText" && m.Parameters.Count == 1);
            if (getClip != null && getClip.HasBody)
            {
                ClearDebugInfo(getClip);
                MethodReference target = mod.ImportReference(RequireMethod(compatStubs, "DesktopGetClipboardText", 1));
                getClip.Body.Instructions.Clear();
                getClip.Body.ExceptionHandlers.Clear();
                getClip.Body.Variables.Clear();
                getClip.Body.InitLocals = false;
                ILProcessor il = getClip.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                Console.WriteLine("  Stardew Valley.dll: DesktopClipboard.GetText -> UIPasteboard");
            }
            MethodDefinition? setClip = desktopClip.Methods.FirstOrDefault(m => m.Name == "SetText" && m.Parameters.Count == 1);
            if (setClip != null && setClip.HasBody)
            {
                ClearDebugInfo(setClip);
                MethodReference target = mod.ImportReference(RequireMethod(compatStubs, "DesktopSetClipboardText", 1));
                setClip.Body.Instructions.Clear();
                setClip.Body.ExceptionHandlers.Clear();
                setClip.Body.Variables.Clear();
                setClip.Body.InitLocals = false;
                ILProcessor il = setClip.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                Console.WriteLine("  Stardew Valley.dll: DesktopClipboard.SetText -> UIPasteboard");
            }
        }

        // Guard Thread.SetApartmentState (KeyboardDispatcher Ctrl+V) & Process.Start (BrowseScreenshots/LinkCreditsBlock) on iOS
        if (compatStubs != null)
        {
            MethodReference noopApt = mod.ImportReference(RequireMethod(compatStubs, "NoOpSetApartmentState", 2));
            MethodReference safeProc1Str = mod.ImportReference(compatStubs.Methods.First(m => m.Name == "SafeProcessStart" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
            MethodReference safeProc2Str = mod.ImportReference(compatStubs.Methods.First(m => m.Name == "SafeProcessStart" && m.Parameters.Count == 2));
            MethodReference safeProcPsi = mod.ImportReference(compatStubs.Methods.First(m => m.Name == "SafeProcessStart" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Diagnostics.ProcessStartInfo"));
            int iosGuardEdits = 0;
            foreach (TypeDefinition t in AllTypes(mod))
            {
                foreach (MethodDefinition m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (Instruction ins in m.Body.Instructions)
                    {
                        if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr)
                            continue;
                        if (mr.DeclaringType?.FullName == "System.Threading.Thread" && mr.Name == "SetApartmentState" && mr.Parameters.Count == 1)
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = noopApt;
                            iosGuardEdits++;
                        }
                        else if (mr.DeclaringType?.FullName == "System.Diagnostics.Process" && mr.Name == "Start")
                        {
                            if (mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = safeProc1Str;
                                iosGuardEdits++;
                            }
                            else if (mr.Parameters.Count == 2 && mr.Parameters[0].ParameterType.FullName == "System.String" && mr.Parameters[1].ParameterType.FullName == "System.String")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = safeProc2Str;
                                iosGuardEdits++;
                            }
                            else if (mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.Diagnostics.ProcessStartInfo")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = safeProcPsi;
                                iosGuardEdits++;
                            }
                        }
                    }
                }
            }
            Console.WriteLine($"  Stardew Valley.dll: iOS guards (SetApartmentState + Process.Start): {iosGuardEdits} call sites");
        }

        // AudioCueModificationManager.ApplyCueModification -> iOS OGG streaming boost (>= 64 KB -> OggStreamSoundEffect)
        // Eliminates ~2+ minutes of pure-C# NVorbis interpreter decoding and ~800 MB-1 GB of pre-decoded PCM RAM!
        TypeDefinition? acmType = mod.GetType("StardewValley.Audio.AudioCueModificationManager");
        MethodDefinition? applyCue = acmType?.Methods.FirstOrDefault(m => m.Name == "ApplyCueModification" && m.Parameters.Count == 1 && m.HasBody);
        TypeDefinition? hooksForGame = fixes.MainModule.GetType("SVMono.GameFixes.SmapiRuntimeHooks");
        if (applyCue != null && hooksForGame != null)
        {
            MethodReference shouldStreamOgg = mod.ImportReference(RequireMethod(hooksForGame, "ShouldStreamOggOnIOS", 2));
            applyCue.Body.SimplifyMacros();
            ILProcessor il = applyCue.Body.GetILProcessor();
            int oggBoostSites = 0;
            foreach (Instruction ins in applyCue.Body.Instructions.ToList())
            {
                if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference fr && fr.Name == "StreamedVorbis"
                    && ins.Next != null && (ins.Next.OpCode == OpCodes.Brfalse || ins.Next.OpCode == OpCodes.Brfalse_S)
                    && ins.Next.Next != null && ins.Next.Next.OpCode == OpCodes.Ldloc
                    && ins.Next.Next.Operand is VariableDefinition filePathVar)
                {
                    Instruction brFalse = ins.Next;
                    il.InsertBefore(brFalse, il.Create(OpCodes.Ldloc, filePathVar));
                    il.InsertBefore(brFalse, il.Create(OpCodes.Call, shouldStreamOgg));
                    oggBoostSites++;
                    break;
                }
            }
            applyCue.Body.OptimizeMacros();
            if (oggBoostSites != 1)
                throw new InvalidOperationException($"Expected 1 StreamedVorbis site in ApplyCueModification, found {oggBoostSites}");
            Console.WriteLine("  Stardew Valley.dll: AudioCueModificationManager -> iOS OGG streaming boost (>= 64 KB)");
        }

        // Auto-detect iOS system language (e.g. zh=3 on Chinese iPhones) on first launch since NullSDKHelper has no Steam language query.
        TypeDefinition? lcmType = mod.GetType("StardewValley.LocalizedContentManager");
        MethodDefinition? getDefaultLang = lcmType?.Methods.FirstOrDefault(m => m.Name == "GetDefaultLanguageCode" && m.Parameters.Count == 0 && m.HasBody);
        if (getDefaultLang != null && hooksForGame != null)
        {
            MethodReference getIosLang = mod.ImportReference(RequireMethod(hooksForGame, "GetIOSDefaultLanguageCode", 0));
            ClearDebugInfo(getDefaultLang);
            getDefaultLang.Body.Instructions.Clear();
            getDefaultLang.Body.ExceptionHandlers.Clear();
            getDefaultLang.Body.Variables.Clear();
            getDefaultLang.Body.InitLocals = false;
            ILProcessor il = getDefaultLang.Body.GetILProcessor();
            il.Emit(OpCodes.Call, getIosLang);
            il.Emit(OpCodes.Ret);
            Console.WriteLine("  Stardew Valley.dll: LocalizedContentManager.GetDefaultLanguageCode -> iOS system locale");
        }

        // Hook SaveGame.Save() entry so saving immediately displays the live progress HUD (prevents silent black screen confusion).
        TypeDefinition? saveGameType = mod.GetType("StardewValley.SaveGame");
        MethodDefinition? saveGameSave = saveGameType?.Methods.FirstOrDefault(m => m.Name == "Save" && m.Parameters.Count == 0 && m.HasBody);
        if (saveGameSave != null && hooksForGame != null)
        {
            MethodReference onSaveStarted = mod.ImportReference(RequireMethod(hooksForGame, "OnSaveGameStarted", 0));
            saveGameSave.Body.SimplifyMacros();
            ILProcessor il = saveGameSave.Body.GetILProcessor();
            il.InsertBefore(saveGameSave.Body.Instructions[0], il.Create(OpCodes.Call, onSaveStarted));
            saveGameSave.Body.OptimizeMacros();
            Console.WriteLine("  Stardew Valley.dll: SaveGame.Save -> SmapiRuntimeHooks.OnSaveGameStarted()");
        }

        resolver.SynthesizeMissing(mod);
        if (preserveEmbeddedPdb && mod.HasSymbols)
        {
            sv.Write(svDst, new WriterParameters
            {
                WriteSymbols = true,
                SymbolWriterProvider = new EmbeddedPortablePdbWriterProvider(),
            });
            Console.WriteLine("  Stardew Valley.dll: preserved EmbeddedPortablePdb debug symbols (SpaceCore compatible)");
        }
        else
        {
            sv.Write(svDst);
        }
    }

    // 3. Copy remaining managed game assemblies (unmodified), including xxHash & TextCopy deps!
    foreach (string name in new[]
    {
        "StardewValley.GameData.dll",
        "xTile.dll",
        "BmFont.dll",
        "CPExtBmFont.dll",
        "Lidgren.Network.dll",
        "TextCopy.dll",
        "Steamworks.NET.dll",
        "GalaxyCSharp.dll",
        "System.Data.HashFunction.Core.dll",
        "System.Data.HashFunction.Interfaces.dll",
        "System.Data.HashFunction.xxHash.dll",
        "Microsoft.Extensions.DependencyInjection.Abstractions.dll",
    })
    {
        string src = Path.Combine(pcGameDir, name);
        if (File.Exists(src))
            File.Copy(src, Path.Combine(outDir, name), overwrite: true);
    }

    Console.WriteLine($"Successfully patched PC Stardew Valley assemblies -> {outDir}");
    return 0;
}

static void ClearDebugInfo(MethodDefinition m)
{
    if (m.DebugInformation != null)
    {
        m.DebugInformation.SequencePoints.Clear();
        m.DebugInformation.Scope = null;
        m.DebugInformation.CustomDebugInformations.Clear();
    }
    if (m.HasCustomDebugInformations)
        m.CustomDebugInformations.Clear();
}

static void MakeVoidNoOp(MethodDefinition m)
{
    ClearDebugInfo(m);
    m.Body.Instructions.Clear();
    m.Body.ExceptionHandlers.Clear();
    m.Body.Variables.Clear();
    m.Body.InitLocals = false;
    m.Body.GetILProcessor().Emit(OpCodes.Ret);
}

static MethodDefinition RequireMethod(TypeDefinition type, string name, int paramCount) =>
    type.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == paramCount)
    ?? throw new InvalidOperationException($"Method {type.FullName}::{name}({paramCount}) not found");

static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition mod)
{
    foreach (TypeDefinition t in mod.Types)
    {
        yield return t;
        foreach (TypeDefinition n in AllNested(t)) yield return n;
    }
}

static IEnumerable<TypeDefinition> AllNested(TypeDefinition t)
{
    foreach (TypeDefinition n in t.NestedTypes)
    {
        yield return n;
        foreach (TypeDefinition deep in AllNested(n)) yield return deep;
    }
}

static void AddDir(DefaultAssemblyResolver r, string? dir)
{
    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        r.AddSearchDirectory(dir);
}

sealed class TolerantResolver : DefaultAssemblyResolver
{
    private readonly Dictionary<string, AssemblyDefinition> stubs = new(StringComparer.OrdinalIgnoreCase);

    public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
        try
        {
            return base.Resolve(name, parameters);
        }
        catch (AssemblyResolutionException)
        {
            if (stubs.TryGetValue(name.Name, out AssemblyDefinition? s))
                return s;
            throw;
        }
    }

    public void SynthesizeMissing(ModuleDefinition mod)
    {
        var constantSamples = new Dictionary<(string Asm, string FullName), object?>();
        var missingRefs = new List<(string Asm, TypeReference Ref)>();

        void RecordConstant(TypeReference tr, object? constant)
        {
            TypeReference elem = tr.GetElementType();
            if (elem.Scope is AssemblyNameReference anr)
            {
                var key = (anr.Name, elem.FullName);
                if (!constantSamples.ContainsKey(key) || constant != null)
                    constantSamples[key] = constant;
            }
        }

        foreach (TypeDefinition t in AllTypes(mod))
        {
            foreach (FieldDefinition f in t.Fields)
                if (f.HasConstant) RecordConstant(f.FieldType, f.Constant);
            foreach (PropertyDefinition p in t.Properties)
                if (p.HasConstant) RecordConstant(p.PropertyType, p.Constant);
            foreach (MethodDefinition m in t.Methods)
                foreach (ParameterDefinition p in m.Parameters)
                    if (p.HasConstant) RecordConstant(p.ParameterType, p.Constant);
        }

        foreach (TypeReference tr in mod.GetTypeReferences())
        {
            if (tr.Scope is not AssemblyNameReference anr)
                continue;
            if (stubs.ContainsKey(anr.Name))
            {
                missingRefs.Add((anr.Name, tr));
                continue;
            }
            try
            {
                base.Resolve(anr, new ReaderParameters());
            }
            catch (AssemblyResolutionException)
            {
                stubs[anr.Name] = AssemblyDefinition.CreateAssembly(
                    new AssemblyNameDefinition(anr.Name, anr.Version ?? new Version(1, 0, 0, 0)),
                    anr.Name,
                    ModuleKind.Dll);
                missingRefs.Add((anr.Name, tr));
            }
        }

        foreach ((string asmName, TypeReference tr) in missingRefs)
        {
            ModuleDefinition stubMod = stubs[asmName].MainModule;
            bool isEnum = constantSamples.TryGetValue((asmName, tr.FullName), out object? sample);
            EnsureStubType(stubMod, tr, isEnum, sample);
        }
    }

    private static TypeDefinition EnsureStubType(ModuleDefinition stubMod, TypeReference tr, bool isEnum, object? sample)
    {
        TypeDefinition? existing = stubMod.GetType(tr.FullName);
        if (existing != null)
            return existing;

        TypeReference baseType = isEnum
            ? stubMod.ImportReference(typeof(Enum))
            : (tr.IsValueType ? stubMod.ImportReference(typeof(ValueType)) : stubMod.TypeSystem.Object);

        TypeAttributes attrs = tr.IsNested ? TypeAttributes.NestedPublic : TypeAttributes.Public;
        if (isEnum || tr.IsValueType)
            attrs |= TypeAttributes.Sealed;

        var td = new TypeDefinition(tr.IsNested ? "" : tr.Namespace, tr.Name, attrs, baseType);
        if (isEnum)
        {
            TypeReference underlying = sample switch
            {
                byte => stubMod.TypeSystem.Byte,
                sbyte => stubMod.TypeSystem.SByte,
                short => stubMod.TypeSystem.Int16,
                ushort => stubMod.TypeSystem.UInt16,
                uint => stubMod.TypeSystem.UInt32,
                long => stubMod.TypeSystem.Int64,
                ulong => stubMod.TypeSystem.UInt64,
                _ => stubMod.TypeSystem.Int32,
            };
            td.Fields.Add(new FieldDefinition("value__", FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName, underlying));
        }

        if (tr.IsNested && tr.DeclaringType != null)
            EnsureStubType(stubMod, tr.DeclaringType, false, null).NestedTypes.Add(td);
        else
            stubMod.Types.Add(td);
        return td;
    }

    private static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition mod)
    {
        foreach (TypeDefinition t in mod.Types)
        {
            yield return t;
            foreach (TypeDefinition n in AllNested(t)) yield return n;
        }
    }

    private static IEnumerable<TypeDefinition> AllNested(TypeDefinition t)
    {
        foreach (TypeDefinition n in t.NestedTypes)
        {
            yield return n;
            foreach (TypeDefinition deep in AllNested(n)) yield return deep;
        }
    }
}
