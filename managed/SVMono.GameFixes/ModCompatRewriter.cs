using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace SVMono.GameFixes;

public sealed class CompatRewriteResult
{
    public string LoadedPath { get; set; } = "";
    public bool WasRewritten { get; set; }
    public bool FromCache { get; set; }
    public int RewriteCount { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

/// <summary>
/// On-device Mono.Cecil pre-load auto-compatibility & self-healing engine for Stardew Valley 1.6.15 SMAPI mods.
/// Rewrites mod assemblies into Documents/mods/.svcompat_cache/ so:
///   1) Mono 9 interpreter sees them under /Documents/mods/ (enabling IsDynamicCodeCompiled=true + C drift adapter);
///   2) Windows desktop P/Invokes (user32/winmm/shell32/dwmapi/gdi32/Imm32/kernel32 console) are safely stubbed;
///   3) Backslash paths & APFS case-sensitive file IO are transparently fixed via CompatFileIo;
///   4) Assembly.Location / CodeBase / Module.FullyQualifiedName still return the original mod folder;
///   5) 0Harmony version pins (2.0/2.1/2.2/2.3) are unified to our interpreter-patched 0Harmony 2.4.2;
///   6) Process.Start & TextCopy clipboard calls route safely to UIKit;
///   7) Broken overrides / missing abstract members / drifted game calls are adapted automatically.
/// </summary>
public static class ModCompatRewriter
{
    public const int EngineVersion = 5;

    private static readonly object GameModuleSync = new();
    private static ModuleDefinition? cachedGameModule;
    private static string cachedGameHash = "nogame";
    private static string? cachedGamePath;

    private static readonly HashSet<string> SafeDesktopPInvokeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "user32", "winmm", "shell32", "dwmapi", "gdi32", "uxtheme", "shlwapi",
        "advapi32", "comdlg32", "ole32", "oleaut32", "psapi", "dbghelp", "imm32",
        "xinput1_4", "xinput1_3", "xinput9_1_0", "steam_api64", "galaxy64",
    };

    private static readonly HashSet<string> SafeKernel32Stubs = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetConsoleWindow", "AllocConsole", "FreeConsole", "AttachConsole",
        "SetConsoleTitleA", "SetConsoleTitleW", "SetConsoleOutputCP", "SetConsoleCP",
        "GetStdHandle", "SetConsoleMode", "GetConsoleMode",
        "OutputDebugStringA", "OutputDebugStringW", "SetProcessDpiAwareness",
        "SetProcessDpiAwarenessContext", "GetTickCount", "GetTickCount64",
        "SetDllDirectoryW", "SetDllDirectoryA",
    };

    private static readonly HashSet<string> KnownGoodNativeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "__Internal", "SVMono", "libcoreclr", "c", "libc", "objc", "libobjc", "System", "libSystem",
        "libdl", "libdl.so.2", "dl", "SDL2", "libSDL2-2.0.0.dylib", "openal", "soft_oal", "libopenal.1.dylib",
        "liblwjgl_lz4", "libSkiaSharp", "SkiaSharp",
        "libSystem.Native", "libSystem.IO.Compression.Native", "libSystem.Security.Cryptography.Native.Apple",
        "libmonosgen-2.0",
    };

    public static CompatRewriteResult PrepareAssembly(
        string modId,
        string sourceDllPath,
        string? gameDllPath = null,
        string? fixesDllPath = null,
        string? cacheRootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDllPath) || !File.Exists(sourceDllPath))
            return new CompatRewriteResult { LoadedPath = sourceDllPath };

        byte[] raw = File.ReadAllBytes(sourceDllPath);
        return PrepareCore(modId, sourceDllPath, raw, forceWriteIntoModsCache: true, gameDllPath, fixesDllPath, cacheRootOverride);
    }

    public static CompatRewriteResult PrepareAssemblyFromBytes(
        string modId,
        string originalDllPath,
        byte[] assemblyBytes,
        string? gameDllPath = null,
        string? fixesDllPath = null,
        string? cacheRootOverride = null)
    {
        return PrepareCore(modId, originalDllPath, assemblyBytes, forceWriteIntoModsCache: true, gameDllPath, fixesDllPath, cacheRootOverride);
    }

    private static CompatRewriteResult PrepareCore(
        string modId,
        string originalDllPath,
        byte[] rawBytes,
        bool forceWriteIntoModsCache,
        string? gameDllPath,
        string? fixesDllPath,
        string? cacheRootOverride)
    {
        var result = new CompatRewriteResult { LoadedPath = originalDllPath };
        if (rawBytes == null || rawBytes.Length == 0)
            return result;

        bool autoCompat = ModControlStore.IsAutoCompatEnabled || cacheRootOverride != null;
        string fileName = string.IsNullOrWhiteSpace(originalDllPath) ? "mod.dll" : Path.GetFileName(originalDllPath);
        string safeMod = SanitizePathSegment(string.IsNullOrWhiteSpace(modId) ? Path.GetFileNameWithoutExtension(fileName) : modId);

        try
        {
            string resolvedGamePath = ResolveGameDllPath(gameDllPath);
            string resolvedFixesPath = ResolveFixesDllPath(fixesDllPath);
            EnsureGameModuleLoaded(resolvedGamePath);

            string modHash = Convert.ToHexString(SHA256.HashData(rawBytes)).Substring(0, 16).ToLowerInvariant();
            string cacheKey = $"{modHash}_{cachedGameHash}_e{EngineVersion}_{(autoCompat ? "ac1" : "ac0")}";
            string cacheRoot = cacheRootOverride ?? ModControlStore.CompatCacheDir;
            string cacheDir = Path.Combine(cacheRoot, safeMod, cacheKey);
            string cachedDll = Path.Combine(cacheDir, fileName);
            string cachedMeta = cachedDll + ".compat.json";

            if (File.Exists(cachedMeta) && File.Exists(cachedDll))
            {
                try
                {
                    CompatRewriteResult? saved = JsonSerializer.Deserialize<CompatRewriteResult>(File.ReadAllText(cachedMeta));
                    if (saved != null)
                    {
                        saved.LoadedPath = cachedDll;
                        saved.FromCache = true;
                        CompatAssemblyBridge.RegisterAdaptedPath(originalDllPath, cachedDll);
                        return saved;
                    }
                }
                catch
                {
                    // Rebuild on corrupt metadata.
                }
            }

            Directory.CreateDirectory(cacheDir);
            string tempOut = cachedDll + ".tmp";

            if (!autoCompat || !File.Exists(resolvedFixesPath))
            {
                // Even if AutoCompat is toggled off, write into Documents/mods/.svcompat_cache/
                // so Mono 9 sees the image under /Documents/mods/ when SMAPI pre-rewrote bytes.
                if (forceWriteIntoModsCache)
                {
                    File.WriteAllBytes(tempOut, rawBytes);
                    File.Move(tempOut, cachedDll, overwrite: true);
                    CompatAssemblyBridge.RegisterAdaptedPath(originalDllPath, cachedDll);
                    result.LoadedPath = cachedDll;
                }
                return result;
            }

            using var resolver = new TolerantAssemblyResolver();
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(originalDllPath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(Path.GetDirectoryName(originalDllPath) ?? ""));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(resolvedGamePath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(resolvedFixesPath));
            AddSearchDirIfExists(resolver, Path.Combine(ModControlStore.DotnetDir, "smapi-internal"));
            AddSearchDirIfExists(resolver, ModControlStore.DotnetDir);
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(typeof(object).Assembly.Location));
            AddSearchDirIfExists(resolver, AppContext.BaseDirectory);

            using var rawMs = new MemoryStream(rawBytes, writable: false);
            using var modModule = ModuleDefinition.ReadModule(rawMs, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });
            using var fixesModule = ModuleDefinition.ReadModule(resolvedFixesPath, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });

            ModuleDefinition? gameModule;
            lock (GameModuleSync)
            {
                gameModule = cachedGameModule;
            }

            int edits = 0;
            edits += UnifyHarmonyReferences(modModule, result);
            edits += RewritePInvokes(modModule, result);
            edits += RewriteCrossPlatformIoAndDesktop(modModule, fixesModule, result);
            if (gameModule != null)
            {
                edits += AdaptInheritanceAndOverrides(modModule, gameModule, result);
                edits += RewriteDriftedGameCalls(modModule, gameModule, result);
                AuditMissingGameTypes(modModule, gameModule, result);
            }

            result.RewriteCount = edits;
            if (edits > 0 || forceWriteIntoModsCache)
            {
                // Redirect Assembly.Location / CodeBase / Module.FullyQualifiedName to preserve original mod folder.
                int locEdits = RewriteAssemblyLocationCalls(modModule, fixesModule);
                if (edits > 0 || locEdits > 0)
                {
                    try
                    {
                        modModule.Write(tempOut);
                    }
                    catch (Exception ex) when (ex is ResolutionException || ex is AssemblyResolutionException)
                    {
                        resolver.SynthesizeMissingStubsForWrite(modModule);
                        modModule.Write(tempOut);
                    }
                    result.WasRewritten = edits > 0;
                }
                else
                {
                    File.WriteAllBytes(tempOut, rawBytes);
                    result.WasRewritten = false;
                }

                File.Move(tempOut, cachedDll, overwrite: true);
                CompatAssemblyBridge.RegisterAdaptedPath(originalDllPath, cachedDll);
                result.LoadedPath = cachedDll;
            }

            try
            {
                File.WriteAllText(cachedMeta, JsonSerializer.Serialize(result));
            }
            catch { }

            return result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] AutoCompat error on '{originalDllPath}': {ex.GetType().Name}: {ex.Message}");
            result.Warnings.Add($"自动兼容处理异常（已回退原文件加载）: {ex.Message}");
            // Still materialize bytes to disk under .svcompat_cache so SMAPI's in-memory bytes can load via LoadFrom.
            try
            {
                string fallbackDir = Path.Combine(cacheRootOverride ?? ModControlStore.CompatCacheDir, safeMod, "fallback");
                Directory.CreateDirectory(fallbackDir);
                string fallbackDll = Path.Combine(fallbackDir, fileName);
                File.WriteAllBytes(fallbackDll, rawBytes);
                CompatAssemblyBridge.RegisterAdaptedPath(originalDllPath, fallbackDll);
                result.LoadedPath = fallbackDll;
            }
            catch
            {
                result.LoadedPath = originalDllPath;
            }
            return result;
        }
    }

    // ---- Pass 1: Unify 0Harmony references to interpreter-patched 2.4.2.0 ----

    private static int UnifyHarmonyReferences(ModuleDefinition modModule, CompatRewriteResult result)
    {
        int edits = 0;
        Version target = new(2, 4, 2, 0);
        foreach (AssemblyNameReference ar in modModule.AssemblyReferences)
        {
            if (string.Equals(ar.Name, "0Harmony", StringComparison.OrdinalIgnoreCase) && ar.Version != target)
            {
                Version old = ar.Version;
                ar.Version = target;
                edits++;
                AddUnique(result.Actions, $"统一 0Harmony 引用版本 ({old} -> {target}) 以适配 iOS 解释器补丁");
            }
        }
        return edits;
    }

    // ---- Pass 2: Safe Windows desktop P/Invoke auto-stubbing -----------------

    private static int RewritePInvokes(ModuleDefinition modModule, CompatRewriteResult result)
    {
        int edits = 0;
        foreach (TypeDefinition type in EnumerateAllTypes(modModule))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.IsPInvokeImpl || method.PInvokeInfo?.Module == null)
                    continue;

                string rawMod = method.PInvokeInfo.Module.Name ?? "";
                string cleanMod = Path.GetFileNameWithoutExtension(rawMod);
                if (KnownGoodNativeModules.Contains(rawMod) || KnownGoodNativeModules.Contains(cleanMod))
                    continue;

                bool canStub = SafeDesktopPInvokeModules.Contains(cleanMod)
                    || (string.Equals(cleanMod, "kernel32", StringComparison.OrdinalIgnoreCase)
                        && SafeKernel32Stubs.Contains(method.PInvokeInfo.EntryPoint ?? method.Name));

                if (!canStub)
                {
                    AddUnique(result.Warnings, $"检测到未知原生库调用 {rawMod}!{method.Name}（非桌面已知安全库，未自动替身）");
                    continue;
                }

                // Convert P/Invoke declaration into a safe managed stub returning default/0.
                // Order matters in Mono.Cecil: clear PInvokeInfo FIRST, then clear IsPInvokeImpl & IsPreserveSig.
                method.PInvokeInfo = null;
                method.IsPInvokeImpl = false;
                method.IsPreserveSig = false;
                method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
                method.Body = new MethodBody(method) { InitLocals = true };
                ILProcessor il = method.Body.GetILProcessor();
                EmitDefaultReturn(il, modModule, method.ReturnType);
                il.Emit(OpCodes.Ret);
                edits++;
                AddUnique(result.Actions, $"Windows 原生调用 {rawMod}!{method.Name} 已自动替换为 iOS 安全垫片");
            }
        }
        return edits;
    }

    // ---- Pass 3: Cross-platform IO, Process.Start, TextCopy, Dynamic Load ----

    private static int RewriteCrossPlatformIoAndDesktop(
        ModuleDefinition modModule,
        ModuleDefinition fixesModule,
        CompatRewriteResult result)
    {
        int edits = 0;
        TypeDefinition? fileIoType = fixesModule.GetType("SVMono.GameFixes.CompatFileIo");
        TypeDefinition? desktopType = fixesModule.GetType("SVMono.GameFixes.CompatDesktopStubs");
        TypeDefinition? bridgeType = fixesModule.GetType("SVMono.GameFixes.CompatAssemblyBridge");
        if (fileIoType == null || desktopType == null || bridgeType == null)
            return 0;

        foreach (TypeDefinition type in EnumerateAllTypes(modModule))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                bool modified = false;
                var instrs = method.Body.Instructions;
                for (int i = 0; i < instrs.Count; i++)
                {
                    Instruction ins = instrs[i];
                    if (ins.Operand is not MethodReference mr)
                        continue;

                    string decl = mr.DeclaringType?.FullName ?? "";
                    MethodDefinition? replacement = null;
                    string? actionNote = null;

                    if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                    {
                        if (decl == "System.IO.File")
                        {
                            replacement = FindMatchingFileIo(fileIoType, mr.Name, mr.Parameters);
                            actionNote = "Windows 文件路径与大小写不敏感 IO 自动修复";
                        }
                        else if (decl == "System.IO.Directory")
                        {
                            replacement = FindMatchingDirectoryIo(fileIoType, mr.Name, mr.Parameters);
                            actionNote = "Windows 目录路径与大小写不敏感 IO 自动修复";
                        }
                        else if (decl == "System.IO.Path" && mr.Name == "Combine")
                        {
                            if (mr.Parameters.Count == 2 && AllStrings(mr.Parameters))
                                replacement = FindMethod(fileIoType, "Combine2", 2);
                            else if (mr.Parameters.Count == 3 && AllStrings(mr.Parameters))
                                replacement = FindMethod(fileIoType, "Combine3", 3);
                            else if (mr.Parameters.Count == 4 && AllStrings(mr.Parameters))
                                replacement = FindMethod(fileIoType, "Combine4", 4);
                            if (replacement != null)
                                actionNote = "Windows 路径反斜杠自动归一化";
                        }
                        else if (decl == "System.Diagnostics.Process")
                        {
                            if (mr.Name == "Start")
                            {
                                if (mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                                    replacement = FindMethodBySig(desktopType, "SafeProcessStart", "System.String");
                                else if (mr.Parameters.Count == 2 && AllStrings(mr.Parameters))
                                    replacement = FindMethodBySig(desktopType, "SafeProcessStart", "System.String", "System.String");
                                else if (mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.Diagnostics.ProcessStartInfo")
                                    replacement = FindMethodBySig(desktopType, "SafeProcessStart", "System.Diagnostics.ProcessStartInfo");
                                if (replacement != null)
                                    actionNote = "Process.Start 桌面进程调用已安全拦截并适配 iOS 链接打开";
                            }
                            else if (mr.Parameters.Count == 0 && (mr.Name == "get_WorkingSet64" || mr.Name == "get_PrivateMemorySize64" || mr.Name == "get_PagedMemorySize64" || mr.Name == "get_VirtualMemorySize64" || mr.Name == "get_PeakWorkingSet64"))
                            {
                                replacement = FindMethod(desktopType, "SafeGetProcessWorkingSet64", 1);
                                actionNote = "Process 内存水位查询已桥接至 iOS 真实物理内存统计";
                            }
                            else if (mr.Name == "Refresh" && mr.Parameters.Count == 0)
                            {
                                replacement = FindMethod(desktopType, "NoOpProcessVoid", 1);
                                actionNote = "Process 内存水位查询已桥接至 iOS 真实物理内存统计";
                            }
                            else if (mr.Name == "get_PriorityClass" && mr.Parameters.Count == 0)
                            {
                                replacement = FindMethod(desktopType, "SafeGetProcessPriorityClass", 1);
                                actionNote = "Process 优先级/CPU 亲和度已替换为 iOS 安全垫片";
                            }
                            else if (mr.Name == "set_PriorityClass" && mr.Parameters.Count == 1)
                            {
                                replacement = FindMethod(desktopType, "NoOpSetProcessPriorityClass", 2);
                                actionNote = "Process 优先级/CPU 亲和度已替换为 iOS 安全垫片";
                            }
                            else if (mr.Name == "get_ProcessorAffinity" && mr.Parameters.Count == 0)
                            {
                                replacement = FindMethod(desktopType, "SafeGetProcessAffinity", 1);
                                actionNote = "Process 优先级/CPU 亲和度已替换为 iOS 安全垫片";
                            }
                            else if (mr.Name == "set_ProcessorAffinity" && mr.Parameters.Count == 1)
                            {
                                replacement = FindMethod(desktopType, "NoOpSetProcessAffinity", 2);
                                actionNote = "Process 优先级/CPU 亲和度已替换为 iOS 安全垫片";
                            }
                        }
                        else if ((decl == "TextCopy.ClipboardService" || decl == "TextCopy.Clipboard") && mr.Name == "GetText" && mr.Parameters.Count == 0)
                        {
                            replacement = FindMethod(desktopType, "GetClipboardText", 0);
                            actionNote = "TextCopy 剪贴板读取已桥接至 iOS UIPasteboard";
                        }
                        else if ((decl == "TextCopy.ClipboardService" || decl == "TextCopy.Clipboard") && mr.Name == "SetText" && mr.Parameters.Count == 1)
                        {
                            replacement = FindMethod(desktopType, "SetClipboardText", 1);
                            actionNote = "TextCopy 剪贴板写入已桥接至 iOS UIPasteboard";
                        }
                        else if (decl == "System.Console")
                        {
                            replacement = mr.Name switch
                            {
                                "set_Title" when mr.Parameters.Count == 1 => FindMethod(desktopType, "NoOpSetConsoleTitle", 1),
                                "get_WindowWidth" or "get_BufferWidth" when mr.Parameters.Count == 0 => FindMethod(desktopType, "SafeGetConsoleWindowWidth", 0),
                                "get_WindowHeight" or "get_BufferHeight" when mr.Parameters.Count == 0 => FindMethod(desktopType, "SafeGetConsoleWindowHeight", 0),
                                "ReadLine" when mr.Parameters.Count == 0 => FindMethod(desktopType, "SafeReadLine", 0),
                                "ReadKey" when mr.Parameters.Count == 0 => FindMethod(desktopType, "SafeReadKey0", 0),
                                "ReadKey" when mr.Parameters.Count == 1 => FindMethod(desktopType, "SafeReadKey", 1),
                                "get_ForegroundColor" or "get_BackgroundColor" when mr.Parameters.Count == 0 => FindMethod(desktopType, "SafeGetConsoleColor", 0),
                                "set_ForegroundColor" or "set_BackgroundColor" when mr.Parameters.Count == 1 => FindMethod(desktopType, "NoOpSetConsoleColor", 1),
                                "ResetColor" or "Clear" or "Beep" when mr.Parameters.Count == 0 => FindMethod(desktopType, "NoOpResetConsoleColor", 0),
                                "set_CursorVisible" when mr.Parameters.Count == 1 => FindMethod(desktopType, "NoOpBool", 1),
                                _ => null,
                            };
                            if (replacement != null)
                                actionNote = "System.Console 桌面终端 API 已替换为 iOS 安全垫片";
                        }
                        else if (decl == "System.Threading.Thread" && mr.Name == "SetApartmentState" && mr.Parameters.Count == 1)
                        {
                            replacement = FindMethod(desktopType, "NoOpSetApartmentState", 2);
                            actionNote = "Thread.SetApartmentState 已替换为 iOS 安全空桩";
                        }
                        else if (decl == "System.Reflection.Assembly" && mr.Name == "LoadFrom" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            replacement = FindMethod(bridgeType, "LoadFrom", 1);
                            actionNote = "动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                        }
                        else if (decl == "System.Reflection.Assembly" && mr.Name == "LoadFile" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            replacement = FindMethod(bridgeType, "LoadFile", 1);
                            actionNote = "动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                        }
                        else if (decl == "System.Runtime.Loader.AssemblyLoadContext" && mr.Name == "LoadFromAssemblyPath" && mr.Parameters.Count == 1)
                        {
                            replacement = FindMethod(bridgeType, "LoadFromAssemblyPath", 2);
                            actionNote = "AssemblyLoadContext 动态加载已接入 AutoCompat 自动适配桥";
                        }
                    }
                    else if (ins.OpCode == OpCodes.Newobj)
                    {
                        if (decl == "System.IO.FileInfo" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            replacement = FindMethod(fileIoType, "NewFileInfo", 1);
                            actionNote = "Windows FileInfo 路径大小写不敏感适配";
                        }
                        else if (decl == "System.IO.DirectoryInfo" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            replacement = FindMethod(fileIoType, "NewDirectoryInfo", 1);
                            actionNote = "Windows DirectoryInfo 路径大小写不敏感适配";
                        }
                        else if (decl == "System.IO.FileStream" && mr.Parameters.Count >= 2 && mr.Parameters.Count <= 4
                            && mr.Parameters[0].ParameterType.FullName == "System.String"
                            && mr.Parameters[1].ParameterType.FullName == "System.IO.FileMode")
                        {
                            replacement = FindMethod(fileIoType, "NewFileStream", mr.Parameters.Count);
                            actionNote = "Windows FileStream 路径大小写不敏感适配";
                        }
                    }

                    if (replacement != null)
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = modModule.ImportReference(replacement);
                        edits++;
                        modified = true;
                        if (actionNote != null)
                            AddUnique(result.Actions, actionNote);
                    }
                }

                if (modified)
                    method.Body.OptimizeMacros();
            }
        }
        return edits;
    }

    // ---- Pass 4: Preserve Assembly.Location / CodeBase / Module FQN ----------

    private static int RewriteAssemblyLocationCalls(ModuleDefinition modModule, ModuleDefinition fixesModule)
    {
        TypeDefinition? bridgeType = fixesModule.GetType("SVMono.GameFixes.CompatAssemblyBridge");
        if (bridgeType == null)
            return 0;

        MethodDefinition? getLoc = FindMethod(bridgeType, "GetLocation", 1);
        MethodDefinition? getCodeBase = FindMethod(bridgeType, "GetCodeBase", 1);
        MethodDefinition? getModFqn = FindMethod(bridgeType, "GetModuleFullyQualifiedName", 1);
        if (getLoc == null || getCodeBase == null || getModFqn == null)
            return 0;

        int edits = 0;
        foreach (TypeDefinition type in EnumerateAllTypes(modModule))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;
                foreach (Instruction ins in method.Body.Instructions)
                {
                    if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr)
                        continue;

                    string decl = mr.DeclaringType?.FullName ?? "";
                    if ((decl == "System.Reflection.Assembly" || decl == "System.Reflection.RuntimeAssembly") && mr.Name == "get_Location" && mr.Parameters.Count == 0)
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = modModule.ImportReference(getLoc);
                        edits++;
                    }
                    else if ((decl == "System.Reflection.Assembly" || decl == "System.Reflection.RuntimeAssembly") && mr.Name == "get_CodeBase" && mr.Parameters.Count == 0)
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = modModule.ImportReference(getCodeBase);
                        edits++;
                    }
                    else if ((decl == "System.Reflection.Module" || decl == "System.Reflection.RuntimeModule") && mr.Name == "get_FullyQualifiedName" && mr.Parameters.Count == 0)
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = modModule.ImportReference(getModFqn);
                        edits++;
                    }
                }
            }
        }
        return edits;
    }

    // ---- Pass 5: Inheritance / Override / Abstract Member Self-Healing -------

    private static int AdaptInheritanceAndOverrides(
        ModuleDefinition modModule,
        ModuleDefinition gameModule,
        CompatRewriteResult result)
    {
        int edits = 0;
        foreach (TypeDefinition type in EnumerateAllTypes(modModule))
        {
            if (type.IsInterface || type.BaseType == null)
                continue;
            if (!IsGameScope(type.BaseType.Scope))
                continue;

            TypeDefinition? gameBase = gameModule.GetType(type.BaseType.FullName);
            if (gameBase == null)
                continue;

            // 1. Convert orphaned overrides (base method removed or made non-virtual) to NewSlot so Mono doesn't crash building vtable.
            foreach (MethodDefinition m in type.Methods)
            {
                if (!m.IsVirtual || m.IsNewSlot || m.IsAbstract)
                    continue;

                MethodDefinition? baseMethod = FindVirtualInHierarchy(gameBase, gameModule, m);
                if (baseMethod == null)
                {
                    m.IsNewSlot = true;
                    edits++;
                    AddUnique(result.Actions, $"修复失效虚方法重写 {type.Name}.{m.Name}（已转为 NewSlot 避免类型加载崩溃）");
                }
            }

            // 2. Synthesize stub implementations for newly added abstract members on non-abstract mod subclasses.
            if (!type.IsAbstract)
            {
                foreach (MethodDefinition abs in CollectAbstractMethods(gameBase, gameModule))
                {
                    bool implemented = type.Methods.Any(m =>
                        !m.IsAbstract && m.Name == abs.Name && ParametersMatchRough(m.Parameters, abs.Parameters));
                    if (implemented)
                        continue;

                    var stub = new MethodDefinition(
                        abs.Name,
                        MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.ReuseSlot,
                        modModule.ImportReference(abs.ReturnType));
                    foreach (ParameterDefinition p in abs.Parameters)
                        stub.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, modModule.ImportReference(p.ParameterType)));

                    ILProcessor il = stub.Body.GetILProcessor();
                    EmitDefaultReturn(il, modModule, stub.ReturnType);
                    il.Emit(OpCodes.Ret);
                    type.Methods.Add(stub);
                    edits++;
                    AddUnique(result.Actions, $"自动补全缺失抽象成员 {type.Name}.{abs.Name} 以防止 TypeLoadException");
                }
            }
        }
        return edits;
    }

    // ---- Pass 6: Drifted Game Method Call Rewriting --------------------------

    private static int RewriteDriftedGameCalls(
        ModuleDefinition modModule,
        ModuleDefinition gameModule,
        CompatRewriteResult result)
    {
        int edits = 0;
        foreach (TypeDefinition type in EnumerateAllTypes(modModule))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                bool modified = false;
                var instrs = method.Body.Instructions;
                for (int i = 0; i < instrs.Count; i++)
                {
                    Instruction ins = instrs[i];
                    if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr)
                        continue;
                    if (mr.HasGenericParameters || mr is GenericInstanceMethod)
                        continue;
                    if (!IsGameScope(mr.DeclaringType?.Scope))
                        continue;

                    TypeDefinition? gameType = gameModule.GetType(mr.DeclaringType!.FullName);
                    if (gameType == null)
                        continue;

                    // Exact match already exists?
                    if (FindExactMethodInHierarchy(gameType, gameModule, mr) != null)
                        continue;

                    // Look for a drifted match (same name, compatible prefix args + optional default params).
                    MethodDefinition? candidate = FindDriftedCandidate(gameType, gameModule, mr, out int extraDefaults, out bool popRet, out bool pushDefaultRet);
                    if (candidate == null)
                        continue;

                    if (!modified)
                    {
                        method.Body.SimplifyMacros();
                        modified = true;
                    }

                    ILProcessor il = method.Body.GetILProcessor();
                    for (int pIdx = mr.Parameters.Count; pIdx < candidate.Parameters.Count; pIdx++)
                    {
                        ParameterDefinition pd = candidate.Parameters[pIdx];
                        InsertConstantBefore(il, ins, modModule, pd.ParameterType, pd.Constant);
                        i++;
                    }
                    ins.Operand = modModule.ImportReference(candidate);
                    if (popRet)
                    {
                        il.InsertAfter(ins, il.Create(OpCodes.Pop));
                        i++;
                    }
                    else if (pushDefaultRet)
                    {
                        InsertDefaultAfter(il, ins, modModule, mr.ReturnType);
                        i++;
                    }

                    edits++;
                    AddUnique(result.Actions, $"自动适配版本漂移调用 {gameType.Name}.{mr.Name}（补齐 {extraDefaults} 个默认参数）");
                }

                if (modified)
                    method.Body.OptimizeMacros();
            }
        }
        return edits;
    }

    // ---- Pass 7: Missing Game Type Audit (diagnostics for Compat Report) -----

    private static void AuditMissingGameTypes(
        ModuleDefinition modModule,
        ModuleDefinition gameModule,
        CompatRewriteResult result)
    {
        foreach (TypeReference tr in modModule.GetTypeReferences())
        {
            if (!IsGameScope(tr.Scope))
                continue;
            if (gameModule.GetType(tr.FullName) == null)
            {
                AddUnique(result.Warnings, $"模组引用了当前游戏版本不存在的类型: {tr.FullName}");
            }
        }
    }

    // ---- Helpers -------------------------------------------------------------

    private static bool IsGameScope(IMetadataScope? scope) =>
        scope != null && (string.Equals(scope.Name, "Stardew Valley", StringComparison.OrdinalIgnoreCase)
            || string.Equals(scope.Name, "StardewValley", StringComparison.OrdinalIgnoreCase));

    private static MethodDefinition? FindExactMethodInHierarchy(TypeDefinition start, ModuleDefinition gameModule, MethodReference target)
    {
        TypeDefinition? cur = start;
        while (cur != null)
        {
            foreach (MethodDefinition m in cur.Methods)
            {
                if (m.Name == target.Name && m.HasThis == target.HasThis
                    && m.Parameters.Count == target.Parameters.Count
                    && m.ReturnType.FullName == target.ReturnType.FullName
                    && ParametersMatchExact(m.Parameters, target.Parameters))
                    return m;
            }
            cur = cur.BaseType != null ? gameModule.GetType(cur.BaseType.FullName) : null;
        }
        return null;
    }

    private static MethodDefinition? FindDriftedCandidate(
        TypeDefinition start,
        ModuleDefinition gameModule,
        MethodReference target,
        out int extraDefaults,
        out bool popRet,
        out bool pushDefaultRet)
    {
        extraDefaults = 0;
        popRet = false;
        pushDefaultRet = false;

        TypeDefinition? cur = start;
        while (cur != null)
        {
            foreach (MethodDefinition m in cur.Methods)
            {
                if (m.Name != target.Name || m.HasThis != target.HasThis || m.HasGenericParameters)
                    continue;
                if (m.Parameters.Count < target.Parameters.Count)
                    continue;

                bool prefixOk = true;
                for (int i = 0; i < target.Parameters.Count; i++)
                {
                    if (m.Parameters[i].ParameterType.FullName != target.Parameters[i].ParameterType.FullName)
                    {
                        prefixOk = false;
                        break;
                    }
                }
                if (!prefixOk)
                    continue;

                bool defaultsOk = true;
                for (int i = target.Parameters.Count; i < m.Parameters.Count; i++)
                {
                    if (!m.Parameters[i].HasDefault || m.Parameters[i].ParameterType.IsByReference)
                    {
                        defaultsOk = false;
                        break;
                    }
                }
                if (!defaultsOk)
                    continue;

                bool targetVoid = target.ReturnType.FullName == "System.Void";
                bool actualVoid = m.ReturnType.FullName == "System.Void";
                if (targetVoid && !actualVoid)
                    popRet = true;
                else if (!targetVoid && actualVoid && !target.ReturnType.IsValueType)
                    pushDefaultRet = true;
                else if (m.ReturnType.FullName != target.ReturnType.FullName)
                    continue;

                extraDefaults = m.Parameters.Count - target.Parameters.Count;
                return m;
            }
            cur = cur.BaseType != null ? gameModule.GetType(cur.BaseType.FullName) : null;
        }
        return null;
    }

    private static MethodDefinition? FindVirtualInHierarchy(TypeDefinition start, ModuleDefinition gameModule, MethodDefinition derived)
    {
        TypeDefinition? cur = start;
        while (cur != null)
        {
            foreach (MethodDefinition m in cur.Methods)
            {
                if (m.IsVirtual && m.Name == derived.Name && ParametersMatchRough(m.Parameters, derived.Parameters))
                    return m;
            }
            cur = cur.BaseType != null ? gameModule.GetType(cur.BaseType.FullName) : null;
        }
        return null;
    }

    private static IEnumerable<MethodDefinition> CollectAbstractMethods(TypeDefinition start, ModuleDefinition gameModule)
    {
        var implemented = new List<MethodDefinition>();
        var result = new List<MethodDefinition>();
        TypeDefinition? cur = start;
        while (cur != null)
        {
            foreach (MethodDefinition m in cur.Methods)
            {
                if (!m.IsAbstract)
                {
                    if (m.IsVirtual)
                        implemented.Add(m);
                }
                else
                {
                    bool alreadyImpl = implemented.Any(impl => impl.Name == m.Name && ParametersMatchRough(impl.Parameters, m.Parameters));
                    bool alreadyAdded = result.Any(r => r.Name == m.Name && ParametersMatchRough(r.Parameters, m.Parameters));
                    if (!alreadyImpl && !alreadyAdded)
                        result.Add(m);
                }
            }
            cur = cur.BaseType != null ? gameModule.GetType(cur.BaseType.FullName) : null;
        }
        return result;
    }

    private static bool ParametersMatchExact(Mono.Collections.Generic.Collection<ParameterDefinition> a, Mono.Collections.Generic.Collection<ParameterDefinition> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].ParameterType.FullName != b[i].ParameterType.FullName) return false;
        return true;
    }

    private static bool ParametersMatchRough(Mono.Collections.Generic.Collection<ParameterDefinition> a, Mono.Collections.Generic.Collection<ParameterDefinition> b) =>
        ParametersMatchExact(a, b);

    private static void InsertConstantBefore(ILProcessor il, Instruction target, ModuleDefinition mod, TypeReference paramType, object? constant)
    {
        if (constant == null)
        {
            if (paramType.IsValueType)
            {
                if (paramType.FullName == "System.Single") il.InsertBefore(target, il.Create(OpCodes.Ldc_R4, 0f));
                else if (paramType.FullName == "System.Double") il.InsertBefore(target, il.Create(OpCodes.Ldc_R8, 0d));
                else if (paramType.FullName == "System.Int64" || paramType.FullName == "System.UInt64") il.InsertBefore(target, il.Create(OpCodes.Ldc_I8, 0L));
                else il.InsertBefore(target, il.Create(OpCodes.Ldc_I4_0));
            }
            else
            {
                il.InsertBefore(target, il.Create(OpCodes.Ldnull));
            }
            return;
        }

        switch (constant)
        {
            case bool b: il.InsertBefore(target, il.Create(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0)); break;
            case byte u1: il.InsertBefore(target, il.Create(OpCodes.Ldc_I4, (int)u1)); break;
            case sbyte i1: il.InsertBefore(target, il.Create(OpCodes.Ldc_I4, (int)i1)); break;
            case short i2: il.InsertBefore(target, il.Create(OpCodes.Ldc_I4, (int)i2)); break;
            case ushort u2: il.InsertBefore(target, il.Create(OpCodes.Ldc_I4, (int)u2)); break;
            case int i4: il.InsertBefore(target, il.Create(OpCodes.Ldc_I4, i4)); break;
            case uint u4: il.InsertBefore(target, il.Create(OpCodes.Ldc_I4, unchecked((int)u4))); break;
            case long i8: il.InsertBefore(target, il.Create(OpCodes.Ldc_I8, i8)); break;
            case float r4: il.InsertBefore(target, il.Create(OpCodes.Ldc_R4, r4)); break;
            case double r8: il.InsertBefore(target, il.Create(OpCodes.Ldc_R8, r8)); break;
            case string s: il.InsertBefore(target, il.Create(OpCodes.Ldstr, s)); break;
            default: il.InsertBefore(target, il.Create(OpCodes.Ldnull)); break;
        }
    }

    private static void InsertDefaultAfter(ILProcessor il, Instruction target, ModuleDefinition mod, TypeReference returnType)
    {
        il.InsertAfter(target, il.Create(OpCodes.Ldnull));
    }

    private static void EmitDefaultReturn(ILProcessor il, ModuleDefinition mod, TypeReference returnType)
    {
        if (returnType.FullName == "System.Void")
            return;
        if (!returnType.IsValueType)
        {
            il.Emit(OpCodes.Ldnull);
            return;
        }
        switch (returnType.FullName)
        {
            case "System.Boolean":
            case "System.Byte":
            case "System.SByte":
            case "System.Int16":
            case "System.UInt16":
            case "System.Char":
            case "System.Int32":
            case "System.UInt32":
                il.Emit(OpCodes.Ldc_I4_0);
                break;
            case "System.Int64":
            case "System.UInt64":
                il.Emit(OpCodes.Ldc_I8, 0L);
                break;
            case "System.Single":
                il.Emit(OpCodes.Ldc_R4, 0f);
                break;
            case "System.Double":
                il.Emit(OpCodes.Ldc_R8, 0d);
                break;
            case "System.IntPtr":
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_I);
                break;
            case "System.UIntPtr":
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_U);
                break;
            default:
                var local = new VariableDefinition(returnType);
                il.Body.Variables.Add(local);
                il.Body.InitLocals = true;
                il.Emit(OpCodes.Ldloca, local);
                il.Emit(OpCodes.Initobj, returnType);
                il.Emit(OpCodes.Ldloc, local);
                break;
        }
    }

    private static MethodDefinition? FindMatchingFileIo(TypeDefinition fileIoType, string methodName, Mono.Collections.Generic.Collection<ParameterDefinition> ps)
    {
        string targetName = methodName == "Exists" ? "FileExists" : methodName;
        return fileIoType.Methods.FirstOrDefault(m =>
            m.Name == targetName && m.Parameters.Count == ps.Count
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(ps.Select(p => p.ParameterType.FullName)));
    }

    private static MethodDefinition? FindMatchingDirectoryIo(TypeDefinition fileIoType, string methodName, Mono.Collections.Generic.Collection<ParameterDefinition> ps)
    {
        string targetName = methodName == "Exists" ? "DirectoryExists" : methodName;
        return fileIoType.Methods.FirstOrDefault(m =>
            m.Name == targetName && m.Parameters.Count == ps.Count
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(ps.Select(p => p.ParameterType.FullName)));
    }

    private static MethodDefinition? FindMethod(TypeDefinition type, string name, int paramCount) =>
        type.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == paramCount);

    private static MethodDefinition? FindMethodBySig(TypeDefinition type, string name, params string[] paramTypes) =>
        type.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == paramTypes.Length
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypes));

    private static bool AllStrings(Mono.Collections.Generic.Collection<ParameterDefinition> ps) =>
        ps.All(p => p.ParameterType.FullName == "System.String");

    private static IEnumerable<TypeDefinition> EnumerateAllTypes(ModuleDefinition module)
    {
        foreach (TypeDefinition t in module.Types)
        {
            yield return t;
            foreach (TypeDefinition n in EnumerateNested(t))
                yield return n;
        }
    }

    private static IEnumerable<TypeDefinition> EnumerateNested(TypeDefinition type)
    {
        foreach (TypeDefinition n in type.NestedTypes)
        {
            yield return n;
            foreach (TypeDefinition deep in EnumerateNested(n))
                yield return deep;
        }
    }

    private static void AddUnique(List<string> list, string msg)
    {
        if (!list.Contains(msg))
            list.Add(msg);
    }

    private static string ResolveGameDllPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath!;
        string p = Path.Combine(ModControlStore.DotnetDir, "Stardew Valley.dll");
        if (File.Exists(p))
            return p;
        return Path.Combine(AppContext.BaseDirectory, "Stardew Valley.dll");
    }

    private static string ResolveFixesDllPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath!;
        string loc = typeof(ModCompatRewriter).Assembly.Location;
        if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            return loc;
        return Path.Combine(ModControlStore.DotnetDir, "SVMono.GameFixes.dll");
    }

    private static void EnsureGameModuleLoaded(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !File.Exists(gamePath))
            return;

        lock (GameModuleSync)
        {
            if (cachedGameModule != null && string.Equals(cachedGamePath, gamePath, StringComparison.OrdinalIgnoreCase))
                return;

            cachedGameModule?.Dispose();
            cachedGamePath = gamePath;
            cachedGameHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(gamePath))).Substring(0, 12).ToLowerInvariant();
            cachedGameModule = ModuleDefinition.ReadModule(gamePath, new ReaderParameters
            {
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });
        }
    }

    /// <summary>
    /// Releases the in-memory Stardew Valley.dll Mono.Cecil AST (plus embedded PDB metadata)
    /// after mod loading finishes, saving ~60-100 MB of RAM on iOS devices.
    /// </summary>
    public static void ReleaseCachedGameModule()
    {
        lock (GameModuleSync)
        {
            cachedGameModule?.Dispose();
            cachedGameModule = null;
            cachedGamePath = null;
        }
    }

    private static string SanitizePathSegment(string s)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = s.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
        string cleaned = new string(chars).Trim();
        return string.IsNullOrEmpty(cleaned) ? "mod" : cleaned;
    }

    private static void AddSearchDirIfExists(DefaultAssemblyResolver resolver, string? dir)
    {
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            resolver.AddSearchDirectory(dir);
    }

    private sealed class TolerantAssemblyResolver : DefaultAssemblyResolver
    {
        private readonly Dictionary<string, AssemblyDefinition> synthetic = new(StringComparer.OrdinalIgnoreCase);

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            try
            {
                return base.Resolve(name, parameters);
            }
            catch (AssemblyResolutionException)
            {
                if (synthetic.TryGetValue(name.Name, out AssemblyDefinition? stub))
                    return stub;
                throw;
            }
        }

        public void SynthesizeMissingStubsForWrite(ModuleDefinition mod)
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

            foreach (TypeDefinition t in EnumerateAllTypes(mod))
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
                if (synthetic.ContainsKey(anr.Name))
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
                    synthetic[anr.Name] = AssemblyDefinition.CreateAssembly(
                        new AssemblyNameDefinition(anr.Name, anr.Version ?? new Version(1, 0, 0, 0)),
                        anr.Name,
                        ModuleKind.Dll);
                    missingRefs.Add((anr.Name, tr));
                }
            }

            foreach ((string asmName, TypeReference tr) in missingRefs)
            {
                ModuleDefinition stubMod = synthetic[asmName].MainModule;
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
    }
}
