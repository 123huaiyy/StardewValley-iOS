using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;

namespace SVMono.GameFixes;

/// <summary>
/// Preserves original mod file locations for assemblies rewritten into Documents/mods/.svcompat_cache/
/// and routes dynamic mod assembly loading through ModCompatRewriter automatically.
/// </summary>
public static class CompatAssemblyBridge
{
    private static readonly ConcurrentDictionary<string, string> CachedDllToOriginal = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> CachedDirToOriginalDir = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<Assembly, string> AssemblyToOriginalPath = new();

    public static void RegisterAdaptedPath(string originalDllPath, string cachedDllPath)
    {
        if (string.IsNullOrWhiteSpace(originalDllPath) || string.IsNullOrWhiteSpace(cachedDllPath))
            return;

        string normOrig = NormalizeSeparators(originalDllPath);
        string normCached = NormalizeSeparators(cachedDllPath);
        if (string.Equals(normOrig, normCached, StringComparison.OrdinalIgnoreCase))
            return;

        CachedDllToOriginal[normCached] = normOrig;

        string? origDir = Path.GetDirectoryName(normOrig);
        string? cachedDir = Path.GetDirectoryName(normCached);
        if (!string.IsNullOrWhiteSpace(origDir) && !string.IsNullOrWhiteSpace(cachedDir))
        {
            CachedDirToOriginalDir[TrimTrailingSlash(NormalizeSeparators(cachedDir))] =
                TrimTrailingSlash(NormalizeSeparators(origDir));
        }
    }

    public static void RegisterLoadedAssembly(Assembly? assembly, string originalDllPath)
    {
        if (assembly == null || string.IsNullOrWhiteSpace(originalDllPath))
            return;

        string normOrig = NormalizeSeparators(originalDllPath);
        AssemblyToOriginalPath.Remove(assembly);
        AssemblyToOriginalPath.Add(assembly, normOrig);

        if (!string.IsNullOrEmpty(assembly.Location))
            RegisterAdaptedPath(normOrig, assembly.Location);
    }

    public static string GetLocation(Assembly? assembly)
    {
        if (assembly == null)
            return "";
        if (AssemblyToOriginalPath.TryGetValue(assembly, out string? mapped) && !string.IsNullOrEmpty(mapped))
            return mapped;

        string loc = assembly.Location;
        if (string.IsNullOrEmpty(loc))
            return loc;

        string norm = NormalizeSeparators(loc);
        if (CachedDllToOriginal.TryGetValue(norm, out string? orig))
            return orig;

        return loc;
    }

    public static string? GetCodeBase(Assembly? assembly)
    {
        string loc = GetLocation(assembly);
        if (!string.IsNullOrEmpty(loc))
        {
            try { return new Uri(loc).AbsoluteUri; } catch { }
        }
#pragma warning disable SYSLIB0012
        return assembly?.CodeBase;
#pragma warning restore SYSLIB0012
    }

    public static string GetModuleFullyQualifiedName(Module? module)
    {
        if (module == null)
            return "";
        string loc = GetLocation(module.Assembly);
        return !string.IsNullOrEmpty(loc) ? loc : module.FullyQualifiedName;
    }

    public static string? TryRemapCachePath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || CachedDirToOriginalDir.IsEmpty)
            return null;
        if (!normalizedPath.Contains(ModControlStore.CacheFolderName, StringComparison.OrdinalIgnoreCase))
            return null;
        if (normalizedPath.EndsWith(".compat.json", StringComparison.OrdinalIgnoreCase))
            return null;

        string trimmed = TrimTrailingSlash(normalizedPath);
        foreach (KeyValuePair<string, string> pair in CachedDirToOriginalDir)
        {
            string cachePrefix = pair.Key;
            if (string.Equals(trimmed, cachePrefix, StringComparison.OrdinalIgnoreCase))
                return pair.Value;

            if (normalizedPath.StartsWith(cachePrefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                if (CachedDllToOriginal.ContainsKey(normalizedPath))
                    return null;
                string relative = normalizedPath[(cachePrefix.Length + 1)..];
                return pair.Value + "/" + relative;
            }
        }
        return null;
    }

    public static Assembly LoadFromAssemblyPath(AssemblyLoadContext context, string assemblyPath)
    {
        string realPath = CompatFileIo.NormalizeReadPath(assemblyPath);
        string modId = SmapiRuntimeHooks.ActiveModId ?? Path.GetFileNameWithoutExtension(realPath);
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        SmapiRuntimeHooks.MergeRewriteIntoReport(modId, rewrite);
        Assembly loaded = context.LoadFromAssemblyPath(rewrite.LoadedPath);
        RegisterLoadedAssembly(loaded, realPath);
        return loaded;
    }

    public static Assembly LoadFrom(string assemblyFile)
    {
        string realPath = CompatFileIo.NormalizeReadPath(assemblyFile);
        string modId = SmapiRuntimeHooks.ActiveModId ?? Path.GetFileNameWithoutExtension(realPath);
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        SmapiRuntimeHooks.MergeRewriteIntoReport(modId, rewrite);
        Assembly loaded = Assembly.LoadFrom(rewrite.LoadedPath);
        RegisterLoadedAssembly(loaded, realPath);
        return loaded;
    }

    public static Assembly LoadFile(string path)
    {
        string realPath = CompatFileIo.NormalizeReadPath(path);
        string modId = SmapiRuntimeHooks.ActiveModId ?? Path.GetFileNameWithoutExtension(realPath);
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        SmapiRuntimeHooks.MergeRewriteIntoReport(modId, rewrite);
        Assembly loaded = Assembly.LoadFile(rewrite.LoadedPath);
        RegisterLoadedAssembly(loaded, realPath);
        return loaded;
    }

    private static string NormalizeSeparators(string path) => path.Replace('\\', '/');
    private static string TrimTrailingSlash(string path) => path.Length > 1 ? path.TrimEnd('/') : path;
}

/// <summary>
/// Cross-platform IO helpers targeted by ModCompatRewriter so Windows SMAPI mods
/// tolerate backslashes, APFS case-sensitive lookups, and cache-directory remapping.
/// </summary>
public static class CompatFileIo
{
    public static string NormalizeSeparators(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;
        string p = path.Replace('\\', '/');
        string? remapped = CompatAssemblyBridge.TryRemapCachePath(p);
        return remapped ?? p;
    }

    public static string NormalizeReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        string p = NormalizeSeparators(path);
        if (!SmapiRuntimeHooks.StartupCompleted && SmapiRuntimeHooks.IsPostLoadMods)
            SmapiRuntimeHooks.OnStartupModFileActivity(p);
        if (File.Exists(p) || Directory.Exists(p))
            return p;
        // Fallback for mods querying Environment.SpecialFolder.ApplicationData (".../.config/StardewValley/...")
        // when actual saves/data live in "<Documents>/StardewValley/...".
        const string dotConfigMarker = "/.config/StardewValley";
        int cfgIdx = p.IndexOf(dotConfigMarker, StringComparison.OrdinalIgnoreCase);
        if (cfgIdx >= 0)
        {
            string redirected = p.Substring(0, cfgIdx) + "/StardewValley" + p.Substring(cfgIdx + dotConfigMarker.Length);
            if (File.Exists(redirected) || Directory.Exists(redirected))
                return redirected;
            string? ciRedirected = ResolveCaseInsensitive(redirected);
            if (ciRedirected != null)
                return ciRedirected;
        }
        return ResolveCaseInsensitive(p) ?? p;
    }

    public static string NormalizeWritePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        string p = NormalizeSeparators(path);
        string? dir = Path.GetDirectoryName(p);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            string? resolvedDir = ResolveCaseInsensitive(dir);
            if (!string.IsNullOrEmpty(resolvedDir))
                return Path.Combine(resolvedDir, Path.GetFileName(p));
        }
        return p;
    }

    private static string? ResolveCaseInsensitive(string path)
    {
        try
        {
            bool rooted = Path.IsPathRooted(path);
            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return null;

            string current = rooted ? "/" : ".";
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part == ".") continue;
                if (part == "..")
                {
                    current = Path.GetFullPath(Path.Combine(current, ".."));
                    continue;
                }

                string exact = Path.Combine(current, part);
                if (File.Exists(exact) || Directory.Exists(exact))
                {
                    current = exact;
                    continue;
                }

                if (!Directory.Exists(current))
                    return null;

                string? match = null;
                foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, part, StringComparison.OrdinalIgnoreCase))
                    {
                        match = entry;
                        break;
                    }
                }
                if (match == null)
                    return null;
                current = match;
            }
            return current;
        }
        catch
        {
            return null;
        }
    }

    public static bool FileExists(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(NormalizeReadPath(path!));
    public static bool DirectoryExists(string? path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(NormalizeReadPath(path!));
    public static string ReadAllText(string path) => File.ReadAllText(NormalizeReadPath(path));
    public static string ReadAllText(string path, Encoding encoding) => File.ReadAllText(NormalizeReadPath(path), encoding);
    public static string[] ReadAllLines(string path) => File.ReadAllLines(NormalizeReadPath(path));
    public static string[] ReadAllLines(string path, Encoding encoding) => File.ReadAllLines(NormalizeReadPath(path), encoding);
    public static byte[] ReadAllBytes(string path) => File.ReadAllBytes(NormalizeReadPath(path));
    public static FileStream OpenRead(string path) => File.OpenRead(NormalizeReadPath(path));
    public static StreamReader OpenText(string path) => File.OpenText(NormalizeReadPath(path));
    public static FileStream Open(string path, FileMode mode) =>
        File.Open(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode);
    public static FileStream Open(string path, FileMode mode, FileAccess access) =>
        File.Open(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode, access);
    public static FileStream Open(string path, FileMode mode, FileAccess access, FileShare share) =>
        File.Open(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode, access, share);
    public static void WriteAllText(string path, string? contents) => File.WriteAllText(NormalizeWritePath(path), contents);
    public static void WriteAllText(string path, string? contents, Encoding encoding) => File.WriteAllText(NormalizeWritePath(path), contents, encoding);
    public static void WriteAllBytes(string path, byte[] bytes) => File.WriteAllBytes(NormalizeWritePath(path), bytes);
    public static string[] GetFiles(string path) => Directory.GetFiles(NormalizeReadPath(path));
    public static string[] GetFiles(string path, string searchPattern) => Directory.GetFiles(NormalizeReadPath(path), searchPattern);
    public static string[] GetFiles(string path, string searchPattern, SearchOption searchOption) => Directory.GetFiles(NormalizeReadPath(path), searchPattern, searchOption);
    public static string[] GetDirectories(string path) => Directory.GetDirectories(NormalizeReadPath(path));
    public static string[] GetDirectories(string path, string searchPattern) => Directory.GetDirectories(NormalizeReadPath(path), searchPattern);
    public static string[] GetDirectories(string path, string searchPattern, SearchOption searchOption) => Directory.GetDirectories(NormalizeReadPath(path), searchPattern, searchOption);
    public static IEnumerable<string> EnumerateFiles(string path) => Directory.EnumerateFiles(NormalizeReadPath(path));
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern) => Directory.EnumerateFiles(NormalizeReadPath(path), searchPattern);
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) => Directory.EnumerateFiles(NormalizeReadPath(path), searchPattern, searchOption);
    public static DirectoryInfo CreateDirectory(string path) => Directory.CreateDirectory(NormalizeWritePath(path));
    public static FileInfo NewFileInfo(string fileName) => new FileInfo(NormalizeReadPath(fileName));
    public static DirectoryInfo NewDirectoryInfo(string path) => new DirectoryInfo(NormalizeReadPath(path));
    public static FileStream NewFileStream(string path, FileMode mode) =>
        new FileStream(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode);
    public static FileStream NewFileStream(string path, FileMode mode, FileAccess access) =>
        new FileStream(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode, access);
    public static FileStream NewFileStream(string path, FileMode mode, FileAccess access, FileShare share) =>
        new FileStream(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode, access, share);
    public static string Combine2(string path1, string path2) => Path.Combine(NormalizeSeparators(path1), NormalizeSeparators(path2));
    public static string Combine3(string path1, string path2, string path3) => Path.Combine(NormalizeSeparators(path1), NormalizeSeparators(path2), NormalizeSeparators(path3));
    public static string Combine4(string path1, string path2, string path3, string path4) => Path.Combine(NormalizeSeparators(path1), NormalizeSeparators(path2), NormalizeSeparators(path3), NormalizeSeparators(path4));
}

/// <summary>
/// Safe iOS replacements for Windows-only desktop actions (Process.Start, clipboard, console title).
/// </summary>
public static class CompatDesktopStubs
{
    [DllImport("__Internal", EntryPoint = "svmono_open_url")]
    private static extern void NativeOpenUrl(string url);

    [DllImport("__Internal", EntryPoint = "svmono_get_clipboard")]
    private static extern IntPtr NativeGetClipboard();

    [DllImport("__Internal", EntryPoint = "svmono_set_clipboard")]
    private static extern void NativeSetClipboard(string text);

    [DllImport("__Internal", EntryPoint = "sv_bridge_get_memory_snapshot")]
    private static extern void NativeGetMemorySnapshot(out int footprintMb, out int totalMb);

    public static long SafeGetProcessWorkingSet64(Process? process)
    {
        try
        {
            if (OperatingSystem.IsIOS())
            {
                NativeGetMemorySnapshot(out int fpMb, out _);
                if (fpMb > 0)
                    return (long)fpMb * 1024L * 1024L;
            }
        }
        catch { }
        return GC.GetTotalMemory(false);
    }

    public static ProcessPriorityClass SafeGetProcessPriorityClass(Process? process) => ProcessPriorityClass.Normal;
    public static void NoOpSetProcessPriorityClass(Process? process, ProcessPriorityClass priority) { }
    public static IntPtr SafeGetProcessAffinity(Process? process) => (IntPtr)0x3F;
    public static void NoOpSetProcessAffinity(Process? process, IntPtr affinity) { }
    public static void NoOpProcessVoid(Process? process) { }

    public static Process? SafeProcessStart(string fileName) => SafeProcessStart(fileName, "");

    public static Process? SafeProcessStart(string fileName, string arguments)
    {
        TryOpenIfUrl(fileName);
        TryOpenIfUrl(arguments);
        Console.WriteLine($"[SVMono] Intercepted Process.Start('{fileName}', '{arguments}') safely on iOS");
        return null;
    }

    public static Process? SafeProcessStart(ProcessStartInfo? startInfo)
    {
        if (startInfo != null)
        {
            TryOpenIfUrl(startInfo.FileName);
            TryOpenIfUrl(startInfo.Arguments);
            Console.WriteLine($"[SVMono] Intercepted Process.Start('{startInfo.FileName}') safely on iOS");
        }
        return null;
    }

    private static void TryOpenIfUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return;
        string trimmed = candidate.Trim().Trim('"');
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (OperatingSystem.IsIOS())
                    NativeOpenUrl(trimmed);
            }
            catch
            {
                // Non-iOS desktop test environment.
            }
        }
    }

    public static string GetClipboardText()
    {
        try
        {
            if (OperatingSystem.IsIOS())
            {
                IntPtr p = NativeGetClipboard();
                return p != IntPtr.Zero ? (Marshal.PtrToStringUTF8(p) ?? "") : "";
            }
        }
        catch { }
        return "";
    }

    public static void SetClipboardText(string? text)
    {
        try
        {
            if (OperatingSystem.IsIOS())
                NativeSetClipboard(text ?? "");
        }
        catch { }
    }

    public static bool DesktopGetClipboardText(ref string output)
    {
        output = GetClipboardText();
        return true;
    }

    public static bool DesktopSetClipboardText(string? text)
    {
        SetClipboardText(text);
        return true;
    }

    public static void NoOpSetConsoleTitle(string? _) { }
    public static int SafeGetConsoleWindowWidth() => 120;
    public static int SafeGetConsoleWindowHeight() => 40;
    public static string? SafeReadLine() => null;
    public static ConsoleKeyInfo SafeReadKey0() => new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
    public static ConsoleKeyInfo SafeReadKey(bool _ = false) => new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
    public static ConsoleColor SafeGetConsoleColor() => ConsoleColor.Gray;
    public static void NoOpSetConsoleColor(ConsoleColor _) { }
    public static void NoOpResetConsoleColor() { }
    public static void NoOpVoid() { }
    public static void NoOpBool(bool _) { }
    public static void NoOpSetApartmentState(Thread? _, ApartmentState __) { }
}
