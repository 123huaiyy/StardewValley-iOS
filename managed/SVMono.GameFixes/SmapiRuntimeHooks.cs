using System.Reflection;
using System.Runtime.InteropServices;

namespace SVMono.GameFixes;

/// <summary>
/// Runtime entry hooks invoked by our patched StardewModdingAPI.dll (SMAPI 4.5.2).
/// Connects SMAPI's mod loader to ModControlStore, ModCrashSentinel, and ModCompatRewriter.
/// </summary>
public static class SmapiRuntimeHooks
{
    [DllImport("__Internal", EntryPoint = "sv_overlay_set_loading_status")]
    private static extern void NativeSetLoadingStatus([MarshalAs(UnmanagedType.LPUTF8Str)] string status);

    public static string? ActiveModId { get; private set; }
    public static string? ActiveModName { get; private set; }
    public static string? ActiveModDir { get; private set; }
    public static string? ActiveModEntryDll { get; private set; }
    public static int LoadedModCount { get; private set; }

    private static long lastStatusTickMs;
    private static int pendingReportWrites;

    public static void ReportLoadingStatus(string status)
    {
        if (!OperatingSystem.IsIOS())
            return;
        try
        {
            NativeSetLoadingStatus(status ?? "");
        }
        catch
        {
            // Never disrupt startup if native overlay is unavailable.
        }
    }

    public static void InitializeSession()
    {
        try
        {
            LoadedModCount = 0;
            pendingReportWrites = 0;
            lastStatusTickMs = 0;

            Directory.CreateDirectory(ModControlStore.DocumentsDir);
            Directory.CreateDirectory(ModControlStore.ModsDir);
            Directory.CreateDirectory(ModControlStore.StardewDataDir);
            Directory.CreateDirectory(Path.Combine(ModControlStore.StardewDataDir, "Saves"));
            Directory.CreateDirectory(Path.Combine(ModControlStore.StardewDataDir, "ErrorLogs"));

            ModControlStore.BeginSessionReport("1.6.15");
            ModControlStore.MigrateEngineVersionIfNeeded(ModCompatRewriter.EngineVersion);
            CrashSentinelRecord? crashed = ModCrashSentinel.CheckAndQuarantinePreviousCrash();
            if (crashed != null)
            {
                Console.WriteLine($"[SVMono] Auto-quarantined previously crashing mod: {crashed.ModId} ({crashed.ModName})");
            }
            ModControlStore.FlushReport();
            Console.WriteLine($"[SVMono] Session initialized (Docs={ModControlStore.DocumentsDir}, AutoCompat={ModControlStore.IsAutoCompatEnabled})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] InitializeSession warning: {ex.Message}");
        }
    }

    public static string GetIOSAppDataPath() => ModControlStore.StardewDataDir;
    public static string GetIOSModsPath() => ModControlStore.ModsDir;

    /// <summary>
    /// Checked at the start of SMAPI SCore.TryLoadMod. Returns true if the mod must be skipped
    /// (disabled by user in SwiftUI Mod Manager, quarantined by Crash Sentinel, or inside cache dir).
    /// </summary>
    public static bool ShouldSkipMod(string? uniqueId, string? modName, string? directoryPath, out string? skipReason)
    {
        skipReason = null;
        if (ModControlStore.ShouldSkipDirectory(directoryPath))
        {
            skipReason = "SVMono internal cache directory";
            return true;
        }

        string id = string.IsNullOrWhiteSpace(uniqueId) ? Path.GetFileName(directoryPath ?? "") : uniqueId!;
        if (string.IsNullOrWhiteSpace(id))
            return false;

        ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(id);
        entry.Name = string.IsNullOrWhiteSpace(modName) ? id : modName!;
        entry.Path = directoryPath ?? "";

        if (ModControlStore.IsDisabledByUser(id))
        {
            entry.Status = "disabled";
            entry.Summary = "已在模组管理器中手动关闭";
            FlushReportThrottled(force: false);
            skipReason = "disabled in SVMono Mod Manager";
            Console.WriteLine($"[SVMono] Skipping disabled mod: {id}");
            return true;
        }

        if (ModControlStore.TryGetQuarantine(id, out QuarantinedModInfo? q) && q != null)
        {
            entry.Status = "quarantined";
            entry.Summary = q.Reason;
            if (!entry.Errors.Contains(q.Reason))
                entry.Errors.Add(q.Reason);
            FlushReportThrottled(force: true);
            skipReason = $"quarantined after crash: {q.Reason}";
            Console.WriteLine($"[SVMono] Skipping quarantined mod: {id} ({q.Reason})");
            return true;
        }

        return false;
    }

    public static void BeginModLoad(string? uniqueId, string? modName, string? directoryPath, string? entryDll = null)
    {
        string id = string.IsNullOrWhiteSpace(uniqueId) ? Path.GetFileName(directoryPath ?? "unknown") : uniqueId!;
        ActiveModId = id;
        ActiveModName = string.IsNullOrWhiteSpace(modName) ? id : modName!;
        ActiveModDir = directoryPath;
        ActiveModEntryDll = entryDll;
        LoadedModCount++;

        ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(id);
        entry.Name = ActiveModName;
        entry.Path = directoryPath ?? "";
        entry.Status = "loading";
        ModCrashSentinel.Enter(id, ActiveModName, "加载与初始化");

        long now = Environment.TickCount64;
        if (LoadedModCount <= 5 || now - lastStatusTickMs >= 100)
        {
            lastStatusTickMs = now;
            string shortName = ActiveModName.Length > 28 ? ActiveModName.Substring(0, 27) + "…" : ActiveModName;
            ReportLoadingStatus($"正在加载模组 (第 {LoadedModCount} 个): {shortName}");
        }
    }

    /// <summary>
    /// Injected at the top of SMAPI SCore.TryLoadMod(IModMetadata mod, ...).
    /// Marks disabled/quarantined mods as Failed (DisabledByDotConvention) so SMAPI skips them cleanly,
    /// or arms ModCrashSentinel for active mods.
    /// </summary>
    public static void OnTryLoadModEnter(object? modMetadata)
    {
        if (modMetadata == null)
            return;

        try
        {
            ExtractModInfo(modMetadata, out string? id, out string? name, out string? version, out string? dir, out string? entryDll);
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(version))
            {
                ModCompatEntry e = ModControlStore.GetOrCreateReportEntry(id!);
                e.Version = version!;
            }

            if (ShouldSkipMod(id, name, dir, out string? skipReason))
            {
                MarkModSkipped(modMetadata, skipReason ?? "Skipped by SVMono");
                return;
            }

            BeginModLoad(id, name, dir, entryDll);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] OnTryLoadModEnter warning: {ex.Message}");
        }
    }

    /// <summary>
    /// Injected before every return of SMAPI SCore.TryLoadMod.
    /// Disarms ModCrashSentinel and flushes per-mod status into mods_compat_report.json.
    /// </summary>
    public static void OnTryLoadModExit(object? modMetadata, bool succeeded)
    {
        try
        {
            string? id = ActiveModId;
            string? err = null;
            if (modMetadata != null)
            {
                ExtractModInfo(modMetadata, out string? parsedId, out _, out _, out _, out _);
                if (!string.IsNullOrWhiteSpace(parsedId))
                    id = parsedId;
                if (!succeeded)
                {
                    err = modMetadata.GetType().GetProperty("Error")?.GetValue(modMetadata) as string
                        ?? modMetadata.GetType().GetProperty("ErrorDetails")?.GetValue(modMetadata) as string;
                }
            }
            EndModLoad(id, succeeded, err);
        }
        catch (Exception ex)
        {
            ModCrashSentinel.Leave();
            Console.WriteLine($"[SVMono] OnTryLoadModExit warning: {ex.Message}");
        }
    }

    private static void ExtractModInfo(object modMetadata, out string? uniqueId, out string? displayName, out string? version, out string? directoryPath, out string? entryDll)
    {
        Type t = modMetadata.GetType();
        displayName = t.GetProperty("DisplayName")?.GetValue(modMetadata) as string;
        directoryPath = t.GetProperty("DirectoryPath")?.GetValue(modMetadata) as string;
        object? manifest = t.GetProperty("Manifest")?.GetValue(modMetadata);
        if (manifest != null)
        {
            Type mt = manifest.GetType();
            uniqueId = mt.GetProperty("UniqueID")?.GetValue(manifest) as string;
            version = mt.GetProperty("Version")?.GetValue(manifest)?.ToString();
            entryDll = mt.GetProperty("EntryDll")?.GetValue(manifest) as string;
        }
        else
        {
            uniqueId = null;
            version = null;
            entryDll = null;
        }
    }

    private static void MarkModSkipped(object modMetadata, string reason)
    {
        try
        {
            Type t = modMetadata.GetType();
            MethodInfo? setStatus = t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "SetStatus" && m.GetParameters().Length >= 3);
            if (setStatus == null)
                return;

            ParameterInfo[] ps = setStatus.GetParameters();
            object failedStatus = Enum.Parse(ps[0].ParameterType, "Failed");
            object disabledReason = Enum.Parse(ps[1].ParameterType, "DisabledByDotConvention");
            object?[] args = ps.Length == 4
                ? new object?[] { failedStatus, disabledReason, reason, reason }
                : new object?[] { failedStatus, disabledReason, reason };
            setStatus.Invoke(modMetadata, args);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] MarkModSkipped warning: {ex.Message}");
        }
    }

    public static void EndModLoad(string? uniqueId, bool succeeded, string? errorPhrase)
    {
        string id = !string.IsNullOrWhiteSpace(uniqueId) ? uniqueId! : (ActiveModId ?? "");
        ModCrashSentinel.Leave();

        if (!string.IsNullOrWhiteSpace(id))
        {
            ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(id);
            if (succeeded)
            {
                entry.Status = entry.Rewrites > 0 ? "adapted" : "ok";
                if (string.IsNullOrWhiteSpace(entry.Summary))
                    entry.Summary = entry.Rewrites > 0 ? $"已自动修复 {entry.Rewrites} 项兼容问题并成功加载" : "原生兼容，已正常加载";
            }
            else
            {
                if (entry.Status != "disabled" && entry.Status != "quarantined")
                {
                    entry.Status = "failed";
                    entry.Summary = string.IsNullOrWhiteSpace(errorPhrase) ? "加载失败" : errorPhrase!;
                    if (!string.IsNullOrWhiteSpace(errorPhrase) && !entry.Errors.Contains(errorPhrase!))
                        entry.Errors.Add(errorPhrase!);
                }
            }
            FlushReportThrottled(force: !succeeded);
        }

        ActiveModId = null;
        ActiveModName = null;
        ActiveModDir = null;
        ActiveModEntryDll = null;
    }

    private static void FlushReportThrottled(bool force)
    {
        pendingReportWrites++;
        if (force || pendingReportWrites >= 25)
        {
            pendingReportWrites = 0;
            ModControlStore.FlushReport();
        }
    }

    /// <summary>
    /// Drop-in 2-arg replacement for Assembly.Load(byte[], byte[]) inside SMAPI AssemblyLoader.Load.
    /// </summary>
    public static Assembly LoadModAssemblyFromBytes2(byte[] rawAssembly, byte[]? rawSymbols)
    {
        string orig = !string.IsNullOrWhiteSpace(ActiveModDir) && !string.IsNullOrWhiteSpace(ActiveModEntryDll)
            ? Path.Combine(ActiveModDir!, ActiveModEntryDll!)
            : Path.Combine(ModControlStore.ModsDir, (ActiveModId ?? "mod") + ".dll");
        return LoadModAssemblyFromBytes(rawAssembly, rawSymbols, orig);
    }

    /// <summary>
    /// Intercepts SMAPI AssemblyLoader's Assembly.Load(byte[], byte[]) for SMAPI-rewritten mods.
    /// Runs SVMono AutoCompat on top, writes into Documents/mods/.svcompat_cache/, and loads via
    /// Assembly.LoadFrom so Mono 9's C-level /Documents/mods/ drift fixer & IsDynamicCodeCompiled=true activate!
    /// </summary>
    public static Assembly LoadModAssemblyFromBytes(byte[] rawAssembly, byte[]? rawSymbols, string? originalFilePath)
    {
        string orig = string.IsNullOrWhiteSpace(originalFilePath)
            ? Path.Combine(ModControlStore.ModsDir, (ActiveModId ?? "mod") + ".dll")
            : originalFilePath!;
        string modId = ActiveModId ?? Path.GetFileNameWithoutExtension(orig);

        ModCrashSentinel.UpdatePhase($"AutoCompat 修复 {Path.GetFileName(orig)}");
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssemblyFromBytes(modId, orig, rawAssembly);
        MergeRewriteIntoReport(modId, rewrite);

        if (rewrite.RewriteCount > 0)
        {
            Console.WriteLine($"[SVMono] AutoCompat repaired '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache}): {Path.GetFileName(orig)}");
        }

        ModCrashSentinel.UpdatePhase($"载入程序集 {Path.GetFileName(orig)}");
        Assembly loaded = Assembly.LoadFrom(rewrite.LoadedPath);
        CompatAssemblyBridge.RegisterLoadedAssembly(loaded, orig);
        return loaded;
    }

    /// <summary>
    /// Intercepts SMAPI AssemblyLoader's Assembly.UnsafeLoadFrom(string) for unmodified mods.
    /// </summary>
    public static Assembly LoadModAssemblyFromFile(string assemblyFilePath)
    {
        string realPath = CompatFileIo.NormalizeReadPath(assemblyFilePath);
        string modId = ActiveModId ?? Path.GetFileNameWithoutExtension(realPath);

        ModCrashSentinel.UpdatePhase($"AutoCompat 修复 {Path.GetFileName(realPath)}");
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        MergeRewriteIntoReport(modId, rewrite);

        if (rewrite.RewriteCount > 0)
        {
            Console.WriteLine($"[SVMono] AutoCompat repaired '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache}): {Path.GetFileName(realPath)}");
        }

        ModCrashSentinel.UpdatePhase($"载入程序集 {Path.GetFileName(realPath)}");
        Assembly loaded = Assembly.LoadFrom(rewrite.LoadedPath);
        CompatAssemblyBridge.RegisterLoadedAssembly(loaded, realPath);
        return loaded;
    }

    public static void MergeRewriteIntoReport(string modId, CompatRewriteResult rewrite)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return;

        ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
        entry.Rewrites += rewrite.RewriteCount;
        foreach (string a in rewrite.Actions)
            if (!entry.Actions.Contains(a)) entry.Actions.Add(a);
        foreach (string w in rewrite.Warnings)
            if (!entry.Warnings.Contains(w)) entry.Warnings.Add(w);
        foreach (string e in rewrite.Errors)
            if (!entry.Errors.Contains(e)) entry.Errors.Add(e);
    }
}
