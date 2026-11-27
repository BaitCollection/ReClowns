// ReClowns — коротке сповіщення в кутку екрана («Кліп збережено» тощо).
// Не забирає фокус у гри і не потрапляє в кліпи.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ReClowns
{
    internal sealed class ToastForm : Form
    {
        private static ToastForm _current;

        /// true — сповіщення не потрапляє в запис і демонстрацію екрана (налаштування «Інше»).
        public static bool HideFromCapture = true;

        private readonly string _title;
        private readonly string _subtitle;
        private readonly Color _bar;
        private readonly string _glyph;
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private int _ticks;
        private readonly int _showTicks;
        public event EventHandler Clicked;

        public enum Kind { Success, Info, Error }

        public static ToastForm Show(string title, string subtitle, Kind kind, int ms)
        {
            if (_current != null && !_current.IsDisposed) { try { _current.Close(); } catch { } }
            ToastForm t = new ToastForm(title, subtitle, kind, ms);
            _current = t;
            t.Show();
            return t;
        }

        private ToastForm(string title, string subtitle, Kind kind, int ms)
        {
            _title = title;
            _subtitle = subtitle;
            _bar = kind == Kind.Error ? Theme.Danger : (kind == Kind.Success ? Theme.Accent : Theme.Mix(Theme.Accent, Color.White, 0.3f));
            _glyph = kind == Kind.Error ? "\uE783" : (kind == Kind.Success ? "\uE73E" : "\uE946");
            _showTicks = Math.Max(10, ms / 30);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Theme.Panel;
            Opacity = 0;
            Cursor = Cursors.Hand;

            Font tf = Theme.Semibold(10.5f);
            Font sf = Theme.Font(9f, FontStyle.Regular);
            int textW = Math.Max(TextRenderer.MeasureText(title ?? "", tf).Width, TextRenderer.MeasureText(subtitle ?? "", sf).Width);
            int w = Math.Min(Theme.S(460), Math.Max(Theme.S(280), textW + Theme.S(80)));
            int h = Theme.S(string.IsNullOrEmpty(subtitle) ? 52 : 68);
            Size = new Size(w, h);

            Screen scr = Screen.FromPoint(Cursor.Position);
            try
            {
                IntPtr fgw = Native.GetForegroundWindow();
                if (fgw != IntPtr.Zero) scr = Screen.FromHandle(fgw);
            }
            catch
            {
            }
            Rectangle b = scr.Bounds;
            Location = new Point(b.Right - w - Theme.S(24), b.Top + Theme.S(24));

            using (GraphicsPath p = Theme.Rounded(new Rectangle(0, 0, w, h), Theme.S(12)))
                Region = new Region(p);

            _timer.Interval = 30;
            _timer.Tick += Tick;
            Click += delegate { EventHandler hdl = Clicked; if (hdl != null) hdl(this, EventArgs.Empty); Close(); };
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
                cp.ExStyle |= 0x80 | 0x08000000 | 0x8;   // TOOLWINDOW | NOACTIVATE | TOPMOST
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (HideFromCapture) Native.ExcludeFromCapture(Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _timer.Start();
        }

        private void Tick(object sender, EventArgs e)
        {
            _ticks++;
            if (_ticks <= 6) Opacity = Math.Min(0.97, _ticks / 6.0);
            else if (_ticks > _showTicks)
            {
                Opacity -= 0.1;
                if (Opacity <= 0.05) { _timer.Stop(); Close(); }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            if (_current == this) _current = null;
            base.OnFormClosed(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Panel);
            using (SolidBrush b = new SolidBrush(_bar)) g.FillRectangle(b, 0, 0, Theme.S(5), Height);
            int x = Theme.S(18);
            if (Theme.HasIconFont)
            {
                Theme.DrawText(g, _glyph, Theme.Icons(15f), _bar, new Rectangle(x, 0, Theme.S(28), Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                x += Theme.S(36);
            }
            int w = Width - x - Theme.S(14);
            if (string.IsNullOrEmpty(_subtitle))
            {
                Theme.DrawText(g, _title, Theme.Semibold(10.5f), Theme.Text, new Rectangle(x, 0, w, Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                Theme.DrawText(g, _title, Theme.Semibold(10.5f), Theme.Text, new Rectangle(x, Theme.S(12), w, Theme.S(24)), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
                Theme.DrawText(g, _subtitle, Theme.Font(9f, FontStyle.Regular), Theme.TextDim, new Rectangle(x, Theme.S(36), w, Theme.S(22)), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            }
            using (GraphicsPath p = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.S(12)))
            using (Pen pen = new Pen(Theme.PanelBorder, 1))
                g.DrawPath(pen, p);
        }
    }
}
