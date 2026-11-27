// ReClowns — маленький червоний кружечок у правому верхньому куті, поки йде повний запис.
// Не перехоплює мишу, не забирає фокус і не потрапляє в запис чи демонстрацію екрана.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ReClowns
{
    internal sealed class RecordingDot : Form
    {
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private int _phase;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        public RecordingDot(Screen screen)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            int d = Theme.S(12);
            int m = Theme.S(10);
            Bounds = new Rectangle(screen.Bounds.Right - d - m, screen.Bounds.Top + m, d, d);
            using (GraphicsPath p = new GraphicsPath())
            {
                p.AddEllipse(0, 0, d, d);
                Region = new Region(p);
            }
            Opacity = 0.85;

            // Повільна «пульсація» і раз на секунду — повернути поверх усього (ігри іноді перекривають).
            _timer.Interval = 1000;
            _timer.Tick += delegate
            {
                _phase++;
                Opacity = _phase % 2 == 0 ? 0.85 : 0.55;
                SetWindowPos(Handle, new IntPtr(-1) /*HWND_TOPMOST*/, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /*NOSIZE|NOMOVE|NOACTIVATE*/);
            };
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // TOOLWINDOW | NOACTIVATE | TOPMOST | LAYERED | TRANSPARENT (кліки проходять крізь)
                cp.ExStyle |= 0x80 | 0x08000000 | 0x8 | 0x80000 | 0x20;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.ExcludeFromCapture(Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _timer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Black);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(235, 40, 45))) g.FillEllipse(b, 0, 0, Width - 1, Height - 1);
            using (SolidBrush hl = new SolidBrush(Color.FromArgb(120, 255, 160, 160))) g.FillEllipse(hl, Width / 4, Height / 5, Width / 3, Height / 3);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }
}
