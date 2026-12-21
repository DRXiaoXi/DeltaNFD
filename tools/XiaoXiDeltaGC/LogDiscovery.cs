using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace XiaoXiDeltaGC
{
    internal static class LogDiscovery
    {
        private static readonly string RelativeLogsSuffix = Path.Combine("DeltaForce", "Saved", "Logs");

        public static List<string> AutoDetectLogDirs()
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<string> tryAddLogDir = (candidate) =>
            {
                if (string.IsNullOrWhiteSpace(candidate)) return;
                try
                {
                    string full = Path.GetFullPath(candidate.Trim().Trim('"'));
                    if (Directory.Exists(full) && seen.Add(full))
                    {
                        bool hasDfLog = File.Exists(Path.Combine(full, "DeltaForce.log"))
                            || Directory.GetFiles(full, "DeltaForce*.log").Length > 0;
                        if (hasDfLog) found.Add(full);
                    }
                }
                catch { }
            };

            Action<string> tryAddRootDir = (dir) =>
            {
                if (string.IsNullOrWhiteSpace(dir)) return;
                try
                {
                    string clean = dir.Trim().Trim('"');
                    if (File.Exists(clean)) clean = Path.GetDirectoryName(clean);
                    if (string.IsNullOrEmpty(clean) || !Directory.Exists(clean)) return;

                    tryAddLogDir(clean);
                    tryAddLogDir(Path.Combine(clean, RelativeLogsSuffix));
                    tryAddLogDir(Path.Combine(clean, "Game", RelativeLogsSuffix));
                    tryAddLogDir(Path.Combine(clean, "Saved", "Logs"));
                    tryAddLogDir(Path.Combine(clean, "Logs"));

                    string parent = Path.GetDirectoryName(clean);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    {
                        tryAddLogDir(Path.Combine(parent, RelativeLogsSuffix));
                        tryAddLogDir(Path.Combine(parent, "Game", RelativeLogsSuffix));
                    }
                }
                catch { }
            };

            // 1. Running game process (only queries MainModule path; zero memory access)
            try
            {
                foreach (var proc in Process.GetProcessesByName("DeltaForceClient-Win64-Shipping"))
                {
                    try
                    {
                        string exe = proc.MainModule != null ? proc.MainModule.FileName : null;
                        if (!string.IsNullOrEmpty(exe))
                        {
                            string dir = Path.GetDirectoryName(exe);
                            for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
                            {
                                tryAddRootDir(dir);
                                dir = Path.GetDirectoryName(dir);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            // 2. Uninstall registry entries (WeGame, Official Launcher, Steam App 2507950)
            var regRoots = new[]
            {
                Tuple.Create(RegistryHive.LocalMachine, RegistryView.Registry64),
                Tuple.Create(RegistryHive.LocalMachine, RegistryView.Registry32),
                Tuple.Create(RegistryHive.CurrentUser, RegistryView.Default)
            };
            const string uninstallSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

            foreach (var r in regRoots)
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(r.Item1, r.Item2))
                    using (var uninst = baseKey.OpenSubKey(uninstallSubKey))
                    {
                        if (uninst == null) continue;
                        foreach (string subName in uninst.GetSubKeyNames())
                        {
                            try
                            {
                                using (var sk = uninst.OpenSubKey(subName))
                                {
                                    if (sk == null) continue;
                                    string dn = Convert.ToString(sk.GetValue("DisplayName") ?? "");
                                    bool match = subName.Equals("Steam App 2507950", StringComparison.OrdinalIgnoreCase)
                                        || subName.IndexOf("delta_force", StringComparison.OrdinalIgnoreCase) >= 0
                                        || subName.IndexOf("三角洲", StringComparison.OrdinalIgnoreCase) >= 0
                                        || dn.IndexOf("Delta Force", StringComparison.OrdinalIgnoreCase) >= 0
                                        || dn.IndexOf("三角洲行动", StringComparison.OrdinalIgnoreCase) >= 0;
                                    if (!match) continue;

                                    tryAddRootDir(Convert.ToString(sk.GetValue("InstallLocation") ?? ""));
                                    tryAddRootDir(ExtractPathFromCommand(Convert.ToString(sk.GetValue("UninstallString") ?? "")));
                                    tryAddRootDir(ExtractPathFromCommand(Convert.ToString(sk.GetValue("DisplayIcon") ?? "")));
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            // 3. Steam libraryfolders.vdf
            foreach (string steamRoot in GetSteamRoots())
            {
                tryAddRootDir(Path.Combine(steamRoot, "steamapps", "common", "Delta Force"));
                string vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    try
                    {
                        string text = File.ReadAllText(vdf, Encoding.UTF8);
                        foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                        {
                            string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                            tryAddRootDir(Path.Combine(lib, "steamapps", "common", "Delta Force"));
                        }
                    }
                    catch { }
                }
            }

            // 4. LocalAppData fallback
            try
            {
                string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(lad))
                {
                    tryAddLogDir(Path.Combine(lad, RelativeLogsSuffix));
                }
            }
            catch { }

            // 5. Common fixed drive paths
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    string root = drive.RootDirectory.FullName;

                    string[] wegameBases =
                    {
                        Path.Combine(root, "WeGameApps", "rail_apps"),
                        Path.Combine(root, "Program Files", "WeGameApps", "rail_apps"),
                        Path.Combine(root, "Program Files (x86)", "WeGameApps", "rail_apps"),
                        Path.Combine(root, "Games", "WeGameApps", "rail_apps")
                    };
                    foreach (string wb in wegameBases)
                    {
                        if (!Directory.Exists(wb)) continue;
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(wb, "DeltaForce*"))
                            {
                                tryAddRootDir(sub);
                            }
                        }
                        catch { }
                    }

                    string[] directDirs =
                    {
                        Path.Combine(root, "Delta Force"),
                        Path.Combine(root, "DeltaForce"),
                        Path.Combine(root, "Games", "Delta Force"),
                        Path.Combine(root, "Games", "DeltaForce"),
                        Path.Combine(root, "Program Files", "Delta Force"),
                        Path.Combine(root, "Program Files (x86)", "Delta Force"),
                        Path.Combine(root, "SteamLibrary", "steamapps", "common", "Delta Force"),
                        Path.Combine(root, "Steam", "steamapps", "common", "Delta Force"),
                        Path.Combine(root, "Program Files (x86)", "Steam", "steamapps", "common", "Delta Force")
                    };
                    foreach (string dd in directDirs)
                    {
                        tryAddRootDir(dd);
                    }
                }
                catch { }
            }

            return found;
        }

        public static List<string> ListLogFilesInDir(string dirPath)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return result;

            // Check if user dropped game root rather than Saved\Logs directly
            string logsDir = ResolveLogsDirectory(dirPath) ?? dirPath;
            try
            {
                var files = Directory.GetFiles(logsDir, "*.log", SearchOption.TopDirectoryOnly)
                    .Where(f =>
                    {
                        string name = Path.GetFileName(f);
                        if (string.IsNullOrEmpty(name)) return false;
                        if (name.IndexOf("cef", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                        if (name.IndexOf("ngx", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                        return true;
                    })
                    .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
                    .ToList();
                result.AddRange(files);
            }
            catch { }
            return result;
        }

        public static string ResolveLogsDirectory(string inputDir)
        {
            if (string.IsNullOrWhiteSpace(inputDir) || !Directory.Exists(inputDir)) return null;
            string[] candidates =
            {
                inputDir,
                Path.Combine(inputDir, RelativeLogsSuffix),
                Path.Combine(inputDir, "Game", RelativeLogsSuffix),
                Path.Combine(inputDir, "Saved", "Logs"),
                Path.Combine(inputDir, "Logs")
            };
            foreach (string c in candidates)
            {
                try
                {
                    if (Directory.Exists(c) && Directory.GetFiles(c, "*.log").Any(f => Path.GetFileName(f).IndexOf("cef", StringComparison.OrdinalIgnoreCase) < 0))
                        return Path.GetFullPath(c);
                }
                catch { }
            }
            return null;
        }

        public static string FindLiveLogFile(string selectedPath)
        {
            if (string.IsNullOrWhiteSpace(selectedPath)) return null;
            if (File.Exists(selectedPath) && selectedPath.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            {
                string dir = Path.GetDirectoryName(selectedPath);
                string mainLog = dir != null ? Path.Combine(dir, "DeltaForce.log") : null;
                if (mainLog != null && File.Exists(mainLog)) return mainLog;
                return selectedPath;
            }
            if (Directory.Exists(selectedPath))
            {
                string resolved = ResolveLogsDirectory(selectedPath) ?? selectedPath;
                string mainLog = Path.Combine(resolved, "DeltaForce.log");
                if (File.Exists(mainLog)) return mainLog;
                var logs = ListLogFilesInDir(resolved);
                if (logs.Count > 0) return logs[0];
            }
            return null;
        }

        public static bool IsGameRunning()
        {
            try
            {
                return Process.GetProcessesByName("DeltaForceClient-Win64-Shipping").Length > 0;
            }
            catch { return false; }
        }

        private static List<string> GetSteamRoots()
        {
            var roots = new List<string>();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string p = Convert.ToString(k != null ? k.GetValue("SteamPath") : null);
                    if (!string.IsNullOrEmpty(p)) roots.Add(p.Replace('/', '\\'));
                }
            }
            catch { }
            try
            {
                using (var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32).OpenSubKey(@"SOFTWARE\Valve\Steam"))
                {
                    string p = Convert.ToString(k != null ? k.GetValue("InstallPath") : null);
                    if (!string.IsNullOrEmpty(p) && !roots.Contains(p, StringComparer.OrdinalIgnoreCase)) roots.Add(p);
                }
            }
            catch { }
            return roots;
        }

        private static string ExtractPathFromCommand(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                if (end > 1) s = s.Substring(1, end - 1);
            }
            else
            {
                int comma = s.IndexOf(',');
                if (comma > 0) s = s.Substring(0, comma);
                int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0) s = s.Substring(0, exeIdx + 4);
            }
            return s.Trim();
        }
    }
}
