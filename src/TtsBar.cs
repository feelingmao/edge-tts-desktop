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
    class PlayItem
    {
        public string id { get; set; }
        public string time { get; set; }
        public int len { get; set; }
        public string text { get; set; }
        public string title { get; set; }
        public string kind { get; set; }   // text / file
        public string file { get; set; }
    }

    static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        static Mutex singleMutex;

        public const string ApiBase = "http://127.0.0.1:8765";

        public static readonly Color C_BG = ColorTranslator.FromHtml("#1C1D20");
        public static readonly Color C_BG2 = ColorTranslator.FromHtml("#202226");
        public static readonly Color C_PANEL = ColorTranslator.FromHtml("#2D2F34");
        public static readonly Color C_TEXT = ColorTranslator.FromHtml("#E8E8EA");
        public static readonly Color C_DIM = ColorTranslator.FromHtml("#8A8C92");
        public static readonly Color C_ACCENT = ColorTranslator.FromHtml("#4A9EFF");
        public static readonly Color C_GREEN = ColorTranslator.FromHtml("#3FBF6F");
        public static readonly Color C_TRACK = ColorTranslator.FromHtml("#3A3C42");
        public static readonly Color C_ERR = ColorTranslator.FromHtml("#E06060");
        public static readonly Color C_WARN = ColorTranslator.FromHtml("#E0A030");

        public static string Root;
        public static string BinDir;

        [STAThread]
        static void Main()
        {
            bool createdNew;
            singleMutex = new Mutex(true, "TtsBar_SingleInstance_9F3A", out createdNew);
            if (!createdNew)
            {
                IntPtr existing = FindWindow(null, "朗读控制条");
                if (existing != IntPtr.Zero)
                {
                    ShowWindow(existing, 9);
                    SetForegroundWindow(existing);
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            BinDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            Root = Path.GetDirectoryName(BinDir);

            Application.Run(new MainForm());
        }

        public static Font UiFont(float size, bool bold)
        {
            if (size < 5f) size = 5f;
            try { return new Font("微软雅黑", size, bold ? FontStyle.Bold : FontStyle.Regular); }
            catch { return new Font(FontFamily.GenericSansSerif, size, bold ? FontStyle.Bold : FontStyle.Regular); }
        }

        public static string Http(string path, string method, string body)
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

        public static string Http(string path) { return Http(path, "GET", null); }

        public static Dictionary<string, object> GetStatus()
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

        public static string S(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return "";
            return Convert.ToString(v);
        }

        public static double D(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return 0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        public static void LaunchSpeak(string args)
        {
            string pywExe = Path.Combine(Root, "python", "pythonw.exe");
            string speak = Path.Combine(BinDir, "speak.py");
            if (!File.Exists(pywExe) || !File.Exists(speak)) return;
            var psi = new ProcessStartInfo(pywExe, "\"" + speak + "\" " + args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }

        public static string Safe(string s)
        {
            return (s ?? "").Replace("\"", "").Replace("\r", " ").Replace("\n", " ");
        }

        /// <summary>正文指纹，用作合成缓存的键：同一段内容第二次点就直接播，不再等合成</summary>
        public static string Md5(string s)
        {
            try
            {
                using (var md5 = System.Security.Cryptography.MD5.Create())
                {
                    byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                    var sb = new StringBuilder(h.Length * 2);
                    foreach (byte b in h) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }
    }

    partial class MainForm : Form
    {
        // 基准尺寸（scale = 1.0 时的像素）
        const int W = 640;
        const int BAR_H = 126;
        const int LIST_H = 280;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        FlatBtn btnPlay, btnStop, btnReplay, btnList, btnFile;
        FlatBtn btnPin, btnAlpha;
        FlatBtn btnMin, btnClose;
        FlatBtn btnClip, btnItemPlay, btnDel, btnClear;
        Label lblTitle, lblTime, lblTip, lblCount;
        Progress2 prog;
        Slider volSlider;
        Selector selVoice, selRate;
        ListBox box;
        NotifyIcon tray;
        System.Windows.Forms.Timer backTimer;
        uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        List<PlayItem> items = new List<PlayItem>();

        string storePath, cfgPath, posPath, synthStatePath;

        double scale = 1.0;
        bool expanded, listOnTop;
        int curListH;

        bool dragging, resizing, layingOut, polling, loadingConfig, closingToTray;
        Point dragOffset, resizeStart;
        double resizeStartScale;

        double lastPos, lastDur;
        bool serviceStarted;
        int savedVolume = 100;
        bool volPushed;
        string lastState = "";
        DateTime lastMediaKey = DateTime.MinValue;
        bool pinned;
        int opacityPct = 100;
        DateTime lastPlayClick = DateTime.MinValue;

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

        public MainForm()
        {
            storePath = Path.Combine(Program.BinDir, "playlist.json");
            cfgPath = Path.Combine(Program.BinDir, "config.json");
            posPath = Path.Combine(Program.BinDir, "bar_pos.json");
            synthStatePath = Path.Combine(Program.BinDir, "synth_state.json");

            AutoScaleMode = AutoScaleMode.None;
            KeyPreview = true;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = Program.C_BG;
            Text = "朗读控制条";
            // 默认不置顶：只有窗口处于激活状态时才临时浮起，一失焦就让位给别的窗口
            TopMost = false;
            ShowInTaskbar = true;
            MaximizeBox = false;

            BuildControls();
            LoadConfig();
            LoadStore();

            Location = LoadPos();
            ApplyLayout();
            ApplyRounded();

            Shown += delegate
            {
                WindowState = FormWindowState.Normal;
                Activate();
                ApplyPin();
                ThreadPool.QueueUserWorkItem(delegate { EnsureService(); });
            };

            // 焦点跟随：激活时浮到最前，切到别的程序就退到后面去，不做常驻置顶
            // 用定时器轮询前台窗口，比 Deactivate 事件可靠（菜单/对话框不会误判）
            backTimer = new System.Windows.Forms.Timer();
            backTimer.Interval = 400;
            backTimer.Tick += delegate
            {
                if (!Visible) return;
                // 手动置顶模式下不参与"失焦沉底"，保持压在最上
                if (pinned)
                {
                    if (!TopMost) TopMost = true;
                    return;
                }
                IntPtr fg = GetForegroundWindow();
                uint fpid = 0;
                if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fpid);
                // 前台窗口属于本进程（含下拉菜单、文件对话框）就算“有焦点”
                bool mine = fpid != 0 && fpid == myPid;
                if (mine)
                {
                    if (!TopMost) TopMost = true;
                }
                else if (TopMost)
                {
                    // 真的被别的程序接管了：取消置顶并沉到后面，不再压着别人
                    TopMost = false;
                    SendToBack();
                }
            };
            backTimer.Start();
        }

        // ---------------- 缩放辅助 ----------------

        int S(int v) { return (int)Math.Round(v * scale); }
        float Sf(float v) { return (float)(v * scale); }
        Rectangle R(int x, int y, int w, int h, int off)
        {
            return new Rectangle(S(x), S(y) + off, S(w), S(h));
        }

        // ---------------- 界面构建 ----------------

        void BuildControls()
        {
            btnPlay = MkBtn("播放", Program.C_ACCENT, 9f);
            btnStop = MkBtn("停止", Program.C_PANEL, 9f);
            btnReplay = MkBtn("重听", Program.C_PANEL, 9f);
            btnList = MkBtn("列表", Program.C_PANEL, 9f);
            btnFile = MkBtn("文件", Program.C_PANEL, 9f);
            btnPin = MkBtn("置顶", Program.C_PANEL, 9f);
            btnAlpha = MkBtn("100%", Program.C_PANEL, 9f);

            btnPlay.Click += delegate { DoToggle(); };
            btnStop.Click += delegate { Program.Http("/stop", "POST", "{}"); };
            btnReplay.Click += delegate
            {
                Program.Http("/seek", "POST", "{\"pos\":0}");
                Program.Http("/resume", "POST", "{}");
            };
            btnList.Click += delegate { ToggleList(); };
            btnFile.Click += delegate { PickFile(); };
            btnPin.Click += delegate { TogglePin(); };
            btnAlpha.Click += delegate { CycleAlpha(); };

            btnMin = MkBtn("—", Program.C_PANEL, 10f);
            btnClose = MkBtn("×", Program.C_PANEL, 10f);
            btnMin.Click += delegate { WindowState = FormWindowState.Minimized; };
            btnClose.Click += delegate { HideToTray(); };

            lblTitle = new Label();
            lblTitle.Font = Program.UiFont(9f, false);
            lblTitle.ForeColor = Program.C_TEXT;
            lblTitle.BackColor = Color.Transparent;
            lblTitle.TextAlign = ContentAlignment.MiddleLeft;
            lblTitle.AutoEllipsis = true;
            lblTitle.Text = "等待播放";
            Controls.Add(lblTitle);

            prog = new Progress2();
            prog.SeekRequested += delegate(double ratio)
            {
                if (lastDur <= 0) return;
                double t = ratio * lastDur;
                Program.Http("/seek", "POST", "{\"pos\":" + t.ToString("F2", CultureInfo.InvariantCulture) + "}");
            };
            Controls.Add(prog);

            lblTime = new Label();
            lblTime.Font = Program.UiFont(9f, false);
            lblTime.ForeColor = Program.C_DIM;
            lblTime.BackColor = Color.Transparent;
            lblTime.Text = "00:00 / 00:00";
            Controls.Add(lblTime);

            var volTag = new Label();
            volTag.Text = "音量";
            volTag.Font = Program.UiFont(9f, false);
            volTag.ForeColor = Program.C_DIM;
            volTag.BackColor = Color.Transparent;
            volTag.Name = "volTag";
            Controls.Add(volTag);

            volSlider = new Slider();
            volSlider.Minimum = 0;
            volSlider.Maximum = 100;
            volSlider.Value = savedVolume;
            volSlider.ValueChanged += delegate
            {
                Program.Http("/volume", "POST", "{\"value\":" + volSlider.Value + "}");
                SaveConfig();
            };
            Controls.Add(volSlider);

            lblTip = new Label();
            lblTip.Font = Program.UiFont(9f, false);
            lblTip.ForeColor = Program.C_DIM;
            lblTip.BackColor = Color.Transparent;
            lblTip.AutoEllipsis = true;
            lblTip.Text = "连接中";
            Controls.Add(lblTip);

            selVoice = new Selector();
            selVoice.Items = VoiceNames;
            selVoice.ValueChanged += delegate { SaveConfig(); };
            Controls.Add(selVoice);

            selRate = new Selector();
            selRate.Items = RateValues;
            selRate.ValueChanged += delegate { SaveConfig(); };
            Controls.Add(selRate);

            // ----- 列表区 -----
            lblCount = new Label();
            lblCount.Font = Program.UiFont(8.5f, false);
            lblCount.ForeColor = Program.C_DIM;
            lblCount.BackColor = Program.C_BG2;
            lblCount.TextAlign = ContentAlignment.MiddleRight;
            lblCount.Visible = false;
            Controls.Add(lblCount);

            box = new ListBox();
            box.BackColor = Program.C_BG2;
            box.ForeColor = Program.C_TEXT;
            box.BorderStyle = BorderStyle.None;
            box.DrawMode = DrawMode.OwnerDrawFixed;
            box.Font = Program.UiFont(9f, false);
            box.DrawItem += DrawRow;
            box.DoubleClick += delegate { PlaySelected(); };
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { PlaySelected(); e.Handled = true; }
                else if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
                else if (e.KeyCode == Keys.Escape) { ToggleList(); e.Handled = true; }
            };
            box.Visible = false;
            Controls.Add(box);

            btnClip = MkBtn("添加剪贴板", Program.C_PANEL, 9f);
            btnItemPlay = MkBtn("播放", Program.C_PANEL, 9f);
            btnDel = MkBtn("删除", Program.C_PANEL, 9f);
            btnClear = MkBtn("清空", Program.C_PANEL, 9f);
            btnClip.Visible = btnItemPlay.Visible = btnDel.Visible = btnClear.Visible = false;

            btnClip.Click += delegate { AddClipboard(true); };
            btnItemPlay.Click += delegate { PlaySelected(); };
            btnDel.Click += delegate { DeleteSelected(); };
            btnClear.Click += delegate { ClearAll(); };

            MouseDown += OnFormMouseDown;
            MouseMove += OnFormMouseMove;
            MouseUp += delegate { dragging = false; resizing = false; };
            lblTitle.MouseDown += OnFormMouseDown;
            lblTitle.MouseMove += OnFormMouseMove;
            lblTitle.MouseUp += delegate { dragging = false; resizing = false; };

            MouseWheel += OnWheel;

            Move += delegate { if (WindowState == FormWindowState.Normal && !expanded) SavePos(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!closingToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                }
            };

            BuildTray();

            var tick = new System.Windows.Forms.Timer();
            tick.Interval = 400;
            tick.Tick += delegate { Poll(); };
            tick.Start();

            InstallMediaKeyHook();
        }

        FlatBtn MkBtn(string text, Color fill, float fs)
        {
            var b = new FlatBtn();
            b.Text = text;
            b.Font = Program.UiFont(9f, false);
            b.FillColor = fill;
            b.TextColor = Program.C_TEXT;
            b.Radius = 6;
            b.BaseFontSize = fs;
            Controls.Add(b);
            return b;
        }

        // ---------------- 布局 ----------------

        void ApplyLayout()
        {
            if (layingOut) return;
            layingOut = true;
            try
            {
                int w = S(W);
                int barH = S(BAR_H);

                // 列表高度跟随缩放，同时不能超出屏幕
                if (expanded)
                {
                    int maxFit = Screen.PrimaryScreen.WorkingArea.Height - barH;
                    curListH = Math.Min(S(LIST_H), Math.Max(S(140), maxFit));
                }

                int listH = expanded ? curListH : 0;
                int off = (expanded && listOnTop) ? listH : 0;

                SuspendLayout();
                ClientSize = new Size(w, barH + listH);

                float f9 = Sf(9f);
                // 顶部按钮统一 54×30、间隔 6，等宽等距
                int ty = 11;
                int bw = 50, bh = 30, gap = 5;
                int bx = 12;
                btnPlay.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
                btnStop.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
                btnReplay.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
                btnList.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
                btnFile.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
                btnPin.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
                btnAlpha.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;

                lblTitle.Bounds = R(bx, ty, W - 12 - bx - 68, bh, off);
                btnMin.Bounds = R(W - 68, ty, 30, bh, off);
                btnClose.Bounds = R(W - 34, ty, 30, bh, off);

                prog.Bounds = R(12, 49, W - 24, 12, off);
                lblTime.Bounds = R(12, 60, 150, 20, off);

                var volTag = Controls["volTag"] as Label;
                if (volTag != null) volTag.Bounds = R(472, 63, 36, 20, off);
                volSlider.Bounds = R(510, 58, 118, 22, off);

                lblTip.Bounds = R(12, 88, 150, 24, off);
                selVoice.Bounds = R(168, 88, 158, 24, off);
                selRate.Bounds = R(334, 88, 78, 24, off);

                // 字体
                var fBtn = Program.UiFont(f9, false);
                FlatBtn[] all = { btnPlay, btnStop, btnReplay, btnList, btnFile, btnPin, btnAlpha,
                                  btnClip, btnItemPlay, btnDel, btnClear };
                foreach (var b in all)
                {
                    // 顶部 7 个按钮窄一点，字号跟着收，保证 50px 宽也放得下两个字
                    bool isTop = b == btnPlay || b == btnStop || b == btnReplay || b == btnList
                              || b == btnFile || b == btnPin || b == btnAlpha;
                    b.Font = Program.UiFont(Sf(isTop ? 8.5f : b.BaseFontSize), false);
                    b.Radius = Math.Max(3, S(6));
                }
                btnMin.Font = Program.UiFont(Sf(10f), true);
                btnClose.Font = Program.UiFont(Sf(10f), true);
                btnMin.Radius = Math.Max(3, S(5));
                btnClose.Radius = Math.Max(3, S(5));

                lblTitle.Font = fBtn;
                lblTime.Font = fBtn;
                if (volTag != null) volTag.Font = fBtn;
                lblTip.Font = fBtn;
                selVoice.Font = fBtn;
                selRate.Font = fBtn;

                // 列表区
                if (expanded && listH > 0)
                {
                    int off2 = listOnTop ? 0 : barH;
                    box.Visible = true;
                    box.Bounds = new Rectangle(S(10), off2 + S(24), S(W - 20), listH - S(24) - S(52));
                    box.ItemHeight = Math.Max(S(34), S(52));
                    box.Font = Program.UiFont(Sf(9f), false);

                    int by = off2 + listH - S(40);
                    btnClip.Bounds = new Rectangle(S(12), by, S(110), S(30));
                    btnItemPlay.Bounds = new Rectangle(S(128), by, S(70), S(30));
                    btnDel.Bounds = new Rectangle(S(204), by, S(70), S(30));
                    btnClear.Bounds = new Rectangle(S(280), by, S(70), S(30));
                    lblCount.Bounds = new Rectangle(S(358), by + S(4), S(W - 20 - 358), S(22));

                    btnClip.Visible = btnItemPlay.Visible = btnDel.Visible = btnClear.Visible = true;
                    lblCount.Visible = true;
                    lblCount.Font = Program.UiFont(Sf(8.5f), false);
                    Refresh2();
                }
                else
                {
                    box.Visible = false;
                    lblCount.Visible = false;
                    btnClip.Visible = btnItemPlay.Visible = btnDel.Visible = btnClear.Visible = false;
                }

                ApplyRounded();
                Invalidate();
            }
            finally
            {
                ResumeLayout(true);
                layingOut = false;
            }
        }

        void ToggleList()
        {
            var wa = Screen.FromPoint(new Point(Left + 10, Top + 10)).WorkingArea;
            int wantH = S(LIST_H);

            if (!expanded)
            {
                int spaceBelow = wa.Bottom - (Top + Height);
                int spaceAbove = Top - wa.Top;
                int maxFit = wa.Height - S(BAR_H);

                curListH = Math.Min(wantH, maxFit);

                if (spaceBelow >= curListH)
                {
                    listOnTop = false;
                }
                else if (spaceAbove >= curListH)
                {
                    listOnTop = true;
                }
                else
                {
                    // 上下都不够，选空间大的一侧并把窗口挪进屏幕
                    listOnTop = spaceAbove > spaceBelow;
                    curListH = Math.Max(S(160), Math.Min(curListH, Math.Max(spaceAbove, spaceBelow)));
                }

                expanded = true;
                int keepTop = Top;
                ApplyLayout();
                if (listOnTop) Top = keepTop - curListH;
                else Top = keepTop;
            }
            else
            {
                int keepTop = Top;
                bool wasOnTop = listOnTop;
                int oldH = curListH;
                expanded = false;
                ApplyLayout();
                Top = wasOnTop ? keepTop + oldH : keepTop;
            }

            ClampToScreen();
        }

        void ClampToScreen()
        {
            var wa = Screen.FromControl(this).WorkingArea;
            int x = Left, y = Top;
            if (x + Width > wa.Right) x = wa.Right - Width;
            if (y + Height > wa.Bottom) y = wa.Bottom - Height;
            if (x < wa.Left) x = wa.Left;
            if (y < wa.Top) y = wa.Top;
            if (x != Left || y != Top) { Location = new Point(x, y); }
        }

        void OnWheel(object sender, MouseEventArgs e)
        {
            if ((ModifierKeys & Keys.Control) != Keys.Control) return;
            double ns = scale + (e.Delta > 0 ? 0.1 : -0.1);
            SetScale(ns);
        }

        void SetScale(double ns)
        {
            if (ns < 0.8) ns = 0.8;
            if (ns > 1.5) ns = 1.5;
            if (Math.Abs(ns - scale) < 0.001) return;
            scale = Math.Round(ns, 2);
            ApplyLayout();
            ClampToScreen();
            SaveConfig();
        }

        // ---------------- 拖动 / 缩放 ----------------

        bool OnHandle(int x, int y)
        {
            int barH = S(BAR_H);
            int off = (expanded && listOnTop) ? curListH : 0;
            return x > Width - S(20) && y > off + barH - S(20) && y < off + barH;
        }

        void OnFormMouseDown(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Point p = e.Location;
            if (s != this)
            {
                var c = s as Control;
                if (c != null) p = PointToClient(c.PointToScreen(e.Location));
            }

            if (OnHandle(p.X, p.Y))
            {
                resizing = true;
                resizeStart = Control.MousePosition;
                resizeStartScale = scale;
                return;
            }
            dragging = true;
            dragOffset = p;
        }

        void OnFormMouseMove(object s, MouseEventArgs e)
        {
            // 左键已经松开就不要再拖，避免状态残留把窗口带跑
            if (dragging || resizing)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    dragging = false;
                    resizing = false;
                    return;
                }
            }
            if (resizing)
            {
                Point now = Control.MousePosition;
                int d = (now.X - resizeStart.X) + (now.Y - resizeStart.Y);
                SetScale(resizeStartScale + d / 260.0);
                return;
            }
            if (!dragging) return;
            Point sp = Control.MousePosition;
            Location = new Point(sp.X - dragOffset.X, sp.Y - dragOffset.Y);
        }

        // ---------------- 圆角 ----------------

        void ApplyRounded()
        {
            try
            {
                // 注意：.NET Framework 未声明 Win10+ 兼容时 Environment.OSVersion 只报 6.2，
                // 不能靠版本号判断，直接问 DWM 支不支持圆角
                int pref = 2; // DWMWCP_ROUND
                int hr = DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
                if (hr == 0)
                {
                    if (Region != null) { Region = null; }
                    return;
                }
            }
            catch { }

            // 老系统兜底：自己裁圆角
            try
            {
                Region = new Region(Draw.Rounded(
                    new Rectangle(0, 0, Width, Height), Math.Max(6, S(12))));
            }
            catch { }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            // 空格：控制条有焦点时暂停 / 继续。不做全局热键，免得在别处打字被吃掉空格
            if (e.KeyCode == Keys.Space && !e.Control && !e.Alt && !e.Shift)
            {
                DoToggle();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x00020000;   // WS_MINIMIZEBOX
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int barH = S(BAR_H);
            int off = (expanded && listOnTop) ? curListH : 0;

            if (expanded && curListH > 0)
            {
                int off2 = listOnTop ? 0 : barH;
                using (var b = new SolidBrush(Program.C_BG2))
                    g.FillRectangle(b, 0, off2, Width, curListH);
                using (var p = new Pen(ColorTranslator.FromHtml("#33363C")))
                {
                    int y = listOnTop ? curListH : barH;
                    g.DrawLine(p, 0, y, Width, y);
                }
                // 列表标题
                using (var f = Program.UiFont(Sf(8.5f), false))
                {
                    TextRenderer.DrawText(g, "播放列表 · 双击条目播放 · 内容保存在本地", f,
                        new Rectangle(S(14), off2 + S(2), Width - S(120), S(18)),
                        Program.C_DIM,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }

            // 右下角缩放手柄
            int hx = Width - S(16);
            int hy = off + barH - S(16);
            using (var p = new Pen(ColorTranslator.FromHtml("#4A4D55"), Math.Max(1f, Sf(1.2f))))
            {
                for (int i = 1; i <= 3; i++)
                {
                    int d = S(4) * i;
                    g.DrawLine(p, hx + S(12) - d, hy + S(12), hx + S(12), hy + S(12) - d);
                }
            }
        }

        // ---------------- 托盘 ----------------

        void BuildTray()
        {
            tray = new NotifyIcon();
            try { tray.Icon = SystemIcons.Application; } catch { }
            tray.Text = "朗读控制条";
            tray.Visible = true;
            tray.DoubleClick += delegate { Restore(); };

            var menu = new ContextMenuStrip();
            menu.Renderer = new ToolStripProfessionalRenderer(new DarkMenuTable());
            menu.BackColor = Program.C_PANEL;
            menu.ForeColor = Program.C_TEXT;
            menu.ShowImageMargin = false;

            var miShow = new ToolStripMenuItem("显示控制条");
            miShow.ForeColor = Program.C_TEXT;
            miShow.Click += delegate { Restore(); };

            var miMin = new ToolStripMenuItem("最小化到任务栏");
            miMin.ForeColor = Program.C_TEXT;
            miMin.Click += delegate { Restore(); WindowState = FormWindowState.Minimized; };

            var miExit = new ToolStripMenuItem("退出");
            miExit.ForeColor = Program.C_TEXT;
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

        void HideToTray()
        {
            Hide();
            if (tray != null && !tray.Visible) tray.Visible = true;
        }

        void Restore()
        {
            if (!Visible) Show();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        // ---------------- 置顶 / 透明度 ----------------

        void TogglePin()
        {
            pinned = !pinned;
            ApplyPin();
            SaveConfig();
        }

        void ApplyPin()
        {
            TopMost = pinned;
            btnPin.FillColor = pinned ? Program.C_ACCENT : Program.C_PANEL;
            btnPin.Invalidate();
        }

        // 100% → 92% → 84% → 76% → 100% 循环，让控制条能透一点、不挡后面的内容
        void CycleAlpha()
        {
            if (opacityPct > 92) opacityPct = 92;
            else if (opacityPct > 84) opacityPct = 84;
            else if (opacityPct > 76) opacityPct = 76;
            else opacityPct = 100;
            ApplyAlpha();
            SaveConfig();
        }

        void ApplyAlpha()
        {
            if (opacityPct < 50) opacityPct = 50;
            if (opacityPct > 100) opacityPct = 100;
            Opacity = opacityPct / 100.0;
            if (btnAlpha != null)
            {
                btnAlpha.Text = opacityPct + "%";
                btnAlpha.Invalidate();
            }
        }

        // ---------------- 媒体键（耳机上的播放 / 暂停） ----------------

        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN_MSG = 0x0100;
        const int WM_SYSKEYDOWN_MSG = 0x0104;
        const int WM_KEYUP_MSG = 0x0101;
        const int WM_SYSKEYUP_MSG = 0x0105;
        const int VK_MEDIA_PLAY_PAUSE = 0xB3;

        delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
        LowLevelProc mediaProc;
        IntPtr mediaHook = IntPtr.Zero;

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        static extern IntPtr GetModuleHandle(string lpModuleName);

        void InstallMediaKeyHook()
        {
            if (mediaHook != IntPtr.Zero) return;
            mediaProc = new LowLevelProc(MediaKeyProc);
            mediaHook = SetWindowsHookEx(WH_KEYBOARD_LL, mediaProc, GetModuleHandle(null), 0);
        }

        // 只在朗读进行中（播放 / 暂停）截获耳机播放暂停键；
        // 空闲或播放结束就放行，免得把网页、音乐软件的媒体键抢过来。
        IntPtr MediaKeyProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int vk = Marshal.ReadInt32(lParam);
                if (vk == VK_MEDIA_PLAY_PAUSE)
                {
                    bool active = lastState == "playing" || lastState == "paused";
                    if (active)
                    {
                        bool down = wParam == (IntPtr)WM_KEYDOWN_MSG || wParam == (IntPtr)WM_SYSKEYDOWN_MSG;
                        bool up = wParam == (IntPtr)WM_KEYUP_MSG || wParam == (IntPtr)WM_SYSKEYUP_MSG;
                        if (down && (DateTime.Now - lastMediaKey).TotalMilliseconds > 400)
                        {
                            lastMediaKey = DateTime.Now;
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                try { Program.Http("/toggle", "POST", "{}"); }
                                catch { }
                            });
                        }
                        if (down || up) return (IntPtr)1;   // 吞掉，不再传给别的程序
                    }
                }
            }
            return CallNextHookEx(mediaHook, nCode, wParam, lParam);
        }

        // ---------------- 配置 ----------------

        void LoadConfig()
        {
            string voice = "zh-CN-YunxiNeural";
            string rate = "+0%";
            double sc = 1.0;
            bool pin = false;
            int opa = 100;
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
                        if (d.ContainsKey("volume") && d["volume"] != null)
                        {
                            try
                            {
                                int vv = Convert.ToInt32(d["volume"], CultureInfo.InvariantCulture);
                                if (vv >= 0 && vv <= 100) savedVolume = vv;
                            }
                            catch { }
                        }
                        if (d.ContainsKey("scale") && d["scale"] != null)
                        {
                            try { sc = Convert.ToDouble(d["scale"], CultureInfo.InvariantCulture); } catch { }
                        }
                        if (d.ContainsKey("pinned") && d["pinned"] != null)
                        {
                            try { pin = Convert.ToBoolean(d["pinned"]); } catch { }
                        }
                        if (d.ContainsKey("opacity") && d["opacity"] != null)
                        {
                            try
                            {
                                int o = Convert.ToInt32(d["opacity"], CultureInfo.InvariantCulture);
                                if (o >= 50 && o <= 100) opa = o;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            if (sc < 0.8) sc = 0.8;
            if (sc > 1.5) sc = 1.5;
            scale = Math.Round(sc, 2);

            int vi = Array.IndexOf(VoiceIds, voice);
            if (vi < 0) vi = 0;
            int ri = Array.IndexOf(RateValues, rate);
            if (ri < 0) ri = 3;

            loadingConfig = true;
            selVoice.SelectedIndex = vi;
            selRate.SelectedIndex = ri;
            loadingConfig = false;

            // 滑块在 LoadConfig 之前就建好了（默认 100），这里补一次，把保存的音量还原到界面上
            if (volSlider != null) volSlider.SetValueSilent(savedVolume);

            // 置顶与透明度：先把外观还原好，TopMost 等窗口显示后再应用
            pinned = pin;
            opacityPct = opa;
            Opacity = opacityPct / 100.0;
            if (btnPin != null) btnPin.FillColor = pinned ? Program.C_ACCENT : Program.C_PANEL;
            if (btnAlpha != null) btnAlpha.Text = opacityPct + "%";
        }

        void SaveConfig()
        {
            if (loadingConfig) return;
            if (selVoice == null || selRate == null) return;
            if (selVoice.SelectedIndex < 0 || selRate.SelectedIndex < 0) return;
            var d = new Dictionary<string, object>();
            d["voice"] = VoiceIds[selVoice.SelectedIndex];
            d["rate"] = RateValues[selRate.SelectedIndex];
            d["scale"] = scale;
            d["volume"] = volSlider != null ? volSlider.Value : savedVolume;
            d["pinned"] = pinned;
            d["opacity"] = opacityPct;
            try
            {
                var ser = new JavaScriptSerializer();
                File.WriteAllText(cfgPath, ser.Serialize(d), new UTF8Encoding(false));
            }
            catch { }
        }

        Point LoadPos()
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
                            return new Point(x, y);
                        }
                    }
                }
            }
            catch { }
            var wa = Screen.PrimaryScreen.WorkingArea;
            return new Point((wa.Width - S(W)) / 2, wa.Bottom - S(BAR_H) - 24);
        }

        void SavePos()
        {
            try
            {
                var p = Location;
                File.WriteAllText(posPath, "{\"x\":" + p.X + ",\"y\":" + p.Y + "}", new UTF8Encoding(false));
            }
            catch { }
        }

        void EnsureService()
        {
            if (Program.Http("/status") != null) return;
            string pyw = Path.Combine(Program.Root, "python", "pythonw.exe");
            string svc = Path.Combine(Program.BinDir, "player_service.py");
            if (!File.Exists(pyw) || !File.Exists(svc)) return;
            try
            {
                var psi = new ProcessStartInfo(pyw, "\"" + svc + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }
            for (int i = 0; i < 24; i++)
            {
                Thread.Sleep(250);
                if (Program.Http("/status") != null) return;
            }
        }

        // ---------------- 播放入口 ----------------

        void DoToggle()
        {
            if (DateTime.Now - lastPlayClick < TimeSpan.FromMilliseconds(500)) return;
            lastPlayClick = DateTime.Now;
            Program.Http("/toggle", "POST", "{}");
            Thread.Sleep(80);
            Poll();
        }

        void PickFile()
        {
            var dlg = new OpenFileDialog();
            dlg.Title = "选择要朗读的文件";
            dlg.Filter = "文本与文档|*.txt;*.md;*.markdown;*.docx;*.doc;*.log;*.csv;*.json;*.srt|所有文件|*.*";
            dlg.CheckFileExists = true;
            if (dlg.ShowDialog(this) == DialogResult.OK)
                PlayFile(dlg.FileName);
        }

        void PlayTextItem(string text, string title)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (DateTime.Now - lastPlayClick < TimeSpan.FromMilliseconds(500)) return;
            lastPlayClick = DateTime.Now;
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "tts_bar_input.txt");
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                Program.LaunchSpeak("--input \"" + tmp + "\" --title \"" + Program.Safe(title)
                                    + "\" --cache " + Program.Md5(text));
                lblTip.Text = "● 正在提交…";
                lblTip.ForeColor = Program.C_ACCENT;
            }
            catch { }
        }

        void PlayFile(string path)
        {
            if (DateTime.Now - lastPlayClick < TimeSpan.FromMilliseconds(500)) return;
            lastPlayClick = DateTime.Now;

            AddFileItem(path);
            string key = "";
            try
            {
                var fi = new FileInfo(path);
                // 文件内容或修改时间变了才重新合成
                key = Program.Md5(path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks);
            }
            catch { }
            Program.LaunchSpeak("--file \"" + path + "\"" + (key.Length > 0 ? " --cache " + key : ""));
            lblTip.Text = "● 正在读文件…";
            lblTip.ForeColor = Program.C_ACCENT;
        }

    }
}
