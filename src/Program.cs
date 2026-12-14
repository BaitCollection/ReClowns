// ReClowns — програма в треї: меню, гаряча клавіша, сповіщення.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ReClowns
{
    internal static class Program
    {
        public const string AppName = "ReClowns";
        public const string Version = "0.11.5";

        [STAThread]
        private static void Main()
        {
            bool created;
            using (Mutex m = new Mutex(true, "ReClowns_single_instance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("ReClowns уже запущено — він у треї біля годинника.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                try { Native.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log.Write("UI: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log.Write("Crash: " + e.ExceptionObject); };
                Log.Write("===== ReClowns " + Version + " запущено =====");
                Application.Run(new TrayApp());
            }
        }
    }

    internal sealed class TrayApp : ApplicationContext, IAppHost
    {
        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _menu;
        private readonly HotkeyManager _hotkeys;
        private OverlayForm _overlay;
        private RecordingDot _dot;
        private readonly Recorder _recorder = new Recorder();
        private readonly SynchronizationContext _ui;
        private Settings _settings;
        private string _lastClip;
        private Icon _iconOn, _iconOff;

        public TrayApp()
        {
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _settings = Settings.Load();

            _iconOn = MakeIcon(true);
            _iconOff = MakeIcon(false);

            _menu = new ContextMenuStrip();
            _menu.Opening += delegate { BuildMenu(); };

            _tray = new NotifyIcon();
            _tray.Icon = _iconOff;
            _tray.Text = "ReClowns";
            _tray.ContextMenuStrip = _menu;
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ToggleOverlay(); };
            _tray.BalloonTipClicked += delegate
            {
                if (_lastClip != null && File.Exists(_lastClip)) Process.Start("explorer.exe", "/select,\"" + _lastClip + "\"");
            };

            Theme.Accent = _settings.Accent;
            Theme.ApplyPanelColor(_settings.Panel);
            ToastForm.HideFromCapture = _settings.ToastHideFromCapture;
            _recorder.AudioOutputMode = _settings.AudioOutput;
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) Native.UseFineTimerSelf();
            _hotkeys = new HotkeyManager();
            _hotkeys.Pressed += OnHotkey;
            _hotkeys.Apply(_settings);

            _recorder.StatusChanged += delegate { _ui.Post(delegate { UpdateStatus(); }, null); };
            _recorder.ClipSaved += delegate(object s, ClipSavedEventArgs e) { _ui.Post(delegate { OnClipSaved(e); }, null); };
            _recorder.RecordingSaved += delegate(object s, ClipSavedEventArgs e) { _ui.Post(delegate { OnRecordingSaved(e); }, null); };
            _recorder.Notice += delegate(object s, string text) { _ui.Post(delegate { ToastForm.Show("ReClowns", text, ToastForm.Kind.Error, 8000); }, null); };
            _recorder.ObsVolumeChanged += delegate(string spec, int pct)
            {
                _ui.Post(delegate
                {
                    if (pct == 100) _settings.ObsVolume.Remove(spec); else _settings.ObsVolume[spec] = pct;
                    // збереження й оновлення оверлею — з невеликою затримкою, поки в OBS тягнуть повзунок
                    if (_volumeTimer == null)
                    {
                        _volumeTimer = new System.Windows.Forms.Timer();
                        _volumeTimer.Interval = 500;
                        _volumeTimer.Tick += delegate
                        {
                            _volumeTimer.Stop();
                            _settings.Save();
                            if (_overlay != null && !_overlay.IsDisposed) _overlay.OnExternalVolumeChange();
                        };
                    }
                    _volumeTimer.Stop();
                    _volumeTimer.Start();
                }, null);
            };
            Recorder.CodecsChecked += delegate { _ui.Post(delegate { if (_overlay != null && !_overlay.IsDisposed) _overlay.OnCodecsChecked(); }, null); };

            // Після сну захоплення екрана може «зависнути» — перезапускаємо запис.
            // (Зміну екрана й зависання ловить сторож у Recorder: якщо даних немає 8 с — перезапуск.)
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            try
            {
                _power = new PowerWatcher();
                _power.AwayModeChanged += OnAwayModeChanged;
                _power.DisplayStateChanged += OnDisplayStateChanged;
                Log.Write("Сон на цьому ПК: " + Native.SleepCapabilities());
            }
            catch (Exception ex)
            {
                Log.Write("Сповіщення про сон: " + ex.Message);
            }

            if (Recorder.FfmpegPath == null)
            {
                MessageBox.Show("Не знайдено ffmpeg.exe поруч із ReClowns.exe.\n\nЗапусти build.cmd ще раз — він завантажить ffmpeg автоматично.",
                    Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            SyncAutostartPath();
            if (_settings.Enabled) _recorder.Start(_settings);
            UpdateStatus();

            // сон: OBS (і звук) не дають Windows заснути, поки йде запис — пильнуємо простій самі
            // оверлей готуємо заздалегідь, коли програма вже стартувала
            System.Windows.Forms.Timer prewarm = new System.Windows.Forms.Timer();
            prewarm.Interval = 3000;
            prewarm.Tick += delegate { prewarm.Stop(); prewarm.Dispose(); PrewarmOverlay(); };
            prewarm.Start();

            _idleTimer = new System.Windows.Forms.Timer();
            _idleTimer.Interval = 5000;
            _idleTimer.Tick += delegate { CheckIdle(); };
            _idleTimer.Start();
        }

        // ---------------- сон Windows ----------------

        /// Для діагностики: чи OBS справді закрився перед сном.
        private static void LogObsLeftovers()
        {
            try
            {
                int n = System.Diagnostics.Process.GetProcessesByName("obs64").Length + System.Diagnostics.Process.GetProcessesByName("obs-ffmpeg-mux").Length;
                if (n > 0) Log.Write("Увага: процесів OBS ще працює: " + n);
            }
            catch
            {
            }
        }

        private PowerWatcher _power;
        private bool _awayPaused;
        private bool _displayPaused;

        /// Екран погас. Поки OBS пише, Windows сама екран не гасить (OBS їй забороняє), отже це «Сон» / кнопка живлення.
        /// На ПК із «сучасним режимом очікування» (Modern Standby) і в «режимі відсутності» OBS не дає ПК заснути
        /// по-справжньому — тому одразу зупиняємо запис. Екран увімкнувся — запис знову йде.
        private void OnDisplayStateChanged(int state)
        {
            Log.Write("Екран: " + (state == 0 ? "вимкнено" : state == 1 ? "увімкнено" : "притемнено"));
            if (state == 0)
            {
                if (_displayPaused || !_recorder.IsRunning) return;
                _displayPaused = true;
                Log.Write("Екран вимкнено — зупиняю запис, щоб ПК міг заснути");
                bool wasRecording = _recorder.IsRecording;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        if (wasRecording) _recorder.StopRecording(true);
                        _recorder.Stop();
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Сон: " + ex.Message);
                    }
                });
                UpdateStatus();
            }
            else if (state == 1 && _displayPaused)
            {
                _displayPaused = false;
                if (!_awayPaused)
                {
                    Log.Write("Екран увімкнено — запис знову йде");
                    RestartSoon(3000);
                }
            }
        }

        /// Користувач натиснув «Сон», а Windows лише погасила екран («режим відсутності»): це OBS під час запису
        /// просить Windows не спати. Зупиняємо запис — OBS відпускає ПК — і, якщо Windows так і не заснула, присипляємо її самі.
        private void OnAwayModeChanged(bool entering)
        {
            if (entering)
            {
                if (_awayPaused) return;
                _awayPaused = true;
                Log.Write("Windows переходить у сон (режим відсутності) — зупиняю запис, щоб ПК заснув");
                bool wasRecording = _recorder.IsRecording;
                DateTime started = DateTime.UtcNow;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        if (wasRecording) _recorder.StopRecording(true);   // повний запис зберігаємо, а не губимо
                        _recorder.Stop();
                        Thread.Sleep(3000);
                        // якщо ПК уже поспав і прокинувся — нічого не робимо
                        if (_awayPaused && (DateTime.UtcNow - started).TotalSeconds < 60)
                        {
                            Log.Write("Режим відсутності не перейшов у сон — присипляю ПК");
                            LogObsLeftovers();
                            Log.Write("Сон: " + Native.Sleep());
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Сон: " + ex.Message);
                    }
                });
                UpdateStatus();
            }
            else if (_awayPaused)
            {
                // вихід із режиму відсутності буває і тоді, коли Windows якраз засинає по-справжньому —
                // тому запис відновлюємо лише якщо користувач справді щось натиснув / рушив мишею
                if (Native.UserIdleSeconds() < 5)
                {
                    _awayPaused = false;
                    Log.Write("Вихід із режиму відсутності — запис знову йде");
                    RestartSoon(3000);
                }
            }
        }

        private System.Windows.Forms.Timer _idleTimer;
        private bool _idlePaused;
        private bool _sleepRequested;

        /// Коли користувач не торкався ПК стільки, скільки в Windows стоїть «переходити в сон через»,
        /// ставимо запис на паузу (тоді OBS відпускає комп'ютер). Якщо після цього Windows однаково не засинає,
        /// а інші програми сон не тримають — присипляємо ПК самі. Будь-який рух — запис знову йде.
        private void CheckIdle()
        {
            try
            {
                double idle = Native.UserIdleSeconds();
                if (_idlePaused)
                {
                    if (idle < 6)
                    {
                        _idlePaused = false;
                        _sleepRequested = false;
                        Log.Write("Користувач повернувся — запис знову йде");
                        if (_settings.Enabled) { Settings snapshot = _settings.Clone(); ThreadPool.QueueUserWorkItem(delegate { _recorder.Start(snapshot); }); }
                        UpdateStatus();
                        return;
                    }
                    int timeoutNow = Native.SleepTimeoutSeconds();
                    if (timeoutNow > 0 && !_sleepRequested && idle >= timeoutNow + 60 && !Native.SomethingKeepsSystemAwake())
                    {
                        _sleepRequested = true;
                        Log.Write("Простій " + (int)idle + " с, Windows не заснула — присипляю ПК");
                        Log.Write("Сон: " + Native.Sleep());
                    }
                    return;
                }
                int timeout = Native.SleepTimeoutSeconds();
                if (timeout <= 0 || !_settings.Enabled) return;
                if (_recorder.IsRecording) return;     // повний запис — користувач хоче писати навіть без дій
                if (idle >= Math.Max(60, timeout - 20))
                {
                    _idlePaused = true;
                    Log.Write("Простій " + (int)idle + " с (сон Windows через " + timeout + " с) — ставлю запис на паузу, щоб ПК міг заснути");
                    ThreadPool.QueueUserWorkItem(delegate { _recorder.Stop(); });
                    UpdateStatus();
                }
            }
            catch (Exception ex)
            {
                Log.Write("Перевірка простою: " + ex.Message);
            }
        }

        /// Якщо програму перенесли в іншу папку, автозапуск ще вказує на старий ReClowns.exe — оновлюємо шлях.
        private static void SyncAutostartPath()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    object v = k.GetValue(Program.AppName);
                    if (v == null) return;
                    string want = "\"" + Application.ExecutablePath + "\"";
                    if (!string.Equals(Convert.ToString(v), want, StringComparison.OrdinalIgnoreCase))
                    {
                        k.SetValue(Program.AppName, want);
                        Log.Write("Автозапуск: шлях оновлено (" + v + " → " + want + ")");
                    }
                    else Log.Write("Автозапуск: увімкнено (" + want + ")");
                }
            }
            catch (Exception ex)
            {
                Log.Write("Автозапуск: " + ex.Message);
            }
        }

        // ---------------- гарячі клавіші ----------------

        private void OnHotkey(string action)
        {
            switch (action)
            {
                case HotkeyActions.Save: SaveClip(null); break;
                case HotkeyActions.Overlay: ToggleOverlay(); break;
                case HotkeyActions.Replay:
                    SetReplayEnabled(!_settings.Enabled);
                    ToastForm.Show(_settings.Enabled ? "Replay увімкнено" : "Replay вимкнено", _settings.Enabled ? "Буфер почне заповнюватись за кілька секунд" : "Запис зупинено", ToastForm.Kind.Info, 2500);
                    break;
                case HotkeyActions.Mic:
                    ToggleMic();
                    ToastForm.Show(_recorder.MicMuted ? "Мікрофон вимкнено" : "Мікрофон увімкнено", "у записі", ToastForm.Kind.Info, 2000);
                    break;
                case HotkeyActions.Folder: OpenClipsFolder(); break;
                case HotkeyActions.Record: ToggleRecording(null); break;
            }
        }

        private ForegroundInfo _overlayForeground;

        public void SaveClip(ForegroundInfo fg)
        {
            // Оверлей не закриваємо: новий кліп з'явиться в його списку, щойно збережеться.
            if (_overlay != null && !_overlay.IsDisposed && _overlay.IsOpen && fg == null) fg = _overlayForeground;
            if (!_recorder.IsRunning)
            {
                ToastForm.Show("Кліп не збережено", _settings.Enabled ? "Запис ще запускається" : "Replay вимкнено", ToastForm.Kind.Error, 3000);
                return;
            }
            if (_recorder.IsSaving)
            {
                ToastForm.Show("Зачекай секунду", "Попередній кліп ще зберігається", ToastForm.Kind.Info, 2500);
                return;
            }
            if (fg == null) fg = GameDetect.CaptureForeground();
            _recorder.SaveClipAsync(ResolveGame(fg), _settings.EffectiveClipsFolder);
        }

        // ---------------- повний запис ----------------

        private System.Windows.Forms.Timer _volumeTimer;

        private void RefreshOverlayClips()
        {
            if (_overlay != null && !_overlay.IsDisposed) _overlay.RefreshClips();
        }

        /// Назва папки гри з урахуванням таблиці «Ігри»; нові exe запам'ятовуються для таблиці.
        private string ResolveGame(ForegroundInfo fg)
        {
            bool changed;
            string name = GameDetect.ResolveName(fg, _settings, out changed);
            if (changed) _settings.Save();
            return name;
        }

        private void ShowDot()
        {
            HideDot();
            try
            {
                Screen[] screens = Screen.AllScreens;
                Screen scr = screens.Length == 0 ? Screen.PrimaryScreen : screens[Math.Min(_settings.Monitor, screens.Length - 1)];
                _dot = new RecordingDot(scr);
                _dot.Show();
            }
            catch (Exception ex)
            {
                Log.Write("Індикатор запису: " + ex.Message);
            }
        }

        private void HideDot()
        {
            if (_dot != null)
            {
                try { _dot.Close(); _dot.Dispose(); } catch { }
                _dot = null;
            }
        }

        public void ToggleRecording(ForegroundInfo fg)
        {
            if (_recorder.IsRecording)
            {
                HideDot();
                _recorder.StopRecording(false);
                ToastForm.Show("Запис зупинено", "Зберігаю файл…", ToastForm.Kind.Info, 2500);
                UpdateStatus();
                return;
            }
            if (_overlay != null && !_overlay.IsDisposed && _overlay.IsOpen)
            {
                if (fg == null) fg = _overlayForeground;
                _overlay.CloseOverlay();
            }
            if (fg == null) fg = GameDetect.CaptureForeground();
            string err;
            if (_recorder.StartRecording(ResolveGame(fg), _settings.EffectiveClipsFolder, out err))
            {
                ShowDot();
                HotkeyBinding rb = HotkeyBinding.Parse(_settings.GetHotkey(HotkeyActions.Record));
                ToastForm.Show("Запис почато", rb.IsEmpty ? "Зупинити — в оверлеї" : "Зупинити — " + rb.Display, ToastForm.Kind.Success, 2500);
            }
            else
            {
                ToastForm.Show("Запис не почато", err, ToastForm.Kind.Error, 4000);
            }
            UpdateStatus();
        }

        private void OnRecordingSaved(ClipSavedEventArgs e)
        {
            if (!_recorder.IsRecording) HideDot();
            UpdateStatus();
            if (e.Path == null)
            {
                if (_settings.Sound) SystemSounds.Hand.Play();
                ToastForm.Show("Запис не збережено", e.Error, ToastForm.Kind.Error, 6000);
                return;
            }
            RefreshOverlayClips();
            if (_settings.Sound) SystemSounds.Asterisk.Play();
            int sec = (int)e.Seconds;
            ToastForm t = ToastForm.Show("Запис збережено · " + e.Game, (sec / 60) + ":" + (sec % 60).ToString("00") + " · " + Path.GetFileName(e.Path)
                + (e.Error != null ? " · " + e.Error : ""), e.Error != null ? ToastForm.Kind.Error : ToastForm.Kind.Success, 4500);
            string path = e.Path;
            t.Clicked += delegate { if (File.Exists(path)) Process.Start("explorer.exe", "/select,\"" + path + "\""); };
        }

        private void OnClipSaved(ClipSavedEventArgs e)
        {
            if (e.Error != null)
            {
                if (_settings.Sound) SystemSounds.Hand.Play();
                ToastForm.Show("Кліп не збережено", e.Error, ToastForm.Kind.Error, 5000);
                return;
            }
            _lastClip = e.Path;
            RefreshOverlayClips();
            if (_settings.Sound) SystemSounds.Asterisk.Play();
            ToastForm t = ToastForm.Show("Кліп збережено · " + e.Game, FormatDuration((int)e.Seconds) + " · " + Path.GetFileName(e.Path), ToastForm.Kind.Success, 3500);
            string path = e.Path;
            t.Clicked += delegate { if (File.Exists(path)) Process.Start("explorer.exe", "/select,\"" + path + "\""); };
        }

        // ---------------- сон / зміна екрана ----------------

        private System.Windows.Forms.Timer _restartTimer;

        private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                _awayPaused = false;
                _displayPaused = false;
                _idlePaused = false;
                _sleepRequested = false;
                Log.Write("Вихід зі сну — перезапускаю запис");
                RestartSoon(4000);
            }
        }

        /// Перезапуск із затримкою (кілька подій поспіль зливаються в один перезапуск).
        private void RestartSoon(int ms)
        {
            if (!_settings.Enabled) return;
            if (_restartTimer == null)
            {
                _restartTimer = new System.Windows.Forms.Timer();
                _restartTimer.Tick += delegate
                {
                    _restartTimer.Stop();
                    if (!_settings.Enabled || _idlePaused || _awayPaused || _displayPaused) return;
                    Settings snapshot = _settings.Clone();
                    ThreadPool.QueueUserWorkItem(delegate { _recorder.Start(snapshot); });
                };
            }
            _restartTimer.Stop();
            _restartTimer.Interval = ms;
            _restartTimer.Start();
        }

        // ---------------- оверлей ----------------

        /// Створити оверлей заздалегідь (схованим), щоб Alt+Z не будував інтерфейс з нуля.
        private void PrewarmOverlay()
        {
            try
            {
                if (_overlay != null && !_overlay.IsDisposed) return;
                OverlayForm o = new OverlayForm(this, Screen.PrimaryScreen);
                o.FormClosed += delegate { if (_overlay == o) _overlay = null; };
                _overlay = o;
                o.Prewarm();
            }
            catch (Exception ex)
            {
                Log.Write("Оверлей (підготовка): " + ex.Message);
            }
        }

        public void ToggleOverlay()
        {
            if (_overlay != null && !_overlay.IsDisposed && _overlay.IsOpen)
            {
                _overlay.CloseOverlay();
                return;
            }
            _overlayForeground = GameDetect.CaptureForeground();
            Screen screen = Screen.PrimaryScreen;
            try
            {
                Screen[] all = Screen.AllScreens;
                if (_settings.OverlayOnRecordMonitor && all.Length > 0)
                    screen = all[Math.Max(0, Math.Min(_settings.Monitor, all.Length - 1))];
                else
                {
                    IntPtr fgw = Native.GetForegroundWindow();
                    if (fgw != IntPtr.Zero) screen = Screen.FromHandle(fgw);
                }
            }
            catch
            {
            }
            try
            {
                if (_overlay == null || _overlay.IsDisposed)
                {
                    OverlayForm o = new OverlayForm(this, screen);
                    o.FormClosed += delegate { if (_overlay == o) _overlay = null; };
                    _overlay = o;
                }
                _overlay.Open(screen, _overlayForeground);
            }
            catch (Exception ex)
            {
                Log.Write("Оверлей: " + ex);
                try { if (_overlay != null) _overlay.CloseForGood(); } catch { }
                _overlay = null;
            }
        }

        // ---------------- IAppHost ----------------

        public Settings Settings { get { return _settings; } }
        public Recorder Recorder { get { return _recorder; } }
        public HotkeyManager Hotkeys { get { return _hotkeys; } }

        public void SaveSettings()
        {
            ToastForm.HideFromCapture = _settings.ToastHideFromCapture;
            _recorder.AudioOutputMode = _settings.AudioOutput;
            _settings.Save();
            UpdateStatus();
        }

        public void ApplyHotkeys()
        {
            _hotkeys.Apply(_settings);
        }

        public void SetReplayEnabled(bool on)
        {
            _settings.Enabled = on;
            _settings.Save();
            Settings snapshot = _settings.Clone();
            if (on) ThreadPool.QueueUserWorkItem(delegate { _recorder.Start(snapshot); });
            else ThreadPool.QueueUserWorkItem(delegate { _recorder.Stop(); });
            UpdateStatus();
        }

        public void ToggleMic()
        {
            _recorder.MicMuted = !_recorder.MicMuted;
            UpdateStatus();
        }

        public void OpenClipsFolder()
        {
            OpenFolder(_settings.EffectiveClipsFolder);
        }

        public bool Autostart
        {
            get { return IsAutostart(); }
            set { SetAutostart(value); }
        }

        public void Exit()
        {
            ExitApp();
        }

        // ---------------- статус ----------------

        private void UpdateStatus()
        {
            bool on = _recorder.IsRunning;
            _tray.Icon = on ? _iconOn : _iconOff;
            string text;
            if (on && _recorder.IsRecording) text = "ReClowns — ● іде повний запис";
            else if (on) text = "ReClowns — запис " + FormatDuration(_settings.BufferSeconds) + ", " + Recorder.EncoderTitle(_recorder.ActiveEncoder) + " " + Recorder.CodecTitle(_recorder.ActiveCodec);
            else if (!_settings.Enabled) text = "ReClowns — вимкнено";
            else if (_recorder.LastError != null) text = "ReClowns — помилка (див. меню)";
            else text = "ReClowns — запуск...";
            if (text.Length > 63) text = text.Substring(0, 63);
            _tray.Text = text;

            if (!on && _settings.Enabled && _recorder.LastError != null && !_errorShown)
            {
                _errorShown = true;
                ToastForm.Show("ReClowns: запис не йде", _recorder.LastError, ToastForm.Kind.Error, 8000);
            }
            if (on) _errorShown = false;
        }

        private bool _errorShown;

        private static string FormatDuration(int seconds)
        {
            if (seconds < 60) return seconds + " с";
            if (seconds % 60 == 0) return (seconds / 60) + " хв";
            return (seconds / 60) + " хв " + (seconds % 60) + " с";
        }

        public static string FormatElapsed(TimeSpan t)
        {
            return t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00")
                                     : t.Minutes + ":" + t.Seconds.ToString("00");
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.#") + " ГБ";
            return Math.Max(0, bytes >> 20) + " МБ";
        }

        private static string ResTitle(int r)
        {
            if (r == 0) return "як монітор";
            return r == 2160 ? "4K" : r + "p";
        }

        private int MonitorHeight()
        {
            Screen[] screens = Screen.AllScreens;
            if (screens.Length == 0) return 0;
            int i = _settings.Monitor < screens.Length ? _settings.Monitor : 0;
            return screens[i].Bounds.Height;
        }

        private int RecommendedBitrate()
        {
            int h = _settings.Resolution > 0 ? _settings.Resolution : MonitorHeight();
            double baseRate = h >= 2160 ? 45 : h >= 1440 ? 30 : h >= 1080 ? 20 : 12;
            double r = baseRate * Math.Max(0.6, Math.Min(2.0, _settings.Fps / 60.0));
            if (_settings.Codec == "hevc") r *= 0.7;
            return (int)Math.Min(50, Math.Max(5, Math.Round(r / 5) * 5));
        }

        private static string CodecTitle(string codec)
        {
            return codec == "hevc" ? "HEVC" : "H.264";
        }

        // ---------------- меню ----------------

        private void BuildMenu()
        {
            _menu.Items.Clear();

            string state;
            if (_recorder.IsRunning) state = "● Запис іде · " + Recorder.EncoderTitle(_recorder.ActiveEncoder) + " " + Recorder.CodecTitle(_recorder.ActiveCodec);
            else if (!_settings.Enabled) state = "○ Запис вимкнено";
            else if (_recorder.LastError != null) state = "⚠ " + Shorten(_recorder.LastError, 80);
            else state = "… Запуск";
            ToolStripMenuItem header = new ToolStripMenuItem(state);
            header.Enabled = false;
            _menu.Items.Add(header);
            if (_recorder.IsRunning)
            {
                ToolStripMenuItem bufState = new ToolStripMenuItem("    У буфері: " + FormatDuration((int)_recorder.BufferedSeconds) + " · " + FormatBytes(_recorder.BufferedBytes) + (_settings.Storage == "disk" ? " на диску" : " в ОЗУ"));
                bufState.Enabled = false;
                _menu.Items.Add(bufState);
            }
            if (_recorder.Warning != null)
            {
                ToolStripMenuItem warn = new ToolStripMenuItem("⚠ " + Shorten(_recorder.Warning, 90));
                warn.Enabled = false;
                _menu.Items.Add(warn);
            }
            _menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem overlay = new ToolStripMenuItem("Відкрити оверлей", null, delegate { ToggleOverlay(); });
            HotkeyBinding ob = HotkeyBinding.Parse(_settings.GetHotkey(HotkeyActions.Overlay));
            if (!ob.IsEmpty) overlay.ShortcutKeyDisplayString = ob.Display;
            _menu.Items.Add(overlay);
            ToolStripMenuItem save = new ToolStripMenuItem("Зберегти кліп", null, delegate { SaveClip(null); });
            HotkeyBinding sb = HotkeyBinding.Parse(_settings.GetHotkey(HotkeyActions.Save));
            if (!sb.IsEmpty) save.ShortcutKeyDisplayString = sb.Display;
            save.Font = new Font(save.Font, FontStyle.Bold);
            save.Enabled = _recorder.IsRunning;
            _menu.Items.Add(save);
            ToolStripMenuItem recItem = new ToolStripMenuItem(_recorder.IsRecording ? "Зупинити повний запис (" + FormatElapsed(_recorder.RecordingElapsed) + ")" : "Почати повний запис", null, delegate { ToggleRecording(null); });
            HotkeyBinding rbk = HotkeyBinding.Parse(_settings.GetHotkey(HotkeyActions.Record));
            if (!rbk.IsEmpty) recItem.ShortcutKeyDisplayString = rbk.Display;
            recItem.Enabled = _recorder.IsRunning || _recorder.IsRecording;
            _menu.Items.Add(recItem);
            _menu.Items.Add(new ToolStripMenuItem("Відкрити папку з кліпами", null, delegate { OpenFolder(_settings.EffectiveClipsFolder); }));
            _menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem enabled = new ToolStripMenuItem("Replay увімкнено");
            enabled.Checked = _settings.Enabled;
            enabled.Click += delegate
            {
                _settings.Enabled = !_settings.Enabled;
                _settings.Save();
                Settings snapshot = _settings.Clone();
                if (snapshot.Enabled) ThreadPool.QueueUserWorkItem(delegate { _recorder.Start(snapshot); });
                else ThreadPool.QueueUserWorkItem(delegate { _recorder.Stop(); });
                UpdateStatus();
            };
            _menu.Items.Add(enabled);

            // Довжина буфера
            ToolStripMenuItem buf = new ToolStripMenuItem("Довжина кліпу: " + FormatDuration(_settings.BufferSeconds));
            foreach (int sec in new int[] { 15, 30, 60, 120, 180, 300, 600, 900, 1200 })
            {
                int v = sec;
                ToolStripMenuItem it = new ToolStripMenuItem(FormatDuration(v), null, delegate
                {
                    _settings.BufferSeconds = v;
                    _settings.Save();
                    _recorder.UpdateBufferLength(v);
                    UpdateStatus();
                });
                it.Checked = _settings.BufferSeconds == v;
                buf.DropDownItems.Add(it);
            }
            _menu.Items.Add(buf);

            // Якість
            ToolStripMenuItem q = new ToolStripMenuItem("Якість: " + ResTitle(_settings.Resolution) + ", " + _settings.Fps + " fps, " + _settings.BitrateMbps + " Мбіт/с");
            ToolStripMenuItem fps = new ToolStripMenuItem("Кадрів на секунду");
            foreach (int f in new int[] { 30, 60, 120, 144 })
            {
                int v = f;
                ToolStripMenuItem it = new ToolStripMenuItem(v + " fps", null, delegate { _settings.Fps = v; ApplyAndRestart(); });
                it.Checked = _settings.Fps == v;
                fps.DropDownItems.Add(it);
            }
            q.DropDownItems.Add(fps);
            ToolStripMenuItem br = new ToolStripMenuItem("Бітрейт");
            foreach (int b in new int[] { 5, 10, 15, 20, 25, 30, 40, 50 })
            {
                int v = b;
                ToolStripMenuItem it = new ToolStripMenuItem(v + " Мбіт/с", null, delegate { _settings.BitrateMbps = v; ApplyAndRestart(); });
                it.Checked = _settings.BitrateMbps == v;
                br.DropDownItems.Add(it);
            }
            int rec = RecommendedBitrate();
            br.DropDownItems.Add(new ToolStripSeparator());
            ToolStripMenuItem brHint = new ToolStripMenuItem("Рекомендовано для " + ResTitle(_settings.Resolution) + " " + _settings.Fps + " fps: від " + rec + " Мбіт/с");
            brHint.Enabled = false;
            br.DropDownItems.Add(brHint);
            if (_settings.BitrateMbps < rec * 0.6)
                br.Text = "Бітрейт ⚠ замалий для цієї якості";
            q.DropDownItems.Add(br);
            ToolStripMenuItem codec = new ToolStripMenuItem("Кодек");
            foreach (string c in new string[] { "h264", "hevc" })
            {
                string v = c;
                string title = v == "h264" ? "H.264 (найкраща сумісність)" : "HEVC / H.265 (менші файли)";
                ToolStripMenuItem it = new ToolStripMenuItem(title, null, delegate { _settings.Codec = v; ApplyAndRestart(); });
                it.Checked = _settings.Codec == v;
                codec.DropDownItems.Add(it);
            }
            q.DropDownItems.Add(codec);
            ToolStripMenuItem enc = new ToolStripMenuItem("Кодувальник");
            foreach (string e in new string[] { "auto", "nvenc", "amf", "qsv" })
            {
                string v = e;
                string title = v == "auto" ? "Автоматично" + (_recorder.ActiveEncoder != null && _settings.Encoder == "auto" ? " (зараз " + Recorder.EncoderTitle(_recorder.ActiveEncoder) + ")" : "")
                    : v == "nvenc" ? "NVIDIA (NVENC)" : v == "amf" ? "AMD (AMF)" : "Intel (QuickSync)";
                ToolStripMenuItem it = new ToolStripMenuItem(title, null, delegate { _settings.Encoder = v; ApplyAndRestart(); });
                it.Checked = _settings.Encoder == v;
                enc.DropDownItems.Add(it);
            }
            q.DropDownItems.Add(enc);
            int monH = MonitorHeight();
            ToolStripMenuItem res = new ToolStripMenuItem("Роздільна здатність");
            foreach (int r in new int[] { 0, 1080, 1440, 2160 })
            {
                int v = r;
                string title = v == 0 ? "Як у монітора" + (monH > 0 ? " (" + monH + "p)" : "") : (v == 2160 ? "4K (2160p)" : v + "p");

                ToolStripMenuItem it = new ToolStripMenuItem(title, null, delegate { _settings.Resolution = v; ApplyAndRestart(); });
                it.Checked = v == 0;
                it.Enabled = v == 0 || Recorder.ScalingAvailableFor(_settings);
                res.DropDownItems.Add(it);
            }
            q.DropDownItems.Add(res);
            _menu.Items.Add(q);

            // Монітор
            Screen[] screens = Screen.AllScreens;
            if (screens.Length > 1)
            {
                ToolStripMenuItem mon = new ToolStripMenuItem("Монітор");
                for (int i = 0; i < screens.Length; i++)
                {
                    int v = i;
                    string title = "Монітор " + (i + 1) + " — " + screens[i].Bounds.Width + "×" + screens[i].Bounds.Height + (screens[i].Primary ? " (основний)" : "");
                    ToolStripMenuItem it = new ToolStripMenuItem(title, null, delegate { _settings.Monitor = v; ApplyAndRestart(); });
                    it.Checked = _settings.Monitor == v;
                    mon.DropDownItems.Add(it);
                }
                _menu.Items.Add(mon);
            }

            // Звук
            ToolStripMenuItem audio = new ToolStripMenuItem("Звук: доріжок " + _settings.Audio.Count);
            AddAudioItem(audio, "out:default", "Системний звук (пристрій за замовчуванням)");
            AddAudioItem(audio, "in:default", "Мікрофон (за замовчуванням)");
            audio.DropDownItems.Add(new ToolStripSeparator());
            ToolStripMenuItem outsHeader = new ToolStripMenuItem("Вихідні пристрої:");
            outsHeader.Enabled = false;
            audio.DropDownItems.Add(outsHeader);
            foreach (AudioDeviceInfo d in AudioDevices.List(true)) AddAudioItem(audio, "out:" + d.Id, "    " + d.Name);
            ToolStripMenuItem insHeader = new ToolStripMenuItem("Мікрофони та входи:");
            insHeader.Enabled = false;
            audio.DropDownItems.Add(insHeader);
            foreach (AudioDeviceInfo d in AudioDevices.List(false)) AddAudioItem(audio, "in:" + d.Id, "    " + d.Name);
            audio.DropDownItems.Add(new ToolStripSeparator());
            ToolStripMenuItem audioHint = new ToolStripMenuItem("Кожен позначений пристрій пишеться окремою доріжкою");
            audioHint.Enabled = false;
            audio.DropDownItems.Add(audioHint);
            _menu.Items.Add(audio);

            // Папки
            ToolStripMenuItem folders = new ToolStripMenuItem("Папки");
            folders.DropDownItems.Add(new ToolStripMenuItem("Папка для кліпів: " + Shorten(_settings.EffectiveClipsFolder, 50) + "…", null, delegate
            {
                string p = PickFolder("Куди зберігати кліпи", _settings.EffectiveClipsFolder);
                if (p != null) { _settings.ClipsFolder = p; _settings.Save(); }
            }));
            folders.DropDownItems.Add(new ToolStripMenuItem("Папка буфера (SSD): " + Shorten(_settings.EffectiveBufferFolder, 50) + "…", null, delegate
            {
                string p = PickFolder("Де тримати буфер (бажано SSD)", _settings.EffectiveBufferFolder);
                if (p != null) { _settings.BufferFolder = Path.Combine(p, "ReClowns buffer"); ApplyAndRestart(); }
            }));
            _menu.Items.Add(folders);

            long est = _settings.EstimatedBufferBytes;
            ulong totalRam = Native.TotalRam();
            bool tooBig = totalRam > 0 && (ulong)est > totalRam / 4;
            ToolStripMenuItem storage = new ToolStripMenuItem("Буфер: " + (_settings.Storage == "disk" ? "на диску" : "в ОЗУ") + " (≈" + FormatBytes(est) + ")");
            ToolStripMenuItem inRam = new ToolStripMenuItem("В оперативній пам'яті — найшвидше, диск не зношується" + (tooBig ? "  ⚠ забере багато ОЗУ" : ""), null, delegate { _settings.Storage = "ram"; ApplyAndRestart(); });
            inRam.Checked = _settings.Storage != "disk";
            ToolStripMenuItem onDisk = new ToolStripMenuItem("На диску (SSD) — для довгого буфера", null, delegate { _settings.Storage = "disk"; ApplyAndRestart(); });
            onDisk.Checked = _settings.Storage == "disk";
            storage.DropDownItems.Add(inRam);
            storage.DropDownItems.Add(onDisk);
            storage.DropDownItems.Add(new ToolStripSeparator());
            ToolStripMenuItem sizeInfo = new ToolStripMenuItem("Розмір буфера при поточних налаштуваннях: ≈" + FormatBytes(est) + (totalRam > 0 ? " (ОЗУ всього " + FormatBytes((long)totalRam) + ")" : ""));
            sizeInfo.Enabled = false;
            storage.DropDownItems.Add(sizeInfo);
            _menu.Items.Add(storage);

            ToolStripMenuItem sound = new ToolStripMenuItem("Звук при збереженні");
            sound.Checked = _settings.Sound;
            sound.Click += delegate { _settings.Sound = !_settings.Sound; _settings.Save(); };
            _menu.Items.Add(sound);

            ToolStripMenuItem autostart = new ToolStripMenuItem("Запускати разом з Windows");
            autostart.Checked = IsAutostart();
            autostart.Click += delegate { SetAutostart(!IsAutostart()); };
            _menu.Items.Add(autostart);

            _menu.Items.Add(new ToolStripMenuItem("Відкрити налаштування (settings.ini)", null, delegate { OpenFile(Settings.FilePath); }));
            _menu.Items.Add(new ToolStripMenuItem("Відкрити лог", null, delegate { OpenFile(Log.FilePath); }));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Вихід", null, delegate { ExitApp(); }));
        }

        private void AddAudioItem(ToolStripMenuItem parent, string spec, string title)
        {
            ToolStripMenuItem it = new ToolStripMenuItem(title);
            it.Checked = _settings.Audio.Contains(spec);
            it.Click += delegate
            {
                if (_settings.Audio.Contains(spec)) _settings.Audio.Remove(spec);
                else _settings.Audio.Add(spec);
                ApplyAndRestart();
            };
            parent.DropDownItems.Add(it);
        }

        public void ApplyAndRestart()
        {
            _settings.Save();
            if (_settings.Enabled)
            {
                Settings snapshot = _settings.Clone();
                ThreadPool.QueueUserWorkItem(delegate { _recorder.Start(snapshot); });
            }
            UpdateStatus();
        }

        private static string Shorten(string s, int max)
        {
            if (s == null) return "";
            return s.Length <= max ? s : "…" + s.Substring(s.Length - max + 1);
        }

        private static string PickFolder(string description, string current)
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = description;
                d.ShowNewFolderButton = true;
                if (Directory.Exists(current)) d.SelectedPath = current;
                return d.ShowDialog() == DialogResult.OK ? d.SelectedPath : null;
            }
        }

        private static void OpenFolder(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                Process.Start("explorer.exe", "\"" + path + "\"");
            }
            catch (Exception ex)
            {
                Log.Write("Відкрити папку: " + ex.Message);
            }
        }

        private static void OpenFile(string path)
        {
            try
            {
                if (!File.Exists(path)) File.WriteAllText(path, "");
                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex)
            {
                Log.Write("Відкрити файл: " + ex.Message);
            }
        }

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private static bool IsAutostart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                return k != null && k.GetValue(Program.AppName) != null;
            }
        }

        private static void SetAutostart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Program.AppName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(Program.AppName, false);
            }
        }

        private void ExitApp()
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            if (_power != null) { _power.Dispose(); _power = null; }

            if (_overlay != null && !_overlay.IsDisposed) _overlay.CloseForGood();
            HideDot();
            if (_recorder.IsRecording)
            {
                _tray.Visible = false;
                _recorder.StopRecording(true);   // дочекатися збереження файлу, інакше запис загубиться
            }
            _tray.Visible = false;
            _recorder.Stop();
            _hotkeys.Dispose();
            _tray.Dispose();
            ExitThread();
        }

        // ---------------- іконка ----------------

        private static Icon MakeIcon(bool on)
        {
            Icon baseIcon = null;
            try { baseIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                if (baseIcon != null)
                {
                    using (Icon sized = new Icon(baseIcon, 32, 32)) g.DrawIcon(sized, new Rectangle(0, 0, 32, 32));
                }
                else
                {
                    using (Brush b = new SolidBrush(Color.FromArgb(230, 40, 50))) g.FillEllipse(b, 3, 3, 26, 26);
                }
                if (!on)
                {
                    using (Brush dim = new SolidBrush(Color.FromArgb(150, 40, 40, 40))) g.FillEllipse(dim, 0, 0, 32, 32);
                }
                else
                {
                    using (Brush dot = new SolidBrush(Color.FromArgb(60, 220, 90))) g.FillEllipse(dot, 21, 21, 10, 10);
                    using (Pen p = new Pen(Color.White, 1.5f)) g.DrawEllipse(p, 21, 21, 10, 10);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
