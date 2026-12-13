using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Se7enPro.Models;

namespace Se7enPro.Services;

public sealed class InstalledAppInfo
{
        public string Name { get; init; } = "";

        public string ExePath { get; init; } = "";

        public string FileName { get; init; } = "";

        public bool IsRunning { get; init; }

        public ImageSource? Icon { get; set; }

    public string SearchText => $"{Name}\n{FileName}\n{ExePath}";
}

public static class InstalledAppsProvider
{
    private const int MaxResults = 600;
    private const int ShallowScanDepth = 3;

    private static readonly object CacheLock = new();
    private static readonly ConcurrentDictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static List<InstalledAppInfo>? _cachedApps;
    private static Dictionary<string, string>? _pathByFileName;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private static DateTime _cachedAtUtc = DateTime.MinValue;

    public static ImageSource? GetOrLoadIcon(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        var clean = exePath.Trim().Trim('"');
        if (IconCache.TryGetValue(clean, out var cached)) return cached;
        if (!File.Exists(clean)) return null;
        return TryExtractIcon(clean);
    }

    public static ImageSource? TryGetIconForRule(string kind, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalizedKind = SplitTargetKind.Normalize(kind);
        if (normalizedKind is SplitTargetKind.App or SplitTargetKind.ProcessPath)
        {
            return GetOrLoadIcon(value);
        }
        if (normalizedKind == SplitTargetKind.Process)
        {
            var path = GetCachedPathForFileName(value);
            return path is not null ? GetOrLoadIcon(path) : null;
        }
        return null;
    }

    public static string? GetCachedPathForFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        lock (CacheLock)
        {
            if (_pathByFileName is null) return null;
            return _pathByFileName.TryGetValue(fileName.Trim(), out var path) ? path : null;
        }
    }

    private static void Remember(List<InstalledAppInfo> apps)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (string.IsNullOrEmpty(app.FileName) || string.IsNullOrEmpty(app.ExePath)) continue;
            if (!map.ContainsKey(app.FileName)) map[app.FileName] = app.ExePath;
        }

        lock (CacheLock)
        {
            _cachedApps = apps;
            _pathByFileName = map;
            _cachedAtUtc = DateTime.UtcNow;
        }
    }

    public static IReadOnlyList<InstalledAppInfo> CachedApps
    {
        get
        {
            lock (CacheLock)
            {
                return _cachedApps is not null && DateTime.UtcNow - _cachedAtUtc < CacheLifetime
                    ? _cachedApps
                    : Array.Empty<InstalledAppInfo>();
            }
        }
    }

    public static void Invalidate()
    {
        lock (CacheLock)
        {
            _cachedApps = null;
            _pathByFileName = null;
            _cachedAtUtc = DateTime.MinValue;
        }
    }

        private static readonly string[] NoisePrefixes =
    {
        "unins", "setup", "install", "update", "vcredist", "vc_redist",
        "crashpad", "crashreport", "werfault", "dxsetup", "dotnetfx",
    };

    public static Task<List<InstalledAppInfo>> LoadAsync(CancellationToken ct = default)
    {
        
        var tcs = new TaskCompletionSource<List<InstalledAppInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(Load(ct)); }
            catch (OperationCanceledException) { tcs.TrySetCanceled(ct); }
            catch (Exception) { tcs.TrySetResult(new List<InstalledAppInfo>()); }
        })
        {
            IsBackground = true,
            Name = "AppPickerScan",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return tcs.Task;
    }

    private static List<InstalledAppInfo> Load(CancellationToken ct)
    {
        var byPath = new Dictionary<string, InstalledAppInfo>(StringComparer.OrdinalIgnoreCase);

        var running = CollectRunningExePaths(ct);

        foreach (var (path, shortcutName) in CollectShortcutTargets(ct))
        {
            AddCandidate(byPath, path, name: shortcutName, running);
        }

        foreach (var path in CollectRegistryAppPaths(ct))
        {
            AddCandidate(byPath, path, name: null, running);
        }

        foreach (var (path, displayName) in CollectRegistryUninstallApps(ct))
        {
            AddCandidate(byPath, path, name: displayName, running);
        }

        foreach (var path in running)
        {
            AddCandidate(byPath, path, name: null, running);
        }

        if (byPath.Count < 20)
        {
            foreach (var path in ShallowScanInstallRoots(ct))
            {
                AddCandidate(byPath, path, name: null, running);
            }
        }

        var list = byPath.Values
            .OrderBy(a => IsWindowsSystemPath(a.ExePath) ? 1 : 0)
            .ThenByDescending(a => a.IsRunning)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxResults)
            .ToList();

        LoadIcons(list, ct);
        Remember(list);
        return list;
    }

    private static readonly string WindowsDirPrefix =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

    private static bool IsWindowsSystemPath(string exePath) =>
        !string.IsNullOrEmpty(exePath)
        && exePath.StartsWith(WindowsDirPrefix, StringComparison.OrdinalIgnoreCase);

    private static void AddCandidate(
        Dictionary<string, InstalledAppInfo> byPath,
        string exePath,
        string? name,
        HashSet<string> running)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        exePath = exePath.Trim().Trim('"');
        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        if (byPath.ContainsKey(exePath)) return;

        var fileName = Path.GetFileName(exePath);
        if (IsNoise(fileName)) return;
        if (!File.Exists(exePath)) return;

        var resolvedName = DescribeExe(exePath, fileName);
        var fallbackStem = Path.GetFileNameWithoutExtension(fileName);
        if (string.Equals(resolvedName, fallbackStem, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(name))
        {
            resolvedName = name.Trim();
        }

        byPath[exePath] = new InstalledAppInfo
        {
            Name = resolvedName,
            ExePath = exePath,
            FileName = fileName,
            IsRunning = running.Contains(exePath),
        };
    }

    private static bool IsNoise(string fileName)
    {
        foreach (var prefix in NoisePrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string DescribeExe(string exePath, string fileName)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            var description = (info.FileDescription ?? "").Trim();
            if (description.Length > 0 && description.Length < 80) return description;

            var product = (info.ProductName ?? "").Trim();
            if (product.Length > 0 && product.Length < 80) return product;
        }
        catch
        {
            
        }

        return Path.GetFileNameWithoutExtension(fileName);
    }

    private static HashSet<string> CollectRunningExePaths(CancellationToken ct)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return paths; }

        foreach (var p in processes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) && !IsSystemPath(path)) paths.Add(path!);
            }
            catch
            {
                
            }
            finally { p.Dispose(); }
        }

        return paths;
    }

    private static IEnumerable<string> CollectRegistryAppPaths(CancellationToken ct)
    {
        const string subKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            RegistryKey? key = null;
            try { key = root.OpenSubKey(subKey); } catch { }
            if (key is null) continue;

            using (key)
            {
                string[] subNames;
                try { subNames = key.GetSubKeyNames(); } catch { continue; }
                foreach (var name in subNames)
                {
                    ct.ThrowIfCancellationRequested();
                    string? exe = null;
                    try
                    {
                        using var appKey = key.OpenSubKey(name);
                        var raw = appKey?.GetValue(null) as string;
                        exe = ExtractExePath(raw);
                    }
                    catch { }
                    if (exe is not null) yield return exe;
                }
            }
        }
    }

    private static IEnumerable<(string Path, string? DisplayName)> CollectRegistryUninstallApps(CancellationToken ct)
    {
        var hives = new (RegistryKey Root, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        };

        foreach (var (root, subKey) in hives)
        {
            RegistryKey? key = null;
            try { key = root.OpenSubKey(subKey); } catch { }
            if (key is null) continue;

            using (key)
            {
                string[] subNames;
                try { subNames = key.GetSubKeyNames(); } catch { continue; }
                foreach (var name in subNames)
                {
                    ct.ThrowIfCancellationRequested();
                    string? exe = null;
                    string? displayName = null;
                    try
                    {
                        using var entry = key.OpenSubKey(name);
                        if (entry is null) continue;
                        displayName = (entry.GetValue("DisplayName") as string)?.Trim();
                        var iconSpec = entry.GetValue("DisplayIcon") as string;
                        exe = ExtractExePath(iconSpec);
                    }
                    catch { }

                    if (exe is not null && !IsSystemPath(exe))
                    {
                        yield return (exe, displayName);
                    }
                }
            }
        }
    }

    private static string? ExtractExePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('"'))
        {
            var endQuote = s.IndexOf('"', 1);
            if (endQuote > 1) s = s[1..endQuote];
        }
        else
        {
            var comma = s.LastIndexOf(',');
            if (comma > 0 && int.TryParse(s[(comma + 1)..].Trim(), out _))
            {
                s = s[..comma];
            }
        }
        s = Environment.ExpandEnvironmentVariables(s.Trim().Trim('"'));
        return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s : null;
    }

    private static IEnumerable<(string TargetPath, string? ShortcutName)> CollectShortcutTargets(CancellationToken ct)
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        };

        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is not null) shell = Activator.CreateInstance(type);
        }
        catch
        {
            shell = null;
        }

        if (shell is null) yield break;

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;

            string[] links;
            try { links = Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories); }
            catch { continue; }

            foreach (var link in links)
            {
                ct.ThrowIfCancellationRequested();
                var target = ResolveShortcut(shell, link);
                if (target is not null)
                {
                    var lnkName = Path.GetFileNameWithoutExtension(link);
                    yield return (target, lnkName);
                }
            }
        }
    }

    private static string? ResolveShortcut(object shell, string lnkPath)
    {
        try
        {
            var shortcut = shell.GetType().InvokeMember(
                "CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { lnkPath });
            if (shortcut is null) return null;

            var target = shortcut.GetType().InvokeMember(
                "TargetPath",
                System.Reflection.BindingFlags.GetProperty,
                binder: null,
                target: shortcut,
                args: null) as string;

            return string.IsNullOrWhiteSpace(target) ? null : target!.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> ShallowScanInstallRoots(CancellationToken ct)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        };

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            foreach (var exe in EnumerateExes(root, ShallowScanDepth, ct)) yield return exe;
        }
    }

    private static IEnumerable<string> EnumerateExes(string dir, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string[] files;
        try { files = Directory.GetFiles(dir, "*.exe"); }
        catch { yield break; }
        foreach (var f in files) yield return f;

        if (depth <= 1) yield break;

        string[] subDirs;
        try { subDirs = Directory.GetDirectories(dir); }
        catch { yield break; }

        foreach (var sub in subDirs)
        {
            var name = Path.GetFileName(sub);
            if (name.Equals("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var f in EnumerateExes(sub, depth - 1, ct)) yield return f;
        }
    }

    private static bool IsSystemPath(string path)
    {
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var sysWow = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        return StartsWith(path, system32) || StartsWith(path, sysWow);

        static bool StartsWith(string p, string root) =>
            !string.IsNullOrEmpty(root)
            && p.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static void LoadIcons(List<InstalledAppInfo> apps, CancellationToken ct)
    {
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount),
            CancellationToken = ct,
        };

        try
        {
            Parallel.ForEach(apps, options, app => app.Icon = TryExtractIcon(app.ExePath));
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            
        }
    }

    private static ImageSource? TryExtractIcon(string exePath)
    {
        if (IconCache.TryGetValue(exePath, out var cached)) return cached;

        System.Drawing.Icon? icon = null;
        try
        {
            icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon is null)
            {
                IconCache[exePath] = null;
                return null;
            }

            var source = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                System.Windows.Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            IconCache[exePath] = source;
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            icon?.Dispose();
        }
    }
}
