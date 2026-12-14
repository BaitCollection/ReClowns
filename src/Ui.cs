// ReClowns — тема і власні елементи інтерфейсу оверлею (усе намальовано вручну, темний стиль).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ReClowns
{
    internal static class Theme
    {
        public static Color Accent = Color.FromArgb(232, 36, 48);
        public static Color Panel = Color.FromArgb(24, 26, 32);
        public static Color PanelBorder = Color.FromArgb(44, 47, 56);
        public static Color Surface = Color.FromArgb(34, 37, 45);
        public static Color SurfaceHover = Color.FromArgb(46, 50, 61);
        public static Color Text = Color.FromArgb(236, 238, 242);
        public static Color TextDim = Color.FromArgb(150, 156, 170);
        public static Color TextDisabled = Color.FromArgb(88, 93, 105);
        // текст поверх затемненої гри (годинник, статус) — завжди світлий
        public static readonly Color BackdropText = Color.FromArgb(236, 238, 242);
        public static readonly Color BackdropTextDim = Color.FromArgb(170, 175, 188);
        public static readonly Color Danger = Color.FromArgb(232, 72, 72);
        public static readonly Color Warning = Color.FromArgb(240, 180, 60);
        public static readonly Color Ok = Color.FromArgb(60, 200, 110);

        public static readonly Color[] AccentChoices =
        {
            Color.FromArgb(232, 36, 48),   // червоний
            Color.FromArgb(245, 130, 32),  // помаранчевий
            Color.FromArgb(234, 179, 8),   // жовтий
            Color.FromArgb(16, 185, 129),  // зелений
            Color.FromArgb(0, 183, 195),   // бірюзовий
            Color.FromArgb(59, 130, 246),  // синій
            Color.FromArgb(139, 92, 246),  // фіолетовий
            Color.FromArgb(236, 72, 153)   // рожевий
        };

        public static readonly Color[] PanelChoices =
        {
            Color.FromArgb(24, 26, 32),    // графіт
            Color.FromArgb(10, 10, 12),    // чорний
            Color.FromArgb(17, 24, 39),    // нічний синій
            Color.FromArgb(20, 30, 28),    // темно-зелений
            Color.FromArgb(30, 20, 40),    // темно-фіолетовий
            Color.FromArgb(38, 22, 24),    // бордовий
            Color.FromArgb(40, 42, 48),    // сірий
            Color.FromArgb(28, 34, 46)     // сталевий
        };

        public static readonly Color[] TintChoices =
        {
            Color.FromArgb(42, 45, 53),    // графіт
            Color.FromArgb(10, 10, 12),    // чорний
            Color.FromArgb(230, 232, 238), // світлий
            Color.FromArgb(167, 237, 118), // салатовий
            Color.FromArgb(0, 183, 195),   // бірюзовий
            Color.FromArgb(59, 130, 246),  // синій
            Color.FromArgb(139, 92, 246),  // фіолетовий
            Color.FromArgb(232, 36, 48)    // червоний
        };

        /// Колір вікон оверлею; кнопки й рамки підлаштовуються під нього.
        public static void ApplyPanelColor(Color c)
        {
            Panel = c;
            if (IsLight(c))
            {
                // світлі вікна: кнопки трохи темніші за фон, текст темний
                Surface = Mix(c, Color.Black, 0.07f);
                SurfaceHover = Mix(c, Color.Black, 0.14f);
                PanelBorder = Mix(c, Color.Black, 0.16f);
                Text = Color.FromArgb(22, 24, 30);
                TextDim = Color.FromArgb(80, 85, 96);
                TextDisabled = Color.FromArgb(150, 154, 162);
            }
            else
            {
                Surface = Mix(c, Color.White, 0.07f);
                SurfaceHover = Mix(c, Color.White, 0.14f);
                PanelBorder = Mix(c, Color.White, 0.12f);
                Text = Color.FromArgb(236, 238, 242);
                TextDim = Color.FromArgb(150, 156, 170);
                TextDisabled = Color.FromArgb(88, 93, 105);
            }
        }

        /// Відносна яскравість кольору (0 — чорний, 1 — білий), з урахуванням того, як її бачить око.
        public static double Luminance(Color c)
        {
            return Lin(c.R) * 0.2126 + Lin(c.G) * 0.7152 + Lin(c.B) * 0.0722;
        }

        private static double Lin(int v)
        {
            double x = v / 255.0;
            return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }

        public static bool IsLight(Color c)
        {
            return Luminance(c) > 0.36;
        }

        /// Чорний або білий текст — що краще читається на цьому фоні.
        public static Color ContrastText(Color bg)
        {
            return IsLight(bg) ? Color.FromArgb(18, 18, 22) : Color.White;
        }

        private static float _scale = 0;

        public static float Scale
        {
            get
            {
                if (_scale <= 0)
                {
                    try
                    {
                        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) _scale = g.DpiX / 96f;
                    }
                    catch
                    {
                        _scale = 1f;
                    }
                    if (_scale < 1f) _scale = 1f;
                }
                return _scale;
            }
        }

        public static int S(float v)
        {
            return (int)Math.Round(v * Scale);
        }

        private static readonly Dictionary<string, Font> Fonts = new Dictionary<string, Font>();

        public static Font Font(float size, FontStyle style)
        {
            return GetFont("Segoe UI", size, style);
        }

        public static Font Semibold(float size)
        {
            return GetFont("Segoe UI Semibold", size, FontStyle.Regular);
        }

        public static Font Icons(float size)
        {
            return GetFont("Segoe MDL2 Assets", size, FontStyle.Regular);
        }

        private static Font GetFont(string family, float size, FontStyle style)
        {
            string key = family + "|" + size + "|" + style;
            Font f;
            if (!Fonts.TryGetValue(key, out f))
            {
                try { f = new Font(family, size, style, GraphicsUnit.Point); }
                catch { f = new Font(FontFamily.GenericSansSerif, size, style, GraphicsUnit.Point); }
                Fonts[key] = f;
            }
            return f;
        }

        public static bool HasIconFont
        {
            get { return Icons(10).Name == "Segoe MDL2 Assets"; }
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRounded(Graphics g, Rectangle r, int radius, Color c)
        {
            using (GraphicsPath p = Rounded(r, radius))
            using (SolidBrush b = new SolidBrush(c))
                g.FillPath(b, p);
        }

        public static void DrawRounded(Graphics g, Rectangle r, int radius, Color c, float width)
        {
            using (GraphicsPath p = Rounded(r, radius))
            using (Pen pen = new Pen(c, width))
                g.DrawPath(pen, p);
        }

        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        public static void DrawText(Graphics g, string text, Font font, Color color, Rectangle r, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, text, font, r, color, flags | TextFormatFlags.NoPrefix);
        }

        /// Текст поверх напівпрозорого фону: GDI+ з антиаліасингом (TextRenderer там дає «бруд» по краях).
        public static void DrawTextAA(Graphics g, string text, Font font, Color color, Rectangle r, StringAlignment h, StringAlignment v)
        {
            using (StringFormat sf = new StringFormat())
            using (SolidBrush b = new SolidBrush(color))
            {
                sf.Alignment = h;
                sf.LineAlignment = v;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.FormatFlags = StringFormatFlags.NoWrap;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.DrawString(text, font, b, r, sf);
            }
        }
    }

    /// Хто вміє намалювати «що лежить під дочірнім елементом» (фон гри або напівпрозоре вікно).
    internal interface IBackdropProvider
    {
        /// rect — область у координатах цього елемента; малювати в g з початку координат (0,0).
        void PaintBackdrop(Graphics g, Rectangle rect);
    }

    // ---------------- базовий клас ----------------

    internal class UiControl : Control
    {
        protected bool Hover;
        protected bool Down;
        public string Tip;      // підказка «на що впливає»

        public UiControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                     | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Cursor = Cursors.Hand;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // фон малюємо в OnPaint через PaintParentBack
        }

        protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Hover = false; Down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { Down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        /// Малює те, що лежить під елементом: реальний фон оверлею або вікна, а не суцільну заливку.
        protected void PaintParentBack(Graphics g)
        {
            IBackdropProvider p = Parent as IBackdropProvider;
            if (p != null) p.PaintBackdrop(g, Bounds);
            else g.Clear(Parent != null ? Parent.BackColor : BackColor);
        }
    }

    // ---------------- кнопка ----------------

    internal sealed class UiButton : UiControl
    {
        public string Glyph;            // символ Segoe MDL2 Assets (може бути null)
        public string Hint;             // дрібний текст справа (наприклад, гаряча клавіша)
        public bool Primary;            // акцентна кнопка
        public bool Checked;            // вибраний варіант (для «чипів»)
        public bool Big;
        public float FontSize = 10f;
        public Color? GlyphColor;
        public int BgAlpha = 255;          // прозорість фону кнопки (для кнопок унизу оверлею)
        public Color? Mono;                // Monochrome: усі стани одним кольором (Tint)

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color bg, fg;
            if (Mono.HasValue)
            {
                Color t = Mono.Value;
                bool light = Theme.IsLight(t);
                Color toward = light ? Color.Black : Color.White;
                if (!Enabled) bg = Theme.Mix(t, Theme.Panel, 0.5f);
                else if (Checked || Primary) bg = Theme.Mix(t, toward, Hover ? 0.28f : 0.2f);
                else bg = Hover ? Theme.Mix(t, toward, 0.1f) : t;
                if (Down && Enabled) bg = Theme.Mix(bg, Color.Black, 0.15f);
                fg = Enabled ? Theme.ContrastText(bg) : Theme.Mix(Theme.ContrastText(bg), bg, 0.5f);
                Theme.FillRounded(g, r, Theme.S(Big ? 10 : 6), Color.FromArgb(BgAlpha, bg));
                PaintContent(g, bg, fg, false);
                return;
            }
            if (!Enabled) { bg = Theme.Mix(Theme.Surface, Theme.Panel, 0.5f); fg = Theme.TextDisabled; }
            else if (Primary) { bg = Hover ? Theme.Mix(Theme.Accent, Color.White, 0.12f) : Theme.Accent; fg = Theme.ContrastText(bg); }
            else if (Checked) { bg = Theme.Mix(Theme.Accent, Theme.Surface, Hover ? 0.5f : 0.62f); fg = Theme.ContrastText(bg); }
            else { bg = Hover ? Theme.SurfaceHover : Theme.Surface; fg = Theme.Text; }
            if (Down && Enabled) bg = Theme.Mix(bg, Color.Black, 0.15f);
            int radius = Theme.S(Big ? 10 : 6);
            Theme.FillRounded(g, r, radius, Color.FromArgb(BgAlpha, bg));
            if (Checked && Enabled && !Big) Theme.DrawRounded(g, r, radius, Theme.Accent, Theme.S(1.2f));
            PaintContent(g, bg, fg, true);
        }

        private void PaintContent(Graphics g, Color bg, Color fg, bool allowGlyphColor)
        {
            int pad = Theme.S(Big ? 16 : 10);
            Rectangle content = new Rectangle(pad, 0, Width - pad * 2, Height);
            Font font = Big ? Theme.Semibold(FontSize) : Theme.Font(FontSize, FontStyle.Regular);

            int glyphW = 0;
            if (!string.IsNullOrEmpty(Glyph) && Theme.HasIconFont)
            {
                Font gf = Theme.Icons(Big ? FontSize + 3 : FontSize + 1);
                glyphW = Theme.S(Big ? 30 : 22);
                Rectangle gr = string.IsNullOrEmpty(Text) ? new Rectangle(0, 0, Width, Height) : new Rectangle(content.X, 0, glyphW, Height);
                Theme.DrawText(g, Glyph, gf, Enabled && allowGlyphColor && GlyphColor.HasValue ? GlyphColor.Value : fg, gr,
                    (string.IsNullOrEmpty(Text) ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left) | TextFormatFlags.VerticalCenter);
            }
            if (!string.IsNullOrEmpty(Text))
            {
                int hintW = 0;
                if (!string.IsNullOrEmpty(Hint))
                {
                    Font hf = Theme.Font(FontSize - 1.5f, FontStyle.Regular);
                    hintW = TextRenderer.MeasureText(Hint, hf).Width + Theme.S(4);
                    Theme.DrawText(g, Hint, hf, Enabled ? Theme.Mix(fg, bg, 0.35f) : Theme.TextDisabled,
                        new Rectangle(content.Right - hintW, 0, hintW, Height), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
                Rectangle tr = new Rectangle(content.X + glyphW, 0, content.Width - glyphW - hintW, Height);
                TextFormatFlags align = (glyphW == 0 && string.IsNullOrEmpty(Hint)) ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;
                Theme.DrawText(g, Text, font, fg, tr, align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        public int PreferredWidth
        {
            get
            {
                Font font = Big ? Theme.Semibold(FontSize) : Theme.Font(FontSize, FontStyle.Regular);
                int w = TextRenderer.MeasureText(Text ?? "", font).Width + Theme.S(Big ? 32 : 22);
                if (!string.IsNullOrEmpty(Glyph) && Theme.HasIconFont) w += Theme.S(Big ? 30 : 22);
                if (!string.IsNullOrEmpty(Hint)) w += TextRenderer.MeasureText(Hint, Theme.Font(FontSize - 1.5f, FontStyle.Regular)).Width + Theme.S(14);
                return w;
            }
        }
    }

    // ---------------- перемикач ----------------

    internal sealed class UiToggle : UiControl
    {
        private bool _checked;
        public event EventHandler CheckedChanged;
        public string Label;
        public string Description;

        public bool Checked
        {
            get { return _checked; }
            set { _checked = value; Invalidate(); }
        }

        protected override void OnClick(EventArgs e)
        {
            if (!Enabled) return;
            _checked = !_checked;
            Invalidate();
            EventHandler h = CheckedChanged;
            if (h != null) h(this, EventArgs.Empty);
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int sw = Theme.S(40), sh = Theme.S(22);
            Rectangle track = new Rectangle(Width - sw - 1, (Height - sh) / 2, sw, sh);
            Color tc = !Enabled ? Theme.Surface : (_checked ? Theme.Accent : (Hover ? Theme.SurfaceHover : Theme.Mix(Theme.Surface, Color.White, 0.08f)));
            Theme.FillRounded(g, track, sh / 2, tc);
            int k = sh - Theme.S(6);
            int kx = _checked ? track.Right - k - Theme.S(3) : track.X + Theme.S(3);
            using (SolidBrush b = new SolidBrush(Enabled ? Color.White : Theme.TextDisabled))
                g.FillEllipse(b, kx, track.Y + Theme.S(3), k, k);

            int textW = Width - sw - Theme.S(12);
            Color fg = Enabled ? Theme.Text : Theme.TextDisabled;
            if (string.IsNullOrEmpty(Description))
            {
                Theme.DrawText(g, Label ?? "", Theme.Font(10f, FontStyle.Regular), fg, new Rectangle(0, 0, textW, Height),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                Theme.DrawText(g, Label ?? "", Theme.Font(10f, FontStyle.Regular), fg, new Rectangle(0, 0, textW, Height / 2 + Theme.S(2)),
                    TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.EndEllipsis);
                Theme.DrawText(g, Description, Theme.Font(8.5f, FontStyle.Regular), Theme.TextDim, new Rectangle(0, Height / 2 + Theme.S(2), textW, Height / 2 - Theme.S(2)),
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            }
        }
    }

    // ---------------- текст ----------------

    internal sealed class UiLabel : UiControl
    {
        public Font TextFont = Theme.Font(10f, FontStyle.Regular);
        public Color Color = Theme.Text;
        public TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak;

        public UiLabel()
        {
            Cursor = Cursors.Default;
            SetStyle(ControlStyles.Selectable, false);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            PaintParentBack(e.Graphics);
            Theme.DrawText(e.Graphics, Text ?? "", TextFont, Color, ClientRectangle, Flags);
        }

        public static int MeasureHeight(string text, Font font, int width)
        {
            return TextRenderer.MeasureText(text ?? "", font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        }
    }

    // ---------------- повзунок ----------------

    internal sealed class UiSlider : UiControl
    {
        public int Minimum = 0;
        public int Maximum = 100;
        private int _value;
        private bool _drag;
        public bool IsDragging { get { return _drag; } }
        public int RangeStart = -1, RangeEnd = -1;   // підсвічений відрізок (для обрізки), -1 — немає
        public event EventHandler ValueChanged;      // під час перетягування
        public event EventHandler ValueCommitted;    // коли відпустили / прокрутили

        public int Value
        {
            get { return _value; }
            set { _value = Math.Max(Minimum, Math.Min(Maximum, value)); Invalidate(); }
        }

        private Rectangle Track
        {
            get
            {
                int k = Theme.S(9);
                return new Rectangle(k, Height / 2 - Theme.S(3), Width - k * 2, Theme.S(6));
            }
        }

        private void SetFromX(int x)
        {
            Rectangle t = Track;
            int v = Minimum + (int)Math.Round((double)(x - t.X) * (Maximum - Minimum) / Math.Max(1, t.Width));
            v = Math.Max(Minimum, Math.Min(Maximum, v));
            if (v != _value)
            {
                _value = v;
                Invalidate();
                EventHandler h = ValueChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        private void Commit()
        {
            EventHandler h = ValueCommitted;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _drag = true;
            Capture = true;
            SetFromX(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_drag) SetFromX(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_drag) { _drag = false; Capture = false; Commit(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle t = Track;
            Theme.FillRounded(g, t, t.Height / 2, Theme.Mix(Theme.Surface, Color.White, 0.06f));
            if (RangeStart >= 0 || RangeEnd >= 0)
            {
                int rs = RangeStart >= 0 ? RangeStart : Minimum, re = RangeEnd >= 0 ? RangeEnd : Maximum;
                int x1 = t.X + (int)((double)(rs - Minimum) * t.Width / Math.Max(1, Maximum - Minimum));
                int x2 = t.X + (int)((double)(re - Minimum) * t.Width / Math.Max(1, Maximum - Minimum));
                Rectangle band = new Rectangle(x1, t.Y - Theme.S(4), Math.Max(2, x2 - x1), t.Height + Theme.S(8));
                using (SolidBrush b = new SolidBrush(Color.FromArgb(90, Theme.Warning))) g.FillRectangle(b, band);
                using (Pen p = new Pen(Theme.Warning, Theme.S(2)))
                {
                    if (RangeStart >= 0) g.DrawLine(p, x1, band.Y - Theme.S(2), x1, band.Bottom + Theme.S(2));
                    if (RangeEnd >= 0) g.DrawLine(p, x2, band.Y - Theme.S(2), x2, band.Bottom + Theme.S(2));
                }
            }
            int x = t.X + (int)((double)(_value - Minimum) * t.Width / Math.Max(1, Maximum - Minimum));
            if (x > t.X) Theme.FillRounded(g, new Rectangle(t.X, t.Y, x - t.X, t.Height), t.Height / 2, Theme.Accent);
            int k = Theme.S(Hover || _drag ? 18 : 16);
            using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, x - k / 2, Height / 2 - k / 2, k, k);
            using (Pen p = new Pen(Theme.Accent, Theme.S(2))) g.DrawEllipse(p, x - k / 2, Height / 2 - k / 2, k, k);
        }
    }

    // ---------------- поле вводу (відсоток або HEX) ----------------

    internal sealed class UiTextField : UiControl
    {
        public readonly TextBox Box = new TextBox();
        public string Suffix;           // "%" і т.п.
        public Color? Swatch;           // кольоровий кружечок зліва (для HEX)
        public event EventHandler Committed;   // Enter або втрата фокусу

        public UiTextField()
        {
            Cursor = Cursors.IBeam;
            Box.BorderStyle = BorderStyle.None;
            Box.BackColor = Theme.Surface;
            Box.ForeColor = Theme.Text;
            Box.Font = Theme.Font(10f, FontStyle.Regular);
            Box.TextAlign = HorizontalAlignment.Left;
            Box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Raise(); }
            };
            Box.LostFocus += delegate { Raise(); };
            Controls.Add(Box);
        }

        private string _lastRaised;

        private void Raise()
        {
            if (Box.Text == _lastRaised) return;
            _lastRaised = Box.Text;
            EventHandler h = Committed;
            if (h != null) h(this, EventArgs.Empty);
        }

        public void SetText(string text)
        {
            Box.Text = text;
            _lastRaised = text;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Box.Focus();
            Box.SelectAll();
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            int left = Theme.S(Swatch.HasValue ? 32 : 10);
            int right = string.IsNullOrEmpty(Suffix) ? Theme.S(8) : Theme.S(26);
            int h = Box.PreferredHeight;
            Box.Bounds = new Rectangle(left, (Height - h) / 2, Math.Max(10, Width - left - right), h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Theme.FillRounded(g, r, Theme.S(6), Theme.Surface);
            if (Box.Focused) Theme.DrawRounded(g, r, Theme.S(6), Theme.Accent, Theme.S(1.2f));
            Box.BackColor = Theme.Surface;
            Box.ForeColor = Theme.Text;
            if (Swatch.HasValue)
            {
                int d = Theme.S(16);
                using (SolidBrush b = new SolidBrush(Swatch.Value)) g.FillEllipse(b, Theme.S(10), (Height - d) / 2, d, d);
                using (Pen p = new Pen(Theme.PanelBorder, 1)) g.DrawEllipse(p, Theme.S(10), (Height - d) / 2, d, d);
            }
            if (!string.IsNullOrEmpty(Suffix))
                Theme.DrawText(g, Suffix, Theme.Font(10f, FontStyle.Regular), Theme.TextDim, new Rectangle(Width - Theme.S(26), 0, Theme.S(20), Height),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // ---------------- палітра (HSV) ----------------

    internal sealed class UiColorPicker : UiControl
    {
        private float _h, _s = 1f, _v = 1f;
        private int _dragging;      // 0 — ні, 1 — квадрат, 2 — смуга відтінку
        private Bitmap _sv;
        private float _svHue = -1;
        public event EventHandler ColorChanged;     // під час руху
        public event EventHandler ColorCommitted;   // відпустили мишу

        public Color Color
        {
            get { return FromHsv(_h, _s, _v); }
            set { ToHsv(value, out _h, out _s, out _v); Invalidate(); }
        }

        private Rectangle SvRect { get { return new Rectangle(0, 0, Width, Height - Theme.S(26)); } }
        private Rectangle HueRect { get { return new Rectangle(0, Height - Theme.S(16), Width, Theme.S(14)); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _dragging = HueRect.Contains(e.Location) || e.Y > SvRect.Bottom ? 2 : 1;
            Capture = true;
            Pick(e.Location);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging != 0) Pick(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging != 0)
            {
                _dragging = 0;
                Capture = false;
                EventHandler h = ColorCommitted;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        private void Pick(Point p)
        {
            if (_dragging == 2)
            {
                Rectangle r = HueRect;
                _h = Math.Max(0f, Math.Min(359.9f, (p.X - r.X) * 360f / Math.Max(1, r.Width)));
            }
            else
            {
                Rectangle r = SvRect;
                _s = Math.Max(0f, Math.Min(1f, (float)(p.X - r.X) / Math.Max(1, r.Width)));
                _v = Math.Max(0f, Math.Min(1f, 1f - (float)(p.Y - r.Y) / Math.Max(1, r.Height)));
            }
            Invalidate();
            EventHandler h = ColorChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle sv = SvRect;
            if (_sv == null || _sv.Width != sv.Width || _sv.Height != sv.Height || Math.Abs(_svHue - _h) > 0.01f)
            {
                if (_sv != null) _sv.Dispose();
                _sv = new Bitmap(Math.Max(1, sv.Width), Math.Max(1, sv.Height));
                using (Graphics bg = Graphics.FromImage(_sv))
                {
                    Rectangle full = new Rectangle(0, 0, _sv.Width, _sv.Height);
                    using (LinearGradientBrush hb = new LinearGradientBrush(full, Color.White, FromHsv(_h, 1, 1), LinearGradientMode.Horizontal)) bg.FillRectangle(hb, full);
                    using (LinearGradientBrush vb = new LinearGradientBrush(full, Color.Transparent, Color.Black, LinearGradientMode.Vertical)) bg.FillRectangle(vb, full);
                }
                _svHue = _h;
            }
            using (GraphicsPath p = Theme.Rounded(sv, Theme.S(6)))
            {
                g.SetClip(p);
                g.DrawImage(_sv, sv);
                g.ResetClip();
            }
            int cx = sv.X + (int)(_s * sv.Width), cy = sv.Y + (int)((1 - _v) * sv.Height);
            int k = Theme.S(12);
            using (Pen p = new Pen(Color.White, Theme.S(2))) g.DrawEllipse(p, cx - k / 2, cy - k / 2, k, k);

            Rectangle hr = HueRect;
            using (GraphicsPath p = Theme.Rounded(hr, hr.Height / 2))
            using (LinearGradientBrush hb = new LinearGradientBrush(hr, Color.Red, Color.Red, LinearGradientMode.Horizontal))
            {
                ColorBlend blend = new ColorBlend(7);
                blend.Colors = new Color[] { FromHsv(0, 1, 1), FromHsv(60, 1, 1), FromHsv(120, 1, 1), FromHsv(180, 1, 1), FromHsv(240, 1, 1), FromHsv(300, 1, 1), FromHsv(359.9f, 1, 1) };
                blend.Positions = new float[] { 0f, 1f / 6, 2f / 6, 3f / 6, 4f / 6, 5f / 6, 1f };
                hb.InterpolationColors = blend;
                g.FillPath(hb, p);
            }
            int hx = hr.X + (int)(_h / 360f * hr.Width);
            int hk = hr.Height + Theme.S(4);
            using (SolidBrush b = new SolidBrush(FromHsv(_h, 1, 1))) g.FillEllipse(b, hx - hk / 2, hr.Y + hr.Height / 2 - hk / 2, hk, hk);
            using (Pen p = new Pen(Color.White, Theme.S(2))) g.DrawEllipse(p, hx - hk / 2, hr.Y + hr.Height / 2 - hk / 2, hk, hk);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _sv != null) { _sv.Dispose(); _sv = null; }
            base.Dispose(disposing);
        }

        public static Color FromHsv(float h, float s, float v)
        {
            float c = v * s;
            float x = c * (1 - Math.Abs((h / 60f) % 2 - 1));
            float m = v - c;
            float r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
        }

        public static void ToHsv(Color c, out float h, out float s, out float v)
        {
            float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
            float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            float d = max - min;
            v = max;
            s = max <= 0 ? 0 : d / max;
            if (d <= 0) h = 0;
            else if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }
    }

    // ---------------- доріжка кліпу з індикатором рівня ----------------

    internal sealed class UiTrackRow : UiControl
    {
        public string Badge;        // "V1", "A1"…
        public string Title;
        public string Subtitle;
        public bool HasMeter = true;
        public bool Muted;
        public bool Inactive;       // запис не йде — рівня немає
        private float _shown, _peak;
        private DateTime _peakTime;

        public UiTrackRow()
        {
            Cursor = Cursors.Default;
        }

        /// Новий пік 0..1: індикатор швидко піднімається і плавно спадає, пік тримається ~1 с.
        public void PushLevel(float level)
        {
            float frac = ToFrac(level);
            _shown = Math.Max(frac, _shown * 0.82f);
            if (frac >= _peak || (DateTime.Now - _peakTime).TotalMilliseconds > 1000)
            {
                _peak = frac;
                _peakTime = DateTime.Now;
            }
            Invalidate(MeterRect);
        }

        private static float ToFrac(float peak)
        {
            if (peak <= 0.00001f) return 0f;
            double db = 20 * Math.Log10(peak);
            return (float)Math.Max(0, Math.Min(1, (db + 60) / 60));
        }

        private Rectangle MeterRect
        {
            get
            {
                int x = Width * 52 / 100;
                return new Rectangle(x, Height / 2 - Theme.S(6), Width - x - Theme.S(14), Theme.S(12));
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRounded(g, new Rectangle(0, 0, Width - 1, Height - 1), Theme.S(8), Theme.Surface);

            // мітка доріжки
            bool video = Badge != null && Badge.StartsWith("V");
            Rectangle br = new Rectangle(Theme.S(10), (Height - Theme.S(26)) / 2, Theme.S(38), Theme.S(26));
            Color bc = video ? Theme.Mix(Theme.Accent, Theme.Surface, 0.55f) : Theme.Accent;
            Theme.FillRounded(g, br, Theme.S(6), bc);
            Theme.DrawText(g, Badge ?? "", Theme.Semibold(9.5f), Theme.ContrastText(bc), br, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            // назва і підпис
            int tx = br.Right + Theme.S(10);
            int tw = (HasMeter ? MeterRect.X : Width) - tx - Theme.S(10);
            Theme.DrawText(g, Title ?? "", Theme.Semibold(10f), Theme.Text, new Rectangle(tx, Theme.S(6), tw, Height / 2 - Theme.S(4)),
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.EndEllipsis);
            Theme.DrawText(g, Subtitle ?? "", Theme.Font(8.5f, FontStyle.Regular), Theme.TextDim, new Rectangle(tx, Height / 2 + Theme.S(1), tw, Height / 2 - Theme.S(6)),
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);

            if (!HasMeter) return;
            Rectangle m = MeterRect;
            if (Muted || Inactive)
            {
                Theme.FillRounded(g, m, Theme.S(3), Theme.Mix(Theme.Surface, Theme.Text, 0.06f));
                Theme.DrawText(g, Muted ? "вимкнено" : "запис не йде", Theme.Font(8.5f, FontStyle.Regular), Muted ? Theme.Danger : Theme.TextDisabled,
                    new Rectangle(m.X, m.Y - Theme.S(8), m.Width, m.Height + Theme.S(16)), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            const int Segments = 30;
            int gap = Math.Max(1, Theme.S(2));
            float segW = (m.Width - gap * (Segments - 1)) / (float)Segments;
            int lit = (int)Math.Round(_shown * Segments);
            int peakSeg = Math.Min(Segments - 1, (int)Math.Round(_peak * Segments) - 1);
            Color off = Theme.Mix(Theme.Surface, Theme.Text, 0.08f);
            for (int i = 0; i < Segments; i++)
            {
                float f = (i + 1) / (float)Segments;
                Color on = f > 0.9f ? Theme.Danger : (f > 0.72f ? Theme.Warning : Theme.Ok);   // > −6 дБ червоний, > −17 дБ жовтий
                bool isOn = i < lit || i == peakSeg;
                using (SolidBrush b = new SolidBrush(isOn ? on : off))
                    g.FillRectangle(b, m.X + i * (segW + gap), m.Y, segW, m.Height);
            }
        }
    }

    // ---------------- кружечок кольору ----------------

    internal sealed class Swatch : UiControl
    {
        public Color Color;
        public bool Selected;
        public string Glyph;       // напр. «+» для свого кольору

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = Theme.S(3);
            Rectangle inner = new Rectangle(pad, pad, Width - pad * 2 - 1, Height - pad * 2 - 1);
            using (SolidBrush b = new SolidBrush(Color)) g.FillEllipse(b, inner);
            using (Pen p = new Pen(Theme.Mix(Color, Color.White, 0.25f), 1)) g.DrawEllipse(p, inner);
            if (!string.IsNullOrEmpty(Glyph))
                Theme.DrawText(g, Glyph, Theme.Semibold(11f), Theme.ContrastText(Color), new Rectangle(0, 0, Width, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (Selected || Hover)
                using (Pen p = new Pen(Selected ? Theme.Text : Theme.TextDim, Theme.S(2)))
                    g.DrawEllipse(p, 1, 1, Width - 3, Height - 3);
        }
    }

    // ---------------- поле гарячої клавіші ----------------

    internal sealed class UiHotkeyBox : UiControl
    {
        public HotkeyBinding Binding = new HotkeyBinding();
        public bool Capturing { get; private set; }
        public event EventHandler<HotkeyBinding> Captured;     // нова клавіша (або порожня — очищено)
        public event EventHandler CaptureStarted;
        public event EventHandler CaptureEnded;

        public UiHotkeyBox()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (!Capturing) StartCapture();
        }

        public void StartCapture()
        {
            Capturing = true;
            Focus();
            Invalidate();
            EventHandler h = CaptureStarted;
            if (h != null) h(this, EventArgs.Empty);
        }

        private void EndCapture(HotkeyBinding result)
        {
            Capturing = false;
            Invalidate();
            EventHandler h = CaptureEnded;
            if (h != null) h(this, EventArgs.Empty);
            if (result != null)
            {
                EventHandler<HotkeyBinding> c = Captured;
                if (c != null) c(this, result);
            }
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            if (Capturing) EndCapture(null);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (Capturing)
            {
                HandleKey(keyData);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Capturing) { HandleKey(e.KeyData); e.Handled = true; e.SuppressKeyPress = true; return; }
            base.OnKeyDown(e);
        }

        private void HandleKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu || key == Keys.LWin || key == Keys.RWin
                || key == Keys.LControlKey || key == Keys.RControlKey || key == Keys.LShiftKey || key == Keys.RShiftKey
                || key == Keys.LMenu || key == Keys.RMenu)
                return;   // чекаємо основну клавішу
            uint mods = 0;
            if ((keyData & Keys.Control) != 0) mods |= Native.MOD_CONTROL;
            if ((keyData & Keys.Alt) != 0) mods |= Native.MOD_ALT;
            if ((keyData & Keys.Shift) != 0) mods |= Native.MOD_SHIFT;
            if ((Control.ModifierKeys & Keys.LWin) != 0) mods |= Native.MOD_WIN;

            if (mods == 0 && key == Keys.Escape) { EndCapture(null); return; }   // скасувати
            if (mods == 0 && (key == Keys.Back || key == Keys.Delete)) { EndCapture(new HotkeyBinding()); return; }   // очистити

            HotkeyBinding b = new HotkeyBinding();
            b.Mods = mods;
            b.Key = key;
            EndCapture(b);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (Capturing && (e.Button == MouseButtons.XButton1 || e.Button == MouseButtons.XButton2 || e.Button == MouseButtons.Middle))
            {
                HotkeyBinding b = new HotkeyBinding();
                if ((Control.ModifierKeys & Keys.Control) != 0) b.Mods |= Native.MOD_CONTROL;
                if ((Control.ModifierKeys & Keys.Alt) != 0) b.Mods |= Native.MOD_ALT;
                if ((Control.ModifierKeys & Keys.Shift) != 0) b.Mods |= Native.MOD_SHIFT;
                b.Key = e.Button == MouseButtons.XButton1 ? Keys.XButton1 : e.Button == MouseButtons.XButton2 ? Keys.XButton2 : Keys.MButton;
                EndCapture(b);
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintParentBack(g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color bg = Capturing ? Theme.Mix(Theme.Accent, Theme.Surface, 0.75f) : (Hover ? Theme.SurfaceHover : Theme.Surface);
            Theme.FillRounded(g, r, Theme.S(6), bg);
            if (Capturing) Theme.DrawRounded(g, r, Theme.S(6), Theme.Accent, Theme.S(1.5f));
            string text = Capturing ? "Натисни клавішу… (Esc — скасувати, Backspace — очистити)" : Binding.Display;
            Font f = Capturing ? Theme.Font(8.5f, FontStyle.Regular) : Theme.Semibold(10f);
            Color fg = Capturing ? Theme.Text : (Binding.IsEmpty ? Theme.TextDim : Theme.Text);
            Theme.DrawText(g, text, f, fg, new Rectangle(Theme.S(10), 0, Width - Theme.S(20), Height),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // ---------------- темні підказки ----------------

    internal sealed class DarkToolTip : ToolTip
    {
        private const int MaxWidth = 340;

        public DarkToolTip()
        {
            OwnerDraw = true;
            InitialDelay = 450;
            ReshowDelay = 150;
            AutoPopDelay = 15000;
            UseFading = true;
            Popup += OnPopup;
            Draw += OnDraw;
        }

        private static Font TipFont { get { return Theme.Font(9f, FontStyle.Regular); } }

        private void OnPopup(object sender, PopupEventArgs e)
        {
            string text = GetToolTip(e.AssociatedControl);
            Size s = TextRenderer.MeasureText(text, TipFont, new Size(Theme.S(MaxWidth), int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            e.ToolTipSize = new Size(s.Width + Theme.S(20), s.Height + Theme.S(14));
        }

        private void OnDraw(object sender, DrawToolTipEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Color.FromArgb(14, 15, 19))) g.FillRectangle(b, e.Bounds);
            using (Pen p = new Pen(Theme.Mix(Theme.Accent, Color.Black, 0.3f), 1)) g.DrawRectangle(p, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
            Rectangle r = new Rectangle(Theme.S(10), Theme.S(7), e.Bounds.Width - Theme.S(20), e.Bounds.Height - Theme.S(14));
            Theme.DrawText(g, e.ToolTipText, TipFont, Theme.BackdropText, r, TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
        }

        /// Проставляє підказки всім елементам із заповненим Tip (рекурсивно).
        public void Attach(Control root)
        {
            foreach (Control c in root.Controls)
            {
                UiControl u = c as UiControl;
                if (u != null && !string.IsNullOrEmpty(u.Tip)) SetToolTip(u, u.Tip);
                if (c.HasChildren) Attach(c);
            }
        }
    }

    // ---------------- панель з прокруткою ----------------

    /// Вміст панелі: малює під собою фон своєї панелі (з урахуванням прокрутки).
    internal sealed class UiContentPanel : Panel, IBackdropProvider
    {
        public UiContentPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        public void PaintBackdrop(Graphics g, Rectangle rect)
        {
            IBackdropProvider p = Parent as IBackdropProvider;
            if (p != null) p.PaintBackdrop(g, new Rectangle(rect.X + Left, rect.Y + Top, rect.Width, rect.Height));
            else g.Clear(BackColor);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            PaintBackdrop(e.Graphics, ClientRectangle);
        }
    }

    /// Вікно оверлею з заокругленими кутами; може бути напівпрозорим. Вміст прокручується коліщатком.
    internal sealed class UiScrollPanel : Control, IBackdropProvider
    {
        public readonly UiContentPanel Content = new UiContentPanel();
        private int _offset;
        private bool _dragging;
        private int _dragStartY, _dragStartOffset;
        public string Title;
        public int HeaderHeight;
        public Control HeaderRight;
        public int LeftInset;      // місце зліва під вкладки
        private Bitmap _bg;        // фон вікна: шматок фону оверлею + затемнення + колір із прозорістю

        public UiScrollPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Content.BackColor = Theme.Panel;
            Controls.Add(Content);
            HeaderHeight = Theme.S(58);
            Content.MouseWheel += delegate(object s, MouseEventArgs e) { ScrollBy(-e.Delta); };
        }

        /// Будує фон вікна з фону оверлею (backdrop) — один раз, щоб не рахувати при кожному перемальовуванні.
        public void BuildBackground(Bitmap backdrop, Color tint, int opacityPct, int dimPct)
        {
            if (Width <= 0 || Height <= 0) return;
            Bitmap bmp = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                if (backdrop != null) g.DrawImage(backdrop, new Rectangle(0, 0, Width, Height), Bounds, GraphicsUnit.Pixel);
                else g.Clear(Color.Black);
                if (dimPct > 0)
                    using (SolidBrush d = new SolidBrush(Color.FromArgb(Math.Min(255, dimPct * 255 / 100), 0, 0, 0))) g.FillRectangle(d, 0, 0, Width, Height);
                int a = Math.Max(0, Math.Min(255, opacityPct * 255 / 100));
                using (SolidBrush t = new SolidBrush(Color.FromArgb(a, tint))) g.FillRectangle(t, 0, 0, Width, Height);
            }
            if (_bg != null) _bg.Dispose();
            _bg = bmp;
            BackColor = tint;
            Content.BackColor = tint;
            Invalidate(true);
        }

        public void PaintBackdrop(Graphics g, Rectangle rect)
        {
            if (_bg != null) g.DrawImage(_bg, new Rectangle(0, 0, rect.Width, rect.Height), rect, GraphicsUnit.Pixel);
            else g.Clear(Theme.Panel);
        }

        /// Звільнити фон (поки оверлей схований).
        public void ClearBackground()
        {
            if (_bg != null) { _bg.Dispose(); _bg = null; }
        }

        private int Pad { get { return Theme.S(18); } }

        public Rectangle Viewport
        {
            get { return new Rectangle(Pad + LeftInset, HeaderHeight, Width - Pad * 2 - Theme.S(8) - LeftInset, Height - HeaderHeight - Pad / 2); }
        }

        public int ContentWidth { get { return Viewport.Width; } }

        public void SetContentHeight(int h)
        {
            Content.Size = new Size(Viewport.Width, Math.Max(h, Viewport.Height));
            ScrollTo(_offset);
        }

        public void ScrollBy(int delta)
        {
            ScrollTo(_offset + delta);
        }

        public void ScrollTo(int offset)
        {
            Rectangle vp = Viewport;
            int max = Math.Max(0, Content.Height - vp.Height);
            int newOffset = Math.Max(0, Math.Min(max, offset));
            bool changed = newOffset != _offset;
            _offset = newOffset;
            Content.Location = new Point(vp.X, vp.Y - _offset);
            if (changed) Content.Invalidate(true);
            Invalidate();
        }

        public int Offset { get { return _offset; } }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            Rectangle vp = Viewport;
            Content.Width = vp.Width;
            if (HeaderRight != null)
                HeaderRight.Location = new Point(Width - Pad - HeaderRight.Width, (HeaderHeight - HeaderRight.Height) / 2 + Theme.S(2));
            UpdateRegion();
            ScrollTo(_offset);
        }

        private void UpdateRegion()
        {
            if (Width <= 0 || Height <= 0) return;
            using (GraphicsPath p = Theme.Rounded(new Rectangle(0, 0, Width, Height), Theme.S(14)))
                Region = new Region(p);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            ScrollBy(-e.Delta);
            base.OnMouseWheel(e);
        }

        private Rectangle ThumbRect
        {
            get
            {
                Rectangle vp = Viewport;
                if (Content.Height <= vp.Height) return Rectangle.Empty;
                int trackH = vp.Height;
                int thumbH = Math.Max(Theme.S(30), trackH * vp.Height / Content.Height);
                int max = Content.Height - vp.Height;
                int y = vp.Y + (trackH - thumbH) * _offset / Math.Max(1, max);
                return new Rectangle(Width - Theme.S(12), y, Theme.S(5), thumbH);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Rectangle t = ThumbRect;
            t.Inflate(Theme.S(6), 0);
            if (!t.IsEmpty && t.Contains(e.Location)) { _dragging = true; _dragStartY = e.Y; _dragStartOffset = _offset; }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                Rectangle vp = Viewport;
                int thumbH = ThumbRect.Height;
                int max = Content.Height - vp.Height;
                int trackRange = Math.Max(1, vp.Height - thumbH);
                ScrollTo(_dragStartOffset + (e.Y - _dragStartY) * max / trackRange);
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _dragging = false;
            base.OnMouseUp(e);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PaintBackdrop(g, new Rectangle(0, 0, Width, Height));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.S(14)))
            using (Pen pen = new Pen(Theme.PanelBorder, 1))
                g.DrawPath(pen, p);
            if (!string.IsNullOrEmpty(Title))
                Theme.DrawText(g, Title, Theme.Semibold(14f), Theme.Text, new Rectangle(Pad, 0, Width - Pad * 2, HeaderHeight),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            Rectangle t = ThumbRect;
            if (!t.IsEmpty) Theme.FillRounded(g, t, t.Width / 2, Theme.Mix(Theme.Surface, Color.White, 0.15f));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _bg != null) { _bg.Dispose(); _bg = null; }
            base.Dispose(disposing);
        }
    }
}
