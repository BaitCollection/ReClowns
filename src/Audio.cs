// ReClowns — запис звуку через WASAPI.
// Кожен вибраний пристрій = окрема доріжка. Звук приводиться до 48 кГц стерео float
// і віддається в ffmpeg через named pipe рівно в реальному часі (тиша доповнюється сама),
// тому звук не "з'їжджає" і не пропадає, навіть якщо пристрій відключили.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;

namespace ReClowns
{
    // ================= COM-інтерфейси WASAPI =================

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTYKEY
    {
        public Guid fmtid;
        public int pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointerValue;
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    internal sealed class AudioDeviceInfo
    {
        public string Id;
        public string Name;
        public bool IsOutput;
    }

    internal static class AudioDevices
    {
        public const int eRender = 0;
        public const int eCapture = 1;
        public const int eConsole = 0;
        public const int DEVICE_STATE_ACTIVE = 1;
        private static readonly Guid ClsidEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static PROPERTYKEY PkeyFriendlyName = MakeKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        private static PROPERTYKEY MakeKey(Guid g, int pid)
        {
            PROPERTYKEY k = new PROPERTYKEY();
            k.fmtid = g;
            k.pid = pid;
            return k;
        }

        public static IMMDeviceEnumerator CreateEnumerator()
        {
            return (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidEnumerator));
        }

        public static string GetName(IMMDevice dev)
        {
            IPropertyStore store = null;
            try
            {
                if (dev.OpenPropertyStore(0, out store) != 0 || store == null) return null;
                PROPVARIANT pv;
                PROPERTYKEY key = PkeyFriendlyName;
                if (store.GetValue(ref key, out pv) != 0) return null;
                string name = null;
                if (pv.vt == 31 && pv.pointerValue != IntPtr.Zero) name = Marshal.PtrToStringUni(pv.pointerValue); // VT_LPWSTR
                PropVariantClear(ref pv);
                return name;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (store != null) Marshal.ReleaseComObject(store);
            }
        }

        public static List<AudioDeviceInfo> List(bool outputs)
        {
            List<AudioDeviceInfo> list = new List<AudioDeviceInfo>();
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return list;
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection col = null;
            try
            {
                en = CreateEnumerator();
                if (en.EnumAudioEndpoints(outputs ? eRender : eCapture, DEVICE_STATE_ACTIVE, out col) != 0 || col == null) return list;
                int count;
                col.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    try
                    {
                        string id;
                        dev.GetId(out id);
                        AudioDeviceInfo info = new AudioDeviceInfo();
                        info.Id = id;
                        info.Name = GetName(dev) ?? id;
                        info.IsOutput = outputs;
                        list.Add(info);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(dev);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Список аудіопристроїв: " + ex.Message);
            }
            finally
            {
                if (col != null) Marshal.ReleaseComObject(col);
                if (en != null) Marshal.ReleaseComObject(en);
            }
            return list;
        }

        public static string DefaultId(IMMDeviceEnumerator en, bool output)
        {
            IMMDevice dev;
            if (en.GetDefaultAudioEndpoint(output ? eRender : eCapture, eConsole, out dev) != 0 || dev == null) return null;
            try
            {
                string id;
                dev.GetId(out id);
                return id;
            }
            finally
            {
                Marshal.ReleaseComObject(dev);
            }
        }

        /// Назва доріжки для специфікації "out:default", "in:{id}" і т.д.
        public static string Describe(string spec)
        {
            bool output = spec.StartsWith("out:");
            string id = spec.Substring(spec.IndexOf(':') + 1);
            if (spec.StartsWith("app:")) return AppAudio.DisplayName(id);
            if (spec.StartsWith("appx:")) return "Усе, крім " + AppAudio.DisplayName(id);
            if (id == "default") return output ? "Системний звук" : "Мікрофон";
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return id;
            foreach (AudioDeviceInfo d in List(output))
                if (d.Id == id) return d.Name;
            return output ? "Вихід (відключено)" : "Мікрофон (відключено)";
        }
    }

    // ================= FIFO для стерео float =================

    internal sealed class StereoFifo
    {
        private readonly float[] _buf;   // інтерлівд L,R
        private int _read, _count;       // у семплах (float)
        private readonly object _lock = new object();

        public StereoFifo(int capacityFrames)
        {
            _buf = new float[capacityFrames * 2];
        }

        public int Frames
        {
            get { lock (_lock) return _count / 2; }
        }

        public void Clear()
        {
            lock (_lock) { _read = 0; _count = 0; }
        }

        public void Write(float[] data, int frames)
        {
            lock (_lock)
            {
                int n = frames * 2;
                if (n > _buf.Length) n = _buf.Length;
                int overflow = _count + n - _buf.Length;
                if (overflow > 0) { _read = (_read + overflow) % _buf.Length; _count -= overflow; }
                int w = (_read + _count) % _buf.Length;
                for (int i = 0; i < n; i++)
                {
                    _buf[w] = data[i];
                    w++;
                    if (w == _buf.Length) w = 0;
                }
                _count += n;
            }
        }

        public void Drop(int frames)
        {
            lock (_lock)
            {
                int n = Math.Min(frames * 2, _count);
                _read = (_read + n) % _buf.Length;
                _count -= n;
            }
        }

        public int Read(float[] dst, int frames)
        {
            lock (_lock)
            {
                int n = Math.Min(frames * 2, _count);
                for (int i = 0; i < n; i++)
                {
                    dst[i] = _buf[_read];
                    _read++;
                    if (_read == _buf.Length) _read = 0;
                }
                _count -= n;
                return n / 2;
            }
        }
    }

    // ================= Одна доріжка: захоплення + подача в ffmpeg =================

    internal sealed class AudioTrack
    {
        public const int Rate = 48000;
        private const double LagSeconds = 0.06;   // джиттер-буфер
        private const int MaxQueueFrames = Rate / 6;

        public readonly string Spec;
        public readonly string Title;
        public readonly string PipeName;
        public volatile bool Muted;               // доріжка лишається, але пише тишу
        public volatile float Level;              // пік останнього шматка (0..1) — для індикатора в оверлеї
        public volatile float Gain = 1f;          // гучність доріжки (1 — без змін, до 2 — підсилення)
        public string Kind { get { return _kind; } }
        public bool IsInput { get { return _kind == "in"; } }

        private readonly string _kind;       // out | in | app (лише програма) | appx (усе, крім програми)
        private readonly string _deviceId;   // "default"/id пристрою або ім'я exe програми
        private readonly StereoFifo _fifo = new StereoFifo(Rate * 4);
        private volatile bool _stop;
        private Thread _captureThread, _pipeThread;
        private NamedPipeServerStream _pipe;

        public AudioTrack(string spec, string pipeName)
        {
            Spec = spec;
            _kind = spec.Substring(0, Math.Max(0, spec.IndexOf(':')));
            _deviceId = spec.Substring(spec.IndexOf(':') + 1);
            PipeName = pipeName;
            Title = AudioDevices.Describe(spec);
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 1 << 16);
        }

        public void Start()
        {
            _captureThread = new Thread(CaptureLoop);
            _captureThread.IsBackground = true;
            _captureThread.Name = "ReClowns audio capture";
            _captureThread.SetApartmentState(ApartmentState.MTA);   // WASAPI / звук програм потребують COM
            _captureThread.Start();

            _pipeThread = new Thread(PipeLoop);
            _pipeThread.IsBackground = true;
            _pipeThread.Name = "ReClowns audio pipe";
            _pipeThread.Priority = ThreadPriority.AboveNormal;
            _pipeThread.Start();
        }

        /// Позначає доріжку як ту, що зупиняється: обрив каналу після цього — не помилка.
        public void BeginStop() { _stop = true; }

        public void Stop()
        {
            _stop = true;
            try { _pipe.Dispose(); } catch { }
            if (_pipeThread != null) _pipeThread.Join(2000);
            if (_captureThread != null) _captureThread.Join(2000);
        }

        // ---------- подача в ffmpeg рівно в реальному часі ----------
        private void PipeLoop()
        {
            try
            {
                _pipe.WaitForConnection();
            }
            catch
            {
                return;
            }

            _fifo.Clear();
            Stopwatch sw = Stopwatch.StartNew();
            long written = 0;
            float[] samples = new float[Rate * 2];
            byte[] bytes = new byte[Rate * 2 * 4];

            try
            {
                while (!_stop)
                {
                    long due = (long)((sw.Elapsed.TotalSeconds - LagSeconds) * Rate) - written;
                    if (due > 0)
                    {
                        int frames = (int)Math.Min(due, Rate / 2);
                        int excess = _fifo.Frames - frames - (int)(LagSeconds * Rate) - Rate / 50;
                        if (excess > 0) _fifo.Drop(excess);  // пристрій "випереджає" — скидаємо зайве

                        int got = _fifo.Read(samples, frames);
                        if (got < frames) Array.Clear(samples, got * 2, (frames - got) * 2); // тиша
                        if (Muted) Array.Clear(samples, 0, frames * 2);
                        float gain = Gain;
                        if (gain < 0.999f || gain > 1.001f)
                        {
                            for (int i = 0; i < frames * 2; i++)
                            {
                                float v = samples[i] * gain;
                                samples[i] = v > 1f ? 1f : (v < -1f ? -1f : v);
                            }
                        }
                        float pk = 0f;
                        for (int i = 0; i < frames * 2; i++)
                        {
                            float v = samples[i];
                            if (v < 0) v = -v;
                            if (v > pk) pk = v;
                        }
                        Level = pk;
                        Buffer.BlockCopy(samples, 0, bytes, 0, frames * 8);
                        _pipe.Write(bytes, 0, frames * 8);
                        written += frames;
                    }
                    Thread.Sleep(5);
                }
            }
            catch (Exception ex)
            {
                if (!_stop) Log.Write("Аудіо-доріжка «" + Title + "»: потік до ffmpeg закрився (" + ex.Message + ")");
            }
        }

        // ---------- захоплення WASAPI з автоматичним перепідключенням ----------
        private void CaptureLoop()
        {
            while (!_stop)
            {
                try
                {
                    if (_kind == "app" || _kind == "appx") RunAppCapture();
                    else RunDeviceCapture(_kind == "out", _deviceId, null);
                }
                catch (Exception ex)
                {
                    Log.Write("Аудіо «" + Title + "»: " + ex.Message);
                }
                for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(100);
            }
        }

        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        private static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");

        /// Формат захоплення + робочі буфери для перетворення в 48 кГц стерео float.
        private sealed class CaptureFormat
        {
            public int Channels, Rate, BlockAlign, BytesPerSample;
            public bool IsFloat;
            public byte[] Raw = new byte[0];
            public float[] Stereo = new float[0];
            public float[] Resampled = new float[0];
            public Resampler Resampler;

            public CaptureFormat(int channels, int rate, int blockAlign, bool isFloat)
            {
                Channels = channels;
                Rate = rate;
                BlockAlign = blockAlign;
                IsFloat = isFloat;
                BytesPerSample = blockAlign / Math.Max(1, channels);
                Resampler = new Resampler(rate, AudioTrack.Rate);
            }
        }

        /// Забирає всі готові пакети з WASAPI у FIFO. false — пристрій/програма недоступні (треба перепідключитись).
        private bool DrainPackets(IAudioCaptureClient capture, CaptureFormat f)
        {
            while (true)
            {
                int packet;
                int hr = capture.GetNextPacketSize(out packet);
                if (hr != 0) { Log.Write("Аудіо «" + Title + "»: джерело недоступне (0x" + hr.ToString("X8") + "), перепідключаюсь"); return false; }
                if (packet == 0) return true;

                IntPtr data;
                int frames, bflags;
                long p1, p2;
                hr = capture.GetBuffer(out data, out frames, out bflags, out p1, out p2);
                if (hr != 0) { Log.Write("Аудіо «" + Title + "»: GetBuffer 0x" + hr.ToString("X8")); return false; }

                if (f.Stereo.Length < frames * 2) f.Stereo = new float[frames * 2];
                if ((bflags & 0x2) != 0) // AUDCLNT_BUFFERFLAGS_SILENT
                {
                    Array.Clear(f.Stereo, 0, frames * 2);
                }
                else
                {
                    int n = frames * f.BlockAlign;
                    if (f.Raw.Length < n) f.Raw = new byte[n];
                    Marshal.Copy(data, f.Raw, 0, n);
                    ToStereo(f.Raw, frames, f.Channels, f.BytesPerSample, f.IsFloat, f.Stereo);
                }
                capture.ReleaseBuffer(frames);

                if (f.Rate == Rate)
                {
                    _fifo.Write(f.Stereo, frames);
                }
                else
                {
                    int maxOut = (int)((long)frames * Rate / f.Rate) + 4;
                    if (f.Resampled.Length < maxOut * 2) f.Resampled = new float[maxOut * 2];
                    int outFrames = f.Resampler.Process(f.Stereo, frames, f.Resampled);
                    _fifo.Write(f.Resampled, outFrames);
                }
                if (_fifo.Frames > MaxQueueFrames * 4) _fifo.Drop(_fifo.Frames - MaxQueueFrames);
            }
        }

        /// Звичайний пристрій: вихід (loopback) або мікрофон. abort — додаткова умова виходу (може бути null).
        private void RunDeviceCapture(bool output, string deviceId, Func<bool> abort)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            object o;
            try
            {
                en = AudioDevices.CreateEnumerator();
                string activeId;
                if (deviceId == "default")
                {
                    int hrd = en.GetDefaultAudioEndpoint(output ? AudioDevices.eRender : AudioDevices.eCapture, AudioDevices.eConsole, out dev);
                    if (hrd != 0 || dev == null) return; // пристрою немає — повторимо пізніше, доріжка пише тишу
                }
                else
                {
                    if (en.GetDevice(deviceId, out dev) != 0 || dev == null) return;
                    int state;
                    dev.GetState(out state);
                    if (state != AudioDevices.DEVICE_STATE_ACTIVE) return;
                }
                dev.GetId(out activeId);

                Guid iid = IID_IAudioClient;
                Check(dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o), "Activate");
                client = (IAudioClient)o;

                IntPtr fmt;
                Check(client.GetMixFormat(out fmt), "GetMixFormat");
                CaptureFormat f;
                try
                {
                    int tag = (ushort)Marshal.ReadInt16(fmt, 0);
                    int channels = (ushort)Marshal.ReadInt16(fmt, 2);
                    int rate = Marshal.ReadInt32(fmt, 4);
                    int blockAlign = (ushort)Marshal.ReadInt16(fmt, 12);
                    bool isFloat = tag == 3;
                    if (tag == 0xFFFE)
                    {
                        byte[] g = new byte[16];
                        Marshal.Copy(new IntPtr(fmt.ToInt64() + 24), g, 0, 16);
                        isFloat = new Guid(g) == SubtypeFloat;
                    }
                    f = new CaptureFormat(channels, rate, blockAlign, isFloat);
                    int flags = output ? 0x00020000 /*AUDCLNT_STREAMFLAGS_LOOPBACK*/ : 0;
                    Check(client.Initialize(0 /*shared*/, flags, 2000000 /*200 мс*/, 0, fmt, IntPtr.Zero), "Initialize");
                }
                finally
                {
                    Marshal.FreeCoTaskMem(fmt);
                }

                Guid iidCap = IID_IAudioCaptureClient;
                Check(client.GetService(ref iidCap, out o), "GetService");
                capture = (IAudioCaptureClient)o;
                Check(client.Start(), "Start");
                Log.Write("Аудіо «" + Title + "»: підключено (" + f.Rate + " Гц, " + f.Channels + " кан., " + (f.BytesPerSample * 8) + " біт" + (f.IsFloat ? " float" : "") + ")");

                Stopwatch defaultCheck = Stopwatch.StartNew();
                while (!_stop)
                {
                    Thread.Sleep(10);
                    if (abort != null && abort()) return;

                    // Змінився пристрій за замовчуванням (наприклад, підключили навушники) — перепідключаємось.
                    if (deviceId == "default" && defaultCheck.ElapsedMilliseconds > 1500)
                    {
                        defaultCheck.Restart();
                        string now = AudioDevices.DefaultId(en, output);
                        if (now != activeId)
                        {
                            Log.Write("Аудіо «" + Title + "»: змінився пристрій за замовчуванням, перепідключаюсь");
                            return;
                        }
                    }
                    if (!DrainPackets(capture, f)) return;
                }
            }
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        private bool _appWarned;

        /// Звук окремої програми: лише вона (app) або все, крім неї (appx).
        private void RunAppCapture()
        {
            bool include = _kind == "app";
            if (!AppAudio.IsSupported)
            {
                if (!_appWarned) { Log.Write("Аудіо «" + Title + "»: звук окремих програм потребує Windows 10 2004 або новішої"); _appWarned = true; }
                for (int i = 0; i < 50 && !_stop; i++) Thread.Sleep(100);
                return;
            }

            uint pid = AppAudio.FindRootPid(_deviceId);
            if (pid == 0)
            {
                if (include)
                {
                    // програма не запущена — доріжка пише тишу, перевіряємо знову
                    for (int i = 0; i < 20 && !_stop; i++) Thread.Sleep(100);
                    return;
                }
                // «усе, крім програми», а її немає — пишемо весь звук, поки вона не з'явиться
                Stopwatch chk = Stopwatch.StartNew();
                string exe = _deviceId;
                RunDeviceCapture(true, "default", delegate
                {
                    if (chk.ElapsedMilliseconds < 2000) return false;
                    chk.Restart();
                    return AppAudio.FindRootPid(exe) != 0;
                });
                return;
            }

            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr fmt = IntPtr.Zero;
            AutoResetEvent ev = new AutoResetEvent(false);
            try
            {
                client = AppAudio.Activate(pid, include);
                // Для звуку програми формат задаємо самі: 48 кГц, стерео, 16 біт (Windows перетворить).
                fmt = Marshal.AllocCoTaskMem(18);
                Marshal.WriteInt16(fmt, 0, 1);              // WAVE_FORMAT_PCM
                Marshal.WriteInt16(fmt, 2, 2);              // канали
                Marshal.WriteInt32(fmt, 4, Rate);           // частота
                Marshal.WriteInt32(fmt, 8, Rate * 4);       // байт/с
                Marshal.WriteInt16(fmt, 12, 4);             // block align
                Marshal.WriteInt16(fmt, 14, 16);            // біт
                Marshal.WriteInt16(fmt, 16, 0);             // cbSize
                int flags = 0x00020000 | 0x00040000 | unchecked((int)0x80000000) | 0x08000000; // LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
                Check(client.Initialize(0, flags, 2000000, 0, fmt, IntPtr.Zero), "Initialize");
                Check(client.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
                object o;
                Guid iidCap = IID_IAudioCaptureClient;
                Check(client.GetService(ref iidCap, out o), "GetService");
                capture = (IAudioCaptureClient)o;
                Check(client.Start(), "Start");
                CaptureFormat f = new CaptureFormat(2, Rate, 4, false);
                Log.Write("Аудіо «" + Title + "»: підключено до процесу " + pid);

                Stopwatch alive = Stopwatch.StartNew();
                while (!_stop)
                {
                    ev.WaitOne(100);
                    if (!DrainPackets(capture, f)) return;
                    if (alive.ElapsedMilliseconds > 2000)
                    {
                        alive.Restart();
                        if (!AppAudio.IsAlive(pid))
                        {
                            Log.Write("Аудіо «" + Title + "»: програму закрито, чекаю на новий запуск");
                            return;
                        }
                    }
                }
            }
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                ev.Close();
            }
        }

        private static void Check(int hr, string what)
        {
            if (hr != 0) throw new Exception(what + " 0x" + hr.ToString("X8"));
        }

        private static float Sample(byte[] raw, int offset, int bytesPerSample, bool isFloat)
        {
            if (isFloat) return bytesPerSample == 8 ? (float)BitConverter.ToDouble(raw, offset) : BitConverter.ToSingle(raw, offset);
            switch (bytesPerSample)
            {
                case 1: return (raw[offset] - 128) / 128f;
                case 2: return BitConverter.ToInt16(raw, offset) / 32768f;
                case 3: return ((raw[offset] << 8) | (raw[offset + 1] << 16) | (raw[offset + 2] << 24)) / 2147483648f;
                case 4: return BitConverter.ToInt32(raw, offset) / 2147483648f;
            }
            return 0f;
        }

        private static void ToStereo(byte[] raw, int frames, int ch, int bps, bool isFloat, float[] dst)
        {
            const float k = 0.7071f;
            int frameBytes = ch * bps;
            for (int f = 0; f < frames; f++)
            {
                int o = f * frameBytes;
                float l, r;
                if (ch == 1)
                {
                    l = r = Sample(raw, o, bps, isFloat);
                }
                else
                {
                    l = Sample(raw, o, bps, isFloat);
                    r = Sample(raw, o + bps, bps, isFloat);
                    if (ch >= 3)
                    {
                        float c = Sample(raw, o + 2 * bps, bps, isFloat) * k;
                        l += c; r += c;
                    }
                    if (ch >= 6)
                    {
                        l += Sample(raw, o + 4 * bps, bps, isFloat) * k;
                        r += Sample(raw, o + 5 * bps, bps, isFloat) * k;
                    }
                    if (ch >= 8)
                    {
                        l += Sample(raw, o + 6 * bps, bps, isFloat) * k;
                        r += Sample(raw, o + 7 * bps, bps, isFloat) * k;
                    }
                }
                if (l > 1f) l = 1f; else if (l < -1f) l = -1f;
                if (r > 1f) r = 1f; else if (r < -1f) r = -1f;
                dst[f * 2] = l;
                dst[f * 2 + 1] = r;
            }
        }
    }

    // Простий лінійний ресемплер (для пристроїв не на 48 кГц, наприклад 44.1 кГц).
    internal sealed class Resampler
    {
        private readonly double _step;
        private double _pos;
        private float _lastL, _lastR;
        private bool _hasLast;

        public Resampler(int inRate, int outRate)
        {
            _step = (double)inRate / outRate;
        }

        public int Process(float[] input, int frames, float[] output)
        {
            if (frames <= 0) return 0;
            if (!_hasLast) { _lastL = input[0]; _lastR = input[1]; _hasLast = true; }
            int outFrames = 0;
            // віртуальний буфер: [last] + input[0..frames-1], індекси 0..frames
            while (_pos < frames && (outFrames + 1) * 2 <= output.Length)
            {
                int i = (int)_pos;
                float f = (float)(_pos - i);
                float l0 = i == 0 ? _lastL : input[(i - 1) * 2];
                float r0 = i == 0 ? _lastR : input[(i - 1) * 2 + 1];
                float l1 = input[i * 2];
                float r1 = input[i * 2 + 1];
                output[outFrames * 2] = l0 + (l1 - l0) * f;
                output[outFrames * 2 + 1] = r0 + (r1 - r0) * f;
                outFrames++;
                _pos += _step;
            }
            _pos -= frames;
            if (_pos < 0) _pos = 0;
            _lastL = input[(frames - 1) * 2];
            _lastR = input[(frames - 1) * 2 + 1];
            return outFrames;
        }
    }
}
