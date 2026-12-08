using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace TtsBar
{
    class PlayItem
    {
        public string id { get; set; }
        public string time { get; set; }
        public string text { get; set; }
        public int len { get; set; }
    }

    class PlaylistForm : Form
    {
        const int WF = 600;
        const int HF = 460;
        const int BAR_H = 44;

        static PlaylistForm instance;

        List<PlayItem> items = new List<PlayItem>();
        ListBox box;
        Label lblFoot;
        FlatBtn btnClip, btnPlay, btnDel, btnClear, btnClose;
        string storePath;
        bool dragging;
        Point dragOffset;

        public static void ShowForm()
        {
            if (instance != null && !instance.IsDisposed)
            {
                if (!instance.Visible) instance.Show();
                instance.WindowState = FormWindowState.Normal;
                instance.Activate();
                instance.BringToFront();
                instance.LoadStore();
                return;
            }
            instance = new PlaylistForm();
            instance.Show();
        }

        public PlaylistForm()
        {
            storePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "playlist.json");

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(WF, HF);
            BackColor = Program.C_BG;
            Text = "播放列表";
            TopMost = true;
            ShowInTaskbar = false;
            try { Icon = SystemIcons.Application; } catch { }

            lblFoot = new Label();
            lblFoot.Bounds = new Rectangle(392, HF - 40, 196, 22);
            lblFoot.Font = Program.UiFont(8.5f, false);
            lblFoot.ForeColor = Program.C_DIM;
            lblFoot.BackColor = Program.C_BG;
            lblFoot.TextAlign = ContentAlignment.MiddleRight;
            Controls.Add(lblFoot);

            btnClose = new FlatBtn();
            btnClose.Text = "×";
            btnClose.Font = Program.UiFont(10f, true);
            btnClose.Bounds = new Rectangle(WF - 40, 8, 28, 28);
            btnClose.FillColor = Program.C_PANEL;
            btnClose.Click += delegate { Hide(); };
            Controls.Add(btnClose);

            box = new ListBox();
            box.Bounds = new Rectangle(10, BAR_H + 6, WF - 20, HF - BAR_H - 62);
            box.BackColor = Program.C_BG;
            box.ForeColor = Program.C_TEXT;
            box.BorderStyle = BorderStyle.None;
            box.DrawMode = DrawMode.OwnerDrawFixed;
            box.ItemHeight = 52;
            box.Font = Program.UiFont(9f, false);
            box.DrawItem += DrawRow;
            box.DoubleClick += delegate { PlaySelected(); };
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { PlaySelected(); e.Handled = true; }
                else if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
            };
            Controls.Add(box);

            int by = HF - 42;
            btnClip = MkBtn("添加剪贴板", 12, by, 110, 32);
            btnPlay = MkBtn("播放", 130, by, 78, 32);
            btnDel = MkBtn("删除", 216, by, 70, 32);
            btnClear = MkBtn("清空", 294, by, 70, 32);

            btnClip.Click += delegate { AddClipboard(true); };
            btnPlay.Click += delegate { PlaySelected(); };
            btnDel.Click += delegate { DeleteSelected(); };
            btnClear.Click += delegate { ClearAll(); };

            MouseDown += delegate(object s, MouseEventArgs e) { dragging = true; dragOffset = e.Location; };
            MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (dragging) Location = new Point(Location.X + e.X - dragOffset.X, Location.Y + e.Y - dragOffset.Y);
            };
            MouseUp += delegate { dragging = false; };

            LoadStore();
            AddClipboard(false);
        }

        FlatBtn MkBtn(string text, int x, int y, int w, int h)
        {
            var b = new FlatBtn();
            b.Text = text;
            b.Font = Program.UiFont(9f, false);
            b.Bounds = new Rectangle(x, y, w, h);
            b.FillColor = Program.C_PANEL;
            b.TextColor = Program.C_TEXT;
            Controls.Add(b);
            return b;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(ColorTranslator.FromHtml("#24262B")))
                g.FillRectangle(b, 0, 0, WF, BAR_H);
            using (var f = Program.UiFont(10.5f, true))
                TextRenderer.DrawText(g, "播放列表", f, new Rectangle(14, 0, 200, BAR_H),
                    Program.C_TEXT, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            using (var f = Program.UiFont(8.5f, false))
                TextRenderer.DrawText(g, "双击条目播放 · 内容长期保存在本地", f,
                    new Rectangle(110, 0, 400, BAR_H), Program.C_DIM,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            using (var p = new Pen(ColorTranslator.FromHtml("#33363C")))
                g.DrawLine(p, 0, BAR_H, WF, BAR_H);
        }

        void DrawRow(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= items.Count) return;
            var it = items[e.Index];
            var g = e.Graphics;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            var bg = sel ? ColorTranslator.FromHtml("#2B3A4F")
                         : (e.Index % 2 == 0 ? Program.C_BG : ColorTranslator.FromHtml("#1F2125"));
            using (var b = new SolidBrush(bg))
                g.FillRectangle(b, e.Bounds);

            using (var f = Program.UiFont(8f, false))
            {
                TextRenderer.DrawText(g, it.time, f,
                    new Rectangle(e.Bounds.X + 14, e.Bounds.Y + 6, 100, 18), Program.C_DIM,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                TextRenderer.DrawText(g, (it.len + " 字"), f,
                    new Rectangle(e.Bounds.Right - 80, e.Bounds.Y + 6, 66, 18), Program.C_DIM,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }

            string preview = (it.text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (preview.Length > 72) preview = preview.Substring(0, 72) + "…";
            using (var f = Program.UiFont(9f, false))
                TextRenderer.DrawText(g, preview, f,
                    new Rectangle(e.Bounds.X + 14, e.Bounds.Y + 26, e.Bounds.Width - 28, 20),
                    sel ? Color.White : Program.C_TEXT,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        // ---------- 数据 ----------

        void LoadStore()
        {
            items = new List<PlayItem>();
            try
            {
                if (File.Exists(storePath))
                {
                    var ser = new JavaScriptSerializer();
                    var list = ser.Deserialize<List<PlayItem>>(File.ReadAllText(storePath, Encoding.UTF8));
                    if (list != null) items = list;
                }
            }
            catch { items = new List<PlayItem>(); }
            Refresh2();
        }

        void SaveStore()
        {
            try
            {
                var ser = new JavaScriptSerializer();
                File.WriteAllText(storePath, ser.Serialize(items), new UTF8Encoding(false));
            }
            catch { }
        }

        void Refresh2()
        {
            box.BeginUpdate();
            box.Items.Clear();
            foreach (var it in items) box.Items.Add(it.time);
            box.EndUpdate();
            lblFoot.Text = items.Count > 0 ? ("共 " + items.Count + " 条") : "列表是空的，复制一段文字后点「添加剪贴板」";
        }

        string ClipText()
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (Clipboard.ContainsText())
                        return Clipboard.GetText(TextDataFormat.UnicodeText);
                    return "";
                }
                catch { System.Threading.Thread.Sleep(60); }
            }
            return "";
        }

        void AddClipboard(bool manual)
        {
            string text = ClipText();
            if (string.IsNullOrEmpty(text) || text.Trim().Length < 2)
            {
                if (manual) lblFoot.Text = "剪贴板里没有文字";
                return;
            }
            text = text.Trim();

            // 已存在相同内容就不重复加
            foreach (var it in items)
                if (it.text == text) { if (manual) lblFoot.Text = "这条已经在列表里了"; return; }

            var ni = new PlayItem();
            ni.id = DateTime.Now.ToString("yyyyMMddHHmmssfff");
            ni.time = DateTime.Now.ToString("MM-dd HH:mm");
            ni.text = text;
            ni.len = text.Length;
            items.Insert(0, ni);
            if (items.Count > 300) items.RemoveRange(300, items.Count - 300);
            SaveStore();
            Refresh2();
            box.SelectedIndex = 0;
            if (manual) lblFoot.Text = "已添加 " + text.Length + " 字";
        }

        void PlaySelected()
        {
            if (box.SelectedIndex < 0 || box.SelectedIndex >= items.Count)
            {
                lblFoot.Text = "先选一条";
                return;
            }
            var it = items[box.SelectedIndex];
            string t = (it.text ?? "").Trim();
            string title = t.Length > 16 ? t.Substring(0, 16) : t;
            Program.PlayText(t, title);
            lblFoot.Text = "开始朗读：" + title;
        }

        void DeleteSelected()
        {
            if (box.SelectedIndex < 0 || box.SelectedIndex >= items.Count) return;
            items.RemoveAt(box.SelectedIndex);
            SaveStore();
            Refresh2();
        }

        void ClearAll()
        {
            if (items.Count == 0) return;
            if (MessageBox.Show("清空整个播放列表？", "确认", MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Question) != DialogResult.OK) return;
            items.Clear();
            SaveStore();
            Refresh2();
        }
    }
}
