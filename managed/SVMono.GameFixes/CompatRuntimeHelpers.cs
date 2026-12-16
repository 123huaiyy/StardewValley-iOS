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

    public static Assembly LoadBytes(byte[] rawAssembly) => LoadBytes(rawAssembly, null);

    public static Assembly LoadBytes(byte[] rawAssembly, byte[]? rawSymbols)
    {
        if (rawAssembly == null || rawAssembly.Length == 0)
            return rawSymbols != null ? Assembly.Load(rawAssembly!, rawSymbols) : Assembly.Load(rawAssembly!);

        try
        {
            string modId = SmapiRuntimeHooks.ActiveModId ?? "mem-mod";
            string origDir = !string.IsNullOrWhiteSpace(SmapiRuntimeHooks.ActiveModDir)
                ? SmapiRuntimeHooks.ActiveModDir!
                : ModControlStore.ModsDir;
            string synthOrig = Path.Combine(origDir, $"{modId}_mem_{rawAssembly.Length}.dll");
            CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssemblyFromBytes(modId, synthOrig, rawAssembly);
            SmapiRuntimeHooks.MergeRewriteIntoReport(modId, rewrite);
            if (!string.IsNullOrWhiteSpace(rewrite.LoadedPath) && File.Exists(rewrite.LoadedPath))
            {
                Assembly loaded = Assembly.LoadFrom(rewrite.LoadedPath);
                RegisterLoadedAssembly(loaded, synthOrig);
                return loaded;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] AutoCompat LoadBytes fallback: {ex.Message}");
        }
        return rawSymbols != null ? Assembly.Load(rawAssembly, rawSymbols) : Assembly.Load(rawAssembly);
    }

    public static Assembly LoadFromStream(AssemblyLoadContext context, Stream assemblyStream)
        => LoadFromStream(context, assemblyStream, null);

    public static Assembly LoadFromStream(AssemblyLoadContext context, Stream assemblyStream, Stream? symbolsStream)
    {
        if (assemblyStream == null)
            return symbolsStream != null ? context.LoadFromStream(assemblyStream!, symbolsStream) : context.LoadFromStream(assemblyStream!);

        byte[] raw = ReadStreamToBytes(assemblyStream);
        try
        {
            string modId = SmapiRuntimeHooks.ActiveModId ?? "stream-mod";
            string origDir = !string.IsNullOrWhiteSpace(SmapiRuntimeHooks.ActiveModDir)
                ? SmapiRuntimeHooks.ActiveModDir!
                : ModControlStore.ModsDir;
            string synthOrig = Path.Combine(origDir, $"{modId}_stream_{raw.Length}.dll");
            CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssemblyFromBytes(modId, synthOrig, raw);
            SmapiRuntimeHooks.MergeRewriteIntoReport(modId, rewrite);
            if (!string.IsNullOrWhiteSpace(rewrite.LoadedPath) && File.Exists(rewrite.LoadedPath))
            {
                Assembly loaded = context.LoadFromAssemblyPath(rewrite.LoadedPath);
                RegisterLoadedAssembly(loaded, synthOrig);
                return loaded;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SVMono] AutoCompat LoadFromStream fallback: {ex.Message}");
        }

        using var ms = new MemoryStream(raw, writable: false);
        return symbolsStream != null ? context.LoadFromStream(ms, symbolsStream) : context.LoadFromStream(ms);
    }

    private static byte[] ReadStreamToBytes(Stream stream)
    {
        if (stream is MemoryStream existing && existing.TryGetBuffer(out ArraySegment<byte> seg))
        {
            int offset = (int)existing.Position;
            int len = Math.Max(0, seg.Count - offset);
            byte[] copy = new byte[len];
            Buffer.BlockCopy(seg.Array!, seg.Offset + offset, copy, 0, len);
            existing.Position = existing.Length;
            return copy;
        }
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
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
    public static void WriteAllLines(string path, string[] contents) => File.WriteAllLines(NormalizeWritePath(path), contents);
    public static void WriteAllLines(string path, IEnumerable<string> contents) => File.WriteAllLines(NormalizeWritePath(path), contents);
    public static void WriteAllLines(string path, IEnumerable<string> contents, Encoding encoding) => File.WriteAllLines(NormalizeWritePath(path), contents, encoding);
    public static void AppendAllText(string path, string? contents) => File.AppendAllText(NormalizeWritePath(path), contents);
    public static void AppendAllText(string path, string? contents, Encoding encoding) => File.AppendAllText(NormalizeWritePath(path), contents, encoding);
    public static Task<string> ReadAllTextAsync(string path, CancellationToken ct) => File.ReadAllTextAsync(NormalizeReadPath(path), ct);
    public static Task<string> ReadAllTextAsync(string path, Encoding encoding, CancellationToken ct) => File.ReadAllTextAsync(NormalizeReadPath(path), encoding, ct);
    public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken ct) => File.ReadAllBytesAsync(NormalizeReadPath(path), ct);
    public static Task<string[]> ReadAllLinesAsync(string path, CancellationToken ct) => File.ReadAllLinesAsync(NormalizeReadPath(path), ct);
    public static Task WriteAllTextAsync(string path, string? contents, CancellationToken ct) => File.WriteAllTextAsync(NormalizeWritePath(path), contents, ct);
    public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken ct) => File.WriteAllBytesAsync(NormalizeWritePath(path), bytes, ct);
    public static void FileCopy(string sourceFileName, string destFileName) => File.Copy(NormalizeReadPath(sourceFileName), NormalizeWritePath(destFileName));
    public static void FileCopy(string sourceFileName, string destFileName, bool overwrite) => File.Copy(NormalizeReadPath(sourceFileName), NormalizeWritePath(destFileName), overwrite);
    public static void FileMove(string sourceFileName, string destFileName) => File.Move(NormalizeReadPath(sourceFileName), NormalizeWritePath(destFileName));
    public static void FileMove(string sourceFileName, string destFileName, bool overwrite) => File.Move(NormalizeReadPath(sourceFileName), NormalizeWritePath(destFileName), overwrite);
    public static void FileDelete(string path) => File.Delete(NormalizeReadPath(path));
    public static DateTime GetLastWriteTime(string path) => File.GetLastWriteTime(NormalizeReadPath(path));
    public static DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(NormalizeReadPath(path));
    public static FileAttributes GetAttributes(string path) => File.GetAttributes(NormalizeReadPath(path));
    public static string[] GetFiles(string path) => Directory.GetFiles(NormalizeReadPath(path));
    public static string[] GetFiles(string path, string searchPattern) => Directory.GetFiles(NormalizeReadPath(path), searchPattern);
    public static string[] GetFiles(string path, string searchPattern, SearchOption searchOption) => Directory.GetFiles(NormalizeReadPath(path), searchPattern, searchOption);
    public static string[] GetDirectories(string path) => Directory.GetDirectories(NormalizeReadPath(path));
    public static string[] GetDirectories(string path, string searchPattern) => Directory.GetDirectories(NormalizeReadPath(path), searchPattern);
    public static string[] GetDirectories(string path, string searchPattern, SearchOption searchOption) => Directory.GetDirectories(NormalizeReadPath(path), searchPattern, searchOption);
    public static IEnumerable<string> EnumerateFiles(string path) => Directory.EnumerateFiles(NormalizeReadPath(path));
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern) => Directory.EnumerateFiles(NormalizeReadPath(path), searchPattern);
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) => Directory.EnumerateFiles(NormalizeReadPath(path), searchPattern, searchOption);
    public static IEnumerable<string> EnumerateDirectories(string path) => Directory.EnumerateDirectories(NormalizeReadPath(path));
    public static IEnumerable<string> EnumerateDirectories(string path, string searchPattern) => Directory.EnumerateDirectories(NormalizeReadPath(path), searchPattern);
    public static IEnumerable<string> EnumerateDirectories(string path, string searchPattern, SearchOption searchOption) => Directory.EnumerateDirectories(NormalizeReadPath(path), searchPattern, searchOption);
    public static IEnumerable<string> EnumerateFileSystemEntries(string path) => Directory.EnumerateFileSystemEntries(NormalizeReadPath(path));
    public static IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern) => Directory.EnumerateFileSystemEntries(NormalizeReadPath(path), searchPattern);
    public static IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern, SearchOption searchOption) => Directory.EnumerateFileSystemEntries(NormalizeReadPath(path), searchPattern, searchOption);
    public static DirectoryInfo CreateDirectory(string path) => Directory.CreateDirectory(NormalizeWritePath(path));
    public static void DirectoryDelete(string path) => Directory.Delete(NormalizeReadPath(path));
    public static void DirectoryDelete(string path, bool recursive) => Directory.Delete(NormalizeReadPath(path), recursive);
    public static void DirectoryMove(string sourceDirName, string destDirName) => Directory.Move(NormalizeReadPath(sourceDirName), NormalizeWritePath(destDirName));
    public static FileInfo NewFileInfo(string fileName) => new FileInfo(NormalizeReadPath(fileName));
    public static DirectoryInfo NewDirectoryInfo(string path) => new DirectoryInfo(NormalizeReadPath(path));
    public static StreamReader NewStreamReader(string path) => new StreamReader(NormalizeReadPath(path));
    public static StreamReader NewStreamReader(string path, Encoding encoding) => new StreamReader(NormalizeReadPath(path), encoding);
    public static StreamReader NewStreamReader(string path, bool detectEncodingFromByteOrderMarks) => new StreamReader(NormalizeReadPath(path), detectEncodingFromByteOrderMarks);
    public static StreamWriter NewStreamWriter(string path) => new StreamWriter(NormalizeWritePath(path));
    public static StreamWriter NewStreamWriter(string path, bool append) => new StreamWriter(NormalizeWritePath(path), append);
    public static StreamWriter NewStreamWriter(string path, bool append, Encoding encoding) => new StreamWriter(NormalizeWritePath(path), append, encoding);
    public static FileStream NewFileStream(string path, FileMode mode) =>
        new FileStream(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode);
    public static FileStream NewFileStream(string path, FileMode mode, FileAccess access) =>
        new FileStream(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode, access);
    public static FileStream NewFileStream(string path, FileMode mode, FileAccess access, FileShare share) =>
        new FileStream(mode is FileMode.Open ? NormalizeReadPath(path) : NormalizeWritePath(path), mode, access, share);
    public static string Combine2(string path1, string path2) => Path.Combine(NormalizeSeparators(path1), NormalizeSeparators(path2));
    public static string Combine3(string path1, string path2, string path3) => Path.Combine(NormalizeSeparators(path1), NormalizeSeparators(path2), NormalizeSeparators(path3));
    public static string Combine4(string path1, string path2, string path3, string path4) => Path.Combine(NormalizeSeparators(path1), NormalizeSeparators(path2), NormalizeSeparators(path3), NormalizeSeparators(path4));
    public static string CombineArray(string[] paths)
    {
        if (paths == null || paths.Length == 0)
            return Path.Combine(paths ?? Array.Empty<string>());
        string[] norm = new string[paths.Length];
        for (int i = 0; i < paths.Length; i++)
            norm[i] = NormalizeSeparators(paths[i]);
        return Path.Combine(norm);
    }
    public static string? PathGetDirectoryName(string? path) => path == null ? null : Path.GetDirectoryName(NormalizeSeparators(path));
    public static string? PathGetFileName(string? path) => path == null ? null : Path.GetFileName(NormalizeSeparators(path));
    public static string? PathGetFileNameWithoutExtension(string? path) => path == null ? null : Path.GetFileNameWithoutExtension(NormalizeSeparators(path));
    public static string? PathGetExtension(string? path) => path == null ? null : Path.GetExtension(NormalizeSeparators(path));
    public static string PathGetFullPath(string path) => Path.GetFullPath(NormalizeSeparators(path));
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
    public static IntPtr SafeGetMainWindowHandle(Process? _) => IntPtr.Zero;
    public static string SafeGetMainWindowTitle(Process? _) => "Stardew Valley";
    public static Process[] SafeGetProcessesByName(string? _) => Array.Empty<Process>();
    public static Process[] SafeGetProcesses() => Array.Empty<Process>();
    public static void SafeSetEnvironmentVariable(string variable, string? value, EnvironmentVariableTarget _)
    {
        try { Environment.SetEnvironmentVariable(variable, value); } catch { }
    }
    public static object? SafeRegistryGetValue(string? _key, string? _valueName, object? defaultValue) => defaultValue;
    public static void NoOpSetCursor(object? _) { }
    public static void NoOpSetWindowTitle(object? _, string? __) { }
    public static void NoOpSetWindowBool(object? _, bool __) { }
}

/// <summary>
/// Graphics, Shader &amp; RenderTarget runtime compatibility bridge (inspired by StS2 AutoCompat v11
/// CompatRenderingShims): marks every MonoGame RenderTarget2D to protect it from ETC2 compression,
/// syncs the AutoRepairShaders toggle into native gl_shim.c, and audits MGFX shader profiles (OpenGL vs DX11).
/// </summary>
public static class CompatGraphicsShims
{
    private const string OpenGLES = "/System/Library/Frameworks/OpenGLES.framework/OpenGLES";
    private const int SdlSyswmUIKit = 5;
    private const uint GlRenderbuffer = 0x8D41;
    private const uint GlRenderbufferBinding = 0x8CA7;
    private static SdlVersion sdlVersion;
    private static bool drawablePresentUnavailable;
    private static bool reportedDrawableRebind;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SdlVersion
    {
        public byte Major, Minor, Patch;
    }

    // SDL2's arm64 SDL_SysWMinfo has an eight-byte header and a 64-byte union.
    // The UIKit member starts with a UIWindow pointer, then the framebuffer and color renderbuffer IDs.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct SdlUIKitWindowInfo
    {
        [FieldOffset(0)] public SdlVersion Version;
        [FieldOffset(4)] public int Subsystem;
        [FieldOffset(20)] public uint ColorRenderbuffer;
    }

    [DllImport("__Internal", EntryPoint = "SDL_GL_GetCurrentWindow")]
    private static extern IntPtr GetCurrentSdlGlWindow();

    [DllImport("__Internal", EntryPoint = "SDL_GetVersion")]
    private static extern void GetSdlVersion(out SdlVersion version);

    [DllImport("__Internal", EntryPoint = "SDL_GetWindowWMInfo")]
    private static extern int GetSdlWindowInfo(IntPtr window, ref SdlUIKitWindowInfo info);

    [DllImport(OpenGLES, EntryPoint = "glGetIntegerv")]
    private static extern void GetGlInteger(uint parameter, out uint value);

    [DllImport(OpenGLES, EntryPoint = "glBindRenderbuffer")]
    private static extern void BindRenderbuffer(uint target, uint buffer);

    internal static void PrepareDrawablePresent()
    {
        if (!OperatingSystem.IsIOS() || drawablePresentUnavailable)
            return;

        try
        {
            IntPtr window = GetCurrentSdlGlWindow();
            if (window == IntPtr.Zero)
                return;

            if (sdlVersion.Major == 0)
                GetSdlVersion(out sdlVersion);
            if (sdlVersion.Major != 2)
                return;

            var info = new SdlUIKitWindowInfo { Version = sdlVersion };
            if (GetSdlWindowInfo(window, ref info) == 0 || info.Subsystem != SdlSyswmUIKit || info.ColorRenderbuffer == 0)
                return;

            // SDL's UIKit swap presents whichever renderbuffer is bound. Offscreen depth
            // allocation can leave that renderbuffer bound even after switching back to the window's FBO.
            GetGlInteger(GlRenderbufferBinding, out uint bound);
            if (bound == info.ColorRenderbuffer)
                return;
            BindRenderbuffer(GlRenderbuffer, info.ColorRenderbuffer);

            if (!reportedDrawableRebind)
            {
                reportedDrawableRebind = true;
                Console.WriteLine($"[SVMono.Display] Restored SDL drawable color renderbuffer {info.ColorRenderbuffer} before present (was {bound}).");
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            drawablePresentUnavailable = true;
            Console.WriteLine($"[SVMono.Display] Drawable rebind unavailable ({error.GetType().Name}).");
        }
    }

    [DllImport("__Internal", EntryPoint = "sv_gl_mark_render_target")]
    private static extern void NativeMarkRenderTarget(uint texId);

    [DllImport("__Internal", EntryPoint = "sv_gl_set_auto_repair_shaders")]
    private static extern void NativeSetAutoRepairShaders(int enabled);

    [DllImport("__Internal", EntryPoint = "sv_gl_get_shader_compat_stats")]
    private static extern void NativeGetShaderCompatStats(out int translated, out int repaired, out int failed, out int rtProtected);

    [DllImport("__Internal", EntryPoint = "sv_gl_has_r32f_rt")]
    private static extern int NativeHasR32FRenderTarget();

    private static int r32fRtSupportCached = -1; // -1=unprobed, 0=unsupported, 1=supported
    private static bool? packedDepthTestOverride;

    public static void SetPackedRgba8DepthForTesting(bool? force)
    {
        packedDepthTestOverride = force;
    }

    public static bool NeedsPackedRgba8Depth()
    {
        if (packedDepthTestOverride.HasValue)
            return packedDepthTestOverride.Value;
        if (!OperatingSystem.IsIOS())
            return false;
        int v = Volatile.Read(ref r32fRtSupportCached);
        if (v < 0)
        {
            try { v = NativeHasR32FRenderTarget() != 0 ? 1 : 0; }
            catch { v = 0; }
            Volatile.Write(ref r32fRtSupportCached, v);
        }
        return v == 0;
    }

    /// <summary>
    /// Returns SurfaceFormat.Color (0, RGBA8) when GL_R32F render targets or GL_MAX float blending
    /// are unsupported (e.g. Apple iOS EAGL GLES 3.0), or SurfaceFormat.Single (13) otherwise.
    /// </summary>
    public static int GetPackedDepthSurfaceFormat()
    {
        return NeedsPackedRgba8Depth() ? 0 : 13;
    }

    /// <summary>
    /// Returns ClearOptions.Target | ClearOptions.DepthBuffer | ClearOptions.Stencil (7) when
    /// hardware Depth24 resolves DynamicShader's packed RGBA8 depth buffer, or Target | Stencil (5).
    /// </summary>
    public static int GetPackedDepthClearOptions()
    {
        return NeedsPackedRgba8Depth() ? 7 : 5;
    }

    /// <summary>
    /// Configures DepthStencilState (MarkStanding / GroundBehindStanding) to enable hardware
    /// Depth24 LessEqual testing when R32F GL_MAX blending is unavailable.
    /// </summary>
    public static void ConfigurePackedDepthStencilState(object? depthStencilState)
    {
        if (depthStencilState == null || !NeedsPackedRgba8Depth())
            return;
        try
        {
            Type t = depthStencilState.GetType();
            t.GetProperty("DepthBufferEnable")?.SetValue(depthStencilState, true);
            t.GetProperty("DepthBufferWriteEnable")?.SetValue(depthStencilState, true);
            PropertyInfo? fnProp = t.GetProperty("DepthBufferFunction");
            if (fnProp != null)
            {
                object lessEqual = fnProp.PropertyType.IsEnum
                    ? Enum.ToObject(fnProp.PropertyType, 3) // CompareFunction.LessEqual
                    : 3;
                fnProp.SetValue(depthStencilState, lessEqual);
            }
        }
        catch { }
    }

    /// <summary>
    /// Returns BlendState.Opaque when hardware Depth24 resolves packed RGBA8 depth, preserving
    /// MaxBlend untouched for R8 shadow masks.
    /// </summary>
    public static object? GetPackedDepthBlendState(object? defaultMaxBlend)
    {
        if (defaultMaxBlend == null || !NeedsPackedRgba8Depth())
            return defaultMaxBlend;
        try
        {
            Type type = defaultMaxBlend.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            return type.GetField("Opaque", flags)?.GetValue(null)
                ?? type.GetProperty("Opaque", flags)?.GetValue(null)
                ?? defaultMaxBlend;
        }
        catch
        {
            return defaultMaxBlend;
        }
    }

    public static void SyncShaderRepairSetting()
    {
        if (!OperatingSystem.IsIOS())
            return;
        try
        {
            bool enabled = ModControlStore.LoadConfig().AutoRepairShaders;
            NativeSetAutoRepairShaders(enabled ? 1 : 0);
        }
        catch { }
    }

    public static void OnRenderTargetCreated(int glTexture)
    {
        if (glTexture <= 0 || !OperatingSystem.IsIOS())
            return;
        try
        {
            NativeMarkRenderTarget((uint)glTexture);
        }
        catch { }
    }

    public static void GetShaderStats(out int translated, out int repaired, out int failed, out int rtProtected)
    {
        translated = 0; repaired = 0; failed = 0; rtProtected = 0;
        if (!OperatingSystem.IsIOS())
            return;
        try
        {
            NativeGetShaderCompatStats(out translated, out repaired, out failed, out rtProtected);
        }
        catch { }
    }

    /// <summary>
    /// Inspects raw MGFX or XNB-wrapped Effect bytes for MonoGame's "MGFX" signature and profile byte:
    ///   0 = OpenGL (GLSL text — supported natively via our unified GLES 3.00 translator)
    ///   1 = DirectX 11 (DXBC bytecode — desktop-Windows DX11 only)
    /// Returns true if an MGFX header was located.
    /// </summary>
    public static bool TryInspectMgfxProfile(ReadOnlySpan<byte> bytes, out byte profile)
    {
        profile = 0xFF;
        if (bytes.Length < 6)
            return false;

        int limit = Math.Min(bytes.Length - 6, 256);
        for (int i = 0; i <= limit; i++)
        {
            if (bytes[i] == (byte)'M' && bytes[i + 1] == (byte)'G' &&
                bytes[i + 2] == (byte)'F' && bytes[i + 3] == (byte)'X')
            {
                // Header layout: 'M','G','F','X', version (byte), profile (byte: 0=OpenGL, 1=DirectX_11)
                byte ver = bytes[i + 4];
                byte prof = bytes[i + 5];
                if (ver >= 1 && ver <= 20 && prof <= 2)
                {
                    profile = prof;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Called at runtime when MonoGame constructs an Effect from bytecode so any DX11-only mod shader
    /// produces a clear Chinese diagnostic instead of a cryptic profile exception.
    /// </summary>
    public static void AuditEffectBytes(byte[]? effectCode)
    {
        if (effectCode == null || effectCode.Length < 6)
            return;
        if (TryInspectMgfxProfile(effectCode, out byte profile) && profile == 1)
        {
            string modId = SmapiRuntimeHooks.ActiveModId ?? "runtime";
            string msg = "检测到 DirectX 11 (DXBC) 着色器字节码；iOS/macOS 需使用 DesktopGL (OpenGL) 编译的着色器文件";
            Console.WriteLine($"[SVMono.Shader] WARNING ({modId}): {msg}");
            if (!string.IsNullOrWhiteSpace(SmapiRuntimeHooks.ActiveModId))
            {
                ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(SmapiRuntimeHooks.ActiveModId!);
                if (!entry.Warnings.Contains(msg))
                    entry.Warnings.Add(msg);
            }
        }
    }

    /// <summary>
    /// Fast header-only scan of a mod's directory for compiled MGFX shaders (.fxb / .mgfx / .mgfxo / .xnb).
    /// Records shader compatibility protection &amp; any DX11-only shader warnings into mods_compat_report.json.
    /// </summary>
    public static (int OpenGlShaders, int DirectXShaders) ScanModShaderAssets(string? modId, string? modDir)
    {
        int oglCount = 0;
        int dxCount = 0;
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
            return (0, 0);

        try
        {
            byte[] headerBuf = new byte[256];
            int checkedFiles = 0;
            foreach (string file in Directory.EnumerateFiles(modDir, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains(ModControlStore.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".fxb", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".mgfx", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".mgfxo", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".xnb", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (++checkedFiles > 128)
                    break;

                try
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    int read = fs.Read(headerBuf, 0, headerBuf.Length);
                    if (read >= 6 && TryInspectMgfxProfile(headerBuf.AsSpan(0, read), out byte prof))
                    {
                        if (prof == 0) oglCount++;
                        else if (prof == 1) dxCount++;
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(modId) && (oglCount > 0 || dxCount > 0))
            {
                ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId!);
                if (oglCount > 0)
                {
                    string note = $"检测到 {oglCount} 个自定义着色器（已启用 GLES 3.0 通用转译与渲染目标自愈保护）";
                    if (!entry.Actions.Contains(note))
                        entry.Actions.Add(note);
                }
                if (dxCount > 0)
                {
                    string warn = $"检测到 {dxCount} 个 DirectX 11 专用着色器（iOS/macOS 需 OpenGL 版着色器，部分特效可能自动回退）";
                    if (!entry.Warnings.Contains(warn))
                        entry.Warnings.Add(warn);
                }
            }
        }
        catch { }

        return (oglCount, dxCount);
    }
}
