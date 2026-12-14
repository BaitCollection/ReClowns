// ReClowns — визначення назви гри для папки кліпу.
// Порядок: Steam → Epic → властивості exe (ProductName / FileDescription) → заголовок вікна → ім'я exe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ReClowns
{
    internal sealed class ForegroundInfo
    {
        public string ExePath;
        public string WindowTitle;
        public string WindowClass;
        public bool IsFullscreen;    // вікно займає весь монітор (так зазвичай виглядають ігри)
        public IntPtr Hwnd;
        public string ScreenDevice;  // \\.\DISPLAYn монітора, на якому вікно
    }

    internal static class GameDetect
    {
        private static readonly object Lock = new object();
        private static List<KeyValuePair<string, string>> _roots; // installRoot -> назва
        private static DateTime _rootsTime = DateTime.MinValue;

        private static readonly HashSet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "reclowns.exe", "searchhost.exe", "searchapp.exe", "startmenuexperiencehost.exe",
            "shellexperiencehost.exe", "applicationframehost.exe", "lockapp.exe", "textinputhost.exe",
            "taskmgr.exe", "systemsettings.exe"
        };

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        public static ForegroundInfo CaptureForeground()
        {
            ForegroundInfo info = new ForegroundInfo();
            try
            {
                IntPtr hwnd = Native.GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return info;
                info.Hwnd = hwnd;
                StringBuilder sb = new StringBuilder(512);
                Native.GetWindowText(hwnd, sb, sb.Capacity);
                info.WindowTitle = sb.ToString();
                StringBuilder cls = new StringBuilder(256);
                Native.GetClassName(hwnd, cls, cls.Capacity);
                info.WindowClass = cls.ToString();
                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                if (pid != 0) info.ExePath = Native.GetProcessPath(pid);
                RECT r;
                if (GetWindowRect(hwnd, out r) && info.WindowClass != "Progman" && info.WindowClass != "WorkerW")
                {
                    System.Windows.Forms.Screen scr = System.Windows.Forms.Screen.FromHandle(hwnd);
                    info.ScreenDevice = scr.DeviceName;
                    System.Drawing.Rectangle b = scr.Bounds;
                    info.IsFullscreen = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
                }
            }
            catch (Exception ex)
            {
                Log.Write("Активне вікно: " + ex.Message);
            }
            return info;
        }

        /// Назва папки для кліпу з урахуванням таблиці «Ігри» (свої назви, «не гра»).
        /// Запам'ятовує exe у settings.GameSeen (щоб він з'явився в таблиці). Викликати з UI-потоку.
        /// Чи вважати програму грою, якщо користувач не вказав сам: є в бібліотеці Steam/Epic
        /// або вікно на весь екран у момент збереження. Решта (браузер, месенджери тощо) — у Desktop, як у NVIDIA.
        public static string ResolveName(ForegroundInfo fg, Settings settings, out bool seenChanged)
        {
            seenChanged = false;
            bool fromLauncher;
            string name = Sanitize(ResolveRaw(fg, out fromLauncher));
            if (string.IsNullOrEmpty(name) || name == "Desktop") return "Desktop";
            if (settings == null || fg == null || string.IsNullOrEmpty(fg.ExePath)) return (fromLauncher || (fg != null && fg.IsFullscreen)) ? name : "Desktop";

            string exe = Path.GetFileName(fg.ExePath).ToLowerInvariant();
            string old;
            if (!settings.GameSeen.TryGetValue(exe, out old) || old != name) { settings.GameSeen[exe] = name; seenChanged = true; }

            string kind;
            bool isGame;
            if (settings.GameKind.TryGetValue(exe, out kind)) isGame = kind == "game";
            else isGame = fromLauncher || fg.IsFullscreen;
            if (!isGame) return "Desktop";

            string custom;
            if (settings.GameNames.TryGetValue(exe, out custom))
            {
                custom = Sanitize(custom);
                if (!string.IsNullOrEmpty(custom)) return custom;
            }
            return name;
        }

        /// Чи активне вікно — гра (без запису в налаштування; можна викликати з будь-якого потоку).
        public static bool LooksLikeGame(ForegroundInfo fg, Settings settings)
        {
            if (fg == null || string.IsNullOrEmpty(fg.ExePath)) return false;
            string exeName = Path.GetFileName(fg.ExePath);
            if (NotGames.Contains(exeName)) return false;
            if (fg.WindowClass == "Progman" || fg.WindowClass == "WorkerW" || fg.WindowClass == "Shell_TrayWnd") return false;
            try
            {
                string kind;
                if (settings != null && settings.GameKind.TryGetValue(exeName.ToLowerInvariant(), out kind)) return kind == "game";
            }
            catch
            {
            }
            if (fg.IsFullscreen) return true;
            try { return !string.IsNullOrEmpty(FromLaunchers(fg.ExePath)); } catch { return false; }
        }

        private static string ResolveRaw(ForegroundInfo fg, out bool fromLauncher)
        {
            fromLauncher = false;
            if (fg == null || string.IsNullOrEmpty(fg.ExePath)) return "Desktop";
            string exeName = Path.GetFileName(fg.ExePath);
            if (NotGames.Contains(exeName)) return "Desktop";
            if (fg.WindowClass == "Progman" || fg.WindowClass == "WorkerW" || fg.WindowClass == "Shell_TrayWnd") return "Desktop";

            string launcherName = FromLaunchers(fg.ExePath);
            if (!string.IsNullOrEmpty(launcherName)) { fromLauncher = true; return launcherName; }

            try
            {
                FileVersionInfo vi = FileVersionInfo.GetVersionInfo(fg.ExePath);
                string product = Clean(vi.ProductName);
                if (IsUseful(product)) return product;
                string desc = Clean(vi.FileDescription);
                if (IsUseful(desc)) return desc;
            }
            catch
            {
            }

            string title = Clean(fg.WindowTitle);
            if (!string.IsNullOrEmpty(title) && title.Length <= 60) return title;
            return Path.GetFileNameWithoutExtension(fg.ExePath);
        }

        private static string Clean(string s)
        {
            if (s == null) return null;
            s = s.Replace("®", "").Replace("™", "").Replace("©", "").Trim();
            return s;
        }

        private static bool IsUseful(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 2) return false;
            string l = s.ToLowerInvariant();
            if (l.Contains("operating system")) return false;
            if (l == "game" || l == "launcher" || l == "application" || l == "unreal engine" || l == "unity" || l == "bootstrapper") return false;
            if (l.StartsWith("unrealgame") || l.Contains("shipping")) return false;
            return true;
        }

        public static string Sanitize(string name)
        {
            if (name == null) return null;
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
            name = Regex.Replace(name, @"\s+", " ").Trim().TrimEnd('.').Trim();
            if (name.Length > 80) name = name.Substring(0, 80).Trim();
            return name;
        }

        // ---------------- лаунчери ----------------

        private static string FromLaunchers(string exePath)
        {
            List<KeyValuePair<string, string>> roots;
            lock (Lock)
            {
                if (_roots == null || (DateTime.Now - _rootsTime).TotalMinutes > 5)
                {
                    _roots = new List<KeyValuePair<string, string>>();
                    try { ScanSteam(_roots); } catch (Exception ex) { Log.Write("Steam: " + ex.Message); }
                    try { ScanEpic(_roots); } catch (Exception ex) { Log.Write("Epic: " + ex.Message); }
                    _rootsTime = DateTime.Now;
                }
                roots = _roots;
            }

            string best = null;
            int bestLen = 0;
            string exe = exePath.Replace('/', '\\');
            foreach (KeyValuePair<string, string> kv in roots)
            {
                string root = kv.Key.TrimEnd('\\') + "\\";
                if (exe.StartsWith(root, StringComparison.OrdinalIgnoreCase) && root.Length > bestLen)
                {
                    best = kv.Value;
                    bestLen = root.Length;
                }
            }
            return best;
        }

        private static void ScanSteam(List<KeyValuePair<string, string>> roots)
        {
            string steam = null;
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                if (k != null) steam = k.GetValue("SteamPath") as string;
            }
            if (string.IsNullOrEmpty(steam))
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                {
                    if (k != null) steam = k.GetValue("InstallPath") as string;
                }
            }
            if (string.IsNullOrEmpty(steam)) return;
            steam = steam.Replace('/', '\\');

            List<string> libraries = new List<string>();
            libraries.Add(steam);
            string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                {
                    string p = m.Groups[1].Value.Replace("\\\\", "\\");
                    bool dup = false;
                    foreach (string l in libraries) if (string.Equals(l.TrimEnd('\\'), p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) dup = true;
                    if (!dup) libraries.Add(p);
                }
            }

            foreach (string lib in libraries)
            {
                string apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (string acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    try
                    {
                        string text = File.ReadAllText(acf);
                        Match n = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"");
                        Match d = Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"");
                        if (!n.Success || !d.Success) continue;
                        string root = Path.Combine(apps, "common", d.Groups[1].Value.Replace("\\\\", "\\"));
                        roots.Add(new KeyValuePair<string, string>(root, n.Groups[1].Value));
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void ScanEpic(List<KeyValuePair<string, string>> roots)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) return;
            foreach (string item in Directory.GetFiles(dir, "*.item"))
            {
                try
                {
                    string text = File.ReadAllText(item);
                    Match n = Regex.Match(text, "\"DisplayName\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                    Match l = Regex.Match(text, "\"InstallLocation\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                    if (!n.Success || !l.Success) continue;
                    roots.Add(new KeyValuePair<string, string>(Regex.Unescape(l.Groups[1].Value), Regex.Unescape(n.Groups[1].Value)));
                }
                catch
                {
                }
            }
        }
    }
}
