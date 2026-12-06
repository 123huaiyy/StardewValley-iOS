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

    [DllImport("__Internal", EntryPoint = "sv_overlay_set_loading_progress_i")]
    private static extern void NativeSetLoadingProgressI(int permille, [MarshalAs(UnmanagedType.LPUTF8Str)] string status);

    [DllImport("__Internal", EntryPoint = "sv_overlay_notify_game_loop_started")]
    private static extern void NativeNotifyGameLoopStarted();

    [DllImport("__Internal", EntryPoint = "sv_gl_set_startup_complete")]
    private static extern void NativeSetGlStartupComplete(int complete);

    [DllImport("__Internal", EntryPoint = "sv_bridge_get_preferred_language_code")]
    private static extern int NativeGetPreferredLanguageCode();

    public static string? ActiveModId { get; private set; }
    public static string? ActiveModName { get; private set; }
    public static string? ActiveModDir { get; private set; }
    public static string? ActiveModEntryDll { get; private set; }
    public static int TotalModCount { get; private set; }
    public static int LoadedModCount { get; private set; }
    public static int TotalCodeModCount { get; private set; }
    public static int LaunchedCodeModCount { get; private set; }
    public static int StreamedOggCount { get; private set; }
    public static bool StartupCompleted;
    public static bool TrackAssetLoads = true;
    public static bool InGameTransitionActive { get; private set; }
    public static bool IsPostLoadMods { get; private set; }

    private static long lastStatusTickMs;
    private static int pendingReportWrites;
    private static int loadedStartupAssetCount;
    private static int transitionAssetCount;
    private static float currentProgress;
    private static string transitionBaseLabel = "";
    private static readonly HashSet<string> ScannedModFolders = new(StringComparer.OrdinalIgnoreCase);

    // Fixed-size ring cache for SMAPI duplicate-log storm throttling (eliminates per-frame mod error spam stutter).
    private struct LogThrottleSlot
    {
        public string? Source;
        public string? Message;
        public long WindowStartMs;
        public int Count;
    }

    private const int LogThrottleSlots = 32;
    private const long LogThrottleWindowMs = 10_000;
    private const int LogThrottleBurstLimit = 5;
    private const int LogThrottleSampleEvery = 100;
    private const int GameplayTraceCapPerSec = 10;
    private static readonly object LogThrottleLock = new();
    private static readonly LogThrottleSlot[] LogSlots = new LogThrottleSlot[LogThrottleSlots];
    private static int logSlotCursor;
    private static long gameplayTraceWindowMs;
    private static int gameplayTraceCountInSec;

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

    public static void ReportLoadingProgress(float progress, string status)
    {
        if (string.IsNullOrEmpty(status))
        {
            currentProgress = 1.0f;
        }
        else
        {
            float clamped = Math.Clamp(progress, 0.01f, 0.99f);
            if (clamped > currentProgress)
                currentProgress = clamped;
        }

        if (!OperatingSystem.IsIOS())
            return;
        try
        {
            int permille = string.IsNullOrEmpty(status)
                ? 1000
                : Math.Clamp((int)MathF.Round(currentProgress * 1000f), 10, 990);
            NativeSetLoadingProgressI(permille, status ?? "");
        }
        catch
        {
            try { NativeSetLoadingStatus(status ?? ""); } catch { }
        }
    }

    public static void NotifyGameLoopStarted()
    {
        if (!OperatingSystem.IsIOS())
            return;
        try { NativeNotifyGameLoopStarted(); } catch { }
    }

    public static void OnMetadataScanStart()
    {
        Console.WriteLine("[SVMono] Startup stage: scanning mod manifests (5%)");
        ReportLoadingProgress(0.05f, "① 正在扫描模组清单...");
    }

    public static void OnMetadataReadDone()
    {
        Console.WriteLine("[SVMono] Startup stage: validating mod dependencies (9%)");
        ReportLoadingProgress(0.09f, "① 正在解析模组依赖与顺序...");
    }

    public static void OnLoadModsBegin(int totalMods)
    {
        TotalModCount = Math.Max(0, totalMods);
        Console.WriteLine($"[SVMono] Startup stage: loading {TotalModCount} mods (10%)");
        ReportLoadingProgress(0.10f, TotalModCount > 0 ? $"① 开始载入 {TotalModCount} 个模组..." : "① 正在扫描模组...");
    }

    public static void OnModEntriesBegin(int totalCodeMods)
    {
        TotalCodeModCount = Math.Max(0, totalCodeMods);
        LaunchedCodeModCount = 0;
        Console.WriteLine($"[SVMono] Startup stage: running Entry() for {TotalCodeModCount} code mods (35%)");
        ReportLoadingProgress(0.35f, TotalCodeModCount > 0 ? $"② 初始化 {TotalCodeModCount} 个代码模组与补丁..." : "② 正在初始化模组...");
    }

    public static void OnModEntryStart(object? modMetadata)
    {
        LaunchedCodeModCount++;
        long now = Environment.TickCount64;
        if (LaunchedCodeModCount > 3 && LaunchedCodeModCount < TotalCodeModCount && now - lastStatusTickMs < 90)
            return;

        lastStatusTickMs = now;
        string displayName = "";
        try
        {
            if (modMetadata != null)
                displayName = modMetadata.GetType().GetProperty("DisplayName")?.GetValue(modMetadata) as string ?? "";
        }
        catch { }

        float ratio = TotalCodeModCount > 0 ? Math.Min(1f, (float)LaunchedCodeModCount / TotalCodeModCount) : 0.5f;
        float progress = 0.35f + 0.23f * ratio;
        int total = TotalCodeModCount > 0 ? TotalCodeModCount : LaunchedCodeModCount;
        string label = string.IsNullOrEmpty(displayName)
            ? $"② 初始化与补丁 {LaunchedCodeModCount}/{total}"
            : $"② 初始化与补丁 {LaunchedCodeModCount}/{total} · {Shorten(displayName, 24)}";
        ReportLoadingProgress(progress, label);
    }

    public static void OnModsLoadedReady()
    {
        IsPostLoadMods = true;
        Console.WriteLine("[SVMono] Startup stage: mods loaded & ready (58%)");
        ReportLoadingProgress(0.58f, "③ 模组载入完毕 · 正在解析内容包...");
    }

    public static void OnStartupModFileActivity(string normalizedPath)
    {
        if (StartupCompleted || !IsPostLoadMods || string.IsNullOrEmpty(normalizedPath))
            return;

        int idx = normalizedPath.IndexOf("/mods/", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return;

        int start = idx + 6;
        if (start >= normalizedPath.Length)
            return;
        int end = normalizedPath.IndexOf('/', start);
        string folder = end > start ? normalizedPath.Substring(start, end - start) : normalizedPath.Substring(start);
        if (string.IsNullOrEmpty(folder) || folder[0] == '.')
            return;

        bool added;
        int count;
        lock (ScannedModFolders)
        {
            added = ScannedModFolders.Add(folder);
            count = ScannedModFolders.Count;
        }

        long now = Environment.TickCount64;
        if (!added && now - lastStatusTickMs < 220)
            return;
        if (now - lastStatusTickMs < 140)
            return;

        lastStatusTickMs = now;
        int expectedPacks = Math.Max(16, TotalModCount - TotalCodeModCount);
        float ratio = Math.Min(1f, (float)count / expectedPacks);
        float progress = 0.56f + 0.24f * ratio;
        ReportLoadingProgress(progress, $"③ 解析内容包 ({count} 个) · {Shorten(folder, 24)}");
    }

    /// <summary>
    /// Replaces AudioCueData.StreamedVorbis check in StardewValley.Audio.AudioCueModificationManager.
    /// Automatically upgrades any mod .ogg >= 64 KB to native OggStreamSoundEffect on iOS,
    /// eliminating ~2+ minutes of pure-C# NVorbis interpreter decoding and ~800 MB-1 GB of PCM RAM on boot!
    /// </summary>
    public static bool ShouldStreamOggOnIOS(bool origStreamedVorbis, string? filePath)
    {
        bool shouldStream = origStreamedVorbis;
        if (!shouldStream && OperatingSystem.IsIOS() && !string.IsNullOrEmpty(filePath))
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Exists && fi.Length >= 64L * 1024L)
                    shouldStream = true;
            }
            catch { }
        }

        if (shouldStream)
        {
            StreamedOggCount++;
            if (!StartupCompleted)
            {
                long now = Environment.TickCount64;
                if (StreamedOggCount <= 2 || now - lastStatusTickMs >= 120)
                {
                    lastStatusTickMs = now;
                    float progress = 0.80f + 0.06f * Math.Min(1f, StreamedOggCount / 120f);
                    ReportLoadingProgress(progress, $"④ 流式优化模组音频 (已加速 {StreamedOggCount} 首)");
                }
            }
        }
        return shouldStream;
    }

    public static void OnStartupAssetLoaded(string? assetName)
    {
        if (string.IsNullOrEmpty(assetName))
            return;

        if (!StartupCompleted)
        {
            if (!IsPostLoadMods)
                return;

            loadedStartupAssetCount++;
            long now = Environment.TickCount64;
            if (loadedStartupAssetCount > 3 && now - lastStatusTickMs < 150)
                return;

            lastStatusTickMs = now;
            float progress = 0.85f + 0.13f * Math.Min(1f, loadedStartupAssetCount / 400f);
            ReportLoadingProgress(progress, $"⑤ 加载贴图与立绘 ({loadedStartupAssetCount} 项) · {Shorten(assetName, 24)}");
            return;
        }

        if (!InGameTransitionActive)
            return;

        transitionAssetCount++;
        long tickNow = Environment.TickCount64;
        if (tickNow - lastStatusTickMs < 240)
            return;

        lastStatusTickMs = tickNow;
        float bump = Math.Min(0.96f, Math.Max(currentProgress, 0.25f) + 0.004f);
        string prefix = string.IsNullOrEmpty(transitionBaseLabel) ? "正在加载世界与模组" : transitionBaseLabel;
        ReportLoadingProgress(bump, $"{prefix} · {Shorten(assetName, 22)}");
    }

    public static void MarkStartupComplete()
    {
        if (StartupCompleted)
            return;
        StartupCompleted = true;
        TrackAssetLoads = false;
        InGameTransitionActive = false;
        if (OperatingSystem.IsIOS())
        {
            try { NativeSetGlStartupComplete(1); } catch { }
        }
        lock (ScannedModFolders)
            ScannedModFolders.Clear();
        if (StreamedOggCount > 0)
            Console.WriteLine($"[SVMono] OGG streaming boost accelerated {StreamedOggCount} mod audio cues at startup");
        ReportLoadingProgress(1.0f, "");
    }

    public static void BeginInGameTransition(float initialProgress, string label)
    {
        if (!StartupCompleted)
            return;
        if (!InGameTransitionActive)
        {
            currentProgress = Math.Clamp(initialProgress, 0.05f, 0.95f);
            transitionAssetCount = 0;
        }
        InGameTransitionActive = true;
        TrackAssetLoads = true;
        transitionBaseLabel = label;
        lastStatusTickMs = Environment.TickCount64;
        ReportLoadingProgress(initialProgress, label);
    }

    public static void UpdateInGameTransition(float progress, string label)
    {
        if (!StartupCompleted)
            return;
        if (!InGameTransitionActive)
        {
            BeginInGameTransition(progress, label);
            return;
        }
        transitionBaseLabel = label;
        lastStatusTickMs = Environment.TickCount64;
        ReportLoadingProgress(progress, label);
    }

    public static void EndInGameTransition() => EndInGameTransitionCore(unloadTempContent: false);

    private static void EndInGameTransitionCore(bool unloadTempContent)
    {
        if (!InGameTransitionActive && !unloadTempContent)
            return;
        InGameTransitionActive = false;
        TrackAssetLoads = false;
        transitionBaseLabel = "";
        transitionAssetCount = 0;
        ReportLoadingProgress(1.0f, "");
        MemoryPressureGuard.PerformDeepMemoryPurge(unloadTempContent ? "return-to-title" : "post-transition", userInitiated: false, allowTempContentUnload: unloadTempContent);
    }

    /// <summary>
    /// Hooked into SMAPI SCore.OnLoadStageChanged(LoadStage) so new-game creation, save loading,
    /// and post-intro Day 1 initialization show a live non-blocking progress banner instead of a silent black screen,
    /// while reclaiming transient buffers and finalized GL textures between heavy load phases.
    /// </summary>
    public static void OnLoadStageChanged(int stage)
    {
        if (!StartupCompleted)
            return;

        switch (stage)
        {
            case 1: // CreatedBasicInfo
                BeginInGameTransition(0.15f, "正在创建新农场与世界...");
                break;
            case 10: // CreatedInitialLocations
                UpdateInGameTransition(0.35f, "正在生成初始地图与建筑...");
                break;
            case 2: // CreatedLocations
                UpdateInGameTransition(0.55f, "正在加载模组地图与角色立绘...");
                MemoryPressureGuard.PerformDeepMemoryPurge("created-locations", userInitiated: false, allowTempContentUnload: false);
                break;
            case 3: // CreatedSaveFile
                UpdateInGameTransition(0.76f, "存档已建立 · 正在初始化第一天...");
                break;
            case 4: // SaveParsed
                BeginInGameTransition(0.20f, "正在解析存档数据...");
                break;
            case 5: // SaveLoadedBasicInfo
                UpdateInGameTransition(0.38f, "正在载入农场基础信息...");
                break;
            case 11: // SaveAddedLocations
                UpdateInGameTransition(0.56f, "正在构建模组扩展地图...");
                break;
            case 6: // SaveLoadedLocations
                UpdateInGameTransition(0.72f, "正在载入地图实体与贴图...");
                MemoryPressureGuard.PerformDeepMemoryPurge("loaded-locations", userInitiated: false, allowTempContentUnload: false);
                break;
            case 7: // Preloaded
                UpdateInGameTransition(0.84f, "正在预热模组资产...");
                break;
            case 8: // Loaded
                UpdateInGameTransition(0.90f, "存档已就绪 · 正在整理内存并运行开局脚本...");
                MemoryPressureGuard.PerformDeepMemoryPurge("pre-save-loaded", userInitiated: false, allowTempContentUnload: true);
                break;
            case 9: // Ready
                UpdateInGameTransition(0.96f, "正在完成开局事件与界面初始化...");
                MemoryPressureGuard.PerformDeepMemoryPurge("save-ready", userInitiated: false, allowTempContentUnload: true);
                break;
            case 12: // ReturningToTitle
                EndInGameTransitionCore(unloadTempContent: true);
                break;
        }
    }

    public static void OnNewDayTransition()
    {
        if (!StartupCompleted)
            return;
        BeginInGameTransition(0.25f, "正在进入新的一天 · 释放内存并刷新模组...");
        MemoryPressureGuard.PerformDeepMemoryPurge("new-day", userInitiated: false, allowTempContentUnload: true);
    }

    public static void OnSaveGameStarted()
    {
        if (!StartupCompleted)
            return;
        if (!InGameTransitionActive)
            BeginInGameTransition(0.45f, "正在保存存档 · 请勿切后台...");
        else
            UpdateInGameTransition(Math.Max(currentProgress, 0.65f), "正在保存存档 · 请勿切后台...");
    }

    /// <summary>
    /// Hooked at the top of SMAPI Monitor.LogImpl to prevent per-frame identical mod error storms
    /// (e.g. a mod throwing NullReferenceException 15x/sec during cutscenes) from stalling gameplay
    /// with thousands of synchronous disk flushes. Always preserves the first 5 occurrences per 10s
    /// window and every 100th thereafter.
    /// </summary>
    public static bool ShouldAllowSmapiLog(string? source, string? message, int level)
    {
        if (string.IsNullOrEmpty(message))
            return true;

        long now = Environment.TickCount64;
        // During active gameplay (not startup or transitions), rate-limit noisy TRACE (level 0)
        // spam such as EventLookup's per-frame "Loading Mods/HDPortraits/..." or MagicStardew trace loops
        // to avoid synchronous file-I/O stalls on the game thread, while preserving all INFO/WARN/ERROR logs.
        bool isGameplayTrace = (level == 0) && StartupCompleted && !InGameTransitionActive;

        lock (LogThrottleLock)
        {
            if (isGameplayTrace)
            {
                if (now - gameplayTraceWindowMs >= 1000)
                {
                    gameplayTraceWindowMs = now;
                    gameplayTraceCountInSec = 0;
                }
                if (++gameplayTraceCountInSec > GameplayTraceCapPerSec)
                    return false;
            }

            long windowMs = isGameplayTrace ? 30_000 : LogThrottleWindowMs;
            int burstLimit = isGameplayTrace ? 2 : LogThrottleBurstLimit;
            int sampleEvery = isGameplayTrace ? 500 : LogThrottleSampleEvery;

            for (int i = 0; i < LogThrottleSlots; i++)
            {
                ref LogThrottleSlot slot = ref LogSlots[i];
                if (slot.Message != null
                    && string.Equals(slot.Source, source, StringComparison.Ordinal)
                    && string.Equals(slot.Message, message, StringComparison.Ordinal))
                {
                    if (now - slot.WindowStartMs > windowMs)
                    {
                        slot.WindowStartMs = now;
                        slot.Count = 1;
                        return true;
                    }

                    slot.Count++;
                    return slot.Count <= burstLimit || (slot.Count % sampleEvery) == 0;
                }
            }

            int idx = logSlotCursor;
            logSlotCursor = (logSlotCursor + 1) % LogThrottleSlots;
            LogSlots[idx] = new LogThrottleSlot
            {
                Source = source,
                Message = message,
                WindowStartMs = now,
                Count = 1,
            };
            return true;
        }
    }

    public static void ResetLogThrottleForTesting()
    {
        lock (LogThrottleLock)
        {
            Array.Clear(LogSlots, 0, LogSlots.Length);
            logSlotCursor = 0;
            gameplayTraceWindowMs = 0;
            gameplayTraceCountInSec = 0;
        }
    }

    private static string Shorten(string s, int maxLen) =>
        s.Length > maxLen ? s.Substring(0, maxLen - 1) + "…" : s;

    public static void InitializeSession()
    {
        try
        {
            TotalModCount = 0;
            LoadedModCount = 0;
            TotalCodeModCount = 0;
            LaunchedCodeModCount = 0;
            StreamedOggCount = 0;
            loadedStartupAssetCount = 0;
            transitionAssetCount = 0;
            StartupCompleted = false;
            TrackAssetLoads = true;
            InGameTransitionActive = false;
            IsPostLoadMods = false;
            transitionBaseLabel = "";
            currentProgress = 0.02f;
            pendingReportWrites = 0;
            lastStatusTickMs = 0;
            lock (ScannedModFolders)
                ScannedModFolders.Clear();

            Directory.CreateDirectory(ModControlStore.DocumentsDir);
            Directory.CreateDirectory(ModControlStore.ModsDir);
            Directory.CreateDirectory(ModControlStore.StardewDataDir);
            string savesDir = Path.Combine(ModControlStore.StardewDataDir, "Saves");
            Directory.CreateDirectory(savesDir);
            Directory.CreateDirectory(Path.Combine(ModControlStore.StardewDataDir, "ErrorLogs"));
            EnsureAppDataAlias(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ModControlStore.StardewDataDir);
            RepairIncompleteSaveFolders(savesDir);

            ModControlStore.BeginSessionReport("1.6.15");
            ModControlStore.MigrateEngineVersionIfNeeded(ModCompatRewriter.EngineVersion);
            CompatGraphicsShims.SyncShaderRepairSetting();
            CrashSentinelRecord? crashed = ModCrashSentinel.CheckAndQuarantinePreviousCrash();
            if (crashed != null)
            {
                Console.WriteLine($"[SVMono] Auto-quarantined previously crashing mod: {crashed.ModId} ({crashed.ModName})");
            }
            ModControlStore.FlushReport();
            MemoryPressureGuard.StartBackgroundWatchdog();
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
    /// Ensures &lt;appDataRoot&gt;/StardewValley symlinks to actualStardewDataDir whenever .NET's
    /// SpecialFolder.ApplicationData differs from DocumentsDir (e.g. iOS/Darwin "~/.config").
    /// Prevents FileNotFoundException crashes in mods like Custom Farm Loader when drawing LoadGameMenu.
    /// </summary>
    public static bool EnsureAppDataAlias(string? appDataRoot, string actualStardewDataDir)
    {
        if (string.IsNullOrWhiteSpace(appDataRoot) || string.IsNullOrWhiteSpace(actualStardewDataDir))
            return false;

        try
        {
            string normTarget = Path.GetFullPath(actualStardewDataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string linkPath = Path.Combine(Path.GetFullPath(appDataRoot), "StardewValley");
            string normLink = linkPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normLink, normTarget, StringComparison.OrdinalIgnoreCase))
                return false;

            Directory.CreateDirectory(Path.GetFullPath(appDataRoot));
            Directory.CreateDirectory(normTarget);

            var linkInfo = new DirectoryInfo(normLink);
            if (linkInfo.Exists)
            {
                if (linkInfo.LinkTarget != null)
                {
                    string resolved = Path.GetFullPath(Path.IsPathRooted(linkInfo.LinkTarget)
                        ? linkInfo.LinkTarget
                        : Path.Combine(Path.GetDirectoryName(normLink)!, linkInfo.LinkTarget))
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(resolved, normTarget, StringComparison.OrdinalIgnoreCase))
                        return true;
                    linkInfo.Delete();
                }
                else
                {
                    // Non-destructively merge any stray files before replacing with symlink.
                    MergeDirectoryNonDestructively(normLink, normTarget);
                    if (Directory.EnumerateFileSystemEntries(normLink).Any())
                        return false;
                    Directory.Delete(normLink, recursive: false);
                }
            }
            else if (File.Exists(normLink))
            {
                return false;
            }

            Directory.CreateSymbolicLink(normLink, normTarget);
            Console.WriteLine($"[SVMono] Linked AppData alias '{normLink}' -> '{normTarget}'");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] EnsureAppDataAlias warning: {ex.Message}");
            return false;
        }
    }

    private static void MergeDirectoryNonDestructively(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string entry in Directory.EnumerateFileSystemEntries(srcDir))
        {
            string name = Path.GetFileName(entry);
            string dst = Path.Combine(dstDir, name);
            if (Directory.Exists(entry))
            {
                if (!Directory.Exists(dst) && !File.Exists(dst))
                    Directory.Move(entry, dst);
                else if (Directory.Exists(dst))
                {
                    MergeDirectoryNonDestructively(entry, dst);
                    if (!Directory.EnumerateFileSystemEntries(entry).Any())
                        Directory.Delete(entry, recursive: false);
                }
            }
            else if (File.Exists(entry) && !File.Exists(dst) && !Directory.Exists(dst))
            {
                File.Move(entry, dst);
            }
        }
    }

    /// <summary>
    /// Audits StardewValley/Saves/* at startup:
    /// 1) Auto-recovers save folders missing their primary &lt;slot&gt; XML from case-mismatch, &lt;slot&gt;_old, or _STARDEWVALLEYTMP.
    /// 2) Moves genuinely unloadable crash-stub folders (SaveGameInfo present but zero save XML files) into
    ///    Saves/.incomplete/&lt;slot&gt; without deleting user files so mods like Custom Farm Loader never crash
    ///    LoadGameMenu and kick the user back to the Title Screen.
    /// Returns the number of folders repaired or safely tucked aside.
    /// </summary>
    public static int RepairIncompleteSaveFolders(string? savesDir)
    {
        if (string.IsNullOrWhiteSpace(savesDir) || !Directory.Exists(savesDir))
            return 0;

        int handled = 0;
        try
        {
            foreach (string slotDir in Directory.EnumerateDirectories(savesDir))
            {
                string slotName = Path.GetFileName(slotDir);
                if (string.IsNullOrWhiteSpace(slotName) || slotName.StartsWith('.'))
                    continue;

                string saveInfoPath = Path.Combine(slotDir, "SaveGameInfo");
                if (!File.Exists(saveInfoPath))
                    continue;

                string mainSavePath = Path.Combine(slotDir, slotName);
                if (File.Exists(mainSavePath) && new FileInfo(mainSavePath).Length > 0)
                    continue;

                // 1. Check case-insensitive match (APFS case sensitivity).
                string? caseMatch = Directory.EnumerateFiles(slotDir)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), slotName, StringComparison.OrdinalIgnoreCase)
                                         && new FileInfo(f).Length > 0);
                if (caseMatch != null)
                {
                    if (!string.Equals(caseMatch, mainSavePath, StringComparison.Ordinal))
                    {
                        File.Copy(caseMatch, mainSavePath, overwrite: true);
                        Console.WriteLine($"[SVMono] Repaired save casing '{slotName}' from '{Path.GetFileName(caseMatch)}'");
                        handled++;
                    }
                    continue;
                }

                // 2. Auto-recover from Stardew's built-in _old backup or _STARDEWVALLEYTMP if non-empty.
                string oldBackup = Path.Combine(slotDir, slotName + "_old");
                string tmpBackup = Path.Combine(slotDir, slotName + "_STARDEWVALLEYTMP");
                if (File.Exists(oldBackup) && new FileInfo(oldBackup).Length > 0)
                {
                    File.Copy(oldBackup, mainSavePath, overwrite: true);
                    Console.WriteLine($"[SVMono] Auto-recovered missing save '{slotName}' from '{slotName}_old'");
                    handled++;
                    continue;
                }
                if (File.Exists(tmpBackup) && new FileInfo(tmpBackup).Length > 0)
                {
                    File.Copy(tmpBackup, mainSavePath, overwrite: true);
                    Console.WriteLine($"[SVMono] Auto-recovered missing save '{slotName}' from '{slotName}_STARDEWVALLEYTMP'");
                    handled++;
                    continue;
                }

                // 3. Conservative check: if any other large non-metadata file exists in the folder, leave it untouched.
                bool hasOtherLargeData = Directory.EnumerateFiles(slotDir).Any(f =>
                {
                    string fn = Path.GetFileName(f);
                    if (fn.StartsWith("SaveGameInfo", StringComparison.OrdinalIgnoreCase)
                        || fn.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        || fn.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                        return false;
                    return new FileInfo(f).Length > 1024;
                });
                if (hasOtherLargeData)
                    continue;

                // 4. Unloadable orphan crash stub (SaveGameInfo only, zero save XML): tuck into Saves/.incomplete/
                //    so nothing is deleted while preventing Custom Farm Loader from crashing LoadGameMenu.
                string quarantineRoot = Path.Combine(savesDir, ".incomplete");
                Directory.CreateDirectory(quarantineRoot);
                string dst = Path.Combine(quarantineRoot, slotName);
                if (Directory.Exists(dst))
                    dst = Path.Combine(quarantineRoot, $"{slotName}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
                Directory.Move(slotDir, dst);
                Console.WriteLine($"[SVMono] Moved incomplete crash-stub save '{slotName}' -> '.incomplete/{Path.GetFileName(dst)}' to protect LoadGameMenu");
                handled++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] RepairIncompleteSaveFolders warning: {ex.Message}");
        }
        return handled;
    }

    /// <summary>
    /// Returns StardewValley.LocalizedContentManager.LanguageCode matching the iOS system locale
    /// (e.g. zh = 3 on Chinese iPhones) so fresh installs boot directly into Chinese without Steam SDK.
    /// </summary>
    public static int GetIOSDefaultLanguageCode()
    {
        if (!OperatingSystem.IsIOS())
            return 0;
        try
        {
            int code = NativeGetPreferredLanguageCode();
            return (code >= 0 && code <= 12) ? code : 0;
        }
        catch
        {
            return 0;
        }
    }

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
        if (!string.IsNullOrWhiteSpace(directoryPath))
            CompatGraphicsShims.ScanModShaderAssets(id, directoryPath);

        long now = Environment.TickCount64;
        if (LoadedModCount <= 5 || LoadedModCount == TotalModCount || now - lastStatusTickMs >= 90)
        {
            lastStatusTickMs = now;
            string shortName = Shorten(ActiveModName, 24);
            float ratio = TotalModCount > 0 ? Math.Min(1f, (float)LoadedModCount / TotalModCount) : 0.5f;
            float progress = 0.10f + 0.25f * ratio;
            int total = TotalModCount > 0 ? TotalModCount : LoadedModCount;
            ReportLoadingProgress(progress, $"① 载入模组 {LoadedModCount}/{total} · {shortName}");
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
        ReportCurrentModRewriteProgress(Path.GetFileName(orig));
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
        ReportCurrentModRewriteProgress(Path.GetFileName(realPath));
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

    private static void ReportCurrentModRewriteProgress(string fileName)
    {
        if (StartupCompleted)
            return;
        long now = Environment.TickCount64;
        if (now - lastStatusTickMs < 90)
            return;
        lastStatusTickMs = now;
        int total = TotalModCount > 0 ? TotalModCount : Math.Max(1, LoadedModCount);
        float ratio = Math.Min(1f, (float)LoadedModCount / total);
        float progress = 0.10f + 0.25f * ratio;
        ReportLoadingProgress(progress, $"① 修复模组 {LoadedModCount}/{total} · {Shorten(fileName, 22)}");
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
