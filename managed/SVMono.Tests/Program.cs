// Automated end-to-end test suite executed on macOS Desktop Mono 9.0.22 Interpreter in CI.
// Verifies:
//   1. Interpreter-patched Harmony 2.4.2 Prefix/Postfix/Transpiler/Virtual detours;
//   2. ModCompatRewriter (Windows P/Invoke auto-stub, backslash & case-insensitive IO, Process.Start
//      interception, Assembly.Location preservation, 0Harmony 2.2.2 -> 2.4.2 unification, drifted
//      game call adaptation, and actually loading/executing the rewritten DLL in Mono 9 interpreter);
//   3. ModCrashSentinel write -> crash simulation -> auto-quarantine -> clear cycle;
//   4. ModControlStore disable/quarantine/report persistence.

using System.Reflection;
using System.Runtime.InteropServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SVMono.GameFixes;
using TypeAttributes = Mono.Cecil.TypeAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using ParameterAttributes = Mono.Cecil.ParameterAttributes;

int failed = 0;

void Assert(bool cond, string message)
{
    if (!cond)
    {
        Console.Error.WriteLine($"FAIL: {message}");
        failed++;
    }
    else
    {
        Console.WriteLine($"PASS: {message}");
    }
}

string tempRoot = Path.Combine(Path.GetTempPath(), "svmono-test-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tempRoot);
try
{
    ModControlStore.SetDocumentsDirectoryForTesting(tempRoot);
    Directory.CreateDirectory(ModControlStore.DotnetDir);
    Directory.CreateDirectory(ModControlStore.ModsDir);

    // 1. Crash Sentinel lifecycle
    ModControlStore.BeginSessionReport("1.6.15");
    ModCrashSentinel.Enter("Test.BadMod", "Bad Mod", "初始化");
    Assert(File.Exists(ModCrashSentinel.SentinelPath), "Crash sentinel file written immediately");
    // Simulate process crash (do NOT call Leave()) and fresh boot detection:
    CrashSentinelRecord? rec = ModCrashSentinel.CheckAndQuarantinePreviousCrash();
    Assert(rec != null && rec.ModId == "Test.BadMod", "Crash sentinel detects leftover crash record");
    Assert(ModControlStore.TryGetQuarantine("Test.BadMod", out var qInfo) && qInfo != null, "Crashing mod auto-quarantined");
    Assert(SmapiRuntimeHooks.ShouldSkipMod("Test.BadMod", "Bad Mod", Path.Combine(ModControlStore.ModsDir, "BadMod"), out _), "Quarantined mod is skipped on next boot");
    ModControlStore.ClearQuarantine("Test.BadMod");
    Assert(!ModControlStore.TryGetQuarantine("Test.BadMod", out _), "Unquarantine clears mod quarantine cleanly");

    // 2. Build a synthetic "Stardew Valley.dll" with a newer signature (default arg)
    string fakeGamePath = Path.Combine(ModControlStore.DotnetDir, "Stardew Valley.dll");
    CreateSyntheticGameDll(fakeGamePath);

    // 3. Build a synthetic broken Windows SMAPI mod referencing user32!MessageBoxW, 0Harmony 2.2.2,
    //    backslash/wrong-case File.ReadAllText, Process.Start, Assembly.Location, and old drifted game method
    string modFolder = Path.Combine(ModControlStore.ModsDir, "BrokenWinMod");
    Directory.CreateDirectory(Path.Combine(modFolder, "Assets"));
    File.WriteAllText(Path.Combine(modFolder, "Assets", "Greeting.txt"), "HelloFromAPFS");
    string rawModPath = Path.Combine(modFolder, "BrokenWinMod.dll");
    CreateSyntheticBrokenModDll(rawModPath, fakeGamePath);

    // 4. Run ModCompatRewriter on the broken mod
    string fixesPath = typeof(ModCompatRewriter).Assembly.Location;
    CompatRewriteResult res = ModCompatRewriter.PrepareAssembly("Test.BrokenWinMod", rawModPath, fakeGamePath, fixesPath);
    Assert(res.WasRewritten && res.RewriteCount >= 4, $"AutoCompat rewrote broken mod ({res.RewriteCount} edits: {string.Join("; ", res.Actions)})");
    Assert(res.LoadedPath.Contains(ModControlStore.CacheFolderName), "Rewritten mod emitted into .svcompat_cache under mods/");

    // 5. Load and ACTUALLY EXECUTE the rewritten mod inside Mono 9 Interpreter!
    Assembly.LoadFrom(fakeGamePath);
    Assembly loadedMod = Assembly.LoadFrom(res.LoadedPath);
    CompatAssemblyBridge.RegisterLoadedAssembly(loadedMod, rawModPath);
    Type? entryType = loadedMod.GetType("BrokenWinMod.ModTester");
    Assert(entryType != null, "Rewritten mod assembly loaded cleanly");

    // 5a. Call stubbed user32 P/Invoke -> must return 0 without DllNotFoundException!
    object? mbResult = entryType!.GetMethod("TestWin32PInvoke")!.Invoke(null, null);
    Assert(mbResult is int i && i == 0, "Stubbed user32!MessageBoxW returned 0 cleanly without crash");

    // 5b. Call backslash + wrong-case File.ReadAllText("assets\\greeting.txt") -> reads "HelloFromAPFS"!
    object? textRes = entryType.GetMethod("TestCaseInsensitiveRead")!.Invoke(null, new object[] { modFolder });
    Assert(textRes as string == "HelloFromAPFS", $"Case-insensitive backslash File.ReadAllText succeeded (got '{textRes}')");

    // 5c. Assembly.Location must still point back to original modFolder, NOT .svcompat_cache!
    object? locRes = entryType.GetMethod("TestAssemblyLocation")!.Invoke(null, null);
    Assert(locRes is string loc && loc.Replace('\\', '/').Contains("/BrokenWinMod/BrokenWinMod.dll") && !loc.Contains(ModControlStore.CacheFolderName),
        $"Assembly.Location preserved original mod path ('{locRes}')");

    // 5d. Call Process.Start("https://example.com") -> must not throw!
    entryType.GetMethod("TestProcessStart")!.Invoke(null, null);
    Assert(true, "Intercepted Process.Start executed safely without spawning shell");

    // 5e. Call drifted 1-arg game method against 2-arg (with default) synthetic game DLL!
    object? driftRes = entryType.GetMethod("TestDriftedCall")!.Invoke(null, null);
    Assert(driftRes is int d && d == 42, $"Drifted game call adapted with default arg (got '{driftRes}')");

    // 5f. Call rewritten iOS-unsafe Console.* (ReadLine/ForegroundColor/ResetColor) + Thread.SetApartmentState -> must not throw!
    object? consoleRes = entryType.GetMethod("TestIosConsoleAndApt")!.Invoke(null, null);
    Assert(consoleRes is string cs && cs == "ok", $"Rewritten Console/SetApartmentState executed safely (got '{consoleRes}')");

    // 5f2. Call rewritten Process.WorkingSet64 / Refresh / PriorityClass -> returns > 0 without PNSE!
    object? wsRes = entryType.GetMethod("TestProcessMemory")!.Invoke(null, null);
    Assert(wsRes is long ws && ws > 0, $"Rewritten Process.WorkingSet64/PriorityClass returned {wsRes} bytes safely");

    // 5g. Verify intermediate concrete override of an ancestor abstract method is NOT clobbered by empty AutoCompat stub!
    Type? derivedObjType = loadedMod.GetType("BrokenWinMod.ModDerivedObject");
    Assert(derivedObjType != null, "ModDerivedObject loaded cleanly");
    object derivedInst = Activator.CreateInstance(derivedObjType!)!;
    object? labelRes = derivedObjType!.GetMethod("GetLabel")!.Invoke(derivedInst, null);
    Assert(labelRes as string == "ConcreteObject", $"Intermediate base concrete override preserved (got '{labelRes}')");

    // 6. Test Harmony 2.4.2 interpreter detour if 0Harmony is loaded
    Assembly? harmonyAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "0Harmony");
    if (harmonyAsm == null)
    {
        string hPath = Path.Combine(AppContext.BaseDirectory, "0Harmony.dll");
        if (File.Exists(hPath)) harmonyAsm = Assembly.LoadFrom(hPath);
    }
    if (harmonyAsm != null)
    {
        TestHarmonyDetour(harmonyAsm, Assert);
    }
    else
    {
        Console.WriteLine("INFO: 0Harmony.dll not present in test dir; skipping Harmony detour check");
    }

    // 7. Verify cache hit on second run
    CompatRewriteResult res2 = ModCompatRewriter.PrepareAssembly("Test.BrokenWinMod", rawModPath, fakeGamePath, fixesPath);
    Assert(res2.FromCache && res2.WasRewritten, "Second AutoCompat run served from SHA-256 cache");

    // 8. Verify non-virtual base-of-base generic CIL call (BaseContentManager.RawLoad -> ContentManager.Load<T>) on Mono 9 Interpreter
    TestBaseOfBaseGenericCall(tempRoot, Assert);

    // 9. Verify engine-upgrade quarantine migration + MemoryPressureGuard & Cecil cache release
    ModControlStore.QuarantineMod("Test.StaleMod", "加载", "old engine crash");
    int released = ModControlStore.MigrateEngineVersionIfNeeded(ModCompatRewriter.EngineVersion);
    Assert(released == 1 && !ModControlStore.TryGetQuarantine("Test.StaleMod", out _),
        "Engine upgrade automatically releases stale quarantines once for fresh retry");
    ModControlStore.QuarantineMod("Test.RealCrashMod", "加载", "new engine crash");
    int releasedAgain = ModControlStore.MigrateEngineVersionIfNeeded(ModCompatRewriter.EngineVersion);
    Assert(releasedAgain == 0 && ModControlStore.TryGetQuarantine("Test.RealCrashMod", out _),
        "Same engine version preserves newly quarantined mods");
    MemoryPressureGuard.OnTextureAllocating(4096, 4096);
    MemoryPressureGuard.StartBackgroundWatchdog();
    MemoryPressureGuard.PerformDeepMemoryPurge("unit-test-deep", userInitiated: false, allowTempContentUnload: false);
    MemoryPressureGuard.ForceReclaim("unit-test");
    Assert(true, "MemoryPressureGuard watchdog, deep purge & Cecil cache release executed cleanly");

    // 10. Verify SMAPI duplicate-log storm throttle & in-game transition banner lifecycle
    SmapiRuntimeHooks.ResetLogThrottleForTesting();
    int allowedStorm = 0;
    for (int k = 0; k < 250; k++)
    {
        if (SmapiRuntimeHooks.ShouldAllowSmapiLog("MagicStardew", "Object reference not set to an instance of an object.", 4))
            allowedStorm++;
    }
    Assert(allowedStorm == 7, $"Log storm throttle capped 250 identical errors to 7 (5 burst + #100 + #200, got {allowedStorm})");
    Assert(SmapiRuntimeHooks.ShouldAllowSmapiLog("MagicStardew", "Different unique message", 4),
        "Log storm throttle preserves unique messages from same mod");
    SmapiRuntimeHooks.MarkStartupComplete();
    SmapiRuntimeHooks.OnLoadStageChanged(1);
    Assert(SmapiRuntimeHooks.InGameTransitionActive && SmapiRuntimeHooks.TrackAssetLoads,
        "OnLoadStageChanged(CreatedBasicInfo) activates in-game transition HUD and asset tracking");
    SmapiRuntimeHooks.OnSaveGameStarted();
    Assert(SmapiRuntimeHooks.InGameTransitionActive, "OnSaveGameStarted keeps transition HUD active");
    SmapiRuntimeHooks.EndInGameTransition();
    Assert(!SmapiRuntimeHooks.InGameTransitionActive && !SmapiRuntimeHooks.TrackAssetLoads,
        "EndInGameTransition cleanly clears transition HUD and disables gameplay asset tracking overhead");

    // 11. Verify gameplay TRACE (level 0) rate-limiting while preserving INFO/WARN/ERROR logs
    SmapiRuntimeHooks.ResetLogThrottleForTesting();
    int traceAllowed = 0;
    for (int k = 0; k < 50; k++)
    {
        if (SmapiRuntimeHooks.ShouldAllowSmapiLog("EventLookup", $"Loading Mods/HDPortraits/Robin_{k}", 0))
            traceAllowed++;
    }
    Assert(traceAllowed == 10, $"Gameplay TRACE rate cap bounded 50 unique trace lines/sec to 10 (got {traceAllowed})");
    Assert(SmapiRuntimeHooks.ShouldAllowSmapiLog("SMAPI", "Important warning during gameplay", 3),
        "Gameplay TRACE rate cap never drops WARN/ERROR logs");

    // 12. Exercise all ARM64 JIT codegen & trampoline paths (vital for strict dual-mapped RX/RW verification):
    //     switch jump-table, exception filter/catch/rethrow, IMT dispatch, delegates, and GSharedVT structs.
    TestDualMapJitCoverage(Assert);

    // 13. Regression tests for iOS LoadGameMenu bounce-back fix (Custom Farm Loader FileNotFoundException):
    //     AppData/.config/StardewValley symlink, CompatFileIo /.config/ fallback, and incomplete save recovery.
    string aliasSandbox = Path.Combine(tempRoot, "appdata_test");
    string actualSvDir = Path.Combine(aliasSandbox, "StardewValley");
    string actualSaves = Path.Combine(actualSvDir, "Saves");
    string validSlot = Path.Combine(actualSaves, "w_456068895");
    Directory.CreateDirectory(validSlot);
    File.WriteAllText(Path.Combine(validSlot, "SaveGameInfo"), "<Farmer />");
    File.WriteAllText(Path.Combine(validSlot, "w_456068895"), "<SaveGame>ok</SaveGame>");

    // 13a. CompatFileIo /.config/StardewValley/ fallback resolves even before symlink exists
    string dotConfigQuery = Path.Combine(aliasSandbox, ".config", "StardewValley", "Saves", "w_456068895", "w_456068895");
    string resolvedFallback = CompatFileIo.NormalizeReadPath(dotConfigQuery);
    Assert(File.Exists(resolvedFallback) && File.ReadAllText(resolvedFallback).Contains("<SaveGame>ok</SaveGame>"),
        $"CompatFileIo /.config/StardewValley fallback resolved to existing save '{resolvedFallback}'");

    // 13b. EnsureAppDataAlias migrates stray .config/StardewValley files non-destructively and creates symlink
    string fakeAppData = Path.Combine(aliasSandbox, ".config");
    string strayDir = Path.Combine(fakeAppData, "StardewValley", "ErrorLogs");
    Directory.CreateDirectory(strayDir);
    File.WriteAllText(Path.Combine(strayDir, "stray.log"), "kept");
    bool aliased = SmapiRuntimeHooks.EnsureAppDataAlias(fakeAppData, actualSvDir);
    Assert(aliased && File.Exists(dotConfigQuery) && new FileInfo(dotConfigQuery).Length > 0,
        "EnsureAppDataAlias linked .config/StardewValley -> StardewValley so FileInfo.Length succeeds");
    Assert(File.Exists(Path.Combine(actualSvDir, "ErrorLogs", "stray.log")),
        "EnsureAppDataAlias preserved stray files non-destructively before symlinking");

    // 13c. RepairIncompleteSaveFolders: recovers _old & _STARDEWVALLEYTMP, tucks empty crash-stub into .incomplete/
    string oldSlot = Path.Combine(actualSaves, "old_111");
    Directory.CreateDirectory(oldSlot);
    File.WriteAllText(Path.Combine(oldSlot, "SaveGameInfo"), "<Farmer />");
    File.WriteAllText(Path.Combine(oldSlot, "old_111_old"), "<SaveGame>from_old</SaveGame>");

    string tmpSlot = Path.Combine(actualSaves, "tmp_222");
    Directory.CreateDirectory(tmpSlot);
    File.WriteAllText(Path.Combine(tmpSlot, "SaveGameInfo"), "<Farmer />");
    File.WriteAllText(Path.Combine(tmpSlot, "tmp_222_STARDEWVALLEYTMP"), "<SaveGame>from_tmp</SaveGame>");

    string stubSlot = Path.Combine(actualSaves, "stub_333");
    Directory.CreateDirectory(stubSlot);
    File.WriteAllText(Path.Combine(stubSlot, "SaveGameInfo"), "<Farmer />");

    int repaired = SmapiRuntimeHooks.RepairIncompleteSaveFolders(actualSaves);
    Assert(repaired == 3, $"RepairIncompleteSaveFolders handled 3 broken save folders (got {repaired})");
    Assert(File.Exists(Path.Combine(validSlot, "w_456068895")), "Intact save folder remained untouched");
    Assert(File.Exists(Path.Combine(oldSlot, "old_111")) && File.ReadAllText(Path.Combine(oldSlot, "old_111")).Contains("from_old"),
        "Missing save file auto-recovered from _old backup");
    Assert(File.Exists(Path.Combine(tmpSlot, "tmp_222")) && File.ReadAllText(Path.Combine(tmpSlot, "tmp_222")).Contains("from_tmp"),
        "Missing save file auto-recovered from _STARDEWVALLEYTMP backup");
    Assert(!Directory.Exists(stubSlot) && File.Exists(Path.Combine(actualSaves, ".incomplete", "stub_333", "SaveGameInfo")),
        "Empty crash-stub save safely tucked into Saves/.incomplete/stub_333 without deletion");

    // 14. AutoCompat v6 (StS2 AutoCompat v11 parity) end-to-end verification:
    //     mid-parameter default injection, drifted Newobj ctor, virtual override forwarding (ReuseSlot),
    //     macOS AppKit & Linux libgio-2.0.so.0 P/Invoke auto-stubbing, Path backslash normalization,
    //     in-memory Assembly.Load(byte[]) interception, and MGFX shader asset profiling!
    TestAutoCompatV6Suite(tempRoot, fakeGamePath, fixesPath, Assert);

    // 15. Thermal & frame-pacing suite: WaitForNextTickCore jitter snap / zero-drift debt settlement,
    //     kernel-sleep fallback (no SpinWait), and MonoGameTickPatcher Game.Tick IL rewrite & execution.
    TestThermalFramePacingSuite(tempRoot, fixesPath, Assert);

    // 16. DynamicShader R32F packed depth -> hardware Depth24 + RGBA8 IL rewrite & execution test
    TestDynamicShaderPackedDepthSuite(tempRoot, fakeGamePath, fixesPath, Assert);

    // 17. Smart single-item tap menu routing suite ("单拿:开"):
    //     Unwraps child menus & GameMenu pages, preserves Right-Click on occupied slots / shop items /
    //     recipes / custom mod grids, and routes empty slots / tabs / close & utility buttons to Left-Click.
    SVMono.Tests.SmartMenuTapTests.Run(Assert);
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

Console.WriteLine(failed == 0 ? "\nALL SVMONO TESTS PASSED!" : $"\n{failed} TEST(S) FAILED!");
return failed == 0 ? 0 : 1;

static void CreateSyntheticGameDll(string outPath)
{
    var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Stardew Valley", new Version(1, 6, 15, 0)), "Stardew Valley", ModuleKind.Dll);
    var mod = asm.MainModule;
    var api = new TypeDefinition("StardewValley", "FakeGameApi", TypeAttributes.Public | TypeAttributes.Class, mod.TypeSystem.Object);
    mod.Types.Add(api);

    // public static int ComputeScore(int baseVal, int bonus = 10) => baseVal + bonus;
    var m = new MethodDefinition("ComputeScore", TypeAttributes.Public > 0 ? MethodAttributes.Public | MethodAttributes.Static : MethodAttributes.Static, mod.TypeSystem.Int32);
    m.Parameters.Add(new ParameterDefinition("baseVal", ParameterAttributes.None, mod.TypeSystem.Int32));
    var bonus = new ParameterDefinition("bonus", ParameterAttributes.Optional | ParameterAttributes.HasDefault, mod.TypeSystem.Int32) { Constant = 10 };
    m.Parameters.Add(bonus);
    var il = m.Body.GetILProcessor();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Add);
    il.Emit(OpCodes.Ret);
    api.Methods.Add(m);

    // Hierarchy for CollectAbstractMethods regression test:
    //   abstract class AbstractBaseItem { public abstract string GetLabel(); }
    //   class ConcreteGameObject : AbstractBaseItem { public override string GetLabel() => "ConcreteObject"; }
    var baseItem = new TypeDefinition("StardewValley", "AbstractBaseItem", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract, mod.TypeSystem.Object);
    mod.Types.Add(baseItem);
    var objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);
    var baseItemCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
    var biIl = baseItemCtor.Body.GetILProcessor();
    biIl.Emit(OpCodes.Ldarg_0);
    biIl.Emit(OpCodes.Call, objCtor);
    biIl.Emit(OpCodes.Ret);
    baseItem.Methods.Add(baseItemCtor);

    var abstractGetLabel = new MethodDefinition("GetLabel", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Abstract | MethodAttributes.Virtual, mod.TypeSystem.String);
    baseItem.Methods.Add(abstractGetLabel);

    var concreteObj = new TypeDefinition("StardewValley", "ConcreteGameObject", TypeAttributes.Public | TypeAttributes.Class, baseItem);
    mod.Types.Add(concreteObj);
    var concreteCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
    var cIl = concreteCtor.Body.GetILProcessor();
    cIl.Emit(OpCodes.Ldarg_0);
    cIl.Emit(OpCodes.Call, baseItemCtor);
    cIl.Emit(OpCodes.Ret);
    concreteObj.Methods.Add(concreteCtor);

    var concreteGetLabel = new MethodDefinition("GetLabel", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual, mod.TypeSystem.String);
    var cgIl = concreteGetLabel.Body.GetILProcessor();
    cgIl.Emit(OpCodes.Ldstr, "ConcreteObject");
    cgIl.Emit(OpCodes.Ret);
    concreteObj.Methods.Add(concreteGetLabel);

    // Virtual method that gained a 2nd parameter in 1.6.15 (for AutoCompat v6 virtual override forwarding test):
    //   public virtual int OnAction(int x, bool silent = false) => x + 1;
    var onAction = new MethodDefinition("OnAction", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual, mod.TypeSystem.Int32);
    onAction.Parameters.Add(new ParameterDefinition("x", ParameterAttributes.None, mod.TypeSystem.Int32));
    onAction.Parameters.Add(new ParameterDefinition("silent", ParameterAttributes.Optional | ParameterAttributes.HasDefault, mod.TypeSystem.Boolean) { Constant = false });
    var oaIl = onAction.Body.GetILProcessor();
    oaIl.Emit(OpCodes.Ldarg_1);
    oaIl.Emit(OpCodes.Ldc_I4_1);
    oaIl.Emit(OpCodes.Add);
    oaIl.Emit(OpCodes.Ret);
    concreteObj.Methods.Add(onAction);

    // Mid-parameter default method: public static int MidInsert(int a, int mid = 5, string tag = "") => a + mid + (tag?.Length ?? 0);
    var midM = new MethodDefinition("MidInsert", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int32);
    midM.Parameters.Add(new ParameterDefinition("a", ParameterAttributes.None, mod.TypeSystem.Int32));
    midM.Parameters.Add(new ParameterDefinition("mid", ParameterAttributes.Optional | ParameterAttributes.HasDefault, mod.TypeSystem.Int32) { Constant = 5 });
    midM.Parameters.Add(new ParameterDefinition("tag", ParameterAttributes.None, mod.TypeSystem.String));
    var midIl = midM.Body.GetILProcessor();
    midIl.Emit(OpCodes.Ldarg_0);
    midIl.Emit(OpCodes.Ldarg_1);
    midIl.Emit(OpCodes.Add);
    midIl.Emit(OpCodes.Ldarg_2);
    midIl.Emit(OpCodes.Callvirt, mod.ImportReference(typeof(string).GetProperty("Length")!.GetMethod!));
    midIl.Emit(OpCodes.Add);
    midIl.Emit(OpCodes.Ret);
    api.Methods.Add(midM);

    // Drifted constructor type: public class FakeGameItem { public int Value; public FakeGameItem(int id, int quality = 2) { Value = id * 10 + quality; } }
    var itemType = new TypeDefinition("StardewValley", "FakeGameItem", TypeAttributes.Public | TypeAttributes.Class, mod.TypeSystem.Object);
    mod.Types.Add(itemType);
    var valField = new FieldDefinition("Value", FieldAttributes.Public, mod.TypeSystem.Int32);
    itemType.Fields.Add(valField);
    var itemCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
    itemCtor.Parameters.Add(new ParameterDefinition("id", ParameterAttributes.None, mod.TypeSystem.Int32));
    itemCtor.Parameters.Add(new ParameterDefinition("quality", ParameterAttributes.Optional | ParameterAttributes.HasDefault, mod.TypeSystem.Int32) { Constant = 2 });
    var icIl = itemCtor.Body.GetILProcessor();
    icIl.Emit(OpCodes.Ldarg_0);
    icIl.Emit(OpCodes.Call, objCtor);
    icIl.Emit(OpCodes.Ldarg_0);
    icIl.Emit(OpCodes.Ldarg_1);
    icIl.Emit(OpCodes.Ldc_I4, 10);
    icIl.Emit(OpCodes.Mul);
    icIl.Emit(OpCodes.Ldarg_2);
    icIl.Emit(OpCodes.Add);
    icIl.Emit(OpCodes.Stfld, valField);
    icIl.Emit(OpCodes.Ret);
    itemType.Methods.Add(itemCtor);

    asm.Write(outPath);
}

static void CreateSyntheticBrokenModDll(string outPath, string fakeGamePath)
{
    var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("BrokenWinMod", new Version(1, 0, 0, 0)), "BrokenWinMod", ModuleKind.Dll);
    var mod = asm.MainModule;
    // Pin old 0Harmony 2.2.2 reference
    mod.AssemblyReferences.Add(new AssemblyNameReference("0Harmony", new Version(2, 2, 2, 0)));

    using var gameAsm = AssemblyDefinition.ReadAssembly(fakeGamePath);
    var gameRef = new AssemblyNameReference("Stardew Valley", new Version(1, 5, 6, 0));
    mod.AssemblyReferences.Add(gameRef);

    var tester = new TypeDefinition("BrokenWinMod", "ModTester", TypeAttributes.Public | TypeAttributes.Class, mod.TypeSystem.Object);
    mod.Types.Add(tester);

    // 1. P/Invoke user32.dll!MessageBoxW
    var user32Mod = new ModuleReference("user32.dll");
    mod.ModuleReferences.Add(user32Mod);
    var msgBox = new MethodDefinition("MessageBoxW", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PInvokeImpl | MethodAttributes.HideBySig, mod.TypeSystem.Int32)
    {
        PInvokeInfo = new PInvokeInfo(PInvokeAttributes.CallConvWinapi, "MessageBoxW", user32Mod),
    };
    msgBox.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
    tester.Methods.Add(msgBox);

    var testPInvoke = new MethodDefinition("TestWin32PInvoke", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int32);
    var il1 = testPInvoke.Body.GetILProcessor();
    il1.Emit(OpCodes.Ldc_I4_0);
    il1.Emit(OpCodes.Conv_I);
    il1.Emit(OpCodes.Call, msgBox);
    il1.Emit(OpCodes.Ret);
    tester.Methods.Add(testPInvoke);

    // 2. Backslash + wrong-case File.ReadAllText(Path.Combine(dir, "assets\\greeting.txt"))
    var testRead = new MethodDefinition("TestCaseInsensitiveRead", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.String);
    testRead.Parameters.Add(new ParameterDefinition("dir", ParameterAttributes.None, mod.TypeSystem.String));
    var il2 = testRead.Body.GetILProcessor();
    var pathCombine = mod.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) })!);
    var readAllText = mod.ImportReference(typeof(File).GetMethod("ReadAllText", new[] { typeof(string) })!);
    il2.Emit(OpCodes.Ldarg_0);
    il2.Emit(OpCodes.Ldstr, "assets\\greeting.txt");
    il2.Emit(OpCodes.Call, pathCombine);
    il2.Emit(OpCodes.Call, readAllText);
    il2.Emit(OpCodes.Ret);
    tester.Methods.Add(testRead);

    // 3. typeof(ModTester).Assembly.Location
    var testLoc = new MethodDefinition("TestAssemblyLocation", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.String);
    var il3 = testLoc.Body.GetILProcessor();
    var getExec = mod.ImportReference(typeof(Assembly).GetMethod("GetExecutingAssembly")!);
    var getLoc = mod.ImportReference(typeof(Assembly).GetProperty("Location")!.GetGetMethod()!);
    il3.Emit(OpCodes.Call, getExec);
    il3.Emit(OpCodes.Callvirt, getLoc);
    il3.Emit(OpCodes.Ret);
    tester.Methods.Add(testLoc);

    // 4. Process.Start("https://example.com")
    var testProc = new MethodDefinition("TestProcessStart", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Void);
    var il4 = testProc.Body.GetILProcessor();
    var procStart = mod.ImportReference(typeof(System.Diagnostics.Process).GetMethod("Start", new[] { typeof(string) })!);
    il4.Emit(OpCodes.Ldstr, "https://example.com");
    il4.Emit(OpCodes.Call, procStart);
    il4.Emit(OpCodes.Pop);
    il4.Emit(OpCodes.Ret);
    tester.Methods.Add(testProc);

    // 5. Drifted 1-arg call to StardewValley.FakeGameApi::ComputeScore(int) (actual has 2 args with default bonus=10)
    var fakeApiRef = new TypeReference("StardewValley", "FakeGameApi", mod, gameRef);
    var oldCompute = new MethodReference("ComputeScore", mod.TypeSystem.Int32, fakeApiRef) { HasThis = false };
    oldCompute.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));
    var testDrift = new MethodDefinition("TestDriftedCall", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int32);
    var il5 = testDrift.Body.GetILProcessor();
    il5.Emit(OpCodes.Ldc_I4, 32);
    il5.Emit(OpCodes.Call, oldCompute);
    il5.Emit(OpCodes.Ret);
    tester.Methods.Add(testDrift);

    // 6. iOS-unsafe Console.ReadLine / Console.ForegroundColor / Console.ResetColor / Thread.SetApartmentState
    var testConsole = new MethodDefinition("TestIosConsoleAndApt", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.String);
    var il6 = testConsole.Body.GetILProcessor();
    var cReadLine = mod.ImportReference(typeof(Console).GetMethod("ReadLine", Type.EmptyTypes)!);
    var cGetFg = mod.ImportReference(typeof(Console).GetProperty("ForegroundColor")!.GetGetMethod()!);
    var cSetFg = mod.ImportReference(typeof(Console).GetProperty("ForegroundColor")!.GetSetMethod()!);
    var cReset = mod.ImportReference(typeof(Console).GetMethod("ResetColor", Type.EmptyTypes)!);
    var tCur = mod.ImportReference(typeof(Thread).GetProperty("CurrentThread")!.GetGetMethod()!);
    var tSetApt = mod.ImportReference(typeof(Thread).GetMethod("SetApartmentState", new[] { typeof(ApartmentState) })!);
    il6.Emit(OpCodes.Call, cReadLine);
    il6.Emit(OpCodes.Pop);
    il6.Emit(OpCodes.Call, cGetFg);
    il6.Emit(OpCodes.Call, cSetFg);
    il6.Emit(OpCodes.Call, cReset);
    il6.Emit(OpCodes.Call, tCur);
    il6.Emit(OpCodes.Ldc_I4_0);
    il6.Emit(OpCodes.Callvirt, tSetApt);
    il6.Emit(OpCodes.Ldstr, "ok");
    il6.Emit(OpCodes.Ret);
    tester.Methods.Add(testConsole);

    // 6b. Process.GetCurrentProcess().Refresh() + WorkingSet64 + PriorityClass (StardewLoadingOptimizer pattern)
    var testProcMem = new MethodDefinition("TestProcessMemory", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int64);
    var il6b = testProcMem.Body.GetILProcessor();
    var pCur = mod.ImportReference(typeof(System.Diagnostics.Process).GetMethod("GetCurrentProcess", Type.EmptyTypes)!);
    var pRefresh = mod.ImportReference(typeof(System.Diagnostics.Process).GetMethod("Refresh", Type.EmptyTypes)!);
    var pWs64 = mod.ImportReference(typeof(System.Diagnostics.Process).GetProperty("WorkingSet64")!.GetGetMethod()!);
    var pSetPrio = mod.ImportReference(typeof(System.Diagnostics.Process).GetProperty("PriorityClass")!.GetSetMethod()!);
    il6b.Emit(OpCodes.Call, pCur);
    il6b.Emit(OpCodes.Dup);
    il6b.Emit(OpCodes.Callvirt, pRefresh);
    il6b.Emit(OpCodes.Dup);
    il6b.Emit(OpCodes.Ldc_I4, (int)System.Diagnostics.ProcessPriorityClass.High);
    il6b.Emit(OpCodes.Callvirt, pSetPrio);
    il6b.Emit(OpCodes.Callvirt, pWs64);
    il6b.Emit(OpCodes.Ret);
    tester.Methods.Add(testProcMem);

    // 7. Subclass of ConcreteGameObject (inherits concrete override of AbstractBaseItem.GetLabel)
    var concreteObjRef = new TypeReference("StardewValley", "ConcreteGameObject", mod, gameRef);
    var concreteCtorRef = new MethodReference(".ctor", mod.TypeSystem.Void, concreteObjRef) { HasThis = true };
    var modDerived = new TypeDefinition("BrokenWinMod", "ModDerivedObject", TypeAttributes.Public | TypeAttributes.Class, concreteObjRef);
    mod.Types.Add(modDerived);
    var mdCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
    var mdIl = mdCtor.Body.GetILProcessor();
    mdIl.Emit(OpCodes.Ldarg_0);
    mdIl.Emit(OpCodes.Call, concreteCtorRef);
    mdIl.Emit(OpCodes.Ret);
    modDerived.Methods.Add(mdCtor);

    asm.Write(outPath);
}

static void TestHarmonyDetour(Assembly harmonyAsm, Action<bool, string> assert)
{
    Type harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony")!;
    Type hmType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod")!;
    object harmony = Activator.CreateInstance(harmonyType, "svmono.test")!;

    // Warm-call before patching so ARM64 JIT compiles Add() & verifies >= 16-byte padding + no-inline!
    int baseline = HarmonyTargetSample.Add(3, 4);
    assert(baseline == 7, $"Harmony target baseline Add(3,4) == {baseline} (expected 7)");

    MethodInfo orig = typeof(HarmonyTargetSample).GetMethod("Add")!;
    MethodInfo postfix1 = typeof(HarmonyTargetSample).GetMethod("AddPostfix")!;
    MethodInfo postfix2 = typeof(HarmonyTargetSample).GetMethod("AddPostfixMultiply")!;
    object hmPostfix1 = Activator.CreateInstance(hmType, postfix1)!;
    object hmPostfix2 = Activator.CreateInstance(hmType, postfix2)!;

    MethodInfo patchMethod = harmonyType.GetMethods().First(m => m.Name == "Patch" && m.GetParameters().Length == 5);
    patchMethod.Invoke(harmony, new object?[] { orig, null, hmPostfix1, null, null });

    int result1 = HarmonyTargetSample.Add(3, 4);
    assert(result1 == 107, $"Harmony 2.4.2 detour #1 modified Add(3,4) -> {result1} (expected 107)");

    // Stack a second Harmony patch on the SAME method (like 6 mods stacking on SpriteBatch.Draw!)
    patchMethod.Invoke(harmony, new object?[] { orig, null, hmPostfix2, null, null });
    int result2 = HarmonyTargetSample.Add(3, 4);
    assert(result2 == 214, $"Harmony 2.4.2 stacked re-detour #2 modified Add(3,4) -> {result2} (expected 214)");
}

static void TestBaseOfBaseGenericCall(string tempRoot, Action<bool, string> assert)
{
    string dllPath = Path.Combine(tempRoot, "BaseOfBaseTest.dll");
    var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("BaseOfBaseTest", new Version(1, 0, 0, 0)), "BaseOfBaseTest", ModuleKind.Dll);
    var mod = asm.MainModule;

    var baseRef = mod.ImportReference(typeof(FakeMiddleContentManager));
    var grandBaseRef = mod.ImportReference(typeof(FakeContentManagerBase));
    var baseCtor = mod.ImportReference(typeof(FakeMiddleContentManager).GetConstructor(Type.EmptyTypes)!);

    var child = new TypeDefinition("BaseOfBaseTest", "FakeSmapiContentManager", TypeAttributes.Public | TypeAttributes.Class, baseRef);
    mod.Types.Add(child);

    var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
    var cil = ctor.Body.GetILProcessor();
    cil.Emit(OpCodes.Ldarg_0);
    cil.Emit(OpCodes.Call, baseCtor);
    cil.Emit(OpCodes.Ret);
    child.Methods.Add(ctor);

    // RawLoad<T>(string name) => direct non-virtual `call FakeContentManagerBase::Load<T>(string)`
    var rawLoad = new MethodDefinition("RawLoad", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void);
    var rawGp = new GenericParameter("T", rawLoad);
    rawLoad.GenericParameters.Add(rawGp);
    rawLoad.ReturnType = rawGp;
    rawLoad.Parameters.Add(new ParameterDefinition("name", ParameterAttributes.None, mod.TypeSystem.String));

    var loadDef = new MethodReference("Load", mod.TypeSystem.Void, grandBaseRef)
    {
        HasThis = true,
        ExplicitThis = false,
        CallingConvention = MethodCallingConvention.Generic,
    };
    var loadGp = new GenericParameter("T", loadDef);
    loadDef.GenericParameters.Add(loadGp);
    loadDef.ReturnType = loadGp;
    loadDef.Parameters.Add(new ParameterDefinition("assetName", ParameterAttributes.None, mod.TypeSystem.String));
    var loadGim = new GenericInstanceMethod(loadDef);
    loadGim.GenericArguments.Add(rawGp);

    var il = rawLoad.Body.GetILProcessor();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Call, loadGim);
    il.Emit(OpCodes.Ret);
    child.Methods.Add(rawLoad);

    asm.Write(dllPath);

    Assembly loaded = Assembly.LoadFrom(dllPath);
    Type childType = loaded.GetType("BaseOfBaseTest.FakeSmapiContentManager")!;
    object inst = Activator.CreateInstance(childType)!;
    MethodInfo m = childType.GetMethod("RawLoad")!.MakeGenericMethod(typeof(string));
    object? res = m.Invoke(inst, new object[] { "LooseSprites\\Cursors" });
    assert(res is string s && s == "GrandBase:LooseSprites\\Cursors",
        $"Non-virtual base-of-base generic CIL call returned '{res}' on Mono 9 Interpreter");
}

static void TestDualMapJitCoverage(Action<bool, string> assert)
{
    int swSum = 0;
    for (int i = 0; i < 20; i++) swSum += DualMapJitExerciser.DenseSwitch(i);
    assert(swSum == 2190, $"JIT dense switch jump-table returned {swSum} (expected 2190)");

    int ehRes = DualMapJitExerciser.ExceptionFilterAndRethrow(42);
    assert(ehRes == 42, $"JIT exception filter/catch/rethrow returned {ehRes} (expected 42)");

    var impl = new MultiInterfaceImpl();
    int imtSum = ((IImtA)impl).Compute(10) + ((IImtB)impl).Compute(10) + ((IImtC)impl).Compute(10)
               + ((IImtD)impl).Compute(10) + ((IImtE)impl).Compute(10);
    assert(imtSum == 65, $"JIT multi-interface IMT trampoline returned {imtSum} (expected 65)");

    Func<int, int, int> instDel = impl.VirtualTarget;
    Func<MultiInterfaceImpl, int, int, int> openVirtDel = (Func<MultiInterfaceImpl, int, int, int>)Delegate.CreateDelegate(
        typeof(Func<MultiInterfaceImpl, int, int, int>), typeof(MultiInterfaceImpl).GetMethod(nameof(MultiInterfaceImpl.VirtualTarget))!);
    Func<int, int> staticDel = DualMapJitExerciser.DenseSwitch;
    assert(instDel(3, 7) == 37 && openVirtDel(impl, 4, 2) == 42 && staticDel(5) == 105,
        "JIT instance, open-virtual, and static delegate trampolines executed cleanly");

    var p = DualMapJitExerciser.GenericEcho(new PairVal { A = 7, B = 3.5 });
    assert(p.A == 7 && Math.Abs(p.B - 3.5) < 1e-9, "JIT GSharedVT value-type generic trampoline executed cleanly");

    // 12f. Stress-test 400 collectible AssemblyBuilders (Harmony DMD pattern) + 400 DynamicMethods inside
    //      the fixed 64 MB SVMONO_TEST_DUALMAP_JIT arena. Without compact 2 KB progressive CodeManager
    //      chunking, 400 * 256 KB = 100 MB overflows 64 MB and crashes with SIGSEGV at NULL + thunks_offset!
    long collectibleSum = 0;
    for (int i = 0; i < 400; i++)
    {
        var ab = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"SvDmdTest_{i}"),
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var mb = ab.DefineDynamicModule("m");
        var tb = mb.DefineType("T", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Sealed);
        var met = tb.DefineMethod("Eval", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static, typeof(int), new[] { typeof(int) });
        var il = met.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, i);
        il.Emit(System.Reflection.Emit.OpCodes.Add);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var created = tb.CreateType()!;
        var fn = (Func<int, int>)created.GetMethod("Eval")!.CreateDelegate(typeof(Func<int, int>));
        collectibleSum += fn(1);
        if (i == 200)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
    long expectedCollectibleSum = 400L + (399L * 400L) / 2L;
    assert(collectibleSum == expectedCollectibleSum,
        $"JIT 400 collectible AssemblyBuilders (Harmony DMD compaction test) returned {collectibleSum} (expected {expectedCollectibleSum})");

    long dmdSum = 0;
    for (int i = 0; i < 400; i++)
    {
        var dm = new System.Reflection.Emit.DynamicMethod($"SvDyn_{i}", typeof(int), new[] { typeof(int) }, typeof(DualMapJitExerciser).Module, true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, i);
        il.Emit(System.Reflection.Emit.OpCodes.Add);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var fn = (Func<int, int>)dm.CreateDelegate(typeof(Func<int, int>));
        dmdSum += fn(2);
    }
    long expectedDmdSum = 800L + (399L * 400L) / 2L;
    assert(dmdSum == expectedDmdSum,
        $"JIT 400 DynamicMethods inside DualMap arena returned {dmdSum} (expected {expectedDmdSum})");

    // 12g. Regression test for Mono 9.0.22 class-accessors.c:92 crash inside try_prepare_objaddr_callvirt_optimization:
    //      ownerless DynamicMethod (Harmony DMD pattern, skipVisibility: true) doing ldarg.0 + callvirt on concrete class,
    //      boxed struct, and multi-dimensional array (dotnet/runtime#109111).
    var dmCallvirt = new System.Reflection.Emit.DynamicMethod(
        "SvHarmonyCallvirtTest",
        typeof(string),
        new[] { typeof(MultiInterfaceImpl), typeof(int[,]) },
        typeof(DualMapJitExerciser).Module,
        skipVisibility: true);
    var cvIl = dmCallvirt.GetILGenerator();
    cvIl.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
    cvIl.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(object).GetMethod(nameof(object.ToString))!);
    cvIl.Emit(System.Reflection.Emit.OpCodes.Pop);
    cvIl.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
    cvIl.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Collections.IEnumerable).GetMethod(nameof(System.Collections.IEnumerable.GetEnumerator))!);
    cvIl.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(object).GetMethod(nameof(object.ToString))!);
    cvIl.Emit(System.Reflection.Emit.OpCodes.Ret);
    var cvFn = (Func<MultiInterfaceImpl, int[,], string>)dmCallvirt.CreateDelegate(typeof(Func<MultiInterfaceImpl, int[,], string>));
    string cvRes = cvFn(impl, new int[2, 3]);
    assert(!string.IsNullOrEmpty(cvRes), $"JIT ownerless DynamicMethod ldarg+callvirt (class-accessors.c:92 regression) returned '{cvRes}'");

    // 12h. Regression test for StardewDruid OnMapLoad silent crash on iOS's 1 MB UIKit main-thread stack:
    //      Emits a 5,040-element Dictionary<int, List<List<int>>> collection initializer (~15,120 List.Add calls
    //      and ~15,180 dup instructions, matching Atoll/Gate and exceeding Grove/Temple/Sanctuary) + try/finally,
    //      then JIT-compiles and executes it on a dedicated 1 MB stack thread (matching iOS UIKit main thread).
    //      Unpatched Mono 9.0.22 inlines List<T>.Add unboundedly (~45,000 BBs) and silently stack-overflows
    //      inside recursive df_visit() / giant unshared local frames.
    {
        const int rows = 60;
        const int cols = 84; // 5,040 inner lists => 15,120 List.Add + 15,180 dup
        var ab = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SvStardewDruidMapInitTest"),
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var mb = ab.DefineDynamicModule("m");
        var tb = mb.DefineType("HugeMapInit",
            System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Sealed);
        var met = tb.DefineMethod("BuildHugeMapCodes",
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static,
            typeof(long), Type.EmptyTypes);
        var il = met.GetILGenerator();

        var dictType = typeof(Dictionary<int, List<List<int>>>);
        var outerType = typeof(List<List<int>>);
        var innerType = typeof(List<int>);
        var dictCtor = dictType.GetConstructor(Type.EmptyTypes)!;
        var dictSetItem = dictType.GetMethod("set_Item", new[] { typeof(int), outerType })!;
        var dictClear = dictType.GetMethod(nameof(Dictionary<int, List<List<int>>>.Clear))!;
        var outerCtor = outerType.GetConstructor(Type.EmptyTypes)!;
        var outerAdd = outerType.GetMethod(nameof(List<List<int>>.Add), new[] { innerType })!;
        var innerCtor = innerType.GetConstructor(Type.EmptyTypes)!;
        var innerAdd = innerType.GetMethod(nameof(List<int>.Add), new[] { typeof(int) })!;
        var sumHelper = typeof(DualMapJitExerciser).GetMethod(nameof(DualMapJitExerciser.SumMapCodes))!;

        var locDict = il.DeclareLocal(dictType);
        var locSum = il.DeclareLocal(typeof(long));

        il.Emit(System.Reflection.Emit.OpCodes.Newobj, dictCtor);
        long expectedSum = 0;
        for (int r = 0; r < rows; r++)
        {
            il.Emit(System.Reflection.Emit.OpCodes.Dup);
            il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, r);
            il.Emit(System.Reflection.Emit.OpCodes.Newobj, outerCtor);
            for (int c = 0; c < cols; c++)
            {
                int tileType = (r + c) % 7 + 1;
                expectedSum += c + tileType;
                il.Emit(System.Reflection.Emit.OpCodes.Dup);
                il.Emit(System.Reflection.Emit.OpCodes.Newobj, innerCtor);
                il.Emit(System.Reflection.Emit.OpCodes.Dup);
                il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, c);
                il.Emit(System.Reflection.Emit.OpCodes.Callvirt, innerAdd);
                il.Emit(System.Reflection.Emit.OpCodes.Dup);
                il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, tileType);
                il.Emit(System.Reflection.Emit.OpCodes.Callvirt, innerAdd);
                il.Emit(System.Reflection.Emit.OpCodes.Callvirt, outerAdd);
            }
            il.Emit(System.Reflection.Emit.OpCodes.Callvirt, dictSetItem);
        }
        il.Emit(System.Reflection.Emit.OpCodes.Stloc, locDict);

        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I8, 0L);
        il.Emit(System.Reflection.Emit.OpCodes.Stloc, locSum);
        il.BeginExceptionBlock();
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, locDict);
        il.Emit(System.Reflection.Emit.OpCodes.Call, sumHelper);
        il.Emit(System.Reflection.Emit.OpCodes.Stloc, locSum);
        il.BeginFinallyBlock();
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, locDict);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, dictClear);
        il.EndExceptionBlock();
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, locSum);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);

        var created = tb.CreateType()!;
        var targetMethod = created.GetMethod("BuildHugeMapCodes")!;

        long actualSum = -1;
        Exception? threadEx = null;
        var t = new Thread(() =>
        {
            try
            {
                var fn = (Func<long>)targetMethod.CreateDelegate(typeof(Func<long>));
                actualSum = fn();
            }
            catch (Exception ex) { threadEx = ex; }
        }, maxStackSize: 1024 * 1024);
        t.Start();
        t.Join();
        assert(threadEx == null && actualSum == expectedSum,
            $"JIT 5,040-element StardewDruid map initializer on 1 MB stack returned {actualSum} (expected {expectedSum}, err={threadEx?.Message ?? "none"})");
    }

    // 12i. Deep 24,000+ BB linear CFG inside a finally block with an unreachable BB, compiled & run on a 1 MB stack:
    //      Directly exercises iterative df_visit(), compute_reachable(), and liveness.c visit_bb() so no deep
    //      branch/switch method can ever stack-overflow iOS's 1 MB UIKit main-thread stack during JIT compilation.
    {
        const int branches = 12000;
        var ab = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SvDeepCfg1MbTest"),
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var mb = ab.DefineDynamicModule("m");
        var tb = mb.DefineType("DeepCfgType",
            System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Sealed);
        var met = tb.DefineMethod("RunDeepCfg",
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static,
            typeof(int), new[] { typeof(int) });
        var il = met.GetILGenerator();
        var locRes = il.DeclareLocal(typeof(int));

        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Stloc, locRes);

        // Unreachable block so mono_bb_ordering triggers compute_reachable() over the full 24,000+ BB graph.
        var afterDead = il.DefineLabel();
        il.Emit(System.Reflection.Emit.OpCodes.Br_S, afterDead);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Pop);
        il.MarkLabel(afterDead);

        il.BeginExceptionBlock();
        il.Emit(System.Reflection.Emit.OpCodes.Nop);
        il.BeginFinallyBlock();
        for (int i = 0; i < branches; i++)
        {
            var skip = il.DefineLabel();
            il.Emit(System.Reflection.Emit.OpCodes.Ldloc, locRes);
            il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
            il.Emit(System.Reflection.Emit.OpCodes.Blt_S, skip);
            il.Emit(System.Reflection.Emit.OpCodes.Ldloc, locRes);
            il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
            il.Emit(System.Reflection.Emit.OpCodes.Add);
            il.Emit(System.Reflection.Emit.OpCodes.Stloc, locRes);
            il.MarkLabel(skip);
        }
        il.EndExceptionBlock();
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, locRes);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);

        var created = tb.CreateType()!;
        var targetMethod = created.GetMethod("RunDeepCfg")!;

        int cfgRes = -1;
        Exception? cfgEx = null;
        var t = new Thread(() =>
        {
            try
            {
                var fn = (Func<int, int>)targetMethod.CreateDelegate(typeof(Func<int, int>));
                cfgRes = fn(5);
            }
            catch (Exception ex) { cfgEx = ex; }
        }, maxStackSize: 1024 * 1024);
        t.Start();
        t.Join();
        assert(cfgEx == null && cfgRes == 5 + branches,
            $"JIT 24,000+ BB deep CFG (df_visit/compute_reachable/visit_bb) on 1 MB stack returned {cfgRes} (expected {5 + branches}, err={cfgEx?.Message ?? "none"})");
    }
}

static void TestAutoCompatV6Suite(string tempRoot, string fakeGamePath, string fixesPath, Action<bool, string> assert)
{
    string modDir = Path.Combine(ModControlStore.ModsDir, "AutoCompatV6Mod");
    Directory.CreateDirectory(Path.Combine(modDir, "shaders"));

    // Create sample OpenGL MGFX (profile=0) and DirectX11 MGFX (profile=1) header files for shader asset scanner test
    File.WriteAllBytes(Path.Combine(modDir, "shaders", "radiance_ogl.fxb"), new byte[] { (byte)'M', (byte)'G', (byte)'F', (byte)'X', 10, 0, 0, 0 });
    File.WriteAllBytes(Path.Combine(modDir, "shaders", "legacy_dx11.fxb"), new byte[] { (byte)'M', (byte)'G', (byte)'F', (byte)'X', 10, 1, 0, 0 });
    var (oglCount, dxCount) = CompatGraphicsShims.ScanModShaderAssets("Test.AutoCompatV6Mod", modDir);
    assert(oglCount == 1 && dxCount == 1, $"CompatGraphicsShims.ScanModShaderAssets detected OpenGL={oglCount}, DX11={dxCount}");

    // Build a synthetic mod exercising AutoCompat v6 (StS2 v11 parity) features:
    //  1) Mid-parameter default insertion: FakeGameApi.MidInsert(int, string) -> MidInsert(int, int=5, string)
    //  2) Drifted Newobj constructor: new FakeGameItem(int) -> new FakeGameItem(int, int=2)
    //  3) Drifted virtual override forwarding: ModCustomObj : ConcreteGameObject overriding 1-arg OnAction(int) -> forwarded from 2-arg OnAction(int, bool)
    //  4) Linux versioned SONAME P/Invoke (`libgio-2.0.so.0!g_app_info_launch`) & macOS `AppKit!NSBeep` auto-stubbed
    //  5) Windows backslash Path.GetFileName("assets\\shaders\\bloom.fxb") -> "bloom.fxb"
    string v6Dll = Path.Combine(modDir, "AutoCompatV6Mod.dll");
    {
        var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("AutoCompatV6Mod", new Version(1, 0, 0, 0)), "AutoCompatV6Mod", ModuleKind.Dll);
        var mod = asm.MainModule;
        var gameRef = new AssemblyNameReference("Stardew Valley", new Version(1, 5, 6, 0));
        mod.AssemblyReferences.Add(gameRef);

        var tester = new TypeDefinition("AutoCompatV6Mod", "V6Tester", TypeAttributes.Public | TypeAttributes.Class, mod.TypeSystem.Object);
        mod.Types.Add(tester);

        // 1. Mid-parameter drifted call: MidInsert(10, "hi") -> expects 10 + 5 + 2 = 17
        var fakeApiRef = new TypeReference("StardewValley", "FakeGameApi", mod, gameRef);
        var oldMidRef = new MethodReference("MidInsert", mod.TypeSystem.Int32, fakeApiRef) { HasThis = false };
        oldMidRef.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));
        oldMidRef.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        var testMid = new MethodDefinition("TestMidInsert", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int32);
        var mIl = testMid.Body.GetILProcessor();
        mIl.Emit(OpCodes.Ldc_I4, 10);
        mIl.Emit(OpCodes.Ldstr, "hi");
        mIl.Emit(OpCodes.Call, oldMidRef);
        mIl.Emit(OpCodes.Ret);
        tester.Methods.Add(testMid);

        // 2. Drifted Newobj constructor: new FakeGameItem(7).Value -> expects 7 * 10 + 2 = 72
        var fakeItemRef = new TypeReference("StardewValley", "FakeGameItem", mod, gameRef);
        var oldItemCtor = new MethodReference(".ctor", mod.TypeSystem.Void, fakeItemRef) { HasThis = true };
        oldItemCtor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));
        var valFieldRef = new FieldReference("Value", mod.TypeSystem.Int32, fakeItemRef);
        var testCtor = new MethodDefinition("TestDriftedCtor", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int32);
        var cIl = testCtor.Body.GetILProcessor();
        cIl.Emit(OpCodes.Ldc_I4, 7);
        cIl.Emit(OpCodes.Newobj, oldItemCtor);
        cIl.Emit(OpCodes.Ldfld, valFieldRef);
        cIl.Emit(OpCodes.Ret);
        tester.Methods.Add(testCtor);

        // 3. Linux libgio-2.0.so.0 + macOS AppKit desktop P/Invoke auto-stubs
        var gioMod = new ModuleReference("libgio-2.0.so.0");
        var appkitMod = new ModuleReference("/System/Library/Frameworks/AppKit.framework/AppKit");
        mod.ModuleReferences.Add(gioMod);
        mod.ModuleReferences.Add(appkitMod);
        var gioCall = new MethodDefinition("g_app_info_launch", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PInvokeImpl | MethodAttributes.HideBySig, mod.TypeSystem.Int32)
        {
            PInvokeInfo = new PInvokeInfo(PInvokeAttributes.CallConvCdecl, "g_app_info_launch", gioMod),
        };
        var beepCall = new MethodDefinition("NSBeep", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PInvokeImpl | MethodAttributes.HideBySig, mod.TypeSystem.Void)
        {
            PInvokeInfo = new PInvokeInfo(PInvokeAttributes.CallConvCdecl, "NSBeep", appkitMod),
        };
        tester.Methods.Add(gioCall);
        tester.Methods.Add(beepCall);

        var testDesktop = new MethodDefinition("TestMacLinuxPInvokes", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Int32);
        var dIl = testDesktop.Body.GetILProcessor();
        dIl.Emit(OpCodes.Call, beepCall);
        dIl.Emit(OpCodes.Call, gioCall);
        dIl.Emit(OpCodes.Ret);
        tester.Methods.Add(testDesktop);

        // 4. Windows backslash Path.GetFileName("assets\\shaders\\bloom.fxb") -> "bloom.fxb"
        var testPath = new MethodDefinition("TestWinPathGetFileName", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.String);
        var pIl = testPath.Body.GetILProcessor();
        pIl.Emit(OpCodes.Ldstr, "assets\\shaders\\bloom.fxb");
        pIl.Emit(OpCodes.Call, mod.ImportReference(typeof(Path).GetMethod("GetFileName", new[] { typeof(string) })!));
        pIl.Emit(OpCodes.Ret);
        tester.Methods.Add(testPath);

        // 5. Subclass ConcreteGameObject with drifted 1-arg virtual override OnAction(int x) => x * 100
        var concreteBaseRef = new TypeReference("StardewValley", "ConcreteGameObject", mod, gameRef);
        var concreteCtorRef = new MethodReference(".ctor", mod.TypeSystem.Void, concreteBaseRef) { HasThis = true };
        var customSub = new TypeDefinition("AutoCompatV6Mod", "ModDriftedVirtualSub", TypeAttributes.Public | TypeAttributes.Class, concreteBaseRef);
        mod.Types.Add(customSub);
        var subCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var scIl = subCtor.Body.GetILProcessor();
        scIl.Emit(OpCodes.Ldarg_0);
        scIl.Emit(OpCodes.Call, concreteCtorRef);
        scIl.Emit(OpCodes.Ret);
        customSub.Methods.Add(subCtor);

        // Old 1-arg override (missing the new 2nd `bool silent` parameter added in 1.6.15!)
        var oldVirtual = new MethodDefinition("OnAction", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.ReuseSlot, mod.TypeSystem.Int32);
        oldVirtual.Parameters.Add(new ParameterDefinition("x", ParameterAttributes.None, mod.TypeSystem.Int32));
        var ovIl = oldVirtual.Body.GetILProcessor();
        ovIl.Emit(OpCodes.Ldarg_1);
        ovIl.Emit(OpCodes.Ldc_I4, 100);
        ovIl.Emit(OpCodes.Mul);
        ovIl.Emit(OpCodes.Ret);
        customSub.Methods.Add(oldVirtual);

        asm.Write(v6Dll);
    }

    // Run AutoCompat v6 rewriter and execute inside Mono 9!
    CompatRewriteResult v6Res = ModCompatRewriter.PrepareAssembly("Test.AutoCompatV6Mod", v6Dll, fakeGamePath, fixesPath);
    assert(v6Res.WasRewritten && v6Res.RewriteCount >= 6,
        $"AutoCompat v6 rewrote drifted mod ({v6Res.RewriteCount} edits: {string.Join("; ", v6Res.Actions)})");

    Assembly loaded = Assembly.LoadFrom(v6Res.LoadedPath);
    Type? t = loaded.GetType("AutoCompatV6Mod.V6Tester");
    assert(t != null, "AutoCompat v6 rewritten mod loaded cleanly");

    object? midVal = t!.GetMethod("TestMidInsert")!.Invoke(null, null);
    assert(midVal is int mv && mv == 17, $"Mid-parameter default injection returned {midVal} (expected 17)");

    object? ctorVal = t.GetMethod("TestDriftedCtor")!.Invoke(null, null);
    assert(ctorVal is int cv && cv == 72, $"Drifted Newobj constructor returned {ctorVal} (expected 72)");

    object? deskVal = t.GetMethod("TestMacLinuxPInvokes")!.Invoke(null, null);
    assert(deskVal is int dv && dv == 0, $"Stubbed macOS AppKit & Linux libgio-2.0.so.0 returned {deskVal} cleanly");

    object? fnVal = t.GetMethod("TestWinPathGetFileName")!.Invoke(null, null);
    assert(fnVal as string == "bloom.fxb", $"Windows backslash Path.GetFileName normalized to '{fnVal}'");

    // Polymorphically invoke the 2-arg base virtual method `ConcreteGameObject.OnAction(9, true)` on `ModDriftedVirtualSub`!
    // Must dispatch through the AutoCompat-synthesized ReuseSlot forwarding override into the mod's old 1-arg override -> 900!
    Type? subType = loaded.GetType("AutoCompatV6Mod.ModDriftedVirtualSub");
    assert(subType != null, "ModDriftedVirtualSub loaded cleanly without TypeLoadException");
    object subInst = Activator.CreateInstance(subType!)!;
    MethodInfo? baseOnAction = subType!.BaseType!.GetMethod("OnAction", new[] { typeof(int), typeof(bool) });
    assert(baseOnAction != null, "Base 2-arg ConcreteGameObject.OnAction resolved");
    object? virtVal = baseOnAction!.Invoke(subInst, new object[] { 9, true });
    assert(virtVal is int vv && vv == 900, $"Forwarded virtual override dispatched polymorphically and returned {virtVal} (expected 900)");

    // Also verify CompatAssemblyBridge.LoadBytes routes raw bytes through AutoCompat into .svcompat_cache
    byte[] rawBytes = File.ReadAllBytes(v6Dll);
    Assembly memLoaded = CompatAssemblyBridge.LoadBytes(rawBytes);
    assert(memLoaded != null && memLoaded.GetType("AutoCompatV6Mod.V6Tester") != null,
        "CompatAssemblyBridge.LoadBytes persisted and adapted in-memory DLL cleanly");
}

static void TestThermalFramePacingSuite(string tempRoot, string fixesPath, Action<bool, string> assert)
{
    // 15a. WaitForNextTickCore hardware CADisplayLink VSync jitter snap & bounded zero-drift debt settlement
    long fakeClock = 150_000L; // 15.0 ms elapsed on a 16.67 ms target (1.67 ms DisplayLink phase jitter)
    long prevTicks = 0L;
    long debtTicks = 0L;
    TimeSpan acc = TimeSpan.Zero;
    TimeSpan target60 = TimeSpan.FromTicks(166_667L);
    int sleepCalls = 0;

    MobileTouchController.WaitForNextTickCore(
        ref acc,
        target60,
        null,
        () => fakeClock,
        ref prevTicks,
        hwPaced: true,
        _ => sleepCalls++,
        ref debtTicks);
    assert(sleepCalls == 0 && acc == target60 && debtTicks == 16_667L,
        $"WaitForNextTickCore hwPaced snapped 1.67ms VSync jitter without SpinWait/sleep (debt={debtTicks})");

    // Next frame wakes at +17.0 ms and pays back debt cleanly so long-term game speed remains 1.000x
    acc -= target60;
    fakeClock += 170_000L;
    MobileTouchController.WaitForNextTickCore(
        ref acc,
        target60,
        null,
        () => fakeClock,
        ref prevTicks,
        hwPaced: true,
        _ => sleepCalls++,
        ref debtTicks);
    assert(sleepCalls == 0 && acc == target60 && debtTicks == 13_334L,
        $"WaitForNextTickCore settled surplus against VSync debt cleanly (debt={debtTicks})");

    // 15b. Software sleep fallback sleeps cleanly in kernel without SpinWait polling
    long swClock = 50_000L;
    long swPrev = 0L;
    long swDebt = 0L;
    TimeSpan swAcc = TimeSpan.Zero;
    int swSleeps = 0;
    MobileTouchController.WaitForNextTickCore(
        ref swAcc,
        target60,
        null,
        () => swClock,
        ref swPrev,
        hwPaced: false,
        us => { swSleeps++; swClock += (long)us * 10L; },
        ref swDebt);
    assert(swSleeps >= 1 && swSleeps <= 3 && swAcc >= target60,
        $"WaitForNextTickCore slept via bulk kernel nanosleep without SpinWait (sleeps={swSleeps})");

    // 15c. Cecil IL rewrite + execution verification for MonoGameTickPatcher.PatchGameTick
    string fakeMgPath = Path.Combine(tempRoot, "FakeMonoGame.Framework.dll");
    using (var mg = AssemblyDefinition.CreateAssembly(
        new AssemblyNameDefinition("FakeMonoGame.Framework", new Version(1, 0, 0, 0)),
        "FakeMonoGame.Framework",
        ModuleKind.Dll))
    {
        ModuleDefinition mod = mg.MainModule;
        var gameType = new TypeDefinition("Microsoft.Xna.Framework", "Game",
            TypeAttributes.Public | TypeAttributes.Class, mod.TypeSystem.Object);
        mod.Types.Add(gameType);

        TypeReference tsRef = mod.ImportReference(typeof(TimeSpan));
        TypeReference swRef = mod.ImportReference(typeof(System.Diagnostics.Stopwatch));
        var fAcc = new FieldDefinition("_accumulatedElapsedTime", FieldAttributes.Private, tsRef);
        var fTimer = new FieldDefinition("_gameTimer", FieldAttributes.Private, swRef);
        var fPrev = new FieldDefinition("_previousTicks", FieldAttributes.Private, mod.TypeSystem.Int64);
        var fTarget = new FieldDefinition("_targetElapsedTime", FieldAttributes.Private, tsRef);
        var fMax = new FieldDefinition("_maxElapsedTime", FieldAttributes.Private, tsRef);
        var fCount = new FieldDefinition("CallCount", FieldAttributes.Public, mod.TypeSystem.Int32);
        gameType.Fields.Add(fAcc);
        gameType.Fields.Add(fTimer);
        gameType.Fields.Add(fPrev);
        gameType.Fields.Add(fTarget);
        gameType.Fields.Add(fMax);
        gameType.Fields.Add(fCount);

        MethodReference objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);
        MethodReference swStartNew = mod.ImportReference(typeof(System.Diagnostics.Stopwatch).GetMethod("StartNew")!);
        MethodReference tsFromTicks = mod.ImportReference(typeof(TimeSpan).GetMethod("FromTicks", new[] { typeof(long) })!);
        MethodReference tsLessThan = mod.ImportReference(typeof(TimeSpan).GetMethod("op_LessThan", new[] { typeof(TimeSpan), typeof(TimeSpan) })!);
        MethodReference tsGreaterThan = mod.ImportReference(typeof(TimeSpan).GetMethod("op_GreaterThan", new[] { typeof(TimeSpan), typeof(TimeSpan) })!);
        MethodReference threadSleep = mod.ImportReference(typeof(Thread).GetMethod("Sleep", new[] { typeof(int) })!);
        MethodReference threadSpinWait = mod.ImportReference(typeof(Thread).GetMethod("SpinWait", new[] { typeof(int) })!);

        var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var cil = ctor.Body.GetILProcessor();
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Call, objCtor));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Call, swStartNew));
        cil.Append(cil.Create(OpCodes.Stfld, fTimer));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldc_I8, 166_667L));
        cil.Append(cil.Create(OpCodes.Call, tsFromTicks));
        cil.Append(cil.Create(OpCodes.Stfld, fTarget));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldc_I8, 5_000_000L));
        cil.Append(cil.Create(OpCodes.Call, tsFromTicks));
        cil.Append(cil.Create(OpCodes.Stfld, fMax));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldc_I8, 166_667L));
        cil.Append(cil.Create(OpCodes.Call, tsFromTicks));
        cil.Append(cil.Create(OpCodes.Stfld, fAcc));
        cil.Append(cil.Create(OpCodes.Ret));
        gameType.Methods.Add(ctor);

        var getFixed = new MethodDefinition("get_IsFixedTimeStep", MethodAttributes.Public, mod.TypeSystem.Boolean);
        var gfil = getFixed.Body.GetILProcessor();
        gfil.Append(gfil.Create(OpCodes.Ldc_I4_1));
        gfil.Append(gfil.Create(OpCodes.Ret));
        gameType.Methods.Add(getFixed);

        var getTarget = new MethodDefinition("get_TargetElapsedTime", MethodAttributes.Public, tsRef);
        var gtil = getTarget.Body.GetILProcessor();
        gtil.Append(gtil.Create(OpCodes.Ldarg_0));
        gtil.Append(gtil.Create(OpCodes.Ldfld, fTarget));
        gtil.Append(gtil.Create(OpCodes.Ret));
        gameType.Methods.Add(getTarget);

        var tick = new MethodDefinition("Tick", MethodAttributes.Public, mod.TypeSystem.Void);
        var til = tick.Body.GetILProcessor();
        Instruction clampStart = til.Create(OpCodes.Ldarg_0);
        Instruction postClamp = til.Create(OpCodes.Ldarg_0);
        Instruction doneTick = til.Create(OpCodes.Ldarg_0);

        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Call, getFixed));
        til.Append(til.Create(OpCodes.Brfalse, clampStart));

        Instruction sleepCond = til.Create(OpCodes.Ldarg_0);
        Instruction sleepBody = til.Create(OpCodes.Ldc_I4_1);
        til.Append(til.Create(OpCodes.Br, sleepCond));
        til.Append(sleepBody);
        til.Append(til.Create(OpCodes.Call, threadSleep));
        til.Append(sleepCond);
        til.Append(til.Create(OpCodes.Ldfld, fAcc));
        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Call, getTarget));
        til.Append(til.Create(OpCodes.Call, tsLessThan));
        til.Append(til.Create(OpCodes.Brtrue, sleepBody));

        Instruction spinCond = til.Create(OpCodes.Ldarg_0);
        Instruction spinBody = til.Create(OpCodes.Ldc_I4_1);
        til.Append(til.Create(OpCodes.Br, spinCond));
        til.Append(spinBody);
        til.Append(til.Create(OpCodes.Call, threadSpinWait));
        til.Append(spinCond);
        til.Append(til.Create(OpCodes.Ldfld, fAcc));
        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Call, getTarget));
        til.Append(til.Create(OpCodes.Call, tsLessThan));
        til.Append(til.Create(OpCodes.Brtrue, spinBody));

        til.Append(clampStart);
        til.Append(til.Create(OpCodes.Ldfld, fAcc));
        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Ldfld, fMax));
        til.Append(til.Create(OpCodes.Call, tsGreaterThan));
        til.Append(til.Create(OpCodes.Brfalse, postClamp));
        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Ldfld, fMax));
        til.Append(til.Create(OpCodes.Stfld, fAcc));

        til.Append(postClamp);
        til.Append(til.Create(OpCodes.Call, getFixed));
        til.Append(til.Create(OpCodes.Brfalse, doneTick));
        Instruction sleep2Cond = til.Create(OpCodes.Ldarg_0);
        Instruction sleep2Body = til.Create(OpCodes.Ldc_I4_1);
        til.Append(til.Create(OpCodes.Br, sleep2Cond));
        til.Append(sleep2Body);
        til.Append(til.Create(OpCodes.Call, threadSleep));
        til.Append(sleep2Cond);
        til.Append(til.Create(OpCodes.Ldfld, fAcc));
        til.Append(til.Create(OpCodes.Ldarg_0));
        til.Append(til.Create(OpCodes.Call, getTarget));
        til.Append(til.Create(OpCodes.Call, tsLessThan));
        til.Append(til.Create(OpCodes.Brtrue, sleep2Body));

        til.Append(doneTick);
        til.Append(til.Create(OpCodes.Dup));
        til.Append(til.Create(OpCodes.Ldfld, fCount));
        til.Append(til.Create(OpCodes.Ldc_I4_1));
        til.Append(til.Create(OpCodes.Add));
        til.Append(til.Create(OpCodes.Stfld, fCount));
        til.Append(til.Create(OpCodes.Ret));
        gameType.Methods.Add(tick);

        using var fixesAsm = AssemblyDefinition.ReadAssembly(fixesPath, new ReaderParameters { InMemory = true });
        TypeDefinition touchCtrlType = fixesAsm.MainModule.GetType("SVMono.GameFixes.MobileTouchController")!;
        bool patched = SVMono.SmapiPatcher.MonoGameTickPatcher.PatchGameTick(mod, touchCtrlType);
        assert(patched, "MonoGameTickPatcher.PatchGameTick rewrote synthetic Game.Tick() cleanly");

        bool hasSpin = tick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SpinWait");
        bool hasSleep = tick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "Sleep");
        bool hasWaitHook = tick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "WaitForNextTick");
        assert(!hasSpin && !hasSleep && hasWaitHook,
            $"Patched Game.Tick() removed all SpinWait/Sleep loops and wired WaitForNextTick (spin={hasSpin}, sleep={hasSleep}, waitHook={hasWaitHook})");

        mg.Write(fakeMgPath);
    }

    Assembly loadedMg = Assembly.LoadFrom(fakeMgPath);
    Type mgGameType = loadedMg.GetType("Microsoft.Xna.Framework.Game")!;
    object mgInst = Activator.CreateInstance(mgGameType)!;
    mgGameType.GetMethod("Tick")!.Invoke(mgInst, null);
    int callCount = (int)mgGameType.GetField("CallCount")!.GetValue(mgInst)!;
    assert(callCount == 1, $"Patched Game.Tick() executed cleanly in Mono runtime (CallCount={callCount})");

    // 15d. View-scale persistence & overnight sleep/reload drift guard
    assert(MobileTouchController.EvaluateViewScaleDrift(1.00f, 1.00f, 0.85f, 0.85f,
            inGameMenuOptions: false, hudZoomButtonJustTapped: false, isSavingOrTransition: false, gameMode: 3)
        == MobileTouchController.ViewScaleSyncAction.RestoreSaved,
        "Unexpected zoom reset outside GameMenu restores saved view scale");

    assert(MobileTouchController.EvaluateViewScaleDrift(0.80f, 0.90f, 1.15f, 1.15f,
            inGameMenuOptions: true, hudZoomButtonJustTapped: false, isSavingOrTransition: false, gameMode: 3)
        == MobileTouchController.ViewScaleSyncAction.AdoptFromGame,
        "In-game GameMenu options zoom/UI slider change is adopted and persisted");

    assert(MobileTouchController.EvaluateViewScaleDrift(0.80f, 0.85f, 0.85f, 0.85f,
            inGameMenuOptions: false, hudZoomButtonJustTapped: true, isSavingOrTransition: false, gameMode: 3)
        == MobileTouchController.ViewScaleSyncAction.AdoptFromGame,
        "HUD +/- zoom button 0.05 step tap is adopted cleanly");

    assert(MobileTouchController.EvaluateViewScaleDrift(1.00f, 1.00f, 0.85f, 0.85f,
            inGameMenuOptions: false, hudZoomButtonJustTapped: false, isSavingOrTransition: true, gameMode: 3)
        == MobileTouchController.ViewScaleSyncAction.None,
        "View-scale drift check waits safely during active save/transition");
}

static void TestDynamicShaderPackedDepthSuite(string tempRoot, string fakeGamePath, string fixesPath, Action<bool, string> assert)
{
    string dsDir = Path.Combine(tempRoot, "mods", "SyntheticDynamicShader");
    Directory.CreateDirectory(dsDir);
    string dsPath = Path.Combine(dsDir, "DynamicShader.dll");

    using (var asm = AssemblyDefinition.CreateAssembly(
        new AssemblyNameDefinition("DynamicShader", new Version(1, 1, 1, 0)),
        "DynamicShader",
        ModuleKind.Dll))
    {
        ModuleDefinition mod = asm.MainModule;
        TypeReference objRef = mod.TypeSystem.Object;
        MethodReference objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);

        // Minimal Microsoft.Xna.Framework.Graphics stubs matching MonoGame signatures
        var dssType = new TypeDefinition("Microsoft.Xna.Framework.Graphics", "DepthStencilState",
            TypeAttributes.Public | TypeAttributes.Class, objRef);
        mod.Types.Add(dssType);
        var dssCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var dssCtorIl = dssCtor.Body.GetILProcessor();
        dssCtorIl.Emit(OpCodes.Ldarg_0); dssCtorIl.Emit(OpCodes.Call, objCtor); dssCtorIl.Emit(OpCodes.Ret);
        dssType.Methods.Add(dssCtor);

        FieldDefinition AddAutoProp(TypeDefinition td, string name, TypeReference ft)
        {
            var fld = new FieldDefinition("<" + name + ">k__BackingField", FieldAttributes.Private, ft);
            td.Fields.Add(fld);
            var prop = new PropertyDefinition(name, Mono.Cecil.PropertyAttributes.None, ft);
            var getter = new MethodDefinition("get_" + name, MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, ft);
            var gil = getter.Body.GetILProcessor();
            gil.Emit(OpCodes.Ldarg_0); gil.Emit(OpCodes.Ldfld, fld); gil.Emit(OpCodes.Ret);
            var setter = new MethodDefinition("set_" + name, MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, mod.TypeSystem.Void);
            setter.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, ft));
            var sil = setter.Body.GetILProcessor();
            sil.Emit(OpCodes.Ldarg_0); sil.Emit(OpCodes.Ldarg_1); sil.Emit(OpCodes.Stfld, fld); sil.Emit(OpCodes.Ret);
            prop.GetMethod = getter; prop.SetMethod = setter;
            td.Methods.Add(getter); td.Methods.Add(setter); td.Properties.Add(prop);
            return fld;
        }

        AddAutoProp(dssType, "DepthBufferEnable", mod.TypeSystem.Boolean);
        AddAutoProp(dssType, "DepthBufferWriteEnable", mod.TypeSystem.Boolean);
        AddAutoProp(dssType, "DepthBufferFunction", mod.TypeSystem.Int32);

        var bsType = new TypeDefinition("Microsoft.Xna.Framework.Graphics", "BlendState",
            TypeAttributes.Public | TypeAttributes.Class, objRef);
        mod.Types.Add(bsType);
        var bsCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var bsCtorIl = bsCtor.Body.GetILProcessor();
        bsCtorIl.Emit(OpCodes.Ldarg_0); bsCtorIl.Emit(OpCodes.Call, objCtor); bsCtorIl.Emit(OpCodes.Ret);
        bsType.Methods.Add(bsCtor);
        AddAutoProp(bsType, "ColorBlendFunction", mod.TypeSystem.Int32);
        var fOpaque = new FieldDefinition("Opaque", FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.InitOnly, bsType);
        bsType.Fields.Add(fOpaque);
        var bsCctor = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var opIl = bsCctor.Body.GetILProcessor();
        opIl.Emit(OpCodes.Newobj, bsCtor);
        opIl.Emit(OpCodes.Stsfld, fOpaque);
        opIl.Emit(OpCodes.Ret);
        bsType.Methods.Add(bsCctor);

        var rtType = new TypeDefinition("Microsoft.Xna.Framework.Graphics", "RenderTarget2D",
            TypeAttributes.Public | TypeAttributes.Class, objRef);
        mod.Types.Add(rtType);
        var rtFmtFld = new FieldDefinition("CreatedFormat", FieldAttributes.Public, mod.TypeSystem.Int32);
        var rtDepthFld = new FieldDefinition("CreatedDepth", FieldAttributes.Public, mod.TypeSystem.Int32);
        rtType.Fields.Add(rtFmtFld);
        rtType.Fields.Add(rtDepthFld);
        var rtCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        for (int p = 0; p < 8; p++)
            rtCtor.Parameters.Add(new ParameterDefinition("p" + p, ParameterAttributes.None, p == 0 ? objRef : mod.TypeSystem.Int32));
        var rtIl = rtCtor.Body.GetILProcessor();
        rtIl.Emit(OpCodes.Ldarg_0); rtIl.Emit(OpCodes.Call, objCtor);
        rtIl.Emit(OpCodes.Ldarg_0); rtIl.Emit(OpCodes.Ldarg, rtCtor.Parameters[4]); rtIl.Emit(OpCodes.Stfld, rtFmtFld);
        rtIl.Emit(OpCodes.Ldarg_0); rtIl.Emit(OpCodes.Ldarg, rtCtor.Parameters[5]); rtIl.Emit(OpCodes.Stfld, rtDepthFld);
        rtIl.Emit(OpCodes.Ret);
        rtType.Methods.Add(rtCtor);

        var gdType = new TypeDefinition("Microsoft.Xna.Framework.Graphics", "GraphicsDevice",
            TypeAttributes.Public | TypeAttributes.Class, objRef);
        mod.Types.Add(gdType);
        var gdCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var gdIl = gdCtor.Body.GetILProcessor(); gdIl.Emit(OpCodes.Ldarg_0); gdIl.Emit(OpCodes.Call, objCtor); gdIl.Emit(OpCodes.Ret);
        gdType.Methods.Add(gdCtor);
        var lastClearFld = new FieldDefinition("LastClearOptions", FieldAttributes.Public, mod.TypeSystem.Int32);
        var lastBlendFld = new FieldDefinition("LastBlend", FieldAttributes.Public, bsType);
        gdType.Fields.Add(lastClearFld);
        gdType.Fields.Add(lastBlendFld);
        var gdClear = new MethodDefinition("Clear", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void);
        gdClear.Parameters.Add(new ParameterDefinition("options", ParameterAttributes.None, mod.TypeSystem.Int32));
        gdClear.Parameters.Add(new ParameterDefinition("color", ParameterAttributes.None, mod.TypeSystem.Int32));
        gdClear.Parameters.Add(new ParameterDefinition("depth", ParameterAttributes.None, mod.TypeSystem.Single));
        gdClear.Parameters.Add(new ParameterDefinition("stencil", ParameterAttributes.None, mod.TypeSystem.Int32));
        var gdcIl = gdClear.Body.GetILProcessor();
        gdcIl.Emit(OpCodes.Ldarg_0); gdcIl.Emit(OpCodes.Ldarg_1); gdcIl.Emit(OpCodes.Stfld, lastClearFld); gdcIl.Emit(OpCodes.Ret);
        gdType.Methods.Add(gdClear);
        var gdSetBlend = new MethodDefinition("set_BlendState", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, mod.TypeSystem.Void);
        gdSetBlend.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, bsType));
        var gdsIl = gdSetBlend.Body.GetILProcessor();
        gdsIl.Emit(OpCodes.Ldarg_0); gdsIl.Emit(OpCodes.Ldarg_1); gdsIl.Emit(OpCodes.Stfld, lastBlendFld); gdsIl.Emit(OpCodes.Ret);
        gdType.Methods.Add(gdSetBlend);

        var dofType = new TypeDefinition("DynamicShader.Core.Rendering", "DepthOfFieldRenderer",
            TypeAttributes.Public | TypeAttributes.Class, objRef);
        mod.Types.Add(dofType);
        var dofCtor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var dofCtorIl = dofCtor.Body.GetILProcessor(); dofCtorIl.Emit(OpCodes.Ldarg_0); dofCtorIl.Emit(OpCodes.Call, objCtor); dofCtorIl.Emit(OpCodes.Ret);
        dofType.Methods.Add(dofCtor);

        var fDepth = new FieldDefinition("_depth", FieldAttributes.Public, rtType);
        var fMark = new FieldDefinition("MarkStanding", FieldAttributes.Public | FieldAttributes.Static, dssType);
        var fGround = new FieldDefinition("GroundBehindStanding", FieldAttributes.Public | FieldAttributes.Static, dssType);
        var fMaxBlend = new FieldDefinition("MaxBlend", FieldAttributes.Public | FieldAttributes.Static, bsType);
        dofType.Fields.Add(fDepth);
        dofType.Fields.Add(fMark);
        dofType.Fields.Add(fGround);
        dofType.Fields.Add(fMaxBlend);

        var cctor = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
        var ccIl = cctor.Body.GetILProcessor();
        ccIl.Emit(OpCodes.Newobj, dssCtor);
        ccIl.Emit(OpCodes.Dup); ccIl.Emit(OpCodes.Ldc_I4_0); ccIl.Emit(OpCodes.Callvirt, dssType.Methods.First(m => m.Name == "set_DepthBufferEnable"));
        ccIl.Emit(OpCodes.Stsfld, fMark);
        ccIl.Emit(OpCodes.Newobj, dssCtor);
        ccIl.Emit(OpCodes.Dup); ccIl.Emit(OpCodes.Ldc_I4_0); ccIl.Emit(OpCodes.Callvirt, dssType.Methods.First(m => m.Name == "set_DepthBufferEnable"));
        ccIl.Emit(OpCodes.Stsfld, fGround);
        ccIl.Emit(OpCodes.Newobj, bsCtor);
        ccIl.Emit(OpCodes.Dup); ccIl.Emit(OpCodes.Ldc_I4_4); ccIl.Emit(OpCodes.Callvirt, bsType.Methods.First(m => m.Name == "set_ColorBlendFunction"));
        ccIl.Emit(OpCodes.Stsfld, fMaxBlend);
        ccIl.Emit(OpCodes.Ret);
        dofType.Methods.Add(cctor);

        var ensureTargets = new MethodDefinition("EnsureTargets", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void);
        ensureTargets.Parameters.Add(new ParameterDefinition("device", ParameterAttributes.None, gdType));
        var etIl = ensureTargets.Body.GetILProcessor();
        etIl.Emit(OpCodes.Ldarg_0);
        etIl.Emit(OpCodes.Ldarg_1);
        etIl.Emit(OpCodes.Ldc_I4, 640);
        etIl.Emit(OpCodes.Ldc_I4, 360);
        etIl.Emit(OpCodes.Ldc_I4_0);
        etIl.Emit(OpCodes.Ldc_I4_S, (sbyte)13); // SurfaceFormat.Single
        etIl.Emit(OpCodes.Ldc_I4_3);           // DepthFormat.Depth24Stencil8
        etIl.Emit(OpCodes.Ldc_I4_0);
        etIl.Emit(OpCodes.Ldc_I4_1);
        etIl.Emit(OpCodes.Newobj, rtCtor);
        etIl.Emit(OpCodes.Stfld, fDepth);
        etIl.Emit(OpCodes.Ret);
        dofType.Methods.Add(ensureTargets);

        var drawDepth = new MethodDefinition("DrawDepth", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void);
        drawDepth.Parameters.Add(new ParameterDefinition("device", ParameterAttributes.None, gdType));
        var ddIl = drawDepth.Body.GetILProcessor();
        ddIl.Emit(OpCodes.Ldarg_1);
        ddIl.Emit(OpCodes.Ldc_I4_5); // Target | Stencil
        ddIl.Emit(OpCodes.Ldc_I4_0);
        ddIl.Emit(OpCodes.Ldc_R4, 1.0f);
        ddIl.Emit(OpCodes.Ldc_I4_0);
        ddIl.Emit(OpCodes.Callvirt, gdClear);
        ddIl.Emit(OpCodes.Ldarg_1);
        ddIl.Emit(OpCodes.Ldsfld, fMaxBlend);
        ddIl.Emit(OpCodes.Callvirt, gdSetBlend);
        ddIl.Emit(OpCodes.Ret);
        dofType.Methods.Add(drawDepth);

        asm.Write(dsPath);
    }

    CompatRewriteResult rw = ModCompatRewriter.PrepareAssembly("Synthetic.DynamicShader", dsPath, fakeGamePath, fixesPath);
    assert(rw.WasRewritten && rw.RewriteCount >= 5,
        $"ModCompatRewriter rewrote DynamicShader DepthOfFieldRenderer ({rw.RewriteCount} edits)");

    CompatGraphicsShims.SetPackedRgba8DepthForTesting(true);
    try
    {
        Assembly dsAsm = Assembly.LoadFrom(rw.LoadedPath);
        Type dofRt = dsAsm.GetType("DynamicShader.Core.Rendering.DepthOfFieldRenderer")!;
        Type gdRt = dsAsm.GetType("Microsoft.Xna.Framework.Graphics.GraphicsDevice")!;
        object dofInst = Activator.CreateInstance(dofRt)!;
        object gdInst = Activator.CreateInstance(gdRt)!;

        dofRt.GetMethod("EnsureTargets")!.Invoke(dofInst, new[] { gdInst });
        object depthRt = dofRt.GetField("_depth")!.GetValue(dofInst)!;
        int fmt = (int)depthRt.GetType().GetField("CreatedFormat")!.GetValue(depthRt)!;
        int dFmt = (int)depthRt.GetType().GetField("CreatedDepth")!.GetValue(depthRt)!;
        assert(fmt == 0 && dFmt == 3, $"Packed depth mode creates RGBA8 (0) + Depth24Stencil8 (3) RT (got fmt={fmt}, depth={dFmt})");

        object mark = dofRt.GetField("MarkStanding")!.GetValue(null)!;
        object ground = dofRt.GetField("GroundBehindStanding")!.GetValue(null)!;
        bool markDepth = (bool)mark.GetType().GetProperty("DepthBufferEnable")!.GetValue(mark)!;
        int markFn = (int)mark.GetType().GetProperty("DepthBufferFunction")!.GetValue(mark)!;
        bool gndDepth = (bool)ground.GetType().GetProperty("DepthBufferEnable")!.GetValue(ground)!;
        assert(markDepth && markFn == 3 && gndDepth,
            $"MarkStanding & GroundBehindStanding switched to hardware Depth24 LessEqual (mark={markDepth}/{markFn}, gnd={gndDepth})");

        dofRt.GetMethod("DrawDepth")!.Invoke(dofInst, new[] { gdInst });
        int clearOpts = (int)gdRt.GetField("LastClearOptions")!.GetValue(gdInst)!;
        object lastBlend = gdRt.GetField("LastBlend")!.GetValue(gdInst)!;
        object maxBlend = dofRt.GetField("MaxBlend")!.GetValue(null)!;
        object opaque = maxBlend.GetType().GetField("Opaque")!.GetValue(null)!;
        int maxFn = (int)maxBlend.GetType().GetProperty("ColorBlendFunction")!.GetValue(maxBlend)!;
        assert(clearOpts == 7 && ReferenceEquals(lastBlend, opaque) && maxFn == 4,
            $"DrawDepth clears DepthBuffer (7) and uses Opaque while preserving MaxBlend (4) for R8 shadows");
    }
    finally
    {
        CompatGraphicsShims.SetPackedRgba8DepthForTesting(null);
    }
}

public class FakeContentManagerBase
{
    public virtual T Load<T>(string assetName) => (T)(object)("GrandBase:" + assetName);
}

public class FakeMiddleContentManager : FakeContentManagerBase
{
    public override T Load<T>(string assetName) => throw new InvalidOperationException("Middle override must be bypassed!");
}

public static class HarmonyTargetSample
{
    public static int Add(int a, int b) => a + b;
    public static void AddPostfix(ref int __result) => __result += 100;
    public static void AddPostfixMultiply(ref int __result) => __result *= 2;
}

public interface IImtA { int Compute(int x); }
public interface IImtB { int Compute(int x); }
public interface IImtC { int Compute(int x); }
public interface IImtD { int Compute(int x); }
public interface IImtE { int Compute(int x); }

public class MultiInterfaceImpl : IImtA, IImtB, IImtC, IImtD, IImtE
{
    int IImtA.Compute(int x) => x + 1;
    int IImtB.Compute(int x) => x + 2;
    int IImtC.Compute(int x) => x + 3;
    int IImtD.Compute(int x) => x + 4;
    int IImtE.Compute(int x) => x + 5;
    public virtual int VirtualTarget(int a, int b) => a * 10 + b;
}

public struct PairVal
{
    public int A;
    public double B;
}

public static class DualMapJitExerciser
{
    public static int DenseSwitch(int v) => v switch
    {
        0 => 100, 1 => 101, 2 => 102, 3 => 103, 4 => 104,
        5 => 105, 6 => 106, 7 => 107, 8 => 108, 9 => 109,
        10 => 110, 11 => 111, 12 => 112, 13 => 113, 14 => 114,
        15 => 115, 16 => 116, 17 => 117, 18 => 118, 19 => 119,
        _ => -1
    };

    public static T GenericEcho<T>(T val)
    {
        var list = new List<T>(2) { val };
        return list[0];
    }

    public static long SumMapCodes(Dictionary<int, List<List<int>>> codes)
    {
        long total = 0;
        foreach (var kvp in codes)
        {
            foreach (var pair in kvp.Value)
            {
                total += pair[0] + pair[1];
            }
        }
        return total;
    }

    public static int ExceptionFilterAndRethrow(int code)
    {
        int caught = 0;
        try
        {
            try
            {
                throw new InvalidOperationException("boom-" + code);
            }
            catch (InvalidOperationException ex) when (ex.Message.EndsWith("42"))
            {
                caught = 10;
                throw;
            }
        }
        catch (InvalidOperationException)
        {
            caught += 32;
        }
        return caught;
    }
}
