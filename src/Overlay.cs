// ReClowns — оверлей поверх гри: затемнений фон, останні кліпи, налаштування, кнопки дій.
// За замовчуванням оверлей видно в захопленні екрана (наприклад, у демонстрації Discord).
// Якщо увімкнути «Ховати оверлей», він не потрапляє ні в кліпи, ні в демонстрацію.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ReClowns
{
    internal interface IAppHost
    {
        Settings Settings { get; }
        Recorder Recorder { get; }
        HotkeyManager Hotkeys { get; }
        void ApplyAndRestart();
        void SaveSettings();
        void ApplyHotkeys();
        void SaveClip(ForegroundInfo fg);
        void ToggleRecording(ForegroundInfo fg);
        void SetReplayEnabled(bool on);
        void ToggleMic();
        void OpenClipsFolder();
        bool Autostart { get; set; }
        void Exit();
    }

    internal sealed class OverlayForm : Form, IBackdropProvider
    {
        private readonly IAppHost _host;
        private ForegroundInfo _foreground;            // що було на екрані до відкриття оверлею
        private Bitmap _shot;                          // знімок гри (поки оверлей відкритий — для живого перерахунку фону)
        private Bitmap _backdrop;                      // знімок + розмиття + затемнення
        private readonly UiScrollPanel _clipsPanel = new UiScrollPanel();
        private readonly UiScrollPanel _settingsPanel = new UiScrollPanel();
        private readonly UiButton _close = new UiButton();
        private readonly List<UiButton> _dock = new List<UiButton>();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer _lookTimer = new System.Windows.Forms.Timer();
        private readonly List<ClipCard> _cards = new List<ClipCard>();
        private readonly DarkToolTip _tips = new DarkToolTip();
        private volatile bool _closing;
        private Rectangle _statusRect;
        private bool _audioExpanded;
        private static string _tab = "record";      // відкрита вкладка (пам'ятається між відкриттями оверлею)
        private readonly List<UiButton> _tabButtons = new List<UiButton>();
        private readonly List<UiTrackRow> _trackRows = new List<UiTrackRow>();
        private readonly System.Windows.Forms.Timer _meterTimer = new System.Windows.Forms.Timer();
        private bool _appPickerOpen;
        private ClipPlayer _player;
        private List<ClipInfo> _clipList = new List<ClipInfo>();
        private UiButton _openFolder;
        private string _pickerOpen;    // який вибір кольору розгорнуто ("accent" / "panel" / null)

        private readonly System.Diagnostics.Stopwatch _openClock = new System.Diagnostics.Stopwatch();
        private string _openTimes = "";
        private bool _reallyClose;
        private bool _built;

        /// Чи оверлей зараз на екрані (між відкриттями вікно лише ховається, а не знищується).
        public bool IsOpen { get { return !_closing && Visible; } }

        // Оверлей створюється ОДИН раз (заздалегідь, у фоні) і далі лише ховається / показується.
        // Так інтерфейс не будується з нуля при кожному Alt+Z: при відкритті лише робиться знімок екрана
        // і перераховується розмитий фон, а список кліпів оновлюється вже після появи.
        private static Rectangle AreaFor(Screen screen, Settings s)
        {
            Rectangle area = screen.Bounds;
            // «не повноекранний» режим: на 1 піксель нижчий за екран — тоді Windows і Wallpaper Engine
            // не вважають оверлей повноекранною програмою (шпалери не зупиняються, панель задач не ховається)
            if (s.OverlayNotFullscreen) area.Height -= 1;
            return area;
        }

        public OverlayForm(IAppHost host, Screen screen)
        {
            _host = host;
            _closing = true;   // ще не відкритий
            Theme.Accent = host.Settings.Accent;
            Theme.ApplyPanelColor(host.Settings.Panel);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = AreaFor(screen, host.Settings);
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            BackColor = Color.Black;
            DoubleBuffered = true;
            Text = "ReClowns";
            Opacity = 0;

            _clipsPanel.Title = "Останні кліпи";
            _settingsPanel.Title = "Налаштування";
            Controls.Add(_clipsPanel);
            Controls.Add(_settingsPanel);

            UiButton openFolder = new UiButton();
            openFolder.Text = "Відкрити папку";
            openFolder.Glyph = "\uE838";
            openFolder.Tip = "Відкрити папку з кліпами в провіднику Windows.";
            openFolder.Click += delegate { _host.OpenClipsFolder(); CloseOverlay(); };
            openFolder.Size = new Size(openFolder.PreferredWidth, Theme.S(32));
            _clipsPanel.Controls.Add(openFolder);
            _clipsPanel.HeaderRight = openFolder;
            _openFolder = openFolder;

            HotkeyBinding ob = HotkeyBinding.Parse(host.Settings.GetHotkey(HotkeyActions.Overlay));
            _close.Text = "Повернутися";
            _close.Glyph = "\uE711";
            _close.Hint = ob.IsEmpty ? "Esc" : ob.Display + " / Esc";
            _close.Big = true;
            _close.Tip = "Закрити оверлей і повернутися до гри. Також закривається клавішею Esc або кліком по порожньому фону.";
            _close.Click += delegate { CloseOverlay(); };
            Controls.Add(_close);

            BuildTabs();
            BuildDock();
            LayoutAll();

            _timer.Interval = 1000;
            _timer.Tick += delegate { RefreshDock(); Invalidate(_statusRect); };

            _meterTimer.Interval = 50;
            _meterTimer.Tick += delegate { UpdateMeters(); };

            _lookTimer.Interval = 90;
            _lookTimer.Tick += delegate { _lookTimer.Stop(); ApplyLook(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80;      // WS_EX_TOOLWINDOW — не показувати в Alt+Tab
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_host.Settings.OverlayHideFromCapture) Native.ExcludeFromCapture(Handle);
            if (_host.Settings.OverlayNotFullscreen) Native.MarkNonRude(Handle);
        }

        /// Побудувати інтерфейс заздалегідь, не показуючи (викликається після старту програми).
        public void Prewarm()
        {
            if (_built) return;
            IntPtr h = Handle;   // створює вікно й елементи
            BuildClips();
            BuildSettings();
            _built = true;
        }

        /// Відкрити оверлей: знімок екрана, фон, показ із плавною появою. Інтерфейс уже готовий.
        public void Open(Screen screen, ForegroundInfo foreground)
        {
            _openClock.Reset();
            _openClock.Start();
            _openTimes = "";
            _foreground = foreground;
            Settings s = _host.Settings;
            Theme.Accent = s.Accent;
            Theme.ApplyPanelColor(s.Panel);

            Rectangle area = AreaFor(screen, s);
            bool resized = area != Bounds;
            if (resized) { Bounds = area; LayoutAll(); }

            Opacity = 0;
            if (_shot != null) _shot.Dispose();
            _shot = CaptureScreen(area, CaptureScale(s));
            _openTimes += "знімок " + _openClock.ElapsedMilliseconds;
            Bitmap old = _backdrop;
            _backdrop = MakeBackdrop(_shot, area.Size, s);
            if (old != null) old.Dispose();
            BuildPanelBackgrounds();
            _openTimes += ", фон " + _openClock.ElapsedMilliseconds;

            if (!_built || resized) { BuildClips(); BuildSettings(); _built = true; }
            _close.Hint = HotkeyBinding.Parse(s.GetHotkey(HotkeyActions.Overlay)).IsEmpty ? "Esc" : HotkeyBinding.Parse(s.GetHotkey(HotkeyActions.Overlay)).Display + " / Esc";
            RefreshDock();

            if (IsHandleCreated)
            {
                if (s.OverlayHideFromCapture) Native.ExcludeFromCapture(Handle); else Native.IncludeInCapture(Handle);
                if (s.OverlayNotFullscreen) Native.MarkNonRude(Handle);
            }

            _closing = false;
            _timer.Start();
            _meterTimer.Start();
            Show();
            Invalidate(true);
            // одразу забираємо фокус у гри — інакше миша «не рухається», поки не клікнеш по оверлею
            if (!Native.ForceForeground(Handle)) Activate();
            _openTimes += ", показ " + _openClock.ElapsedMilliseconds;

            // плавна поява (як було)
            System.Windows.Forms.Timer fade = new System.Windows.Forms.Timer();
            fade.Interval = 15;
            fade.Tick += delegate
            {
                if (IsDisposed) { fade.Stop(); fade.Dispose(); return; }
                Opacity = Math.Min(1.0, Opacity + 0.2);
                if (Opacity >= 1.0)
                {
                    fade.Stop();
                    fade.Dispose();
                    // свіжий список кліпів і налаштування — вже після появи, щоб не затримувати відкриття
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (_closing || IsDisposed) return;
                        if (_player == null) RefreshClips();
                        int keep = _settingsPanel.Offset;
                        BuildSettings();
                        _settingsPanel.ScrollTo(keep);
                        Log.Write("Оверлей відкрито за " + _openClock.ElapsedMilliseconds + " мс (" + _openTimes + ")");
                    });
                }
            };
            fade.Start();

            // друга спроба фокусу через мить — деякі ігри повертають собі фокус
            System.Windows.Forms.Timer refocus = new System.Windows.Forms.Timer();
            refocus.Interval = 150;
            refocus.Tick += delegate
            {
                refocus.Stop();
                refocus.Dispose();
                try { if (!_closing && !IsDisposed && Native.GetForegroundWindow() != Handle) Native.ForceForeground(Handle); } catch { }
            };
            refocus.Start();
        }

        /// Сховати оверлей (вікно лишається готовим для наступного відкриття).
        public void CloseOverlay()
        {
            if (_closing) return;
            _closing = true;
            _timer.Stop();
            _meterTimer.Stop();
            _lookTimer.Stop();
            if (_player != null) ClosePlayer();
            _host.Hotkeys.Suspended = false;
            _pickerOpen = null;
            _appPickerOpen = false;
            Hide();
            // великі картинки не тримаємо в пам'яті, поки оверлей схований
            if (_shot != null) { _shot.Dispose(); _shot = null; }
            if (_backdrop != null) { _backdrop.Dispose(); _backdrop = null; }
            _clipsPanel.ClearBackground();
            _settingsPanel.ClearBackground();
        }

        /// Справжнє закриття — лише при виході з програми.
        public void CloseForGood()
        {
            _reallyClose = true;
            _closing = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Alt+F4 тощо — лише ховаємо
            if (!_reallyClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                CloseOverlay();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            bool typing = ActiveControl is TextBox || (ActiveControl is UiTextField) || (ActiveControl is UiHotkeyBox && ((UiHotkeyBox)ActiveControl).Capturing);
            if (_player != null && !typing)
            {
                if (e.KeyCode == Keys.Escape) { ClosePlayer(); e.Handled = true; return; }
                if (e.KeyCode == Keys.Space) { _player.TogglePause(); e.Handled = true; e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.M) { _player.ToggleMute(); e.Handled = true; e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Left) { _player.SeekBy(-5); e.Handled = true; return; }
                if (e.KeyCode == Keys.Right) { _player.SeekBy(5); e.Handled = true; return; }
                if (e.KeyCode == Keys.I) { _player.MarkIn(); e.Handled = true; return; }
                if (e.KeyCode == Keys.O) { _player.MarkOut(); e.Handled = true; return; }
                if (e.KeyCode == Keys.PageUp) { StepClip(-1); e.Handled = true; return; }
                if (e.KeyCode == Keys.PageDown) { StepClip(1); e.Handled = true; return; }
            }
            if (e.KeyCode == Keys.Escape && !(ActiveControl is UiHotkeyBox && ((UiHotkeyBox)ActiveControl).Capturing))
            {
                CloseOverlay();
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            // клік по порожньому фону закриває оверлей
            if (e.Button == MouseButtons.Left && e.Y > Theme.S(130)) CloseOverlay();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            _lookTimer.Stop();
            _lookTimer.Dispose();
            _meterTimer.Stop();
            _meterTimer.Dispose();
            _tips.Dispose();
            if (_player != null) { _player.Dispose(); _player = null; }
            _host.Hotkeys.Suspended = false;
            foreach (ClipCard c in _cards) c.DisposeThumb();
            if (_backdrop != null) { _backdrop.Dispose(); _backdrop = null; }
            if (_shot != null) { _shot.Dispose(); _shot = null; }
            base.OnFormClosed(e);
        }

        // ================= фон =================

        /// У скільки разів зменшувати знімок: фон однаково розмивається, тож повна роздільність не потрібна.
        private static int CaptureScale(Settings s)
        {
            int blur = Math.Max(0, Math.Min(100, s.OverlayBlurPct));
            if (blur <= 0) return 1;
            int factor = 2 + blur * 30 / 100;
            return Math.Max(1, Math.Min(4, factor / 2));
        }

        private static Bitmap CaptureScreen(Rectangle bounds, int scale)
        {
            if (scale > 1)
            {
                Bitmap small = new Bitmap(Math.Max(1, bounds.Width / scale), Math.Max(1, bounds.Height / scale), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                if (Native.CaptureScreenScaled(small, bounds)) return small;
                small.Dispose();
            }
            Bitmap shot = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            }
            catch
            {
                using (Graphics g = Graphics.FromImage(shot)) g.Clear(Color.FromArgb(16, 17, 21));
            }
            return shot;
        }

        /// Знімок гри → розмиття (зменшити й розтягнути назад) → затемнення.
        private static Bitmap MakeBackdrop(Bitmap shot, Size size, Settings s)
        {
            Bitmap result = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(result))
                {
                    int blur = Math.Max(0, Math.Min(100, s.OverlayBlurPct));
                    int alpha = (int)(255 * Math.Max(0, Math.Min(95, s.OverlayDim)) / 100.0);
                    bool dimmed = false;
                    if (shot == null) g.Clear(Color.FromArgb(16, 17, 21));
                    else if (blur <= 0)
                    {
                        if (shot.Width == size.Width) g.DrawImageUnscaled(shot, 0, 0);
                        else { g.InterpolationMode = InterpolationMode.Bilinear; g.DrawImage(shot, new Rectangle(0, 0, size.Width, size.Height)); }
                    }
                    else
                    {
                        int factor = 2 + blur * 30 / 100;     // 0% → без розмиття, 100% → у 32 рази
                        int sw = Math.Max(1, size.Width / factor), sh = Math.Max(1, size.Height / factor);
                        // зменшуємо, а розтягуємо назад у два кроки — так розмиття плавне, без «пікселів»
                        int mw = Math.Min(size.Width, sw * 4), mh = Math.Min(size.Height, sh * 4);
                        using (Bitmap small = new Bitmap(sw, sh, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                        using (Bitmap mid = new Bitmap(mw, mh, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                        {
                            using (Graphics smg = Graphics.FromImage(small))
                            {
                                smg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                                smg.DrawImage(shot, new Rectangle(0, 0, sw, sh));
                            }
                            using (Graphics mg = Graphics.FromImage(mid))
                            {
                                mg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                mg.PixelOffsetMode = PixelOffsetMode.Half;
                                mg.DrawImage(small, new Rectangle(0, 0, mw, mh));
                                // затемнення — на маленькій картинці, а не на весь екран (результат той самий)
                                if (alpha > 0)
                                    using (SolidBrush dim = new SolidBrush(Color.FromArgb(alpha, 8, 9, 12))) mg.FillRectangle(dim, 0, 0, mw, mh);
                            }
                            dimmed = true;
                            // останній крок на весь екран — білінійно: картинка вже розмита, а це в рази швидше за бікубічне
                            g.InterpolationMode = InterpolationMode.Bilinear;
                            g.PixelOffsetMode = PixelOffsetMode.Half;
                            g.DrawImage(mid, new Rectangle(0, 0, size.Width, size.Height));
                        }
                    }
                    if (alpha > 0 && !dimmed)
                        using (SolidBrush dim = new SolidBrush(Color.FromArgb(alpha, 8, 9, 12))) g.FillRectangle(dim, 0, 0, size.Width, size.Height);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Фон оверлею: " + ex.Message);
            }
            return result;
        }

        private void BuildPanelBackgrounds()
        {
            Settings s = _host.Settings;
            _clipsPanel.BuildBackground(_backdrop, Theme.Panel, s.PanelOpacity, s.PanelDim);
            _settingsPanel.BuildBackground(_backdrop, Theme.Panel, s.PanelOpacity, s.PanelDim);
        }

        /// Перерахувати фон і вікна після зміни вигляду (затемнення, розмиття, прозорість, кольори).
        private void ApplyLook()
        {
            Settings s = _host.Settings;
            Theme.Accent = s.Accent;
            Theme.ApplyPanelColor(s.Panel);
            Bitmap old = _backdrop;
            _backdrop = MakeBackdrop(_shot, Size, s);
            if (old != null) old.Dispose();
            BuildPanelBackgrounds();
            Invalidate(true);
        }

        /// Живий перерахунок під час руху повзунка — не частіше ніж раз на ~90 мс.
        private void ApplyLookSoon()
        {
            _lookTimer.Stop();
            _lookTimer.Start();
        }

        public void PaintBackdrop(Graphics g, Rectangle rect)
        {
            if (_backdrop != null) g.DrawImage(_backdrop, new Rectangle(0, 0, rect.Width, rect.Height), rect, GraphicsUnit.Pixel);
            else g.Clear(Color.Black);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (_backdrop != null) e.Graphics.DrawImage(_backdrop, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
            else e.Graphics.Clear(Color.Black);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int m = Margin;
            CultureInfo uk;
            try { uk = new CultureInfo("uk-UA"); } catch { uk = CultureInfo.InvariantCulture; }
            DateTime now = DateTime.Now;

            Theme.DrawText(g, now.ToString("HH:mm"), Theme.Semibold(26f), Theme.BackdropText, new Rectangle(m, Theme.S(22), Theme.S(260), Theme.S(50)), TextFormatFlags.Left | TextFormatFlags.Top);
            Theme.DrawText(g, now.ToString("dddd, d MMMM", uk), Theme.Font(10.5f, FontStyle.Regular), Theme.BackdropTextDim, new Rectangle(m, Theme.S(72), Theme.S(400), Theme.S(22)), TextFormatFlags.Left | TextFormatFlags.Top);

            // статус запису
            Recorder r = _host.Recorder;
            Settings s = _host.Settings;
            int sx = m + Theme.S(250);
            _statusRect = new Rectangle(sx - Theme.S(4), Theme.S(20), Math.Max(Theme.S(300), Width / 2 - sx), Theme.S(96));
            string line1, line2;
            Color dot;
            if (r.IsRunning)
            {
                dot = Theme.Ok;
                line1 = (r.IsRecording ? "● Повний запис " + TrayApp.FormatElapsed(r.RecordingElapsed) + " · " : "Запис іде · ") + (r.UsingObs ? "OBS · " : "") + Recorder.EncoderTitle(r.ActiveEncoder) + " " + Recorder.CodecTitle(r.ActiveCodec) + " · " + s.Fps + " fps · " + s.BitrateMbps + " Мбіт/с";
                line2 = "У буфері " + Clips.FormatDuration(r.BufferedSeconds) + " з " + Clips.FormatDuration(s.BufferSeconds) + " · " + Clips.FormatSize(r.BufferedBytes) + (s.Storage == "disk" && !r.UsingObs ? " на диску" : " в ОЗУ")
                    + (r.MicMuted ? " · мікрофон вимкнено" : "");
            }
            else if (!s.Enabled)
            {
                dot = Theme.BackdropTextDim;
                line1 = "Replay вимкнено";
                line2 = "Увімкни його кнопкою внизу";
            }
            else if (r.LastError != null)
            {
                dot = Theme.Danger;
                line1 = "Запис не йде";
                line2 = r.LastError;
            }
            else
            {
                dot = Theme.Warning;
                line1 = "Запуск запису…";
                line2 = "";
            }
            int dy = Theme.S(36);
            using (SolidBrush b = new SolidBrush(dot)) g.FillEllipse(b, sx, dy + Theme.S(6), Theme.S(10), Theme.S(10));
            Theme.DrawText(g, line1, Theme.Semibold(11f), Theme.BackdropText, new Rectangle(sx + Theme.S(18), dy, _statusRect.Width - Theme.S(24), Theme.S(24)), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            Theme.DrawText(g, line2, Theme.Font(9.5f, FontStyle.Regular), Theme.BackdropTextDim, new Rectangle(sx + Theme.S(18), dy + Theme.S(24), _statusRect.Width - Theme.S(24), Theme.S(22)), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            if (r.Warning != null)
                Theme.DrawText(g, "⚠ " + r.Warning, Theme.Font(9f, FontStyle.Regular), Theme.Warning, new Rectangle(sx + Theme.S(18), dy + Theme.S(46), _statusRect.Width - Theme.S(24), Theme.S(22)), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);

            // логотип
            Theme.DrawText(g, "ReClowns", Theme.Semibold(12f), Theme.Mix(Theme.BackdropText, Color.Black, 0.35f),
                new Rectangle(m, Height - Theme.S(44), Theme.S(200), Theme.S(30)), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        }

        private new int Margin { get { return Theme.S(40); } }

        // ================= розкладка =================

        private void LayoutAll()
        {
            int m = Margin;
            int top = Theme.S(130);
            int dockH = Theme.S(60);
            int bottom = Height - dockH - Theme.S(56);
            int settingsW = Math.Max(Theme.S(620), Math.Min(Theme.S(780), Width * 2 / 5));
            _settingsPanel.Bounds = new Rectangle(Width - m - settingsW, top, settingsW, bottom - top);
            _clipsPanel.Bounds = new Rectangle(m, top, _settingsPanel.Left - m - Theme.S(24), bottom - top);
            LayoutTabs();

            _close.Size = new Size(_close.PreferredWidth, Theme.S(48));
            _close.Location = new Point(Width - m - _close.Width, Theme.S(32));

            int total = 0;
            foreach (UiButton b in _dock) total += b.Width + Theme.S(12);
            total -= Theme.S(12);
            int x = (Width - total) / 2;
            int y = Height - dockH - Theme.S(28);
            foreach (UiButton b in _dock)
            {
                b.Location = new Point(x, y);
                b.Height = dockH;
                x += b.Width + Theme.S(12);
            }
        }

        // ================= док із кнопками =================

        private UiButton _dockSave, _dockRecord, _dockReplay, _dockMic;

        private void BuildDock()
        {
            _dockSave = DockButton("Зберегти кліп", "\uE7C8", delegate
            {
                _host.SaveClip(_foreground);   // оверлей лишається відкритим — кліп з'явиться в списку, щойно збережеться
            });
            _dockSave.Primary = true;
            _dockSave.Tip = "Зберегти останні хвилини гри в кліп (довжина — у налаштуваннях). Кліп з'явиться в списку зліва за секунду-дві.";
            _dockRecord = DockButton("Записати", "\uE714", delegate
            {
                ForegroundInfo fg = _foreground;
                _host.ToggleRecording(fg);
                if (!_closing) RefreshDock();
            });
            _dockRecord.Tip = "Повний запис: пише все з цього моменту, поки не зупиниш (без обмеження довжини). Оверлей закриється, щоб записувалась гра.";
            _dockReplay = DockButton("Replay", "\uE768", delegate
            {
                _host.SetReplayEnabled(!_host.Settings.Enabled);
                RefreshDock();
                BuildSettings();
                Invalidate(_statusRect);
            });
            _dockReplay.Tip = "Увімкнути або вимкнути постійний запис у буфер. Вимкнений replay не витрачає ресурси, але й кліп зберегти не вийде.";
            _dockMic = DockButton("Мікрофон", "\uE720", delegate
            {
                _host.ToggleMic();
                RefreshDock();
                Invalidate(_statusRect);
            });
            _dockMic.Tip = "Вимкнути або увімкнути мікрофони в записі. Доріжка лишається в кліпі, просто пише тишу.";
            UiButton folder = DockButton("Папка з кліпами", "\uE838", delegate { _host.OpenClipsFolder(); CloseOverlay(); });
            folder.Tip = "Відкрити папку з кліпами в провіднику Windows.";
            RefreshDock();
        }

        private UiButton DockButton(string text, string glyph, EventHandler click)
        {
            UiButton b = new UiButton();
            b.Text = text;
            b.Glyph = glyph;
            b.Big = true;
            b.FontSize = 11f;
            b.Click += click;
            _dock.Add(b);
            Controls.Add(b);
            return b;
        }

        private void RefreshDock()
        {
            Settings s = _host.Settings;
            HotkeyBinding sb = HotkeyBinding.Parse(s.GetHotkey(HotkeyActions.Save));
            _dockSave.Hint = sb.IsEmpty ? null : sb.Display;
            _dockSave.Enabled = _host.Recorder.IsRunning;
            bool recording = _host.Recorder.IsRecording;
            HotkeyBinding rb = HotkeyBinding.Parse(s.GetHotkey(HotkeyActions.Record));
            _dockRecord.Text = recording ? "Зупинити · " + TrayApp.FormatElapsed(_host.Recorder.RecordingElapsed) : "Записати";
            _dockRecord.Hint = recording || rb.IsEmpty ? null : rb.Display;
            _dockRecord.Checked = recording;
            _dockRecord.GlyphColor = recording ? (Color?)Theme.Danger : null;
            _dockRecord.Enabled = _host.Recorder.IsRunning || recording;
            _dockReplay.Text = s.Enabled ? "Replay увімкнено" : "Replay вимкнено";
            _dockReplay.Checked = s.Enabled;
            _dockReplay.Glyph = s.Enabled ? "\uE768" : "\uE769";
            bool muted = _host.Recorder.MicMuted;
            _dockMic.Text = muted ? "Мікрофон вимкнено" : "Мікрофон увімкнено";
            _dockMic.Checked = !muted;
            _dockMic.GlyphColor = muted ? (Color?)Theme.Danger : null;
            int alpha = 255 * (100 - Math.Max(0, Math.Min(90, s.DockTransparency))) / 100;
            Color? mono = s.DockMonochrome ? (Color?)Settings.ParseColor(s.DockTint, Color.FromArgb(42, 45, 53)) : null;
            foreach (UiButton b in _dock)
            {
                b.BgAlpha = alpha;
                b.Mono = mono;
                int w = Math.Max(Theme.S(150), b.PreferredWidth);
                if (b.Width != w) b.Width = w;
                b.Invalidate();
            }
            LayoutAll();
        }

        // ================= кліпи =================


        private void BuildClips()
        {
            foreach (ClipCard c in _cards) c.DisposeThumb();
            _cards.Clear();
            _clipsPanel.Content.Controls.Clear();

            List<ClipInfo> clips = Clips.Recent(_host.Settings.EffectiveClipsFolder, 40);
            _clipList = clips;
            int w = _clipsPanel.ContentWidth;
            if (clips.Count == 0)
            {
                UiLabel empty = new UiLabel();
                string key = HotkeyBinding.Parse(_host.Settings.GetHotkey(HotkeyActions.Save)).Display;
                empty.Text = "Тут поки порожньо.\nНатисни " + key + " під час гри — і кліп з'явиться тут.";
                empty.Color = Theme.TextDim;
                empty.TextFont = Theme.Font(11f, FontStyle.Regular);
                empty.Flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak;
                empty.Bounds = new Rectangle(0, 0, w, Theme.S(200));
                _clipsPanel.Content.Controls.Add(empty);
                _clipsPanel.SetContentHeight(Theme.S(200));
                return;
            }

            int gap = Theme.S(14);
            int cols = Math.Max(1, (w + gap) / (Theme.S(260) + gap));
            int cw = (w - gap * (cols - 1)) / cols;
            int ch = cw * 9 / 16 + Theme.S(58);
            for (int i = 0; i < clips.Count; i++)
            {
                ClipCard card = new ClipCard(clips[i]);
                card.Bounds = new Rectangle((i % cols) * (cw + gap), (i / cols) * (ch + gap), cw, ch);
                card.OpenRequested += delegate(object sender, EventArgs e) { ShowPlayer(((ClipCard)sender).Clip); };
                card.FolderRequested += delegate(object sender, EventArgs e) { OpenClip(((ClipCard)sender).Clip.Path, true); };
                card.Deleted += delegate { BuildClips(); };
                card.MouseWheel += delegate(object sender, MouseEventArgs e) { _clipsPanel.ScrollBy(-e.Delta); };
                card.Tip = "Клік — відкрити кліп у програвачі. При наведенні справа зверху: показати в папці, перейменувати, видалити в кошик.";
                _cards.Add(card);
                _clipsPanel.Content.Controls.Add(card);
            }
            int rows = (clips.Count + cols - 1) / cols;
            _clipsPanel.SetContentHeight(rows * (ch + gap));
            AttachTips();

            // превʼю вантажаться у фоні, по одному
            List<ClipCard> toLoad = new List<ClipCard>(_cards);
            Thread t = new Thread(delegate()
            {
                // вікно може бути ще не створене (BuildClips викликається з конструктора)
                for (int w8 = 0; w8 < 100 && !IsHandleCreated && !IsDisposed; w8++) Thread.Sleep(50);
                foreach (ClipCard c in toLoad)
                {
                    if (IsDisposed || c.IsDisposed) return;
                    Image img = Clips.Thumbnail(c.Clip);
                    if (img == null) continue;
                    try
                    {
                        BeginInvoke(new MethodInvoker(delegate
                        {
                            if (IsDisposed || c.IsDisposed) { img.Dispose(); return; }
                            c.SetThumb(img);
                        }));
                    }
                    catch
                    {
                        img.Dispose();
                        return;
                    }
                }
                Clips.CleanupThumbs(300);
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.BelowNormal;
            t.Start();
        }

        // ================= програвач =================

        private void ShowPlayer(ClipInfo clip)
        {
            if (!File.Exists(clip.Path)) { BuildClips(); return; }
            ClosePlayer();
            _clipsPanel.Content.Visible = false;
            _openFolder.Visible = false;
            _clipsPanel.Title = null;
            int pad = Theme.S(18);
            int idx = IndexOfClip(clip.Path);
            _currentClip = clip.Path;
            ClipPlayer p = new ClipPlayer(clip, idx > 0, idx >= 0 && idx < _clipList.Count - 1);
            p.PrevRequested += delegate { StepClip(-1); };
            p.NextRequested += delegate { StepClip(1); };
            p.TrimSaved += delegate(object sender, ClipSavedEventArgs r)
            {
                if (r.Path != null)
                {
                    ToastForm.Show("Обрізаний кліп збережено", Path.GetFileName(r.Path) + " · " + Clips.FormatDuration(r.Seconds), ToastForm.Kind.Success, 3500);
                    BuildClips();   // оновити список (новий файл з'явиться першим)
                }
                else ToastForm.Show("Не вдалося обрізати", r.Error, ToastForm.Kind.Error, 5000);
            };
            p.Bounds = new Rectangle(pad, Theme.S(12), _clipsPanel.Width - pad * 2, _clipsPanel.Height - Theme.S(12) - pad);
            p.CloseRequested += delegate { ClosePlayer(); };
            p.FolderRequested += delegate { string path = clip.Path; OpenClip(path, true); };
            p.ExternalRequested += delegate { string path = clip.Path; OpenClip(path, false); };
            _clipsPanel.Controls.Add(p);
            p.BringToFront();
            _player = p;
            _clipsPanel.Invalidate();
            AttachTips();
            ActiveControl = null;
        }

        private string _currentClip;

        private int IndexOfClip(string path)
        {
            for (int i = 0; i < _clipList.Count; i++)
                if (string.Equals(_clipList[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        /// -1 — попередній (новіший), +1 — наступний (старіший).
        private void StepClip(int dir)
        {
            if (_currentClip == null) return;
            int i = IndexOfClip(_currentClip);
            int j = i + dir;
            if (i < 0 || j < 0 || j >= _clipList.Count) return;
            ShowPlayer(_clipList[j]);
        }

        private void ClosePlayer()
        {
            if (_player == null) return;
            ClipPlayer p = _player;
            _player = null;
            _clipsPanel.Controls.Remove(p);
            p.Dispose();
            _clipsPanel.Title = "Останні кліпи";
            _clipsPanel.Content.Visible = true;
            _openFolder.Visible = true;
            _clipsPanel.Invalidate(true);
        }

        private void OpenClip(string path, bool inFolder)
        {
            try
            {
                if (!File.Exists(path)) { BuildClips(); return; }
                CloseOverlay();
                if (inFolder) Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else Process.Start(path);
            }
            catch (Exception ex)
            {
                Log.Write("Відкрити кліп: " + ex.Message);
            }
        }

        // ================= вкладки налаштувань =================

        private static readonly string[] TabIds = { "record", "sound", "hotkeys", "games", "look", "other" };
        private static readonly string[] TabTitles = { "Запис", "Звук", "Гарячі клавіші", "Ігри", "Вигляд", "Інше" };
        private static readonly string[] TabGlyphs = { "\uE7C8", "\uE767", "\uE765", "\uE7FC", "\uE790", "\uE713" };
        private static readonly string[] TabTips =
        {
            "Replay, довжина кліпу, буфер, якість відео, кодек і кодувальник.",
            "Доріжки звуку в кліпі з живим рівнем, вибір пристроїв і звук окремих програм.",
            "Клавіші для збереження кліпу, повного запису, оверлею тощо.",
            "Які програми вважати іграми та як називати їхні папки.",
            "Кольори, прозорість вікон, затемнення й розмиття фону оверлею.",
            "Звук при збереженні, автозапуск, папки, лог і вихід."
        };

        private void BuildTabs()
        {
            for (int i = 0; i < TabIds.Length; i++)
            {
                UiButton b = new UiButton();
                b.Text = TabTitles[i];
                b.Glyph = TabGlyphs[i];
                b.FontSize = 9.5f;
                b.Tip = TabTips[i];
                string id = TabIds[i];
                b.Click += delegate
                {
                    if (_tab == id) return;
                    _tab = id;
                    _settingsPanel.ScrollTo(0);
                    RefreshTabs();
                    BuildSettings();
                    _settingsPanel.ScrollTo(0);
                };
                _tabButtons.Add(b);
                _settingsPanel.Controls.Add(b);
            }
            RefreshTabs();
        }

        private void LayoutTabs()
        {
            int tabW = Theme.S(160);
            _settingsPanel.LeftInset = tabW + Theme.S(14);
            int y = _settingsPanel.HeaderHeight;
            foreach (UiButton b in _tabButtons)
            {
                b.Bounds = new Rectangle(Theme.S(18), y, tabW, Theme.S(38));
                y += Theme.S(44);
            }
            _settingsPanel.PerformLayout();
        }

        private void RefreshTabs()
        {
            for (int i = 0; i < _tabButtons.Count; i++)
            {
                _tabButtons[i].Checked = TabIds[i] == _tab;
                _tabButtons[i].Invalidate();
            }
        }

        // ---- доріжки звуку з живим рівнем ----

        private void TrackRows()
        {
            Settings s = _host.Settings;
            Recorder rec = _host.Recorder;
            _trackRows.Clear();

            Section("Доріжки в кліпі");
            Note("Так доріжки виглядатимуть у Premiere чи іншому редакторі. Індикатор показує, що на доріжку пишеться просто зараз.", Theme.TextDim);

            int monitors = Screen.AllScreens.Length;
            int monH = monitors > 0 ? Screen.AllScreens[Math.Min(s.Monitor, monitors - 1)].Bounds.Height : 0;
            UiTrackRow v = new UiTrackRow();
            v.Badge = "V1";
            v.Title = "Відео";
            v.Subtitle = (monitors > 1 ? "Монітор " + (s.Monitor + 1) + " · " : "") + (monH > 0 ? monH + "p" : "як монітор") + " · " + s.Fps + " fps · "
                + (s.Codec == "hevc" ? "HEVC" : s.Codec == "av1" ? "AV1" : "H.264") + " · " + s.BitrateMbps + " Мбіт/с";
            v.HasMeter = false;
            v.Tip = "Відеодоріжка. Налаштування якості — у вкладці «Запис».";
            v.Bounds = new Rectangle(0, _y, C.Width, Theme.S(52));
            C.Controls.Add(v);
            _y += v.Height + Theme.S(6);

            List<string> titles = new List<string>(), kinds = new List<string>(), specs = new List<string>();
            List<float> levels = new List<float>();
            bool live = rec.IsRunning;
            if (live) rec.GetTracks(titles, kinds, levels, specs);
            if (!live || titles.Count == 0)
            {
                titles.Clear(); kinds.Clear(); specs.Clear();
                foreach (string spec in s.Audio)
                {
                    titles.Add(AudioDevices.Describe(spec));
                    kinds.Add(spec.Substring(0, Math.Max(0, spec.IndexOf(':'))));
                    specs.Add(spec);
                }
            }
            if (titles.Count == 0) Note("Звук не записується — увімкни хоча б один пристрій нижче.", Theme.Warning);
            for (int i = 0; i < titles.Count; i++)
            {
                UiTrackRow a = new UiTrackRow();
                a.Badge = "A" + (i + 1);
                a.Title = titles[i];
                string k = kinds[i];
                a.Subtitle = k == "out" ? "Звук з пристрою виводу" : k == "in" ? "Мікрофон / вхід" : k == "app" ? "Лише звук цієї програми" : k == "appx" ? "Увесь звук, крім цієї програми" : "";
                a.Muted = k == "in" && rec.MicMuted;
                a.Inactive = !live;
                a.Tip = "Аудіодоріжка " + (i + 1) + ": «" + titles[i] + "». У редакторі її можна приглушити чи підсилити окремо від інших.";
                a.Bounds = new Rectangle(0, _y, C.Width, Theme.S(52));
                C.Controls.Add(a);
                _trackRows.Add(a);
                _y += a.Height + Theme.S(4);

                // гучність доріжки
                string spec = specs[i];
                if (rec.UsingObs)
                {
                    // та сама шкала, що й повзунок мікшера OBS: 100% = 0 дБ, середина ≈ −14 дБ, 0% = тиша
                    SliderRow("Гучність A" + (i + 1), "Гучність цієї доріжки — те саме, що повзунок у мікшері OBS (і навпаки: якщо посунути там, тут теж зміниться). 100% — як є, менше — тихіше. Підсилення понад 100% OBS у мікшері не робить.",
                        0, 100, s.GetObsVolume(spec), delegate(int vol)
                        {
                            if (vol == 100) s.ObsVolume.Remove(spec); else s.ObsVolume[spec] = vol;
                            rec.SetTrackVolume(spec, vol);
                        });
                }
                else
                {
                    SliderRow("Гучність A" + (i + 1), "Гучність цієї доріжки в кліпі: 100% — як є, менше — тихіше, до 200% — підсилення. Діє одразу, без перезапуску запису; індикатор вище показує рівень уже з урахуванням гучності.",
                        0, 200, s.GetVolume(spec), delegate(int vol)
                        {
                            if (vol == 100) s.TrackVolume.Remove(spec); else s.TrackVolume[spec] = vol;
                            rec.SetTrackVolume(spec, vol);
                        });
                }
                _y += Theme.S(4);
            }
            if (!live && titles.Count > 0) Note("Рівень з'явиться, коли запис запуститься.", Theme.TextDim);
        }

        private void UpdateMeters()
        {
            if (_closing || _tab != "sound" || _trackRows.Count == 0) return;
            Recorder rec = _host.Recorder;
            if (!rec.IsRunning) return;
            List<string> titles = new List<string>(), kinds = new List<string>();
            List<float> levels = new List<float>();
            rec.GetTracks(titles, kinds, levels);
            for (int i = 0; i < _trackRows.Count && i < levels.Count; i++)
            {
                UiTrackRow r = _trackRows[i];
                bool muted = kinds[i] == "in" && rec.MicMuted;
                if (r.Muted != muted || r.Inactive) { r.Muted = muted; r.Inactive = false; r.Invalidate(); }
                r.PushLevel(levels[i]);
            }
        }

        // ================= налаштування =================

        private int _y;
        private Panel C { get { return _settingsPanel.Content; } }

        private void BuildSettings()
        {
            int keep = _settingsPanel.Offset;
            C.SuspendLayout();
            foreach (Control c in new List<Control>(ToEnumerable(C.Controls))) { C.Controls.Remove(c); c.Dispose(); }
            _y = 0;
            Settings s = _host.Settings;
            Recorder rec = _host.Recorder;

            if (_tab == "record")
            {
                // ---- Запис ----
                Section("Запис");
                Toggle("Replay", "Постійно тримати останні хвилини в буфері", s.Enabled,
                    "Коли увімкнено, програма постійно пише останні хвилини гри в буфер, і кліп можна зберегти будь-коли. Вимкнено — нічого не пишеться і ресурси не витрачаються.",
                    delegate(bool v) { _host.SetReplayEnabled(v); RefreshDock(); Invalidate(_statusRect); });
                Chips("Довжина кліпу", "Скільки останніх секунд гри потрапить у кліп при збереженні. Довше — більший буфер у пам'яті чи на диску і більші файли.",
                    new string[] { "15 с", "30 с", "1 хв", "2 хв", "3 хв", "5 хв", "10 хв", "20 хв" },
                    new object[] { 15, 30, 60, 120, 180, 300, 600, 1200 }, null, s.BufferSeconds,
                    delegate(object v) { s.BufferSeconds = (int)v; _host.SaveSettings(); rec.UpdateBufferLength((int)v); BuildSettings(); Invalidate(_statusRect); });
                long est = s.EstimatedBufferBytes;
                ulong ram = Native.TotalRam();
                if (rec.UsingObs)
                {
                    Note("Буфер тримає OBS в оперативній пам'яті: ≈" + Clips.FormatSize(est) + (ram > 0 ? " з " + Clips.FormatSize((long)ram) + "." : "."),
                        ram > 0 && (ulong)est > ram / 4 ? Theme.Warning : Theme.TextDim);
                }
                else
                {
                Chips("Де тримати буфер", "ОЗУ — найшвидше і не зношує диск, але займає оперативну пам'ять. Диск — для довгих кліпів, коли пам'яті шкода. Зміна перезапускає запис.",
                    new string[] { "В ОЗУ", "На диску" }, new object[] { "ram", "disk" }, null, s.Storage,
                    delegate(object v) { s.Storage = (string)v; Restart(); });
                Note("Буфер займе ≈" + Clips.FormatSize(est) + (s.Storage == "disk" ? " на диску." : " оперативної пам'яті" + (ram > 0 ? " з " + Clips.FormatSize((long)ram) + "." : ".")),
                    ram > 0 && s.Storage != "disk" && (ulong)est > ram / 4 ? Theme.Warning : Theme.TextDim);
                }

                // ---- Якість ----
                Section("Якість");
                int monH = Screen.AllScreens.Length > 0 ? Screen.AllScreens[Math.Min(s.Monitor, Screen.AllScreens.Length - 1)].Bounds.Height : 0;
                Chips("Роздільна здатність", (Recorder.ScalingAvailableFor(s) ? "Розмір картинки в кліпі. OBS зменшує картинку на відеокарті, на FPS у грі це не впливає. Менше — менші файли." : "Розмір картинки в кліпі. Зменшення працює лише з рушієм OBS (вкладка «Інше»)."),
                    new string[] { "Як монітор" + (monH > 0 ? " (" + monH + "p)" : ""), "1080p", "1440p", "4K" },
                    new object[] { 0, 1080, 1440, 2160 }, new bool[] { true, Recorder.ScalingAvailableFor(s), Recorder.ScalingAvailableFor(s), Recorder.ScalingAvailableFor(s) }, Recorder.ScalingAvailableFor(s) ? s.Resolution : 0,
                    delegate(object v) { s.Resolution = (int)v; Restart(); });
                Chips("Кадрів на секунду", "Плавність відео. Більше — плавніше, але більші файли й трохи більше роботи відеокарті. Більше, ніж видає гра, ставити немає сенсу.",
                    new string[] { "30", "60", "120", "144" }, new object[] { 30, 60, 120, 144 }, null, s.Fps,
                    delegate(object v) { s.Fps = (int)v; Restart(); });
                Chips("Бітрейт, Мбіт/с", "Якість картинки. Більше — чіткіше в динамічних сценах (без «квадратів»), але більші файли й буфер.",
                    new string[] { "5", "10", "15", "20", "25", "30", "40", "50" }, new object[] { 5, 10, 15, 20, 25, 30, 40, 50 }, null, s.BitrateMbps,
                    delegate(object v) { s.BitrateMbps = (int)v; Restart(); });
                int recBr = RecommendedBitrate(s, monH);
                Note("Для " + (monH > 0 ? monH + "p" : "твого монітора") + " " + s.Fps + " fps рекомендовано від " + recBr + " Мбіт/с.", s.BitrateMbps < recBr * 0.6 ? Theme.Warning : Theme.TextDim);
                string encNow = rec.ActiveEncoder;
                bool? hevcOk = Recorder.IsCodecSupported(encNow, "hevc");
                bool? av1Ok = Recorder.IsCodecSupported(encNow, "av1");
                Chips("Кодек", "H.264 відкривається будь-де: телефони, месенджери, редактори. HEVC — та сама якість при приблизно на третину меншому файлі. AV1 — ще менші файли, але кодувати його вміють лише нові відеокарти (NVIDIA RTX 40xx і новіші, AMD RX 7000 і новіші, Intel Arc). Неактивна кнопка — твоя відеокарта цей кодек не підтримує.",
                    new string[] { "H.264", "HEVC" + (encNow != null && hevcOk == null ? " (перевірка…)" : ""), "AV1" + (encNow != null && av1Ok == null ? " (перевірка…)" : "") },
                    new object[] { "h264", "hevc", "av1" },
                    new bool[] { true, encNow == null || hevcOk == true, encNow == null || av1Ok == true }, s.Codec,
                    delegate(object v) { s.Codec = (string)v; Restart(); });
                if (encNow != null && av1Ok == false)
                    Note("AV1 недоступний: " + Recorder.EncoderTitle(encNow) + " на цьому ПК не кодує AV1 (причина — у лозі).", Theme.TextDim);
                if (encNow != null && hevcOk == false && s.Codec == "hevc")
                    Note("HEVC недоступний на цьому ПК — запис іде в H.264 (причина — у лозі).", Theme.Warning);
                Chips("Швидкість кодування", "Як старанно відеокарта стискає відео. «Швидше» — менше навантаження на кодувальник, якість трохи нижча при тому самому бітрейті. «Якісніше» — краща картинка, але кодувальник завантажений сильніше. На FPS у грі майже не впливає.",
                    new string[] { "Швидше", "Збалансовано", "Якісніше" }, new object[] { "fast", "balanced", "quality" }, null, s.EncoderPreset,
                    delegate(object v) { s.EncoderPreset = (string)v; Restart(); });
                string auto = "Авто" + (s.Encoder == "auto" && rec.ActiveEncoder != null ? " (" + Recorder.EncoderTitle(rec.ActiveEncoder) + ")" : "");
                Chips("Кодувальник", "Яка відеокарта кодує відео. «Авто» сам знайде робочий варіант. Міняй, лише якщо в тебе кілька відеокарт або щось не працює.",
                    new string[] { auto, "NVIDIA", "AMD", "Intel" }, new object[] { "auto", "nvenc", "amf", "qsv" }, null, s.Encoder,
                    delegate(object v) { s.Encoder = (string)v; Restart(); });
                if (Screen.AllScreens.Length > 1)
                {
                    List<string> names = new List<string>();
                    List<object> vals = new List<object>();
                    for (int i = 0; i < Screen.AllScreens.Length; i++)
                    {
                        names.Add("Монітор " + (i + 1) + (Screen.AllScreens[i].Primary ? " (основний)" : ""));
                        vals.Add(i);
                    }
                    Chips("Монітор", "Який екран записувати.", names.ToArray(), vals.ToArray(), null, s.Monitor, delegate(object v) { s.Monitor = (int)v; Restart(); });
                    Toggle("Відкривати оверлей на обраному моніторі", "Оверлей з'являтиметься на моніторі, який записується", s.OverlayOnRecordMonitor,
                        "Увімкнено — оверлей завжди відкривається на моніторі, вибраному вище. Вимкнено — на тому моніторі, де зараз активне вікно (гра).",
                        delegate(bool v) { s.OverlayOnRecordMonitor = v; _host.SaveSettings(); });
                }
                Note("Зміни якості перезапускають запис — буфер почнеться заново.", Theme.TextDim);
            }

            if (_tab == "sound")
            {
                // ---- Звук ----
                TrackRows();
                Chips("Якість звуку", "Бітрейт AAC для кожної доріжки. 192 кбіт/с — як у NVIDIA, на слух майже не відрізнити від оригіналу. 320 кбіт/с — максимум, для музики й монтажу. Зміна перезапускає запис.",
                    new string[] { "192 кбіт/с", "320 кбіт/с" }, new object[] { 192, 320 }, null, s.AudioBitrateK >= 256 ? 320 : 192,
                    delegate(object v) { s.AudioBitrateK = (int)v; Restart(); });
                Chips("Як записувати звук у файл",
                    "«Окремі доріжки» — кожен пристрій окремо (зручно в Premiere: можна приглушити мікрофон чи гру окремо). «Одна доріжка» — усе змішано в одну (зручно одразу кинути в Telegram/Discord: деякі програми чують лише першу доріжку). «Одна + окремі» — спочатку змішана, далі всі окремі.",
                    new string[] { "Окремі доріжки", "Одна доріжка", "Одна + окремі" }, new object[] { "separate", "mixed", "both" }, null, s.AudioOutput,
                    delegate(object v) { s.AudioOutput = (string)v; _host.SaveSettings(); BuildSettings(); });
                if (s.AudioOutput != "separate" && s.Audio.Count > 1)
                    Note(s.AudioOutput == "mixed"
                        ? "У файлі буде одна доріжка — усі A1…A" + s.Audio.Count + " змішані (з урахуванням гучності кожної)."
                        : "У файлі першою буде змішана доріжка «Усе разом», далі A1…A" + s.Audio.Count + " окремо.", Theme.TextDim);
                Section("Пристрої");
                UiButton expand = new UiButton();
                expand.Text = _audioExpanded ? "Сховати пристрої  ▴" : "Вибрати пристрої  ▾";
                expand.FontSize = 9.5f;
                expand.Size = new Size(Math.Max(Theme.S(180), expand.PreferredWidth), Theme.S(32));
                expand.Location = new Point(0, _y);
                expand.Tip = "Показати список усіх аудіопристроїв. Кожен увімкнений пристрій пишеться в кліп окремою доріжкою.";
                expand.Click += delegate { _audioExpanded = !_audioExpanded; BuildSettings(); };
                C.Controls.Add(expand);
                _y += expand.Height + Theme.S(10);
                if (_audioExpanded)
                {
                    const string devTip = "Записувати цей пристрій окремою доріжкою в кліпі. Зміна перезапускає запис.";
                    AudioToggle("out:default", "Системний звук", "Пристрій виводу за замовчуванням", "Звук гри й усього ПК з пристрою за замовчуванням. Якщо перемкнеш навушники/колонки у Windows, запис піде за ним сам.");
                    AudioToggle("in:default", "Мікрофон", "Мікрофон за замовчуванням", "Мікрофон, вибраний у Windows за замовчуванням. Якщо зміниш його у Windows, запис піде за ним сам.");
                    List<AudioDeviceInfo> outs = AudioDevices.List(true);
                    List<AudioDeviceInfo> ins = AudioDevices.List(false);
                    if (outs.Count > 0) SubHeader("Вихідні пристрої");
                    foreach (AudioDeviceInfo d in outs) AudioToggle("out:" + d.Id, d.Name, null, devTip);
                    if (ins.Count > 0) SubHeader("Мікрофони та входи");
                    foreach (AudioDeviceInfo d in ins) AudioToggle("in:" + d.Id, d.Name, null, devTip);
                    AppAudioSection();
                }
            }

            if (_tab == "hotkeys")
            {
                // ---- Гарячі клавіші ----
                Section("Гарячі клавіші");
                Note("Клікни по клавіші й натисни нову: комбінацію, одну клавішу або бічну кнопку миші.", Theme.TextDim);
                foreach (string action in HotkeyActions.All) HotkeyRow(action);
            }

            if (_tab == "games")
            {
                // ---- Ігри ----
                Section("Ігри");
                if (s.GameSeen.Count == 0)
                {
                    Note("Тут з'являться програми, з яких ти зберігав кліпи. Окрема папка — лише для ігор (є в Steam/Epic або вікно на весь екран), решта йде в Desktop, як у NVIDIA. Для кожної програми можна вибрати «Гра» / «Не гра», змінити назву папки або об'єднати кілька exe в одну папку. Вибір запам'ятовується назавжди.", Theme.TextDim);
                }
                else
                {
                    Note("«Авто» — гра, якщо вона є в Steam/Epic або вікно на весь екран; інакше Desktop. «Гра» / «Не гра» — вибрати самому. Назва — це папка для кліпів; однакова назва в кількох рядках = одна папка. Усе запам'ятовується назавжди.", Theme.TextDim);
                    List<string> exes = new List<string>(s.GameSeen.Keys);
                    exes.Sort(delegate(string a, string b) { return string.Compare(s.GameSeen[a], s.GameSeen[b], StringComparison.CurrentCultureIgnoreCase); });
                    foreach (string exe in exes) GameRow(exe);
                }
            }

            if (_tab == "look")
            {
                // ---- Вигляд ----
                Section("Вигляд");
                ColorRow("accent", "Колір акценту", "Колір кнопок, перемикачів, повзунків і виділень в оверлеї.", s.Accent, Theme.AccentChoices,
                    delegate(Color c, bool commit)
                    {
                        s.AccentColor = Settings.ToHex(c);
                        Theme.Accent = c;
                        if (commit) { _host.SaveSettings(); BuildSettings(); RefreshDock(); }
                        Invalidate(true);
                    });
                ColorRow("panel", "Колір вікон", "Колір фону вікон оверлею («Останні кліпи», «Налаштування»). Кнопки підлаштовуються під нього.", s.Panel, Theme.PanelChoices,
                    delegate(Color c, bool commit)
                    {
                        s.PanelColor = Settings.ToHex(c);
                        Theme.ApplyPanelColor(c);
                        BuildPanelBackgrounds();
                        if (commit) { _host.SaveSettings(); BuildSettings(); }
                        Invalidate(true);
                    });
                SliderRow("Прозорість вікон", "0% — вікна суцільні. Більше — крізь вікна видно гру позаду.", 0, 100, 100 - s.PanelOpacity,
                    delegate(int v) { s.PanelOpacity = 100 - v; ApplyLookSoon(); });
                SliderRow("Затемнення під вікнами", "Додатково затемнює гру під вікнами, щоб текст легко читався, коли вікна прозорі.", 0, 95, s.PanelDim,
                    delegate(int v) { s.PanelDim = v; ApplyLookSoon(); });
                SliderRow("Затемнення фону", "Наскільки затемнюється гра позаду оверлею.", 0, 95, s.OverlayDim,
                    delegate(int v) { s.OverlayDim = v; ApplyLookSoon(); });
                SliderRow("Розмиття фону", "Наскільки розмивається гра позаду оверлею. 0% — без розмиття.", 0, 100, s.OverlayBlurPct,
                    delegate(int v) { s.OverlayBlurPct = v; ApplyLookSoon(); });
                Section("Кнопки внизу");
                SliderRow("Прозорість кнопок", "Наскільки прозорі кнопки внизу оверлею («Зберегти кліп», «Записати» тощо). 0% — суцільні.", 0, 90, s.DockTransparency,
                    delegate(int v) { s.DockTransparency = v; RefreshDock(); });
                Toggle("Monochrome", "Усі кнопки внизу одним кольором (Tint), без акценту", s.DockMonochrome,
                    "Увімкнено — кнопки внизу заливаються одним кольором Tint, вибрані/активні стають трохи світлішими. Текст підбирається сам: на світлому — чорний, на темному — білий.",
                    delegate(bool v) { s.DockMonochrome = v; _host.SaveSettings(); RefreshDock(); BuildSettings(); });
                if (s.DockMonochrome)
                {
                    ColorRow("tint", "Tint", "Колір заливки кнопок унизу в режимі Monochrome.", Settings.ParseColor(s.DockTint, Color.FromArgb(42, 45, 53)), Theme.TintChoices,
                        delegate(Color c, bool commit)
                        {
                            s.DockTint = Settings.ToHex(c);
                            RefreshDock();
                            if (commit) { _host.SaveSettings(); BuildSettings(); }
                        });
                }
                Section("Оверлей у записі");
                Toggle("Ховати оверлей від запису", "Не потрапляє в кліпи, але й у демонстрації екрана його не видно", s.OverlayHideFromCapture,
                    "Увімкнено — оверлей не потрапляє ні в кліпи, ні в демонстрацію екрана (Discord, OBS). Вимкнено — його видно всюди, зокрема в буфері. Діє з наступного відкриття.",
                    delegate(bool v) { s.OverlayHideFromCapture = v; _host.SaveSettings(); });
            }

            if (_tab == "other")
            {
                // ---- Інше ----
                Section("Рушій запису");
                Chips("Чим записувати", "OBS — запис через OBS Studio (Game Capture, як в OBS): плавно, справжні FPS, працює масштабування 1080p/1440p. OBS працює схованим у треї. Вбудований — власний запис через ffmpeg, легший, але на іграх може смикатися. Зміна перезапускає запис.",
                    new string[] { "OBS", "Вбудований (ffmpeg)" }, new object[] { "obs", "ffmpeg" }, null, s.Engine,
                    delegate(object v) { s.Engine = (string)v; Restart(); });
                if (s.Engine == "obs")
                    Toggle("Прибрати OBS з трею", "Ховає іконку OBS біля годинника; OBS при цьому працює далі", s.HideObsTray,
                        "Увімкнено — іконка OBS у треї зникає (ReClowns прибирає її сам і стежить, щоб вона не поверталась). Вимкнено — іконка повертається. Запис це не зупиняє.",
                        delegate(bool v) { s.HideObsTray = v; _host.SaveSettings(); rec.SetObsTrayHidden(v); });
                if (s.Engine == "obs" && !ObsEngine.IsInstalled)
                    Note("OBS ще не завантажено — запусти build.cmd, він завантажить портативний OBS у папку програми. Поки пишу вбудованим рушієм.", Theme.Warning);
                Section("Інше");
                Toggle("Оверлей не як повноекранна програма", "Не зупиняє шпалери Wallpaper Engine і не ховає панель задач, поки відкритий оверлей", s.OverlayNotFullscreen,
                    "Увімкнено — Windows (і Wallpaper Engine) не вважають оверлей повноекранною програмою: шпалери не ставляться на паузу, поки він відкритий. Оверлей стає на 1 піксель нижчим за екран — цього не видно. Діє з наступного відкриття.",
                    delegate(bool v) { s.OverlayNotFullscreen = v; _host.SaveSettings(); });
                Toggle("Звук при збереженні кліпу", null, s.Sound, "Коротко дзенькнути, коли кліп збережено або коли зберегти не вдалося.",
                    delegate(bool v) { s.Sound = v; _host.SaveSettings(); });
                Toggle("Показувати сповіщення в записі", "Вікно «Кліп збережено» після Alt+F10 потраплятиме в кліпи й демонстрацію екрана", !s.ToastHideFromCapture,
                    "Увімкнено — сповіщення, що спливає після збереження кліпу (Alt+F10) чи старту/зупинки запису, буде видно в наступних кліпах, повному записі й демонстрації екрана (Discord). Вимкнено — його бачиш лише ти.",
                    delegate(bool v) { s.ToastHideFromCapture = !v; _host.SaveSettings(); });
                Toggle("Запускати разом з Windows", null, _host.Autostart, "Запускати ReClowns автоматично після входу в Windows, щоб replay завжди був готовий.",
                    delegate(bool v) { _host.Autostart = v; });
                ButtonRow("Папка для кліпів", s.EffectiveClipsFolder, "Змінити", "Куди зберігаються кліпи. Усередині для кожної гри створюється своя папка.", delegate
                {
                    string p = PickFolder("Куди зберігати кліпи", s.EffectiveClipsFolder);
                    if (p != null) { s.ClipsFolder = p; _host.SaveSettings(); BuildSettings(); BuildClips(); }
                });
                if (s.Storage == "disk")
                {
                    ButtonRow("Папка буфера", s.EffectiveBufferFolder, "Змінити", "Де лежить буфер, коли він «на диску». Бажано SSD. Після зупинки запису папка очищується сама.", delegate
                    {
                        string p = PickFolder("Де тримати буфер (бажано SSD)", s.EffectiveBufferFolder);
                        if (p != null) { s.BufferFolder = Path.Combine(p, "ReClowns buffer"); Restart(); }
                    });
                }
                _y += Theme.S(6);
                UiButton log = SmallButton("Відкрити лог", delegate { OpenText(Log.FilePath); });
                log.Tip = "Журнал роботи програми: що запускалось і які були помилки. Знадобиться, якщо щось не працює.";
                UiButton exit = SmallButton("Вийти з ReClowns", delegate { CloseOverlay(); _host.Exit(); });
                exit.Tip = "Повністю закрити програму. Запис зупиниться, гарячі клавіші перестануть працювати.";
                log.Location = new Point(0, _y);
                exit.Location = new Point(log.Right + Theme.S(8), _y);
                _y += log.Height + Theme.S(20);

                UiLabel ver = new UiLabel();
                ver.Text = "ReClowns " + Program.Version;
                ver.Color = Theme.TextDisabled;
                ver.TextFont = Theme.Font(8.5f, FontStyle.Regular);
                ver.Bounds = new Rectangle(0, _y, C.Width, Theme.S(20));
                C.Controls.Add(ver);
                _y += Theme.S(30);
            }

            foreach (Control c in ToEnumerable(C.Controls)) HookWheel(c);
            C.ResumeLayout();
            _settingsPanel.SetContentHeight(_y);
            _settingsPanel.ScrollTo(keep);
            AttachTips();
        }

        /// Збережено новий кліп / запис — оновити список, не закриваючи оверлей.
        public void RefreshClips()
        {
            if (_closing) return;
            int keep = _clipsPanel.Offset;
            BuildClips();
            _clipsPanel.ScrollTo(keep);
            RefreshDock();
            Invalidate(_statusRect);
        }

        /// Фонова перевірка кодеків завершилась — оновити кнопки AV1/HEVC.
        public void OnCodecsChecked()
        {
            if (!_closing) BuildSettings();
        }

        /// Гучність змінили в OBS — оновлюємо повзунки у вкладці «Звук».
        public void OnExternalVolumeChange()
        {
            if (!_closing && _tab == "sound") BuildSettings();
        }

        private void AttachTips()
        {
            _tips.RemoveAll();
            _tips.Attach(this);
        }

        private static IEnumerable<Control> ToEnumerable(Control.ControlCollection cc)
        {
            foreach (Control c in cc) yield return c;
        }

        private void HookWheel(Control c)
        {
            if (c is UiSlider) return;   // у повзунка коліщатко не чіпаємо, щоб не міняти значення випадково
            c.MouseWheel += delegate(object sender, MouseEventArgs e) { _settingsPanel.ScrollBy(-e.Delta); };
            foreach (Control child in c.Controls) HookWheel(child);
        }

        private void Restart()
        {
            _host.ApplyAndRestart();
            BuildSettings();
            RefreshDock();
            Invalidate(_statusRect);
        }

        private static int RecommendedBitrate(Settings s, int h)
        {
            double baseRate = h >= 2160 ? 45 : h >= 1440 ? 30 : h >= 1080 ? 20 : 12;
            double r = baseRate * Math.Max(0.6, Math.Min(2.0, s.Fps / 60.0));
            if (s.Codec == "hevc") r *= 0.7;
            return (int)Math.Min(50, Math.Max(5, Math.Round(r / 5) * 5));
        }

        // ---- будівельні блоки ----

        private void Section(string title)
        {
            if (_y > 0) _y += Theme.S(14);
            UiLabel l = new UiLabel();
            l.Text = title.ToUpperInvariant();
            l.TextFont = Theme.Semibold(9f);
            l.Color = Theme.Accent;
            l.Bounds = new Rectangle(0, _y, C.Width, Theme.S(24));
            C.Controls.Add(l);
            _y += Theme.S(28);
        }

        private void SubHeader(string title)
        {
            UiLabel l = new UiLabel();
            l.Text = title;
            l.TextFont = Theme.Font(9f, FontStyle.Regular);
            l.Color = Theme.TextDim;
            l.Bounds = new Rectangle(0, _y + Theme.S(4), C.Width, Theme.S(20));
            C.Controls.Add(l);
            _y += Theme.S(26);
        }

        private void Note(string text, Color color)
        {
            UiLabel l = new UiLabel();
            l.Text = text;
            l.TextFont = Theme.Font(8.5f, FontStyle.Regular);
            l.Color = color;
            l.Flags = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak;
            int h = UiLabel.MeasureHeight(text, l.TextFont, C.Width);
            l.Bounds = new Rectangle(0, _y, C.Width, h + Theme.S(2));
            C.Controls.Add(l);
            _y += h + Theme.S(10);
        }

        private UiLabel FieldLabel(string text, string tip)
        {
            UiLabel l = new UiLabel();
            l.Text = text;
            l.Tip = tip;
            l.TextFont = Theme.Font(10f, FontStyle.Regular);
            l.Bounds = new Rectangle(0, _y, C.Width, Theme.S(24));
            C.Controls.Add(l);
            return l;
        }

        private void Toggle(string label, string desc, bool value, string tip, Action<bool> changed)
        {
            UiToggle t = new UiToggle();
            t.Label = label;
            t.Description = desc;
            t.Checked = value;
            t.Tip = tip;
            t.Bounds = new Rectangle(0, _y, C.Width, Theme.S(desc == null ? 34 : 44));
            t.CheckedChanged += delegate { changed(t.Checked); };
            C.Controls.Add(t);
            _y += t.Height + Theme.S(4);
        }

        private void Chips(string label, string tip, string[] titles, object[] values, bool[] enabled, object current, Action<object> picked)
        {
            FieldLabel(label, tip);
            _y += Theme.S(28);

            int x = 0, h = Theme.S(32), gap = Theme.S(6);
            for (int i = 0; i < titles.Length; i++)
            {
                UiButton b = new UiButton();
                b.Text = titles[i];
                b.FontSize = 9.5f;
                b.Tip = tip;
                b.Width = Math.Max(Theme.S(52), b.PreferredWidth);
                b.Height = h;
                b.Enabled = enabled == null || enabled[i];
                b.Checked = b.Enabled && object.Equals(values[i], current);
                object v = values[i];
                b.Click += delegate { if (!object.Equals(v, current)) picked(v); };
                if (x > 0 && x + b.Width > C.Width) { x = 0; _y += h + gap; }
                b.Location = new Point(x, _y);
                C.Controls.Add(b);
                x += b.Width + gap;
            }
            _y += h + Theme.S(14);
        }

        /// Повзунок + поле, куди можна вписати своє значення у %.
        private void SliderRow(string label, string tip, int min, int max, int value, Action<int> changed)
        {
            FieldLabel(label, tip);
            int fieldW = Theme.S(76);
            UiTextField field = new UiTextField();
            field.Suffix = "%";
            field.Tip = tip + " Можна вписати своє значення і натиснути Enter.";
            field.Bounds = new Rectangle(C.Width - fieldW, _y + Theme.S(24), fieldW, Theme.S(30));
            field.SetText(value.ToString());
            C.Controls.Add(field);
            _y += Theme.S(24);

            UiSlider slider = new UiSlider();
            slider.Minimum = min;
            slider.Maximum = max;
            slider.Value = value;
            slider.Tip = tip;
            slider.Bounds = new Rectangle(0, _y, C.Width - fieldW - Theme.S(12), Theme.S(30));
            slider.ValueChanged += delegate { field.SetText(slider.Value.ToString()); changed(slider.Value); };
            slider.ValueCommitted += delegate { _host.SaveSettings(); };
            field.Committed += delegate
            {
                int v;
                string t = field.Box.Text.Replace("%", "").Trim();
                if (!int.TryParse(t, out v)) { field.SetText(slider.Value.ToString()); return; }
                v = Math.Max(min, Math.Min(max, v));
                field.SetText(v.ToString());
                slider.Value = v;
                changed(v);
                _host.SaveSettings();
            };
            C.Controls.Add(slider);
            _y += Theme.S(42);
        }

        /// Готові кольори + «свій колір» (палітра) + поле HEX.
        private void ColorRow(string id, string label, string tip, Color current, Color[] choices, Action<Color, bool> changed)
        {
            FieldLabel(label, tip);
            _y += Theme.S(30);
            int d = Theme.S(30), x = 0;
            bool matched = false;
            foreach (Color col in choices)
            {
                Color c = col;
                Swatch sw = new Swatch();
                sw.Color = c;
                sw.Selected = c.ToArgb() == current.ToArgb();
                if (sw.Selected) matched = true;
                sw.Tip = tip + " " + Settings.ToHex(c);
                sw.Bounds = new Rectangle(x, _y, d, d);
                sw.Click += delegate { changed(c, true); };
                C.Controls.Add(sw);
                x += d + Theme.S(8);
            }
            Swatch custom = new Swatch();
            custom.Color = matched ? Theme.Surface : current;
            custom.Selected = !matched || _pickerOpen == id;
            custom.Glyph = "+";
            custom.Tip = "Свій колір: відкрити палітру.";
            custom.Bounds = new Rectangle(x, _y, d, d);
            custom.Click += delegate { _pickerOpen = _pickerOpen == id ? null : id; BuildSettings(); };
            C.Controls.Add(custom);
            _y += d + Theme.S(10);

            UiTextField hex = new UiTextField();
            hex.Swatch = current;
            hex.Tip = "Код кольору у форматі HEX, наприклад #E82430. Встав свій і натисни Enter.";
            hex.Bounds = new Rectangle(0, _y, Theme.S(150), Theme.S(32));
            hex.SetText(Settings.ToHex(current));
            hex.Committed += delegate
            {
                Color c;
                if (Settings.TryParseHex(hex.Box.Text, out c)) changed(c, true);
                else hex.SetText(Settings.ToHex(current));
            };
            C.Controls.Add(hex);
            _y += hex.Height + Theme.S(10);

            if (_pickerOpen == id)
            {
                UiColorPicker picker = new UiColorPicker();
                picker.Color = current;
                picker.Tip = "Квадрат — насиченість і яскравість, смуга знизу — відтінок.";
                picker.Bounds = new Rectangle(0, _y, Math.Min(C.Width, Theme.S(320)), Theme.S(170));
                picker.ColorChanged += delegate
                {
                    hex.SetText(Settings.ToHex(picker.Color));
                    hex.Swatch = picker.Color;
                    hex.Invalidate();
                    changed(picker.Color, false);
                };
                picker.ColorCommitted += delegate { changed(picker.Color, true); };
                C.Controls.Add(picker);
                _y += picker.Height + Theme.S(12);
            }
            _y += Theme.S(4);
        }

        private void AudioToggle(string spec, string title, string desc, string tip)
        {
            Settings s = _host.Settings;
            Toggle(title, desc, s.Audio.Contains(spec), tip, delegate(bool on)
            {
                if (on && !s.Audio.Contains(spec)) s.Audio.Add(spec);
                if (!on) s.Audio.Remove(spec);
                Restart();
            });
        }

        // ---- звук окремих програм ----

        private void AppAudioSection()
        {
            Settings s = _host.Settings;
            SubHeader("Звук окремих програм");
            if (!AppAudio.IsSupported)
            {
                Note("Потрібна Windows 10 версії 2004 або новіша.", Theme.TextDim);
                return;
            }
            Note("Наприклад: лише звук гри (без Discord) або «усе, крім Discord». Кожна програма — окрема доріжка. Програма може запускатися й пізніше — запис підхопить її сам.", Theme.TextDim);
            if (_host.Recorder.UsingObs)
                Note("З рушієм OBS працює лише «тільки ця програма». Доріжки «усе, крім…» OBS не вміє — вони пропускаються.", Theme.Warning);

            foreach (string spec in new List<string>(s.Audio))
            {
                if (!spec.StartsWith("app:") && !spec.StartsWith("appx:")) continue;
                AppTrackRow(spec);
            }

            UiButton add = new UiButton();
            add.Text = _appPickerOpen ? "Сховати список програм  ▴" : "Додати програму  ▾";
            add.FontSize = 9.5f;
            add.Size = new Size(Math.Max(Theme.S(180), add.PreferredWidth), Theme.S(32));
            add.Location = new Point(0, _y);
            add.Tip = "Показати запущені програми з вікнами. Клік по програмі додасть її звук окремою доріжкою.";
            add.Click += delegate { _appPickerOpen = !_appPickerOpen; BuildSettings(); };
            C.Controls.Add(add);
            _y += add.Height + Theme.S(10);

            if (_appPickerOpen)
            {
                List<RunningApp> apps = AppAudio.ListRunning();
                int x = 0, h = Theme.S(30), gap = Theme.S(6), shown = 0;
                foreach (RunningApp a in apps)
                {
                    if (s.Audio.Contains("app:" + a.Exe) || s.Audio.Contains("appx:" + a.Exe)) continue;
                    UiButton b = new UiButton();
                    b.Text = a.Name;
                    b.FontSize = 9f;
                    b.Tip = "Додати звук «" + a.Name + "» (" + a.Exe + ") окремою доріжкою. Режим «лише / усе, крім» можна змінити після додавання.";
                    b.Width = Math.Min(C.Width, Math.Max(Theme.S(60), b.PreferredWidth));
                    b.Height = h;
                    string exe = a.Exe;
                    b.Click += delegate
                    {
                        if (!s.Audio.Contains("app:" + exe)) s.Audio.Add("app:" + exe);
                        _appPickerOpen = false;
                        Restart();
                    };
                    if (x > 0 && x + b.Width > C.Width) { x = 0; _y += h + gap; }
                    b.Location = new Point(x, _y);
                    C.Controls.Add(b);
                    x += b.Width + gap;
                    shown++;
                }
                if (shown == 0) Note("Немає інших запущених програм з вікнами.", Theme.TextDim);
                else _y += h + Theme.S(14);
            }
        }

        private void AppTrackRow(string spec)
        {
            Settings s = _host.Settings;
            string exe = spec.Substring(spec.IndexOf(':') + 1);
            bool include = spec.StartsWith("app:");
            string name = AppAudio.DisplayName(exe);
            UiLabel l = FieldLabel(name, "Окрема доріжка зі звуком програми " + exe + ".");
            l.Height = Theme.S(22);
            _y += Theme.S(26);

            int x = 0, h = Theme.S(30), gap = Theme.S(6);
            string[] titles = { "Лише ця програма", "Усе, крім неї" };
            bool[] vals = { true, false };
            for (int i = 0; i < 2; i++)
            {
                UiButton b = new UiButton();
                b.Text = titles[i];
                b.FontSize = 9f;
                b.Checked = vals[i] == include;
                b.Tip = vals[i]
                    ? "Доріжка міститиме лише звук «" + name + "» (разом з її дочірніми процесами)."
                    : "Доріжка міститиме весь звук ПК, крім «" + name + "». Наприклад, усе, крім голосів з Discord.";
                b.Size = new Size(b.PreferredWidth, h);
                b.Location = new Point(x, _y);
                bool wantInclude = vals[i];
                b.Click += delegate
                {
                    if (wantInclude == include) return;
                    int idx = s.Audio.IndexOf(spec);
                    string ns = (wantInclude ? "app:" : "appx:") + exe;
                    if (idx >= 0 && !s.Audio.Contains(ns)) s.Audio[idx] = ns;
                    Restart();
                };
                C.Controls.Add(b);
                x += b.Width + gap;
            }
            UiButton remove = new UiButton();
            remove.Text = "Прибрати";
            remove.FontSize = 9f;
            remove.Tip = "Прибрати цю доріжку із запису.";
            remove.Size = new Size(remove.PreferredWidth, h);
            remove.Location = new Point(C.Width - remove.Width, _y);
            remove.Click += delegate { s.Audio.Remove(spec); Restart(); };
            C.Controls.Add(remove);
            _y += h + Theme.S(12);
        }

        private void HotkeyRow(string action)
        {
            Settings s = _host.Settings;
            FieldLabel(HotkeyActions.Title(action), null);
            _y += Theme.S(26);

            int passW = Theme.S(170);
            UiHotkeyBox box = new UiHotkeyBox();
            box.Binding = HotkeyBinding.Parse(s.GetHotkey(action));
            box.Tip = "Клікни й натисни нову клавішу, комбінацію або бічну кнопку миші. Esc — скасувати, Backspace — прибрати клавішу.";
            box.Bounds = new Rectangle(0, _y, C.Width - passW - Theme.S(12), Theme.S(34));
            box.CaptureStarted += delegate { _host.Hotkeys.Suspended = true; };
            box.CaptureEnded += delegate { _host.Hotkeys.Suspended = false; };
            box.Captured += delegate(object sender, HotkeyBinding b)
            {
                string conflict = null;
                if (!b.IsEmpty)
                {
                    foreach (string other in HotkeyActions.All)
                        if (other != action && b.SameAs(HotkeyBinding.Parse(s.GetHotkey(other)))) conflict = other;
                }
                if (conflict != null)
                {
                    _hotkeyMessage[action] = "Ця клавіша вже призначена на «" + HotkeyActions.Title(conflict) + "».";
                }
                else
                {
                    _hotkeyMessage.Remove(action);
                    s.SetHotkey(action, b.ToString());
                    _host.SaveSettings();
                    _host.ApplyHotkeys();
                    if (action == HotkeyActions.Overlay || action == HotkeyActions.Save) RefreshDock();
                }
                BeginInvoke(new MethodInvoker(BuildSettings));
            };
            C.Controls.Add(box);

            UiToggle pass = new UiToggle();
            pass.Label = "Пропускати в гру";
            pass.Checked = s.GetHotkeyPass(action);
            pass.Tip = "Увімкнено — натискання дійде і до гри (зручно, якщо клавіша в грі теж щось робить). Вимкнено — гра його не побачить.";
            pass.Bounds = new Rectangle(C.Width - passW, _y, passW, Theme.S(34));
            pass.CheckedChanged += delegate { s.SetHotkeyPass(action, pass.Checked); _host.SaveSettings(); _host.ApplyHotkeys(); BuildSettings(); };
            C.Controls.Add(pass);
            _y += Theme.S(38);

            HotkeyBinding cur = HotkeyBinding.Parse(s.GetHotkey(action));
            string msg;
            if (_hotkeyMessage.TryGetValue(action, out msg)) Note(msg, Theme.Danger);
            else if (cur.IsRiskySingleKey) Note("Одна клавіша без Ctrl/Alt спрацьовуватиме й під час набору тексту в грі.", Theme.Warning);
            else if (_host.Hotkeys.Problem(action) != null) Note(_host.Hotkeys.Problem(action), Theme.Warning);
            else _y += Theme.S(6);
        }

        private readonly Dictionary<string, string> _hotkeyMessage = new Dictionary<string, string>();

        private void GameRow(string exe)
        {
            Settings s = _host.Settings;
            string auto = s.GameSeen[exe];
            string custom;
            bool hasCustom = s.GameNames.TryGetValue(exe, out custom) && !string.IsNullOrEmpty(custom);
            string kind;
            if (!s.GameKind.TryGetValue(exe, out kind)) kind = "auto";
            string folderName = hasCustom ? custom : auto;

            UiLabel l = FieldLabel(auto, "Визначено автоматично для " + exe + ".");
            l.Height = Theme.S(22);
            l.Width = C.Width * 2 / 3;
            l.Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            UiLabel exeLabel = new UiLabel();
            exeLabel.Text = exe;
            exeLabel.TextFont = Theme.Font(8.5f, FontStyle.Regular);
            exeLabel.Color = Theme.TextDisabled;
            exeLabel.Flags = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            exeLabel.Bounds = new Rectangle(C.Width * 2 / 3, _y, C.Width / 3, Theme.S(22));
            C.Controls.Add(exeLabel);
            _y += Theme.S(26);

            // Авто / Гра / Не гра
            string[] titles = { "Авто", "Гра", "Не гра" };
            string[] values = { "auto", "game", "app" };
            string[] tips =
            {
                "Вирішувати автоматично: гра, якщо вона є в Steam/Epic або вікно на весь екран у момент збереження. Інакше — у Desktop.",
                "Завжди вважати грою: кліпи йдуть в окрему папку (назва нижче).",
                "Ніколи не вважати грою: кліпи йдуть у Desktop."
            };
            int x = 0, h = Theme.S(30), gap = Theme.S(6);
            for (int i = 0; i < 3; i++)
            {
                UiButton b = new UiButton();
                b.Text = titles[i];
                b.FontSize = 9f;
                b.Checked = kind == values[i];
                b.Tip = tips[i];
                b.Size = new Size(Math.Max(Theme.S(64), b.PreferredWidth), h);
                b.Location = new Point(x, _y);
                string v = values[i];
                b.Click += delegate
                {
                    if (v == "auto") s.GameKind.Remove(exe); else s.GameKind[exe] = v;
                    _host.SaveSettings();
                    BuildSettings();
                };
                C.Controls.Add(b);
                x += b.Width + gap;
            }
            _y += h + Theme.S(8);

            UiTextField name = new UiTextField();
            name.Tip = "Назва папки для кліпів цієї гри. Порожньо — назва за замовчуванням («" + auto + "»). Enter — зберегти; наявні кліпи переїдуть у нову папку. Однакова назва в кількох рядках = одна спільна папка.";
            name.Bounds = new Rectangle(0, _y, C.Width, Theme.S(32));
            name.SetText(folderName);
            name.Enabled = kind != "app";
            name.Committed += delegate
            {
                string v = GameDetect.Sanitize(name.Box.Text);
                if (string.IsNullOrEmpty(v) || v == auto) s.GameNames.Remove(exe);
                else s.GameNames[exe] = v;
                string now = string.IsNullOrEmpty(v) ? auto : v;
                if (now != folderName) MoveGameFolder(folderName, now);
                _host.SaveSettings();
                BeginInvoke(new MethodInvoker(delegate { BuildSettings(); BuildClips(); }));
            };
            C.Controls.Add(name);
            _y += Theme.S(46);
        }

        /// Переносить уже збережені кліпи зі старої папки гри в нову (якщо нова вже є — по файлу).
        private void MoveGameFolder(string oldName, string newName)
        {
            try
            {
                string root = _host.Settings.EffectiveClipsFolder;
                string from = Path.Combine(root, oldName), to = Path.Combine(root, newName);
                if (!Directory.Exists(from) || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return;
                if (!Directory.Exists(to))
                {
                    Directory.Move(from, to);
                }
                else
                {
                    foreach (string f in Directory.GetFiles(from))
                    {
                        string target = Path.Combine(to, Path.GetFileName(f));
                        string baseName = Path.GetFileNameWithoutExtension(f), ext = Path.GetExtension(f);
                        for (int i = 2; File.Exists(target); i++) target = Path.Combine(to, baseName + " (" + i + ")" + ext);
                        File.Move(f, target);
                    }
                    if (Directory.GetFileSystemEntries(from).Length == 0) Directory.Delete(from);
                }
                Log.Write("Папку гри перенесено: " + from + " → " + to);
            }
            catch (Exception ex)
            {
                Log.Write("Перенесення папки гри: " + ex.Message);
                ToastForm.Show("Не вдалося перенести кліпи", ex.Message, ToastForm.Kind.Error, 5000);
            }
        }

        private void ButtonRow(string label, string value, string button, string tip, EventHandler click)
        {
            FieldLabel(label, tip);
            _y += Theme.S(24);
            UiButton b = new UiButton();
            b.Text = button;
            b.FontSize = 9.5f;
            b.Tip = tip;
            b.Size = new Size(Math.Max(Theme.S(90), b.PreferredWidth), Theme.S(30));
            b.Location = new Point(C.Width - b.Width, _y);
            b.Click += click;
            C.Controls.Add(b);
            UiLabel v = new UiLabel();
            v.Text = value;
            v.Tip = value;
            v.TextFont = Theme.Font(9f, FontStyle.Regular);
            v.Color = Theme.TextDim;
            v.Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.PathEllipsis;
            v.Bounds = new Rectangle(0, _y, C.Width - b.Width - Theme.S(10), Theme.S(30));
            C.Controls.Add(v);
            _y += Theme.S(40);
        }

        private UiButton SmallButton(string text, EventHandler click)
        {
            UiButton b = new UiButton();
            b.Text = text;
            b.FontSize = 9.5f;
            b.Size = new Size(b.PreferredWidth, Theme.S(32));
            b.Click += click;
            C.Controls.Add(b);
            return b;
        }

        private string PickFolder(string description, string current)
        {
            TopMost = false;
            try
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = description;
                    d.ShowNewFolderButton = true;
                    if (Directory.Exists(current)) d.SelectedPath = current;
                    return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
                }
            }
            finally
            {
                TopMost = true;
            }
        }

        private void OpenText(string path)
        {
            try
            {
                if (!File.Exists(path)) File.WriteAllText(path, "");
                CloseOverlay();
                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex)
            {
                Log.Write("Відкрити файл: " + ex.Message);
            }
        }
    }

    // ---------------- картка кліпу ----------------

    internal sealed class ClipCard : UiControl
    {
        public readonly ClipInfo Clip;
        private Image _thumb;
        public event EventHandler OpenRequested;
        public event EventHandler FolderRequested;
        public event EventHandler Deleted;
        private bool _confirmDelete;
        private TextBox _rename;
        private Point _mouse;

        public ClipCard(ClipInfo clip)
        {
            Clip = clip;
            BackColor = Theme.Panel;
        }

        public void SetThumb(Image img)
        {
            DisposeThumb();
            _thumb = img;
            Invalidate();
        }

        public void DisposeThumb()
        {
            if (_thumb != null) { _thumb.Dispose(); _thumb = null; }
        }

        private Rectangle ThumbRect { get { return new Rectangle(0, 0, Width, Width * 9 / 16); } }

        private Rectangle IconRect(int i)    // 0 — папка, 1 — перейменувати, 2 — видалити (справа наліво)
        {
            int d = Theme.S(30), pad = Theme.S(8);
            return new Rectangle(Width - pad - d - i * (d + Theme.S(6)), pad, d, d);
        }

        private Rectangle ConfirmYes { get { Rectangle t = ThumbRect; return new Rectangle(t.Width / 2 - Theme.S(94), t.Height / 2 + Theme.S(4), Theme.S(90), Theme.S(32)); } }
        private Rectangle ConfirmNo { get { Rectangle t = ThumbRect; return new Rectangle(t.Width / 2 + Theme.S(4), t.Height / 2 + Theme.S(4), Theme.S(90), Theme.S(32)); } }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            _mouse = e.Location;
            Invalidate();
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _confirmDelete = false;
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left || _rename != null) return;
            if (_confirmDelete)
            {
                if (ConfirmYes.Contains(e.Location)) { Delete(); return; }
                _confirmDelete = false;
                Invalidate();
                return;
            }
            if (IconRect(0).Contains(e.Location)) { Raise(FolderRequested); return; }
            if (IconRect(1).Contains(e.Location)) { StartRename(); return; }
            if (IconRect(2).Contains(e.Location)) { _confirmDelete = true; Invalidate(); return; }
            Raise(OpenRequested);
        }

        private void Raise(EventHandler h)
        {
            if (h != null) h(this, EventArgs.Empty);
        }

        private void Delete()
        {
            try
            {
                DisposeThumb();
                Form owner = FindForm();
                if (!Native.MoveToRecycleBin(Clip.Path, owner != null ? owner.Handle : IntPtr.Zero)) throw new IOException("не вдалося перемістити в кошик");
                Log.Write("Кліп у кошику: " + Clip.Path);
            }
            catch (Exception ex)
            {
                Log.Write("Видалення кліпу: " + ex.Message);
            }
            Raise(Deleted);
        }

        private void StartRename()
        {
            Rectangle t = ThumbRect;
            _rename = new TextBox();
            _rename.BorderStyle = BorderStyle.FixedSingle;
            _rename.BackColor = Theme.Surface;
            _rename.ForeColor = Theme.Text;
            _rename.Font = Theme.Font(10f, FontStyle.Regular);
            _rename.Text = Path.GetFileNameWithoutExtension(Clip.Path);
            _rename.Bounds = new Rectangle(Theme.S(8), t.Bottom + Theme.S(8), Width - Theme.S(16), Theme.S(26));
            _rename.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; FinishRename(true); }
                else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; FinishRename(false); }
            };
            _rename.LostFocus += delegate { FinishRename(true); };
            Controls.Add(_rename);
            _rename.Focus();
            _rename.SelectAll();
        }

        private void FinishRename(bool commit)
        {
            if (_rename == null) return;
            TextBox tb = _rename;
            _rename = null;
            string name = GameDetect.Sanitize(tb.Text);
            Controls.Remove(tb);
            tb.Dispose();
            if (commit && !string.IsNullOrEmpty(name) && name != Path.GetFileNameWithoutExtension(Clip.Path))
            {
                string target = Path.Combine(Path.GetDirectoryName(Clip.Path), name + ".mp4");
                try
                {
                    if (File.Exists(target)) throw new IOException("файл з такою назвою вже є");
                    File.Move(Clip.Path, target);
                    Clip.Path = target;
                }
                catch (Exception ex)
                {
                    Log.Write("Перейменування: " + ex.Message);
                }
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            PaintParentBack(g);
            Rectangle all = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Theme.S(10);
            Theme.FillRounded(g, all, radius, Hover ? Theme.SurfaceHover : Theme.Surface);

            Rectangle t = ThumbRect;
            using (GraphicsPath clip = new GraphicsPath())
            {
                int d = radius * 2;
                clip.AddArc(t.X, t.Y, d, d, 180, 90);
                clip.AddArc(t.Right - d, t.Y, d, d, 270, 90);
                clip.AddLine(t.Right, t.Bottom, t.X, t.Bottom);
                clip.CloseFigure();
                g.SetClip(clip);
                if (_thumb != null) g.DrawImage(_thumb, t);
                else
                {
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(20, 22, 27))) g.FillRectangle(b, t);
                    if (Theme.HasIconFont)
                        Theme.DrawText(g, "\uE768", Theme.Icons(20f), Theme.TextDisabled, t, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                if (Hover)
                    using (SolidBrush shade = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillRectangle(shade, t);
                g.ResetClip();
            }

            // тривалість
            string dur = Clips.FormatDuration(Clip.Duration);
            if (dur.Length > 0)
            {
                Font df = Theme.Semibold(8.5f);
                Size ds = TextRenderer.MeasureText(dur, df);
                Rectangle dr = new Rectangle(t.Right - ds.Width - Theme.S(14), t.Bottom - ds.Height - Theme.S(10), ds.Width + Theme.S(8), ds.Height + Theme.S(2));
                Theme.FillRounded(g, dr, Theme.S(4), Color.FromArgb(200, 0, 0, 0));
                Theme.DrawText(g, dur, df, Color.White, dr, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // кнопки на превʼю
            if (Hover && !_confirmDelete && _rename == null)
            {
                string[] glyphs = { "\uE838", "\uE8AC", "\uE74D" };
                for (int i = 0; i < 3; i++)
                {
                    Rectangle r = IconRect(i);
                    bool over = r.Contains(_mouse);
                    using (SolidBrush b = new SolidBrush(over ? (i == 2 ? Theme.Danger : Theme.Accent) : Color.FromArgb(190, 20, 22, 27))) g.FillEllipse(b, r);
                    if (Theme.HasIconFont) Theme.DrawText(g, glyphs[i], Theme.Icons(9.5f), Color.White, r, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }
            if (_confirmDelete)
            {
                using (SolidBrush shade = new SolidBrush(Color.FromArgb(200, 10, 10, 12))) g.FillRectangle(shade, t);
                Theme.DrawText(g, "Видалити кліп у кошик?", Theme.Semibold(10.5f), Theme.Text, new Rectangle(0, t.Height / 2 - Theme.S(34), Width, Theme.S(30)), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                Theme.FillRounded(g, ConfirmYes, Theme.S(6), ConfirmYes.Contains(_mouse) ? Theme.Mix(Theme.Danger, Color.White, 0.15f) : Theme.Danger);
                Theme.DrawText(g, "Видалити", Theme.Font(9.5f, FontStyle.Regular), Color.White, ConfirmYes, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                Theme.FillRounded(g, ConfirmNo, Theme.S(6), ConfirmNo.Contains(_mouse) ? Theme.SurfaceHover : Theme.Surface);
                Theme.DrawText(g, "Скасувати", Theme.Font(9.5f, FontStyle.Regular), Theme.Text, ConfirmNo, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // підписи
            if (_rename == null)
            {
                string title = string.IsNullOrEmpty(Clip.Game) ? Path.GetFileNameWithoutExtension(Clip.Path) : Clip.Game;
                Theme.DrawText(g, title, Theme.Semibold(10f), Theme.Text, new Rectangle(Theme.S(10), t.Bottom + Theme.S(6), Width - Theme.S(20), Theme.S(22)),
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            }
            Theme.DrawText(g, When(Clip.Time) + " · " + Clips.FormatSize(Clip.Size), Theme.Font(8.5f, FontStyle.Regular), Theme.TextDim,
                new Rectangle(Theme.S(10), t.Bottom + Theme.S(30), Width - Theme.S(20), Theme.S(20)), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
        }

        private static string When(DateTime t)
        {
            DateTime now = DateTime.Now;
            if (t.Date == now.Date) return "сьогодні " + t.ToString("HH:mm");
            if (t.Date == now.Date.AddDays(-1)) return "вчора " + t.ToString("HH:mm");
            return t.ToString("dd.MM.yyyy HH:mm");
        }
    }
}
