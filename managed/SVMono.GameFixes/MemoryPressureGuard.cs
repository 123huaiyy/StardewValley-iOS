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
                || (availMb > 0 && availMb < 950 && largeTexBytesSinceGc >= 8L * 1024L * 1024L)
                || (availMb > 0 && availMb < 1500 && largeTexBytesSinceGc >= 32L * 1024L * 1024L)
                || (availMb > 0 && availMb < 2500 && largeTexBytesSinceGc >= 96L * 1024L * 1024L)
                || (availMb > 0 && availMb < 3800 && largeTexBytesSinceGc >= 192L * 1024L * 1024L)
                || (largeTexBytesSinceGc >= 320L * 1024L * 1024L);

            if (!shouldCollect)
                return;

            long now = Environment.TickCount64;
            if (warn == 0 && (availMb == 0 || availMb >= 1100) && now - lastGcTickMs < 400)
                return;

            bool deepPass = (warn != 0) || (availMb > 0 && availMb < 1100);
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
            if (warn != 0 || (availMb > 0 && availMb < 750 && Environment.TickCount64 - lastGcTickMs >= 6000))
            {
                RunReclaim(warn != 0 ? "ios-memory-warning" : "low-avail-tick", fpBefore, deepPass: true);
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
                bool emergency = userForced || (warn != 0) || (availMb > 0 && availMb < 1100);
                if (!emergency)
                    continue;

                long minCooldown = (availMb > 0 && availMb < 700) ? 2200 : 4500;
                if (!userForced && warn == 0 && now - Volatile.Read(ref lastGcTickMs) < minCooldown)
                    continue;

                if (Interlocked.CompareExchange(ref reclaimInProgress, 1, 0) != 0)
                    continue;

                try
                {
                    // Trim StardewLoadingOptimizer decoded PNG cache if present, then compact managed heap + native malloc.
                    // Never call WaitForPendingFinalizers() from the background watchdog to avoid any finalizer-lock risk.
                    TrimExternalModCaches(userForced ? "user-bg-purge" : "watchdog");
                    Volatile.Write(ref lastGcTickMs, Environment.TickCount64);
                    largeTexBytesSinceGc = 0;

                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    NativeTrimMemory();

                    NativeGetMemoryStats(out int fpAfter, out int availAfter, out _);
                    int freed = fpBefore - fpAfter;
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

            TrimExternalModCaches(reason);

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

    private static void TrimExternalModCaches(string reason)
    {
        try
        {
            ResolveExternalCacheHandles();
            if (sloImageCacheInstanceField != null && sloImageCacheClearMethod != null)
            {
                object? inst = sloImageCacheInstanceField.GetValue(null);
                if (inst != null)
                    sloImageCacheClearMethod.Invoke(inst, new object[] { $"svmono-{reason}" });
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
