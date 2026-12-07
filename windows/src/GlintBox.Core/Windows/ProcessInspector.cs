using System.Diagnostics;
using Microsoft.Win32;
using GlintBox.Core.Models;

namespace GlintBox.Core.Windows;

public static class ProcessInspector
{
    private const string CurrentUserPackagesSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string MachineAppxApplicationsSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications";

    private static readonly HashSet<string> TargetClaudeExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude.exe",
        "claude-code.exe",
        "cowork-svc.exe"
    };

    private static readonly HashSet<string> SkippedScanDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache",
        "Code Cache",
        "GPUCache",
        "DawnGraphiteCache",
        "DawnWebGPUCache",
        "IndexedDB",
        "Local Storage",
        "Session Storage",
        "Service Worker",
        "WebStorage",
        "blob_storage",
        ".git"
    };

    public static List<ProcessEntry> GetRunningApplications()
    {
        var list = new Dictionary<string, ProcessEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4) continue;
                string? exePath = null;
                try
                {
                    exePath = proc.MainModule?.FileName;
                }
                catch
                {
                    // Protected/system processes cannot expose MainModule
                }

                var key = exePath ?? proc.ProcessName;
                if (!list.ContainsKey(key))
                {
                    list[key] = new ProcessEntry
                    {
                        Pid = proc.Id,
                        Name = proc.ProcessName + ".exe",
                        ExecutablePath = exePath
                    };
                }
            }
            catch
            {
                // Ignore exited processes
            }
            finally
            {
                proc.Dispose();
            }
        }

        return list.Values
            .OrderBy(p => p.ExecutablePath is null ? 1 : 0)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsWindowsAppsExecutionAliasPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    public static bool IsTargetClaudeExecutableFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        TargetClaudeExecutableNames.Contains(Path.GetFileName(path));

    public static string ResolveCanonicalPath(string filePath)
    {
        try
        {
            var current = Path.GetFullPath(filePath);
            for (var hop = 0; hop < 4; hop++)
            {
                var fi = new FileInfo(current);
                var resolvedFile = fi.ResolveLinkTarget(returnFinalTarget: true);
                if (resolvedFile is not null)
                {
                    current = Path.GetFullPath(resolvedFile.FullName);
                    fi = new FileInfo(current);
                }

                var suffixParts = new Stack<string>();
                suffixParts.Push(fi.Name);
                var dir = fi.Directory;
                string? rebased = null;

                while (dir is not null)
                {
                    try
                    {
                        var target = dir.ResolveLinkTarget(returnFinalTarget: true);
                        if (target is not null)
                        {
                            var rebuilt = target.FullName;
                            while (suffixParts.Count > 0)
                            {
                                rebuilt = Path.Combine(rebuilt, suffixParts.Pop());
                            }
                            rebased = Path.GetFullPath(rebuilt);
                            break;
                        }
                    }
                    catch
                    {
                    }

                    suffixParts.Push(dir.Name);
                    dir = dir.Parent;
                }

                if (rebased is null || string.Equals(rebased, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                current = rebased;
            }

            return current;
        }
        catch
        {
            return filePath;
        }
    }

    public static IEnumerable<string> FindClaudeExecutablesInDirectory(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return Enumerable.Empty<string>();
        }

        var searchDirs = new List<string>
        {
            rootDir,
            Path.Combine(rootDir, "app"),
            Path.Combine(rootDir, "app", "resources")
        };

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(rootDir, "app-*", SearchOption.TopDirectoryOnly))
            {
                searchDirs.Add(subDir);
            }
        }
        catch
        {
        }

        var results = new List<string>();
        var canonicalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in searchDirs)
        {
            if (IsWindowsAppsExecutionAliasPath(dir + Path.DirectorySeparatorChar) || !Directory.Exists(dir))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var exe in files)
            {
                if (!IsTargetClaudeExecutableFile(exe) || IsWindowsAppsExecutionAliasPath(exe))
                {
                    continue;
                }

                var canonical = ResolveCanonicalPath(exe);
                if (canonicalSeen.Add(canonical))
                {
                    results.Add(exe);
                }
            }
        }

        return results;
    }

    public static IEnumerable<string> FindClaudeCliExecutablesRecursive(string rootDir, int maxDepth = 5)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return Enumerable.Empty<string>();
        }

        var results = new List<string>();
        var canonicalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            if (IsWindowsAppsExecutionAliasPath(dir + Path.DirectorySeparatorChar))
            {
                continue;
            }

            try
            {
                foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    if (!IsTargetClaudeExecutableFile(exe) || IsWindowsAppsExecutionAliasPath(exe))
                    {
                        continue;
                    }

                    var canonical = ResolveCanonicalPath(exe);
                    if (canonicalSeen.Add(canonical))
                    {
                        results.Add(exe);
                    }
                }
            }
            catch
            {
            }

            if (depth >= maxDepth) continue;

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(dir))
                {
                    var subName = Path.GetFileName(subDir);
                    if (string.IsNullOrWhiteSpace(subName) || SkippedScanDirectoryNames.Contains(subName))
                    {
                        continue;
                    }
                    queue.Enqueue((subDir, depth + 1));
                }
            }
            catch
            {
            }
        }

        return results;
    }

    public static List<string> DetectInstalledClaudeAppPaths()
    {
        var found = new List<string>();
        var canonicalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        // 1. MSIX / Store Claude Desktop + Cowork service (Registry + ProgramFiles\WindowsApps + all fixed drives WindowsApps)
        DetectFromRegistryPackages(found, canonicalSeen, RegistryHive.CurrentUser, CurrentUserPackagesSubKey, "PackageRootFolder");
        DetectFromRegistryPackages(found, canonicalSeen, RegistryHive.LocalMachine, MachineAppxApplicationsSubKey, "Path");

        var windowsAppsDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            windowsAppsDirs.Add(Path.Combine(programFiles, "WindowsApps"));
        }
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    windowsAppsDirs.Add(Path.Combine(drive.RootDirectory.FullName, "WindowsApps"));
                }
            }
        }
        catch
        {
        }

        foreach (var waDir in windowsAppsDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(waDir)) continue;
            try
            {
                foreach (var pkgDir in Directory.EnumerateDirectories(waDir, "Claude_*", SearchOption.TopDirectoryOnly))
                {
                    AddCandidatesFromDirectory(found, canonicalSeen, pkgDir);
                }
            }
            catch
            {
            }
        }

        // 2. Claude Desktop built-in downloaded Claude Code CLI binaries
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(localAppData, "Claude-Data"), maxDepth: 5);
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(appData, "Claude", "claude-code"), maxDepth: 4);
        var packagesDir = Path.Combine(localAppData, "Packages");
        if (Directory.Exists(packagesDir))
        {
            try
            {
                foreach (var pkgDir in Directory.EnumerateDirectories(packagesDir, "Claude_*", SearchOption.TopDirectoryOnly))
                {
                    AddRecursiveCandidates(found, canonicalSeen, Path.Combine(pkgDir, "LocalCache", "Roaming", "Claude", "claude-code"), maxDepth: 4);
                }
            }
            catch
            {
            }
        }

        // 3. Official native Claude Code CLI installer & classic desktop directories
        AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(userProfile, ".local", "bin"));
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(userProfile, ".local", "share", "claude"), maxDepth: 4);
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(userProfile, ".claude"), maxDepth: 3);
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(localAppData, "ClaudeCode"), maxDepth: 3);
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(localAppData, "Programs", "claude-code"), maxDepth: 3);

        AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(localAppData, "AnthropicClaude"));
        AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(localAppData, "Programs", "claude"));
        AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(programFiles, "Claude"));
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(programFilesX86, "Claude"));
        }

        // 4. Package managers (WinGet / Scoop / Chocolatey) & PATH
        var wingetPackagesDir = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetPackagesDir))
        {
            try
            {
                foreach (var pkg in Directory.EnumerateDirectories(wingetPackagesDir, "Anthropic.Claude*", SearchOption.TopDirectoryOnly))
                {
                    AddRecursiveCandidates(found, canonicalSeen, pkg, maxDepth: 4);
                }
            }
            catch
            {
            }
        }
        AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(localAppData, "Microsoft", "WinGet", "Links"));
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(userProfile, "scoop", "apps", "claude-code"), maxDepth: 4);
        AddRecursiveCandidates(found, canonicalSeen, Path.Combine(userProfile, "scoop", "apps", "claude"), maxDepth: 4);
        AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(userProfile, "scoop", "shims"));
        if (!string.IsNullOrWhiteSpace(commonAppData))
        {
            AddCandidatesFromDirectory(found, canonicalSeen, Path.Combine(commonAppData, "chocolatey", "bin"));
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var trimmed = rawDir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed) || IsWindowsAppsExecutionAliasPath(trimmed + Path.DirectorySeparatorChar))
                {
                    continue;
                }
                AddCandidatePath(found, canonicalSeen, Path.Combine(trimmed, "claude.exe"));
                AddCandidatePath(found, canonicalSeen, Path.Combine(trimmed, "claude-code.exe"));
            }
        }

        // 5. IDE extensions (VS Code, VS Code Insiders, Cursor, Windsurf, Antigravity, Trae)
        string[] ideExtRoots =
        {
            Path.Combine(userProfile, ".vscode", "extensions"),
            Path.Combine(userProfile, ".vscode-insiders", "extensions"),
            Path.Combine(userProfile, ".cursor", "extensions"),
            Path.Combine(userProfile, ".windsurf", "extensions"),
            Path.Combine(userProfile, ".antigravity", "extensions"),
            Path.Combine(userProfile, ".trae", "extensions")
        };
        foreach (var extRoot in ideExtRoots)
        {
            if (!Directory.Exists(extRoot)) continue;
            try
            {
                foreach (var extDir in Directory.EnumerateDirectories(extRoot))
                {
                    var name = Path.GetFileName(extDir);
                    if (name.Contains("anthropic.claude-code", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("claude-code", StringComparison.OrdinalIgnoreCase))
                    {
                        AddRecursiveCandidates(found, canonicalSeen, extDir, maxDepth: 4);
                    }
                }
            }
            catch
            {
            }
        }

        // 6. Running Claude processes
        foreach (var procName in new[] { "claude", "claude-code", "cowork-svc" })
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    AddCandidatePath(found, canonicalSeen, proc.MainModule?.FileName);
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        return found;
    }

    private static void DetectFromRegistryPackages(
        List<string> found,
        HashSet<string> canonicalSeen,
        RegistryHive hive,
        string subKeyPath,
        string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var rootKey = baseKey.OpenSubKey(subKeyPath);
            if (rootKey is null) return;

            foreach (var name in rootKey.GetSubKeyNames())
            {
                if (!name.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var pkgKey = rootKey.OpenSubKey(name);
                    var rawVal = pkgKey?.GetValue(valueName) as string;
                    if (string.IsNullOrWhiteSpace(rawVal)) continue;

                    var rootDir = rawVal.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(rawVal)
                        : rawVal;
                    AddCandidatesFromDirectory(found, canonicalSeen, rootDir);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static void AddCandidatesFromDirectory(List<string> found, HashSet<string> canonicalSeen, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        foreach (var exe in FindClaudeExecutablesInDirectory(dir))
        {
            AddCandidatePath(found, canonicalSeen, exe);
        }
    }

    private static void AddRecursiveCandidates(List<string> found, HashSet<string> canonicalSeen, string? dir, int maxDepth)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        foreach (var exe in FindClaudeCliExecutablesRecursive(dir, maxDepth))
        {
            AddCandidatePath(found, canonicalSeen, exe);
        }
    }

    private static void AddCandidatePath(List<string> found, HashSet<string> canonicalSeen, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsWindowsAppsExecutionAliasPath(path)) return;
        if (!File.Exists(path)) return;

        var canonical = ResolveCanonicalPath(path);
        if (canonicalSeen.Add(canonical))
        {
            found.Add(path);
        }
    }
}
