// ReClowns — вбудований програвач кліпів в оверлеї.
// Відео декодує ffmpeg (за можливості — відеокартою) і віддає готові кадри потрібного розміру,
// звук (усі доріжки, змішані) — окремим ffmpeg у waveOut. Годинник — Stopwatch, звук іде паралельно.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace ReClowns
{
    // ================= відтворення звуку (waveOut) =================

    internal sealed class WaveOut : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr hwo, uint deviceId, ref WAVEFORMATEX fmt, IntPtr callback, IntPtr instance, uint flags);
        [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] private static extern int waveOutPause(IntPtr hwo);
        [DllImport("winmm.dll")] private static extern int waveOutRestart(IntPtr hwo);
        [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);
        [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);

        private const int Buffers = 8;
        private const uint WHDR_DONE = 1;
        private readonly IntPtr _h;
        private readonly IntPtr[] _hdr = new IntPtr[Buffers];
        private readonly IntPtr[] _data = new IntPtr[Buffers];
        private readonly bool[] _used = new bool[Buffers];
        private readonly int _bufBytes;
        private readonly uint _hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
        private readonly object _lock = new object();
        private bool _closed;

        public WaveOut(int rate, int channels, int bufferBytes)
        {
            WAVEFORMATEX f = new WAVEFORMATEX();
            f.wFormatTag = 1;
            f.nChannels = (ushort)channels;
            f.nSamplesPerSec = (uint)rate;
            f.wBitsPerSample = 16;
            f.nBlockAlign = (ushort)(channels * 2);
            f.nAvgBytesPerSec = (uint)(rate * channels * 2);
            int r = waveOutOpen(out _h, 0xFFFFFFFF, ref f, IntPtr.Zero, IntPtr.Zero, 0);
            if (r != 0) throw new Exception("waveOutOpen " + r);
            _bufBytes = bufferBytes;
            for (int i = 0; i < Buffers; i++)
            {
                _hdr[i] = Marshal.AllocHGlobal((int)_hdrSize);
                _data[i] = Marshal.AllocHGlobal(bufferBytes);
            }
        }

        private uint Flags(int i)
        {
            WAVEHDR h = (WAVEHDR)Marshal.PtrToStructure(_hdr[i], typeof(WAVEHDR));
            return h.dwFlags;
        }

        /// Записує шматок; чекає, поки звільниться буфер. false — якщо зупинено (cancel).
        public bool Write(byte[] data, int length, Func<bool> cancel)
        {
            int offset = 0;
            while (offset < length)
            {
                int free = -1;
                lock (_lock)
                {
                    if (_closed) return false;
                    for (int i = 0; i < Buffers; i++)
                        if (!_used[i] || (Flags(i) & WHDR_DONE) != 0) { free = i; break; }
                    if (free >= 0)
                    {
                        if (_used[free]) waveOutUnprepareHeader(_h, _hdr[free], _hdrSize);
                        int n = Math.Min(_bufBytes, length - offset);
                        Marshal.Copy(data, offset, _data[free], n);
                        WAVEHDR h = new WAVEHDR();
                        h.lpData = _data[free];
                        h.dwBufferLength = (uint)n;
                        Marshal.StructureToPtr(h, _hdr[free], false);
                        waveOutPrepareHeader(_h, _hdr[free], _hdrSize);
                        waveOutWrite(_h, _hdr[free], _hdrSize);
                        _used[free] = true;
                        offset += n;
                    }
                }
                if (free < 0)
                {
                    if (cancel()) return false;
                    Thread.Sleep(5);
                }
            }
            return true;
        }

        public void Pause() { lock (_lock) if (!_closed) waveOutPause(_h); }
        public void Resume() { lock (_lock) if (!_closed) waveOutRestart(_h); }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                waveOutReset(_h);
                for (int i = 0; i < Buffers; i++)
                {
                    if (_used[i]) waveOutUnprepareHeader(_h, _hdr[i], _hdrSize);
                }
                waveOutClose(_h);
                for (int i = 0; i < Buffers; i++)
                {
                    Marshal.FreeHGlobal(_hdr[i]);
                    Marshal.FreeHGlobal(_data[i]);
                }
            }
        }
    }

    // ================= рушій відтворення =================

    internal sealed class MediaInfo
    {
        public int Width, Height;
        public double Fps;
        public int AudioTracks;
        public double Duration;

        public static MediaInfo Probe(string path)
        {
            MediaInfo m = new MediaInfo();
            m.Duration = Clips.Mp4Duration(path);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Recorder.FfmpegPath, "-hide_banner -i \"" + path + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.StandardErrorEncoding = Encoding.UTF8;
                string err;
                using (Process p = Process.Start(psi))
                {
                    Native.AttachToKillJob(p.Handle);
                    err = p.StandardError.ReadToEnd();
                    p.WaitForExit(10000);
                }
                foreach (string line in err.Split('\n'))
                {
                    if (line.Contains("Stream #") && line.Contains("Audio:")) m.AudioTracks++;
                    if (line.Contains("Stream #") && line.Contains("Video:") && m.Width == 0)
                    {
                        Match size = Regex.Match(line, @", (\d{2,5})x(\d{2,5})");
                        if (size.Success) { m.Width = int.Parse(size.Groups[1].Value); m.Height = int.Parse(size.Groups[2].Value); }
                        Match fps = Regex.Match(line, @"([\d.]+) fps");
                        if (fps.Success) double.TryParse(fps.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out m.Fps);
                    }
                    if (m.Duration <= 0)
                    {
                        Match d = Regex.Match(line, @"Duration: (\d+):(\d+):([\d.]+)");
                        if (d.Success)
                            m.Duration = int.Parse(d.Groups[1].Value) * 3600 + int.Parse(d.Groups[2].Value) * 60
                                         + double.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Програвач, аналіз файлу: " + ex.Message);
            }
            if (m.Width <= 0 || m.Height <= 0) { m.Width = 1920; m.Height = 1080; }
            if (m.Fps <= 0) m.Fps = 30;
            return m;
        }
    }

    internal sealed class PlayerEngine : IDisposable
    {
        private readonly string _path;
        private readonly MediaInfo _info;
        private readonly int _w, _h, _fps;
        private readonly Stopwatch _clock = new Stopwatch();
        private double _startAt;
        private volatile bool _stop;
        private volatile bool _paused;
        private Process _vproc, _aproc;
        private Thread _vthread, _athread;
        private WaveOut _wave;
        public volatile float Volume = 1f;
        public volatile bool Ended;
        public event Action<byte[], int, int> FrameReady;   // кадр BGRA, ширина, висота (з фонового потоку)

        public PlayerEngine(string path, MediaInfo info, int width, int height)
        {
            _path = path;
            _info = info;
            _w = Math.Max(2, width & ~1);
            _h = Math.Max(2, height & ~1);
            _fps = info.Fps >= 50 ? 60 : 30;
        }

        public bool Paused { get { return _paused; } }

        public double Position
        {
            get { return Math.Min(_info.Duration > 0 ? _info.Duration : double.MaxValue, _startAt + _clock.Elapsed.TotalSeconds); }
        }

        public void Start(double at, bool paused)
        {
            StopInternal();
            _stop = false;
            Ended = false;
            _startAt = Math.Max(0, at);
            _paused = paused;
            _clock.Reset();

            string ff = Recorder.FfmpegPath;
            string ss = _startAt.ToString("0.###", CultureInfo.InvariantCulture);
            _vproc = StartFfmpeg("-hide_banner -loglevel error " + (Environment.OSVersion.Platform == PlatformID.Win32NT ? "-hwaccel d3d11va " : "") + "-ss " + ss + " -i \"" + _path + "\" -an -sn -vf \"fps=" + _fps
                + ",scale=" + _w + ":" + _h + ":flags=bilinear,format=bgra\" -f rawvideo pipe:1");
            if (_info.AudioTracks > 0)
            {
                string map;
                if (_info.AudioTracks == 1) map = "-map 0:a:0";
                else
                {
                    StringBuilder f = new StringBuilder();
                    for (int i = 0; i < _info.AudioTracks; i++) f.Append("[0:a:").Append(i).Append(']');
                    f.Append("amix=inputs=").Append(_info.AudioTracks).Append(":normalize=0[a]");
                    map = "-filter_complex \"" + f + "\" -map \"[a]\"";
                }
                try
                {
                    _wave = new WaveOut(48000, 2, 48000 * 4 / 20);   // буфери по 50 мс
                    _aproc = StartFfmpeg("-hide_banner -loglevel error -ss " + ss + " -i \"" + _path + "\" -vn -sn " + map + " -ac 2 -ar 48000 -f s16le pipe:1");
                }
                catch (Exception ex)
                {
                    Log.Write("Програвач, звук: " + ex.Message);
                    if (_wave != null) { _wave.Dispose(); _wave = null; }
                }
            }

            Process vp = _vproc, ap = _aproc;
            WaveOut wave = _wave;
            _vthread = new Thread(delegate() { VideoLoop(vp); });
            _vthread.IsBackground = true;
            _vthread.Name = "ReClowns player video";
            _vthread.Start();
            if (ap != null && wave != null)
            {
                _athread = new Thread(delegate() { AudioLoop(ap, wave); });
                _athread.IsBackground = true;
                _athread.Name = "ReClowns player audio";
                _athread.Start();
                if (paused) wave.Pause();
            }
            if (!paused) _clock.Start();
        }

        private static Process StartFfmpeg(string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(Recorder.FfmpegPath, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = Process.Start(psi);
            Native.AttachToKillJob(p.Handle);
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (!string.IsNullOrEmpty(e.Data)) Log.Write("[програвач] " + e.Data); };
            p.BeginErrorReadLine();
            return p;
        }

        private static bool ReadFull(Stream s, byte[] buf, int len)
        {
            int got = 0;
            while (got < len)
            {
                int n = s.Read(buf, got, len - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        private void VideoLoop(Process p)
        {
            int size = _w * _h * 4;
            byte[] frame = new byte[size];
            try
            {
                Stream s = p.StandardOutput.BaseStream;
                long k = 0;
                bool first = true;
                while (!_stop)
                {
                    if (!ReadFull(s, frame, size)) break;
                    double pts = (double)k / _fps;
                    k++;
                    // перший кадр показуємо одразу (у т.ч. на паузі), решту — за годинником
                    if (!first)
                    {
                        while (!_stop && _clock.Elapsed.TotalSeconds < pts) Thread.Sleep(_paused ? 15 : 2);
                        if (_stop) break;
                        if (_clock.Elapsed.TotalSeconds - pts > 0.25) continue;   // відстаємо — пропускаємо кадр
                    }
                    first = false;
                    Action<byte[], int, int> h = FrameReady;
                    if (h != null) h(frame, _w, _h);
                }
            }
            catch (Exception ex)
            {
                if (!_stop) Log.Write("Програвач, відео: " + ex.Message);
            }
            if (!_stop) Ended = true;
        }

        private void AudioLoop(Process p, WaveOut wave)
        {
            byte[] buf = new byte[48000 * 4 / 20];
            try
            {
                Stream s = p.StandardOutput.BaseStream;
                int n;
                while (!_stop && (n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    float vol = Volume;
                    if (vol < 0.999f)
                    {
                        for (int i = 0; i + 1 < n; i += 2)
                        {
                            int v = (short)(buf[i] | (buf[i + 1] << 8));
                            v = (int)(v * vol);
                            buf[i] = (byte)(v & 0xFF);
                            buf[i + 1] = (byte)((v >> 8) & 0xFF);
                        }
                    }
                    if (!wave.Write(buf, n, delegate { return _stop; })) break;
                }
            }
            catch (Exception ex)
            {
                if (!_stop) Log.Write("Програвач, звук: " + ex.Message);
            }
        }

        public void Pause()
        {
            if (_paused) return;
            _paused = true;
            _clock.Stop();
            if (_wave != null) _wave.Pause();
        }

        public void Resume()
        {
            if (Ended) { Start(0, false); return; }
            if (!_paused) return;
            _paused = false;
            if (_wave != null) _wave.Resume();
            _clock.Start();
        }

        private void StopInternal()
        {
            _stop = true;
            KillQuietly(_vproc);
            KillQuietly(_aproc);
            if (_wave != null) { try { _wave.Dispose(); } catch { } _wave = null; }
            if (_vthread != null) { _vthread.Join(1500); _vthread = null; }
            if (_athread != null) { _athread.Join(1500); _athread = null; }
            if (_vproc != null) { try { _vproc.Dispose(); } catch { } _vproc = null; }
            if (_aproc != null) { try { _aproc.Dispose(); } catch { } _aproc = null; }
        }

        private static void KillQuietly(Process p)
        {
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        public void Dispose()
        {
            StopInternal();
        }
    }

    // ================= вигляд програвача =================

    internal sealed class ClipPlayer : UiControl, IBackdropProvider
    {
        private readonly ClipInfo _clip;
        private readonly MediaInfo _info;
        private PlayerEngine _engine;
        private Bitmap _frame;
        private readonly object _frameLock = new object();
        private readonly UiButton _back = new UiButton();
        private readonly UiButton _folder = new UiButton();
        private readonly UiButton _external = new UiButton();
        private readonly UiButton _play = new UiButton();
        private readonly UiButton _prev = new UiButton();
        private readonly UiButton _next = new UiButton();
        private readonly UiButton _markIn = new UiButton();
        private readonly UiButton _markOut = new UiButton();
        private readonly UiButton _saveTrim = new UiButton();
        private readonly UiButton _clearTrim = new UiButton();
        private double _trimStart = -1, _trimEnd = -1;
        private bool _trimBusy;
        private readonly UiSlider _timeline = new UiSlider();
        private readonly UiSlider _volume = new UiSlider();
        private readonly UiButton _mute = new UiButton();
        private static int _volumeBeforeMute = 100;
        private readonly System.Windows.Forms.Timer _tick = new System.Windows.Forms.Timer();
        private static int _savedVolume = 100;

        public event EventHandler CloseRequested;
        public event EventHandler FolderRequested;
        public event EventHandler ExternalRequested;
        public event EventHandler PrevRequested;
        public event EventHandler NextRequested;
        public event EventHandler<ClipSavedEventArgs> TrimSaved;

        private int TopBar { get { return Theme.S(48); } }
        private int Controls_H { get { return Theme.S(100); } }

        public ClipPlayer(ClipInfo clip, bool hasPrev, bool hasNext)
        {
            _clip = clip;
            _info = MediaInfo.Probe(clip.Path);
            Cursor = Cursors.Default;

            _back.Text = "Усі кліпи";
            _back.Glyph = "\uE72B";
            _back.Tip = "Повернутися до списку кліпів (Esc).";
            _back.Click += delegate { Raise(CloseRequested); };
            _folder.Text = "Показати в папці";
            _folder.Glyph = "\uE838";
            _folder.Tip = "Відкрити папку з цим кліпом у провіднику Windows.";
            _folder.Click += delegate { Raise(FolderRequested); };
            _external.Text = "Відкрити в плеєрі";
            _external.Glyph = "\uE8A7";
            _external.Tip = "Відкрити кліп у програвачі Windows за замовчуванням.";
            _external.Click += delegate { Raise(ExternalRequested); };
            foreach (UiButton b in new UiButton[] { _back, _folder, _external })
            {
                b.FontSize = 9.5f;
                b.Size = new Size(b.PreferredWidth, Theme.S(34));
                Controls.Add(b);
            }

            _prev.Glyph = "\uE892";
            _prev.Text = Theme.HasIconFont ? null : "⏮";
            _prev.Tip = "Попередній (новіший) кліп — PageUp.";
            _prev.Enabled = hasPrev;
            _prev.Click += delegate { Raise(PrevRequested); };
            Controls.Add(_prev);
            _next.Glyph = "\uE893";
            _next.Text = Theme.HasIconFont ? null : "⏭";
            _next.Tip = "Наступний (старіший) кліп — PageDown.";
            _next.Enabled = hasNext;
            _next.Click += delegate { Raise(NextRequested); };
            Controls.Add(_next);

            _markIn.Text = "[  Початок";
            _markIn.Tip = "Обрізка: поставити початок у поточному місці (клавіша I).";
            _markIn.Click += delegate { MarkIn(); };
            _markOut.Text = "Кінець  ]";
            _markOut.Tip = "Обрізка: поставити кінець у поточному місці (клавіша O).";
            _markOut.Click += delegate { MarkOut(); };
            _saveTrim.Text = "Зберегти обрізане";
            _saveTrim.Glyph = "\uE74E";
            _saveTrim.Primary = true;
            _saveTrim.Tip = "Зберегти вибраний відрізок окремим файлом поруч з оригіналом. Без перекодування — миттєво; межі прилипають до найближчої секунди. Оригінал не змінюється.";
            _saveTrim.Click += delegate { SaveTrim(); };
            _clearTrim.Glyph = "\uE711";
            _clearTrim.Text = Theme.HasIconFont ? null : "✕";
            _clearTrim.Tip = "Скинути позначки обрізки.";
            _clearTrim.Click += delegate { _trimStart = _trimEnd = -1; UpdateTrimUi(); };
            foreach (UiButton b in new UiButton[] { _markIn, _markOut, _saveTrim })
            {
                b.FontSize = 9.5f;
                Controls.Add(b);
            }
            Controls.Add(_clearTrim);

            _play.Glyph = "\uE769";
            _play.Text = Theme.HasIconFont ? null : "❚❚";
            _play.Tip = "Пауза / відтворення (пробіл). Стрілки ← → — перемотати на 5 секунд.";
            _play.Click += delegate { TogglePause(); };
            Controls.Add(_play);

            _timeline.Minimum = 0;
            _timeline.Maximum = Math.Max(1, (int)(_info.Duration * 10));
            _timeline.Tip = "Перемотування: клікни або потягни.";
            _timeline.ValueCommitted += delegate { Seek(_timeline.Value / 10.0); };
            Controls.Add(_timeline);

            _volume.Minimum = 0;
            _volume.Maximum = 100;
            _volume.Value = _savedVolume;
            _volume.Tip = "Гучність програвача (на сам кліп не впливає).";
            _volume.ValueChanged += delegate { _savedVolume = _volume.Value; if (_engine != null) _engine.Volume = _volume.Value / 100f; };
            Controls.Add(_volume);

            // кнопка-динамік: клік — вимкнути звук / повернути як було
            _mute.Tip = "Вимкнути / увімкнути звук (M).";
            _mute.Click += delegate { ToggleMute(); };
            UpdateMuteGlyph();
            _volume.ValueChanged += delegate { UpdateMuteGlyph(); };
            Controls.Add(_mute);

            UpdateTrimUi();
            _tick.Interval = 100;
            _tick.Tick += delegate { UpdateTimeline(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            BeginInvoke(new MethodInvoker(delegate { StartAt(0, false); }));
            _tick.Start();
        }

        private void Raise(EventHandler h)
        {
            if (h != null) h(this, EventArgs.Empty);
        }

        // ---------- розкладка ----------

        private Rectangle VideoArea
        {
            get { return new Rectangle(0, TopBar, Width, Math.Max(10, Height - TopBar - Controls_H)); }
        }

        private Rectangle VideoRect
        {
            get
            {
                Rectangle a = VideoArea;
                double ar = (double)_info.Width / _info.Height;
                int w = a.Width, h = (int)(a.Width / ar);
                if (h > a.Height) { h = a.Height; w = (int)(h * ar); }
                return new Rectangle(a.X + (a.Width - w) / 2, a.Y + (a.Height - h) / 2, w, h);
            }
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            _back.Location = new Point(0, (TopBar - _back.Height) / 2 - Theme.S(4));
            _external.Location = new Point(Width - _external.Width, _back.Top);
            _folder.Location = new Point(_external.Left - _folder.Width - Theme.S(8), _back.Top);
            int cy = Height - Controls_H;
            // рядок 1: шкала часу на всю ширину
            _timeline.Bounds = new Rectangle(0, cy + Theme.S(8), Width, Theme.S(30));
            // рядок 2: кнопки
            int bh = Theme.S(40);
            int by = cy + Theme.S(50);
            _prev.Bounds = new Rectangle(0, by, bh, bh);
            _play.Bounds = new Rectangle(_prev.Right + Theme.S(6), by, bh, bh);
            _next.Bounds = new Rectangle(_play.Right + Theme.S(6), by, bh, bh);
            int volW = Theme.S(100);
            _volume.Bounds = new Rectangle(Width - volW, by + (bh - Theme.S(30)) / 2, volW, Theme.S(30));
            _mute.Bounds = new Rectangle(_volume.Left - Theme.S(36), by + (bh - Theme.S(32)) / 2, Theme.S(32), Theme.S(32));
            int x = _volume.Left - Theme.S(40);
            int th = Theme.S(34), ty = by + (bh - th) / 2;
            _clearTrim.Bounds = new Rectangle(x - th, ty, th, th);
            x = _clearTrim.Left - Theme.S(6);
            foreach (UiButton b in new UiButton[] { _saveTrim, _markOut, _markIn })
            {
                b.Size = new Size(b.PreferredWidth, th);
                b.Location = new Point(x - b.Width, ty);
                x = b.Left - Theme.S(6);
            }
        }

        // ---------- керування ----------

        private void StartAt(double at, bool paused)
        {
            if (_engine != null) { _engine.Dispose(); _engine = null; }
            Rectangle vr = VideoRect;
            if (vr.Width < 4 || vr.Height < 4 || Recorder.FfmpegPath == null) return;
            PlayerEngine e = new PlayerEngine(_clip.Path, _info, vr.Width, vr.Height);
            e.Volume = _volume.Value / 100f;
            e.FrameReady += OnFrame;
            _engine = e;
            try
            {
                e.Start(at, paused);
            }
            catch (Exception ex)
            {
                Log.Write("Програвач: " + ex.Message);
            }
            UpdatePlayButton();
        }

        public void TogglePause()
        {
            if (_engine == null) return;
            if (_engine.Paused || _engine.Ended) _engine.Resume(); else _engine.Pause();
            UpdatePlayButton();
        }

        public void SeekBy(double seconds)
        {
            if (_engine == null) return;
            Seek(_engine.Position + seconds);
        }

        public void Seek(double t)
        {
            bool paused = _engine != null && _engine.Paused;
            t = Math.Max(0, Math.Min(Math.Max(0, _info.Duration - 0.1), t));
            StartAt(t, paused);
            UpdateTimeline();
        }

        private void UpdatePlayButton()
        {
            bool playing = _engine != null && !_engine.Paused && !_engine.Ended;
            _play.Glyph = playing ? "\uE769" : "\uE768";
            if (!Theme.HasIconFont) _play.Text = playing ? "❚❚" : "▶";
            _play.Invalidate();
        }

        private void UpdateTimeline()
        {
            if (_engine == null) return;
            if (!_timeline.IsDragging) _timeline.Value = (int)(_engine.Position * 10);
            if (_engine.Ended) UpdatePlayButton();
            Invalidate(TimeRect);
        }

        private void OnFrame(byte[] data, int w, int h)
        {
            lock (_frameLock)
            {
                if (_frame == null || _frame.Width != w || _frame.Height != h)
                {
                    if (_frame != null) _frame.Dispose();
                    _frame = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                }
                BitmapData bd = _frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    if (bd.Stride == w * 4) Marshal.Copy(data, 0, bd.Scan0, w * h * 4);
                    else for (int y = 0; y < h; y++) Marshal.Copy(data, y * w * 4, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), w * 4);
                }
                finally
                {
                    _frame.UnlockBits(bd);
                }
            }
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new MethodInvoker(delegate { Invalidate(VideoRect); }));
            }
            catch
            {
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left && VideoRect.Contains(e.Location)) TogglePause();
        }

        // ---------- малювання ----------

        public void PaintBackdrop(Graphics g, Rectangle rect)
        {
            IBackdropProvider p = Parent as IBackdropProvider;
            if (p != null) p.PaintBackdrop(g, new Rectangle(rect.X + Left, rect.Y + Top, rect.Width, rect.Height));
            else g.Clear(Theme.Panel);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // назва
            string title = (string.IsNullOrEmpty(_clip.Game) ? Path.GetFileNameWithoutExtension(_clip.Path) : _clip.Game);
            int tx = _back.Right + Theme.S(14);
            Theme.DrawText(g, title, Theme.Semibold(12f), Theme.Text, new Rectangle(tx, 0, Math.Max(10, _folder.Left - tx - Theme.S(10)), TopBar - Theme.S(8)),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            // відео
            Rectangle va = VideoArea;
            Theme.FillRounded(g, va, Theme.S(10), Color.FromArgb(8, 8, 10));
            Rectangle vr = VideoRect;
            lock (_frameLock)
            {
                if (_frame != null)
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImageUnscaled(_frame, vr.X, vr.Y);
                }
            }
            if (_engine != null && _engine.Paused && _frame != null && Theme.HasIconFont)
            {
                int d = Theme.S(64);
                Rectangle c = new Rectangle(vr.X + (vr.Width - d) / 2, vr.Y + (vr.Height - d) / 2, d, d);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillEllipse(b, c);
                Theme.DrawText(g, "\uE768", Theme.Icons(20f), Color.White, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // час і відрізок обрізки
            double pos = _engine != null ? _engine.Position : 0;
            string time = Fmt(pos) + " / " + Fmt(_info.Duration);
            if (_trimStart >= 0 || _trimEnd >= 0)
            {
                double ts = _trimStart >= 0 ? _trimStart : 0, te = _trimEnd >= 0 ? _trimEnd : _info.Duration;
                time += "    ✂ " + Fmt(ts) + "–" + Fmt(te) + " (" + Fmt(Math.Max(0, te - ts)) + ")";
            }
            Theme.DrawText(g, time, Theme.Font(9.5f, FontStyle.Regular), Theme.TextDim, TimeRect, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        public void ToggleMute()
        {
            if (_volume.Value > 0)
            {
                _volumeBeforeMute = _volume.Value;
                _volume.Value = 0;
            }
            else _volume.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : 100;
            _savedVolume = _volume.Value;
            if (_engine != null) _engine.Volume = _volume.Value / 100f;
            UpdateMuteGlyph();
        }

        private void UpdateMuteGlyph()
        {
            bool muted = _volume.Value <= 0;
            _mute.Glyph = muted ? "\uE74F" : "\uE767";
            _mute.Text = Theme.HasIconFont ? null : (muted ? "🔇" : "🔊");
            _mute.Invalidate();
        }

        private Rectangle TimeRect
        {
            get { return new Rectangle(_next.Right + Theme.S(14), _play.Top, Math.Max(10, _markIn.Left - _next.Right - Theme.S(20)), _play.Height); }
        }

        private static string Fmt(double sec)
        {
            int s = (int)Math.Floor(Math.Max(0, sec));
            return (s / 60) + ":" + (s % 60).ToString("00");
        }

        // ---------- обрізка ----------

        public void MarkIn()
        {
            if (_engine == null) return;
            _trimStart = _engine.Position;
            if (_trimEnd >= 0 && _trimEnd <= _trimStart + 0.5) _trimEnd = -1;
            UpdateTrimUi();
        }

        public void MarkOut()
        {
            if (_engine == null) return;
            _trimEnd = _engine.Position;
            if (_trimStart >= 0 && _trimStart >= _trimEnd - 0.5) _trimStart = -1;
            UpdateTrimUi();
        }

        private void UpdateTrimUi()
        {
            _timeline.RangeStart = _trimStart >= 0 ? (int)(_trimStart * 10) : -1;
            _timeline.RangeEnd = _trimEnd >= 0 ? (int)(_trimEnd * 10) : -1;
            bool any = _trimStart >= 0 || _trimEnd >= 0;
            _saveTrim.Enabled = any && !_trimBusy;
            _saveTrim.Text = _trimBusy ? "Зберігаю…" : "Зберегти обрізане";
            _clearTrim.Enabled = any;
            _timeline.Invalidate();
            _saveTrim.Invalidate();
            _clearTrim.Invalidate();
            Invalidate(TimeRect);
        }

        private void SaveTrim()
        {
            if (_trimBusy) return;
            double s = _trimStart >= 0 ? _trimStart : 0, e = _trimEnd >= 0 ? _trimEnd : _info.Duration;
            if (e - s < 1)
            {
                ToastForm.Show("Замалий відрізок", "Обрізаний кліп має бути щонайменше 1 секунду", ToastForm.Kind.Error, 3000);
                return;
            }
            _trimBusy = true;
            UpdateTrimUi();
            string src = _clip.Path;
            string dir = Path.GetDirectoryName(src);
            string baseName = Path.GetFileNameWithoutExtension(src) + " (обрізано)";
            string dst = Path.Combine(dir, baseName + ".mp4");
            for (int i = 2; File.Exists(dst); i++) dst = Path.Combine(dir, baseName + " " + i + ".mp4");
            string args = "-hide_banner -loglevel error -y -ss " + s.ToString("0.###", CultureInfo.InvariantCulture) + " -i \"" + src + "\" -t "
                + (e - s).ToString("0.###", CultureInfo.InvariantCulture) + " -map 0 -c copy -avoid_negative_ts make_zero -movflags +faststart \"" + dst + "\"";
            ThreadPool.QueueUserWorkItem(delegate
            {
                ClipSavedEventArgs r = new ClipSavedEventArgs();
                r.Game = _clip.Game;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Recorder.FfmpegPath, args);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardError = true;
                    psi.StandardErrorEncoding = Encoding.UTF8;
                    using (Process p = Process.Start(psi))
                    {
                        Native.AttachToKillJob(p.Handle);
                        string err = p.StandardError.ReadToEnd();
                        p.WaitForExit(60000);
                        if (p.ExitCode != 0) throw new Exception(err.Trim());
                    }
                    r.Path = dst;
                    r.Seconds = Clips.Mp4Duration(dst);
                    Log.Write("Обрізаний кліп: " + dst);
                }
                catch (Exception ex)
                {
                    r.Error = ex.Message;
                    Log.Write("Обрізка: " + ex.Message);
                }
                try
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        _trimBusy = false;
                        if (r.Path != null) { _trimStart = _trimEnd = -1; }
                        UpdateTrimUi();
                        EventHandler<ClipSavedEventArgs> h = TrimSaved;
                        if (h != null) h(this, r);
                    }));
                }
                catch
                {
                }
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tick.Stop();
                _tick.Dispose();
                if (_engine != null) { _engine.FrameReady -= OnFrame; _engine.Dispose(); _engine = null; }
                lock (_frameLock) { if (_frame != null) { _frame.Dispose(); _frame = null; } }
            }
            base.Dispose(disposing);
        }
    }
}
