using System.Runtime.InteropServices;

namespace SVMono.GameFixes;

/// <summary>
/// Active iOS memory-pressure & Large Object Space (LOS) GC guard.
/// Hooked into MonoGame's Texture2D.PlatformConstruct so giant HD / animated mod textures
/// (e.g. ScaleUp / ContentPatcherAnimations portrait sheets) reclaim dead byte[]/Color[]
/// buffers between loads instead of letting Mono SGen LOS accumulate into an iOS Jetsam OOM kill.
/// </summary>
public static class MemoryPressureGuard
{
    [DllImport("__Internal", EntryPoint = "sv_bridge_get_memory_stats")]
    private static extern void NativeGetMemoryStats(out int footprintMb, out int availMb, out int warningAndClear);

    [DllImport("__Internal", EntryPoint = "sv_bridge_trim_memory")]
    private static extern void NativeTrimMemory();

    private static long largeTexBytesSinceGc;
    private static long lastGcTickMs;
    private static int tickCounter;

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
    /// Releases ModCompatRewriter's cached Stardew Valley.dll Cecil AST and compacts the managed heap
    /// at major startup boundaries (e.g. after mod loading, before ContentPatcher).
    /// </summary>
    public static void ForceReclaim(string reason)
    {
        ModCompatRewriter.ReleaseCachedGameModule();
        if (!OperatingSystem.IsIOS())
        {
            RunReclaim(reason, 0, deepPass: true);
            return;
        }

        try
        {
            NativeGetMemoryStats(out int fpBefore, out _, out _);
            RunReclaim(reason, fpBefore, deepPass: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono.MemGuard] ForceReclaim fallback ({reason}): {ex.GetType().Name}: {ex.Message}");
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    private static void RunReclaim(string reason, int fpBeforeMb, bool deepPass)
    {
        largeTexBytesSinceGc = 0;
        lastGcTickMs = Environment.TickCount64;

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
}
