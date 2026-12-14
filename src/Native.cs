// ReClowns — виклики Windows API.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace ReClowns
{
    internal static class Native
    {
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;
        public const uint MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder text, int maxCount);

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

        /// Вікно не потрапляє в захоплення екрана (а значить і в кліпи). Windows 10 2004+.
        public static void ExcludeFromCapture(IntPtr hwnd)
        {
            try { SetWindowDisplayAffinity(hwnd, 0x11 /*WDA_EXCLUDEFROMCAPTURE*/); } catch { }
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr old);

        /// Знімок частини екрана одразу зменшеним (Windows зменшує сама — швидше, ніж знімати повний і зменшувати потім).
        public static bool CaptureScreenScaled(System.Drawing.Bitmap dst, System.Drawing.Rectangle src)
        {
            IntPtr screen = IntPtr.Zero;
            try
            {
                screen = GetDC(IntPtr.Zero);
                using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(dst))
                {
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        SetStretchBltMode(hdc, 4 /* HALFTONE */);
                        SetBrushOrgEx(hdc, 0, 0, IntPtr.Zero);
                        return StretchBlt(hdc, 0, 0, dst.Width, dst.Height, screen, src.X, src.Y, src.Width, src.Height, 0x00CC0020 /* SRCCOPY */);
                    }
                    finally { g.ReleaseHdc(hdc); }
                }
            }
            catch { return false; }
            finally { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); }
        }

        public static void IncludeInCapture(IntPtr hwnd)
        {
            try { SetWindowDisplayAffinity(hwnd, 0 /*WDA_NONE*/); } catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        public static ulong AvailableRam()
        {
            try
            {
                MEMORYSTATUSEX m = new MEMORYSTATUSEX();
                m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                return GlobalMemoryStatusEx(ref m) ? m.ullAvailPhys : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static ulong TotalRam()
        {
            try
            {
                MEMORYSTATUSEX m = new MEMORYSTATUSEX();
                m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                return GlobalMemoryStatusEx(ref m) ? m.ullTotalPhys : 0;
            }
            catch
            {
                return 0;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        [StructLayout(LayoutKind.Sequential)]
        private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBinW(string rootPath, ref SHQUERYRBINFO info);

        private static long RecycleBinCount(string path)
        {
            try
            {
                SHQUERYRBINFO q = new SHQUERYRBINFO();
                q.cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO));
                return SHQueryRecycleBinW(System.IO.Path.GetPathRoot(path), ref q) == 0 ? q.i64NumItems : -1;
            }
            catch { return -1; }
        }

        /// Перемістити файл у кошик (а не видалити назавжди).
        /// Раніше з прапорцем «без підтверджень» Windows мовчки видаляла файл назавжди, якщо кошик для диска
        /// вимкнений або файл більший за розмір кошика. Тепер у такому разі Windows спершу перепитає (FOF_WANTNUKEWARNING).
        public static bool MoveToRecycleBin(string path)
        {
            return MoveToRecycleBin(path, IntPtr.Zero);
        }

        /// owner — вікно, поверх якого Windows покаже питання (оверлей завжди зверху, тож без нього питання сховалося б).
        public static bool MoveToRecycleBin(string path, IntPtr owner)
        {
            path = System.IO.Path.GetFullPath(path);
            long before = RecycleBinCount(path);
            SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
            op.hwnd = owner;
            op.wFunc = 3;                         // FO_DELETE
            op.pFrom = path + "\0\0";
            op.fFlags = 0x0040 | 0x0010 | 0x4000 | 0x0004; // ALLOWUNDO | NOCONFIRMATION | WANTNUKEWARNING | SILENT
            int r = SHFileOperation(ref op);
            bool ok = r == 0 && !op.fAnyOperationsAborted && !System.IO.File.Exists(path);
            long after = RecycleBinCount(path);
            Log.Write("Видалення в кошик: " + path + " — " + (ok ? "ok" : "не вдалося (код " + r + ")")
                + (before >= 0 && after >= 0 ? ", у кошику диска було " + before + ", стало " + after : ", кошик для диска не відповідає"));
            return ok;
        }

        // ---- Job object: ffmpeg закривається разом з ReClowns, навіть якщо програма впаде ----

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateJobObject(IntPtr attrs, string name);

        [DllImport("kernel32.dll")]
        public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private static IntPtr _job = IntPtr.Zero;
        private static readonly object JobLock = new object();

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);

        /// Пріоритет процесу для відеокарти (як робить OBS): щоб гра, яка вантажить GPU на 100%, не забирала кадри в захоплення.
        /// 4 — HIGH (без прав адміністратора). Повертає NTSTATUS, 0 — успіх.
        public static int SetGpuPriorityHigh(IntPtr processHandle)
        {
            try
            {
                int r = D3DKMTSetProcessSchedulingPriorityClass(processHandle, 4);    // HIGH
                if (r != 0) r = D3DKMTSetProcessSchedulingPriorityClass(processHandle, 3);   // ABOVE_NORMAL
                return r;
            }
            catch { return -1; }
        }

        // ================= точний таймер для ffmpeg =================
        // Windows (з 10 2004) дає точний таймер 1 мс лише процесу, який сам його попросив. ffmpeg не просить, тому
        // його Sleep крокує по 15,6 мс, і захоплення встигає лише ~45 з 60 / ~64 зі 144 fps.
        // Тут ReClowns просить Windows виконати timeBeginPeriod(1) всередині процесу ffmpeg (як робить OBS у себе),
        // а також вимикає для ffmpeg «економію»: інакше Windows 11 ігнорує таймер у процесів без видимого вікна.

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, IntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, IntPtr size, uint type);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attrs, IntPtr stack, IntPtr start, IntPtr param, uint flags, out uint threadId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeThread(IntPtr thread, out uint code);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint ms);

        [StructLayout(LayoutKind.Sequential)]
        private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, int size);

        /// Для власного процесу ReClowns.
        public static void UseFineTimerSelf()
        {
            try { timeBeginPeriod(1); } catch { }
            try { DisableThrottling(System.Diagnostics.Process.GetCurrentProcess().Handle); } catch { }
        }

        /// Вимикає EcoQoS і «ігнорування таймера» для процесу (Windows 10 1709+ / 11). true — вдалося.
        public static bool DisableThrottling(IntPtr process)
        {
            try
            {
                PowerThrottlingState st;
                st.Version = 1;
                st.ControlMask = 0x1 | 0x4;   // EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION
                st.StateMask = 0;             // 0 = вимкнено: повна швидкість і таймер не ігнорується
                return SetProcessInformation(process, 4 /* ProcessPowerThrottling */, ref st, Marshal.SizeOf(typeof(PowerThrottlingState)));
            }
            catch { return false; }
        }

        private static bool RunRemote(IntPtr process, IntPtr fn, IntPtr arg, out uint exitCode)
        {
            exitCode = 0;
            uint tid;
            IntPtr th = CreateRemoteThread(process, IntPtr.Zero, IntPtr.Zero, fn, arg, 0, out tid);
            if (th == IntPtr.Zero) return false;
            try
            {
                if (WaitForSingleObject(th, 5000) != 0) return false;
                return GetExitCodeThread(th, out exitCode);
            }
            finally { CloseHandle(th); }
        }

        /// Адреса модуля в іншому процесі (того ж 64-бітного типу).
        private static IntPtr RemoteModuleBase(System.Diagnostics.Process p, string name)
        {
            p.Refresh();
            foreach (System.Diagnostics.ProcessModule m in p.Modules)
                if (string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase)) return m.BaseAddress;
            return IntPtr.Zero;
        }

        private static bool RemoteLoadLibrary(System.Diagnostics.Process p, string dll)
        {
            if (RemoteModuleBase(p, dll) != IntPtr.Zero) return true;
            IntPtr h = p.Handle;
            IntPtr loadLib = GetProcAddress(GetModuleHandleW("kernel32.dll"), "LoadLibraryW");   // kernel32 стоїть за однією адресою в усіх процесах
            if (loadLib == IntPtr.Zero) return false;
            byte[] bytes = System.Text.Encoding.Unicode.GetBytes(dll + "\0");
            IntPtr mem = VirtualAllocEx(h, IntPtr.Zero, (IntPtr)bytes.Length, 0x3000, 0x04);
            if (mem == IntPtr.Zero) return false;
            try
            {
                IntPtr written;
                if (!WriteProcessMemory(h, mem, bytes, (IntPtr)bytes.Length, out written)) return false;
                uint code;
                return RunRemote(h, loadLib, mem, out code) && RemoteModuleBase(p, dll) != IntPtr.Zero;
            }
            finally { VirtualFreeEx(h, mem, IntPtr.Zero, 0x8000); }
        }

        /// Вмикає таймер 1 мс у процесі ffmpeg. Повертає опис результату для логу.
        public static string UseFineTimer(System.Diagnostics.Process p)
        {
            bool throttle = DisableThrottling(p.Handle);
            try
            {
                IntPtr localWinmm = LoadLibraryW("winmm.dll");
                IntPtr fn = GetProcAddress(localWinmm, "timeBeginPeriod");
                if (fn == IntPtr.Zero) return "timeBeginPeriod не знайдено";
                // функція може фізично жити в іншому модулі (переадресація) — шукаємо, в якому
                string modName = null;
                long offset = 0;
                foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
                {
                    long b = m.BaseAddress.ToInt64();
                    if (fn.ToInt64() >= b && fn.ToInt64() < b + m.ModuleMemorySize) { modName = m.ModuleName; offset = fn.ToInt64() - b; break; }
                }
                if (modName == null) return "не знайшов модуль timeBeginPeriod";
                if (!RemoteLoadLibrary(p, "winmm.dll")) return "не вдалося підвантажити winmm.dll в ffmpeg";
                if (!string.Equals(modName, "winmm.dll", StringComparison.OrdinalIgnoreCase) && !RemoteLoadLibrary(p, modName))
                    return "не вдалося підвантажити " + modName + " в ffmpeg";
                IntPtr remoteBase = RemoteModuleBase(p, modName);
                if (remoteBase == IntPtr.Zero) return modName + " не знайдено в ffmpeg";
                uint code;
                if (!RunRemote(p.Handle, (IntPtr)(remoteBase.ToInt64() + offset), (IntPtr)1, out code))
                    return "Windows не дозволила (код " + Marshal.GetLastWin32Error() + ")";
                return code == 0 ? "увімкнено 1 мс" + (throttle ? "" : " (але економію Windows вимкнути не вдалося)") : "timeBeginPeriod повернув " + code;
            }
            catch (Exception ex)
            {
                return "помилка: " + ex.Message;
            }
        }

        // ---- монітор для Display Capture в OBS ----
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplayDevicesA(string device, uint index, ref DISPLAY_DEVICE dd, uint flags);

        /// Ідентифікатор монітора так, як його чекає OBS (DeviceID інтерфейсу; запасний — \\.\DISPLAYn).
        public static string MonitorDeviceId(int index)
        {
            string name = null;
            try
            {
                System.Windows.Forms.Screen[] sc = System.Windows.Forms.Screen.AllScreens;
                if (sc.Length == 0) return "";
                name = sc[Math.Max(0, Math.Min(index, sc.Length - 1))].DeviceName;
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (EnumDisplayDevicesA(name, 0, ref dd, 1 /* EDD_GET_DEVICE_INTERFACE_NAME */) && !string.IsNullOrEmpty(dd.DeviceID))
                    return dd.DeviceID;
            }
            catch
            {
            }
            return name ?? "";
        }

        // ---- акуратно закрити програму (WM_CLOSE усім її вікнам) ----
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

        public static void CloseProcessWindows(int pid)
        {
            try
            {
                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    uint p;
                    GetWindowThreadProcessId(h, out p);
                    if (p == (uint)pid) PostMessage(h, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                    return true;
                }, IntPtr.Zero);
            }
            catch
            {
            }
        }

        // ---- іконка OBS у треї ----
        // Qt (на ньому зроблений OBS) тримає іконку у вікні «QTrayIconMessageWindow» з uID = 0.
        // Прибрати: NIM_DELETE. Повернути: повідомлення «TaskbarCreated» — Qt сам додає іконку заново.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID, uFlags, uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState, dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATA data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);

        private static List<IntPtr> TrayWindows(int pid)
        {
            List<IntPtr> list = new List<IntPtr>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint p;
                GetWindowThreadProcessId(h, out p);
                if (p == (uint)pid)
                {
                    StringBuilder sb = new StringBuilder(64);
                    GetWindowTextW(h, sb, sb.Capacity);
                    if (sb.ToString() == "QTrayIconMessageWindow") list.Add(h);
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// Прибрати іконку програми (Qt) з трею. true — щось прибрали.
        public static bool HideTrayIcon(int pid)
        {
            bool any = false;
            try
            {
                foreach (IntPtr h in TrayWindows(pid))
                {
                    NOTIFYICONDATA d = new NOTIFYICONDATA();
                    d.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
                    d.hWnd = h;
                    d.uID = 0;
                    if (Shell_NotifyIconW(2 /* NIM_DELETE */, ref d)) any = true;
                }
            }
            catch
            {
            }
            return any;
        }

        /// Повернути іконку: програма отримує «TaskbarCreated» і додає її сама.
        public static void ShowTrayIcon(int pid)
        {
            try
            {
                uint msg = RegisterWindowMessageW("TaskbarCreated");
                foreach (IntPtr h in TrayWindows(pid)) PostMessage(h, msg, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
            }
        }

        // ---- примусово зробити своє вікно активним (поверх гри) ----
        // Windows не дає фоновій програмі забрати фокус. Обхід, як у лаунчерів і оверлеїв:
        // на мить «приєднуємо» свій потік до потоку активного вікна, тоді SetForegroundWindow дозволено.
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
        [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr hwnd);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] private static extern bool ClipCursor(IntPtr rect);

        public static bool ForceForeground(IntPtr hwnd)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == hwnd) return true;
                uint fgPid;
                uint fgThread = GetWindowThreadProcessId(fg, out fgPid);
                uint me = GetCurrentThreadId();
                bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
                try
                {
                    AllowSetForegroundWindow(-1);
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                    SetActiveWindow(hwnd);
                    SetFocus(hwnd);
                }
                finally
                {
                    if (attached) AttachThreadInput(me, fgThread, false);
                }
                ClipCursor(IntPtr.Zero);   // гра могла «замкнути» курсор у своєму вікні
                return GetForegroundWindow() == hwnd;
            }
            catch
            {
                return false;
            }
        }

        // ---- вікно, яке Windows не вважає «повноекранною програмою» ----
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SetPropW(IntPtr hwnd, string name, IntPtr data);

        public static void MarkNonRude(IntPtr hwnd)
        {
            try { SetPropW(hwnd, "NonRudeHWND", (IntPtr)1); } catch { }
        }

        // ---- простій користувача і таймер сну Windows ----
        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        /// Скільки секунд не було жодного натискання / руху миші.
        public static double UserIdleSeconds()
        {
            try
            {
                LASTINPUTINFO li = new LASTINPUTINFO();
                li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
                if (!GetLastInputInfo(ref li)) return 0;
                return unchecked((uint)Environment.TickCount - li.dwTime) / 1000.0;
            }
            catch { return 0; }
        }

        [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr root, IntPtr scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, IntPtr scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr mem);

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
        [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS st);

        /// «Переходити в сон через» з активної схеми живлення (від мережі чи батареї), у секундах. 0 — ніколи.
        public static int SleepTimeoutSeconds()
        {
            IntPtr scheme = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out scheme) != 0) return 0;
                Guid sub = new Guid("238C9FA8-0AAD-41ED-83F4-97BE242C8F20");      // GUID_SLEEP_SUBGROUP
                Guid setting = new Guid("29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA");  // GUID_STANDBY_TIMEOUT
                SYSTEM_POWER_STATUS ps;
                bool onBattery = GetSystemPowerStatus(out ps) && ps.ACLineStatus == 0;
                uint v;
                uint r = onBattery ? PowerReadDCValueIndex(IntPtr.Zero, scheme, ref sub, ref setting, out v)
                                   : PowerReadACValueIndex(IntPtr.Zero, scheme, ref sub, ref setting, out v);
                return r == 0 ? (int)v : 0;
            }
            catch { return 0; }
            finally { if (scheme != IntPtr.Zero) LocalFree(scheme); }
        }

        [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inLen, out uint output, uint outLen);
        [DllImport("powrprof.dll", SetLastError = true)] private static extern bool SetSuspendState(bool hibernate, bool force, bool wakeupEventsDisabled);

        /// Чи тримає хтось систему увімкненою (ES_SYSTEM_REQUIRED / ES_AWAYMODE_REQUIRED).
        public static bool SomethingKeepsSystemAwake()
        {
            try
            {
                uint state;
                if (CallNtPowerInformation(16 /* SystemExecutionState */, IntPtr.Zero, 0, out state, 4) != 0) return true;
                return (state & 0x1) != 0 || (state & 0x40) != 0;
            }
            catch { return true; }
        }

        [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inLen, byte[] output, uint outLen);

        /// Які режими сну підтримує ПК — для логу (S3 — класичний сон, AoAc — «сучасний режим очікування»).
        public static string SleepCapabilities()
        {
            try
            {
                byte[] b = new byte[128];
                if (CallNtPowerInformation(4 /* SystemPowerCapabilities */, IntPtr.Zero, 0, b, (uint)b.Length) != 0) return "невідомо";
                return "S3 " + (b[5] != 0 ? "так" : "ні") + ", Modern Standby " + (b[20] != 0 ? "так" : "ні") + ", гібернація " + (b[6] != 0 ? "так" : "ні");
            }
            catch { return "невідомо"; }
        }

        // SetSuspendState працює лише з увімкненим правом «вимикати систему» (SeShutdownPrivilege).
        // У звичайного користувача воно є, але вимкнене — без цього виклик мовчки не спрацьовував.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attributes; }
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int len, IntPtr prev, IntPtr retLen);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

        private static bool EnableShutdownPrivilege()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008 /* ADJUST_PRIVILEGES | QUERY */, out token)) return false;
            try
            {
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.Count = 1;
                tp.Attributes = 2;   // SE_PRIVILEGE_ENABLED
                if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out tp.Luid)) return false;
                return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
            }
            finally { CloseHandle(token); }
        }

        /// Присипити ПК. Повертає опис результату для логу.
        public static string Sleep()
        {
            try
            {
                bool priv = EnableShutdownPrivilege();
                bool ok = SetSuspendState(false, false, false);
                int err = Marshal.GetLastWin32Error();
                return ok ? "ok" : "Windows відмовила (код " + err + (priv ? "" : ", право на сон не ввімкнулось") + ")";
            }
            catch (Exception ex) { return "помилка: " + ex.Message; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PT { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(PT pt, uint flags);

        /// HMONITOR монітора, на якому лежить точка (центр екрана).
        public static long MonitorHandle(int x, int y)
        {
            try { PT p; p.X = x; p.Y = y; return MonitorFromPoint(p, 2).ToInt64(); }
            catch { return 0; }
        }

        public static void AttachToKillJob(IntPtr processHandle)
        {
            try
            {
                lock (JobLock)
                {
                    if (_job == IntPtr.Zero)
                    {
                        IntPtr job = CreateJobObject(IntPtr.Zero, null);
                        if (job == IntPtr.Zero) return;
                        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        int len = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                        IntPtr ptr = Marshal.AllocHGlobal(len);
                        try
                        {
                            Marshal.StructureToPtr(info, ptr, false);
                            SetInformationJobObject(job, 9, ptr, (uint)len);
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(ptr);
                        }
                        _job = job;
                    }
                    AssignProcessToJobObject(_job, processHandle);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Job object: " + ex.Message);
            }
        }

        public static string GetProcessPath(uint pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size)) return sb.ToString(0, size);
                return null;
            }
            finally
            {
                CloseHandle(h);
            }
        }
    }
}

namespace ReClowns
{
    /// Невидиме вікно, яке отримує від Windows сповіщення «увімкнено / вимкнено режим відсутності» (Away Mode).
    /// Коли користувач натискає «Сон», а якась програма (OBS під час запису) тримає ES_AWAYMODE_REQUIRED,
    /// Windows не засинає, а лише гасить екран і продовжує працювати. Ловимо цей момент, щоб відпустити ПК.
    internal sealed class PowerWatcher : System.Windows.Forms.NativeWindow, IDisposable
    {
        private static readonly Guid GuidSystemAwayMode = new Guid("98a7f580-01f7-48aa-9c0f-44352c29e5c0");
        private static readonly Guid GuidConsoleDisplayState = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, int flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

        private IntPtr _reg, _regDisplay;

        /// true — Windows увійшла в режим відсутності (користувач натиснув «Сон»), false — вийшла.
        public event Action<bool> AwayModeChanged;

        /// Стан екрана: 0 — вимкнено, 1 — увімкнено, 2 — притемнено.
        public event Action<int> DisplayStateChanged;

        public PowerWatcher()
        {
            CreateHandle(new System.Windows.Forms.CreateParams());
            try
            {
                Guid g = GuidSystemAwayMode;
                _reg = RegisterPowerSettingNotification(Handle, ref g, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
                Guid d = GuidConsoleDisplayState;
                _regDisplay = RegisterPowerSettingNotification(Handle, ref d, 0);
            }
            catch
            {
            }
        }

        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            const int WM_POWERBROADCAST = 0x0218, PBT_POWERSETTINGCHANGE = 0x8013;
            if (m.Msg == WM_POWERBROADCAST && m.WParam.ToInt64() == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero)
            {
                try
                {
                    byte[] guid = new byte[16];
                    System.Runtime.InteropServices.Marshal.Copy(m.LParam, guid, 0, 16);
                    Guid which = new Guid(guid);
                    int len = System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 16);
                    int value = len >= 4 ? System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 20) : 0;
                    if (which == GuidSystemAwayMode)
                    {
                        Action<bool> h = AwayModeChanged;
                        if (h != null) h(value != 0);
                    }
                    else if (which == GuidConsoleDisplayState)
                    {
                        Action<int> h = DisplayStateChanged;
                        if (h != null) h(value);
                    }
                }
                catch
                {
                }
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            try { if (_reg != IntPtr.Zero) UnregisterPowerSettingNotification(_reg); } catch { }
            try { if (_regDisplay != IntPtr.Zero) UnregisterPowerSettingNotification(_regDisplay); } catch { }
            _reg = _regDisplay = IntPtr.Zero;
            try { DestroyHandle(); } catch { }
        }
    }
}
