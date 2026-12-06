using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using SVMono.GameFixes;

namespace SVMono.Bootstrap;

/// <summary>
/// Managed entry point invoked by native/bridge.m via monovm_create_delegate.
/// Boots SVMono.GameFixes (Crash Sentinel + AutoCompat) and transfers control to
/// our iOS-patched SMAPI 4.5.2 (or vanilla Stardew Valley if DISABLE_SMAPI exists).
/// </summary>
public static class EntryPoint
{
    private static readonly Dictionary<string, string> AssemblyIndex = new(StringComparer.OrdinalIgnoreCase);

    [UnmanagedCallersOnly]
    public static int Run()
    {
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Console.WriteLine("[SVMono.Bootstrap] Starting Stardew Valley iOS (Mono 9 Interpreter)");
            Console.Out.Flush();

            IndexDotnetAssemblies();
            AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Console.WriteLine($"[SVMono.Bootstrap] Unhandled exception (terminating={e.IsTerminating}): {e.ExceptionObject}");
                ModControlStore.FlushReport();
            };

            SmapiRuntimeHooks.InitializeSession();

            string dotnetDir = ModControlStore.DotnetDir;
            string disableSmapiFlag = Path.Combine(dotnetDir, "DISABLE_SMAPI");
            string smapiPath = Path.Combine(dotnetDir, "StardewModdingAPI.dll");

            if (!File.Exists(disableSmapiFlag) && File.Exists(smapiPath))
            {
                SmapiRuntimeHooks.ReportLoadingProgress(0.03f, "正在启动 SMAPI 4.5.2...");
                Console.WriteLine($"[SVMono.Bootstrap] Launching SMAPI from {smapiPath} (mods={ModControlStore.ModsDir})");
                Console.Out.Flush();
                Assembly smapiAsm = Assembly.LoadFrom(smapiPath);
                Type? prog = smapiAsm.GetType("StardewModdingAPI.Program");
                MethodInfo? main = prog?.GetMethod("Main", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (main == null)
                    throw new InvalidOperationException("StardewModdingAPI.Program.Main not found");

                string[] args = new[] { "--no-terminal", "--mods-path", ModControlStore.ModsDir };
                main.Invoke(null, new object[] { args });
                SmapiRuntimeHooks.ReportLoadingStatus("");
                Console.Out.Flush();
                return 0;
            }

            string gamePath = Path.Combine(dotnetDir, "Stardew Valley.dll");
            if (!File.Exists(gamePath))
                throw new FileNotFoundException("Stardew Valley.dll not found in Documents/dotnet", gamePath);

            SmapiRuntimeHooks.ReportLoadingProgress(0.20f, "正在初始化星露谷物语...");
            Console.WriteLine($"[SVMono.Bootstrap] Launching vanilla Stardew Valley from {gamePath}");
            Console.Out.Flush();
            Assembly gameAsm = Assembly.LoadFrom(gamePath);
            Type? svProg = gameAsm.GetType("StardewValley.Program");
            MethodInfo? svMain = svProg?.GetMethod("Main", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (svMain == null)
                throw new InvalidOperationException("StardewValley.Program.Main not found");

            svMain.Invoke(null, new object[] { Array.Empty<string>() });
            SmapiRuntimeHooks.ReportLoadingStatus("");
            Console.Out.Flush();
            return 0;
        }
        catch (TargetInvocationException tie)
        {
            SmapiRuntimeHooks.ReportLoadingStatus("启动异常，请点击右侧齿轮查看日志");
            Console.WriteLine($"[SVMono.Bootstrap] FATAL inner exception: {tie.InnerException ?? tie}");
            Console.Out.Flush();
            ModControlStore.FlushReport();
            return 1;
        }
        catch (Exception ex)
        {
            SmapiRuntimeHooks.ReportLoadingStatus("启动异常，请点击右侧齿轮查看日志");
            Console.WriteLine($"[SVMono.Bootstrap] FATAL exception: {ex}");
            Console.Out.Flush();
            ModControlStore.FlushReport();
            return 1;
        }
    }

    private static void IndexDotnetAssemblies()
    {
        string dotnetDir = ModControlStore.DotnetDir;
        string[] searchDirs = new[]
        {
            dotnetDir,
            Path.Combine(dotnetDir, "smapi-internal"),
            AppContext.BaseDirectory,
        };

        foreach (string dir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;
            foreach (string dll in Directory.EnumerateFiles(dir, "*.dll"))
            {
                string simpleName = Path.GetFileNameWithoutExtension(dll);
                if (!AssemblyIndex.ContainsKey(simpleName))
                    AssemblyIndex[simpleName] = dll;
            }
        }
        Console.WriteLine($"[SVMono.Bootstrap] Indexed {AssemblyIndex.Count} assemblies");
    }

    private static Assembly? ResolveAssembly(object? sender, ResolveEventArgs args)
    {
        try
        {
            string? name = new AssemblyName(args.Name).Name;
            if (string.IsNullOrWhiteSpace(name))
                return null;

            foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            if (AssemblyIndex.TryGetValue(name, out string? path) && File.Exists(path))
                return Assembly.LoadFrom(path);

            // Fallback: check requesting assembly's folder + common mod subdirs (lib/libs/bin/assets)
            // and sibling mod folders under Documents/mods, always routing through AutoCompat!
            string? reqLoc = args.RequestingAssembly != null ? CompatAssemblyBridge.GetLocation(args.RequestingAssembly) : null;
            string? reqDir = !string.IsNullOrWhiteSpace(reqLoc) ? Path.GetDirectoryName(reqLoc) : null;
            if (!string.IsNullOrWhiteSpace(reqDir))
            {
                string[] probeDirs = new[]
                {
                    reqDir!,
                    Path.Combine(reqDir!, "lib"),
                    Path.Combine(reqDir!, "libs"),
                    Path.Combine(reqDir!, "bin"),
                    Path.Combine(reqDir!, "assets"),
                };
                foreach (string pd in probeDirs)
                {
                    string candidate = CompatFileIo.NormalizeReadPath(Path.Combine(pd, name + ".dll"));
                    if (File.Exists(candidate))
                        return CompatAssemblyBridge.LoadFrom(candidate);
                }
            }
            if (!string.IsNullOrWhiteSpace(SmapiRuntimeHooks.ActiveModDir))
            {
                string activeCand = CompatFileIo.NormalizeReadPath(Path.Combine(SmapiRuntimeHooks.ActiveModDir!, name + ".dll"));
                if (File.Exists(activeCand))
                    return CompatAssemblyBridge.LoadFrom(activeCand);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono.Bootstrap] AssemblyResolve error for '{args.Name}': {ex.Message}");
        }
        return null;
    }
}
