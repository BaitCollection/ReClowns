// ReClowns — рушій запису на основі OBS Studio.
//
// OBS (портативна копія в папці obs\ поруч із ReClowns) захоплює гру через Game Capture, кодує й тримає
// Replay Buffer. ReClowns керує ним через obs-websocket (вбудований в OBS канал керування) і робить усе,
// що бачить користувач: оверлей, гарячі клавіші, папки ігор, програвач.
//
// Порядок запуску:
//   1) пишемо конфіг OBS (профіль, параметри кодувальника, websocket) — щоб OBS стартував без вікон і майстрів;
//   2) запускаємо obs64.exe схованим у трей;
//   3) підключаємось по websocket, створюємо джерела (Game Capture поверх Display Capture + звук);
//   4) вмикаємо Replay Buffer.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ReClowns
{
    internal sealed class ObsEngine
    {
        // ================= шляхи =================

        public static string ObsDir
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "obs"); }
        }

        public static string ObsExe
        {
            get { return Path.Combine(ObsDir, @"bin\64bit\obs64.exe"); }
        }

        public static bool IsInstalled
        {
            get { try { return File.Exists(ObsExe); } catch { return false; } }
        }

        private static string ConfigDir { get { return Path.Combine(ObsDir, @"config\obs-studio"); } }
        private const string ProfileName = "ReClowns";
        private const string GameSourceName = "ReClowns · Гра";
        private const string ScreenSourceName = "ReClowns · Екран";

        private static string OutDir { get { return Path.Combine(Settings.LocalDir, "obs_out"); } }

        // ================= стан =================

        private readonly Recorder _owner;
        private Settings _s;
        private Process _obs;
        private ObsSocket _ws;
        private Thread _supervisor;
        private volatile bool _stopping;
        private volatile bool _running;
        private readonly object _lock = new object();
        private string _scene;
        private DateTime _rbStarted = DateTime.MinValue;
        private int _port;
        private string _password;

        private sealed class Track
        {
            public string Spec, Title, Kind, InputName;
            public bool IsInput;
            public volatile float Level;
            public volatile int Volume = 100;
        }

        private List<Track> _tracks = new List<Track>();

        public string ActiveEncoder;
        public string ActiveCodec = "h264";
        public string LastError;
        public string Warning;

        public bool IsRunning { get { return _running; } }

        public ObsEngine(Recorder owner)
        {
            _owner = owner;
        }

        // ================= публічне керування =================

        public bool MicMutedAtStart;
        private int _trayTick;
        private Func<Settings, string> _detect;

        public void Start(Settings s, Func<Settings, string> detectEncoder)
        {
            _s = s;
            _detect = detectEncoder;
            ActiveCodec = s.Codec;
            _stopping = false;
            _supervisor = new Thread(SupervisorLoop);
            _supervisor.IsBackground = true;
            _supervisor.Name = "ReClowns OBS supervisor";
            _supervisor.Start();
        }

        public void Stop()
        {
            _stopping = true;
            Thread t = _supervisor;
            if (t != null) t.Join(15000);
            _supervisor = null;
            Shutdown();
            _running = false;
        }

        public void GetTracks(List<string> titles, List<string> kinds, List<float> levels, List<string> specs)
        {
            foreach (Track t in _tracks.ToArray())
            {
                if (specs != null) specs.Add(t.Spec);
                titles.Add(t.Title);
                kinds.Add(t.Kind);
                levels.Add(t.Level);
            }
        }

        public List<string> TrackTitles
        {
            get
            {
                List<string> r = new List<string>();
                foreach (Track t in _tracks.ToArray()) r.Add(t.Title);
                return r;
            }
        }

        // ---- гучність так само, як повзунок мікшера OBS (логарифмічна шкала, 0–100) ----
        private const double LogOffsetDb = 6.0, LogRangeDb = 96.0;
        private static readonly double LogOffsetVal = -Math.Log10(LogOffsetDb);
        private static readonly double LogRangeVal = -Math.Log10(LogRangeDb + LogOffsetDb);

        /// Позиція повзунка OBS (0..1) → дБ. 0 → тиша.
        public static double FaderToDb(double def)
        {
            if (def >= 1.0) return 0.0;
            if (def <= 0.0) return double.NegativeInfinity;
            return -(LogRangeDb + LogOffsetDb) * Math.Pow((LogRangeDb + LogOffsetDb) / LogOffsetDb, -def) + LogOffsetDb;
        }

        /// дБ → позиція повзунка OBS (0..1).
        public static double DbToFader(double db)
        {
            if (double.IsNaN(db)) return 0;
            if (db >= 0.0) return 1.0;
            if (db <= -LogRangeDb) return 0.0;
            return (-Math.Log10(-db + LogOffsetDb) - LogRangeVal) / (LogOffsetVal - LogRangeVal);
        }

        private void ApplyVolume(Track t, int faderPercent)
        {
            t.Volume = faderPercent;
            if (faderPercent <= 0) SafeRequest("SetInputVolume", Obj("inputName", t.InputName, "inputVolumeMul", 0.0));
            else SafeRequest("SetInputVolume", Obj("inputName", t.InputName, "inputVolumeDb", FaderToDb(faderPercent / 100.0)));
        }

        /// percent — позиція повзунка OBS 0–100.
        public void SetTrackVolume(string spec, int percent)
        {
            foreach (Track t in _tracks.ToArray())
                if (t.Spec == spec) ApplyVolume(t, Math.Max(0, Math.Min(100, percent)));
        }

        /// Гучність змінили в самому OBS — повідомляємо ReClowns (spec, 0–100).
        public event Action<string, int> VolumeChangedInObs;

        // ---- іконка OBS у треї ----
        private volatile bool _hideTray;
        private bool _trayHidden;

        public void SetTrayHidden(bool hide)
        {
            _hideTray = hide;
            Process p = _obs;
            if (p == null) return;
            try
            {
                if (hide) { if (Native.HideTrayIcon(p.Id)) { if (!_trayHidden) Log.Write("OBS: іконку в треї прибрано"); _trayHidden = true; } }
                else if (_trayHidden) { Native.ShowTrayIcon(p.Id); _trayHidden = false; Log.Write("OBS: іконку в треї повернуто"); }
            }
            catch
            {
            }
        }

        public void SetMicMuted(bool muted)
        {
            foreach (Track t in _tracks.ToArray())
                if (t.IsInput) SafeRequest("SetInputMute", Obj("inputName", t.InputName, "inputMuted", muted));
        }

        public void UpdateBufferLength(int seconds)
        {
            Settings s = _s;
            if (s == null) return;
            s.BufferSeconds = seconds;
            Thread t = new Thread(delegate()
            {
                try
                {
                    SafeRequest("SetProfileParameter", Obj("parameterCategory", "AdvOut", "parameterName", "RecRBTime", "parameterValue", seconds.ToString(CultureInfo.InvariantCulture)));
                    SafeRequest("SetProfileParameter", Obj("parameterCategory", "AdvOut", "parameterName", "RecRBSize", "parameterValue", RbSizeMb(s).ToString(CultureInfo.InvariantCulture)));
                    // нова довжина діє лише після перезапуску буфера
                    SafeRequest("StopReplayBuffer", null);
                    Thread.Sleep(1500);
                    SafeRequest("StartReplayBuffer", null);
                    _rbStarted = DateTime.UtcNow;
                    Log.Write("OBS: довжина буфера тепер " + seconds + " с");
                }
                catch (Exception ex)
                {
                    Log.Write("OBS: не вдалося змінити довжину буфера: " + ex.Message);
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public double BufferedSeconds
        {
            get
            {
                Settings s = _s;
                if (!_running || s == null || _rbStarted == DateTime.MinValue) return 0;
                return Math.Min((DateTime.UtcNow - _rbStarted).TotalSeconds, s.BufferSeconds);
            }
        }

        public long BufferedBytes
        {
            get
            {
                Settings s = _s;
                if (s == null) return 0;
                return (long)(BufferedSeconds * (s.BitrateMbps * 1000000.0 + _tracks.Count * s.AudioBitrateK * 1000.0) / 8);
            }
        }

        // ================= кліп =================

        private volatile bool _saving;
        public bool IsSaving { get { return _saving; } }

        private readonly object _evLock = new object();
        private string _lastReplayPath;
        private readonly AutoResetEvent _replaySaved = new AutoResetEvent(false);
        private string _lastRecordPath;
        private readonly AutoResetEvent _recordStopped = new AutoResetEvent(false);

        public void SaveClipAsync(string game, string clipsFolder)
        {
            _saving = true;
            Thread t = new Thread(delegate() { SaveClip(game, clipsFolder); });
            t.IsBackground = true;
            t.Name = "ReClowns OBS save";
            t.Start();
        }

        private void SaveClip(string game, string clipsFolder)
        {
            ClipSavedEventArgs result = new ClipSavedEventArgs();
            try
            {
                Settings s = _s;
                if (!_running || s == null) throw new Exception("Запис зараз не йде");
                result.Game = string.IsNullOrEmpty(game) ? "Desktop" : game;
                if (BufferedSeconds < 1) throw new Exception("Буфер ще порожній — зачекай кілька секунд");

                _replaySaved.Reset();
                Request("SaveReplayBuffer", null, 10000);
                if (!_replaySaved.WaitOne(30000)) throw new Exception("OBS не повідомив про збереження кліпу");
                string src;
                lock (_evLock) src = _lastReplayPath;
                if (string.IsNullOrEmpty(src) || !File.Exists(src)) throw new Exception("OBS не створив файл кліпу");

                string outPath = MoveToGameFolder(src, string.IsNullOrEmpty(clipsFolder) ? s.EffectiveClipsFolder : clipsFolder, result.Game);
                result.Path = outPath;
                result.Seconds = Clips.Mp4Duration(outPath);
                Log.Write("Кліп збережено: " + outPath + " (" + result.Seconds + " с)");
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                Log.Write("Помилка збереження кліпу: " + ex.Message);
            }
            _saving = false;
            _owner.RaiseClipSaved(result);
        }

        private static string MoveToGameFolder(string src, string clipsRoot, string game)
        {
            string outDir = Path.Combine(clipsRoot, game);
            Directory.CreateDirectory(outDir);
            string baseName = game + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            string ext = Path.GetExtension(src);
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            string outPath = Path.Combine(outDir, baseName + ext);
            for (int i = 2; File.Exists(outPath); i++) outPath = Path.Combine(outDir, baseName + " (" + i + ")" + ext);
            // OBS міг ще не відпустити файл — кілька спроб
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(src, outPath);
                    break;
                }
                catch (IOException)
                {
                    if (attempt >= 20) throw;
                    Thread.Sleep(250);
                }
            }
            return outPath;
        }

        // ================= повний запис =================

        private string _recGame, _recRoot;
        private readonly Stopwatch _recClock = new Stopwatch();
        private volatile bool _recording;

        public bool IsRecording { get { return _recording; } }
        public TimeSpan RecordingElapsed { get { return _recClock.Elapsed; } }

        public bool StartRecording(string game, string clipsFolder, out string error)
        {
            error = null;
            if (!_running) { error = "Запис зараз не йде — увімкни replay"; return false; }
            if (_recording) return true;
            try
            {
                _recGame = string.IsNullOrEmpty(game) ? "Desktop" : game;
                _recRoot = string.IsNullOrEmpty(clipsFolder) ? _s.EffectiveClipsFolder : clipsFolder;
                // тимчасовий файл запису — одразу в папці гри: після зупинки лише перейменування
                string dir = Path.Combine(_recRoot, _recGame);
                Directory.CreateDirectory(dir);
                if (SafeRequest("SetRecordDirectory", Obj("recordDirectory", dir)) == null)
                    SafeRequest("SetProfileParameter", Obj("parameterCategory", "AdvOut", "parameterName", "RecFilePath", "parameterValue", dir));
                Request("StartRecord", null, 10000);
                _recording = true;
                _recClock.Reset();
                _recClock.Start();
                Log.Write("OBS: повний запис почато (" + _recGame + ")");
                return true;
            }
            catch (Exception ex)
            {
                error = "OBS не почав запис: " + ex.Message;
                Log.Write(error);
                return false;
            }
        }

        public void StopRecording(bool wait)
        {
            if (!_recording) return;
            _recording = false;
            _recClock.Stop();
            string game = _recGame, root = _recRoot;
            ThreadStart work = delegate()
            {
                ClipSavedEventArgs result = new ClipSavedEventArgs();
                result.Game = game;
                try
                {
                    _recordStopped.Reset();
                    Dictionary<string, object> r = Request("StopRecord", null, 15000);
                    string path = Str(r, "outputPath");
                    if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    {
                        if (_recordStopped.WaitOne(20000)) lock (_evLock) path = _lastRecordPath;
                    }
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new Exception("OBS не створив файл запису");
                    Thread.Sleep(500);
                    result.Path = MoveToGameFolder(path, root, game);
                    result.Seconds = Clips.Mp4Duration(result.Path);
                    Log.Write("Повний запис збережено: " + result.Path + " (" + result.Seconds + " с)");
                }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                    Log.Write("Помилка повного запису: " + ex.Message);
                }
                _owner.RaiseRecordingSaved(result);
            };
            if (wait) work();
            else
            {
                Thread t = new Thread(work);
                t.IsBackground = true;
                t.Start();
            }
        }

        // ================= нагляд: запуск і перезапуск OBS =================

        private void SupervisorLoop()
        {
            int failures = 0;
            bool triedH264 = false;
            // яка відеокарта кодує (той самий швидкий тест, що й для вбудованого рушія)
            while (!_stopping && ActiveEncoder == null)
            {
                try { ActiveEncoder = _detect(_s); } catch (Exception ex) { Log.Write("OBS: перевірка кодувальника: " + ex.Message); }
                ActiveCodec = _s.Codec;
                if (ActiveEncoder != null) break;
                LastError = "Не знайдено апаратного кодувальника (NVIDIA / AMD / Intel). Подробиці в лозі.";
                _owner.RaiseStatusPublic();
                for (int i = 0; i < 300 && !_stopping; i++) Thread.Sleep(100);
            }
            while (!_stopping)
            {
                string err;
                if (StartSession(out err))
                {
                    failures = 0;
                    LastError = null;
                    _running = true;
                    _owner.RaiseStatusPublic();
                    Stopwatch statsClock = Stopwatch.StartNew();
                    // поки OBS живий і на зв'язку — просто стежимо
                    while (!_stopping)
                    {
                        Thread.Sleep(500);
                        bool alive;
                        try { alive = _obs != null && !_obs.HasExited; } catch { alive = false; }
                        if (!alive) { err = "OBS закрився"; break; }
                        if (_ws == null || !_ws.IsOpen) { err = "зв'язок з OBS обірвався"; break; }
                        if ((_trayTick % 2) == 0) { try { TrackForeground(); } catch (Exception ex) { Log.Write("OBS: вибір гри: " + ex.Message); } }
                        if (_hideTray && (++_trayTick % 6) == 0) SetTrayHidden(true);
                        else if (!_hideTray) _trayTick++;   // OBS/Explorer може повернути іконку — прибираємо знову
                        if (statsClock.ElapsedMilliseconds > 60000)
                        {
                            statsClock.Reset();
                            statsClock.Start();
                            LogStats();
                        }
                    }
                    _running = false;
                    if (_stopping) break;
                    Log.Write("OBS: " + err + " — перезапускаю");
                    if (_recording) { _recording = false; _recClock.Stop(); }
                    Shutdown();
                    _owner.RaiseStatusPublic();
                    Thread.Sleep(2000);
                    continue;
                }

                Shutdown();
                failures++;
                LastError = "OBS: " + err;
                Log.Write(LastError);
                _owner.RaiseStatusPublic();

                // вибраний кодек не запустився — пробуємо H.264
                if (!triedH264 && _s.Codec != "h264" && err != null && err.Contains("буфер"))
                {
                    triedH264 = true;
                    Warning = Recorder.CodecTitle(_s.Codec) + " не запустився в OBS — пишу в H.264. Причина в лозі.";
                    _owner.RaiseNotice(Warning);
                    _s.Codec = "h264";
                    ActiveCodec = "h264";
                    continue;
                }
                if (failures == 3) _owner.RaiseNotice("OBS не запускається. Продовжую пробувати; подробиці — у лозі.");
                for (int i = 0; i < Math.Min(30, 3 * failures) * 10 && !_stopping; i++) Thread.Sleep(100);
            }
        }

        private bool StartSession(out string error)
        {
            error = null;
            try
            {
                if (!IsInstalled) { error = "OBS не знайдено (" + ObsExe + "). Запусти build.cmd — він завантажить OBS."; return false; }
                Settings s = _s;
                Directory.CreateDirectory(OutDir);

                Random rnd = new Random();
                _port = 4460 + rnd.Next(0, 500);
                _password = Guid.NewGuid().ToString("N");

                int baseW, baseH, outW, outH;
                CanvasSize(s, out baseW, out baseH, out outW, out outH);
                PrepareTracks(s);
                WriteConfig(s, baseW, baseH, outW, outH);

                // --- запуск OBS ---
                string args = "--portable --multi --minimize-to-tray --disable-updater --disable-missing-files-check"
                    + " --profile \"" + ProfileName + "\" --collection \"" + ProfileName + "\""
                    + " --websocket_port " + _port + " --websocket_password " + _password + " --websocket_ipv4_only";
                ProcessStartInfo psi = new ProcessStartInfo(ObsExe, args);
                psi.WorkingDirectory = Path.GetDirectoryName(ObsExe);   // OBS шукає свої файли відносно робочої папки
                psi.UseShellExecute = false;
                Log.Write("OBS: запуск (" + baseW + "x" + baseH + (outW != baseW ? " → " + outW + "x" + outH : "") + ", " + s.Fps + " fps, "
                    + EncoderId(ActiveEncoder, s.Codec) + ", " + s.BitrateMbps + " Мбіт/с, буфер " + s.BufferSeconds + " с, доріжок звуку " + _tracks.Count + ")");
                _obs = Process.Start(psi);
                Native.AttachToKillJob(_obs.Handle);
                try { _obs.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }

                // --- зв'язок ---
                _ws = new ObsSocket();
                _ws.EventReceived += OnEvent;
                Stopwatch sw = Stopwatch.StartNew();
                string lastErr = null;
                while (true)
                {
                    if (_stopping) { error = "зупинено"; return false; }
                    if (_obs.HasExited) { error = "OBS закрився одразу після запуску (код " + _obs.ExitCode + "). Лог OBS: " + Path.Combine(ConfigDir, "logs"); return false; }
                    if (_ws.Connect(_port, _password, out lastErr)) break;
                    if (sw.ElapsedMilliseconds > 45000) { error = "не вдалося підключитися до OBS: " + lastErr; return false; }
                    Thread.Sleep(700);
                }
                Log.Write("OBS підключено (" + _ws.ObsVersion + ")");

                BuildScene(s, baseW, baseH);
                Thread.Sleep(300);

                Request("StartReplayBuffer", null, 10000);
                // переконуємось, що буфер справді пішов (якщо кодувальник не стартував, OBS його вимкне)
                bool active = false;
                for (int i = 0; i < 12 && !active; i++)
                {
                    Thread.Sleep(500);
                    Dictionary<string, object> st = SafeRequest("GetReplayBufferStatus", null);
                    active = st != null && Bool(st, "outputActive");
                }
                if (!active) { error = "OBS не зміг запустити буфер (" + EncoderId(ActiveEncoder, s.Codec) + "). Подробиці в лозі OBS: " + Path.Combine(ConfigDir, "logs"); return false; }
                _rbStarted = DateTime.UtcNow;
                Log.Write("OBS: буфер працює");
                _trayHidden = false;
                if (_hideTray) SetTrayHidden(true);
                if (MicMutedAtStart) SetMicMuted(true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private void Shutdown()
        {
            ObsSocket ws = _ws;
            _ws = null;
            Process p = _obs;
            _obs = null;
            if (ws != null)
            {
                try
                {
                    if (ws.IsOpen)
                    {
                        try { ws.Request("StopReplayBuffer", null, 3000); } catch { }
                        if (_recording) { try { ws.Request("StopRecord", null, 5000); } catch { } }
                    }
                }
                catch
                {
                }
                ws.Close();
            }
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        Native.CloseProcessWindows(p.Id);   // акуратне закриття — інакше наступного разу OBS спитає про «безпечний режим»
                        if (!p.WaitForExit(10000)) { p.Kill(); p.WaitForExit(3000); }
                    }
                }
                catch
                {
                }
                try { p.Dispose(); } catch { }
            }
            _rbStarted = DateTime.MinValue;
        }

        // ================= конфіг OBS =================

        private static void CanvasSize(Settings s, out int baseW, out int baseH, out int outW, out int outH)
        {
            baseW = 1920; baseH = 1080;
            try
            {
                System.Windows.Forms.Screen[] sc = System.Windows.Forms.Screen.AllScreens;
                if (sc.Length > 0)
                {
                    System.Drawing.Rectangle b = sc[Math.Max(0, Math.Min(s.Monitor, sc.Length - 1))].Bounds;
                    baseW = b.Width; baseH = b.Height;
                }
            }
            catch
            {
            }
            outW = baseW; outH = baseH;
            int tw, th;
            if (Recorder.TargetSize(s, out tw, out th) && th < baseH) { outW = tw; outH = th; }
        }

        /// Папка, куди OBS пише кліпи й записи: корінь папки кліпів (той самий диск, що й готові файли).
        private static string RecordRoot(Settings s)
        {
            string root = s.EffectiveClipsFolder;
            try { Directory.CreateDirectory(root); return root; }
            catch { Directory.CreateDirectory(OutDir); return OutDir; }
        }

        private static int RbSizeMb(Settings s)
        {
            double mb = s.BufferSeconds * (s.BitrateMbps * 1.6 + 2.0) / 8.0;
            return Math.Max(512, (int)Math.Ceiling(mb * 1.3));
        }

        /// ID кодувальника OBS для відеокарти й кодека.
        public static string EncoderId(string encoder, string codec)
        {
            switch (encoder)
            {
                case "nvenc": return codec == "av1" ? "obs_nvenc_av1_tex" : codec == "hevc" ? "obs_nvenc_hevc_tex" : "obs_nvenc_h264_tex";
                case "amf": return codec == "av1" ? "av1_texture_amf" : codec == "hevc" ? "h265_texture_amf" : "h264_texture_amf";
                case "qsv": return codec == "av1" ? "obs_qsv11_av1" : codec == "hevc" ? "obs_qsv11_hevc" : "obs_qsv11_v2";
            }
            return "obs_x264";
        }

        private string EncoderSettingsJson(Settings s)
        {
            int kbps = s.BitrateMbps * 1000;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["bitrate"] = kbps;
            d["keyint_sec"] = 1;   // ключовий кадр щосекунди — кліп ріжеться точніше
            switch (ActiveEncoder)
            {
                case "nvenc":
                    d["rate_control"] = "vbr";
                    d["max_bitrate"] = (int)(kbps * 1.5);
                    d["preset"] = s.EncoderPreset == "fast" ? "p3" : s.EncoderPreset == "quality" ? "p6" : "p5";
                    d["tune"] = "hq";
                    d["multipass"] = "qres";
                    break;
                case "amf":
                    d["rate_control"] = "CBR";
                    d["preset"] = s.EncoderPreset == "fast" ? "speed" : s.EncoderPreset == "quality" ? "quality" : "balanced";
                    break;
                case "qsv":
                    d["rate_control"] = "CBR";
                    d["max_bitrate"] = (int)(kbps * 1.5);
                    d["target_usage"] = s.EncoderPreset == "fast" ? "TU7" : s.EncoderPreset == "quality" ? "TU2" : "TU4";
                    break;
                default:
                    d["rate_control"] = "CBR";
                    d["preset"] = "veryfast";
                    break;
            }
            return new JavaScriptSerializer().Serialize(d);
        }

        private static void WriteIni(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(true));   // OBS читає ini у UTF-8 з BOM
        }

        private void WriteConfig(Settings s, int baseW, int baseH, int outW, int outH)
        {
            Directory.CreateDirectory(ConfigDir);
            // портативний режим (і про всяк випадок прапорець --portable)
            try { File.WriteAllText(Path.Combine(ObsDir, "portable_mode.txt"), ""); } catch { }

            // «аварійний» прапорець від попереднього запуску — інакше OBS спитає про безпечний режим
            try
            {
                string sentinel = Path.Combine(ConfigDir, ".sentinel");
                if (Directory.Exists(sentinel))
                    foreach (string f in Directory.GetFiles(sentinel)) { try { File.Delete(f); } catch { } }
            }
            catch
            {
            }

            // global.ini / user.ini: без майстра першого запуску, без питань при виході, у трей
            string general = "[General]\r\nFirstRun=true\r\nConfirmOnExit=false\r\nEnableAutoUpdates=false\r\nWarnBeforeStartingStream=false\r\nWarnBeforeStoppingStream=false\r\nWarnBeforeStoppingRecord=false\r\n"
                + "\r\n[BasicWindow]\r\nSysTrayEnabled=true\r\nSysTrayWhenStarted=true\r\nSysTrayMinimizeToTray=true\r\nShowTransitions=false\r\n"
                + "\r\n[Basic]\r\nProfile=" + ProfileName + "\r\nProfileDir=" + ProfileName + "\r\nSceneCollection=" + ProfileName + "\r\nSceneCollectionFile=" + ProfileName + "\r\n";
            WriteIni(Path.Combine(ConfigDir, "user.ini"), general);
            string globalPath = Path.Combine(ConfigDir, "global.ini");
            if (!File.Exists(globalPath)) WriteIni(globalPath, general);

            // профіль
            string profDir = Path.Combine(ConfigDir, @"basic\profiles\" + ProfileName);
            int tracksMask = 0;
            StringBuilder names = new StringBuilder();
            List<string> fileTracks = FileTrackNames();
            for (int i = 0; i < fileTracks.Count && i < 6; i++)
            {
                tracksMask |= 1 << i;
                names.Append("Track").Append(i + 1).Append("Name=").Append(fileTracks[i].Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
                names.Append("Track").Append(i + 1).Append("Bitrate=").Append(s.AudioBitrateK).Append("\r\n");
            }
            if (tracksMask == 0) tracksMask = 1;

            StringBuilder ini = new StringBuilder();
            ini.Append("[General]\r\nName=").Append(ProfileName).Append("\r\n\r\n");
            ini.Append("[Output]\r\nMode=Advanced\r\nFilenameFormatting=ReClowns %CCYY-%MM-%DD %hh-%mm-%ss\r\nOverwriteIfExists=false\r\nDelayEnable=false\r\nReconnect=false\r\n\r\n");
            // OBS пише файли одразу на диск папки кліпів — потім лише перейменування, без копіювання між дисками
            ini.Append("[AdvOut]\r\nRecType=Standard\r\nRecFilePath=").Append(RecordRoot(s)).Append("\r\n");
            ini.Append("RecFormat2=mp4\r\nRecFormat=mp4\r\n");
            ini.Append("RecEncoder=").Append(EncoderId(ActiveEncoder, s.Codec)).Append("\r\n");
            ini.Append("RecAudioEncoder=ffmpeg_aac\r\n");
            ini.Append("RecTracks=").Append(tracksMask).Append("\r\n");
            ini.Append("RecRB=true\r\nRecRBTime=").Append(s.BufferSeconds).Append("\r\nRecRBSize=").Append(RbSizeMb(s)).Append("\r\n");
            ini.Append("RecRBPrefix=Replay\r\nRecSplitFile=false\r\nRecUseRescale=false\r\n");
            ini.Append("Encoder=").Append(EncoderId(ActiveEncoder, s.Codec)).Append("\r\n");
            ini.Append(names);
            ini.Append("\r\n[Video]\r\nBaseCX=").Append(baseW).Append("\r\nBaseCY=").Append(baseH)
               .Append("\r\nOutputCX=").Append(outW).Append("\r\nOutputCY=").Append(outH)
               .Append("\r\nFPSType=1\r\nFPSInt=").Append(s.Fps)
               .Append("\r\nScaleType=bicubic\r\nColorFormat=NV12\r\nColorSpace=709\r\nColorRange=Partial\r\n\r\n");
            ini.Append("[Audio]\r\nSampleRate=48000\r\nChannelSetup=Stereo\r\n");
            // глобальні пристрої OBS вимкнені — звук додаємо самі, по доріжках
            ini.Append("DesktopDevice1=disabled\r\nDesktopDevice2=disabled\r\nAuxDevice1=disabled\r\nAuxDevice2=disabled\r\nAuxDevice3=disabled\r\nAuxDevice4=disabled\r\n");
            WriteIni(Path.Combine(profDir, "basic.ini"), ini.ToString());
            File.WriteAllText(Path.Combine(profDir, "recordEncoder.json"), EncoderSettingsJson(s), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(profDir, "streamEncoder.json"), EncoderSettingsJson(s), new UTF8Encoding(false));

            // сцену щоразу будуємо з нуля через websocket
            try
            {
                string scenes = Path.Combine(ConfigDir, @"basic\scenes");
                if (Directory.Exists(scenes))
                    foreach (string f in Directory.GetFiles(scenes, ProfileName + ".json*")) { try { File.Delete(f); } catch { } }
            }
            catch
            {
            }

            // obs-websocket
            Dictionary<string, object> wsCfg = new Dictionary<string, object>();
            wsCfg["alerts_enabled"] = false;
            wsCfg["auth_required"] = true;
            wsCfg["first_load"] = false;
            wsCfg["server_enabled"] = true;
            wsCfg["server_password"] = _password;
            wsCfg["server_port"] = _port;
            string wsDir = Path.Combine(ConfigDir, @"plugin_config\obs-websocket");
            Directory.CreateDirectory(wsDir);
            File.WriteAllText(Path.Combine(wsDir, "config.json"), new JavaScriptSerializer().Serialize(wsCfg), new UTF8Encoding(false));
        }

        // ================= доріжки звуку =================

        private void PrepareTracks(Settings s)
        {
            List<Track> list = new List<Track>();
            int n = 0;
            foreach (string spec in s.Audio)
            {
                if (spec.StartsWith("appx:", StringComparison.Ordinal))
                {
                    Warning = "«Усе, крім програми» в OBS-рушії не працює — цю доріжку пропущено.";
                    Log.Write(Warning);
                    continue;
                }
                Track t = new Track();
                t.Spec = spec;
                t.Title = AudioDevices.Describe(spec);
                t.Kind = spec.Substring(0, spec.IndexOf(':') > 0 ? spec.IndexOf(':') : spec.Length);
                t.IsInput = spec.StartsWith("in:", StringComparison.Ordinal);
                n++;
                t.InputName = "A" + n + " · " + t.Title;
                list.Add(t);
            }
            string mode = s.AudioOutput ?? "separate";
            int max = mode == "both" ? 5 : 6;   // в OBS максимум 6 доріжок у файлі
            if (list.Count > max)
            {
                Warning = "OBS пише максимум " + max + " доріжок звуку — зайві пропущено.";
                Log.Write(Warning);
                list.RemoveRange(max, list.Count - max);
            }
            _tracks = list;
        }

        /// Назви доріжок у файлі (з урахуванням режиму «окремо / разом»).
        private List<string> FileTrackNames()
        {
            List<string> r = new List<string>();
            string mode = _s.AudioOutput ?? "separate";
            if (_tracks.Count > 1 && (mode == "mixed" || mode == "both")) r.Add("Усе разом");
            if (_tracks.Count <= 1 || mode != "mixed")
                foreach (Track t in _tracks) r.Add(t.Title);
            return r;
        }

        /// Які доріжки OBS (1..6) отримують звук з джерела i.
        private Dictionary<string, object> MixersFor(int index)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            for (int k = 1; k <= 6; k++) d[k.ToString(CultureInfo.InvariantCulture)] = false;
            string mode = _s.AudioOutput ?? "separate";
            if (_tracks.Count <= 1) d["1"] = true;
            else if (mode == "mixed") d["1"] = true;
            else if (mode == "both") { d["1"] = true; d[(index + 2).ToString(CultureInfo.InvariantCulture)] = true; }
            else d[(index + 1).ToString(CultureInfo.InvariantCulture)] = true;
            return d;
        }

        // ================= сцена =================

        private void BuildScene(Settings s, int baseW, int baseH)
        {
            Dictionary<string, object> sl = Request("GetSceneList", null, 5000);
            _scene = Str(sl, "currentProgramSceneName");
            if (string.IsNullOrEmpty(_scene)) throw new Exception("OBS не повернув сцену");

            // прибираємо все, що могло лишитися
            Dictionary<string, object> il = SafeRequest("GetInputList", null);
            if (il != null && il.ContainsKey("inputs"))
            {
                foreach (object o in (IEnumerable)il["inputs"])
                {
                    Dictionary<string, object> inp = o as Dictionary<string, object>;
                    if (inp == null) continue;
                    string name = Str(inp, "inputName");
                    if (!string.IsNullOrEmpty(name)) SafeRequest("RemoveInput", Obj("inputName", name));
                }
            }

            // екран (знизу) — робочий стіл, вікна, ігри без повноекранного режиму
            string monitorId = Native.MonitorDeviceId(s.Monitor);
            Dictionary<string, object> mon = Obj("monitor_id", monitorId, "capture_cursor", true, "method", 0);
            Dictionary<string, object> r1 = Request("CreateInput", Obj("sceneName", _scene, "inputName", ScreenSourceName, "inputKind", "monitor_capture", "inputSettings", mon, "sceneItemEnabled", true), 10000);
            FitToCanvas(Int(r1, "sceneItemId"), baseW, baseH);

            // гра (зверху) — Game Capture будь-якої повноекранної гри
            // Game Capture — лише конкретної гри, яка зараз активна (ReClowns сам підставляє її, див. TrackForeground).
            // Режим «будь-яка повноекранна програма» міг «прилипнути» до Telegram чи браузера, і в кліпі був не той екран.
            Dictionary<string, object> game = Obj("capture_mode", "window", "window", "", "priority", 2, "capture_cursor", true, "allow_transparency", false,
                "anti_cheat_hook", true, "capture_overlays", false, "limit_framerate", false);
            Dictionary<string, object> r2 = Request("CreateInput", Obj("sceneName", _scene, "inputName", GameSourceName, "inputKind", "game_capture", "inputSettings", game, "sceneItemEnabled", false), 10000);
            _gameItemId = Int(r2, "sceneItemId");
            _gameEnabled = false;
            _gameTarget = null;
            FitToCanvas(_gameItemId, baseW, baseH);

            // звук
            for (int i = 0; i < _tracks.Count; i++)
            {
                Track t = _tracks[i];
                string kind;
                Dictionary<string, object> cfg = new Dictionary<string, object>();
                string spec = t.Spec;
                if (spec.StartsWith("out:", StringComparison.Ordinal)) { kind = "wasapi_output_capture"; cfg["device_id"] = spec.Substring(4); }
                else if (spec.StartsWith("in:", StringComparison.Ordinal)) { kind = "wasapi_input_capture"; cfg["device_id"] = spec.Substring(3); }
                else if (spec.StartsWith("app:", StringComparison.Ordinal))
                {
                    kind = "wasapi_process_output_capture";
                    cfg["window"] = "::" + spec.Substring(4).Replace(":", "#3A");   // «заголовок:клас:exe», шукаємо за exe
                    cfg["priority"] = 2;
                }
                else continue;
                try
                {
                    Request("CreateInput", Obj("sceneName", _scene, "inputName", t.InputName, "inputKind", kind, "inputSettings", cfg, "sceneItemEnabled", true), 10000);
                    SafeRequest("SetInputAudioTracks", Obj("inputName", t.InputName, "inputAudioTracks", MixersFor(i)));
                    ApplyVolume(t, s.GetObsVolume(t.Spec));
                    SafeRequest("SetInputAudioMonitorType", Obj("inputName", t.InputName, "monitorType", "OBS_MONITORING_TYPE_NONE"));
                }
                catch (Exception ex)
                {
                    Log.Write("OBS: не вдалося додати звук «" + t.Title + "»: " + ex.Message);
                }
            }
            Log.Write("OBS: сцена готова (екран " + monitorId + ", Game Capture, звук: " + _tracks.Count + ")");
        }

        // ================= яку гру захоплювати =================

        private int _gameItemId;
        private bool _gameEnabled;
        private string _gameTarget;
        private static readonly string OwnExe = Path.GetFileName(System.Windows.Forms.Application.ExecutablePath).ToLowerInvariant();

        private static string EncodeWindowPart(string s)
        {
            return (s ?? "").Replace("#", "#22").Replace(":", "#3A");
        }

        /// Раз на секунду: якщо активне вікно — гра на моніторі, що записується, Game Capture захоплює саме її.
        /// Інакше Game Capture вимикається, і в кліп іде те, що реально на екрані (Display Capture).
        private void TrackForeground()
        {
            if (_gameItemId <= 0 || _scene == null) return;
            ForegroundInfo fg = GameDetect.CaptureForeground();
            if (fg == null || string.IsNullOrEmpty(fg.ExePath)) return;
            string exeName = Path.GetFileName(fg.ExePath);
            string exe = exeName.ToLowerInvariant();
            if (exe == OwnExe || exe == "obs64.exe") return;   // оверлей ReClowns або сам OBS — нічого не міняємо

            bool onRecordedScreen = true;
            try
            {
                System.Windows.Forms.Screen[] sc = System.Windows.Forms.Screen.AllScreens;
                if (sc.Length > 1 && fg.ScreenDevice != null)
                    onRecordedScreen = fg.ScreenDevice == sc[Math.Max(0, Math.Min(_s.Monitor, sc.Length - 1))].DeviceName;
            }
            catch
            {
            }

            bool game = onRecordedScreen && GameDetect.LooksLikeGame(fg, _s);
            if (game)
            {
                if (exe != _gameTarget)
                {
                    string window = EncodeWindowPart(fg.WindowTitle) + ":" + EncodeWindowPart(fg.WindowClass) + ":" + EncodeWindowPart(exeName);
                    if (SafeRequest("SetInputSettings", Obj("inputName", GameSourceName, "inputSettings", Obj("capture_mode", "window", "window", window, "priority", 2), "overlay", true)) != null)
                    {
                        _gameTarget = exe;
                        Log.Write("OBS: захоплення гри → " + exeName);
                    }
                }
                if (!_gameEnabled && SafeRequest("SetSceneItemEnabled", Obj("sceneName", _scene, "sceneItemId", _gameItemId, "sceneItemEnabled", true)) != null)
                    _gameEnabled = true;
            }
            else if (_gameEnabled)
            {
                // активна звичайна програма — пишемо екран як є
                if (SafeRequest("SetSceneItemEnabled", Obj("sceneName", _scene, "sceneItemId", _gameItemId, "sceneItemEnabled", false)) != null)
                    _gameEnabled = false;
            }
        }

        private void FitToCanvas(int itemId, int w, int h)
        {
            if (itemId <= 0) return;
            Dictionary<string, object> tr = Obj("positionX", 0, "positionY", 0, "alignment", 5,
                "boundsType", "OBS_BOUNDS_SCALE_INNER", "boundsAlignment", 0, "boundsWidth", (double)w, "boundsHeight", (double)h);
            SafeRequest("SetSceneItemTransform", Obj("sceneName", _scene, "sceneItemId", itemId, "sceneItemTransform", tr));
        }

        // ================= події OBS =================

        private void OnEvent(string type, Dictionary<string, object> data)
        {
            try
            {
                switch (type)
                {
                    case "InputVolumeMeters":
                        if (data != null && data.ContainsKey("inputs"))
                        {
                            Dictionary<string, float> levels = new Dictionary<string, float>();
                            foreach (object o in (IEnumerable)data["inputs"])
                            {
                                Dictionary<string, object> inp = o as Dictionary<string, object>;
                                if (inp == null) continue;
                                float peak = 0;
                                object lv;
                                if (inp.TryGetValue("inputLevelsMul", out lv) && lv is IEnumerable)
                                    foreach (object ch in (IEnumerable)lv)
                                    {
                                        object[] arr = ch as object[];
                                        if (arr != null && arr.Length > 1) peak = Math.Max(peak, (float)ToDouble(arr[1]));
                                    }
                                levels[Str(inp, "inputName")] = Math.Min(1f, peak);
                            }
                            foreach (Track t in _tracks.ToArray())
                            {
                                float v;
                                t.Level = levels.TryGetValue(t.InputName, out v) ? v : 0f;
                            }
                        }
                        break;
                    case "InputVolumeChanged":
                        {
                            string name = Str(data, "inputName");
                            double db = ToDouble(Get(data, "inputVolumeDb"));
                            object mulObj = Get(data, "inputVolumeMul");
                            if (mulObj != null && ToDouble(mulObj) <= 0) db = double.NegativeInfinity;
                            int pct = (int)Math.Round(DbToFader(db) * 100);
                            foreach (Track t in _tracks.ToArray())
                            {
                                if (t.InputName != name || t.Volume == pct) continue;   // своє ж відлуння — пропускаємо
                                t.Volume = pct;
                                if (_s != null) _s.ObsVolume[t.Spec] = pct;
                                Action<string, int> h = VolumeChangedInObs;
                                if (h != null) h(t.Spec, pct);
                            }
                        }
                        break;
                    case "ReplayBufferSaved":
                        lock (_evLock) _lastReplayPath = Str(data, "savedReplayPath");
                        _replaySaved.Set();
                        break;
                    case "RecordStateChanged":
                        if (Str(data, "outputState") == "OBS_WEBSOCKET_OUTPUT_STOPPED")
                        {
                            lock (_evLock) _lastRecordPath = Str(data, "outputPath");
                            _recordStopped.Set();
                        }
                        break;
                    case "ReplayBufferStateChanged":
                        Log.Write("OBS: буфер — " + Str(data, "outputState"));
                        break;
                    case "ExitStarted":
                        Log.Write("OBS: закривається");
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Write("OBS: помилка обробки події " + type + ": " + ex.Message);
            }
        }

        private void LogStats()
        {
            Dictionary<string, object> st = SafeRequest("GetStats", null);
            if (st == null) return;
            Log.Write("OBS статистика: " + ToDouble(Get(st, "activeFps")).ToString("0.0", CultureInfo.InvariantCulture) + " fps, пропущено при рендері "
                + Get(st, "renderSkippedFrames") + "/" + Get(st, "renderTotalFrames") + ", при кодуванні " + Get(st, "outputSkippedFrames") + "/" + Get(st, "outputTotalFrames")
                + ", CPU " + ToDouble(Get(st, "cpuUsage")).ToString("0.0", CultureInfo.InvariantCulture) + "%");
        }

        // ================= запити =================

        private Dictionary<string, object> Request(string type, Dictionary<string, object> data, int timeoutMs)
        {
            ObsSocket ws = _ws;
            if (ws == null || !ws.IsOpen) throw new Exception("OBS не на зв'язку");
            return ws.Request(type, data, timeoutMs);
        }

        private Dictionary<string, object> SafeRequest(string type, Dictionary<string, object> data)
        {
            try { return Request(type, data, 5000); }
            catch (Exception ex)
            {
                Log.Write("OBS: " + type + " — " + ex.Message);
                return null;
            }
        }

        // ================= дрібні помічники JSON =================

        internal static Dictionary<string, object> Obj(params object[] kv)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        internal static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        internal static string Str(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            return v == null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        internal static bool Bool(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            return v is bool && (bool)v;
        }

        internal static int Int(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            try { return v == null ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        internal static double ToDouble(object v)
        {
            try { return v == null ? 0 : Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }
    }

    /// Мінімальний клієнт obs-websocket v5 (протокол JSON поверх WebSocket).
    internal sealed class ObsSocket
    {
        private ClientWebSocket _ws;
        private Thread _reader;
        private readonly object _sendLock = new object();
        private readonly Dictionary<string, PendingRequest> _pending = new Dictionary<string, PendingRequest>();
        private int _nextId;
        private volatile bool _identified;
        public string ObsVersion = "?";

        public event Action<string, Dictionary<string, object>> EventReceived;

        private sealed class PendingRequest
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public Dictionary<string, object> Response;
        }

        public bool IsOpen
        {
            get { ClientWebSocket ws = _ws; return ws != null && ws.State == WebSocketState.Open && _identified; }
        }

        // підписки: General (1) + Inputs (8) + Outputs (64) + InputVolumeMeters (65536)
        private const int Subscriptions = 1 | 8 | 64 | 65536;

        public bool Connect(int port, string password, out string error)
        {
            error = null;
            try
            {
                ClientWebSocket ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("obswebsocket.json");
                ws.ConnectAsync(new Uri("ws://127.0.0.1:" + port), CancellationToken.None).Wait(5000);
                if (ws.State != WebSocketState.Open) { error = "немає з'єднання"; try { ws.Dispose(); } catch { } return false; }

                // Hello
                Dictionary<string, object> hello = ReceiveMessage(ws, 10000);
                if (hello == null || ObsEngine.Int(hello, "op") != 0) { error = "OBS не привітався"; ws.Dispose(); return false; }
                Dictionary<string, object> hd = ObsEngine.Get(hello, "d") as Dictionary<string, object>;
                ObsVersion = "obs-websocket " + ObsEngine.Str(hd, "obsWebSocketVersion");
                Dictionary<string, object> ident = ObsEngine.Obj("rpcVersion", 1, "eventSubscriptions", Subscriptions);
                Dictionary<string, object> auth = ObsEngine.Get(hd, "authentication") as Dictionary<string, object>;
                if (auth != null)
                    ident["authentication"] = AuthString(password, ObsEngine.Str(auth, "salt"), ObsEngine.Str(auth, "challenge"));
                SendRaw(ws, ObsEngine.Obj("op", 1, "d", ident));

                Dictionary<string, object> identified = ReceiveMessage(ws, 10000);
                if (identified == null || ObsEngine.Int(identified, "op") != 2) { error = "OBS не прийняв пароль"; ws.Dispose(); return false; }

                _ws = ws;
                _identified = true;
                _reader = new Thread(ReadLoop);
                _reader.IsBackground = true;
                _reader.Name = "ReClowns OBS socket";
                _reader.Start();
                return true;
            }
            catch (Exception ex)
            {
                Exception e = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                error = e.Message;
                return false;
            }
        }

        private static string AuthString(string password, string salt, string challenge)
        {
            using (SHA256 sha = SHA256.Create())
            {
                string secret = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(password + salt)));
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(secret + challenge)));
            }
        }

        public void Close()
        {
            _identified = false;
            ClientWebSocket ws = _ws;
            _ws = null;
            if (ws != null)
            {
                try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(1500); } catch { }
                try { ws.Dispose(); } catch { }
            }
            lock (_pending)
            {
                foreach (PendingRequest p in _pending.Values) p.Done.Set();
                _pending.Clear();
            }
        }

        public Dictionary<string, object> Request(string type, Dictionary<string, object> data, int timeoutMs)
        {
            ClientWebSocket ws = _ws;
            if (ws == null) throw new Exception("OBS не на зв'язку");
            string id = "r" + Interlocked.Increment(ref _nextId);
            PendingRequest pr = new PendingRequest();
            lock (_pending) _pending[id] = pr;
            try
            {
                Dictionary<string, object> d = ObsEngine.Obj("requestType", type, "requestId", id);
                if (data != null) d["requestData"] = data;
                SendRaw(ws, ObsEngine.Obj("op", 6, "d", d));
                if (!pr.Done.WaitOne(timeoutMs)) throw new Exception("OBS не відповів на " + type);
                Dictionary<string, object> resp = pr.Response;
                if (resp == null) throw new Exception("зв'язок з OBS обірвався");
                Dictionary<string, object> status = ObsEngine.Get(resp, "requestStatus") as Dictionary<string, object>;
                if (status != null && !ObsEngine.Bool(status, "result"))
                    throw new Exception(type + ": " + ObsEngine.Str(status, "comment") + " (код " + ObsEngine.Str(status, "code") + ")");
                Dictionary<string, object> rd = ObsEngine.Get(resp, "responseData") as Dictionary<string, object>;
                return rd ?? new Dictionary<string, object>();
            }
            finally
            {
                lock (_pending) _pending.Remove(id);
            }
        }

        private void SendRaw(ClientWebSocket ws, Dictionary<string, object> msg)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Serializer().Serialize(msg));
            lock (_sendLock)
            {
                ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).Wait(5000);
            }
        }

        private static JavaScriptSerializer Serializer()
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = 16 * 1024 * 1024;
            return js;
        }

        private static Dictionary<string, object> ReceiveMessage(ClientWebSocket ws, int timeoutMs)
        {
            byte[] buf = new byte[64 * 1024];
            MemoryStream ms = new MemoryStream();
            while (true)
            {
                System.Threading.Tasks.Task<WebSocketReceiveResult> t = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                if (timeoutMs > 0) { if (!t.Wait(timeoutMs)) return null; }
                else t.Wait();
                WebSocketReceiveResult r = t.Result;
                if (r.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buf, 0, r.Count);
                if (r.EndOfMessage) break;
            }
            string json = Encoding.UTF8.GetString(ms.ToArray());
            return Serializer().DeserializeObject(json) as Dictionary<string, object>;
        }

        private void ReadLoop()
        {
            try
            {
                while (true)
                {
                    ClientWebSocket ws = _ws;
                    if (ws == null || ws.State != WebSocketState.Open) break;
                    Dictionary<string, object> msg = ReceiveMessage(ws, 0);
                    if (msg == null) break;
                    int op = ObsEngine.Int(msg, "op");
                    Dictionary<string, object> d = ObsEngine.Get(msg, "d") as Dictionary<string, object>;
                    if (op == 7)
                    {
                        string id = ObsEngine.Str(d, "requestId");
                        PendingRequest pr;
                        lock (_pending) _pending.TryGetValue(id ?? "", out pr);
                        if (pr != null) { pr.Response = d; pr.Done.Set(); }
                    }
                    else if (op == 5)
                    {
                        Action<string, Dictionary<string, object>> h = EventReceived;
                        if (h != null) h(ObsEngine.Str(d, "eventType"), ObsEngine.Get(d, "eventData") as Dictionary<string, object>);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_identified) Log.Write("OBS: зв'язок обірвався: " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
            }
            _identified = false;
            lock (_pending)
            {
                foreach (PendingRequest p in _pending.Values) p.Done.Set();
            }
        }
    }
}
