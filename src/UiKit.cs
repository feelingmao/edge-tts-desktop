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

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            var fill = hover ? Lighten(FillColor, 14) : FillColor;
            using (var path = Draw.Rounded(r, Radius))
            using (var b = new SolidBrush(fill))
                g.FillPath(b, path);
            TextRenderer.DrawText(g, Text, Font, r, TextColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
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
}
