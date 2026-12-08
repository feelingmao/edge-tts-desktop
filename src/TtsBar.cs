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
    static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        static Mutex singleMutex;

        const string ApiBase = "http://127.0.0.1:8765";
        const int W = 640;
        const int H = 126;

        public static readonly Color C_BG = ColorTranslator.FromHtml("#1C1D20");
        public static readonly Color C_PANEL = ColorTranslator.FromHtml("#2D2F34");
        public static readonly Color C_TEXT = ColorTranslator.FromHtml("#E8E8EA");
        public static readonly Color C_DIM = ColorTranslator.FromHtml("#8A8C92");
        public static readonly Color C_ACCENT = ColorTranslator.FromHtml("#4A9EFF");
        public static readonly Color C_GREEN = ColorTranslator.FromHtml("#3FBF6F");
        public static readonly Color C_TRACK = ColorTranslator.FromHtml("#3A3C42");

        static string root, binDir, cfgPath, posPath, pyw, svcScript;
        static Form form;
        static FlatBtn btnPlay, btnStop, btnReplay, btnList, btnFile;
        static Label lblTitle, lblTime, lblTip;
        static Progress2 prog;
        static Slider volSlider;
        static Selector selVoice, selRate;
        static System.Windows.Forms.Timer tick;
        static NotifyIcon tray;
        static bool dragging, closingToTray, loadingConfig;
        static Point dragOffset;
        static double lastPos, lastDur;
        static bool serviceStarted;

        static readonly string[] VoiceIds = {
            "zh-CN-YunxiNeural", "zh-CN-YunjianNeural", "zh-CN-YunyangNeural", "zh-CN-YunxiaNeural",
            "zh-CN-XiaoxiaoNeural", "zh-CN-XiaoyiNeural", "zh-CN-liaoning-XiaobeiNeural",
            "zh-CN-shaanxi-XiaoniNeural", "zh-HK-HiuMaanNeural", "zh-TW-HsiaoChenNeural",
            "en-US-AriaNeural", "en-US-GuyNeural"
        };
        static readonly string[] VoiceNames = {
            "云希·男声自然", "云健·男声浑厚", "云扬·男声播报", "云夏·男声少年",
            "晓晓·女声亲切", "晓伊·女声活泼", "晓北·东北女声",
            "晓妮·陕西女声", "曉曼·粤语女声", "曉臻·台湾女声",
            "Aria·英文女声", "Guy·英文男声"
        };
        static readonly string[] RateValues = { "-30%", "-20%", "-10%", "+0%", "+10%", "+15%", "+20%", "+30%", "+50%" };

        [STAThread]
        static void Main()
        {
            bool createdNew;
            singleMutex = new Mutex(true, "TtsBar_SingleInstance_9F3A", out createdNew);
            if (!createdNew)
            {
                // 已经有一个在跑，把它的窗口叫到前面来，自己退出
                IntPtr existing = FindWindow(null, "朗读控制条");
                if (existing != IntPtr.Zero)
                {
                    ShowWindow(existing, 9);   // SW_RESTORE
                    SetForegroundWindow(existing);
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            binDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            root = Path.GetDirectoryName(binDir);
            cfgPath = Path.Combine(binDir, "config.json");
            posPath = Path.Combine(binDir, "bar_pos.json");
            pyw = Path.Combine(root, "python", "pythonw.exe");
            svcScript = Path.Combine(binDir, "player_service.py");

            BuildUi();
            Application.Run(form);
        }

        public static Font UiFont(float size, bool bold)
        {
            try { return new Font("微软雅黑", size, bold ? FontStyle.Bold : FontStyle.Regular); }
            catch { return new Font(FontFamily.GenericSansSerif, size, bold ? FontStyle.Bold : FontStyle.Regular); }
        }

        static void BuildUi()
        {
            form = new Form();
            form.FormBorderStyle = FormBorderStyle.None;
            form.StartPosition = FormStartPosition.Manual;
            form.ClientSize = new Size(W, H);
            form.BackColor = C_BG;
            form.ShowInTaskbar = true;
            form.Text = "朗读控制条";
            form.TopMost = true;
            form.MaximizeBox = false;
            form.Location = LoadPos();
            try { form.Icon = SystemIcons.Application; } catch { }

            var f9 = UiFont(9f, false);

            btnPlay = MakeBtn("播放", 12, 10, 74, 32, C_ACCENT);
            btnStop = MakeBtn("停止", 92, 10, 58, 32, C_PANEL);
            btnReplay = MakeBtn("重听", 156, 10, 58, 32, C_PANEL);
            btnList = MakeBtn("列表", 220, 10, 58, 32, C_PANEL);
            btnFile = MakeBtn("文件", 284, 10, 58, 32, C_PANEL);

            btnPlay.Click += delegate { DoToggle(); };
            btnStop.Click += delegate { Http("/stop", "POST", "{}"); };
            btnReplay.Click += delegate { Http("/seek", "POST", "{\"pos\":0}"); Http("/resume", "POST", "{}"); };
            btnList.Click += delegate { PlaylistForm.ShowForm(); };
            btnFile.Click += delegate { PickFile(); };

            lblTitle = new Label();
            lblTitle.Bounds = new Rectangle(350, 10, 212, 32);
            lblTitle.Font = f9;
            lblTitle.ForeColor = C_TEXT;
            lblTitle.BackColor = Color.Transparent;
            lblTitle.TextAlign = ContentAlignment.MiddleLeft;
            lblTitle.AutoEllipsis = true;
            lblTitle.Text = "等待播放";
            form.Controls.Add(lblTitle);

            // 右上角：最小化到任务栏 / 收进托盘
            var btnMin = MakeBtn("—", 578, 8, 28, 26, C_PANEL);
            var btnClose = MakeBtn("×", 610, 8, 26, 26, C_PANEL);
            btnMin.Font = UiFont(10f, true);
            btnClose.Font = UiFont(10f, true);
            btnMin.Click += delegate { form.WindowState = FormWindowState.Minimized; };
            btnClose.Click += delegate { HideToTray(); };

            prog = new Progress2();
            prog.Bounds = new Rectangle(12, 49, W - 24, 12);
            prog.SeekRequested += delegate(double ratio)
            {
                if (lastDur <= 0) return;
                double t = ratio * lastDur;
                Http("/seek", "POST", "{\"pos\":" + t.ToString("F2", CultureInfo.InvariantCulture) + "}");
            };
            form.Controls.Add(prog);

            lblTime = new Label();
            lblTime.Bounds = new Rectangle(12, 60, 150, 20);
            lblTime.Font = UiFont(9f, false);
            lblTime.ForeColor = C_DIM;
            lblTime.BackColor = Color.Transparent;
            lblTime.Text = "00:00 / 00:00";
            form.Controls.Add(lblTime);

            var volTag = new Label();
            volTag.Bounds = new Rectangle(472, 63, 36, 20);
            volTag.Font = f9;
            volTag.ForeColor = C_DIM;
            volTag.BackColor = Color.Transparent;
            volTag.Text = "音量";
            form.Controls.Add(volTag);

            volSlider = new Slider();
            volSlider.Bounds = new Rectangle(510, 58, 118, 22);
            volSlider.Minimum = 0;
            volSlider.Maximum = 100;
            volSlider.Value = 100;
            volSlider.ValueChanged += delegate
            {
                Http("/volume", "POST", "{\"value\":" + volSlider.Value + "}");
            };
            form.Controls.Add(volSlider);

            lblTip = new Label();
            lblTip.Bounds = new Rectangle(12, 88, 150, 24);
            lblTip.Font = f9;
            lblTip.ForeColor = C_DIM;
            lblTip.BackColor = Color.Transparent;
            lblTip.Text = "连接中";
            form.Controls.Add(lblTip);

            selVoice = new Selector();
            selVoice.Bounds = new Rectangle(168, 88, 158, 24);
            selVoice.Items = VoiceNames;
            selVoice.ValueChanged += delegate { SaveConfig(); };
            form.Controls.Add(selVoice);

            selRate = new Selector();
            selRate.Bounds = new Rectangle(334, 88, 78, 24);
            selRate.Items = RateValues;
            selRate.ValueChanged += delegate { SaveConfig(); };
            form.Controls.Add(selRate);

            LoadConfig();

            form.MouseDown += OnDragStart;
            form.MouseMove += OnDragMove;
            form.MouseUp += delegate { dragging = false; };
            lblTitle.MouseDown += OnDragStart;
            lblTitle.MouseMove += OnDragMove;
            lblTitle.MouseUp += delegate { dragging = false; };

            form.Move += delegate { if (form.WindowState == FormWindowState.Normal) SavePos(); };
            form.FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!closingToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                }
            };

            BuildTray();

            tick = new System.Windows.Forms.Timer();
            tick.Interval = 400;
            tick.Tick += delegate { Poll(); };
            tick.Start();

            form.Shown += delegate
            {
                form.WindowState = FormWindowState.Normal;
                form.Activate();
                ThreadPool.QueueUserWorkItem(delegate { EnsureService(); });
            };
        }

        static FlatBtn MakeBtn(string text, int x, int y, int w, int h, Color fill)
        {
            var b = new FlatBtn();
            b.Text = text;
            b.Bounds = new Rectangle(x, y, w, h);
            b.Font = UiFont(9f, false);
            b.FillColor = fill;
            b.TextColor = C_TEXT;
            b.Radius = 6;
            form.Controls.Add(b);
            return b;
        }

        static void BuildTray()
        {
            tray = new NotifyIcon();
            try { tray.Icon = SystemIcons.Application; } catch { }
            tray.Text = "朗读控制条";
            tray.Visible = true;
            tray.DoubleClick += delegate { Restore(); };

            var menu = new ContextMenuStrip();
            menu.Renderer = new ToolStripProfessionalRenderer(new DarkMenuTable());
            menu.BackColor = C_PANEL;
            menu.ForeColor = C_TEXT;
            menu.ShowImageMargin = false;

            var miShow = new ToolStripMenuItem("显示控制条");
            miShow.ForeColor = C_TEXT;
            miShow.Click += delegate { Restore(); };

            var miMin = new ToolStripMenuItem("最小化到任务栏");
            miMin.ForeColor = C_TEXT;
            miMin.Click += delegate { Restore(); form.WindowState = FormWindowState.Minimized; };

            var miExit = new ToolStripMenuItem("退出");
            miExit.ForeColor = C_TEXT;
            miExit.Click += delegate
            {
                closingToTray = true;
                if (tray != null) { tray.Visible = false; tray.Dispose(); }
                Application.Exit();
            };

            menu.Items.Add(miShow);
            menu.Items.Add(miMin);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            tray.ContextMenuStrip = menu;
        }

        static void HideToTray()
        {
            form.Hide();
            if (tray != null && !tray.Visible) tray.Visible = true;
        }

        static void Restore()
        {
            if (!form.Visible) form.Show();
            form.ShowInTaskbar = true;
            form.WindowState = FormWindowState.Normal;
            form.Activate();
            form.BringToFront();
        }

        static void OnDragStart(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            dragOffset = form.PointToClient(((Control)s).PointToScreen(e.Location));
        }

        static void OnDragMove(object s, MouseEventArgs e)
        {
            if (!dragging) return;
            Point screen = ((Control)s).PointToScreen(e.Location);
            form.Location = new Point(screen.X - dragOffset.X, screen.Y - dragOffset.Y);
        }

        static void DoToggle()
        {
            Http("/toggle", "POST", "{}");
            Thread.Sleep(100);
            Poll();
        }

        static void Poll()
        {
            var st = GetStatus();
            if (st == null)
            {
                lblTip.Text = "服务未启动";
                lblTip.ForeColor = ColorTranslator.FromHtml("#E06060");
                if (!serviceStarted) { serviceStarted = true; ThreadPool.QueueUserWorkItem(delegate { EnsureService(); }); }
                return;
            }
            serviceStarted = true;

            string state = S(st, "state");
            string title = S(st, "title");
            double pos = D(st, "pos");
            double dur = D(st, "dur");
            int vol = (int)D(st, "volume");

            lastPos = pos;
            lastDur = dur;

            if (!string.IsNullOrEmpty(title)) lblTitle.Text = title;
            lblTime.Text = Fmt(pos) + " / " + Fmt(dur);

            if (dur > 0)
            {
                double ratio = pos / dur;
                if (ratio < 0) ratio = 0;
                if (ratio > 1) ratio = 1;
                if (!prog.Dragging) prog.Ratio = ratio;
            }
            else if (!prog.Dragging) prog.Ratio = 0;

            if (state == "playing")
            {
                btnPlay.Text = "暂停";
                btnPlay.FillColor = C_ACCENT;
                lblTip.Text = "● 正在朗读";
                lblTip.ForeColor = C_ACCENT;
            }
            else if (state == "paused")
            {
                btnPlay.Text = "继续";
                btnPlay.FillColor = C_GREEN;
                lblTip.Text = "● 已暂停";
                lblTip.ForeColor = C_GREEN;
            }
            else
            {
                btnPlay.Text = "播放";
                btnPlay.FillColor = C_PANEL;
                lblTip.Text = state == "ended" ? "○ 播放结束" : "○ 空闲";
                lblTip.ForeColor = C_DIM;
            }
            btnPlay.Invalidate();

            if (!volSlider.Dragging && volSlider.Value != vol)
            {
                if (vol < volSlider.Minimum) vol = volSlider.Minimum;
                if (vol > volSlider.Maximum) vol = volSlider.Maximum;
                volSlider.SetValueSilent(vol);
            }
        }

        static string Fmt(double sec)
        {
            if (sec < 0) sec = 0;
            int m = (int)(sec / 60);
            int s = (int)(sec % 60);
            return string.Format("{0:00}:{1:00}", m, s);
        }

        static void LoadConfig()
        {
            string voice = "zh-CN-YunxiNeural";
            string rate = "+0%";
            try
            {
                if (File.Exists(cfgPath))
                {
                    var ser = new JavaScriptSerializer();
                    var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(cfgPath, Encoding.UTF8));
                    if (d != null)
                    {
                        if (d.ContainsKey("voice") && d["voice"] != null) voice = Convert.ToString(d["voice"]);
                        if (d.ContainsKey("rate") && d["rate"] != null) rate = Convert.ToString(d["rate"]);
                    }
                }
            }
            catch { }

            int vi = Array.IndexOf(VoiceIds, voice);
            if (vi < 0) vi = 0;
            int ri = Array.IndexOf(RateValues, rate);
            if (ri < 0) ri = 3;

            loadingConfig = true;
            selVoice.SelectedIndex = vi;
            selRate.SelectedIndex = ri;
            loadingConfig = false;
            selVoice.Invalidate();
            selRate.Invalidate();
        }

        static void SaveConfig()
        {
            if (loadingConfig) return;
            if (selVoice.SelectedIndex < 0 || selRate.SelectedIndex < 0) return;
            var d = new Dictionary<string, object>();
            d["voice"] = VoiceIds[selVoice.SelectedIndex];
            d["rate"] = RateValues[selRate.SelectedIndex];
            try
            {
                var ser = new JavaScriptSerializer();
                File.WriteAllText(cfgPath, ser.Serialize(d), new UTF8Encoding(false));
            }
            catch { }
        }

        static Point LoadPos()
        {
            try
            {
                if (File.Exists(posPath))
                {
                    var t = File.ReadAllText(posPath);
                    var ms = Regex.Matches(t, @"-?\d+");
                    if (ms.Count >= 2)
                    {
                        int x = int.Parse(ms[0].Value);
                        int y = int.Parse(ms[1].Value);
                        var wa0 = Screen.PrimaryScreen.WorkingArea;
                        if (x > -50 && x < wa0.Right && y > -20 && y < wa0.Bottom)
                        {
                            if (x + W > wa0.Right - 4) x = wa0.Right - W - 4;
                            if (y + H > wa0.Bottom - 4) y = wa0.Bottom - H - 4;
                            if (x < 0) x = 0;
                            if (y < 0) y = 0;
                            return new Point(x, y);
                        }
                    }
                }
            }
            catch { }
            var wa = Screen.PrimaryScreen.WorkingArea;
            return new Point((wa.Width - W) / 2, wa.Bottom - 150);
        }

        static void SavePos()
        {
            try
            {
                var p = form.Location;
                File.WriteAllText(posPath, "{\"x\":" + p.X + ",\"y\":" + p.Y + "}", new UTF8Encoding(false));
            }
            catch { }
        }

        static void EnsureService()
        {
            if (Http("/status") != null) return;
            if (!File.Exists(pyw) || !File.Exists(svcScript)) return;
            try
            {
                var psi = new ProcessStartInfo(pyw, "\"" + svcScript + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }
            for (int i = 0; i < 24; i++)
            {
                Thread.Sleep(250);
                if (Http("/status") != null) return;
            }
        }

        // ---------- 朗读入口 ----------

        static void PickFile()
        {
            var dlg = new OpenFileDialog();
            dlg.Title = "选择要朗读的文件";
            dlg.Filter = "文本与文档|*.txt;*.md;*.markdown;*.docx;*.doc;*.log;*.csv;*.json;*.srt|所有文件|*.*";
            dlg.CheckFileExists = true;
            if (dlg.ShowDialog(form) == DialogResult.OK)
                PlayFile(dlg.FileName);
        }

        public static void PlayText(string text, string title)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "tts_bar_input.txt");
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                LaunchSpeak("--input \"" + tmp + "\" --title \"" + Safe(title) + "\"");
            }
            catch { }
        }

        public static void PlayFile(string path)
        {
            try { LaunchSpeak("--file \"" + path + "\""); }
            catch { }
        }

        static void LaunchSpeak(string args)
        {
            string pywExe = Path.Combine(root, "python", "pythonw.exe");
            string speak = Path.Combine(binDir, "speak.py");
            if (!File.Exists(pywExe) || !File.Exists(speak)) return;
            var psi = new ProcessStartInfo(pywExe, "\"" + speak + "\" " + args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }

        static string Safe(string s)
        {
            return (s ?? "").Replace("\"", "").Replace("\r", " ").Replace("\n", " ");
        }

        static string Http(string path, string method, string body)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(ApiBase + path);
                req.Method = method;
                req.Proxy = null;
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                req.KeepAlive = false;
                if (body != null)
                {
                    var data = Encoding.UTF8.GetBytes(body);
                    req.ContentType = "application/json";
                    req.ContentLength = data.Length;
                    using (var s = req.GetRequestStream()) { s.Write(data, 0, data.Length); s.Flush(); }
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    return sr.ReadToEnd();
                }
            }
            catch { return null; }
        }

        static string Http(string path) { return Http(path, "GET", null); }

        static Dictionary<string, object> GetStatus()
        {
            var s = Http("/status");
            if (string.IsNullOrEmpty(s)) return null;
            try
            {
                var ser = new JavaScriptSerializer();
                return ser.Deserialize<Dictionary<string, object>>(s);
            }
            catch { return null; }
        }

        static string S(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return "";
            return Convert.ToString(v);
        }

        static double D(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return 0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }
    }

    // ---------------- 自绘控件 ----------------

    class FlatBtn : Control
    {
        public Color FillColor = ColorTranslator.FromHtml("#2D2F34");
        public Color TextColor = ColorTranslator.FromHtml("#E8E8EA");
        public int Radius = 6;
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

            var textRect = new Rectangle(8, 0, Width - 26, Height);
            string txt = (SelectedIndex >= 0 && SelectedIndex < Items.Length) ? Items[SelectedIndex] : "";
            TextRenderer.DrawText(g, txt, Font, textRect, Program.C_TEXT,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            int cx = Width - 12, cy = Height / 2;
            using (var b = new SolidBrush(Program.C_DIM))
            {
                g.FillPolygon(b, new Point[] {
                    new Point(cx - 4, cy - 2),
                    new Point(cx + 4, cy - 2),
                    new Point(cx, cy + 3)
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
            int th = (hover || Dragging) ? 8 : 6;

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
                    using (var b = new SolidBrush(Color.White))
                        g.FillEllipse(b, w - 5, cy - 5, 10, 10);
                    using (var p = new Pen(Program.C_ACCENT, 1.5f))
                        g.DrawEllipse(p, w - 5, cy - 5, 10, 10);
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

            int pad = 7;
            int cy = Height / 2;
            var trackRect = new Rectangle(pad, cy - 2, Width - pad * 2, 4);
            using (var b = new SolidBrush(Program.C_TRACK))
                FillRounded(g, trackRect, 2, b);

            double ratio = (double)(Value - Minimum) / Math.Max(1, Maximum - Minimum);
            int fillW = (int)((Width - pad * 2) * ratio);
            if (fillW > 0)
            {
                using (var b = new SolidBrush(Program.C_ACCENT))
                    FillRounded(g, new Rectangle(pad, cy - 2, fillW, 4), 2, b);
            }

            int kx = pad + fillW;
            using (var b = new SolidBrush(Color.White))
                g.FillEllipse(b, kx - 6, cy - 6, 12, 12);
            using (var p = new Pen(Program.C_ACCENT, 1.5f))
                g.DrawEllipse(p, kx - 6, cy - 6, 12, 12);
        }

        static void FillRounded(Graphics g, Rectangle r, int rad, Brush b)
        {
            using (var path = Draw.Rounded(r, rad))
                g.FillPath(b, path);
        }

        void FromX(int x)
        {
            int pad = 7;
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
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
