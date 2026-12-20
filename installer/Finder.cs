using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BFSetup
{
    /// <summary>Finds Boomerang Fu installs: Steam libraries first (registry + libraryfolders.vdf), then other launchers and a bounded disk scan.</summary>
    internal static class Finder
    {
        public const string AppId = "965680";

        public static bool IsGameFolder(string dir)
        {
            try { return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "Boomerang Fu.exe")) && Directory.Exists(Path.Combine(dir, "Boomerang Fu_Data")); }
            catch { return false; }
        }

        public static List<string> FindAll(Action<string> progress)
        {
            var found = new List<string>();
            Action<string> add = d =>
            {
                if (string.IsNullOrEmpty(d)) return;
                string full;
                try { full = Canon(Path.GetFullPath(d).TrimEnd('\\')); } catch { return; }
                if (IsGameFolder(full) && !found.Contains(full, StringComparer.OrdinalIgnoreCase)) { found.Add(full); progress?.Invoke("Found: " + full); }
            };

            // 1. Steam: every library folder Steam knows about.
            progress?.Invoke("Checking Steam libraries...");
            foreach (var lib in SteamLibraries())
            {
                add(Path.Combine(lib, "steamapps", "common", "Boomerang Fu"));
                try
                {
                    var manifest = Path.Combine(lib, "steamapps", "appmanifest_" + AppId + ".acf");
                    if (File.Exists(manifest))
                    {
                        var m = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"]+)\"");
                        if (m.Success) add(Path.Combine(lib, "steamapps", "common", m.Groups[1].Value));
                    }
                }
                catch { }
            }

            // 2. Well-known spots on every fixed drive (other Steam libraries, Epic, GOG, Xbox, plain folders).
            progress?.Invoke("Checking other common locations...");
            string[] rel =
            {
                @"SteamLibrary\steamapps\common\Boomerang Fu", @"Steam\steamapps\common\Boomerang Fu",
                @"Program Files (x86)\Steam\steamapps\common\Boomerang Fu", @"Program Files\Steam\steamapps\common\Boomerang Fu",
                @"Games\SteamLibrary\steamapps\common\Boomerang Fu", @"Games\Steam\steamapps\common\Boomerang Fu",
                @"Games\Boomerang Fu", @"Program Files\Epic Games\BoomerangFu", @"Program Files\Epic Games\Boomerang Fu",
                @"GOG Games\Boomerang Fu", @"Program Files (x86)\GOG Galaxy\Games\Boomerang Fu", @"XboxGames\Boomerang Fu\Content",
            };
            var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToList();
            foreach (var d in drives) foreach (var r in rel) add(Path.Combine(d, r));

            // 3. Bounded scan for any folder with the game in it (catches odd locations), max ~10 seconds.
            if (found.Count == 0)
            {
                progress?.Invoke("Scanning drives (this can take a few seconds)...");
                var sw = Stopwatch.StartNew();
                foreach (var d in drives)
                {
                    Scan(d, 0, 5, sw, add);
                    if (sw.Elapsed.TotalSeconds > 12) break;
                }
            }
            return found;
        }

        /// <summary>Returns the path with the casing Windows actually stores (the Steam registry value is all lower case).</summary>
        private static string Canon(string path)
        {
            try
            {
                var root = Path.GetPathRoot(path);
                var cur = root.ToUpperInvariant();
                var rest = path.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var seg in rest)
                {
                    var match = Directory.EnumerateFileSystemEntries(cur, seg).FirstOrDefault();
                    cur = match ?? Path.Combine(cur, seg);
                }
                return cur;
            }
            catch { return path; }
        }

        private static readonly HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Windows", "$Recycle.Bin", "System Volume Information", "ProgramData", "AppData", "node_modules", ".git", "Recovery", "PerfLogs", "WindowsApps" };

        private static void Scan(string dir, int depth, int maxDepth, Stopwatch sw, Action<string> add)
        {
            if (depth > maxDepth || sw.Elapsed.TotalSeconds > 12) return;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir); } catch { return; }
            foreach (var s in subs)
            {
                var name = Path.GetFileName(s);
                if (Skip.Contains(name) || (name.Length > 0 && name[0] == '.')) continue;
                if (name.StartsWith("Boomerang Fu", StringComparison.OrdinalIgnoreCase)) add(s);
                Scan(s, depth + 1, maxDepth, sw, add);
            }
        }

        private static IEnumerable<string> SteamLibraries()
        {
            var roots = new List<string>();
            foreach (var p in new[] { Reg(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                                      Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                                      Reg(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath") })
                if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) roots.Add(Path.GetFullPath(p));

            var libs = new List<string>(roots);
            foreach (var root in roots.ToList())
            {
                try
                {
                    var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                    if (!File.Exists(vdf)) continue;
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
                }
                catch { }
            }
            return libs.Where(l => Directory.Exists(l)).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static string Reg(RegistryKey hive, string key, string value)
        {
            try { using (var k = hive.OpenSubKey(key)) return k?.GetValue(value) as string; } catch { return null; }
        }
    }
}
