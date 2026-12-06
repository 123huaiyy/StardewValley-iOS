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

    [DllImport("__Internal", EntryPoint = "sv_bridge_log_line")]
    private static extern void NativeBridgeLogLine([MarshalAs(UnmanagedType.LPUTF8Str)] string message);

    private static long largeTexBytesSinceGc;
    private static long lastGcTickMs;
    private static long lastMainTickMs;
    private static int lastPostGcFootprintMb;
    private static int consecutiveLowYieldGcs;
    private static int sloTrimmedFootprintMb;
    private static int tickCounter;
    private static int watchdogStarted;
    private static int reclaimInProgress;

    // Cached late-bound handles for safe external cache trimming & MonoGame GL disposal flush.
    private static bool sloCheckedAfterStartup;
    private static PropertyInfo? game1TempContentProp;
    private static MethodInfo? contentUnloadMethod;
    private static FieldInfo? game1GraphicsField;
    private static PropertyInfo? gdmGraphicsDeviceProp;
    private static MethodInfo? gdDisposeContextsMethod;
    private static MethodInfo? mgIsOnUiThreadMethod;
    private static MethodInfo? mgThreadingRunMethod;
    private static FieldInfo? sloImageCacheInstanceField;
    private static MethodInfo? sloImageCacheClearMethod;

    /// <summary>
    /// Invoked on the game thread at the top of MonoGame Texture2D.PlatformConstruct(width, height, ...).
    /// Zero-allocation fast path for small Stardew textures (&lt; 512 KB).
    /// Tuned for Native ARM64 JIT burst speeds (hundreds of HD portrait textures in ~20s).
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
                || (availMb > 0 && availMb < 850 && largeTexBytesSinceGc >= 24L * 1024L * 1024L)
                || (availMb > 0 && availMb < 1300 && largeTexBytesSinceGc >= 48L * 1024L * 1024L)
                || (availMb > 0 && availMb < 2000 && largeTexBytesSinceGc >= 80L * 1024L * 1024L)
                || (availMb > 0 && availMb < 3000 && largeTexBytesSinceGc >= 128L * 1024L * 1024L)
                || (largeTexBytesSinceGc >= 224L * 1024L * 1024L);

            if (!shouldCollect)
                return;

            long now = Environment.TickCount64;
            long minCooldown = (availMb > 0 && availMb < 700) ? 350
                             : (availMb > 0 && availMb < 950) ? 700
                             : 1050;
            if (warn == 0 && now - Volatile.Read(ref lastGcTickMs) < minCooldown)
                return;

            // Under < 950 MB free (or iOS memory warning), run full 2-pass + finalizer drain +
            // MonoGame GraphicsDevice.DisposeContexts() so finalized Texture2Ds execute glDeleteTextures
            // immediately during long synchronous SaveLoaded/HDPortraits bursts instead of waiting for Present().
            bool deepPass = (warn != 0) || (availMb > 0 && availMb < 950);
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

            if (availMb > 0 && availMb < 720)
            {
                long now = Environment.TickCount64;
                int lastFp = Volatile.Read(ref lastPostGcFootprintMb);
                int lowYield = Volatile.Read(ref consecutiveLowYieldGcs);
                long cooldown = lowYield >= 2 ? 25_000 : (availMb < 520 ? 5_000 : 9_000);
                if ((lastFp == 0 || fpBefore >= lastFp + 48 || availMb < 520) && now - Volatile.Read(ref lastGcTickMs) >= cooldown)
                {
                    RunReclaim("critical-avail-tick", fpBefore, deepPass: availMb < 650);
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
        int sleepMs = 1500;
        while (true)
        {
            Thread.Sleep(sleepMs);
            try
            {
                long now = Environment.TickCount64;
                bool mainStalled = (now - Volatile.Read(ref lastMainTickMs)) > 1800;
                bool inLoading = mainStalled || SmapiRuntimeHooks.InGameTransitionActive;
                bool userForced = mainStalled && (NativeConsumeMemoryPurgeRequest() != 0);

                NativeGetMemoryStats(out int fpBefore, out int availMb, out int warn);
                sleepMs = (availMb > 0 && availMb < 1400) ? 1000 : 1500;
                int lastFp = Volatile.Read(ref lastPostGcFootprintMb);
                int grewMb = lastFp > 0 ? (fpBefore - lastFp) : 9999;

                // Reset low-yield backoff immediately whenever memory genuinely grew by >= 80 MB.
                if (grewMb >= 80 && Volatile.Read(ref consecutiveLowYieldGcs) != 0)
                    Volatile.Write(ref consecutiveLowYieldGcs, 0);

                bool shouldRun;
                if (userForced || warn != 0)
                {
                    shouldRun = true;
                }
                else if (inLoading)
                {
                    // Main thread is loading/saving or inside a transition (even at 2 FPS where mainStalled==false):
                    // keep headroom safe during fast Native ARM64 JIT texture/mod waves.
                    shouldRun = availMb > 0 && ((availMb < 750) || (availMb < 1350 && grewMb >= 64));
                }
                else
                {
                    // Active gameplay: never freeze smooth gameplay when RAM is flat & comfortable,
                    // but intervene before Jetsam danger (< 680 MB free with growth, or < 520 MB critical).
                    shouldRun = availMb > 0 && availMb < 680 && (grewMb >= 48 || availMb < 520);
                }

                if (!shouldRun)
                    continue;

                int lowYield = Volatile.Read(ref consecutiveLowYieldGcs);
                long minCooldown = inLoading
                    ? (availMb > 0 && availMb < 750 ? 2000 : (lowYield == 0 ? 4000 : (lowYield == 1 ? 10_000 : 25_000)))
                    : (lowYield == 0 ? 10_000 : (lowYield == 1 ? 25_000 : (lowYield == 2 ? 50_000 : 90_000)));
                if (!userForced && warn == 0 && now - Volatile.Read(ref lastGcTickMs) < minCooldown)
                    continue;

                if (Interlocked.CompareExchange(ref reclaimInProgress, 1, 0) != 0)
                    continue;

                try
                {
                    // Trim StardewLoadingOptimizer decoded PNG cache only when needed, then compact managed heap + native malloc.
                    // Never call WaitForPendingFinalizers() or GL DisposeContexts() from the background watchdog.
                    TrimExternalModCaches(userForced ? "user-bg-purge" : "watchdog", fpBefore, force: userForced);
                    Volatile.Write(ref lastGcTickMs, Environment.TickCount64);
                    largeTexBytesSinceGc = 0;

                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    NativeTrimMemory();

                    NativeGetMemoryStats(out int fpAfter, out int availAfter, out _);
                    int freed = fpBefore - fpAfter;
                    RecordReclaimOutcome(fpAfter, freed);
                    string line = $"[SVMono.MemGuard] Watchdog reclaimed {freed} MB ({(userForced ? "user-bg" : warn != 0 ? "ios-warn" : "low-avail")}): footprint {fpBefore} -> {fpAfter} MB (avail {availAfter} MB)";
                    Console.WriteLine(line);
                    if (freed >= 48 || warn != 0 || availAfter < 850)
                        LogToBridge(line);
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
            DrainFinalizersSafely();
            TryFlushPendingGlDisposals();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            if (!OperatingSystem.IsIOS())
                return 0;

            NativeTrimMemory();
            NativeGetMemoryStats(out int fpAfter, out int availAfter, out _);
            int freed = fpBefore - fpAfter;
            RecordReclaimOutcome(fpAfter, freed);
            int totalMb = fpAfter + availAfter;
            string line = $"[SVMono.MemGuard] Deep purge reclaimed {freed} MB ({reason}): footprint {fpBefore} -> {fpAfter} MB (avail {availAfter} MB)";
            Console.WriteLine(line);
            LogToBridge(line);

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
        bool needGame1 = game1TempContentProp == null || game1GraphicsField == null;
        bool needMg = mgIsOnUiThreadMethod == null;
        bool needSlo = sloImageCacheInstanceField == null && !sloCheckedAfterStartup;
        if (!needGame1 && !needMg && !needSlo)
            return;

        try
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            if (needGame1)
            {
                Assembly? svAsm = asms.FirstOrDefault(a => string.Equals(a.GetName().Name, "Stardew Valley", StringComparison.OrdinalIgnoreCase));
                Type? g1 = svAsm?.GetType("StardewValley.Game1");
                game1TempContentProp ??= g1?.GetProperty("temporaryContent", BindingFlags.Public | BindingFlags.Static);
                if (game1TempContentProp != null && contentUnloadMethod == null)
                {
                    contentUnloadMethod = game1TempContentProp.PropertyType.GetMethod("Unload", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }
                game1GraphicsField ??= g1?.GetField("graphics", BindingFlags.Public | BindingFlags.Static);
                if (game1GraphicsField != null && gdmGraphicsDeviceProp == null)
                {
                    gdmGraphicsDeviceProp = game1GraphicsField.FieldType.GetProperty("GraphicsDevice", BindingFlags.Public | BindingFlags.Instance);
                }
            }

            if (needMg)
            {
                Assembly? mgAsm = asms.FirstOrDefault(a => string.Equals(a.GetName().Name, "MonoGame.Framework", StringComparison.OrdinalIgnoreCase));
                Type? thrType = mgAsm?.GetType("Microsoft.Xna.Framework.Threading");
                mgIsOnUiThreadMethod = thrType?.GetMethod("IsOnUIThread", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                mgThreadingRunMethod = thrType?.GetMethod("Run", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                Type? gdType = mgAsm?.GetType("Microsoft.Xna.Framework.Graphics.GraphicsDevice");
                gdDisposeContextsMethod = gdType?.GetMethod("DisposeContexts", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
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

    /// <summary>
    /// Drains pending finalizers WITHOUT deadlocking MonoGame's RenderTarget2D.Dispose(false) -> Threading.BlockOnUIThread().
    /// On the Main UI/GL thread, runs GC.WaitForPendingFinalizers() on a ThreadPool worker while pumping
    /// Microsoft.Xna.Framework.Threading.Run() every 2ms so any finalizer queued for GL disposal completes immediately.
    /// </summary>
    private static void DrainFinalizersSafely()
    {
        try
        {
            ResolveExternalCacheHandles();
            bool onUi = (mgIsOnUiThreadMethod != null && mgIsOnUiThreadMethod.Invoke(null, null) is true);
            if (!onUi)
            {
                GC.WaitForPendingFinalizers();
                return;
            }

            using var done = new ManualResetEventSlim(false);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { GC.WaitForPendingFinalizers(); }
                catch { }
                finally
                {
                    try { done.Set(); } catch { }
                }
            });

            long deadline = Environment.TickCount64 + 2500L;
            while (!done.IsSet && Environment.TickCount64 < deadline)
            {
                try { mgThreadingRunMethod?.Invoke(null, null); } catch { }
                if (done.IsSet)
                    break;
                try { done.Wait(2); } catch { }
            }
            try { mgThreadingRunMethod?.Invoke(null, null); } catch { }
        }
        catch { }
    }

    /// <summary>
    /// Executes MonoGame's queued glDeleteTextures actions immediately when called on the GL/UI thread.
    /// Prevents hundreds of GC-finalized Texture2D objects from lingering in iOS unified VRAM during
    /// multi-second synchronous SaveLoaded/HDPortraits loops where Present() is not called.
    /// </summary>
    private static void TryFlushPendingGlDisposals()
    {
        try
        {
            ResolveExternalCacheHandles();
            if (mgIsOnUiThreadMethod == null || gdDisposeContextsMethod == null || game1GraphicsField == null || gdmGraphicsDeviceProp == null)
                return;
            if (mgIsOnUiThreadMethod.Invoke(null, null) is not bool onUi || !onUi)
                return;
            object? gdm = game1GraphicsField.GetValue(null);
            object? gd = gdm != null ? gdmGraphicsDeviceProp.GetValue(gdm) : null;
            if (gd != null)
                gdDisposeContextsMethod.Invoke(gd, null);
        }
        catch { }
    }

    private static void LogToBridge(string message)
    {
        if (!OperatingSystem.IsIOS())
            return;
        try { NativeBridgeLogLine(message); } catch { }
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

            if (deepPass)
                TrimExternalModCaches(reason, fpBeforeMb, force: false);

            // NOTE: Do NOT set GCSettings.LargeObjectHeapCompactionMode on Mono 9 (not implemented / throws);
            // Mono SGen compacts LOS directly via compacting: true.
            // Routine texture reclaims run a single fast compacting pass; deep 2-pass + finalizer drain +
            // immediate GL DisposeContexts flush runs on iOS memory warnings, < 950 MB headroom, and load stages.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (deepPass)
            {
                DrainFinalizersSafely();
                TryFlushPendingGlDisposals();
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
                    string line = $"[SVMono.MemGuard] Reclaimed {freed} MB ({reason}): footprint {fpBeforeMb} -> {fpAfterMb} MB (avail {availAfterMb} MB)";
                    Console.WriteLine(line);
                    if (deepPass || freed >= 64)
                        LogToBridge(line);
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
