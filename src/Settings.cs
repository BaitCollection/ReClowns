// ReClowns — налаштування (settings.ini) і лог.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ReClowns
{
    internal sealed class Settings
    {
        public bool Enabled = true;
        public int BufferSeconds = 30;
        public int Fps = 60;
        public int BitrateMbps = 15;
        public string Codec = "h264";        // h264 | hevc | av1
        public string EncoderPreset = "balanced";   // fast | balanced | quality
        public string Encoder = "auto";
        public string CaptureApi = "dda";
        public string Engine = "obs";          // obs — запис через OBS Studio; ffmpeg — вбудований рушій     // службове, не зберігається: wgc | dda (вибирає Recorder)      // auto | nvenc | amf | qsv
        public int Monitor = 0;
        public List<string> Audio = new List<string>(new string[] { "out:default", "in:default" });
        public string ClipsFolder = "";
        public string BufferFolder = "";
        public Dictionary<string, string> Hotkeys = new Dictionary<string, string>();
        public Dictionary<string, bool> HotkeyPass = new Dictionary<string, bool>();
        public Dictionary<string, string> GameNames = new Dictionary<string, string>();   // exe → своя назва папки
        public Dictionary<string, string> GameSeen = new Dictionary<string, string>();    // exe → назва, яку визначила програма
        public Dictionary<string, string> GameKind = new Dictionary<string, string>();    // exe → "game" / "app" (не вказано — авто)
        public string AccentColor = "#A7ED76";
        public int OverlayDim = 40;          // % затемнення гри позаду оверлею
        public int OverlayBlurPct = 40;      // % розмиття гри позаду оверлею (0 — без розмиття)
        public string PanelColor = "#0A0A0C"; // колір вікон оверлею
        public int PanelOpacity = 85;       // % непрозорості вікон (100 — суцільні)
        public int PanelDim = 60;            // % додаткового затемнення гри під вікнами
        public bool OverlayHideFromCapture = false;
        public bool OverlayOnRecordMonitor = false;
        public bool OverlayNotFullscreen = false;     // Windows (і Wallpaper Engine) не вважають оверлей повноекранною програмою   // відкривати оверлей на моніторі, який записується
        public bool ToastHideFromCapture = true;
        public string AudioOutput = "separate";        // separate | mixed | both — як писати звук у файл
        public int DockTransparency = 0;               // % прозорості кнопок унизу оверлею
        public bool DockMonochrome = false;            // кнопки внизу одним кольором (Tint)
        public string DockTint = "#2A2D35";        // сповіщення «Кліп збережено» не потрапляє в запис/демонстрацію
        public Dictionary<string, int> TrackVolume = new Dictionary<string, int>();   // специфікація доріжки → гучність у %   // true — оверлей не видно в записі й демонстрації екрана
        public bool Sound = false;
        public int SegmentSeconds = 1;
        public int AudioBitrateK = 192;
        public string Storage = "ram";       // ram | disk
        public int Resolution = 0;           // 0 = як монітор, або 1080 / 1440 / 2160

        public static string AppDataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ReClowns"); }
        }

        public static string LocalDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReClowns"); }
        }

        public static string FilePath
        {
            get { return Path.Combine(AppDataDir, "settings.ini"); }
        }

        public string EffectiveClipsFolder
        {
            get
            {
                if (!string.IsNullOrEmpty(ClipsFolder)) return ClipsFolder;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ReClowns");
            }
        }

        public string EffectiveBufferFolder
        {
            get
            {
                if (!string.IsNullOrEmpty(BufferFolder)) return BufferFolder;
                return Path.Combine(LocalDir, "buffer");
            }
        }

        /// Гучність доріжки в % (100 — без змін).
        /// Гучність доріжки в OBS-рушії: позиція повзунка мікшера OBS, 0–100 (як у самому OBS).
        public Dictionary<string, int> ObsVolume = new Dictionary<string, int>();
        public bool HideObsTray = false;     // прибрати іконку OBS з трею

        public int GetObsVolume(string spec)
        {
            int v;
            return ObsVolume.TryGetValue(spec, out v) ? v : 100;
        }

        public int GetVolume(string spec)
        {
            int v;
            return TrackVolume.TryGetValue(spec, out v) ? v : 100;
        }

        public string GetHotkey(string action)
        {
            string v;
            if (Hotkeys.TryGetValue(action, out v)) return v ?? "";
            return HotkeyActions.Default(action);
        }

        public void SetHotkey(string action, string value)
        {
            Hotkeys[action] = value ?? "";
        }

        public bool GetHotkeyPass(string action)
        {
            bool v;
            return HotkeyPass.TryGetValue(action, out v) && v;
        }

        public void SetHotkeyPass(string action, bool value)
        {
            HotkeyPass[action] = value;
        }

        public System.Drawing.Color Accent
        {
            get { return ParseColor(AccentColor, System.Drawing.Color.FromArgb(232, 36, 48)); }
        }

        public System.Drawing.Color Panel
        {
            get { return ParseColor(PanelColor, System.Drawing.Color.FromArgb(24, 26, 32)); }
        }

        /// "#RRGGBB", "RRGGBB", "#RGB" → колір. Некоректне значення → def.
        public static System.Drawing.Color ParseColor(string text, System.Drawing.Color def)
        {
            System.Drawing.Color c;
            return TryParseHex(text, out c) ? c : def;
        }

        public static bool TryParseHex(string text, out System.Drawing.Color color)
        {
            color = System.Drawing.Color.Empty;
            if (string.IsNullOrEmpty(text)) return false;
            string h = text.Trim().TrimStart('#');
            if (h.Length == 3) h = new string(new char[] { h[0], h[0], h[1], h[1], h[2], h[2] });
            if (h.Length != 6) return false;
            int v;
            if (!int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)) return false;
            color = System.Drawing.Color.FromArgb((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF);
            return true;
        }

        public static string ToHex(System.Drawing.Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        /// Приблизний розмір буфера в байтах.
        public long EstimatedBufferBytes
        {
            get { return (long)BufferSeconds * (BitrateMbps * 1000000L + Audio.Count * AudioBitrateK * 1000L) / 8; }
        }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) { s.Save(); return s; }
                foreach (string raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#") || line.StartsWith("[")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "enabled": s.Enabled = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "bufferseconds": s.BufferSeconds = Clamp(ParseInt(v, s.BufferSeconds), 15, 1200); break;
                        case "fps": s.Fps = Clamp(ParseInt(v, s.Fps), 10, 240); break;
                        case "bitratembps": s.BitrateMbps = Clamp(ParseInt(v, s.BitrateMbps), 5, 50); break;
                        case "codec":
                            string cv = v.ToLowerInvariant();
                            s.Codec = (cv == "hevc" || cv == "av1") ? cv : "h264";
                            break;
                        case "encoderpreset":
                            string pv = v.ToLowerInvariant();
                            s.EncoderPreset = (pv == "fast" || pv == "quality") ? pv : "balanced";
                            break;
                        case "encoder":
                            string e = v.ToLowerInvariant();
                            s.Encoder = (e == "nvenc" || e == "amf" || e == "qsv") ? e : "auto";
                            break;
                        case "monitor": s.Monitor = Math.Max(0, ParseInt(v, 0)); break;
                        case "audio":
                            s.Audio = new List<string>();
                            foreach (string part in v.Split('|'))
                            {
                                string p = part.Trim();
                                if (p.Length > 0 && !s.Audio.Contains(p)) s.Audio.Add(p);
                            }
                            break;
                        case "clipsfolder": s.ClipsFolder = v; break;
                        case "bufferfolder": s.BufferFolder = v; break;
                        case "savehotkey": s.Hotkeys[HotkeyActions.Save] = v; break;   // старий формат
                        case "accentcolor": s.AccentColor = v; break;
                        case "overlaydim": s.OverlayDim = Clamp(ParseInt(v, 60), 0, 95); break;
                        case "overlayblur": s.OverlayBlurPct = (v == "0" || v.ToLowerInvariant() == "false") ? 0 : 50; break;   // старий формат
                        case "overlayblurpct": s.OverlayBlurPct = Clamp(ParseInt(v, 50), 0, 100); break;
                        case "panelcolor": s.PanelColor = v; break;
                        case "panelopacity": s.PanelOpacity = Clamp(ParseInt(v, 100), 0, 100); break;
                        case "paneldim": s.PanelDim = Clamp(ParseInt(v, 30), 0, 95); break;
                        case "hideobstray": s.HideObsTray = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "engine": s.Engine = v.ToLowerInvariant() == "ffmpeg" ? "ffmpeg" : "obs"; break;
                        case "audiooutput": { string ao = v.ToLowerInvariant(); s.AudioOutput = (ao == "mixed" || ao == "both") ? ao : "separate"; break; }
                        case "docktransparency": s.DockTransparency = Clamp(ParseInt(v, 0), 0, 90); break;
                        case "dockmonochrome": s.DockMonochrome = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "docktint": s.DockTint = v; break;
                        case "toasthidefromcapture": s.ToastHideFromCapture = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "overlaynotfullscreen": s.OverlayNotFullscreen = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "overlayonrecordmonitor": s.OverlayOnRecordMonitor = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "overlayhidefromcapture": s.OverlayHideFromCapture = v == "1" || v.ToLowerInvariant() == "true"; break;
                        default:
                            if (k.StartsWith("obsvolume_")) { int vol; if (int.TryParse(v, out vol)) s.ObsVolume[raw.Trim().Substring(10, raw.Trim().IndexOf('=') - 10)] = Clamp(vol, 0, 100); }
                            else if (k.StartsWith("volume_")) { int vol; if (int.TryParse(v, out vol)) s.TrackVolume[raw.Trim().Substring(7, raw.Trim().IndexOf('=') - 7)] = Clamp(vol, 0, 200); }
                            else if (k.StartsWith("gamename_")) { if (v.Length > 0) s.GameNames[k.Substring(9)] = v; }
                            else if (k.StartsWith("gameseen_")) { if (v.Length > 0) s.GameSeen[k.Substring(9)] = v; }
                            else if (k.StartsWith("notgame_")) { if (v == "1") s.GameKind[k.Substring(8)] = "app"; }   // старий формат
                            else if (k.StartsWith("gamekind_")) { if (v == "game" || v == "app") s.GameKind[k.Substring(9)] = v; }
                            else if (k.StartsWith("hotkey_")) s.Hotkeys[k.Substring(7)] = v;
                            else if (k.StartsWith("hotkeypass_")) s.HotkeyPass[k.Substring(11)] = v == "1";
                            break;
                        case "sound": s.Sound = v == "1" || v.ToLowerInvariant() == "true"; break;
                        case "segmentseconds": s.SegmentSeconds = Clamp(ParseInt(v, 1), 1, 4); break;
                        case "audiobitratek": s.AudioBitrateK = Clamp(ParseInt(v, 192), 64, 320); break;
                        case "storage": s.Storage = v.ToLowerInvariant() == "disk" ? "disk" : "ram"; break;
                        case "resolution":
                            int r = ParseInt(v, 0);
                            s.Resolution = (r == 720 || r == 1080 || r == 1440 || r == 2160) ? r : 0;
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Не вдалося прочитати settings.ini: " + ex.Message);
            }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("; ReClowns settings");
                sb.AppendLine("Enabled=" + (Enabled ? "1" : "0"));
                sb.AppendLine("BufferSeconds=" + BufferSeconds);
                sb.AppendLine("Fps=" + Fps);
                sb.AppendLine("BitrateMbps=" + BitrateMbps);
                sb.AppendLine("Codec=" + Codec);
                sb.AppendLine("EncoderPreset=" + EncoderPreset);
                sb.AppendLine("Encoder=" + Encoder);
                sb.AppendLine("Monitor=" + Monitor);
                sb.AppendLine("Audio=" + string.Join("|", Audio.ToArray()));
                sb.AppendLine("ClipsFolder=" + ClipsFolder);
                sb.AppendLine("BufferFolder=" + BufferFolder);
                foreach (string action in HotkeyActions.All)
                {
                    sb.AppendLine("Hotkey_" + action + "=" + GetHotkey(action));
                    sb.AppendLine("HotkeyPass_" + action + "=" + (GetHotkeyPass(action) ? "1" : "0"));
                }
                foreach (KeyValuePair<string, string> kv in GameSeen) sb.AppendLine("GameSeen_" + kv.Key + "=" + kv.Value);
                foreach (KeyValuePair<string, string> kv in GameNames) sb.AppendLine("GameName_" + kv.Key + "=" + kv.Value);
                foreach (KeyValuePair<string, string> kv in GameKind) sb.AppendLine("GameKind_" + kv.Key + "=" + kv.Value);
                sb.AppendLine("AccentColor=" + AccentColor);
                sb.AppendLine("OverlayDim=" + OverlayDim);
                sb.AppendLine("OverlayBlurPct=" + OverlayBlurPct);
                sb.AppendLine("PanelColor=" + PanelColor);
                sb.AppendLine("PanelOpacity=" + PanelOpacity);
                sb.AppendLine("PanelDim=" + PanelDim);
                sb.AppendLine("OverlayHideFromCapture=" + (OverlayHideFromCapture ? "1" : "0"));
                sb.AppendLine("OverlayOnRecordMonitor=" + (OverlayOnRecordMonitor ? "1" : "0"));
                sb.AppendLine("OverlayNotFullscreen=" + (OverlayNotFullscreen ? "1" : "0"));
                sb.AppendLine("ToastHideFromCapture=" + (ToastHideFromCapture ? "1" : "0"));
                sb.AppendLine("AudioOutput=" + AudioOutput);
                sb.AppendLine("Engine=" + Engine);
                sb.AppendLine("DockTransparency=" + DockTransparency);
                sb.AppendLine("DockMonochrome=" + (DockMonochrome ? "1" : "0"));
                sb.AppendLine("DockTint=" + DockTint);
                foreach (KeyValuePair<string, int> kv in TrackVolume) sb.AppendLine("Volume_" + kv.Key + "=" + kv.Value);
                foreach (KeyValuePair<string, int> kv in ObsVolume) sb.AppendLine("ObsVolume_" + kv.Key + "=" + kv.Value);
                sb.AppendLine("HideObsTray=" + (HideObsTray ? "1" : "0"));
                sb.AppendLine("Sound=" + (Sound ? "1" : "0"));
                sb.AppendLine("SegmentSeconds=" + SegmentSeconds);
                sb.AppendLine("AudioBitrateK=" + AudioBitrateK);
                sb.AppendLine("Storage=" + Storage);
                sb.AppendLine("Resolution=" + Resolution);
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Write("Не вдалося записати settings.ini: " + ex.Message);
            }
        }

        public Settings Clone()
        {
            Settings c = (Settings)MemberwiseClone();
            c.Audio = new List<string>(Audio);
            c.Hotkeys = new Dictionary<string, string>(Hotkeys);
            c.HotkeyPass = new Dictionary<string, bool>(HotkeyPass);
            c.GameNames = new Dictionary<string, string>(GameNames);
            c.GameSeen = new Dictionary<string, string>(GameSeen);
            c.GameKind = new Dictionary<string, string>(GameKind);
            c.TrackVolume = new Dictionary<string, int>(TrackVolume);
            c.ObsVolume = new Dictionary<string, int>(ObsVolume);
            return c;
        }

        private static int ParseInt(string v, int def)
        {
            int r;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : def;
        }

        private static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }

    internal static class Log
    {
        private static readonly object Lock = new object();

        public static string FilePath
        {
            get { return Path.Combine(Settings.LocalDir, "reclowns.log"); }
        }

        public static void Write(string message)
        {
            try
            {
                lock (Lock)
                {
                    Directory.CreateDirectory(Settings.LocalDir);
                    FileInfo fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    {
                        string old = FilePath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(FilePath, old);
                    }
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch
            {
            }
        }
    }
}
