// ReClowns — звук окремої програми (Windows 10 2004+ / Windows 11).
// WASAPI «process loopback»: записати лише звук вибраної програми (з усіма її дочірніми процесами)
// або навпаки — увесь звук, крім неї (наприклад, «усе, крім Discord»).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ReClowns
{
    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAgileObject
    {
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            Done.Set();
            return 0;
        }
    }

    internal sealed class RunningApp
    {
        public string Exe;     // ім'я exe в нижньому регістрі
        public string Name;    // як показувати
    }

    internal static class AppAudio
    {
        // ---------- версія Windows ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OSVERSIONINFOEX
        {
            public int dwOSVersionInfoSize;
            public int dwMajorVersion;
            public int dwMinorVersion;
            public int dwBuildNumber;
            public int dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szCSDVersion;
            public ushort wServicePackMajor;
            public ushort wServicePackMinor;
            public ushort wSuiteMask;
            public byte wProductType;
            public byte wReserved;
        }

        [DllImport("ntdll.dll")]
        private static extern int RtlGetVersion(ref OSVERSIONINFOEX info);

        private static int _build = -1;

        /// Номер збірки Windows (без «обману сумісності», який дає Environment.OSVersion).
        public static int WindowsBuild
        {
            get
            {
                if (_build < 0)
                {
                    _build = 0;
                    try
                    {
                        OSVERSIONINFOEX v = new OSVERSIONINFOEX();
                        v.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEX));
                        if (RtlGetVersion(ref v) == 0) _build = v.dwBuildNumber;
                    }
                    catch
                    {
                    }
                }
                return _build;
            }
        }

        /// Звук окремих програм є з Windows 10 2004 (збірка 19041).
        public static bool IsSupported
        {
            get { return Environment.OSVersion.Platform == PlatformID.Win32NT && WindowsBuild >= 19041; }
        }

        // ---------- пошук процесу ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W entry);

        /// Головний процес програми з таким exe (той, чий батько — інша програма).
        /// Звук береться з усього дерева процесів, тож для Discord/браузерів це головний процес.
        public static uint FindRootPid(string exe)
        {
            try
            {
                return FindRootPidCore(exe);
            }
            catch (Exception ex)
            {
                Log.Write("Пошук процесу " + exe + ": " + ex.Message);
                return 0;
            }
        }

        private static uint FindRootPidCore(string exe)
        {
            Dictionary<uint, KeyValuePair<string, uint>> all = new Dictionary<uint, KeyValuePair<string, uint>>();
            IntPtr snap = CreateToolhelp32Snapshot(2 /*TH32CS_SNAPPROCESS*/, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;
            try
            {
                PROCESSENTRY32W e = new PROCESSENTRY32W();
                e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (!Process32FirstW(snap, ref e)) return 0;
                do
                {
                    all[e.th32ProcessID] = new KeyValuePair<string, uint>((e.szExeFile ?? "").ToLowerInvariant(), e.th32ParentProcessID);
                }
                while (Process32NextW(snap, ref e));
            }
            finally
            {
                Native.CloseHandle(snap);
            }
            uint first = 0;
            foreach (KeyValuePair<uint, KeyValuePair<string, uint>> kv in all)
            {
                if (kv.Value.Key != exe) continue;
                if (first == 0) first = kv.Key;
                KeyValuePair<string, uint> parent;
                bool parentSame = all.TryGetValue(kv.Value.Value, out parent) && parent.Key == exe;
                if (!parentSame) return kv.Key;
            }
            return first;
        }

        public static bool IsAlive(uint pid)
        {
            IntPtr h = Native.OpenProcess(0x00100000 /*SYNCHRONIZE*/ | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                uint code;
                return GetExitCodeProcess(h, out code) && code == 259 /*STILL_ACTIVE*/;
            }
            finally
            {
                Native.CloseHandle(h);
            }
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetExitCodeProcess(IntPtr h, out uint code);

        // ---------- підключення ----------

        [DllImport("Mmdevapi.dll", ExactSpelling = true)]
        private static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid, IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation operation);

        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

        /// IAudioClient, що «чує» лише процес pid (include) або все, крім нього (exclude).
        public static IAudioClient Activate(uint pid, bool include)
        {
            IntPtr prms = Marshal.AllocHGlobal(12);
            IntPtr pv = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.WriteInt32(prms, 0, 1);                       // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                Marshal.WriteInt32(prms, 4, (int)pid);                // TargetProcessId
                Marshal.WriteInt32(prms, 8, include ? 0 : 1);         // INCLUDE / EXCLUDE_TARGET_PROCESS_TREE
                for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
                Marshal.WriteInt16(pv, 0, 65);                        // VT_BLOB
                Marshal.WriteInt32(pv, 8, 12);                        // blob.cbSize
                Marshal.WriteIntPtr(pv, 16, prms);                    // blob.pBlobData

                ActivationHandler handler = new ActivationHandler();
                IActivateAudioInterfaceAsyncOperation op;
                int hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", IID_IAudioClient, pv, handler, out op);
                if (hr != 0) throw new Exception("ActivateAudioInterfaceAsync 0x" + hr.ToString("X8"));
                if (!handler.Done.WaitOne(5000)) throw new Exception("Windows не відповів на підключення звуку програми");
                int result;
                object iface;
                hr = op.GetActivateResult(out result, out iface);
                if (hr != 0) throw new Exception("GetActivateResult 0x" + hr.ToString("X8"));
                if (result != 0) throw new Exception("Підключення звуку програми 0x" + result.ToString("X8"));
                return (IAudioClient)iface;
            }
            finally
            {
                Marshal.FreeHGlobal(pv);
                Marshal.FreeHGlobal(prms);
            }
        }

        // ---------- список програм ----------

        private static readonly HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "reclowns.exe", "ffmpeg.exe", "applicationframehost.exe", "systemsettings.exe",
            "textinputhost.exe", "searchhost.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe", "taskmgr.exe"
        };

        /// Запущені програми з вікнами — для вибору «звук окремої програми».
        public static List<RunningApp> ListRunning()
        {
            Dictionary<string, RunningApp> map = new Dictionary<string, RunningApp>();
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero || string.IsNullOrEmpty(p.MainWindowTitle)) continue;
                    string path = Native.GetProcessPath((uint)p.Id);
                    if (string.IsNullOrEmpty(path)) continue;
                    string exe = Path.GetFileName(path).ToLowerInvariant();
                    if (Skip.Contains(exe) || map.ContainsKey(exe)) continue;
                    RunningApp a = new RunningApp();
                    a.Exe = exe;
                    a.Name = NiceName(path, p.MainWindowTitle);
                    map[exe] = a;
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }
            List<RunningApp> list = new List<RunningApp>(map.Values);
            list.Sort(delegate(RunningApp a, RunningApp b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
            return list;
        }

        private static string NiceName(string path, string title)
        {
            try
            {
                FileVersionInfo vi = FileVersionInfo.GetVersionInfo(path);
                string n = (vi.FileDescription ?? "").Trim();
                if (n.Length < 2 || n.ToLowerInvariant().Contains("operating system")) n = (vi.ProductName ?? "").Trim();
                if (n.Length >= 2 && n.Length <= 40) return n.Replace("®", "").Replace("™", "").Trim();
            }
            catch
            {
            }
            if (!string.IsNullOrEmpty(title) && title.Length <= 40) return title;
            return Path.GetFileNameWithoutExtension(path);
        }

        private static readonly Dictionary<string, string> NameCache = new Dictionary<string, string>();

        /// Як назвати програму за ім'ям exe (з кешем; якщо не запущена — ім'я файлу).
        public static string DisplayName(string exe)
        {
            lock (NameCache)
            {
                string n;
                if (NameCache.TryGetValue(exe, out n)) return n;
            }
            string name = null;
            uint pid = FindRootPid(exe);
            if (pid != 0)
            {
                string path = Native.GetProcessPath(pid);
                if (!string.IsNullOrEmpty(path)) name = NiceName(path, null);
            }
            if (name == null) return Path.GetFileNameWithoutExtension(exe);
            lock (NameCache) NameCache[exe] = name;
            return name;
        }
    }
}
