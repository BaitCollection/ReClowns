// ReClowns — запис екрана в кільцевий буфер і збереження кліпів.
//
// Як це працює:
//  * ffmpeg захоплює монітор (ddagrab, кадр не виходить з відеокарти), за потреби масштабує його
//    на відеокарті (scale_d3d11) і кодує апаратно (NVENC / AMF / QuickSync).
//    Звук приходить з ReClowns через named pipes — кожен пристрій окремою доріжкою.
//  * ffmpeg віддає один безперервний потік MPEG-TS у stdout. ReClowns ріже його на шматки
//    по ключових кадрах (≈1 с) і тримає в ОЗУ або на диску. Старі шматки викидаються.
//  * Кліп = останні шматки, перепаковані в MP4 без перекодування (миттєво).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ReClowns
{
    internal sealed class ClipSavedEventArgs : EventArgs
    {
        public string Path;
        public string Game;
        public double Seconds;
        public string Error;
    }

    internal sealed class Recorder
    {
        public event EventHandler<ClipSavedEventArgs> ClipSaved;
        public event EventHandler StatusChanged;

        private readonly object _lock = new object();
        private readonly object _saveLock = new object();
        private Settings _settings;
        private Process _ffmpeg;
        private List<AudioTrack> _tracks = new List<AudioTrack>();
        private IChunkStore _store;
        private IStreamChunker _chunker;

        /// Як записувати звук у файл кліпу: separate — окремі доріжки, mixed — одна змішана, both — змішана + окремі.
        public volatile string AudioOutputMode = "separate";
        private Thread _reader;
        private string _sessionDir;
        private volatile bool _running;
        private volatile bool _stopping;
        private Thread _supervisor;
        private int _restartCount;
        private int _scaleVariant = -1;
        private readonly Queue<string> _ffmpegTail = new Queue<string>();
        private FpsStats _stats;
        private static bool _gpuPrioLogged;

        /// Скільки кадрів реально дає захоплення (решту ffmpeg повторює). -1 — ще невідомо.
        public double CaptureFps { get { FpsStats st = _stats; return st != null ? st.CaptureFps : -1; } }

        // ---- рушій OBS (якщо вибраний): усі публічні властивості беруться з нього ----
        private volatile ObsEngine _obs;
        public bool UsingObs { get { return _obs != null; } }

        private string _activeEncoder, _lastError, _warning;
        private volatile string _activeCodec = "h264";
        public string ActiveEncoder { get { ObsEngine o = _obs; return o != null ? o.ActiveEncoder : _activeEncoder; } private set { _activeEncoder = value; } }   // nvenc / amf / qsv
        public string LastError { get { ObsEngine o = _obs; return o != null ? o.LastError : _lastError; } private set { _lastError = value; } }
        public string Warning { get { ObsEngine o = _obs; return o != null ? o.Warning : _warning; } private set { _warning = value; } }

        /// Кодек, у якому реально йде запис (може відрізнятися від вибраного, якщо той не запустився).
        public string ActiveCodec { get { ObsEngine o = _obs; return o != null ? o.ActiveCodec : _activeCodec; } private set { _activeCodec = value; } }

        internal void RaiseClipSaved(ClipSavedEventArgs e)
        {
            EventHandler<ClipSavedEventArgs> h = ClipSaved;
            if (h != null) { try { h(this, e); } catch { } }
        }

        internal void RaiseRecordingSaved(ClipSavedEventArgs e)
        {
            EventHandler<ClipSavedEventArgs> h = RecordingSaved;
            if (h != null) { try { h(this, e); } catch { } }
        }

        internal void RaiseStatusPublic() { RaiseStatus(); }

        /// Гучність доріжки змінили в самому OBS (spec, 0–100).
        public event Action<string, int> ObsVolumeChanged;

        public void SetObsTrayHidden(bool hide)
        {
            ObsEngine o = _obs;
            if (o != null) o.SetTrayHidden(hide);
        }

        public static string CodecTitle(string codec)
        {
            return codec == "hevc" ? "HEVC" : codec == "av1" ? "AV1" : "H.264";
        }
        public bool IsRunning { get { ObsEngine o = _obs; return o != null ? o.IsRunning : _running; } }
        private List<string> _trackTitles = new List<string>();
        public List<string> TrackTitles { get { ObsEngine o = _obs; return o != null ? o.TrackTitles : _trackTitles; } private set { _trackTitles = value; } }

        /// Поточні доріжки звуку (порядок = порядок у кліпі): назва, тип (out/in/app/appx), рівень 0..1.
        public void GetTracks(List<string> titles, List<string> kinds, List<float> levels)
        {
            GetTracks(titles, kinds, levels, null);
        }

        public void GetTracks(List<string> titles, List<string> kinds, List<float> levels, List<string> specs)
        {
            ObsEngine o = _obs;
            if (o != null) { o.GetTracks(titles, kinds, levels, specs); return; }
            foreach (AudioTrack t in _tracks.ToArray())
            {
                if (specs != null) specs.Add(t.Spec);
                titles.Add(t.Title);
                kinds.Add(t.Kind);
                levels.Add(t.Level);
            }
        }

        /// Змінити гучність доріжки наживо (без перезапуску запису).
        public void SetTrackVolume(string spec, int percent)
        {
            Settings s = _settings;
            ObsEngine o = _obs;
            if (o != null) { if (s != null) s.ObsVolume[spec] = percent; o.SetTrackVolume(spec, percent); return; }
            if (s != null) s.TrackVolume[spec] = percent;
            foreach (AudioTrack t in _tracks.ToArray())
                if (t.Spec == spec) t.Gain = percent / 100f;
        }

        private volatile bool _micMuted;

        /// Вимкнути мікрофони в записі (доріжки лишаються, пишуть тишу).
        public bool MicMuted
        {
            get { return _micMuted; }
            set
            {
                _micMuted = value;
                ObsEngine o = _obs;
                if (o != null) { o.SetMicMuted(value); return; }
                foreach (AudioTrack t in _tracks.ToArray())
                    if (t.IsInput) t.Muted = value;
            }
        }

        public Recorder()
        {
            TrackTitles = new List<string>();
        }

        // ================= ffmpeg =================

        private static string _ffmpegPath;

        public static string FfmpegPath
        {
            get
            {
                if (_ffmpegPath != null && File.Exists(_ffmpegPath)) return _ffmpegPath;
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates = { Path.Combine(baseDir, "ffmpeg.exe"), Path.Combine(baseDir, @"ffmpeg\bin\ffmpeg.exe"), Path.Combine(baseDir, @"ffmpeg\ffmpeg.exe") };
                foreach (string c in candidates)
                    if (File.Exists(c)) return _ffmpegPath = c;
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string dir in path.Split(';'))
                {
                    try
                    {
                        string c = Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe");
                        if (File.Exists(c)) return _ffmpegPath = c;
                    }
                    catch
                    {
                    }
                }
                return null;
            }
        }

        private static string Inv(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        // ---- джерело картинки ----
        // gfxcapture (Windows Graphics Capture, як в OBS) отримує кадри за подією — скільки гра малює, стільки й записується.
        // ddagrab (Desktop Duplication) чекає кожен кадр через Sleep, а таймер Windows для ffmpeg — 15,6 мс,
        // тому ddagrab на практиці дає ~45 з 60 і ~64 зі 144 fps. Лишається запасним варіантом.
        private static bool? _hasGfx;
        public static string CaptureTitle = "—";

        public static bool HasGfxCapture
        {
            get
            {
                if (_hasGfx == null)
                {
                    string outp;
                    try { RunFfmpeg("-hide_banner -filters", out outp); } catch { outp = ""; }
                    _hasGfx = outp != null && outp.IndexOf("gfxcapture", StringComparison.Ordinal) >= 0;
                    Log.Write("Захоплення Windows Graphics Capture у ffmpeg: " + (_hasGfx == true ? "є" : "немає (лише ddagrab — запусти build.cmd, щоб оновити ffmpeg)"));
                }
                return _hasGfx == true;
            }
        }

        private static string VideoInput(Settings s)
        {
            if (s.CaptureApi == "wgc")
            {
                long hmon = 0;
                try
                {
                    System.Windows.Forms.Screen[] sc = System.Windows.Forms.Screen.AllScreens;
                    if (sc.Length > 0)
                    {
                        System.Drawing.Rectangle b = sc[Math.Max(0, Math.Min(s.Monitor, sc.Length - 1))].Bounds;
                        hmon = Native.MonitorHandle(b.X + b.Width / 2, b.Y + b.Height / 2);
                    }
                }
                catch
                {
                }
                return "-f lavfi -i \"gfxcapture=" + (hmon != 0 ? "hmonitor=" + hmon : "monitor_idx=" + s.Monitor)
                    + ":max_framerate=" + s.Fps + ":capture_cursor=1:display_border=0:dup_frames=1\"";
            }
            return "-f lavfi -i \"ddagrab=output_idx=" + s.Monitor + ":framerate=" + s.Fps + ":draw_mouse=1\"";
        }

        // Варіанти масштабування: 0 — на відеокарті (свій шлях для кожного виробника),
        // 1 — копія кадру в ОЗУ і масштаб процесором (працює завжди). -1 = без масштабування.
        private const int ScaleVariants = 2;
        private const int CpuScaleVariant = 1;

        /// Розмір картинки після масштабування: висота з налаштувань, ширина — за пропорціями монітора.
        /// Масштабування поки вимкнене: через ffmpeg на NVIDIA воно можливе лише процесором.
        /// Повернеться разом із власним захопленням (як в OBS).
        /// Зменшення роздільної здатності працює лише в OBS-рушії (OBS масштабує на відеокарті).
        public static bool ScalingAvailableFor(Settings s)
        {
            return s != null && s.Engine == "obs" && ObsEngine.IsInstalled;
        }

        public static bool TargetSize(Settings s, out int width, out int height)
        {
            width = height = 0;
            if (!ScalingAvailableFor(s) || s.Resolution <= 0) return false;
            int mw = 0, mh = 0;
            try
            {
                System.Windows.Forms.Screen[] screens = System.Windows.Forms.Screen.AllScreens;
                if (screens.Length > 0)
                {
                    System.Windows.Forms.Screen sc = s.Monitor < screens.Length ? screens[s.Monitor] : screens[0];
                    mw = sc.Bounds.Width;
                    mh = sc.Bounds.Height;
                }
            }
            catch
            {
            }
            if (mw <= 0 || mh <= 0) { mw = 16; mh = 9; }
            height = s.Resolution;
            width = (int)Math.Round(height * (double)mw / mh / 2.0) * 2;
            return true;
        }

        /// Глобальні параметри ffmpeg, потрібні для масштабування на відеокарті (ставляться на початок команди).
        private static string HwInitArgs(Settings s, string encoder, int scaleVariant)
        {
            int w, h;
            if (scaleVariant == 0 && encoder == "nvenc" && TargetSize(s, out w, out h))
                return "-init_hw_device vulkan=vk -filter_hw_device vk ";
            return "";
        }

        private static string VideoCodecArgs(Settings s, string encoder, int scaleVariant)
        {
            string codec = s.Codec == "hevc" || s.Codec == "av1" ? s.Codec : "h264";
            int b = s.BitrateMbps;
            string rate = "-b:v " + b + "M -maxrate " + Inv(b * 1.5) + "M -bufsize " + (b * 2) + "M";
            int gop = Math.Max(1, s.Fps * s.SegmentSeconds);

            List<string> filters = new List<string>();
            int w = 0, h = 0;
            bool scale = scaleVariant >= 0 && TargetSize(s, out w, out h);
            bool qsvMapped = false;
            if (scale && scaleVariant == 0)
            {
                // кадр не покидає відеокарту
                switch (encoder)
                {
                    case "nvenc":
                        // Vulkan-пристрій створюється окремо (див. HwInitArgs): «вивести» його із захоплення ffmpeg не вміє.
                        filters.Add("hwmap");
                        filters.Add("scale_vulkan=w=" + w + ":h=" + h);
                        filters.Add("hwmap=derive_device=cuda");
                        break;
                    case "amf":
                        filters.Add("vpp_amf=w=" + w + ":h=" + h);
                        break;
                    case "qsv":
                        filters.Add("hwmap=derive_device=qsv");
                        filters.Add("format=qsv");
                        filters.Add("vpp_qsv=w=" + w + ":h=" + h);
                        qsvMapped = true;
                        break;
                }
            }
            else if (scale)
            {
                filters.Add("hwdownload");
                filters.Add("format=bgra");
                filters.Add("scale=" + w + ":" + h + ":flags=bilinear");
                filters.Add("format=nv12");   // звичайні кадри — усі кодувальники приймають їх напряму
                qsvMapped = true;              // для Intel hwmap не потрібен
            }
            if (encoder == "qsv" && !qsvMapped)
            {
                filters.Add("hwmap=derive_device=qsv");
                filters.Add("format=qsv");
            }
            string vf = filters.Count > 0 ? "-vf \"" + string.Join(",", filters.ToArray()) + "\" " : "";

            return vf + EncoderArgs(encoder, codec, s.EncoderPreset, rate, gop);
        }

        /// Параметри кодувальника. preset: fast / balanced / quality.
        private static string EncoderArgs(string encoder, string codec, string preset, string rate, int gop)
        {
            bool av1 = codec == "av1";
            switch (encoder)
            {
                case "nvenc":
                    string p = preset == "fast" ? "p2" : preset == "quality" ? "p6" : "p4";
                    return "-c:v " + codec + "_nvenc -preset " + p + " -rc vbr " + rate + " -g " + gop + " -bf 0" + (av1 ? "" : " -no-scenecut 1") + " -forced-idr 1";
                case "amf":
                    string q = preset == "fast" ? "speed" : preset == "quality" ? "quality" : "balanced";
                    return "-c:v " + codec + "_amf -quality " + q + " -rc vbr_peak " + rate + " -g " + gop + (av1 ? "" : " -bf 0");
                case "qsv":
                    string qp = preset == "fast" ? "veryfast" : preset == "quality" ? "slower" : "medium";
                    return "-c:v " + codec + "_qsv -preset " + qp + " " + rate + " -g " + gop + " -bf 0";
            }
            throw new InvalidOperationException("Невідомий кодувальник " + encoder);
        }

        // ================= які кодеки підтримує відеокарта =================

        private static readonly Dictionary<string, bool> CodecSupport = new Dictionary<string, bool>();
        private static readonly object CodecLock = new object();
        public static event EventHandler CodecsChecked;

        /// null — ще не перевірено.
        public static bool? IsCodecSupported(string encoder, string codec)
        {
            if (encoder == null) return null;
            if (codec == "h264") return true;
            lock (CodecLock)
            {
                bool v;
                if (CodecSupport.ContainsKey(encoder + "|" + codec + "|live-fail")) return false;
                return CodecSupport.TryGetValue(encoder + "|" + codec, out v) ? (bool?)v : null;
            }
        }

        /// У фоні перевіряє HEVC і AV1 для кодувальника (один раз за запуск програми).
        /// Перевіряє HEVC і AV1 один раз за запуск. Іде ДО старту запису, а не паралельно з ним:
        /// дві одночасні ініціалізації кодувальника (особливо AMD) інколи ламають основний запис.
        public static void CheckCodecs(string encoder)
        {
            if (encoder == null) return;
            lock (CodecLock)
            {
                if (CodecSupport.ContainsKey(encoder + "|av1")) return;
                CodecSupport[encoder + "|checking"] = true;
            }
            {
                foreach (string codec in new string[] { "hevc", "av1" })
                {
                    string err;
                    bool ok = TestCodecChain(encoder, codec, out err);
                    lock (CodecLock) CodecSupport[encoder + "|" + codec] = ok;
                    Log.Write("Кодек " + codec.ToUpperInvariant() + " на " + EncoderTitle(encoder) + ": " + (ok ? "підтримується" : "недоступний (" + err + ")"));
                }
                EventHandler h = CodecsChecked;
                if (h != null) { try { h(null, EventArgs.Empty); } catch { } }
            }
        }

        private static void MarkLiveFail(string encoder, string codec)
        {
            if (encoder == null || codec == "h264") return;
            lock (CodecLock) CodecSupport[encoder + "|" + codec + "|live-fail"] = true;
            EventHandler h = CodecsChecked;
            if (h != null) { try { h(null, EventArgs.Empty); } catch { } }
        }

        /// Кодує кілька тестових кадрів у MPEG-TS (як буфер) і перепаковує в MP4 (як кліп).
        private static bool TestCodecChain(string encoder, string codec, out string error)
        {
            error = null;
            string ff = FfmpegPath;
            if (ff == null) { error = "ffmpeg.exe не знайдено"; return false; }
            string dir = Path.Combine(Settings.LocalDir, "codec_test");
            bool fmp4 = codec == "av1";
            string ts = Path.Combine(dir, codec + (fmp4 ? ".frag.mp4" : ".ts")), mp4 = Path.Combine(dir, codec + ".mp4");
            try
            {
                Directory.CreateDirectory(dir);
                string enc = EncoderArgs(encoder, codec, "balanced", "-b:v 5M -maxrate 7.5M -bufsize 10M", 30);
                string err;
                if (RunFfmpeg("-hide_banner -loglevel error -y -f lavfi -i color=c=gray:s=1280x720:r=30 -frames:v 20 -vf format=nv12 " + enc + (fmp4 ? " -f mp4 -movflags frag_keyframe+empty_moov+default_base_moof \"" : " -f mpegts \"") + ts + "\"", out err) != 0)
                { error = AllLines(err); return false; }
                if (RunFfmpeg("-hide_banner -y -i \"" + ts + "\" -map 0 -c copy \"" + mp4 + "\"", out err) != 0)
                { error = "не перепаковується в MP4: " + LastLine(err); return false; }
                string probe;
                RunFfmpeg("-hide_banner -i \"" + mp4 + "\"", out probe);
                string expect = codec == "hevc" ? "Video: hevc" : "Video: av1";
                if (probe.IndexOf(expect, StringComparison.OrdinalIgnoreCase) < 0)
                { error = "ffmpeg не розпізнав " + codec.ToUpperInvariant() + " після перепаковки"; return false; }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(ts)) File.Delete(ts); } catch { }
                try { if (File.Exists(mp4)) File.Delete(mp4); } catch { }
            }
        }

        private static int RunFfmpeg(string args, out string stderr)
        {
            ProcessStartInfo psi = new ProcessStartInfo(FfmpegPath, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.StandardErrorEncoding = Encoding.UTF8;
            using (Process p = Process.Start(psi))
            {
                Native.AttachToKillJob(p.Handle);
                stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } return -1; }
                return p.ExitCode;
            }
        }

        public static string EncoderTitle(string enc)
        {
            switch (enc)
            {
                case "nvenc": return "NVIDIA";
                case "amf": return "AMD";
                case "qsv": return "Intel";
            }
            return "—";
        }

        /// Перевіряє, чи працює ланцюжок «захоплення → (масштаб) → кодувальник» на цьому ПК.
        public static bool TestEncoder(Settings s, string encoder, int scaleVariant, out string error)
        {
            error = null;
            string ff = FfmpegPath;
            if (ff == null) { error = "ffmpeg.exe не знайдено"; return false; }
            string args = "-hide_banner -loglevel error " + HwInitArgs(s, encoder, scaleVariant) + VideoInput(s) + " -frames:v 5 " + VideoCodecArgs(s, encoder, scaleVariant) + " -an -f null -";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(ff, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    Native.AttachToKillJob(p.Handle);
                    string err = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } error = "таймаут"; return false; }
                    if (p.ExitCode != 0) { error = AllLines(err); return false; }
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string AllLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return "невідома помилка";
            List<string> lines = new List<string>();
            foreach (string l in text.Replace("\r", "").Split('\n'))
            {
                string t = l.Trim();
                if (t.Length > 0 && !lines.Contains(t)) lines.Add(t);
                if (lines.Count >= 12) break;
            }
            return string.Join(" || ", lines.ToArray());
        }

        private static string LastLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "невідома помилка";
            string[] lines = text.Trim().Split('\n');
            return lines[lines.Length - 1].Trim();
        }

        private static readonly Dictionary<string, string> MissingEncoders = new Dictionary<string, string>();

        /// Помилка означає, що кодувальника фізично немає (нема драйвера / відеокарти) — перевіряти знову сенсу нема.
        private static bool IsMissingDriver(string err)
        {
            if (err == null) return false;
            string e = err.ToLowerInvariant();
            return e.Contains("cannot load nvcuda") || e.Contains("cannot load libnvidia") || e.Contains("no capable devices found")
                || e.Contains("dll") && (e.Contains("amfrt") || e.Contains("cannot load"))
                || e.Contains("no device available") || e.Contains("driver does not support");
        }

        private static string ShortError(string err)
        {
            if (string.IsNullOrEmpty(err)) return "невідома помилка";
            string first = err.Split(new string[] { " || " }, StringSplitOptions.None)[0];
            return first.Length > 220 ? first.Substring(0, 220) + "…" : first;
        }

        /// Вибирає джерело картинки: спершу Windows Graphics Capture, якщо ffmpeg його має і він стартує.
        private string DetectEncoder(Settings s)
        {
            if (HasGfxCapture)
            {
                s.CaptureApi = "wgc";
                string e = DetectEncoderFor(s);
                if (e != null) { CaptureTitle = "Windows Graphics Capture"; return e; }
                Log.Write("Windows Graphics Capture не запустився — пробую ddagrab.");
            }
            s.CaptureApi = "dda";
            CaptureTitle = "Desktop Duplication";
            return DetectEncoderFor(s);
        }

        private string DetectEncoderFor(Settings s)
        {
            _scaleVariant = -1;
            int tw, th;
            bool wantScale = TargetSize(s, out tw, out th);
            if (wantScale) Log.Write("Масштабування: " + tw + "x" + th);
            string[] order = s.Encoder == "auto" ? new string[] { "nvenc", "amf", "qsv" } : new string[] { s.Encoder };
            foreach (string e in order)
            {
                string err;
                lock (MissingEncoders)
                    if (MissingEncoders.ContainsKey(e)) continue;   // уже знаємо, що його немає (наприклад, NVIDIA на ПК з AMD)
                if (wantScale)
                {
                    for (int v = 0; v < ScaleVariants; v++)
                    {
                        if (TestEncoder(s, e, v, out err))
                        {
                            _scaleVariant = v;
                            if (v == CpuScaleVariant)
                            {
                                Warning = "Масштабування йде через процесор (на відеокарті не вийшло) — трохи більше навантаження.";
                                Log.Write(Warning);
                            }
                            Log.Write("Кодувальник " + EncoderTitle(e) + " (" + s.Codec + ") працює, масштабування " + (v == CpuScaleVariant ? "через процесор" : "на відеокарті"));
                            return e;
                        }
                        Log.Write("Кодувальник " + EncoderTitle(e) + " з масштабуванням " + (v == CpuScaleVariant ? "через процесор" : "на відеокарті") + " не спрацював: " + err);
                    }
                }
                bool ok = TestEncoder(s, e, -1, out err);
                if (!ok && IsMissingDriver(err))
                {
                    lock (MissingEncoders) MissingEncoders[e] = err;
                    Log.Write("Кодувальника " + EncoderTitle(e) + " на цьому ПК немає: " + ShortError(err));
                    continue;
                }
                if (!ok && s.EncoderPreset != "fast")
                {
                    string wanted = s.EncoderPreset;
                    Log.Write("Кодувальник " + EncoderTitle(e) + " (" + s.Codec + ", " + wanted + ") не стартував: " + ShortError(err));
                    foreach (string pr in new string[] { "balanced", "fast" })
                    {
                        if (pr == wanted) continue;
                        s.EncoderPreset = pr;
                        if (TestEncoder(s, e, -1, out err))
                        {
                            ok = true;
                            Warning = "Режим «" + (wanted == "quality" ? "Якісніше" : "Збалансовано") + "» не запустився на " + EncoderTitle(e) + " " + s.Codec.ToUpperInvariant() + " — пишу в «" + (pr == "fast" ? "Швидше" : "Збалансовано") + "».";
                            Log.Write(Warning);
                            break;
                        }
                    }
                    if (!ok) s.EncoderPreset = wanted;
                }
                if (ok)
                {
                    Log.Write("Кодувальник " + EncoderTitle(e) + " (" + s.Codec + ") працює" + (wantScale ? ", але без масштабування" : ""));
                    if (wantScale)
                    {
                        Warning = "Зміна роздільної здатності не спрацювала — пишу як монітор. Причина в лозі.";
                        Log.Write(Warning);
                    }
                    return e;
                }
                Log.Write("Кодувальник " + EncoderTitle(e) + " (" + s.Codec + ") недоступний: " + err);
                if (s.CaptureApi == "wgc") Log.Write("(з Windows Graphics Capture)");
            }
            return null;
        }

        // ================= старт / стоп =================

        public void Start(Settings settings)
        {
            lock (_lock)
            {
                StopInternal();
                StopObs();
                if (settings.Engine == "obs")
                {
                    if (ObsEngine.IsInstalled)
                    {
                        _settings = settings.Clone();
                        Warning = null;
                        LastError = null;
                        ObsEngine o = new ObsEngine(this);
                        o.MicMutedAtStart = _micMuted;
                        o.SetTrayHidden(settings.HideObsTray);
                        o.VolumeChangedInObs += delegate(string spec, int pct)
                        {
                            Action<string, int> h = ObsVolumeChanged;
                            if (h != null) { try { h(spec, pct); } catch { } }
                        };
                        _obs = o;
                        o.Start(_settings, DetectEncoderForObs);
                        return;
                    }
                    Log.Write("OBS не знайдено (" + ObsEngine.ObsExe + ") — пишу вбудованим рушієм. Запусти build.cmd, щоб завантажити OBS.");
                }
                _settings = settings.Clone();
                _stopping = false;
                _restartCount = 0;
                Warning = null;
                _supervisor = new Thread(SupervisorLoop);
                _supervisor.IsBackground = true;
                _supervisor.Name = "ReClowns supervisor";
                _supervisor.Start();
            }
        }

        public void Stop()
        {
            StopRecording(false);
            lock (_lock)
            {
                StopInternal();
                StopObs();
            }
            RaiseStatus();
        }

        private void StopObs()
        {
            ObsEngine o = _obs;
            if (o == null) return;
            o.Stop();
            _obs = null;
        }

        /// Кодувальник для OBS визначаємо тим самим тестом через ffmpeg (швидко і вже перевірено).
        private string DetectEncoderForObs(Settings s)
        {
            Settings t = s.Clone();
            t.Resolution = 0;
            string enc = DetectEncoder(t);
            if (enc == null && s.Codec != "h264")
            {
                t.Codec = "h264";
                enc = DetectEncoder(t);
                if (enc != null)
                {
                    MarkLiveFail(enc, s.Codec);
                    string w = CodecTitle(s.Codec) + " не запустився на " + EncoderTitle(enc) + " — пишу в H.264. Причина в лозі.";
                    RaiseNotice(w);
                    s.Codec = "h264";
                }
            }
            s.EncoderPreset = t.EncoderPreset;
            if (enc != null) CheckCodecs(enc);
            return enc;
        }

        /// Довжину буфера можна міняти без перезапуску.
        public void UpdateBufferLength(int seconds)
        {
            Settings s = _settings;
            if (s != null) s.BufferSeconds = seconds;
            ObsEngine o = _obs;
            if (o != null) o.UpdateBufferLength(seconds);
        }

        private void StopInternal()
        {
            _stopping = true;
            if (_supervisor != null)
            {
                _supervisor.Join(8000);
                _supervisor = null;
            }
            _running = false;
        }

        /// Повідомлення для користувача (мало пам'яті / місця тощо).
        public event EventHandler<string> Notice;

        internal void RaiseNotice(string text)
        {
            Log.Write(text);
            EventHandler<string> h = Notice;
            if (h != null) { try { h(this, text); } catch { } }
        }

        private void SupervisorLoop()
        {
            int failures = 0;
            while (!_stopping)
            {
                if (!StartSession())
                {
                    RaiseStatus();
                    if (FfmpegPath == null) return; // без ffmpeg немає сенсу пробувати
                    // Наприклад, відеокарта ще «прокидається» після сну — пробуємо знову, все рідше.
                    failures++;
                    int wait = Math.Min(60000, 5000 * failures);
                    Log.Write("Запис не стартував, наступна спроба через " + (wait / 1000) + " с");
                    if (WaitOrStop(wait)) break;
                    _restartCount = 0;    // перевірити кодувальник наново
                    continue;
                }
                failures = 0;
                _running = true;
                LastError = null;
                RaiseStatus();

                Stopwatch alive = Stopwatch.StartNew();
                Stopwatch resources = Stopwatch.StartNew();
                Stopwatch stall = Stopwatch.StartNew();
                long lastChunks = -1;
                bool warnedRam = false, warnedDisk = false;
                while (!_stopping)
                {
                    Thread.Sleep(200);
                    if (_ffmpeg.HasExited) break;

                    // сторож: якщо нові дані не надходять 8 с — захоплення зависло, перезапускаємо
                    long chunks = _store.TotalChunks;
                    if (chunks != lastChunks) { lastChunks = chunks; stall.Restart(); }
                    else if (stall.ElapsedMilliseconds > 8000 + _settings.SegmentSeconds * 1000)
                    {
                        lock (_ffmpegTail) _ffmpegTail.Enqueue("немає нових даних " + (stall.ElapsedMilliseconds / 1000) + " с — перезапуск");
                        try { _ffmpeg.Kill(); } catch { }
                        break;
                    }
                    Settings s = _settings;
                    _store.Trim(s.BufferSeconds + 2, _chunker.LastKeyPts, s.BufferSeconds / s.SegmentSeconds + 2);
                    if (alive.ElapsedMilliseconds > 60000) _restartCount = 0;

                    if (resources.ElapsedMilliseconds > 10000)
                    {
                        resources.Restart();
                        CheckResources(s, ref warnedRam, ref warnedDisk);
                    }
                }

                bool crashed = !_stopping;
                if (crashed)
                {
                    lock (_ffmpegTail) LastError = "ffmpeg зупинився: " + string.Join(" | ", _ffmpegTail.ToArray());
                    Log.Write(LastError);
                }
                EndSession();
                _running = false;
                RaiseStatus();
                if (!crashed) break;

                // Часто це зміна роздільної здатності, вихід зі сну, UAC чи оновлення драйвера — просто перезапускаємось.
                _restartCount++;
                int delay = _restartCount <= 3 ? 1500 : (_restartCount <= 6 ? 5000 : 20000);
                if (_restartCount == 7) RaiseNotice("Запис кілька разів поспіль зупинявся. Продовжую пробувати; подробиці — у лозі.");
                if (WaitOrStop(delay)) break;
            }
        }

        /// Попереджає, якщо закінчується оперативна пам'ять (буфер в ОЗУ) або місце на диску (буфер на диску).
        private void CheckResources(Settings s, ref bool warnedRam, ref bool warnedDisk)
        {
            try
            {
                if (s.Storage != "disk")
                {
                    ulong avail = Native.AvailableRam();
                    if (avail > 0 && avail < 600UL * 1024 * 1024)
                    {
                        if (!warnedRam) RaiseNotice("Закінчується оперативна пам'ять (вільно " + (avail >> 20) + " МБ). Зменш довжину кліпу або переключи буфер на диск.");
                        warnedRam = true;
                    }
                    else if (avail > 1200UL * 1024 * 1024) warnedRam = false;
                }
                else
                {
                    string root = Path.GetPathRoot(Path.GetFullPath(s.EffectiveBufferFolder));
                    DriveInfo d = new DriveInfo(root);
                    if (d.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                    {
                        if (!warnedDisk) RaiseNotice("На диску " + root + " майже не лишилось місця для буфера (" + (d.AvailableFreeSpace >> 20) + " МБ).");
                        warnedDisk = true;
                    }
                    else if (d.AvailableFreeSpace > 4L * 1024 * 1024 * 1024) warnedDisk = false;
                }
            }
            catch
            {
            }
        }

        private bool WaitOrStop(int ms)
        {
            for (int i = 0; i < ms / 100; i++)
            {
                if (_stopping) return true;
                Thread.Sleep(100);
            }
            return _stopping;
        }

        private bool StartSession()
        {
            Settings s = _settings;
            if (FfmpegPath == null)
            {
                LastError = "Не знайдено ffmpeg.exe. Запусти build.cmd ще раз — він його завантажить.";
                Log.Write(LastError);
                return false;
            }

            if (ActiveEncoder == null || _restartCount == 0)
            {
                ActiveEncoder = DetectEncoder(s);
                if (ActiveEncoder == null && s.Codec != "h264")
                {
                    // вибраний кодек не працює на цьому ПК — не лишаємось без запису, переходимо на H.264
                    Settings fallback = s.Clone();
                    fallback.Codec = "h264";
                    string enc = DetectEncoder(fallback);
                    if (enc != null)
                    {
                        Warning = s.Codec.ToUpperInvariant() + " не запустився на " + EncoderTitle(enc) + " — пишу в H.264. Причина в лозі.";
                        Log.Write(Warning);
                        MarkLiveFail(enc, s.Codec);
                        RaiseNotice(Warning);
                        s.Codec = "h264";
                        ActiveEncoder = enc;
                    }
                }
                CheckCodecs(ActiveEncoder);
                ActiveCodec = s.Codec;
                if (ActiveEncoder == null)
                {
                    LastError = "Не вдалося запустити жоден апаратний кодувальник (" + s.Codec.ToUpperInvariant() + "). Подробиці в лозі.";
                    return false;
                }
            }

            try
            {
                // сховище буфера
                string root = s.EffectiveBufferFolder;
                if (Directory.Exists(root))
                {
                    foreach (string old in Directory.GetDirectories(root, "session_*"))
                    {
                        try { Directory.Delete(old, true); } catch { }
                    }
                }
                if (s.Storage == "disk")
                {
                    _sessionDir = Path.Combine(root, "session_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
                    _store = new DiskStore(_sessionDir);
                }
                else
                {
                    _sessionDir = null;
                    _store = new RamStore();
                }
                _chunker = s.Codec == "av1" ? (IStreamChunker)new Mp4Chunker(_store) : new TsChunker(_store);
                _chunker.ChunkWritten = OnLiveChunk;

                // звукові доріжки
                _tracks = new List<AudioTrack>();
                string tag = Process.GetCurrentProcess().Id + "_" + Environment.TickCount;
                for (int i = 0; i < s.Audio.Count; i++)
                    _tracks.Add(new AudioTrack(s.Audio[i], "reclowns_" + tag + "_" + i));
                List<string> titles = new List<string>();
                foreach (AudioTrack t in _tracks) titles.Add(t.Title);
                TrackTitles = titles;

                StringBuilder a = new StringBuilder();
                a.Append("-hide_banner -stats -stats_period 5 -loglevel warning ");
                a.Append(HwInitArgs(s, ActiveEncoder, _scaleVariant));
                a.Append(VideoInput(s)).Append(' ');
                foreach (AudioTrack t in _tracks)
                    a.Append("-analyzeduration 0 -probesize 32 -f f32le -ar ").Append(AudioTrack.Rate).Append(" -ac 2 -i \"\\\\.\\pipe\\").Append(t.PipeName).Append("\" ");
                a.Append("-map 0:v ").Append(VideoCodecArgs(s, ActiveEncoder, _scaleVariant)).Append(' ');
                // рівно N кадрів на секунду: якщо захоплення пропустило кадр (гра вантажить GPU), повторюється попередній,
                // а не виходить «60 fps, а у файлі 43»
                a.Append("-fps_mode:v cfr -r:v ").Append(s.Fps).Append(' ');
                a.Append("-force_key_frames \"expr:gte(t,n_forced*").Append(s.SegmentSeconds).Append(")\" ");
                for (int i = 0; i < _tracks.Count; i++) a.Append("-map ").Append(i + 1).Append(":a ");
                if (_tracks.Count > 0) a.Append("-c:a aac -b:a ").Append(s.AudioBitrateK).Append("k ");
                if (s.Codec == "av1") a.Append("-f mp4 -movflags frag_keyframe+empty_moov+default_base_moof pipe:1");   // AV1: фрагментований MP4
                else a.Append("-f mpegts -muxdelay 0 -muxpreload 0 pipe:1");

                foreach (AudioTrack t in _tracks)
                {
                    if (t.IsInput) t.Muted = _micMuted;
                    t.Gain = s.GetVolume(t.Spec) / 100f;
                    t.Start();
                }

                ProcessStartInfo psi = new ProcessStartInfo(FfmpegPath, a.ToString());
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                psi.StandardErrorEncoding = Encoding.UTF8;
                Log.Write("Старт запису: " + EncoderTitle(ActiveEncoder) + " " + s.Codec + ", захоплення " + CaptureTitle + ", " + s.Fps + " fps, " + s.BitrateMbps + " Мбіт/с, "
                    + (_scaleVariant >= 0 ? s.Resolution + "p" : "як монітор") + ", буфер " + (s.Storage == "disk" ? "на диску" : "в ОЗУ")
                    + ", доріжок звуку: " + _tracks.Count);
                Log.Write("ffmpeg " + a);

                lock (_ffmpegTail) _ffmpegTail.Clear();
                Process p = new Process();
                p.StartInfo = psi;
                _stats = new FpsStats(s.Fps);
                FpsStats stats = _stats;
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    if (e.Data.TrimStart().StartsWith("frame=", StringComparison.Ordinal))
                    {
                        string msg = stats.Feed(e.Data);
                        if (msg != null) RaiseNotice(msg);
                        return;
                    }
                    lock (_ffmpegTail)
                    {
                        _ffmpegTail.Enqueue(e.Data);
                        while (_ffmpegTail.Count > 6) _ffmpegTail.Dequeue();
                    }
                    Log.Write("[ffmpeg] " + e.Data);
                };
                p.Start();
                Native.AttachToKillJob(p.Handle);
                try { p.PriorityClass = ProcessPriorityClass.High; } catch { try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { } }
                Process ffProc = p;
                Thread timerThread = new Thread(delegate()
                {
                    string res = null;
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        Thread.Sleep(attempt == 0 ? 300 : 700);   // процес має встигнути завантажитись
                        try { if (ffProc.HasExited) return; } catch { return; }
                        res = Native.UseFineTimer(ffProc);
                        if (!res.StartsWith("помилка", StringComparison.Ordinal)) break;
                    }
                    Log.Write("Точний таймер для ffmpeg: " + res);
                });
                timerThread.IsBackground = true;
                timerThread.Start();
                int gpu = Native.SetGpuPriorityHigh(p.Handle);
                if (!_gpuPrioLogged) { _gpuPrioLogged = true; Log.Write("Пріоритет відеокарти для ffmpeg: " + (gpu == 0 ? "підвищено" : "Windows не дозволила (0x" + gpu.ToString("X8") + "), працюю зі звичайним")); }
                p.BeginErrorReadLine();
                _ffmpeg = p;

                Stream stdout = p.StandardOutput.BaseStream;
                IStreamChunker chunker = _chunker;
                _reader = new Thread(delegate() { ReadLoop(stdout, chunker); });
                _reader.IsBackground = true;
                _reader.Priority = ThreadPriority.AboveNormal;
                _reader.Name = "ReClowns stream reader";
                _reader.Start();
                return true;
            }
            catch (Exception ex)
            {
                LastError = "Не вдалося запустити запис: " + ex.Message;
                Log.Write(LastError);
                EndSession();
                return false;
            }
        }

        private static void ReadLoop(Stream stdout, IStreamChunker chunker)
        {
            byte[] buf = new byte[188 * 1024];
            try
            {
                int n;
                while ((n = stdout.Read(buf, 0, buf.Length)) > 0) chunker.Feed(buf, n);
            }
            catch (Exception ex)
            {
                Log.Write("Читання потоку ffmpeg: " + ex.Message);
            }
        }

        private void EndSession()
        {
            Process p = _ffmpeg;
            _ffmpeg = null;
            if (_tracks != null)
                foreach (AudioTrack t in _tracks) { try { t.BeginStop(); } catch { } }
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        try { p.StandardInput.Write("q"); p.StandardInput.Flush(); } catch { }
                        if (!p.WaitForExit(3000)) p.Kill();
                    }
                }
                catch
                {
                }
                try { p.Dispose(); } catch { }
            }
            if (_reader != null) { _reader.Join(2000); _reader = null; }
            foreach (AudioTrack t in _tracks)
            {
                try { t.Stop(); } catch { }
            }
            _tracks = new List<AudioTrack>();

            lock (_saveLock)
            {
                if (_store != null) { _store.Dispose(); _store = null; }
                _chunker = null;
                _sessionDir = null;
            }
        }

        private void RaiseStatus()
        {
            EventHandler h = StatusChanged;
            if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
        }

        // ================= стан буфера =================

        public double BufferedSeconds
        {
            get
            {
                ObsEngine o = _obs;
                if (o != null) return o.BufferedSeconds;
                Settings s = _settings;
                IChunkStore st = _store;
                if (s == null || st == null || !_running) return 0;
                return Math.Min(st.Count * s.SegmentSeconds, s.BufferSeconds);
            }
        }

        public long BufferedBytes
        {
            get
            {
                ObsEngine o = _obs;
                if (o != null) return o.BufferedBytes;
                IChunkStore st = _store;
                return st == null ? 0 : st.Bytes;
            }
        }

        // ================= повний запис =================

        private readonly object _recLock = new object();
        private FileStream _recFile;
        private string _recTs, _recMp4, _recGame, _recFormat = "mpegts";
        private bool _recHeader;
        private readonly Stopwatch _recClock = new Stopwatch();
        public event EventHandler<ClipSavedEventArgs> RecordingSaved;

        public bool IsRecording { get { ObsEngine o = _obs; if (o != null) return o.IsRecording; lock (_recLock) return _recFile != null; } }
        public TimeSpan RecordingElapsed { get { ObsEngine o = _obs; return o != null ? o.RecordingElapsed : _recClock.Elapsed; } }

        /// Починає повний запис: усе, що надходить далі, пишеться у файл (поки не зупиниш).
        public bool StartRecording(string game, string clipsFolder, out string error)
        {
            error = null;
            ObsEngine o = _obs;
            if (o != null) return o.StartRecording(game, clipsFolder, out error);
            if (!_running) { error = "Запис зараз не йде — увімкни replay"; return false; }
            lock (_recLock)
            {
                if (_recFile != null) { error = "Запис уже йде"; return false; }
                try
                {
                    _recGame = string.IsNullOrEmpty(game) ? "Desktop" : game;
                    string dir = Path.Combine(clipsFolder, _recGame);
                    Directory.CreateDirectory(dir);
                    string baseName = _recGame + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + " (запис)";
                    _recMp4 = Path.Combine(dir, baseName + ".mp4");
                    for (int i = 2; File.Exists(_recMp4); i++) _recMp4 = Path.Combine(dir, baseName + " " + i + ".mp4");
                    _recFormat = _chunker != null ? _chunker.Format : "mpegts";
                    _recTs = Path.ChangeExtension(_recMp4, _recFormat == "mp4" ? ".recording.part" : ".recording.ts");
                    _recFile = new FileStream(_recTs, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
                    try { File.SetAttributes(_recTs, FileAttributes.Hidden); } catch { }
                    _recHeader = false;
                    _recClock.Reset();
                    _recClock.Start();
                    Log.Write("Повний запис почато: " + _recMp4);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    if (_recFile != null) { try { _recFile.Dispose(); } catch { } _recFile = null; }
                    return false;
                }
            }
        }

        private void OnLiveChunk(byte[] data, int length)
        {
            lock (_recLock)
            {
                if (_recFile == null) return;
                try
                {
                    if (!_recHeader)
                    {
                        IStreamChunker ch = _chunker;
                        byte[] h = ch != null ? ch.Header : new byte[0];
                        _recFile.Write(h, 0, h.Length);
                        _recHeader = true;
                    }
                    _recFile.Write(data, 0, length);
                }
                catch (Exception ex)
                {
                    Log.Write("Повний запис, помилка запису: " + ex.Message);
                    try { _recFile.Dispose(); } catch { }
                    _recFile = null;
                    _recClock.Stop();
                    ThreadPool.QueueUserWorkItem(delegate { FinishRecording(_recTs, _recMp4, _recGame, "Не вдалося писати на диск: " + ex.Message); });
                }
            }
        }

        /// Зупиняє повний запис. wait=true — дочекатися перепаковки в MP4 (при виході з програми).
        public void StopRecording(bool wait)
        {
            ObsEngine o = _obs;
            if (o != null) { o.StopRecording(wait); return; }
            string ts, mp4, game;
            lock (_recLock)
            {
                if (_recFile == null) return;
                try { _recFile.Flush(); _recFile.Dispose(); } catch { }
                _recFile = null;
                _recClock.Stop();
                ts = _recTs; mp4 = _recMp4; game = _recGame;
            }
            if (wait) FinishRecording(ts, mp4, game, null);
            else ThreadPool.QueueUserWorkItem(delegate { FinishRecording(ts, mp4, game, null); });
        }

        private void FinishRecording(string ts, string mp4, string game, string error)
        {
            ClipSavedEventArgs result = new ClipSavedEventArgs();
            result.Game = game;
            try
            {
                if (!File.Exists(ts) || new FileInfo(ts).Length < 1024) throw new Exception(error ?? "Запис порожній — зачекай кілька секунд після старту");
                string args = "-hide_banner -loglevel error -y -f " + _recFormat + " -i \"" + ts + "\" " + OutputArgs(mp4);
                string err;
                if (RunFfmpeg(args, out err) != 0) throw new Exception("ffmpeg: " + LastLine(err));
                try { File.SetAttributes(ts, FileAttributes.Normal); File.Delete(ts); } catch { }
                result.Path = mp4;
                result.Seconds = Clips.Mp4Duration(mp4);
                if (error != null) result.Error = error + " (збережено те, що встигло записатись)";
                Log.Write("Повний запис збережено: " + mp4 + " (" + (int)result.Seconds + " с)");
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                Log.Write("Повний запис, помилка збереження: " + ex.Message + (File.Exists(ts) ? " — сирий файл лишився: " + ts : ""));
                try { if (File.Exists(ts)) File.SetAttributes(ts, FileAttributes.Normal); } catch { }
            }
            EventHandler<ClipSavedEventArgs> h = RecordingSaved;
            if (h != null) { try { h(this, result); } catch { } }
        }

        /// Параметри виходу ffmpeg для кліпу / запису: копія відео, звук — окремо, разом або обидва варіанти.
        private string OutputArgs(string outPath)
        {
            List<string> titles = TrackTitles;
            int n = titles.Count;
            string mode = AudioOutputMode ?? "separate";
            StringBuilder a = new StringBuilder();
            if (n <= 1 || mode == "separate")
            {
                a.Append("-map 0 -c copy ");
                for (int i = 0; i < n; i++)
                    a.Append("-metadata:s:a:").Append(i).Append(" title=\"").Append(titles[i].Replace("\"", "'")).Append("\" ");
            }
            else
            {
                StringBuilder f = new StringBuilder();
                for (int i = 0; i < n; i++) f.Append("[0:a:").Append(i).Append(']');
                f.Append("amix=inputs=").Append(n).Append(":normalize=0:dropout_transition=0[mix]");
                int k = _settings != null ? _settings.AudioBitrateK : 192;
                a.Append("-filter_complex \"").Append(f).Append("\" -map 0:v -map \"[mix]\" ");
                if (mode == "both") a.Append("-map 0:a ");
                a.Append("-c:v copy -c:a copy -c:a:0 aac -b:a:0 ").Append(k).Append("k ");
                a.Append("-metadata:s:a:0 title=\"Усе разом\" ");
                if (mode == "both")
                    for (int i = 0; i < n; i++)
                        a.Append("-metadata:s:a:").Append(i + 1).Append(" title=\"").Append(titles[i].Replace("\"", "'")).Append("\" ");
            }
            a.Append("-avoid_negative_ts make_zero -movflags +faststart \"").Append(outPath).Append('"');
            return a.ToString();
        }

        // ================= збереження кліпу =================

        /// clipsFolder — актуальна папка з налаштувань (її можна змінити без перезапуску запису).
        private volatile bool _saving;

        public bool IsSaving { get { ObsEngine o = _obs; return o != null ? o.IsSaving : _saving; } }

        public void SaveClipAsync(string game, string clipsFolder)
        {
            ObsEngine o = _obs;
            if (o != null) { o.SaveClipAsync(game, clipsFolder); return; }
            _saving = true;
            Thread t = new Thread(delegate() { SaveClip(game, clipsFolder); });
            t.IsBackground = true;
            t.Name = "ReClowns save clip";
            t.Start();
        }

        private void SaveClip(string game, string clipsFolder)
        {
            ClipSavedEventArgs result = new ClipSavedEventArgs();
            try
            {
                Settings s = _settings;
                if (!_running || s == null) throw new Exception("Запис зараз не йде");
                result.Game = string.IsNullOrEmpty(game) ? "Desktop" : game;

                lock (_saveLock)
                {
                    IChunkStore store = _store;
                    IStreamChunker chunker = _chunker;
                    if (store == null || chunker == null) throw new Exception("Запис зараз не йде");
                    if (store.Count == 0) throw new Exception("Буфер ще порожній — зачекай кілька секунд");

                    // Чекаємо, поки допишеться поточний шматок — щоб у кліп потрапила остання секунда.
                    long before = store.TotalChunks;
                    Stopwatch sw = Stopwatch.StartNew();
                    while (store.TotalChunks == before && sw.ElapsedMilliseconds < (s.SegmentSeconds + 2) * 1000)
                        Thread.Sleep(30);

                    long endPts = chunker.LastKeyPts;          // кінець останнього готового шматка
                    byte[] header = chunker.Header;

                    string outDir = Path.Combine(string.IsNullOrEmpty(clipsFolder) ? s.EffectiveClipsFolder : clipsFolder, result.Game);
                    Directory.CreateDirectory(outDir);
                    try
                    {
                        long needBytes = (long)(store.Bytes * 1.2) + 50L * 1024 * 1024;
                        DriveInfo drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outDir)));
                        if (drive.AvailableFreeSpace < needBytes)
                            throw new Exception("На диску " + drive.Name + " не вистачає місця для кліпу (потрібно ≈" + (needBytes >> 20) + " МБ, вільно " + (drive.AvailableFreeSpace >> 20) + " МБ)");
                    }
                    catch (ArgumentException)
                    {
                    }
                    string baseName = result.Game + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
                    string outPath = Path.Combine(outDir, baseName + ".mp4");
                    for (int i = 2; File.Exists(outPath); i++) outPath = Path.Combine(outDir, baseName + " (" + i + ").mp4");

                    string args = "-hide_banner -loglevel error -y -f " + chunker.Format + " -i pipe:0 " + OutputArgs(outPath);
                    ProcessStartInfo psi = new ProcessStartInfo(FfmpegPath, args);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardInput = true;
                    psi.RedirectStandardError = true;
                    psi.StandardErrorEncoding = Encoding.UTF8;
                    double written;
                    using (Process p = Process.Start(psi))
                    {
                        Native.AttachToKillJob(p.Handle);
                        StringBuilder err = new StringBuilder();
                        p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
                        p.BeginErrorReadLine();
                        Stream stdin = p.StandardInput.BaseStream;
                        try
                        {
                            stdin.Write(header, 0, header.Length);
                            written = store.WriteLast(s.BufferSeconds, endPts, s.SegmentSeconds, stdin);
                        }
                        finally
                        {
                            try { stdin.Close(); } catch { }
                        }
                        p.WaitForExit(120000);
                        if (p.ExitCode != 0)
                        {
                            string e2;
                            lock (err) e2 = err.ToString();
                            throw new Exception("ffmpeg: " + LastLine(e2));
                        }
                    }

                    result.Path = outPath;
                    result.Seconds = Clips.Mp4Duration(outPath);
                    if (result.Seconds <= 0) result.Seconds = written;
                    Log.Write("Кліп збережено: " + outPath + " (" + result.Seconds + " с)");
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                Log.Write("Помилка збереження кліпу: " + ex.Message);
            }

            _saving = false;
            EventHandler<ClipSavedEventArgs> h = ClipSaved;
            if (h != null) { try { h(this, result); } catch { } }
        }
    }
}

namespace ReClowns
{
    /// Розбирає рядки статистики ffmpeg («frame= … dup= … speed=…»), пише підсумок у лог
    /// і раз за сесію підказує, якщо кодувальник не встигає.
    internal sealed class FpsStats
    {
        private readonly int _target;
        private long _lastFrame = -1, _lastDup;
        private int _ticks, _slowTicks, _lowTicks;
        private double _sumCap, _sumSpeed;
        private int _sumN;
        private bool _warned;
        public volatile float LastCapture = -1;

        public FpsStats(int target) { _target = target; }

        public double CaptureFps { get { return LastCapture; } }

        private static double Num(string line, string key)
        {
            int i = line.IndexOf(key, System.StringComparison.Ordinal);
            if (i < 0) return -1;
            i += key.Length;
            while (i < line.Length && line[i] == ' ') i++;
            int j = i;
            while (j < line.Length && (char.IsDigit(line[j]) || line[j] == '.')) j++;
            double v;
            return double.TryParse(line.Substring(i, j - i), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : -1;
        }

        /// Повертає текст підказки для користувача або null.
        public string Feed(string line)
        {
            double frame = Num(line, "frame="), dup = Num(line, "dup="), speed = Num(line, "speed=");
            if (frame < 0) return null;
            if (dup < 0) dup = 0;
            string result = null;
            if (_lastFrame >= 0 && frame > _lastFrame)
            {
                double df = frame - _lastFrame, dd = Math.Max(0, dup - _lastDup);
                double cap = _target * Math.Max(0, df - dd) / df;
                LastCapture = (float)cap;
                _ticks++;
                _sumCap += cap; _sumSpeed += speed > 0 ? speed : 1; _sumN++;
                if (_ticks > 2)   // перші секунди — розгін
                {
                    _slowTicks = speed > 0 && speed < 0.95 ? _slowTicks + 1 : 0;
                    _lowTicks = cap < _target * 0.85 ? _lowTicks + 1 : 0;
                    if (_slowTicks >= 6 && !_warned)
                    {
                        _warned = true;
                        result = "Кодувальник не встигає (" + speed.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "x від реального часу). Постав «Швидкість кодування: Швидше» або менше кадрів на секунду.";
                        Log.Write(result);
                    }
                    if (_lowTicks == 6)
                        Log.Write("Нових кадрів ~" + Math.Round(cap) + " з " + _target + " fps (екран не змінюється або гра малює менше) — решта повторюється, файл лишається " + _target + " fps.");
                }
                if (_sumN >= 12)   // приблизно раз на хвилину
                {
                    Log.Write("Статистика запису: нових кадрів ~" + Math.Round(_sumCap / _sumN) + " з " + _target + " fps, швидкість кодування "
                        + (_sumSpeed / _sumN).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "x");
                    _sumCap = _sumSpeed = 0; _sumN = 0;
                }
            }
            _lastFrame = (long)frame;
            _lastDup = (long)dup;
            return result;
        }
    }
}
