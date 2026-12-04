using System.Reflection;
using System.Runtime.InteropServices;

namespace SVMono.GameFixes;

/// <summary>
/// Active iOS memory-pressure, background anti-OOM watchdog, and one-tap deep memory purger.
/// Hooked into MonoGame's Texture2D.PlatformConstruct, SMAPI load/day boundaries, a background
/// watchdog thread (reclaiming managed garbage even during 60s synchronous SaveLoaded/SaveGame loops),
/// and a user-facing SwiftUI "释放内存" HUD button.
/// </summary>
public static class MemoryPressureGuard
{
    [DllImport("__Internal", EntryPoint = "sv_bridge_get_memory_stats")]
    private static extern void NativeGetMemoryStats(out int footprintMb, out int availMb, out int warningAndClear);

    [DllImport("__Internal", EntryPoint = "sv_bridge_trim_memory")]
    private static extern void NativeTrimMemory();

    [DllImport("__Internal", EntryPoint = "sv_bridge_consume_memory_purge_request")]
    private static extern int NativeConsumeMemoryPurgeRequest();

    [DllImport("__Internal", EntryPoint = "sv_overlay_show_toast")]
    private static extern void NativeShowToast([MarshalAs(UnmanagedType.LPUTF8Str)] string message);

    private static long largeTexBytesSinceGc;
    private static long lastGcTickMs;
    private static long lastMainTickMs;
    private static int lastPostGcFootprintMb;
    private static int consecutiveLowYieldGcs;
    private static int sloTrimmedFootprintMb;
    private static int tickCounter;
    private static int watchdogStarted;
    private static int reclaimInProgress;

    // Cached late-bound handles for safe external cache trimming (Game1.temporaryContent & StardewLoadingOptimizer).
    private static bool sloCheckedAfterStartup;
    private static PropertyInfo? game1TempContentProp;
    private static MethodInfo? contentUnloadMethod;
    private static FieldInfo? sloImageCacheInstanceField;
    private static MethodInfo? sloImageCacheClearMethod;

    /// <summary>
    /// Invoked on the game thread at the top of MonoGame Texture2D.PlatformConstruct(width, height, ...).
    /// Zero-allocation fast path for small Stardew textures (&lt; 512 KB).
    /// </summary>
    public static void OnTextureAllocating(int width, int height)
    {
        if (!OperatingSystem.IsIOS())
            return;

        if (width <= 0 || height <= 0)
            return;

        long rgbaBytes = (long)width * (long)height * 4L;
        if (rgbaBytes < 512L * 1024L)
            return;

        try
        {
            largeTexBytesSinceGc += rgbaBytes;
            NativeGetMemoryStats(out int fpBefore, out int availMb, out int warn);

            bool shouldCollect =
                warn != 0
                || (availMb > 0 && availMb < 550 && largeTexBytesSinceGc >= 24L * 1024L * 1024L)
                || (availMb > 0 && availMb < 950 && largeTexBytesSinceGc >= 64L * 1024L * 1024L)
                || (availMb > 0 && availMb < 1500 && largeTexBytesSinceGc >= 96L * 1024L * 1024L)
                || (availMb > 0 && availMb < 2500 && largeTexBytesSinceGc >= 144L * 1024L * 1024L)
                || (availMb > 0 && availMb < 3800 && largeTexBytesSinceGc >= 224L * 1024L * 1024L)
                || (largeTexBytesSinceGc >= 320L * 1024L * 1024L);

            if (!shouldCollect)
                return;

            long now = Environment.TickCount64;
            if (warn == 0 && (availMb == 0 || availMb >= 500) && now - Volatile.Read(ref lastGcTickMs) < 1200)
                return;

            // Keep routine portrait/texture burst reclaims single-pass so loading stays fast;
            // reserve 2-pass + finalizer drain strictly for real iOS memory warnings or < 480 MB headroom.
            bool deepPass = (warn != 0) || (availMb > 0 && availMb < 480);
            RunReclaim($"tex {width}x{height}", fpBefore, deepPass);
        }
        catch
        {
            // Never disrupt texture loading on non-iOS or test hosts.
        }
    }

    /// <summary>
    /// Periodic low-overhead check invoked from MobileTouchController.OnGameTick().
    /// Immediately responds to iOS UIApplicationDidReceiveMemoryWarningNotification on the game thread.
    /// </summary>
    public static void CheckOnTick()
    {
        if (!OperatingSystem.IsIOS())
            return;

        if ((++tickCounter & 31) != 0)
            return;

        try
        {
            NativeGetMemoryStats(out int fpBefore, out int availMb, out int warn);
            if (warn != 0)
            {
                RunReclaim("ios-memory-warning", fpBefore, deepPass: true);
                return;
            }

            if (availMb > 0 && availMb < 450)
            {
                long now = Environment.TickCount64;
                int lastFp = Volatile.Read(ref lastPostGcFootprintMb);
                int lowYield = Volatile.Read(ref consecutiveLowYieldGcs);
                long cooldown = lowYield >= 2 ? 30_000 : 10_000;
                if ((lastFp == 0 || fpBefore >= lastFp + 48) && now - Volatile.Read(ref lastGcTickMs) >= cooldown)
                {
                    RunReclaim("critical-avail-tick", fpBefore, deepPass: availMb < 350);
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Starts a low-overhead managed background watchdog thread on iOS that monitors free memory every 1.5s.
    /// Critical when the main game thread is synchronously blocked inside 496-mod SaveLoaded/SaveGame/ContentPatcher
    /// loops (where neither OnGameTick nor OnTextureAllocating runs): Mono SGen safely pauses at the next loop
    /// safepoint to collect &amp; compact dead temporary garbage before iOS Jetsam kills the app.
    /// </summary>
    public static void StartBackgroundWatchdog()
    {
        if (Interlocked.Exchange(ref watchdogStarted, 1) != 0)
            return;

        if (!OperatingSystem.IsIOS())
            return;

        var thread = new Thread(WatchdogLoop)
        {
            Name = "SVMono.MemWatchdog",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    private static void WatchdogLoop()
    {
        while (true)
        {
            Thread.Sleep(1500);
            try
            {
                long now = Environment.TickCount64;
                bool mainStalled = (now - Volatile.Read(ref lastMainTickMs)) > 1800;
                bool userForced = mainStalled && (NativeConsumeMemoryPurgeRequest() != 0);

                NativeGetMemoryStats(out int fpBefore, out int availMb, out int warn);
                int lastFp = Volatile.Read(ref lastPostGcFootprintMb);
                int grewMb = lastFp > 0 ? (fpBefore - lastFp) : 9999;

                // Reset low-yield backoff immediately whenever memory genuinely grew by >= 96 MB.
                if (grewMb >= 96 && Volatile.Read(ref consecutiveLowYieldGcs) != 0)
                    Volatile.Write(ref consecutiveLowYieldGcs, 0);

                bool shouldRun;
                if (userForced || warn != 0)
                {
                    shouldRun = true;
                }
                else if (mainStalled)
                {
                    // Main thread is blocked inside synchronous SaveLoaded/SaveGame/mod loops:
                    // only collect when free RAM < 1050 MB AND memory actually grew (or danger < 520 MB),
                    // preventing repeated 0-MB STW stalls once live memory stabilizes.
                    shouldRun = availMb > 0 && ((availMb < 520) || (availMb < 1050 && grewMb >= 80));
                }
                else
                {
                    // Active gameplay: NEVER freeze smooth gameplay at 750-1100 MB free when RAM is flat!
                    // Only intervene automatically on imminent Jetsam danger (< 420 MB free).
                    shouldRun = availMb > 0 && availMb < 420 && (grewMb >= 48 || availMb < 320);
                }

                if (!shouldRun)
                    continue;

                int lowYield = Volatile.Read(ref consecutiveLowYieldGcs);
                long minCooldown = mainStalled
                    ? (availMb > 0 && availMb < 520 ? 2500 : (lowYield == 0 ? 4500 : (lowYield == 1 ? 12_000 : 30_000)))
                    : (lowYield == 0 ? 12_000 : (lowYield == 1 ? 30_000 : (lowYield == 2 ? 60_000 : 120_000)));
                if (!userForced && warn == 0 && now - Volatile.Read(ref lastGcTickMs) < minCooldown)
                    continue;

                if (Interlocked.CompareExchange(ref reclaimInProgress, 1, 0) != 0)
                    continue;

                try
                {
                    // Trim StardewLoadingOptimizer decoded PNG cache only when needed, then compact managed heap + native malloc.
                    // Never call WaitForPendingFinalizers() from the background watchdog to avoid any finalizer-lock risk.
                    TrimExternalModCaches(userForced ? "user-bg-purge" : "watchdog", fpBefore, force: userForced);
                    Volatile.Write(ref lastGcTickMs, Environment.TickCount64);
                    largeTexBytesSinceGc = 0;

                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    NativeTrimMemory();

                    NativeGetMemoryStats(out int fpAfter, out int availAfter, out _);
                    int freed = fpBefore - fpAfter;
                    RecordReclaimOutcome(fpAfter, freed);
                    Console.WriteLine($"[SVMono.MemGuard] Watchdog reclaimed {freed} MB ({(userForced ? "user-bg" : warn != 0 ? "ios-warn" : "low-avail")}): footprint {fpBefore} -> {fpAfter} MB (avail {availAfter} MB)");
                    if (userForced)
                    {
                        double fpGb = fpAfter / 1024.0;
                        double totalGb = (fpAfter + availAfter) > 0 ? (fpAfter + availAfter) / 1024.0 : 8.0;
                        string toast = freed > 0
                            ? $"🧹 后台释放 {freed} MB 内存 · 当前 {fpGb:0.1}/{totalGb:0.1} GB"
                            : $"🧹 后台内存已整理 · 当前 {fpGb:0.1}/{totalGb:0.1} GB";
                        try { NativeShowToast(toast); } catch { }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref reclaimInProgress, 0);
                }
            }
            catch
            {
                // Keep watchdog alive forever.
            }
        }
    }

    /// <summary>
    /// Polls whether the user tapped the SwiftUI "释放内存" HUD/Settings button and executes a safe
    /// main-thread deep memory purge with an immediate toast summary.
    /// </summary>
    public static void PollUserPurgeRequest(bool canUnloadTempContent)
    {
        Volatile.Write(ref lastMainTickMs, Environment.TickCount64);
        if (!OperatingSystem.IsIOS())
            return;

        try
        {
            if (NativeConsumeMemoryPurgeRequest() != 0)
            {
                PerformDeepMemoryPurge("user-purge", userInitiated: true, allowTempContentUnload: canUnloadTempContent);
            }
        }
        catch { }
    }

    /// <summary>
    /// Deep memory release: clears AutoCompat Cecil cache, trims StardewLoadingOptimizer decoded-image cache,
    /// optionally unloads Game1.temporaryContent when safe, runs a full 2-pass compacting SGen GC, and
    /// returns freed native malloc pages to iOS via malloc_zone_pressure_relief.
    /// </summary>
    public static int PerformDeepMemoryPurge(string reason, bool userInitiated, bool allowTempContentUnload)
    {
        if (Interlocked.CompareExchange(ref reclaimInProgress, 1, 0) != 0)
            return 0;

        try
        {
            ModCompatRewriter.ReleaseCachedGameModule();
            int fpBefore = 0;
            if (OperatingSystem.IsIOS())
            {
                try { NativeGetMemoryStats(out fpBefore, out _, out _); } catch { }
            }

            TrimExternalModCaches(reason, fpBefore, force: userInitiated);

            if (allowTempContentUnload)
                TryUnloadTemporaryContent();

            largeTexBytesSinceGc = 0;
            Volatile.Write(ref lastGcTickMs, Environment.TickCount64);

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            if (!OperatingSystem.IsIOS())
                return 0;

            NativeTrimMemory();
            NativeGetMemoryStats(out int fpAfter, out int availAfter, out _);
            int freed = fpBefore - fpAfter;
            RecordReclaimOutcome(fpAfter, freed);
            int totalMb = fpAfter + availAfter;
            Console.WriteLine($"[SVMono.MemGuard] Deep purge reclaimed {freed} MB ({reason}): footprint {fpBefore} -> {fpAfter} MB (avail {availAfter} MB)");

            if (userInitiated)
            {
                double fpGb = fpAfter / 1024.0;
                double totalGb = totalMb > 0 ? totalMb / 1024.0 : 8.0;
                string toast = freed > 0
                    ? $"🧹 已释放 {freed} MB 内存 · 当前 {fpGb:0.1}/{totalGb:0.1} GB"
                    : $"🧹 内存已整理 · 当前 {fpGb:0.1}/{totalGb:0.1} GB（剩余 {availAfter} MB）";
                try { NativeShowToast(toast); } catch { }
            }
            return freed;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono.MemGuard] Deep purge warning ({reason}): {ex.GetType().Name}: {ex.Message}");
            return 0;
        }
        finally
        {
            Interlocked.Exchange(ref reclaimInProgress, 0);
        }
    }

    private static void ResolveExternalCacheHandles()
    {
        bool needGame1 = game1TempContentProp == null;
        bool needSlo = sloImageCacheInstanceField == null && !sloCheckedAfterStartup;
        if (!needGame1 && !needSlo)
            return;

        try
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            if (needGame1)
            {
                Assembly? svAsm = asms.FirstOrDefault(a => string.Equals(a.GetName().Name, "Stardew Valley", StringComparison.OrdinalIgnoreCase));
                Type? g1 = svAsm?.GetType("StardewValley.Game1");
                game1TempContentProp = g1?.GetProperty("temporaryContent", BindingFlags.Public | BindingFlags.Static);
                if (game1TempContentProp != null)
                {
                    contentUnloadMethod = game1TempContentProp.PropertyType.GetMethod("Unload", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }
            }

            if (needSlo)
            {
                Assembly? sloAsm = asms.FirstOrDefault(a => string.Equals(a.GetName().Name, "StardewLoadingOptimizer", StringComparison.OrdinalIgnoreCase));
                Type? dicType = sloAsm?.GetType("StardewLoadingOptimizer.Services.DecodedImageCache");
                if (dicType != null)
                {
                    sloImageCacheInstanceField = dicType.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    sloImageCacheClearMethod = dicType.GetMethod("Clear", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null);
                }
                if (SmapiRuntimeHooks.StartupCompleted)
                    sloCheckedAfterStartup = true;
            }
        }
        catch { }
    }

    private static void RecordReclaimOutcome(int fpAfterMb, int freedMb)
    {
        if (fpAfterMb > 0)
            Volatile.Write(ref lastPostGcFootprintMb, fpAfterMb);
        if (freedMb >= 32)
            Volatile.Write(ref consecutiveLowYieldGcs, 0);
        else
            Interlocked.Increment(ref consecutiveLowYieldGcs);
    }

    private static void TrimExternalModCaches(string reason, int currentFpMb, bool force)
    {
        try
        {
            ResolveExternalCacheHandles();
            if (sloImageCacheInstanceField != null && sloImageCacheClearMethod != null)
            {
                int lastTrimFp = Volatile.Read(ref sloTrimmedFootprintMb);
                if (!force && lastTrimFp > 0 && currentFpMb < lastTrimFp + 64)
                    return;

                object? inst = sloImageCacheInstanceField.GetValue(null);
                if (inst != null)
                {
                    sloImageCacheClearMethod.Invoke(inst, new object[] { $"svmono-{reason}" });
                    if (currentFpMb > 0)
                        Volatile.Write(ref sloTrimmedFootprintMb, currentFpMb);
                }
            }
        }
        catch { }
    }

    private static void TryUnloadTemporaryContent()
    {
        try
        {
            ResolveExternalCacheHandles();
            object? tempContent = game1TempContentProp?.GetValue(null);
            if (tempContent != null && contentUnloadMethod != null)
                contentUnloadMethod.Invoke(tempContent, null);
        }
        catch { }
    }

    /// <summary>
    /// Releases ModCompatRewriter's cached Stardew Valley.dll Cecil AST and compacts the managed heap
    /// at major startup boundaries (e.g. after mod loading, before ContentPatcher).
    /// </summary>
    public static void ForceReclaim(string reason)
    {
        PerformDeepMemoryPurge(reason, userInitiated: false, allowTempContentUnload: false);
    }

    private static void RunReclaim(string reason, int fpBeforeMb, bool deepPass)
    {
        if (Interlocked.CompareExchange(ref reclaimInProgress, 1, 0) != 0)
            return;

        try
        {
            largeTexBytesSinceGc = 0;
            Volatile.Write(ref lastGcTickMs, Environment.TickCount64);

            // NOTE: Do NOT set GCSettings.LargeObjectHeapCompactionMode on Mono 9 (not implemented / throws);
            // Mono SGen compacts LOS directly via compacting: true.
            // Routine texture reclaims run a single fast compacting pass; deep 2-pass + finalizer drain is
            // reserved for iOS memory warnings, < 1100 MB headroom, and major startup boundaries.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (deepPass)
            {
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            if (!OperatingSystem.IsIOS())
                return;

            try
            {
                NativeTrimMemory();
                NativeGetMemoryStats(out int fpAfterMb, out int availAfterMb, out _);
                int freed = fpBeforeMb - fpAfterMb;
                RecordReclaimOutcome(fpAfterMb, freed);
                if (freed >= 32 || reason.StartsWith("post-", StringComparison.Ordinal) || reason.StartsWith("ios-", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[SVMono.MemGuard] Reclaimed {freed} MB ({reason}): footprint {fpBeforeMb} -> {fpAfterMb} MB (avail {availAfterMb} MB)");
                }
            }
            catch { }
        }
        finally
        {
            Interlocked.Exchange(ref reclaimInProgress, 0);
        }
    }
}
