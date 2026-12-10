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
    public const int EngineVersion = 7;

    private static readonly object GameModuleSync = new();
    private static ModuleDefinition? cachedGameModule;
    private static readonly List<ModuleDefinition> CachedHostModules = new();
    private static string cachedGameHash = "nogame";
    private static string? cachedGamePath;

    private static readonly HashSet<string> SafeDesktopPInvokeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows desktop / DirectX / store APIs
        "user32", "winmm", "shell32", "dwmapi", "gdi32", "uxtheme", "shlwapi",
        "advapi32", "comdlg32", "ole32", "oleaut32", "psapi", "dbghelp", "imm32",
        "shcore", "ntdll", "version", "wininet", "comctl32",
        "dxgi", "d3d11", "d3d9", "d3dcompiler_47",
        "xinput1_4", "xinput1_3", "xinput9_1_0",
        "steam_api", "steam_api64", "galaxy", "galaxy64", "galaxycsharpglue",
        // macOS desktop frameworks (iOS has no AppKit/Carbon/ApplicationServices)
        "appkit", "carbon", "applicationservices", "coreservices", "cocoa",
        // Linux desktop libraries (matched after stripping .so / .so.0 / .so.1 / .so.2 / .so.6)
        "libx11", "libxext", "libxfixes", "libxi", "libxrandr", "libxcb",
        "libwayland-client", "libgtk-3", "libgtk-4", "libgdk-3", "libgdk_pixbuf-2.0",
        "libglib-2.0", "libgio-2.0", "libgobject-2.0", "libdbus-1", "libfontconfig",
    };

    private static readonly HashSet<string> SafeKernel32Stubs = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetConsoleWindow", "AllocConsole", "FreeConsole", "AttachConsole",
        "SetConsoleTitleA", "SetConsoleTitleW", "SetConsoleOutputCP", "SetConsoleCP",
        "GetStdHandle", "SetConsoleMode", "GetConsoleMode",
        "GetConsoleScreenBufferInfo", "SetConsoleTextAttribute",
        "OutputDebugStringA", "OutputDebugStringW", "SetProcessDpiAwareness",
        "SetProcessDpiAwarenessContext", "GetTickCount", "GetTickCount64",
        "SetDllDirectoryW", "SetDllDirectoryA",
        "GetModuleHandleW", "GetModuleHandleA", "LoadLibraryW", "LoadLibraryA",
        "FreeLibrary", "GetProcAddress", "GetCurrentThreadId",
        "SetThreadExecutionState", "GlobalMemoryStatusEx", "SetErrorMode",
        "QueryPerformanceCounter", "QueryPerformanceFrequency",
    };

    private static readonly HashSet<string> KnownGoodNativeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "__Internal", "SVMono", "libcoreclr", "c", "libc", "objc", "libobjc", "System", "libSystem",
        "libdl", "libdl.so.1", "libdl.so.2", "dl", "SDL2", "libSDL2-2.0.0.dylib",
        "openal", "soft_oal", "libopenal.1.dylib",
        "opengl32", "libGL", "OpenGL",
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
            List<ModuleDefinition> hostModules;
            lock (GameModuleSync)
            {
                gameModule = cachedGameModule;
                hostModules = new List<ModuleDefinition>(CachedHostModules);
            }

            int edits = 0;
            edits += UnifyHarmonyReferences(modModule, result);
            edits += RewritePInvokes(modModule, result);
            edits += RewriteCrossPlatformIoAndDesktop(modModule, fixesModule, result);
            edits += RewriteDynamicShaderPackedDepth(modModule, fixesModule, result);
            if (gameModule != null)
            {
                edits += AdaptInheritanceAndOverrides(modModule, gameModule, hostModules, result);
                edits += RewriteDriftedGameCalls(modModule, gameModule, hostModules, result);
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

    // ---- Pass 2: Safe Windows / macOS / Linux desktop P/Invoke auto-stubbing ---

    private static string StripNativeLibExtension(string rawMod)
    {
        if (string.IsNullOrWhiteSpace(rawMod))
            return "";
        string name = rawMod.Replace('\\', '/').Trim();
        int slash = name.LastIndexOf('/');
        if (slash >= 0)
            name = name[(slash + 1)..];
        // Handle macOS framework paths like /System/Library/Frameworks/AppKit.framework/AppKit
        if (name.EndsWith(".framework", StringComparison.OrdinalIgnoreCase))
            name = name[..^10];
        // Handle versioned Linux SONAMEs like libgio-2.0.so.0 / libX11.so.6 / libgtk-3.so.0
        int soIdx = name.IndexOf(".so.", StringComparison.OrdinalIgnoreCase);
        if (soIdx > 0)
            return name[..soIdx];
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return name[..^4];
        if (name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
            return name[..^6];
        if (name.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
            return name[..^3];
        return name;
    }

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
                string cleanMod = StripNativeLibExtension(rawMod);
                if (KnownGoodNativeModules.Contains(rawMod) || KnownGoodNativeModules.Contains(cleanMod))
                    continue;

                bool canStub = SafeDesktopPInvokeModules.Contains(cleanMod)
                    || (string.Equals(cleanMod, "kernel32", StringComparison.OrdinalIgnoreCase)
                        && SafeKernel32Stubs.Contains(method.PInvokeInfo.EntryPoint ?? method.Name));

                if (!canStub)
                {
                    AddUnique(result.Warnings, $"检测到外部原生库调用 {rawMod}!{method.Name}（非已知安全桌面库，未自动替身）");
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
                AddUnique(result.Actions, $"桌面原生调用 {rawMod}!{method.Name} 已自动替换为 iOS 安全垫片");
            }
        }
        return edits;
    }

    // ---- Pass 3: Cross-platform IO, Process, Registry, Mouse, Dynamic Load ----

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
                        else if (decl == "System.IO.Path")
                        {
                            if (mr.Name == "Combine")
                            {
                                if (mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String[]")
                                    replacement = FindMethodBySig(fileIoType, "CombineArray", "System.String[]");
                                else if (mr.Parameters.Count == 2 && AllStrings(mr.Parameters))
                                    replacement = FindMethod(fileIoType, "Combine2", 2);
                                else if (mr.Parameters.Count == 3 && AllStrings(mr.Parameters))
                                    replacement = FindMethod(fileIoType, "Combine3", 3);
                                else if (mr.Parameters.Count == 4 && AllStrings(mr.Parameters))
                                    replacement = FindMethod(fileIoType, "Combine4", 4);
                            }
                            else if (mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                            {
                                replacement = mr.Name switch
                                {
                                    "GetDirectoryName" => FindMethod(fileIoType, "PathGetDirectoryName", 1),
                                    "GetFileName" => FindMethod(fileIoType, "PathGetFileName", 1),
                                    "GetFileNameWithoutExtension" => FindMethod(fileIoType, "PathGetFileNameWithoutExtension", 1),
                                    "GetExtension" => FindMethod(fileIoType, "PathGetExtension", 1),
                                    "GetFullPath" => FindMethod(fileIoType, "PathGetFullPath", 1),
                                    _ => null,
                                };
                            }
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
                            else if (mr.Name == "get_MainWindowHandle" && mr.Parameters.Count == 0)
                            {
                                replacement = FindMethod(desktopType, "SafeGetMainWindowHandle", 1);
                                actionNote = "Process 桌面窗口/进程列表查询已替换为 iOS 安全垫片";
                            }
                            else if (mr.Name == "get_MainWindowTitle" && mr.Parameters.Count == 0)
                            {
                                replacement = FindMethod(desktopType, "SafeGetMainWindowTitle", 1);
                                actionNote = "Process 桌面窗口/进程列表查询已替换为 iOS 安全垫片";
                            }
                            else if (mr.Name == "GetProcessesByName" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                            {
                                replacement = FindMethod(desktopType, "SafeGetProcessesByName", 1);
                                actionNote = "Process 桌面窗口/进程列表查询已替换为 iOS 安全垫片";
                            }
                            else if (mr.Name == "GetProcesses" && mr.Parameters.Count == 0)
                            {
                                replacement = FindMethod(desktopType, "SafeGetProcesses", 0);
                                actionNote = "Process 桌面窗口/进程列表查询已替换为 iOS 安全垫片";
                            }
                        }
                        else if (decl == "System.Environment" && mr.Name == "SetEnvironmentVariable" && mr.Parameters.Count == 3)
                        {
                            replacement = FindMethod(desktopType, "SafeSetEnvironmentVariable", 3);
                            actionNote = "Environment.SetEnvironmentVariable 已适配为 iOS 进程级作用域";
                        }
                        else if (decl == "Microsoft.Win32.Registry" && mr.Name == "GetValue" && mr.Parameters.Count == 3)
                        {
                            replacement = FindMethod(desktopType, "SafeRegistryGetValue", 3);
                            actionNote = "Windows 注册表查询已替换为 iOS 安全回退";
                        }
                        else if (decl == "Microsoft.Xna.Framework.Input.Mouse" && mr.Name == "SetCursor" && mr.Parameters.Count == 1)
                        {
                            replacement = FindMethod(desktopType, "NoOpSetCursor", 1);
                            actionNote = "桌面自定义鼠标指针调用已替换为 iOS 静默垫片";
                        }
                        else if (decl == "Microsoft.Xna.Framework.GameWindow" && mr.Name == "set_Title" && mr.Parameters.Count == 1)
                        {
                            replacement = FindMethod(desktopType, "NoOpSetWindowTitle", 2);
                            actionNote = "桌面窗口标题/边框调用已替换为 iOS 静默垫片";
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
                        else if (decl == "System.Reflection.Assembly")
                        {
                            if (mr.Name == "LoadFrom" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                            {
                                replacement = FindMethod(bridgeType, "LoadFrom", 1);
                                actionNote = "动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                            }
                            else if (mr.Name == "LoadFile" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.String")
                            {
                                replacement = FindMethod(bridgeType, "LoadFile", 1);
                                actionNote = "动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                            }
                            else if (mr.Name == "Load" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.Byte[]")
                            {
                                replacement = FindMethodBySig(bridgeType, "LoadBytes", "System.Byte[]");
                                actionNote = "内存字节动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                            }
                            else if (mr.Name == "Load" && mr.Parameters.Count == 2 && mr.Parameters[0].ParameterType.FullName == "System.Byte[]" && mr.Parameters[1].ParameterType.FullName == "System.Byte[]")
                            {
                                replacement = FindMethodBySig(bridgeType, "LoadBytes", "System.Byte[]", "System.Byte[]");
                                actionNote = "内存字节动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                            }
                        }
                        else if (decl == "System.Runtime.Loader.AssemblyLoadContext")
                        {
                            if (mr.Name == "LoadFromAssemblyPath" && mr.Parameters.Count == 1)
                            {
                                replacement = FindMethod(bridgeType, "LoadFromAssemblyPath", 2);
                                actionNote = "AssemblyLoadContext 动态加载已接入 AutoCompat 自动适配桥";
                            }
                            else if (mr.Name == "LoadFromStream" && mr.Parameters.Count == 1)
                            {
                                replacement = FindMethod(bridgeType, "LoadFromStream", 2);
                                actionNote = "流式动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                            }
                            else if (mr.Name == "LoadFromStream" && mr.Parameters.Count == 2)
                            {
                                replacement = FindMethod(bridgeType, "LoadFromStream", 3);
                                actionNote = "流式动态加载子 DLL 已接入 AutoCompat 自动适配桥";
                            }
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
                        else if (decl == "System.IO.StreamReader" && mr.Parameters.Count >= 1 && mr.Parameters.Count <= 2
                            && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            replacement = FindMatchingByExactParams(fileIoType, "NewStreamReader", mr.Parameters);
                            actionNote = "Windows StreamReader 路径大小写不敏感适配";
                        }
                        else if (decl == "System.IO.StreamWriter" && mr.Parameters.Count >= 1 && mr.Parameters.Count <= 3
                            && mr.Parameters[0].ParameterType.FullName == "System.String")
                        {
                            replacement = FindMatchingByExactParams(fileIoType, "NewStreamWriter", mr.Parameters);
                            actionNote = "Windows StreamWriter 路径大小写不敏感适配";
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

    // ---- Pass 3b: DynamicShader R32F Packed Depth -> Hardware Depth24 + RGBA8 on GLES 3.0 ----

    private static bool TryGetLdcI4(Instruction ins, out int value)
    {
        if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int iv) { value = iv; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_S && ins.Operand is sbyte sb) { value = sb; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_0) { value = 0; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_1) { value = 1; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_2) { value = 2; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_3) { value = 3; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_4) { value = 4; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_5) { value = 5; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_6) { value = 6; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_7) { value = 7; return true; }
        if (ins.OpCode == OpCodes.Ldc_I4_8) { value = 8; return true; }
        value = 0;
        return false;
    }

    private static int RewriteDynamicShaderPackedDepth(
        ModuleDefinition modModule,
        ModuleDefinition fixesModule,
        CompatRewriteResult result)
    {
        TypeDefinition? dofType = modModule.GetType("DynamicShader.Core.Rendering.DepthOfFieldRenderer");
        if (dofType == null)
            return 0;

        TypeDefinition? shimsType = fixesModule.GetType("SVMono.GameFixes.CompatGraphicsShims");
        if (shimsType == null)
            return 0;

        MethodDefinition? getFmtDef = FindMethod(shimsType, "GetPackedDepthSurfaceFormat", 0);
        MethodDefinition? getClearDef = FindMethod(shimsType, "GetPackedDepthClearOptions", 0);
        MethodDefinition? cfgDssDef = FindMethod(shimsType, "ConfigurePackedDepthStencilState", 1);
        MethodDefinition? getBlendDef = FindMethod(shimsType, "GetPackedDepthBlendState", 1);
        if (getFmtDef == null || getClearDef == null || cfgDssDef == null || getBlendDef == null)
            return 0;

        MethodReference getFmt = modModule.ImportReference(getFmtDef);
        MethodReference getClear = modModule.ImportReference(getClearDef);
        MethodReference cfgDss = modModule.ImportReference(cfgDssDef);
        MethodReference getBlend = modModule.ImportReference(getBlendDef);

        int edits = 0;

        // 1. EnsureTargets: SurfaceFormat.Single (13) -> GetPackedDepthSurfaceFormat() for _depth RT
        MethodDefinition? ensureTargets = dofType.Methods.FirstOrDefault(m => m.Name == "EnsureTargets" && m.HasBody);
        if (ensureTargets != null)
        {
            ensureTargets.Body.SimplifyMacros();
            var instrs = ensureTargets.Body.Instructions;
            bool modified = false;
            for (int i = 4; i + 1 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Newobj &&
                    instrs[i].Operand is MethodReference ctor &&
                    ctor.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.RenderTarget2D" &&
                    ctor.Parameters.Count == 8 &&
                    instrs[i + 1].OpCode == OpCodes.Stfld &&
                    instrs[i + 1].Operand is FieldReference fld &&
                    fld.Name == "_depth" &&
                    TryGetLdcI4(instrs[i - 4], out int fmtVal) && fmtVal == 13 &&
                    TryGetLdcI4(instrs[i - 3], out int depthVal) && depthVal == 3)
                {
                    instrs[i - 4].OpCode = OpCodes.Call;
                    instrs[i - 4].Operand = getFmt;
                    edits++;
                    modified = true;
                    break;
                }
            }
            if (modified)
                ensureTargets.Body.OptimizeMacros();
        }

        // 2. .cctor: enable hardware Depth24 LessEqual on MarkStanding & GroundBehindStanding
        //    (leave MaxBlend untouched so DrawShadowMask on GL_R8 keeps GL_MAX blending!).
        MethodDefinition? cctor = dofType.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
        if (cctor != null)
        {
            cctor.Body.SimplifyMacros();
            ILProcessor il = cctor.Body.GetILProcessor();
            var instrs = cctor.Body.Instructions;
            bool modified = false;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Stsfld &&
                    instrs[i].Operand is FieldReference sfld &&
                    (sfld.Name == "MarkStanding" || sfld.Name == "GroundBehindStanding"))
                {
                    Instruction target = instrs[i];
                    il.InsertBefore(target, il.Create(OpCodes.Dup));
                    il.InsertBefore(target, il.Create(OpCodes.Call, cfgDss));
                    i += 2;
                    edits++;
                    modified = true;
                }
            }
            if (modified)
                cctor.Body.OptimizeMacros();
        }

        // 3. DrawDepth: clear DepthBuffer too (7 vs 5) and swap MaxBlend -> BlendState.Opaque
        MethodDefinition? drawDepth = dofType.Methods.FirstOrDefault(m => m.Name == "DrawDepth" && m.HasBody);
        if (drawDepth != null)
        {
            drawDepth.Body.SimplifyMacros();
            ILProcessor il = drawDepth.Body.GetILProcessor();
            var instrs = drawDepth.Body.Instructions;
            bool modified = false;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (TryGetLdcI4(instrs[i], out int clearVal) && clearVal == 5)
                {
                    bool hitsClear = false;
                    for (int k = i + 1; k < instrs.Count && k <= i + 6; k++)
                    {
                        if ((instrs[k].OpCode == OpCodes.Callvirt || instrs[k].OpCode == OpCodes.Call) &&
                            instrs[k].Operand is MethodReference cm &&
                            cm.Name == "Clear" &&
                            cm.Parameters.Count == 4)
                        {
                            hitsClear = true;
                            break;
                        }
                    }
                    if (hitsClear)
                    {
                        instrs[i].OpCode = OpCodes.Call;
                        instrs[i].Operand = getClear;
                        edits++;
                        modified = true;
                    }
                }
                else if (instrs[i].OpCode == OpCodes.Ldsfld &&
                         instrs[i].Operand is FieldReference bfld &&
                         bfld.Name == "MaxBlend")
                {
                    Instruction after = instrs[i];
                    Instruction callGet = il.Create(OpCodes.Call, getBlend);
                    Instruction cast = il.Create(OpCodes.Castclass, bfld.FieldType);
                    il.InsertAfter(after, callGet);
                    il.InsertAfter(callGet, cast);
                    i += 2;
                    edits++;
                    modified = true;
                }
            }
            if (modified)
                drawDepth.Body.OptimizeMacros();
        }

        if (edits > 0)
            AddUnique(result.Actions, "适配 DynamicShader R32F 深度目标为 GLES 3.0 硬件 Depth24 + RGBA8 24位打包深度");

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

    // ---- Pass 5: Inheritance / Override Forwarding / Abstract Member Self-Healing (StS2 v11 parity) ----

    private static int AdaptInheritanceAndOverrides(
        ModuleDefinition modModule,
        ModuleDefinition gameModule,
        List<ModuleDefinition> hostModules,
        CompatRewriteResult result)
    {
        int edits = 0;
        int forwardCounter = 0;
        foreach (TypeDefinition type in EnumerateAllTypes(modModule))
        {
            if (type.IsInterface || type.BaseType == null)
                continue;

            List<TypeDefinition> hostChain = CollectHostBaseChain(type, modModule, gameModule, hostModules);
            if (hostChain.Count == 0)
                continue;

            // Collect methods already implemented by intermediate mod subclasses between `type` and the first host base.
            List<TypeDefinition> modChain = CollectModBaseChain(type, modModule);

            // 1. Heal virtual overrides: first try forwarding to a drifted virtual base (ReuseSlot), else convert to NewSlot.
            var snapshot = type.Methods.ToList();
            foreach (MethodDefinition m in snapshot)
            {
                if (!m.IsVirtual || m.IsNewSlot || m.IsAbstract)
                    continue;
                if (m.HasGenericParameters)
                    continue;

                if (FindExactVirtualInChain(hostChain, modChain, m) != null)
                    continue;

                if (TryAdaptVirtualOverride(type, m, hostChain, modModule, ref forwardCounter))
                {
                    edits++;
                    AddUnique(result.Actions, $"自动桥接旧版虚方法重写 {type.Name}.{m.Name}（已生成转发重写适配 1.6.15 签名）");
                    continue;
                }

                m.IsNewSlot = true;
                edits++;
                AddUnique(result.Actions, $"修复失效虚方法重写 {type.Name}.{m.Name}（已转为 NewSlot 避免类型加载崩溃）");
            }

            // 2. Synthesize stub implementations for newly added abstract members across the full host base chain.
            if (!type.IsAbstract)
            {
                foreach (MethodDefinition abs in CollectUnimplementedAbstracts(type, modChain, hostChain))
                {
                    if (abs.HasGenericParameters)
                        continue;

                    MethodAttributes attrs = MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.ReuseSlot;
                    attrs |= abs.IsFamily ? MethodAttributes.Family : MethodAttributes.Public;

                    var stub = new MethodDefinition(abs.Name, attrs, modModule.ImportReference(abs.ReturnType));
                    foreach (ParameterDefinition p in abs.Parameters)
                        stub.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, modModule.ImportReference(p.ParameterType)));

                    ILProcessor il = stub.Body.GetILProcessor();
                    EmitSafeDefaultValue(il, modModule, stub.ReturnType);
                    il.Emit(OpCodes.Ret);
                    type.Methods.Add(stub);
                    edits++;
                    AddUnique(result.Actions, $"自动补全缺失抽象成员 {type.Name}.{abs.Name} 以防止 TypeLoadException");
                }
            }
        }
        return edits;
    }

    private static bool TryAdaptVirtualOverride(
        TypeDefinition modType,
        MethodDefinition oldOverride,
        List<TypeDefinition> hostChain,
        ModuleDefinition modModule,
        ref int forwardCounter)
    {
        MethodDefinition? bestBase = null;
        int[]? bestMap = null;
        int bestScore = int.MinValue;

        foreach (TypeDefinition hostType in hostChain)
        {
            foreach (MethodDefinition cand in hostType.Methods)
            {
                if (!cand.IsVirtual || cand.IsFinal || cand.HasGenericParameters || cand.Name != oldOverride.Name)
                    continue;
                if (cand.Parameters.Count <= oldOverride.Parameters.Count)
                    continue;
                if (CanonicalTypeKey(cand.ReturnType) != CanonicalTypeKey(oldOverride.ReturnType))
                    continue;
                // Don't collide with an already existing exact override on modType.
                if (modType.Methods.Any(x => x.Name == cand.Name && ParametersMatchCanonical(x.Parameters, cand.Parameters)))
                    continue;

                if (!MatchSubsequence(oldOverride.Parameters, cand.Parameters, out int[] map, out int matchScore))
                    continue;

                int score = matchScore - (cand.Parameters.Count - oldOverride.Parameters.Count) * 5;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestBase = cand;
                    bestMap = map;
                }
            }
        }

        if (bestBase == null || bestMap == null)
            return false;

        // Rename mod's old override into a non-virtual helper and generate a real ReuseSlot forwarding override!
        string origName = oldOverride.Name;
        oldOverride.Name = $"__svcompat_orig_{origName}_{++forwardCounter}";
        oldOverride.IsVirtual = false;
        oldOverride.IsNewSlot = false;
        oldOverride.IsFinal = false;
        oldOverride.IsAbstract = false;

        MethodAttributes fwdAttrs = MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.ReuseSlot;
        fwdAttrs |= bestBase.IsFamily ? MethodAttributes.Family : MethodAttributes.Public;

        var fwd = new MethodDefinition(origName, fwdAttrs, modModule.ImportReference(bestBase.ReturnType));
        foreach (ParameterDefinition bp in bestBase.Parameters)
            fwd.Parameters.Add(new ParameterDefinition(bp.Name, bp.Attributes, modModule.ImportReference(bp.ParameterType)));

        ILProcessor il = fwd.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0); // this
        for (int k = 0; k < oldOverride.Parameters.Count; k++)
        {
            int baseParamIdx = bestMap[k];
            il.Emit(OpCodes.Ldarg, fwd.Parameters[baseParamIdx]);
        }
        il.Emit(OpCodes.Call, oldOverride);
        il.Emit(OpCodes.Ret);
        fwd.Body.OptimizeMacros();
        modType.Methods.Add(fwd);
        return true;
    }

    // ---- Pass 6: Scored Subsequence Drifted Call & Constructor Rewriting (StS2 v11 parity) ----

    private static int RewriteDriftedGameCalls(
        ModuleDefinition modModule,
        ModuleDefinition gameModule,
        List<ModuleDefinition> hostModules,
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
                    bool isNewObj = (ins.OpCode == OpCodes.Newobj);
                    if (!isNewObj && ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                        continue;
                    if (ins.Operand is not MethodReference mr)
                        continue;
                    if (mr.HasGenericParameters || mr is GenericInstanceMethod)
                        continue;
                    if (mr.DeclaringType is GenericInstanceType)
                        continue;
                    if (!IsHostScope(mr.DeclaringType?.Scope))
                        continue;

                    TypeDefinition? hostType = FindHostType(mr.DeclaringType!.FullName, gameModule, hostModules);
                    if (hostType == null)
                        continue;

                    List<TypeDefinition> chain = CollectHostHierarchyFromType(hostType, gameModule, hostModules);
                    if (FindExactMethodInChain(chain, mr, isNewObj) != null)
                        continue;

                    MethodDefinition? candidate = FindBestDriftedCandidate(
                        chain, mr, isNewObj,
                        out int[]? argMap, out int extraDefaults, out bool popRet, out bool pushDefaultRet);
                    if (candidate == null || argMap == null)
                        continue;

                    // Verify whether all inserted defaults are strictly trailing or require mid-stack spilling.
                    bool isTrailingOnly = true;
                    for (int k = 0; k < argMap.Length; k++)
                    {
                        if (argMap[k] != k)
                        {
                            isTrailingOnly = false;
                            break;
                        }
                    }

                    // Mid-argument insertion requires spilling caller args into temp locals; skip if any caller arg is ByRef.
                    if (!isTrailingOnly && mr.Parameters.Any(p => p.ParameterType.IsByReference))
                        continue;

                    if (!modified)
                    {
                        method.Body.SimplifyMacros();
                        modified = true;
                    }

                    var preInstrs = new List<Instruction>();
                    ILProcessor il = method.Body.GetILProcessor();

                    if (isTrailingOnly)
                    {
                        for (int pIdx = mr.Parameters.Count; pIdx < candidate.Parameters.Count; pIdx++)
                            AppendDefaultParamInstructions(preInstrs, method.Body, modModule, candidate.Parameters[pIdx]);
                    }
                    else
                    {
                        int nArgs = mr.Parameters.Count;
                        var temps = new VariableDefinition[nArgs];
                        for (int k = 0; k < nArgs; k++)
                        {
                            temps[k] = new VariableDefinition(modModule.ImportReference(mr.Parameters[k].ParameterType));
                            method.Body.Variables.Add(temps[k]);
                        }
                        method.Body.InitLocals = true;
                        for (int k = nArgs - 1; k >= 0; k--)
                            preInstrs.Add(il.Create(OpCodes.Stloc, temps[k]));

                        int callerCursor = 0;
                        for (int pIdx = 0; pIdx < candidate.Parameters.Count; pIdx++)
                        {
                            if (callerCursor < nArgs && argMap[callerCursor] == pIdx)
                            {
                                preInstrs.Add(il.Create(OpCodes.Ldloc, temps[callerCursor]));
                                callerCursor++;
                            }
                            else
                            {
                                AppendDefaultParamInstructions(preInstrs, method.Body, modModule, candidate.Parameters[pIdx]);
                            }
                        }
                    }

                    if (preInstrs.Count > 0)
                    {
                        InsertBeforePreservingBranches(method.Body, ins, preInstrs);
                        i += preInstrs.Count;
                    }

                    ins.Operand = modModule.ImportReference(candidate);

                    if (!isNewObj && popRet)
                    {
                        il.InsertAfter(ins, il.Create(OpCodes.Pop));
                        i++;
                    }
                    else if (!isNewObj && pushDefaultRet)
                    {
                        var retInstrs = new List<Instruction>();
                        AppendDefaultValueInstructions(retInstrs, method.Body, modModule, mr.ReturnType);
                        Instruction anchor = ins;
                        foreach (Instruction ri in retInstrs)
                        {
                            il.InsertAfter(anchor, ri);
                            anchor = ri;
                            i++;
                        }
                    }

                    edits++;
                    string kindLabel = isNewObj ? "构造" : "调用";
                    AddUnique(result.Actions, $"自动适配版本漂移{kindLabel} {hostType.Name}.{mr.Name}（{mr.Parameters.Count}参 -> {candidate.Parameters.Count}参，补齐 {extraDefaults} 个默认参数）");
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

    private static bool IsHostScope(IMetadataScope? scope)
    {
        if (scope == null) return false;
        string n = scope.Name ?? "";
        return string.Equals(n, "Stardew Valley", StringComparison.OrdinalIgnoreCase)
            || string.Equals(n, "StardewValley", StringComparison.OrdinalIgnoreCase)
            || string.Equals(n, "StardewValley.GameData", StringComparison.OrdinalIgnoreCase)
            || string.Equals(n, "MonoGame.Framework", StringComparison.OrdinalIgnoreCase)
            || string.Equals(n, "StardewModdingAPI", StringComparison.OrdinalIgnoreCase);
    }

    private static TypeDefinition? FindHostType(string fullName, ModuleDefinition gameModule, List<ModuleDefinition> hostModules)
    {
        TypeDefinition? td = gameModule.GetType(fullName);
        if (td != null) return td;
        foreach (ModuleDefinition hm in hostModules)
        {
            td = hm.GetType(fullName);
            if (td != null) return td;
        }
        return null;
    }

    private static List<TypeDefinition> CollectModBaseChain(TypeDefinition start, ModuleDefinition modModule)
    {
        var chain = new List<TypeDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TypeReference? bt = start.BaseType;
        while (bt != null && seen.Add(bt.FullName))
        {
            if (bt.Scope == modModule || string.Equals(bt.Scope?.Name, modModule.Assembly?.Name?.Name, StringComparison.OrdinalIgnoreCase))
            {
                TypeDefinition? modBase = modModule.GetType(bt.FullName);
                if (modBase == null) break;
                chain.Add(modBase);
                bt = modBase.BaseType;
            }
            else
            {
                break;
            }
        }
        return chain;
    }

    private static List<TypeDefinition> CollectHostBaseChain(
        TypeDefinition start,
        ModuleDefinition modModule,
        ModuleDefinition gameModule,
        List<ModuleDefinition> hostModules)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TypeReference? bt = start.BaseType;
        while (bt != null && seen.Add(bt.FullName))
        {
            if (bt.Scope == modModule || string.Equals(bt.Scope?.Name, modModule.Assembly?.Name?.Name, StringComparison.OrdinalIgnoreCase))
            {
                TypeDefinition? modBase = modModule.GetType(bt.FullName);
                if (modBase == null) break;
                bt = modBase.BaseType;
                continue;
            }
            if (IsHostScope(bt.Scope))
            {
                TypeDefinition? hostBase = FindHostType(bt.FullName, gameModule, hostModules);
                if (hostBase != null)
                    return CollectHostHierarchyFromType(hostBase, gameModule, hostModules);
            }
            break;
        }
        return new List<TypeDefinition>();
    }

    private static List<TypeDefinition> CollectHostHierarchyFromType(
        TypeDefinition start,
        ModuleDefinition gameModule,
        List<ModuleDefinition> hostModules)
    {
        var list = new List<TypeDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TypeDefinition? cur = start;
        while (cur != null && seen.Add(cur.FullName))
        {
            list.Add(cur);
            cur = cur.BaseType != null ? FindHostType(cur.BaseType.FullName, gameModule, hostModules) : null;
        }
        return list;
    }

    private static string CanonicalTypeKey(TypeReference tr)
    {
        while (tr is RequiredModifierType rmt) tr = rmt.ElementType;
        while (tr is OptionalModifierType omt) tr = omt.ElementType;
        return tr.FullName;
    }

    private static bool IsInt32OrEnum(TypeReference tr)
    {
        string key = CanonicalTypeKey(tr);
        if (key == "System.Int32" || key == "System.UInt32" || key == "System.Byte" || key == "System.SByte" || key == "System.Int16" || key == "System.UInt16")
            return true;
        try
        {
            TypeDefinition? td = tr.Resolve();
            if (td != null && td.IsEnum)
                return true;
        }
        catch { }
        return false;
    }

    private static int ParameterCompatScore(TypeReference callerType, TypeReference targetType)
    {
        string cKey = CanonicalTypeKey(callerType);
        string tKey = CanonicalTypeKey(targetType);
        if (cKey == tKey)
            return 100;
        if (tKey == "System.Object" && !callerType.IsValueType && !callerType.IsByReference)
            return 40;
        if (IsInt32OrEnum(callerType) && IsInt32OrEnum(targetType))
            return 60;
        return -1;
    }

    private static bool MatchSubsequence(
        Mono.Collections.Generic.Collection<ParameterDefinition> callerParams,
        Mono.Collections.Generic.Collection<ParameterDefinition> targetParams,
        out int[] map,
        out int totalScore)
    {
        int n = callerParams.Count;
        int m = targetParams.Count;
        map = new int[n];
        totalScore = 0;
        if (n > m) return false;

        int j = 0;
        for (int i = 0; i < n; i++)
        {
            bool matched = false;
            while (j < m)
            {
                int sc = ParameterCompatScore(callerParams[i].ParameterType, targetParams[j].ParameterType);
                if (sc > 0)
                {
                    map[i] = j;
                    totalScore += sc;
                    j++;
                    matched = true;
                    break;
                }
                j++;
            }
            if (!matched)
                return false;
        }
        return true;
    }

    private static bool CanSupplyDefaultForParameter(ParameterDefinition p)
    {
        if (p.ParameterType.IsByReference)
            return false;
        return p.HasDefault || p.IsOptional;
    }

    private static MethodDefinition? FindExactMethodInChain(List<TypeDefinition> chain, MethodReference target, bool isNewObj)
    {
        foreach (TypeDefinition cur in chain)
        {
            foreach (MethodDefinition m in cur.Methods)
            {
                if (m.Name == target.Name && m.HasThis == target.HasThis
                    && m.Parameters.Count == target.Parameters.Count
                    && CanonicalTypeKey(m.ReturnType) == CanonicalTypeKey(target.ReturnType)
                    && ParametersMatchCanonical(m.Parameters, target.Parameters))
                    return m;
            }
            if (isNewObj) break; // Constructors are not inherited
        }
        return null;
    }

    private static MethodDefinition? FindBestDriftedCandidate(
        List<TypeDefinition> chain,
        MethodReference target,
        bool isNewObj,
        out int[]? bestMap,
        out int bestExtraDefaults,
        out bool bestPopRet,
        out bool bestPushDefaultRet)
    {
        bestMap = null;
        bestExtraDefaults = 0;
        bestPopRet = false;
        bestPushDefaultRet = false;
        MethodDefinition? best = null;
        int bestScore = int.MinValue;

        for (int depth = 0; depth < chain.Count; depth++)
        {
            TypeDefinition cur = chain[depth];
            foreach (MethodDefinition m in cur.Methods)
            {
                if (m.Name != target.Name || m.HasThis != target.HasThis || m.HasGenericParameters)
                    continue;
                if (m.Parameters.Count < target.Parameters.Count)
                    continue;

                if (!MatchSubsequence(target.Parameters, m.Parameters, out int[] map, out int matchScore))
                    continue;

                var mappedSet = new HashSet<int>(map);
                bool defaultsOk = true;
                for (int pIdx = 0; pIdx < m.Parameters.Count; pIdx++)
                {
                    if (!mappedSet.Contains(pIdx) && !CanSupplyDefaultForParameter(m.Parameters[pIdx]))
                    {
                        defaultsOk = false;
                        break;
                    }
                }
                if (!defaultsOk)
                    continue;

                bool popRet = false;
                bool pushDef = false;
                string targetRet = CanonicalTypeKey(target.ReturnType);
                string actualRet = CanonicalTypeKey(m.ReturnType);
                int retBonus = 0;
                if (isNewObj)
                {
                    retBonus = 50;
                }
                else if (actualRet == targetRet)
                {
                    retBonus = 50;
                }
                else if (targetRet == "System.Void" && actualRet != "System.Void")
                {
                    popRet = true;
                    retBonus = 10;
                }
                else if (targetRet != "System.Void" && actualRet == "System.Void")
                {
                    pushDef = true;
                    retBonus = 5;
                }
                else
                {
                    continue;
                }

                int extra = m.Parameters.Count - target.Parameters.Count;
                int score = matchScore + retBonus - depth * 10 - extra * 8;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = m;
                    bestMap = map;
                    bestExtraDefaults = extra;
                    bestPopRet = popRet;
                    bestPushDefaultRet = pushDef;
                }
            }
            if (isNewObj) break;
        }
        return best;
    }

    private static MethodDefinition? FindExactVirtualInChain(
        List<TypeDefinition> hostChain,
        List<TypeDefinition> modChain,
        MethodDefinition derived)
    {
        foreach (TypeDefinition mt in modChain)
        {
            foreach (MethodDefinition m in mt.Methods)
            {
                if (m.IsVirtual && m.Name == derived.Name && ParametersMatchCanonical(m.Parameters, derived.Parameters))
                    return m;
            }
        }
        foreach (TypeDefinition ht in hostChain)
        {
            foreach (MethodDefinition m in ht.Methods)
            {
                if (m.IsVirtual && m.Name == derived.Name && ParametersMatchCanonical(m.Parameters, derived.Parameters))
                    return m;
            }
        }
        return null;
    }

    private static IEnumerable<MethodDefinition> CollectUnimplementedAbstracts(
        TypeDefinition modType,
        List<TypeDefinition> modChain,
        List<TypeDefinition> hostChain)
    {
        var implemented = new List<MethodDefinition>();
        var result = new List<MethodDefinition>();

        void RecordFrom(TypeDefinition t)
        {
            foreach (MethodDefinition m in t.Methods)
            {
                if (!m.IsAbstract)
                {
                    if (m.IsVirtual)
                        implemented.Add(m);
                }
                else
                {
                    bool alreadyImpl = implemented.Any(impl => impl.Name == m.Name && ParametersMatchCanonical(impl.Parameters, m.Parameters));
                    bool alreadyAdded = result.Any(r => r.Name == m.Name && ParametersMatchCanonical(r.Parameters, m.Parameters));
                    if (!alreadyImpl && !alreadyAdded)
                        result.Add(m);
                }
            }
        }

        RecordFrom(modType);
        foreach (TypeDefinition mt in modChain) RecordFrom(mt);
        foreach (TypeDefinition ht in hostChain) RecordFrom(ht);
        return result;
    }

    private static bool ParametersMatchCanonical(Mono.Collections.Generic.Collection<ParameterDefinition> a, Mono.Collections.Generic.Collection<ParameterDefinition> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (CanonicalTypeKey(a[i].ParameterType) != CanonicalTypeKey(b[i].ParameterType)) return false;
        return true;
    }

    private static void InsertBeforePreservingBranches(MethodBody body, Instruction target, List<Instruction> toInsert)
    {
        if (toInsert.Count == 0) return;
        ILProcessor il = body.GetILProcessor();
        Instruction first = toInsert[0];
        foreach (Instruction ins in toInsert)
            il.InsertBefore(target, ins);

        foreach (Instruction ins in body.Instructions)
        {
            if (ReferenceEquals(ins.Operand, target))
            {
                ins.Operand = first;
            }
            else if (ins.Operand is Instruction[] switchTargets)
            {
                for (int s = 0; s < switchTargets.Length; s++)
                {
                    if (ReferenceEquals(switchTargets[s], target))
                        switchTargets[s] = first;
                }
            }
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (ReferenceEquals(eh.TryStart, target)) eh.TryStart = first;
            if (ReferenceEquals(eh.TryEnd, target)) eh.TryEnd = first;
            if (ReferenceEquals(eh.HandlerStart, target)) eh.HandlerStart = first;
            if (ReferenceEquals(eh.HandlerEnd, target)) eh.HandlerEnd = first;
            if (ReferenceEquals(eh.FilterStart, target)) eh.FilterStart = first;
        }
    }

    private static void AppendDefaultParamInstructions(List<Instruction> list, MethodBody body, ModuleDefinition mod, ParameterDefinition pd)
    {
        if (pd.HasConstant && pd.Constant != null)
        {
            switch (pd.Constant)
            {
                case bool b: list.Add(Instruction.Create(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0)); return;
                case byte u1: list.Add(Instruction.Create(OpCodes.Ldc_I4, (int)u1)); return;
                case sbyte i1: list.Add(Instruction.Create(OpCodes.Ldc_I4, (int)i1)); return;
                case short i2: list.Add(Instruction.Create(OpCodes.Ldc_I4, (int)i2)); return;
                case ushort u2: list.Add(Instruction.Create(OpCodes.Ldc_I4, (int)u2)); return;
                case int i4: list.Add(Instruction.Create(OpCodes.Ldc_I4, i4)); return;
                case uint u4: list.Add(Instruction.Create(OpCodes.Ldc_I4, unchecked((int)u4))); return;
                case long i8: list.Add(Instruction.Create(OpCodes.Ldc_I8, i8)); return;
                case float r4: list.Add(Instruction.Create(OpCodes.Ldc_R4, r4)); return;
                case double r8: list.Add(Instruction.Create(OpCodes.Ldc_R8, r8)); return;
                case string s: list.Add(Instruction.Create(OpCodes.Ldstr, s)); return;
            }
        }
        AppendDefaultValueInstructions(list, body, mod, pd.ParameterType);
    }

    private static void AppendDefaultValueInstructions(List<Instruction> list, MethodBody body, ModuleDefinition mod, TypeReference tr)
    {
        string key = CanonicalTypeKey(tr);
        if (key == "System.Void")
            return;
        if (!tr.IsValueType)
        {
            list.Add(Instruction.Create(OpCodes.Ldnull));
            return;
        }
        switch (key)
        {
            case "System.Boolean":
            case "System.Byte":
            case "System.SByte":
            case "System.Int16":
            case "System.UInt16":
            case "System.Char":
            case "System.Int32":
            case "System.UInt32":
                list.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                break;
            case "System.Int64":
            case "System.UInt64":
                list.Add(Instruction.Create(OpCodes.Ldc_I8, 0L));
                break;
            case "System.Single":
                list.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));
                break;
            case "System.Double":
                list.Add(Instruction.Create(OpCodes.Ldc_R8, 0d));
                break;
            case "System.IntPtr":
                list.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                list.Add(Instruction.Create(OpCodes.Conv_I));
                break;
            case "System.UIntPtr":
                list.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                list.Add(Instruction.Create(OpCodes.Conv_U));
                break;
            default:
                TypeReference imported = mod.ImportReference(tr);
                var local = new VariableDefinition(imported);
                body.Variables.Add(local);
                body.InitLocals = true;
                list.Add(Instruction.Create(OpCodes.Ldloca, local));
                list.Add(Instruction.Create(OpCodes.Initobj, imported));
                list.Add(Instruction.Create(OpCodes.Ldloc, local));
                break;
        }
    }

    private static void EmitSafeDefaultValue(ILProcessor il, ModuleDefinition mod, TypeReference returnType)
    {
        if (CanonicalTypeKey(returnType) == "System.Threading.Tasks.Task")
        {
            var completedProp = typeof(Task).GetProperty("CompletedTask", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (completedProp?.GetMethod != null)
            {
                il.Emit(OpCodes.Call, mod.ImportReference(completedProp.GetMethod));
                return;
            }
        }
        EmitDefaultReturn(il, mod, returnType);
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

    private static MethodDefinition? FindMatchingByExactParams(TypeDefinition targetType, string targetName, Mono.Collections.Generic.Collection<ParameterDefinition> ps)
    {
        return targetType.Methods.FirstOrDefault(m =>
            m.Name == targetName && m.Parameters.Count == ps.Count
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(ps.Select(p => p.ParameterType.FullName)));
    }

    private static MethodDefinition? FindMatchingFileIo(TypeDefinition fileIoType, string methodName, Mono.Collections.Generic.Collection<ParameterDefinition> ps)
    {
        string targetName = methodName switch
        {
            "Exists" => "FileExists",
            "Copy" => "FileCopy",
            "Move" => "FileMove",
            "Delete" => "FileDelete",
            _ => methodName,
        };
        return FindMatchingByExactParams(fileIoType, targetName, ps);
    }

    private static MethodDefinition? FindMatchingDirectoryIo(TypeDefinition fileIoType, string methodName, Mono.Collections.Generic.Collection<ParameterDefinition> ps)
    {
        string targetName = methodName switch
        {
            "Exists" => "DirectoryExists",
            "Delete" => "DirectoryDelete",
            "Move" => "DirectoryMove",
            _ => methodName,
        };
        return FindMatchingByExactParams(fileIoType, targetName, ps);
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
            foreach (ModuleDefinition hm in CachedHostModules)
                hm.Dispose();
            CachedHostModules.Clear();

            cachedGamePath = gamePath;
            cachedGameHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(gamePath))).Substring(0, 12).ToLowerInvariant();
            cachedGameModule = ModuleDefinition.ReadModule(gamePath, new ReaderParameters
            {
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });

            string? dir = Path.GetDirectoryName(gamePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                foreach (string sibling in new[] { "StardewValley.GameData.dll", "MonoGame.Framework.dll", "StardewModdingAPI.dll" })
                {
                    string sp = Path.Combine(dir!, sibling);
                    if (!File.Exists(sp)) continue;
                    try
                    {
                        CachedHostModules.Add(ModuleDefinition.ReadModule(sp, new ReaderParameters
                        {
                            InMemory = true,
                            ReadingMode = ReadingMode.Deferred,
                        }));
                    }
                    catch { }
                }
            }
        }
    }

    /// <summary>
    /// Releases the in-memory Stardew Valley.dll + sibling host Mono.Cecil ASTs
    /// after mod loading finishes, saving ~60-100 MB of RAM on iOS devices.
    /// </summary>
    public static void ReleaseCachedGameModule()
    {
        lock (GameModuleSync)
        {
            cachedGameModule?.Dispose();
            cachedGameModule = null;
            cachedGamePath = null;
            foreach (ModuleDefinition hm in CachedHostModules)
                hm.Dispose();
            CachedHostModules.Clear();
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
