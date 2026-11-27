// ReClowns — гарячі клавіші.
// Звичайні комбінації реєструються через RegisterHotKey (надійно, працює й поверх ігор).
// Кнопки миші, одиночні клавіші з «пропускати в гру» та комбінації, зайняті іншою програмою,
// ловляться низькорівневим хуком — він вмикається лише тоді, коли такі клавіші справді є.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ReClowns
{
    internal static class HotkeyActions
    {
        public const string Save = "save";
        public const string Overlay = "overlay";
        public const string Replay = "replay";
        public const string Mic = "mic";
        public const string Folder = "folder";
        public const string Record = "record";

        public static readonly string[] All = { Save, Record, Overlay, Replay, Mic, Folder };

        public static string Title(string action)
        {
            switch (action)
            {
                case Save: return "Зберегти кліп";
                case Overlay: return "Відкрити / закрити оверлей";
                case Replay: return "Увімкнути / вимкнути replay";
                case Mic: return "Вимкнути / увімкнути мікрофон у записі";
                case Folder: return "Відкрити папку з кліпами";
                case Record: return "Почати / зупинити повний запис";
            }
            return action;
        }

        public static string Default(string action)
        {
            switch (action)
            {
                case Save: return "Alt+F10";
                case Overlay: return "Alt+Z";
                case Record: return "Alt+F9";
            }
            return "";
        }
    }

    /// Одна клавіша або комбінація: модифікатори + клавіша (або кнопка миші).
    internal sealed class HotkeyBinding
    {
        public uint Mods;       // Native.MOD_*
        public Keys Key;        // Keys.XButton1 / XButton2 / MButton для миші
        public bool IsMouse { get { return Key == Keys.XButton1 || Key == Keys.XButton2 || Key == Keys.MButton; } }

        public bool IsEmpty { get { return Key == Keys.None; } }

        public static HotkeyBinding Parse(string text)
        {
            HotkeyBinding b = new HotkeyBinding();
            if (string.IsNullOrEmpty(text)) return b;
            foreach (string raw in text.Split('+'))
            {
                string p = raw.Trim();
                string l = p.ToLowerInvariant();
                if (l.Length == 0) continue;
                if (l == "alt") b.Mods |= Native.MOD_ALT;
                else if (l == "ctrl" || l == "control") b.Mods |= Native.MOD_CONTROL;
                else if (l == "shift") b.Mods |= Native.MOD_SHIFT;
                else if (l == "win") b.Mods |= Native.MOD_WIN;
                else if (l == "mouse4") b.Key = Keys.XButton1;
                else if (l == "mouse5") b.Key = Keys.XButton2;
                else if (l == "mousemiddle") b.Key = Keys.MButton;
                else
                {
                    try { b.Key = (Keys)Enum.Parse(typeof(Keys), p, true) & Keys.KeyCode; }
                    catch { b.Key = Keys.None; }
                }
            }
            return b;
        }

        /// Як зберігається в settings.ini.
        public override string ToString()
        {
            if (IsEmpty) return "";
            List<string> parts = new List<string>();
            if ((Mods & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((Mods & Native.MOD_ALT) != 0) parts.Add("Alt");
            if ((Mods & Native.MOD_SHIFT) != 0) parts.Add("Shift");
            if ((Mods & Native.MOD_WIN) != 0) parts.Add("Win");
            if (Key == Keys.XButton1) parts.Add("Mouse4");
            else if (Key == Keys.XButton2) parts.Add("Mouse5");
            else if (Key == Keys.MButton) parts.Add("MouseMiddle");
            else parts.Add(Key.ToString());
            return string.Join("+", parts.ToArray());
        }

        /// Як показується людині.
        public string Display
        {
            get
            {
                if (IsEmpty) return "—";
                List<string> parts = new List<string>();
                if ((Mods & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
                if ((Mods & Native.MOD_ALT) != 0) parts.Add("Alt");
                if ((Mods & Native.MOD_SHIFT) != 0) parts.Add("Shift");
                if ((Mods & Native.MOD_WIN) != 0) parts.Add("Win");
                parts.Add(KeyName(Key));
                return string.Join(" + ", parts.ToArray());
            }
        }

        public static string KeyName(Keys k)
        {
            switch (k)
            {
                case Keys.XButton1: return "Миша 4";
                case Keys.XButton2: return "Миша 5";
                case Keys.MButton: return "Коліщатко";
                case Keys.Oemtilde: return "`";
                case Keys.OemMinus: return "-";
                case Keys.Oemplus: return "=";
                case Keys.OemOpenBrackets: return "[";
                case Keys.Oem6: return "]";
                case Keys.Oem5: return "\\";
                case Keys.Oem1: return ";";
                case Keys.Oem7: return "'";
                case Keys.Oemcomma: return ",";
                case Keys.OemPeriod: return ".";
                case Keys.OemQuestion: return "/";
                case Keys.Return: return "Enter";
                case Keys.Back: return "Backspace";
                case Keys.Capital: return "CapsLock";
                case Keys.Next: return "PageDown";
                case Keys.Prior: return "PageUp";
                case Keys.Snapshot: return "PrintScreen";
                case Keys.Scroll: return "ScrollLock";
                case Keys.Multiply: return "Num *";
                case Keys.Add: return "Num +";
                case Keys.Subtract: return "Num -";
                case Keys.Divide: return "Num /";
                case Keys.Decimal: return "Num .";
            }
            if (k >= Keys.D0 && k <= Keys.D9) return ((int)(k - Keys.D0)).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num " + (int)(k - Keys.NumPad0);
            return k.ToString();
        }

        /// Одиночна літера/цифра без модифікаторів — спрацьовуватиме під час набору тексту в грі.
        public bool IsRiskySingleKey
        {
            get
            {
                if (Mods != 0 || IsMouse || IsEmpty) return false;
                return (Key >= Keys.A && Key <= Keys.Z) || (Key >= Keys.D0 && Key <= Keys.D9) || Key == Keys.Space
                    || Key == Keys.Return || Key == Keys.Tab || Key == Keys.Escape;
            }
        }

        public bool SameAs(HotkeyBinding other)
        {
            return other != null && !IsEmpty && Mods == other.Mods && Key == other.Key;
        }
    }

    internal sealed class HotkeyManager : NativeWindow, IDisposable
    {
        public event Action<string> Pressed;

        private sealed class Entry
        {
            public string Action;
            public HotkeyBinding Binding;
            public bool PassThrough;
            public bool ViaHook;
            public int Id;
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Dictionary<string, string> _problems = new Dictionary<string, string>();
        private readonly SynchronizationContext _ui;
        private volatile bool _suspended;

        private IntPtr _kbHook = IntPtr.Zero, _mouseHook = IntPtr.Zero;
        private LowLevelProc _kbProc, _mouseProc;    // поля — щоб GC не зібрав делегати
        private readonly HashSet<int> _swallowedDown = new HashSet<int>();

        public HotkeyManager()
        {
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            CreateParams cp = new CreateParams();
            cp.Caption = "ReClowns hotkeys";
            CreateHandle(cp);
        }

        private Settings _applied;

        /// Тимчасово зняти всі гарячі клавіші (поки в оверлеї призначають нову —
        /// інакше Windows перехопить комбінацію раніше, ніж поле її побачить).
        public bool Suspended
        {
            get { return _suspended; }
            set
            {
                if (_suspended == value) return;
                _suspended = value;
                if (value) Clear();
                else if (_applied != null) Apply(_applied);
            }
        }

        /// Пояснення, чому клавіша для дії працює не ідеально (або null).
        public string Problem(string action)
        {
            string p;
            return _problems.TryGetValue(action, out p) ? p : null;
        }

        public void Apply(Settings s)
        {
            _applied = s;
            Clear();
            if (_suspended) return;
            int id = 1;
            foreach (string action in HotkeyActions.All)
            {
                HotkeyBinding b = HotkeyBinding.Parse(s.GetHotkey(action));
                if (b.IsEmpty) continue;
                Entry e = new Entry();
                e.Action = action;
                e.Binding = b;
                e.PassThrough = s.GetHotkeyPass(action);
                e.Id = id++;
                if (b.IsMouse || e.PassThrough)
                {
                    e.ViaHook = true;
                }
                else if (!Native.RegisterHotKey(Handle, e.Id, b.Mods | Native.MOD_NOREPEAT, (uint)b.Key))
                {
                    // Комбінацію вже зайняла інша програма — ловимо її хуком (спрацюють обидві).
                    e.ViaHook = true;
                    _problems[action] = "Цю комбінацію також використовує інша програма (наприклад, NVIDIA App) — спрацюють обидві.";
                    Log.Write("Гаряча клавіша " + b + " (" + action + ") зайнята іншою програмою — використовую хук");
                }
                _entries.Add(e);
            }

            bool needKb = false, needMouse = false;
            foreach (Entry e in _entries)
            {
                if (!e.ViaHook) continue;
                if (e.Binding.IsMouse) needMouse = true; else needKb = true;
            }
            if (needKb) InstallKeyboardHook();
            if (needMouse) InstallMouseHook();
        }

        private void Clear()
        {
            foreach (Entry e in _entries)
                if (!e.ViaHook) Native.UnregisterHotKey(Handle, e.Id);
            _entries.Clear();
            _problems.Clear();
            RemoveHooks();
        }

        private void Fire(string action)
        {
            if (_suspended) return;
            Action<string> h = Pressed;
            if (h == null) return;
            _ui.Post(delegate { h(action); }, null);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                foreach (Entry e in _entries)
                    if (e.Id == id && !e.ViaHook) Fire(e.Action);
            }
            base.WndProc(ref m);
        }

        // ---------------- низькорівневі хуки ----------------

        private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc proc, IntPtr hMod, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);

        private static uint CurrentMods()
        {
            uint m = 0;
            if ((GetAsyncKeyState(0x11) & 0x8000) != 0) m |= Native.MOD_CONTROL;
            if ((GetAsyncKeyState(0x12) & 0x8000) != 0) m |= Native.MOD_ALT;
            if ((GetAsyncKeyState(0x10) & 0x8000) != 0) m |= Native.MOD_SHIFT;
            if ((GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0) m |= Native.MOD_WIN;
            return m;
        }

        private static bool IsModifierKey(int vk)
        {
            return vk == 0x10 || vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C
                || (vk >= 0xA0 && vk <= 0xA5);
        }

        private Entry Match(Keys key)
        {
            uint mods = CurrentMods();
            foreach (Entry e in _entries)
                if (e.ViaHook && e.Binding.Key == key && e.Binding.Mods == mods) return e;
            return null;
        }

        private void InstallKeyboardHook()
        {
            if (_kbHook != IntPtr.Zero) return;
            _kbProc = KeyboardProc;
            _kbHook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _kbProc, GetModuleHandle(null), 0);
            if (_kbHook == IntPtr.Zero) Log.Write("Не вдалося встановити хук клавіатури: " + Marshal.GetLastWin32Error());
        }

        private void InstallMouseHook()
        {
            if (_mouseHook != IntPtr.Zero) return;
            _mouseProc = MouseProc;
            _mouseHook = SetWindowsHookEx(14 /*WH_MOUSE_LL*/, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero) Log.Write("Не вдалося встановити хук миші: " + Marshal.GetLastWin32Error());
        }

        private void RemoveHooks()
        {
            if (_kbHook != IntPtr.Zero) { UnhookWindowsHookEx(_kbHook); _kbHook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _swallowedDown.Clear();
        }

        private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && !_suspended)
                {
                    int msg = wParam.ToInt32();
                    int vk = Marshal.ReadInt32(lParam);
                    bool down = msg == 0x100 || msg == 0x104;
                    bool up = msg == 0x101 || msg == 0x105;
                    if (down && !IsModifierKey(vk))
                    {
                        Entry e = Match((Keys)vk);
                        if (e != null)
                        {
                            bool repeat = _swallowedDown.Contains(vk) || _pressed.Contains(vk);
                            if (!repeat) Fire(e.Action);
                            _pressed.Add(vk);
                            if (!e.PassThrough)
                            {
                                _swallowedDown.Add(vk);
                                return (IntPtr)1;
                            }
                        }
                    }
                    else if (up)
                    {
                        _pressed.Remove(vk);
                        if (_swallowedDown.Remove(vk)) return (IntPtr)1;
                    }
                }
            }
            catch
            {
            }
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        private readonly HashSet<int> _pressed = new HashSet<int>();

        private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && !_suspended)
                {
                    int msg = wParam.ToInt32();
                    Keys key = Keys.None;
                    bool down = false, up = false;
                    if (msg == 0x020B || msg == 0x020C) // WM_XBUTTONDOWN / UP
                    {
                        int data = Marshal.ReadInt32(lParam, 8);   // MSLLHOOKSTRUCT.mouseData
                        int button = (data >> 16) & 0xFFFF;
                        key = button == 1 ? Keys.XButton1 : Keys.XButton2;
                        down = msg == 0x020B;
                        up = !down;
                    }
                    else if (msg == 0x0207 || msg == 0x0208) // WM_MBUTTONDOWN / UP
                    {
                        key = Keys.MButton;
                        down = msg == 0x0207;
                        up = !down;
                    }
                    if (key != Keys.None)
                    {
                        int code = 0x10000 + (int)key;
                        if (down)
                        {
                            Entry e = Match(key);
                            if (e != null)
                            {
                                Fire(e.Action);
                                if (!e.PassThrough) { _swallowedDown.Add(code); return (IntPtr)1; }
                            }
                        }
                        else if (up && _swallowedDown.Remove(code))
                        {
                            return (IntPtr)1;
                        }
                    }
                }
            }
            catch
            {
            }
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            Clear();
            DestroyHandle();
        }
    }
}
