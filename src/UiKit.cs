using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TtsBar
{
    // ================= 自绘控件 =================

    class FlatBtn : Control
    {
        public Color FillColor = ColorTranslator.FromHtml("#2D2F34");
        public Color TextColor = ColorTranslator.FromHtml("#E8E8EA");
        public int Radius = 6;
        public float BaseFontSize = 9f;
        // 0 = 画文字；1 = 最小化的横线；2 = 关闭的叉；3 = 竖排图标
        public int Glyph = 0;
        // 按钮自身的不透明度：与控件条底色混合，所以背景再透也能保持清晰
        public double Alpha = 1.0;
        // 圆角外的四角由自己铺实色，否则会透出背后的桌面
        public Color BackFill = Program.C_BG;
        bool hover;

        public FlatBtn()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        static Color Mix(Color c, double a)
        {
            if (a >= 0.999) return c;
            if (a < 0) a = 0;
            Color bg = Program.C_BG;
            return Color.FromArgb(
                (int)Math.Round(c.R * a + bg.R * (1 - a)),
                (int)Math.Round(c.G * a + bg.G * (1 - a)),
                (int)Math.Round(c.B * a + bg.B * (1 - a)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            var fill = hover ? Lighten(FillColor, 14) : FillColor;
            using (var path = Draw.Rounded(r, Radius))
            using (var b = new SolidBrush(Mix(fill, Alpha)))
                g.FillPath(b, path);

            if (Glyph == 0)
            {
                TextRenderer.DrawText(g, Text, Font, r, Mix(TextColor, Alpha),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                return;
            }

            // 图标用线条自己画，保证最小化和关闭按钮的线宽、长度、位置完全一致
            Color ink = Mix(TextColor, Math.Max(Alpha, 0.75));
            int cx = Width / 2, cy = Height / 2;
            int len = Math.Max(7, (int)(Math.Min(Width, Height) * 0.34));
            using (var pen = new Pen(ink, Math.Max(1.4f, Height / 18f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (Glyph == 1)
                {
                    g.DrawLine(pen, cx - len, cy, cx + len, cy);
                }
                else if (Glyph == 2)
                {
                    int d = len - 1;
                    g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                    g.DrawLine(pen, cx + d, cy - d, cx - d, cy + d);
                }
                else if (Glyph == 3)
                {
                    // 竖排图标：一个细长的竖框，一眼看出“转成竖版”
                    int w = Math.Max(5, (int)(Height * 0.30));
                    int h = Math.Max(9, (int)(Height * 0.52));
                    using (var p2 = Draw.Rounded(new Rectangle(cx - w / 2, cy - h / 2, w, h), Math.Max(1, w / 4)))
                        g.DrawPath(pen, p2);
                    g.DrawLine(pen, cx, cy - h / 2 + 3, cx, cy + h / 2 - 3);
                }
                else if (Glyph == 4)
                {
                    // 置顶图钉：上宽下窄的帽 + 一根针，和最小化/关闭同笔宽
                    int w1 = Math.Max(6, (int)(Width * 0.30));
                    int hat = cy - Math.Max(5, (int)(Height * 0.28));
                    int neck = cy - 1;
                    int tip = cy + Math.Max(8, (int)(Height * 0.30));
                    g.DrawLine(pen, cx - w1, hat, cx + w1, hat);
                    g.DrawLine(pen, cx - w1, hat, cx - w1 / 2, neck);
                    g.DrawLine(pen, cx + w1, hat, cx + w1 / 2, neck);
                    g.DrawLine(pen, cx - w1 / 2, neck, cx + w1 / 2, neck);
                    g.DrawLine(pen, cx, neck, cx, tip);
                }
            }
        }

        static Color Lighten(Color c, int d)
        {
            return Color.FromArgb(c.A, Math.Min(255, c.R + d), Math.Min(255, c.G + d), Math.Min(255, c.B + d));
        }
    }

    class Selector : Control
    {
        public string[] Items = new string[0];
        public int SelectedIndex = -1;
        public event EventHandler ValueChanged;
        bool hover;

        public Selector()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
            Font = Program.UiFont(9f, false);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = Draw.Rounded(r, 5))
            using (var b = new SolidBrush(hover ? ColorTranslator.FromHtml("#383B42") : Program.C_PANEL))
                g.FillPath(b, path);

            int pad = Math.Max(6, Height / 4);
            var textRect = new Rectangle(pad, 0, Width - pad - Height / 2, Height);
            string txt = (SelectedIndex >= 0 && SelectedIndex < Items.Length) ? Items[SelectedIndex] : "";
            TextRenderer.DrawText(g, txt, Font, textRect, Program.C_TEXT,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            int cx = Width - Height / 3;
            int cy = Height / 2;
            int a = Math.Max(3, Height / 6);
            using (var b = new SolidBrush(Program.C_DIM))
            {
                g.FillPolygon(b, new Point[] {
                    new Point(cx - a, cy - a / 2),
                    new Point(cx + a, cy - a / 2),
                    new Point(cx, cy + a)
                });
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            ShowMenu();
            base.OnMouseDown(e);
        }

        void ShowMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Renderer = new ToolStripProfessionalRenderer(new DarkMenuTable());
            menu.BackColor = Program.C_PANEL;
            menu.ForeColor = Program.C_TEXT;
            menu.ShowImageMargin = false;
            menu.Font = Font;
            for (int i = 0; i < Items.Length; i++)
            {
                int idx = i;
                var it = new ToolStripMenuItem(Items[i]);
                it.ForeColor = (i == SelectedIndex) ? Program.C_ACCENT : Program.C_TEXT;
                it.Click += delegate
                {
                    SelectedIndex = idx;
                    Invalidate();
                    var h = ValueChanged;
                    if (h != null) h(this, EventArgs.Empty);
                };
                menu.Items.Add(it);
            }
            menu.Show(this, new Point(0, Height + 2));
        }
    }

    class Progress2 : Control
    {
        public double Ratio;
        public bool Dragging;
        public event Action<double> SeekRequested;
        bool hover;

        public Progress2()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int cy = Height / 2;
            int th = (hover || Dragging) ? Math.Max(6, Height - 2) : Math.Max(5, Height - 4);

            using (var b = new SolidBrush(Program.C_TRACK))
            using (var p = Draw.Rounded(new Rectangle(0, cy - th / 2, Width - 1, th), th / 2))
                g.FillPath(b, p);

            double r = Math.Max(0, Math.Min(1, Ratio));
            int w = (int)((Width - 1) * r);
            if (w > 2)
            {
                using (var b = new SolidBrush(Program.C_ACCENT))
                using (var p = Draw.Rounded(new Rectangle(0, cy - th / 2, w, th), th / 2))
                    g.FillPath(b, p);
                if (hover || Dragging)
                {
                    int kr = Math.Max(4, Height / 2);
                    using (var b = new SolidBrush(Color.White))
                        g.FillEllipse(b, w - kr, cy - kr, kr * 2, kr * 2);
                    using (var p = new Pen(Program.C_ACCENT, Math.Max(1f, Height / 8f)))
                        g.DrawEllipse(p, w - kr, cy - kr, kr * 2, kr * 2);
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Dragging = true; Fire(e.X); }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Dragging) Fire(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            Dragging = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        void Fire(int x)
        {
            double r = (double)x / Math.Max(1, Width);
            if (r < 0) r = 0;
            if (r > 1) r = 1;
            Ratio = r;
            var h = SeekRequested;
            if (h != null) h(r);
            Invalidate();
        }
    }

    class Slider : Control
    {
        public int Minimum = 0;
        public int Maximum = 100;
        public int Value = 100;
        public bool Dragging;
        public event EventHandler ValueChanged;

        public Slider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
        }

        public void SetValueSilent(int v)
        {
            if (v < Minimum) v = Minimum;
            if (v > Maximum) v = Maximum;
            if (Value == v) return;
            Value = v;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int pad = Math.Max(5, Height / 4);
            int cy = Height / 2;
            int th = Math.Max(4, Height / 5);
            var trackRect = new Rectangle(pad, cy - th / 2, Width - pad * 2, th);
            using (var b = new SolidBrush(Program.C_TRACK))
                FillRounded(g, trackRect, th / 2, b);

            double ratio = (double)(Value - Minimum) / Math.Max(1, Maximum - Minimum);
            int fillW = (int)((Width - pad * 2) * ratio);
            if (fillW > 0)
            {
                using (var b = new SolidBrush(Program.C_ACCENT))
                    FillRounded(g, new Rectangle(pad, cy - th / 2, fillW, th), th / 2, b);
            }

            int kr = Math.Max(5, Height / 2 - 2);
            int kx = pad + fillW;
            using (var b = new SolidBrush(Color.White))
                g.FillEllipse(b, kx - kr, cy - kr, kr * 2, kr * 2);
            using (var p = new Pen(Program.C_ACCENT, Math.Max(1f, Height / 14f)))
                g.DrawEllipse(p, kx - kr, cy - kr, kr * 2, kr * 2);
        }

        static void FillRounded(Graphics g, Rectangle r, int rad, Brush b)
        {
            using (var path = Draw.Rounded(r, rad))
                g.FillPath(b, path);
        }

        void FromX(int x)
        {
            int pad = Math.Max(5, Height / 4);
            int span = Math.Max(1, Width - pad * 2);
            double ratio = (double)(x - pad) / span;
            if (ratio < 0) ratio = 0;
            if (ratio > 1) ratio = 1;
            int v = Minimum + (int)Math.Round(ratio * (Maximum - Minimum));
            if (v == Value) return;
            Value = v;
            Invalidate();
            var h = ValueChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Dragging = true; FromX(e.X); }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Dragging) FromX(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            Dragging = false;
            base.OnMouseUp(e);
        }
    }

    class DarkMenuTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Program.C_PANEL; } }
        public override Color ImageMarginGradientBegin { get { return Program.C_PANEL; } }
        public override Color ImageMarginGradientMiddle { get { return Program.C_PANEL; } }
        public override Color ImageMarginGradientEnd { get { return Program.C_PANEL; } }
        public override Color MenuBorder { get { return Program.C_TRACK; } }
        public override Color MenuItemBorder { get { return Program.C_ACCENT; } }
        public override Color MenuItemSelected { get { return ColorTranslator.FromHtml("#3C4A5E"); } }
        public override Color MenuItemSelectedGradientBegin { get { return ColorTranslator.FromHtml("#3C4A5E"); } }
        public override Color MenuItemSelectedGradientEnd { get { return ColorTranslator.FromHtml("#3C4A5E"); } }
        public override Color SeparatorDark { get { return Program.C_TRACK; } }
        public override Color SeparatorLight { get { return Program.C_TRACK; } }
    }

    static class Draw
    {
        public static GraphicsPath Rounded(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            if (rad <= 0) { p.AddRectangle(r); return p; }
            int d = rad * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>托盘右键菜单的自绘风格：暗底、圆角高亮条、细分隔线，单层平铺无子菜单</summary>
    class TrayMenuRenderer : ToolStripProfessionalRenderer
    {
        static readonly Color Hover = ColorTranslator.FromHtml("#3B4C63");
        static readonly Color DisabledText = ColorTranslator.FromHtml("#63666D");
        static readonly Color Sep = ColorTranslator.FromHtml("#3A3C42");
        static readonly Color Border = ColorTranslator.FromHtml("#40434A");

        public TrayMenuRenderer() : base(new DarkMenuTable()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(Program.C_PANEL))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (var pen = new Pen(Border))
            using (var p = Draw.Rounded(r, 8))
                g.DrawPath(pen, p);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var it = e.Item;
            if (!it.Enabled || !(it.Selected || it.Pressed)) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(4, 1, it.Width - 9, it.Height - 2);
            using (var b = new SolidBrush(Hover))
            using (var p = Draw.Rounded(r, 5))
                g.FillPath(b, p);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // 自己画：整条菜单项高度里垂直居中，左对齐（不再走默认的略偏上对齐）
            var it = e.Item;
            Color col = !it.Enabled ? DisabledText : (it.Selected ? Color.White : it.ForeColor);
            int padL = it.Padding.Left, padR = it.Padding.Right;
            var r = new Rectangle(padL, 0, Math.Max(0, it.Width - padL - padR), it.Height);
            TextRenderer.DrawText(e.Graphics, e.Text, it.Font, r, col,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
                | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            var g = e.Graphics;
            if (e.Vertical)
            {
                using (var pen = new Pen(Sep))
                    g.DrawLine(pen, e.Item.Width / 2, 4, e.Item.Width / 2, e.Item.Height - 4);
            }
            else
            {
                int y = e.Item.Height / 2;
                using (var pen = new Pen(Sep))
                    g.DrawLine(pen, 12, y, e.Item.Width - 12, y);
            }
        }
    }

    /// <summary>
    /// 内置二维码生成：字节模式 + 纠错级别 L，版本 1~10 按内容长度自动选（容量 17~271 字节）。
    /// 只给「扫码配对」画二维码用，不依赖任何第三方库。
    /// </summary>
    static class QrCodeGen
    {
        const int MinVersion = 1;
        const int MaxVersion = 10;

        // 版本 1..10 的 L 级参数：每块纠错码字数 / 分块数
        static readonly int[] EccPerBlockL = { 0, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18 };
        static readonly int[] NumBlocksL = { 0, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4 };

        // 对齐图形中心坐标（下标 = 版本号）
        static readonly int[][] AlignPositions =
        {
            new int[0],
            new int[0],
            new[] { 6, 18 },
            new[] { 6, 22 },
            new[] { 6, 26 },
            new[] { 6, 30 },
            new[] { 6, 34 },
            new[] { 6, 22, 38 },
            new[] { 6, 24, 42 },
            new[] { 6, 26, 46 },
            new[] { 6, 28, 50 },
        };

        // 数据区能放多少个码字（不含功能图形、格式/版本信息）
        static int NumRawDataModules(int ver)
        {
            int result = (16 * ver + 128) * ver + 64;
            if (ver >= 2)
            {
                int numAlign = ver / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (ver >= 7) result -= 36;
            }
            return result;
        }

        static int DataCodewords(int ver)
        {
            return NumRawDataModules(ver) / 8 - EccPerBlockL[ver] * NumBlocksL[ver];
        }

        static int CharCountBits(int ver)
        {
            return ver <= 9 ? 8 : 16;
        }

        /// <summary>把文本编成二维码矩阵，true = 黑块。矩阵大小 = 17 + 4 * 版本。</summary>
        public static bool[,] Encode(string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text ?? "");

            int version = 0;
            for (int v = MinVersion; v <= MaxVersion; v++)
            {
                int capBits = DataCodewords(v) * 8 - 4 - CharCountBits(v);
                if (data.Length * 8 <= capBits) { version = v; break; }
            }
            if (version == 0) throw new ArgumentException("二维码内容太长（上限 271 字节）");

            byte[] dataCw = BuildDataCodewords(data, version);
            byte[] allCw = AddEccAndInterleave(dataCw, version);

            int size = version * 4 + 17;
            bool[,] modules = new bool[size, size];
            bool[,] isFunction = new bool[size, size];

            // 功能图形：定位、分隔、时序、对齐、填充占位
            DrawFunctionPatterns(modules, isFunction, version, size);
            // 数据按蛇形填进去
            DrawCodewords(modules, isFunction, allCw, size);

            // 8 种掩码挨个试，挑罚分最低的那个
            int bestMask = 0, bestPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(modules, isFunction, mask, size);
                DrawFormatBits(modules, isFunction, 1, mask, size);
                int p = GetPenaltyScore(modules, size);
                if (p < bestPenalty) { bestPenalty = p; bestMask = mask; }
                ApplyMask(modules, isFunction, mask, size);   // 异或两次 = 还原
            }
            ApplyMask(modules, isFunction, bestMask, size);
            DrawFormatBits(modules, isFunction, 1, bestMask, size);
            return modules;
        }

        /// <summary>生成白底黑块的二维码位图，整张图约 targetPx 宽（每个模块整数像素）</summary>
        public static Bitmap ToBitmap(string text, int targetPx, int marginModules)
        {
            bool[,] m = Encode(text);
            int n = m.GetLength(0);
            int total = n + marginModules * 2;
            int scale = Math.Max(1, targetPx / total);
            int px = total * scale;
            var bmp = new Bitmap(px, px);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                using (var br = new SolidBrush(Color.Black))
                {
                    for (int y = 0; y < n; y++)
                    {
                        for (int x = 0; x < n; x++)
                        {
                            if (!m[y, x]) continue;
                            g.FillRectangle(br, (marginModules + x) * scale, (marginModules + y) * scale, scale, scale);
                        }
                    }
                }
            }
            return bmp;
        }

        // ---------- 数据编码 ----------

        static void AppendBits(List<int> bits, int val, int len)
        {
            for (int i = len - 1; i >= 0; i--) bits.Add((val >> i) & 1);
        }

        static byte[] BuildDataCodewords(byte[] data, int version)
        {
            int capBits = DataCodewords(version) * 8;
            var bits = new List<int>();
            AppendBits(bits, 0x4, 4);                       // 字节模式
            AppendBits(bits, data.Length, CharCountBits(version));
            foreach (byte b in data) AppendBits(bits, b, 8);

            // 结束符（最多 4 个 0）
            int term = Math.Min(4, capBits - bits.Count);
            for (int i = 0; i < term; i++) bits.Add(0);
            // 补到整字节
            while (bits.Count % 8 != 0) bits.Add(0);
            // 交替填充码字 0xEC / 0x11
            bool flip = false;
            while (bits.Count < capBits)
            {
                AppendBits(bits, flip ? 0x11 : 0xEC, 8);
                flip = !flip;
            }

            var res = new byte[capBits / 8];
            for (int i = 0; i < res.Length; i++)
            {
                int b = 0;
                for (int j = 0; j < 8; j++) b = (b << 1) | bits[i * 8 + j];
                res[i] = (byte)b;
            }
            return res;
        }

        // ---------- 纠错码 ----------

        static byte ReedSolomonMultiply(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        static byte[] ReedSolomonComputeDivisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < result.Length; j++)
                {
                    result[j] = ReedSolomonMultiply(result[j], (byte)root);
                    if (j + 1 < result.Length) result[j] ^= result[j + 1];
                }
                root = ReedSolomonMultiply((byte)root, 0x02);
            }
            return result;
        }

        static byte[] ReedSolomonComputeRemainder(byte[] data, byte[] generator)
        {
            var result = new byte[generator.Length];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ result[0]);
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int i = 0; i < result.Length; i++)
                    result[i] ^= ReedSolomonMultiply(generator[i], factor);
            }
            return result;
        }

        static byte[] AddEccAndInterleave(byte[] data, int version)
        {
            int numBlocks = NumBlocksL[version];
            int blockEccLen = EccPerBlockL[version];
            int rawCodewords = NumRawDataModules(version) / 8;
            int dataTotal = rawCodewords - blockEccLen * numBlocks;
            int shortDataLen = dataTotal / numBlocks;
            int numLongBlocks = dataTotal % numBlocks;
            int numShortBlocks = numBlocks - numLongBlocks;

            byte[] divisor = ReedSolomonComputeDivisor(blockEccLen);
            var blocks = new List<byte[]>();
            var eccs = new List<byte[]>();
            int off = 0;
            for (int i = 0; i < numBlocks; i++)
            {
                int len = shortDataLen + (i < numShortBlocks ? 0 : 1);
                var block = new byte[len];
                Array.Copy(data, off, block, 0, len);
                off += len;
                blocks.Add(block);
                eccs.Add(ReedSolomonComputeRemainder(block, divisor));
            }

            var res = new byte[rawCodewords];
            int k = 0;
            for (int i = 0; i < shortDataLen + 1; i++)
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    if (i < blocks[b].Length) res[k++] = blocks[b][i];
                }
            }
            for (int i = 0; i < blockEccLen; i++)
            {
                for (int b = 0; b < numBlocks; b++) res[k++] = eccs[b][i];
            }
            if (k != rawCodewords) throw new InvalidOperationException("二维码码字数量不对");
            return res;
        }

        // ---------- 矩阵绘制 ----------

        static void SetFunction(bool[,] m, bool[,] fn, int x, int y, bool dark)
        {
            m[y, x] = dark;
            fn[y, x] = true;
        }

        static bool GetBit(int val, int i) { return ((val >> i) & 1) != 0; }

        static void DrawFinder(bool[,] m, bool[,] fn, int cx, int cy, int size)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int xx = cx + dx, yy = cy + dy;
                    if (xx < 0 || yy < 0 || xx >= size || yy >= size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunction(m, fn, xx, yy, dist != 2 && dist != 4);
                }
            }
        }

        static void DrawAlign(bool[,] m, bool[,] fn, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunction(m, fn, cx + dx, cy + dy, dist != 1);
                }
            }
        }

        static void DrawFunctionPatterns(bool[,] m, bool[,] fn, int version, int size)
        {
            // 时序图形
            for (int i = 0; i < size; i++)
            {
                SetFunction(m, fn, 6, i, i % 2 == 0);
                SetFunction(m, fn, i, 6, i % 2 == 0);
            }
            // 三个定位角
            DrawFinder(m, fn, 3, 3, size);
            DrawFinder(m, fn, size - 4, 3, size);
            DrawFinder(m, fn, 3, size - 4, size);

            // 对齐图形
            int[] pos = AlignPositions[version];
            int n = pos.Length;
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)) continue;
                    DrawAlign(m, fn, pos[i], pos[j]);
                }
            }

            // 先占住格式信息的位置，数据才不会填进去
            DrawFormatBits(m, fn, 1, 0, size);
            DrawVersionBits(m, fn, version, size);
        }

        static void DrawFormatBits(bool[,] m, bool[,] fn, int eccFormatBits, int mask, int size)
        {
            int data = (eccFormatBits << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++) SetFunction(m, fn, 8, i, GetBit(bits, i));
            SetFunction(m, fn, 8, 7, GetBit(bits, 6));
            SetFunction(m, fn, 8, 8, GetBit(bits, 7));
            SetFunction(m, fn, 7, 8, GetBit(bits, 8));
            for (int i = 9; i < 15; i++) SetFunction(m, fn, 14 - i, 8, GetBit(bits, i));

            for (int i = 0; i < 8; i++) SetFunction(m, fn, size - 1 - i, 8, GetBit(bits, i));
            for (int i = 8; i < 15; i++) SetFunction(m, fn, 8, size - 15 + i, GetBit(bits, i));
            SetFunction(m, fn, 8, size - 8, true);      // 固定的黑块
        }

        static void DrawVersionBits(bool[,] m, bool[,] fn, int version, int size)
        {
            if (version < 7) return;
            int rem = version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = GetBit(bits, i);
                int a = size - 11 + i % 3;
                int b = i / 3;
                SetFunction(m, fn, a, b, bit);
                SetFunction(m, fn, b, a, bit);
            }
        }

        static void DrawCodewords(bool[,] m, bool[,] fn, byte[] data, int size)
        {
            int bitLen = data.Length * 8;
            int idx = 0;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;      // 跳过竖向时序线
                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? size - 1 - vert : vert;
                        if (fn[y, x] || idx >= bitLen) continue;
                        m[y, x] = GetBit(data[idx >> 3], 7 - (idx & 7));
                        idx++;
                    }
                }
            }
        }

        static void ApplyMask(bool[,] m, bool[,] fn, int mask, int size)
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (fn[y, x]) continue;
                    bool invert;
                    switch (mask)
                    {
                        case 0: invert = (x + y) % 2 == 0; break;
                        case 1: invert = y % 2 == 0; break;
                        case 2: invert = x % 3 == 0; break;
                        case 3: invert = (x + y) % 3 == 0; break;
                        case 4: invert = (x / 3 + y / 2) % 2 == 0; break;
                        case 5: invert = (x * y) % 2 + (x * y) % 3 == 0; break;
                        case 6: invert = ((x * y) % 2 + (x * y) % 3) % 2 == 0; break;
                        default: invert = ((x + y) % 2 + (x * y) % 3) % 2 == 0; break;
                    }
                    if (invert) m[y, x] = !m[y, x];
                }
            }
        }

        // 掩码罚分：连续同色、2x2 同色块、类定位图形、黑白失衡
        static int GetPenaltyScore(bool[,] m, int size)
        {
            int penalty = 0;

            // 规则 1：行 / 列里 ≥5 个连续同色
            for (int y = 0; y < size; y++)
            {
                int run = 1;
                for (int x = 1; x < size; x++)
                {
                    if (m[y, x] == m[y, x - 1]) run++;
                    else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
                }
                if (run >= 5) penalty += 3 + (run - 5);
            }
            for (int x = 0; x < size; x++)
            {
                int run = 1;
                for (int y = 1; y < size; y++)
                {
                    if (m[y, x] == m[y - 1, x]) run++;
                    else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
                }
                if (run >= 5) penalty += 3 + (run - 5);
            }

            // 规则 2：2x2 同色块
            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    bool c = m[y, x];
                    if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1]) penalty += 3;
                }
            }

            // 规则 3：1:1:3:1:1 的类定位图形（两侧各 4 个白块）
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x + 11 <= size; x++)
                {
                    if (FinderLike(m, y, x, false, true)) penalty += 40;
                    if (FinderLike(m, y, x, true, true)) penalty += 40;
                }
            }
            for (int x = 0; x < size; x++)
            {
                for (int y = 0; y + 11 <= size; y++)
                {
                    if (FinderLike(m, y, x, false, false)) penalty += 40;
                    if (FinderLike(m, y, x, true, false)) penalty += 40;
                }
            }

            // 规则 4：黑块占比偏离 50%
            int dark = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (m[y, x]) dark++;
            int total = size * size;
            int dev = Math.Abs(dark * 100 - total * 50) / total;
            penalty += (dev / 5) * 10;
            return penalty;
        }

        // 1011101 前后各 4 个白；row=true 时沿行扫，否则沿列扫
        static bool FinderLike(bool[,] m, int y, int x, bool reversed, bool row)
        {
            for (int i = 0; i < 11; i++)
            {
                bool dark;
                int k = reversed ? 10 - i : i;
                dark = (k == 0 || k == 2 || k == 3 || k == 4 || k == 6);
                bool actual = row ? m[y, x + i] : m[y + i, x];
                if (actual != dark) return false;
            }
            return true;
        }
    }
}
