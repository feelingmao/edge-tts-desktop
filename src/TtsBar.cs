using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Management;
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
        // 透明色键：比底色只差一个 B 分量，调色板里别处不用它，挖洞几乎不留色边
        public static readonly Color C_KEY = ColorTranslator.FromHtml("#1C1D21");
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

    // ================= scrcpy 手机投屏 =================
    // 三种常用投法都从这里走。进程一律 CreateNoWindow + 隐藏窗口启动，绝不会闪命令行黑框；
    // 只投声音的那条连 scrcpy 自己的窗口都不建（--no-video --no-window）。
    static class Cast
    {
        public const string ModeVideo = "video";   // 只投画面，不投声音
        public const string ModeAudio = "audio";   // 只投声音，不出窗口
        public const string ModeBoth = "both";     // 音画一起投
        public const string ModeExternal = "external"; // 认领回来的（上次没停掉）

        static Process proc;
        static string cachedExe;
        static DateTime startedAt = DateTime.MinValue;
        static readonly object gate = new object();

        public static string RunningMode = "";
        public static string LastError = "";

        // 状态变化（启动 / 退出）通知界面刷新，在后台线程触发，界面里自己转到 UI 线程
        public static Action Changed;
        public static Action<string> Failed;

        public static bool Running
        {
            get
            {
                lock (gate)
                {
                    try { return proc != null && !proc.HasExited; }
                    catch { return false; }
                }
            }
        }

        public static string LogPath
        {
            get { return Path.Combine(Program.BinDir, "scrcpy.log"); }
        }

        public static string ModeLabel(string mode)
        {
            if (mode == ModeVideo) return "只投画面";
            if (mode == ModeAudio) return "只投声音";
            if (mode == ModeBoth) return "音画同投";
            if (mode == ModeExternal) return "上次的投屏";
            return "";
        }

        // 上次运行留下的 scrcpy 用这个文件认领回来
        static string PidPath
        {
            get { return Path.Combine(Program.BinDir, "scrcpy.pid"); }
        }

        static void WritePidFile(int pid, string mode)
        {
            try { File.WriteAllText(PidPath, pid + "|" + mode, new UTF8Encoding(false)); }
            catch { }
        }

        static void DeletePidFile()
        {
            try { if (File.Exists(PidPath)) File.Delete(PidPath); }
            catch { }
        }

        /// <summary>
        /// 上次退出时没停投屏，scrcpy 还在跑：把它认领回来，
        /// 这样重开软件「停止投屏」是可点的，不会出现"关不掉又开不了"的冲突。
        /// </summary>
        public static bool Restore()
        {
            lock (gate)
            {
                if (Running) return false;
                try
                {
                    if (!File.Exists(PidPath)) return false;
                    string txt = File.ReadAllText(PidPath, Encoding.UTF8).Trim();
                    string[] parts = txt.Split('|');
                    int pid;
                    if (!int.TryParse(parts[0], out pid)) { DeletePidFile(); return false; }

                    Process p;
                    try { p = Process.GetProcessById(pid); }
                    catch { DeletePidFile(); return false; }
                    if (p == null) { DeletePidFile(); return false; }
                    bool exited;
                    try { exited = p.HasExited; } catch { exited = true; }
                    if (exited) { DeletePidFile(); return false; }
                    // 记的是别的进程（PID 被系统回收重用）就当没这回事
                    if (!string.Equals(p.ProcessName, "scrcpy", StringComparison.OrdinalIgnoreCase))
                    { DeletePidFile(); return false; }

                    proc = p;
                    // pid 文件格式是 pid|模式|序列号，序列号里可能有冒号但没有 |
                    RunningMode = (parts.Length > 1 && parts[1].Length > 0) ? parts[1] : ModeExternal;
                    Serial = parts.Length > 2 ? string.Join("|", parts, 2, parts.Length - 2) : "";
                    startedAt = DateTime.MinValue;       // 认领来的不参与"秒退"判定
                    LastError = "";
                    try
                    {
                        p.EnableRaisingEvents = true;
                        p.Exited += delegate { OnExited(); };
                    }
                    catch { }
                    WriteLog("[TtsBar] 已接管上次没停掉的 scrcpy（pid=" + pid + "，" + ModeLabel(RunningMode) + "）");
                    return true;
                }
                catch { return false; }
            }
        }

        // 找 scrcpy.exe：手动指路 → 程序自带 → PATH → winget 安装目录 → 常见目录
        public static string FindExe()
        {
            if (!string.IsNullOrEmpty(cachedExe) && File.Exists(cachedExe)) return cachedExe;

            // 1) bin\scrcpy_path.txt 里写 scrcpy.exe 的完整路径，或者它所在的目录
            try
            {
                string hint = Path.Combine(Program.BinDir, "scrcpy_path.txt");
                if (File.Exists(hint))
                {
                    string p = File.ReadAllText(hint, Encoding.UTF8).Trim().Trim('"');
                    if (p.Length > 0)
                    {
                        if (Directory.Exists(p)) p = Path.Combine(p, "scrcpy.exe");
                        if (File.Exists(p)) { cachedExe = p; return p; }
                    }
                }
            }
            catch { }

            // 2) 跟着程序走
            string[] local = {
                Path.Combine(Program.BinDir, "scrcpy.exe"),
                Path.Combine(Program.Root, "scrcpy", "scrcpy.exe"),
                Path.Combine(Program.Root, "tools", "scrcpy", "scrcpy.exe")
            };
            foreach (string p in local)
                if (File.Exists(p)) { cachedExe = p; return p; }

            // 3) PATH
            foreach (string p in OnPath("scrcpy.exe")) { cachedExe = p; return p; }

            // 4) winget 安装位置（scrcpy-win64-vX.Y 这种子目录）
            try
            {
                string winget = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(winget))
                {
                    foreach (string d in Directory.GetDirectories(winget, "Genymobile.scrcpy*"))
                    {
                        string p = Path.Combine(d, "scrcpy.exe");
                        if (File.Exists(p)) { cachedExe = p; return p; }
                        foreach (string s in Directory.GetDirectories(d, "scrcpy-win*"))
                        {
                            p = Path.Combine(s, "scrcpy.exe");
                            if (File.Exists(p)) { cachedExe = p; return p; }
                        }
                    }
                }
            }
            catch { }

            string[] dirs = { @"C:\Program Files\scrcpy", @"C:\scrcpy", @"D:\Programs\scrcpy" };
            foreach (string d in dirs)
            {
                string p = Path.Combine(d, "scrcpy.exe");
                if (File.Exists(p)) { cachedExe = p; return p; }
            }
            return null;
        }

        static IEnumerable<string> OnPath(string name)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string raw in path.Split(';'))
            {
                string d = raw.Trim().Trim('"');
                if (d.Length == 0) continue;
                string p = null;
                try { p = Path.Combine(d, name); }
                catch { continue; }
                if (File.Exists(p)) yield return p;
            }
        }

        // 当前用的设备序列号：无线是 IP:端口，有线是 adb 里的 USB 序列号。
        // scrcpy 和 adb 媒体键都带着它，避免连着两台手机时打错人。
        public static string Serial = "";

        /// <summary>跑一次 adb，成功返回 null，失败返回给用户看的文案；stdout 走 out 带回去</summary>
        public static string RunAdb(string args, out string stdout)
        {
            stdout = "";
            string adb = FindAdb();
            if (adb == null) return "没有找到 adb.exe。它一般和 scrcpy.exe 放在同一个目录里。";
            try
            {
                var psi = new ProcessStartInfo(adb, args);
                psi.WorkingDirectory = Path.GetDirectoryName(adb);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;

                using (var p = Process.Start(psi))
                {
                    // 必须两个流并行读：dumpsys 的输出动辄几十 KB，先读完 stderr 再读 stdout 会互相卡死
                    string err = null;
                    string outc = null;
                    var t1 = new Thread(new ThreadStart(delegate { try { err = p.StandardError.ReadToEnd(); } catch { err = ""; } }));
                    var t2 = new Thread(new ThreadStart(delegate { try { outc = p.StandardOutput.ReadToEnd(); } catch { outc = ""; } }));
                    t1.IsBackground = true; t2.IsBackground = true;
                    t1.Start(); t2.Start();

                    if (!p.WaitForExit(12000))
                    {
                        try { p.Kill(); } catch { }
                        return "adb " + args + " 超时没返回。";
                    }
                    t1.Join(3000); t2.Join(3000);
                    stdout = outc ?? "";
                    if (p.ExitCode != 0)
                    {
                        string t = ((err ?? "") + "\n" + (stdout ?? "")).Trim();
                        if (t.Length == 0) t = "adb 执行失败（手机没连、没授权调试，或连着多台设备）。";
                        return t;
                    }
                }
                return null;
            }
            catch (Exception ex) { return "adb 调用失败：" + ex.Message; }
        }

        /// <summary>无线：adb connect IP:端口。已经连上的会直接返回 connected</summary>
        public static string AdbConnect(string serial)
        {
            string outp;
            string err = RunAdb("connect " + serial, out outp);
            string t = (outp ?? "").ToLowerInvariant();
            WriteLog("[TtsBar] adb connect " + serial + " -> " + (outp ?? "").Replace("\r", " ").Replace("\n", " ").Trim());
            if (err != null) return "连不上手机 " + serial + "：\n" + err;
            if (t.Contains("failed") || t.Contains("cannot") || t.Contains("unable"))
                return "连不上手机 " + serial + "：\n" + (outp ?? "").Trim()
                     + "\n检查手机和电脑是否同一个 Wi-Fi、无线调试是否开着、端口有没有变。";
            return null;
        }

        /// <summary>有线：从 adb devices 里挑一台 USB 设备（序列号不带冒号）</summary>
        public static string PickUsbSerial()
        {
            string outp;
            RunAdb("devices", out outp);
            string fallback = null;
            foreach (string raw in (outp ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("List of devices")) continue;
                if (line.IndexOf("\tdevice") < 0 && line.IndexOf(" device") < 0) continue;
                string[] parts = line.Split(new char[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                string serial = parts[0];
                if (serial.IndexOf(':') < 0) return serial;   // USB 优先
                if (fallback == null) fallback = serial;      // 兜底：已经连着的无线设备
            }
            return fallback;
        }

        // 三种模式的命令行。screenOff：只投画面 / 音画同投时把手机屏幕关掉（只投声音没有窗口，不加）
        public static string ArgsFor(string mode, bool screenOff = false)        {
            string a;
            if (mode == ModeAudio)
                a = "--no-video --no-window --audio-source=playback --audio-buffer=100";
            else if (mode == ModeVideo)
                a = "--no-audio --window-title=\"手机投屏·画面\"" + (screenOff ? " --turn-screen-off" : "");
            else
                a = "--audio-source=playback --audio-buffer=100 --window-title=\"手机投屏·画面+声音\"" + (screenOff ? " --turn-screen-off" : "");

            // 想加别的参数（--max-size=1024、--stay-awake、--turn-screen-off …）写到 bin\scrcpy_extra.txt
            try
            {
                string extra = Path.Combine(Program.BinDir, "scrcpy_extra.txt");
                if (File.Exists(extra))
                {
                    string t = File.ReadAllText(extra, Encoding.UTF8).Replace("\r", " ").Replace("\n", " ").Trim();
                    if (t.Length > 0) a += " " + t;
                }
            }
            catch { }
            return a;
        }

        /// <summary>启动投屏。ip 留空走有线（自动挑 USB 设备）。成功返回 null，失败返回给用户看的错误文案</summary>
        public static string Start(string mode, string ip, string port, bool screenOff = false)
        {
            string exe = FindExe();
            if (exe == null)
                return "没有找到 scrcpy.exe。\n装好后会自动识别；也可以把它的完整路径写进 bin\\scrcpy_path.txt。";

            string ipT = (ip ?? "").Trim();
            string portT = (port ?? "").Trim();
            string serial;
            string how;

            if (ipT.Length > 0)
            {
                // 无线：先 adb connect，再让 scrcpy 认这台
                if (portT.Length == 0) portT = "5555";
                serial = ipT + ":" + portT;
                if (FindAdb() == null) return "没有找到 adb.exe（它一般和 scrcpy.exe 在同一个目录里）。";
                string connErr = AdbConnect(serial);
                if (connErr != null) return connErr;
                how = "无线 " + serial;
            }
            else
            {
                // 有线：adb devices 里挑 USB，没有就退回已经连着的无线设备
                serial = PickUsbSerial();
                if (serial == null)
                    return "没有找到手机。\n插 USB 线（手机上点“允许调试”），或者在下面填上手机 IP 和端口走无线。";
                how = serial.IndexOf(':') >= 0 ? ("无线 " + serial) : ("有线 " + serial);
            }

            if (Running)
            {
                if (RunningMode == mode && Serial == serial) return null;
                Stop();
                Thread.Sleep(250);
            }

            var psi = new ProcessStartInfo(exe, "-s \"" + serial + "\" " + ArgsFor(mode, screenOff));
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;                      // 关键：不弹命令行黑框
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = true;              // 顺手收日志，出问题能查
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            lock (gate)
            {
                LastError = "";
                try
                {
                    TryDeleteLog();
                    proc = new Process();
                    proc.StartInfo = psi;
                    proc.EnableRaisingEvents = true;
                    proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { WriteLog(e.Data); };
                    proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { WriteLog(e.Data); };
                    proc.Exited += delegate { OnExited(); };
                    if (!proc.Start()) { proc = null; return "scrcpy 没能启动。"; }
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                }
                catch (Exception ex)
                {
                    proc = null;
                    return "启动失败：" + ex.Message;
                }
                startedAt = DateTime.Now;
                RunningMode = mode;
                Serial = serial;
                WritePidFile(proc.Id, mode + "|" + serial);
                return null;
            }
        }

        public static string Start(string mode)
        {
            return Start(mode, "", "");
        }

        public static void Stop()
        {
            lock (gate)
            {
                try
                {
                    if (proc != null && !proc.HasExited) proc.Kill();
                }
                catch { }
                proc = null;
                RunningMode = "";
                DeletePidFile();
            }
        }

        // 手机媒体键：85 = 播放/暂停，87 = 上一首，88 = 下一首（走 adb，不依赖投屏窗口）
        public static string MediaKey(int keyCode)
        {
            string sel = string.IsNullOrEmpty(Serial) ? "" : ("-s \"" + Serial + "\" ");
            string outp;
            string err = RunAdb(sel + "shell input keyevent " + keyCode, out outp);
            if (err != null)
            {
                WriteLog("[TtsBar] 媒体键 " + keyCode + " 失败：" + err.Replace("\r", " ").Replace("\n", " "));
                return err;
            }
            WriteLog("[TtsBar] 媒体键 keyevent " + keyCode + " 已发出（" + (Serial.Length > 0 ? Serial : "默认设备") + "）");
            return null;
        }

        // 当前屏幕的"逻辑尺寸"（跟着横竖屏旋转走）。
        // 坑：wm size 永远只报物理竖屏尺寸（1080x2400），横屏时直接拿它算中心点，
        // 点到的坐标会落在屏幕外——短视频全屏横屏页就是这样被点空的。
        public static bool CurSize(out int w, out int h)
        {
            w = 0; h = 0;
            string outp;
            string sel = string.IsNullOrEmpty(Serial) ? "" : ("-s \"" + Serial + "\" ");
            if (RunAdb(sel + "shell dumpsys window displays", out outp) == null && !string.IsNullOrEmpty(outp))
            {
                Match m = Regex.Match(outp, @"cur=(\d+)x(\d+)");
                if (m.Success)
                {
                    int.TryParse(m.Groups[1].Value, out w);
                    int.TryParse(m.Groups[2].Value, out h);
                    if (w > 0 && h > 0) return true;
                }
            }

            if (RunAdb(sel + "shell wm size", out outp) != null || string.IsNullOrEmpty(outp))
                return false;
            MatchCollection ms = Regex.Matches(outp, @"(\d+)x(\d+)");
            if (ms.Count == 0) return false;
            Match mm = ms[ms.Count - 1];       // 有 Override size 时以最后一个为准
            int.TryParse(mm.Groups[1].Value, out w);
            int.TryParse(mm.Groups[2].Value, out h);
            return w > 0 && h > 0;
        }

        // 单击屏幕正中间（投屏页「单击」按钮）
        public static string TapOnce()
        {
            string outp;
            string sel = string.IsNullOrEmpty(Serial) ? "" : ("-s \"" + Serial + "\" ");
            int w, h;
            if (!CurSize(out w, out h)) return "取不到屏幕尺寸";
            int cx = w / 2, cy = h / 2;
            string err = RunAdb(sel + "shell input tap " + cx + " " + cy, out outp);
            WriteLog("[TtsBar] 单击 " + cx + "," + cy + "（当前屏 " + w + "x" + h + "）"
                     + (err == null ? " 已发出" : " 失败：" + err.Replace("\r", " ").Replace("\n", " ")));
            return err;
        }

        // 双击屏幕正中间（投屏页「双击」按钮，手动点）。有些全屏播放页第一下只是把播放控件叫出来，
        // 第二下才真正暂停 / 继续，所以一次推两下
        public static string TapCenter()
        {
            string outp;
            string sel = string.IsNullOrEmpty(Serial) ? "" : ("-s \"" + Serial + "\" ");
            int w, h;
            if (!CurSize(out w, out h)) return "取不到屏幕尺寸";
            int cx = w / 2, cy = h / 2;
            string cmd = "shell \"input tap " + cx + " " + cy + "; sleep 0.1; input tap " + cx + " " + cy + "\"";
            string err = RunAdb(sel + cmd, out outp);
            WriteLog("[TtsBar] 双击 " + cx + "," + cy + "（当前屏 " + w + "x" + h + "）"
                     + (err == null ? " 已发出" : " 失败：" + err.Replace("\r", " ").Replace("\n", " ")));
            return err;
        }

        // 手机当前播放状态：playing / paused / none。
        // 不能只问 media_session：短视频、短剧这类 App 根本不注册媒体会话（state=null），
        // 但它在音频子系统里明明有活的 AudioTrack，所以改从 dumpsys audio 数 USAGE_MEDIA 的轨道状态。
        public static string MediaStateTag()
        {
            string outp;
            string sel = string.IsNullOrEmpty(Serial) ? "" : ("-s \"" + Serial + "\" ");
            if (RunAdb(sel + "shell dumpsys audio", out outp) != null || string.IsNullOrEmpty(outp))
                return "unknown";
            int playing = 0, paused = 0;
            foreach (string raw in outp.Split('\n'))
            {
                if (raw.IndexOf("usage=USAGE_MEDIA", StringComparison.Ordinal) < 0) continue;
                if (raw.IndexOf("state:started", StringComparison.Ordinal) >= 0) playing++;
                else if (raw.IndexOf("state:paused", StringComparison.Ordinal) >= 0) paused++;
            }
            if (playing > 0) return "playing";
            if (paused > 0) return "paused";
            return "none";
        }

        static string cachedAdb;

        public static string FindAdb()
        {
            if (!string.IsNullOrEmpty(cachedAdb) && File.Exists(cachedAdb)) return cachedAdb;

            // adb 一般就躺在 scrcpy.exe 旁边
            string exe = FindExe();
            if (exe != null)
            {
                string p = Path.Combine(Path.GetDirectoryName(exe), "adb.exe");
                if (File.Exists(p)) { cachedAdb = p; return p; }
            }
            foreach (string p in OnPath("adb.exe")) { cachedAdb = p; return p; }

            string[] dirs = { @"C:\Program Files\scrcpy", @"C:\scrcpy", @"D:\Programs\scrcpy" };
            foreach (string d in dirs)
            {
                string p = Path.Combine(d, "adb.exe");
                if (File.Exists(p)) { cachedAdb = p; return p; }
            }
            return null;
        }

        static void OnExited()
        {
            string mode;
            int code = 0;
            double alive;
            lock (gate)
            {
                mode = RunningMode;
                try { if (proc != null) code = proc.ExitCode; }
                catch { }
                alive = (DateTime.Now - startedAt).TotalSeconds;
                RunningMode = "";
            }
            DeletePidFile();

            // 刚起来就退（8 秒内、退出码非 0）基本都是先决条件没满足：没手机、没授权调试
            string msg = null;
            if (!string.IsNullOrEmpty(mode) && alive < 8 && code != 0)
            {
                LastError = TailLog(6);
                msg = LastError;
            }

            var h = Changed;
            if (h != null) { try { h(); } catch { } }
            var f = Failed;
            if (msg != null && f != null) { try { f(msg); } catch { } }
        }

        public static void WriteLog(string line)
        {
            if (line == null) return;
            try { File.AppendAllText(LogPath, line + Environment.NewLine, new UTF8Encoding(false)); }
            catch { }
        }

        static void TryDeleteLog()
        {
            try { if (File.Exists(LogPath)) File.Delete(LogPath); }
            catch { }
        }

        static string TailLog(int lines)
        {
            try
            {
                if (!File.Exists(LogPath)) return "scrcpy 启动后立即退出，没有留下输出。";
                string[] all = File.ReadAllLines(LogPath, Encoding.UTF8);
                int from = Math.Max(0, all.Length - lines);
                var sb = new StringBuilder();
                for (int i = from; i < all.Length; i++) sb.AppendLine(all[i]);
                string t = sb.ToString().Trim();
                return t.Length > 0 ? t : "scrcpy 启动后立即退出（无输出）。";
            }
            catch { return "scrcpy 启动后立即退出。"; }
        }
    }

    partial class MainForm : Form
    {
        // 基准尺寸（scale = 1.0 时的像素）
        const int W = 640;
        const int BAR_H = 132;
        const int VW = 172;        // 竖版：贴着浏览器侧边的窄条
        const int VBAR_H = 364;
        bool cueDone;
        bool mediaBusy;            // 手机媒体控制正在后台跑，期间不再接新的点击
        const int LIST_H = 280;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        FlatBtn btnPlay, btnStop, btnReplay, btnList, btnFile;
        // 投屏页（独立一页，不是弹菜单）
        Panel castBg;
        FlatBtn cVid, cAud, cBoth, cStop, cPrev, cPP, cNext, cSingle, cTap, cScreenOff, cLog;
        TextBox tbIp, tbPort;
        bool castPage;
        bool screenOff;            // 只投画面 / 音画同投时关掉手机屏幕（scrcpy --turn-screen-off）
        string castNote = "";
        FlatBtn btnPin, btnRotate;
        FlatBtn btnRead, btnCast;     // 顶部两个标签：朗读 / 投屏
        FlatBtn btnMin, btnClose;
        FlatBtn btnClip, btnItemPlay, btnDel, btnClear;
        Label lblTitle, lblTime, lblTip, lblCount;
        Label lblBg;
        Panel listBg;
        Progress2 prog;
        Slider volSlider, bgSlider;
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
        bool vertical;            // 竖版排版：贴屏幕侧边，不挡正文
        int bgAlpha = 55;         // 背景浓度 0-100：整窗分层 alpha，0 时几乎隐形
        DateTime lastPlayClick = DateTime.MinValue;

        // 当前方向下的基准尺寸
        int BaseW { get { return vertical ? VW : W; } }
        int BaseH { get { return vertical ? VBAR_H : BAR_H; } }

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
            // 背景交给 DWM 的亚克力做（只透背景，按钮照常清晰），所以窗体自己不再擦底色
            SetStyle(ControlStyles.Opaque, false);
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
                ClampToScreen();
                EnsureShadow();
                ApplyBackdrop();
                SyncShadow();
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
            // 列表区的不透明底：单独用面板画，避免窗口自己在亚克力上的绘制被裁剪
            listBg = new Panel();
            listBg.BackColor = Program.C_BG2;
            listBg.Visible = false;
            listBg.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var f = Program.UiFont(Sf(8.5f), false))
                {
                    string cap = vertical ? "播放列表 · 双击播放" : "播放列表 · 双击条目播放 · 内容保存在本地";
                    TextRenderer.DrawText(pe.Graphics, cap, f,
                        new Rectangle(S(14), S(2), listBg.Width - S(120), S(18)), Program.C_DIM,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            };
            Controls.Add(listBg);

            btnPlay = MkBtn("播放", Program.C_ACCENT, 9f);
            btnStop = MkBtn("停止", Program.C_PANEL, 9f);
            btnReplay = MkBtn("重听", Program.C_PANEL, 9f);
            btnList = MkBtn("列表", Program.C_PANEL, 9f);
            btnFile = MkBtn("文件", Program.C_PANEL, 9f);
            // 顶部两个标签页：朗读 / 投屏
            btnRead = MkBtn("朗读", Program.C_ACCENT, 9f);
            btnCast = MkBtn("投屏", Program.C_PANEL, 9f);
            btnPin = MkBtn("", Program.C_PANEL, 8.5f);
            btnPin.Glyph = 4;
            btnRotate = MkBtn("", Program.C_PANEL, 9f);
            btnRotate.Glyph = 3;

            BuildCastPage();

            btnPlay.Click += delegate { DoToggle(); };
            btnStop.Click += delegate { Program.Http("/stop", "POST", "{}"); };
            btnReplay.Click += delegate
            {
                Program.Http("/seek", "POST", "{\"pos\":0}");
                Program.Http("/resume", "POST", "{}");
            };
            btnList.Click += delegate { ToggleList(); };
            btnFile.Click += delegate { PickFile(); };
            btnCast.Click += delegate { if (!castPage) EnterCastPage(); };
            btnRead.Click += delegate { if (castPage) ExitCastPage(); };
            btnPin.Click += delegate { TogglePin(); };
            btnRotate.Click += delegate { ToggleVertical(); };

            // 最小化和关闭都用自绘图标，线宽长度一致
            btnMin = MkBtn("", Program.C_PANEL, 10f);
            btnMin.Glyph = 1;
            btnClose = MkBtn("", Program.C_PANEL, 10f);
            btnClose.Glyph = 2;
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

            // 背景透明度：只影响 DWM 那层玻璃，按钮不受牵连
            lblBg = new Label();
            lblBg.Text = "背景";
            lblBg.Font = Program.UiFont(8.5f, false);
            lblBg.ForeColor = Program.C_DIM;
            lblBg.BackColor = Color.Transparent;
            Controls.Add(lblBg);

            bgSlider = new Slider();
            bgSlider.Minimum = 0;    // 允许全透，窗口靠一圈描边还认得出
            bgSlider.Maximum = 100;
            bgSlider.Value = bgAlpha;
            bgSlider.ValueChanged += delegate
            {
                bgAlpha = bgSlider.Value;
                ApplyBackdrop();
                Invalidate(true);
                SaveConfig();
            };
            Controls.Add(bgSlider);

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

            Move += delegate { if (WindowState == FormWindowState.Normal && !expanded) SavePos(); SyncShadow(); };
            Resize += delegate { SyncShadow(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!closingToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                }
                else
                {
                    Cast.Stop();      // 真退出就把投屏一起收掉，别留个关不掉的孤儿进程
                }
            };

            BuildTray();

            var tick = new System.Windows.Forms.Timer();
            tick.Interval = 400;
            tick.Tick += delegate { Poll(); SyncShadow(); UpdateAlpha(false); if (castPage && castBg != null) castBg.Invalidate(); };
            tick.Start();

            // 投屏状态变了就刷按钮；scrcpy 起来就挂（8 秒内非零退出）就弹一句实话
            Cast.Changed = delegate
            {
                try { BeginInvoke((MethodInvoker)delegate { UpdateCastVisual(); }); }
                catch { }
            };
            Cast.Failed = delegate(string msg)
            {
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        UpdateCastVisual();
                        lblTip.Text = "✕ 投屏失败";
                        lblTip.ForeColor = Program.C_ERR;
                        MessageBox.Show(this,
                            "scrcpy 没能连上，通常是手机没连、没开 USB 调试，或者没在手机上点“允许”。\n\n" + msg,
                            "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    });
                }
                catch { }
            };

            // 上次退出时没停投屏：把还在跑的 scrcpy 认领回来，按钮和「停止投屏」才对得上
            Cast.Restore();
            UpdateCastVisual();
            UpdateTabVisual();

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
                int w = S(BaseW);
                int barH = S(BaseH);          // 朗读页 / 投屏页一样高，切标签窗口不跳

                // 列表高度跟随缩放，同时不能超出屏幕
                if (expanded)
                {
                    int maxFit = Screen.PrimaryScreen.WorkingArea.Height - barH;
                    curListH = Math.Min(S(LIST_H), Math.Max(S(150), maxFit));
                }

                int listH = expanded ? curListH : 0;
                int off = (expanded && listOnTop) ? listH : 0;

                SuspendLayout();
                ClientSize = new Size(w, barH + listH);

                if (vertical) LayoutVertical(off, w, barH);
                else LayoutHorizontal(off, w, barH);

                if (castPage) LayoutCastPage(off);

                ApplyRounded();
                Invalidate();
            }
            finally
            {
                ResumeLayout(true);
                layingOut = false;
            }
        }

        void StyleBtn(FlatBtn b, float fs)
        {
            b.Font = Program.UiFont(Sf(fs), false);
            b.Radius = Math.Max(3, S(6));
        }

        // ---------------- 横版：640 × 126 ----------------
        void LayoutHorizontal(int off, int w, int barH)
        {
            int ty = 9, bh = 30, gap = 3, bw = 48;
            // 最左边是两个标签页：朗读 / 投屏（选中那个是蓝底）
            int tx0 = 12;
            btnRead.Bounds = R(tx0, ty, 40, bh, off); tx0 += 42;
            btnCast.Bounds = R(tx0, ty, 40, bh, off); tx0 += 48;   // 标签和功能按钮之间留一点缝

            int bx = tx0;
            btnPlay.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
            btnStop.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
            btnReplay.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
            btnList.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;
            btnFile.Bounds = R(bx, ty, bw, bh, off); bx += bw + gap;

            lblTitle.Bounds = R(bx + 6, ty, W - 142 - bx - 6, bh, off);
            lblTitle.TextAlign = ContentAlignment.MiddleLeft;

            // 旋转 / 置顶 / 最小化 / 关闭：等宽 28、间距 4，右端对齐 12
            btnRotate.Bounds = R(W - 136, ty, 28, bh, off);
            btnPin.Bounds = R(W - 104, ty, 28, bh, off);
            btnMin.Bounds = R(W - 72, ty, 28, bh, off);
            btnClose.Bounds = R(W - 40, ty, 28, bh, off);

            prog.Bounds = R(12, 45, W - 172, 14, off);
            lblTime.Bounds = R(W - 156, 44, 144, 18, off);
            lblTime.TextAlign = ContentAlignment.MiddleLeft;

            lblTip.Bounds = R(12, 68, 96, 26, off);
            selVoice.Bounds = R(114, 68, 192, 26, off);
            selRate.Bounds = R(312, 68, 88, 26, off);

            // 第四行：音量 / 背景 两组等分，拉条比三组时更长，微调更细
            int seg = (W - 24) / 2;
            int tx = 12;
            var volTag = Controls["volTag"] as Label;
            if (volTag != null)
            {
                volTag.Visible = !castPage;
                volTag.Bounds = R(tx, 100, 34, 20, off);
                volTag.Font = Program.UiFont(Sf(8.5f), false);
            }
            volSlider.Bounds = R(tx + 36, 98, seg - 44, 20, off);
            tx += seg;
            lblBg.Bounds = R(tx, 100, 34, 20, off);
            bgSlider.Bounds = R(tx + 36, 98, seg - 44, 20, off);

            foreach (var b in new FlatBtn[] { btnPlay, btnStop, btnReplay, btnList, btnFile })
                StyleBtn(b, 8.5f);
            StyleBtn(btnRead, 8.5f);
            StyleBtn(btnCast, 8.5f);
            StyleBtn(btnPin, 8.5f);
            StyleBtn(btnRotate, 9f);
            StyleBtn(btnMin, 10.5f);
            StyleBtn(btnClose, 10.5f);

            lblTitle.Font = Program.UiFont(Sf(9f), false);
            lblTime.Font = Program.UiFont(Sf(9f), false);
            lblTip.Font = Program.UiFont(Sf(9f), false);
            selVoice.Font = Program.UiFont(Sf(9f), false);
            selRate.Font = Program.UiFont(Sf(9f), false);
            lblBg.Font = Program.UiFont(Sf(8.5f), false);

            LayoutList(off, barH);
        }

        // ---------------- 竖版：172 × 364，贴浏览器侧边用 ----------------
        void LayoutVertical(int off, int w, int barH)
        {
            // 顶部四个纯图标按钮：等宽 26、间距 6，整体居中（172 - 122 = 50，左右各留 25）
            btnRotate.Bounds = R(25, 8, 26, 24, off);
            btnPin.Bounds = R(57, 8, 26, 24, off);
            btnMin.Bounds = R(89, 8, 26, 24, off);
            btnClose.Bounds = R(121, 8, 26, 24, off);

            int cw = (VW - 20) / 2;
            // 第二行是两个标签页：朗读 / 投屏；下面才是朗读页的按钮
            btnRead.Bounds = R(8, 36, cw, 26, off);
            btnCast.Bounds = R(8 + cw + 4, 36, cw, 26, off);
            // 文件 / 停止 一行；重听 / 列表 一行；播放一行
            btnFile.Bounds = R(8, 68, cw, 28, off);
            btnStop.Bounds = R(8 + cw + 4, 68, cw, 28, off);
            btnReplay.Bounds = R(8, 100, cw, 28, off);
            btnList.Bounds = R(8 + cw + 4, 100, cw, 28, off);
            btnPlay.Bounds = R(8, 132, VW - 16, 28, off);

            prog.Bounds = R(8, 170, VW - 16, 14, off);
            lblTime.Bounds = R(8, 186, VW - 16, 16, off);
            lblTime.TextAlign = ContentAlignment.MiddleCenter;

            var volTag = Controls["volTag"] as Label;
            if (volTag != null)
            {
                volTag.Visible = !castPage;
                volTag.Bounds = R(8, 210, 38, 18, off);
                volTag.Font = Program.UiFont(Sf(8.5f), false);
            }
            volSlider.Bounds = R(48, 208, VW - 56, 18, off);

            lblBg.Bounds = R(8, 234, 38, 18, off);
            bgSlider.Bounds = R(48, 232, VW - 56, 18, off);

            selVoice.Bounds = R(8, 256, VW - 16, 24, off);
            selRate.Bounds = R(8, 284, VW - 16, 24, off);

            lblTip.Bounds = R(8, 312, VW - 16, 18, off);
            lblTitle.Bounds = R(8, 332, VW - 16, 22, off);
            lblTitle.TextAlign = ContentAlignment.MiddleCenter;

            foreach (var b in new FlatBtn[] { btnPlay, btnStop, btnReplay, btnList, btnFile })
                StyleBtn(b, 8.5f);
            StyleBtn(btnRead, 8.5f);
            StyleBtn(btnCast, 8.5f);
            StyleBtn(btnPin, 8.5f);
            StyleBtn(btnRotate, 9f);
            StyleBtn(btnMin, 9.5f);
            StyleBtn(btnClose, 9.5f);

            lblTitle.Font = Program.UiFont(Sf(8.5f), false);
            lblTime.Font = Program.UiFont(Sf(9f), false);
            lblTip.Font = Program.UiFont(Sf(8.5f), false);
            selVoice.Font = Program.UiFont(Sf(9f), false);
            selRate.Font = Program.UiFont(Sf(9f), false);
            lblBg.Font = Program.UiFont(Sf(8.5f), false);

            LayoutList(off, barH);
        }

        // 列表在两种方向下共用，只是竖版里底部按钮换成两行
        void LayoutList(int off, int barH)
        {
            if (expanded && curListH > 0)
            {
                int off2 = listOnTop ? 0 : barH;
                listBg.Visible = true;
                listBg.Bounds = new Rectangle(0, off2, S(BaseW), curListH);
                listBg.SendToBack();
                box.Visible = true;
                box.BringToFront();
                btnClip.BringToFront();
                btnItemPlay.BringToFront();
                btnDel.BringToFront();
                btnClear.BringToFront();
                lblCount.BringToFront();
                box.Bounds = new Rectangle(S(10), off2 + S(24), S(BaseW - 20),
                    curListH - S(24) - S(vertical ? 84 : 56));
                box.ItemHeight = Math.Max(S(34), S(52));
                box.Font = Program.UiFont(Sf(9f), false);

                // 竖版底部是两行按钮 + 一行字数统计，要留够 52，否则“共 N 条”被窗口底边切掉
                int by = off2 + curListH - S(vertical ? 58 : 40);
                if (vertical)
                {
                    int bw2 = (VW - 24) / 2;
                    btnClip.Bounds = new Rectangle(S(8), by - S(34), S(bw2), S(28));
                    btnDel.Bounds = new Rectangle(S(8 + bw2 + 4), by - S(34), S(bw2), S(28));
                    btnItemPlay.Bounds = new Rectangle(S(8), by, S(bw2), S(28));
                    btnClear.Bounds = new Rectangle(S(8 + bw2 + 4), by, S(bw2), S(28));
                    lblCount.Bounds = new Rectangle(S(8), by + S(28), S(VW - 16), S(16));
                }
                else
                {
                    btnClip.Bounds = new Rectangle(S(12), by, S(110), S(30));
                    btnItemPlay.Bounds = new Rectangle(S(128), by, S(70), S(30));
                    btnDel.Bounds = new Rectangle(S(204), by, S(70), S(30));
                    btnClear.Bounds = new Rectangle(S(280), by, S(70), S(30));
                    lblCount.Bounds = new Rectangle(S(358), by + S(4), S(W - 20 - 358), S(22));
                }

                btnClip.Visible = btnItemPlay.Visible = btnDel.Visible = btnClear.Visible = true;
                lblCount.Visible = true;
                lblCount.Font = Program.UiFont(Sf(8.5f), false);
                foreach (var b in new FlatBtn[] { btnClip, btnItemPlay, btnDel, btnClear })
                {
                    b.BackFill = Program.C_BG2;   // 列表区底色，圆角外不留透明缝
                    StyleBtn(b, 8.5f);
                }
                Refresh2();
            }
            else
            {
                box.Visible = false;
                listBg.Visible = false;
                lblCount.Visible = false;
                btnClip.Visible = btnItemPlay.Visible = btnDel.Visible = btnClear.Visible = false;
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
                int maxFit = wa.Height - S(BaseH);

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
            int barH = S(BaseH);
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
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED，整窗 alpha 靠它才有效
                return cp;
            }
        }

        // 窗体自己是分层的（整窗 alpha），这里把客户区擦干净即可，否则控件移位会留残影
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int barH = S(BaseH);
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
                // 列表标题（竖版空间窄，换成短句）
                using (var f = Program.UiFont(Sf(8.5f), false))
                {
                    string cap = vertical ? "播放列表 · 双击播放" : "播放列表 · 双击条目播放 · 内容保存在本地";
                    TextRenderer.DrawText(g, cap, f,
                        new Rectangle(S(14), off2 + S(2), Width - S(120), S(18)),
                        Program.C_DIM,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }

            // 背景很透时画一圈细边，否则窗口边界找不着
            using (var p = new Pen(ColorTranslator.FromHtml("#43464D"), Math.Max(1f, Sf(1f))))
            using (var rp = Draw.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), S(12)))
                g.DrawPath(p, rp);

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

            var miVert = new ToolStripMenuItem("横版 / 竖版 切换");
            miVert.ForeColor = Program.C_TEXT;
            miVert.Click += delegate { ToggleVertical(); };

            var miCast = new ToolStripMenuItem("手机投屏（scrcpy）");
            miCast.ForeColor = Program.C_TEXT;
            miCast.DropDownItems.Add(CastItem("只投画面（不投声音）", Cast.ModeVideo));
            miCast.DropDownItems.Add(CastItem("只投声音（不显示窗口）", Cast.ModeAudio));
            miCast.DropDownItems.Add(CastItem("音画一起投", Cast.ModeBoth));
            miCast.DropDownItems.Add(new ToolStripSeparator());
            miCast.DropDownItems.Add(MediaItem("播放 / 暂停（手机）", 85));
            miCast.DropDownItems.Add(MediaItem("上一首（手机）", 87));
            miCast.DropDownItems.Add(MediaItem("下一首（手机）", 88));
            miCast.DropDownItems.Add(new ToolStripSeparator());
            var miCastStopTray = new ToolStripMenuItem("停止投屏");
            miCastStopTray.ForeColor = Program.C_TEXT;
            miCastStopTray.Click += delegate { StopCast(true); };
            miCast.DropDownItems.Add(miCastStopTray);

            var miExit = new ToolStripMenuItem("退出");
            miExit.ForeColor = Program.C_TEXT;
            miExit.Click += delegate
            {
                closingToTray = true;
                if (expanded) ToggleList();
                SavePos();
                SaveConfig();
                Cast.Stop();
                ShutdownBackend();
                if (tray != null) { tray.Visible = false; tray.Dispose(); }
                Application.Exit();
            };

            menu.Items.Add(miShow);
            menu.Items.Add(miMin);
            menu.Items.Add(miVert);
            menu.Items.Add(miCast);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            tray.ContextMenuStrip = menu;
        }

        void HideToTray()
        {
            if (expanded) ToggleList();   // 先收起，位置才是“正常尺寸”的那个
            SavePos();
            Hide();
            if (tray != null && !tray.Visible) tray.Visible = true;
        }

        void Restore()
        {
            if (!Visible) Show();
            EnsureShadow();
            SyncShadow();
            UpdateAlpha(true);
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
            SyncShadow();
        }

        // ---------------- 背景（DWM 亚克力）/ 按钮透明度 ----------------

        [StructLayout(LayoutKind.Sequential)]
        struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public int GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WinCompositionAttr
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [DllImport("user32.dll")]
        static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WinCompositionAttr data);

        const int WCA_ACCENT_POLICY = 19;

        [DllImport("user32.dll")]
        static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT32 { public int X, Y; }

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(POINT32 p);

        [DllImport("user32.dll")]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        // 背景浓度：整窗 alpha。悬停时回到不透明方便操作，移开就按设定的浓度淡下去。
        // 普通窗口画的半透明像素透不到桌面，只有分层窗口（LWA_ALPHA）能真正做到。
        void ApplyBackdrop()
        {
            UpdateAlpha(true);
        }

        void EnsureShadow() { }

        void SyncShadow() { }

        int AlphaFromPct(int pct)
        {
            if (pct <= 0) return 22;                 // 约 9%，几乎看不见，但鼠标扫过还能扫到
            int a = (int)Math.Round(pct * 255.0 / 100.0);
            return a > 255 ? 255 : a;
        }

        int lastAlpha = -1;

        void UpdateAlpha(bool force)
        {
            if (!IsHandleCreated) return;
            // 用 WindowFromPoint 判光标在不在自己身上：子控件、遮挡、屏幕边缘都能照顾到
            var pt = new POINT32();
            pt.X = Cursor.Position.X;
            pt.Y = Cursor.Position.Y;
            bool inside = Visible && WindowFromPoint(pt) != IntPtr.Zero
                          && GetAncestor(WindowFromPoint(pt), 2 /*GA_ROOT*/) == Handle;
            bool tuning = bgSlider != null && bgSlider.Dragging;   // 拖浓度时按目标值显示，不然看不到效果
            int a = (inside && !tuning) ? 255 : AlphaFromPct(bgAlpha);
            if (!force && a == lastAlpha) return;
            lastAlpha = a;
            SetLayeredWindowAttributes(Handle, 0, (byte)a, 0x2);   // LWA_ALPHA
        }

        // 横版 ↔ 竖版。以窗体边框左上角为原点就地翻转，窗口不跳位
        void ToggleVertical()
        {
            if (expanded) ToggleList();     // 先按正常逻辑收起列表，位置已经修正过

            // 以窗口中心为支点翻转：先记住中心点，换完方向再把中心放回原处
            Rectangle before = Bounds;
            int cx = before.Left + before.Width / 2;
            int cy = before.Top + before.Height / 2;

            vertical = !vertical;
            ApplyLayout();

            Location = new Point(cx - Width / 2, cy - Height / 2);

            ApplyBackdrop();
            ClampToScreen();                // 新尺寸顶出屏幕时才贴边收一下
            SavePos();
            SaveConfig();
            Invalidate();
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

        // 截获耳机上的播放 / 暂停键（和朗读那边同一套钩子）：
        //   1) 朗读进行中（播放 / 暂停）→ 控制朗读（老逻辑不变）
        //   2) 否则只要正在投屏 → 转给手机，发 keyevent 85（只投画面 / 只投声音 / 音画同投都算）
        //   两边都没干活就放行，免得把网页、音乐软件的媒体键抢过来。
        IntPtr MediaKeyProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int vk = Marshal.ReadInt32(lParam);
                if (vk == VK_MEDIA_PLAY_PAUSE)
                {
                    bool ttsActive = lastState == "playing" || lastState == "paused";
                    bool castActive = !ttsActive && Cast.Running;
                    if (ttsActive || castActive)
                    {
                        bool down = wParam == (IntPtr)WM_KEYDOWN_MSG || wParam == (IntPtr)WM_SYSKEYDOWN_MSG;
                        bool up = wParam == (IntPtr)WM_KEYUP_MSG || wParam == (IntPtr)WM_SYSKEYUP_MSG;
                        if (down && (DateTime.Now - lastMediaKey).TotalMilliseconds > 400)
                        {
                            lastMediaKey = DateTime.Now;
                            if (ttsActive)
                            {
                                ThreadPool.QueueUserWorkItem(delegate
                                {
                                    try { Program.Http("/toggle", "POST", "{}"); }
                                    catch { }
                                });
                            }
                            else
                            {
                                // 低层钩子回调就在 UI 线程上跑，SendMediaKey 自己会把 adb 扔后台，这里不会卡
                                Cast.WriteLog("[TtsBar] 耳机键 → 手机播放/暂停");
                                SendMediaKey(85, "播放/暂停（耳机）", true);
                            }
                        }
                        if (down || up) return (IntPtr)1;   // 吞掉，不再传给别的程序
                    }
                }
            }
            return CallNextHookEx(mediaHook, nCode, wParam, lParam);
        }

        // ---------------- 手机投屏（scrcpy） ----------------

        // 投屏页：单独一页，全是实体按钮，不再塞进右键菜单
        void BuildCastPage()
        {
            castBg = new Panel();
            castBg.BackColor = Program.C_BG2;
            castBg.Visible = false;
            castBg.Paint += CastPagePaint;
            Controls.Add(castBg);

            // 无线投屏要填的两栏：IP 和端口（留空 = 走 USB 有线）
            tbIp = new TextBox();
            tbIp.BorderStyle = BorderStyle.FixedSingle;
            tbIp.BackColor = Program.C_PANEL;
            tbIp.ForeColor = Program.C_TEXT;
            tbIp.Font = Program.UiFont(9f, false);
            tbIp.MaxLength = 64;
            tbIp.TextChanged += delegate { SaveConfig(); };     // 敲完就记，不用等按“投”
            tbIp.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; StartCast(Cast.ModeAudio); }
            };
            castBg.Controls.Add(tbIp);

            tbPort = new TextBox();
            tbPort.BorderStyle = BorderStyle.FixedSingle;
            tbPort.BackColor = Program.C_PANEL;
            tbPort.ForeColor = Program.C_TEXT;
            tbPort.Font = Program.UiFont(9f, false);
            tbPort.MaxLength = 5;
            tbPort.TextChanged += delegate { SaveConfig(); };
            tbPort.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; StartCast(Cast.ModeAudio); }
            };
            castBg.Controls.Add(tbPort);

            cVid = MkIn(castBg, "只投画面");
            cAud = MkIn(castBg, "只投声音");
            cBoth = MkIn(castBg, "音画同投");
            cStop = MkIn(castBg, "停止投屏");
            cPrev = MkIn(castBg, "上一首");
            cPP = MkIn(castBg, "播放 / 暂停");
            cNext = MkIn(castBg, "下一首");
            cSingle = MkIn(castBg, "单击");
            cTap = MkIn(castBg, "双击");
            cScreenOff = MkIn(castBg, "手机熄屏：关");
            cLog = MkIn(castBg, "日志");

            cVid.Click += delegate { StartCast(Cast.ModeVideo); };
            cAud.Click += delegate { StartCast(Cast.ModeAudio); };
            cBoth.Click += delegate { StartCast(Cast.ModeBoth); };
            cStop.Click += delegate { StopCast(false); };
            cPrev.Click += delegate { SendMediaKey(87, "上一首"); };
            cPP.Click += delegate { SendMediaKey(85, "播放/暂停"); };
            cNext.Click += delegate { SendMediaKey(88, "下一首"); };
            cSingle.Click += delegate { SendTap(false); };
            cTap.Click += delegate { SendTap(true); };
            cScreenOff.Click += delegate { ToggleScreenOff(); };
            cLog.Click += delegate { OpenCastLog(); };
        }

        FlatBtn MkIn(Control parent, string text)
        {
            var b = new FlatBtn();
            b.Text = text;
            b.Font = Program.UiFont(9f, false);
            b.FillColor = Program.C_PANEL;
            b.TextColor = Program.C_TEXT;
            b.Radius = 6;
            b.BaseFontSize = 8.5f;
            parent.Controls.Add(b);
            return b;
        }

        void CastPagePaint(object s, PaintEventArgs pe)
        {
            string state = Cast.Running
                ? ("● 正在投屏：" + Cast.ModeLabel(Cast.RunningMode))
                : "○ 未投屏";
            Color colState = Cast.Running ? Program.C_GREEN : Program.C_DIM;
            Color colNote = castNote.StartsWith("✕") ? Program.C_ERR
                          : (castNote.StartsWith("●") ? Program.C_ACCENT : Program.C_DIM);

            using (var f = Program.UiFont(Sf(8f), false))
            {
                if (vertical)
                {
                    // 窄条一行塞不下「状态 + 提示」，分两行画：上面一行是投屏状态，下面一行是最近一次操作的结果
                    var r1 = new Rectangle(S(10), castBg.Height - S(46), castBg.Width - S(20), S(18));
                    TextRenderer.DrawText(pe.Graphics, state, f, r1, colState,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                    if (castNote.Length > 0)
                    {
                        var r2 = new Rectangle(S(10), castBg.Height - S(26), castBg.Width - S(20), S(18));
                        TextRenderer.DrawText(pe.Graphics, castNote, f, r2, colNote,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                            | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                    }
                }
                else
                {
                    string full = state + (castNote.Length > 0 ? "   ·   " + castNote : "");
                    Color col = castNote.StartsWith("✕") ? Program.C_ERR : colState;
                    var rect = new Rectangle(S(10), castBg.Height - S(20), castBg.Width - S(20), S(18));
                    TextRenderer.DrawText(pe.Graphics, full, f, rect, col,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                }
            }
        }

        void EnterCastPage()
        {
            if (expanded) ToggleList();
            var c = new Point(Left + Width / 2, Top + Height / 2);
            castPage = true;
            castNote = "";
            ApplyCastVisibility();
            ApplyLayout();
            UpdateTabVisual();
            // 切页时窗口会长高一点，同样按中心对齐，别让窗口往上蹿
            Location = new Point(c.X - Width / 2, c.Y - Height / 2);
            ClampToScreen();
        }

        void ExitCastPage()
        {
            var c = new Point(Left + Width / 2, Top + Height / 2);
            castPage = false;
            ApplyCastVisibility();
            ApplyLayout();
            UpdateTabVisual();
            Location = new Point(c.X - Width / 2, c.Y - Height / 2);
            ClampToScreen();
        }

        // 两个标签的选中态：选中的蓝底，另一个灰底
        void UpdateTabVisual()
        {
            if (btnRead == null || btnCast == null) return;
            btnRead.FillColor = castPage ? Program.C_PANEL : Program.C_ACCENT;
            btnCast.FillColor = castPage ? Program.C_ACCENT : Program.C_PANEL;
            btnRead.Invalidate();
            btnCast.Invalidate();
        }

        void ApplyCastVisibility()
        {
            foreach (Control c in Controls)
            {
                // 标签和右上角四个图标始终在，其余控件跟着标签走
                if (c == castBg || c == btnRead || c == btnCast
                    || c == btnRotate || c == btnPin || c == btnMin || c == btnClose) continue;
                c.Visible = !castPage;
            }
            if (castBg != null)
            {
                castBg.Visible = castPage;
                if (castPage) castBg.BringToFront();
            }
            if (btnRead != null) btnRead.BringToFront();
            if (btnCast != null) btnCast.BringToFront();
            if (castPage) UpdateCastVisual();
        }

        // 投屏页的按钮排布：横版两排 + 底下一行状态；竖版一路竖着排
        void LayoutCastPage(int off)
        {
            if (castBg == null) return;
            // 竖版从上往下：图标行(8) → 标签行(36) → 投屏面板(68)；横版标签和图标同在第一行，面板从 39 起
            int top = vertical ? 68 : 39;
            castBg.Bounds = new Rectangle(0, S(top) + off, S(BaseW), S(BaseH - top));

            if (vertical)
            {
                // 面板基准高 296（364-68）：IP/端口 → 4 种投法 → 上一首/下一首 → 播放/暂停 → 单击/双击 → 手机熄屏 → 日志，
                // 底下留两行文字（投屏状态 / 最近一次操作结果），日志到 246，状态行从 250 起，不打架
                tbIp.Bounds = R(8, 4, 100, 24, 0);
                tbPort.Bounds = R(112, 4, 52, 24, 0);
                tbIp.Font = Program.UiFont(Sf(9f), false);
                tbPort.Font = Program.UiFont(Sf(9f), false);

                cVid.Bounds = R(8, 30, VW - 16, 22, 0);
                cAud.Bounds = R(8, 54, VW - 16, 22, 0);
                cBoth.Bounds = R(8, 78, VW - 16, 22, 0);
                cStop.Bounds = R(8, 102, VW - 16, 22, 0);

                int cwm = (VW - 20) / 2;
                cPrev.Bounds = R(8, 126, cwm, 22, 0);
                cNext.Bounds = R(8 + cwm + 4, 126, cwm, 22, 0);

                cPP.Bounds = R(8, 150, VW - 16, 24, 0);

                cSingle.Bounds = R(8, 176, cwm, 22, 0);
                cTap.Bounds = R(8 + cwm + 4, 176, cwm, 22, 0);

                cScreenOff.Bounds = R(8, 200, VW - 16, 22, 0);
                cLog.Bounds = R(8, 224, VW - 16, 22, 0);
            }
            else
            {
                // 横版面板基准高 93（132-39）：
                // 第一行 = IP / 端口 + 四种投法；第二行 = 上一首 / 播放·暂停 / 下一首 / 单击 / 双击 / 手机熄屏 / 日志；底部一行状态文字
                tbIp.Bounds = R(8, 3, 140, 24, 0);
                tbPort.Bounds = R(152, 3, 54, 24, 0);
                tbIp.Font = Program.UiFont(Sf(9f), false);
                tbPort.Font = Program.UiFont(Sf(9f), false);

                int bw = (W - 214 - 8 - 3 * 4) / 4;
                int x = 214, y = 3;
                cVid.Bounds = R(x, y, bw, 26, 0); x += bw + 4;
                cAud.Bounds = R(x, y, bw, 26, 0); x += bw + 4;
                cBoth.Bounds = R(x, y, bw, 26, 0); x += bw + 4;
                cStop.Bounds = R(x, y, bw, 26, 0);

                int bw2 = (W - 16 - 6 * 4) / 7;
                x = 8; y = 32;
                cPrev.Bounds = R(x, y, bw2, 26, 0); x += bw2 + 4;
                cPP.Bounds = R(x, y, bw2, 26, 0); x += bw2 + 4;
                cNext.Bounds = R(x, y, bw2, 26, 0); x += bw2 + 4;
                cSingle.Bounds = R(x, y, bw2, 26, 0); x += bw2 + 4;
                cTap.Bounds = R(x, y, bw2, 26, 0); x += bw2 + 4;
                cScreenOff.Bounds = R(x, y, bw2, 26, 0); x += bw2 + 4;
                cLog.Bounds = R(x, y, bw2, 26, 0);
            }

            foreach (var b in new FlatBtn[] { cVid, cAud, cBoth, cStop, cPrev, cPP, cNext, cSingle, cTap, cScreenOff, cLog })
                StyleBtn(b, 8.5f);

            if (!cueDone)
            {
                cueDone = true;
                SetCue(tbIp, "手机 IP（留空=USB 有线）");
                SetCue(tbPort, "端口");
            }
        }

        const int EM_SETCUEBANNER = 0x1501;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMsgStr(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        void SetCue(TextBox tb, string text)
        {
            try { SendMsgStr(tb.Handle, EM_SETCUEBANNER, (IntPtr)1, text); }
            catch { }
        }

        ToolStripMenuItem MediaItem(string text, int keyCode)
        {
            var it = new ToolStripMenuItem(text);
            it.ForeColor = Program.C_TEXT;
            it.Click += delegate { SendMediaKey(keyCode, text); };
            return it;
        }

        // 点了就返回，真活扔后台：一趟 adb 200ms 上下，按键后还要等手机反应，
        // 同步跑会把窗口冻住（之前点「播放 / 暂停」就卡死是这个原因）
        void SendMediaKey(int keyCode, string what)
        {
            SendMediaKey(keyCode, what, false);
        }

        // waitIfBusy：耳机键这种等不了的情况，上一条还在跑就排队等它完再发，别把这次按键吞掉
        void SendMediaKey(int keyCode, string what, bool waitIfBusy)
        {
            if (mediaBusy)
            {
                if (!waitIfBusy) return;
                int kc0 = keyCode; string w0 = what;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    for (int i = 0; i < 60 && mediaBusy; i++) Thread.Sleep(100);
                    if (mediaBusy || IsDisposed) return;
                    try { BeginInvoke((MethodInvoker)delegate { SendMediaKey(kc0, w0, false); }); }
                    catch { }
                });
                return;
            }
            mediaBusy = true;
            castNote = "… 发送中：" + what;
            if (castBg != null) castBg.Invalidate();

            string w2 = what;
            int kc = keyCode;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string note;
                string errBox = null;
                try { note = DoSendMediaKey(kc, w2, out errBox); }
                catch (Exception ex) { note = "✕ 执行出错：" + OneLine(ex.Message); }
                if (IsDisposed) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        mediaBusy = false;
                        castNote = note;
                        if (castBg != null) castBg.Invalidate();
                        if (errBox != null && !castPage)
                            MessageBox.Show(this, errBox, "手机媒体控制", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    });
                }
                catch { }
            });
        }

        static string OneLine(string s)
        {
            string t = s ?? "";
            return t.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        string DoSendMediaKey(int keyCode, string what, out string errBox)
        {
            errBox = null;

            // 上一首 / 下一首：只发媒体键（87 / 88），不做任何滑屏适配
            if (keyCode == 87 || keyCode == 88)
            {
                string e0 = Cast.MediaKey(keyCode);
                if (e0 != null) { errBox = e0; return "✕ " + what + " 没成功：" + OneLine(e0); }
                return "● 已发送：" + what;
            }

            // 播放 / 暂停：按之前问一次状态，按完再问一次；变了就是真生效，没变只提示，不再自动点屏
            string before = Cast.MediaStateTag();
            string err = Cast.MediaKey(keyCode);
            if (err != null) { errBox = err; return "✕ " + what + " 没成功：" + OneLine(err); }

            Thread.Sleep(600);
            string after = Cast.MediaStateTag();
            Cast.WriteLog("[TtsBar] 媒体键 " + keyCode + " 前=" + before + " 后=" + after);
            if (before != after)
                return "● 已发送 · " + MediaStateText(after);

            return "● 已发送 · 状态没变（可点「双击」）";
        }

        // 「单击」/「双击」按钮：对屏幕正中间点一下或连点两下（媒体键不管用的 App 用这个）
        void SendTap(bool dbl)
        {
            if (mediaBusy) return;
            mediaBusy = true;
            castNote = (dbl ? "… 双击：发送中" : "… 单击：发送中");
            if (castBg != null) castBg.Invalidate();

            bool d2 = dbl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string note;
                try { note = DoTap(d2); }
                catch (Exception ex) { note = "✕ 执行出错：" + OneLine(ex.Message); }
                if (IsDisposed) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        mediaBusy = false;
                        castNote = note;
                        if (castBg != null) castBg.Invalidate();
                    });
                }
                catch { }
            });
        }

        string DoTap(bool dbl)
        {
            string what = dbl ? "双击" : "单击";
            string before = Cast.MediaStateTag();
            string err = dbl ? Cast.TapCenter() : Cast.TapOnce();
            if (err != null) return "✕ " + what + "失败：" + OneLine(err);
            Thread.Sleep(dbl ? 550 : 450);
            string after = Cast.MediaStateTag();
            Cast.WriteLog("[TtsBar] " + what + "后 状态=" + before + " -> " + after);
            if (after != before) return "● 已" + what + "点屏 · " + MediaStateText(after);
            return "● 已" + what + "点屏 · 状态没变（" + MediaStateText(after) + "）";
        }

        static string MediaStateText(string st)
        {
            if (st == "playing") return "播放中";
            if (st == "paused") return "已暂停";
            if (st == "stopped") return "已停止";
            if (st == "buffering") return "缓冲中";
            if (st == "none") return "查不到会话";
            return st;
        }

        ToolStripMenuItem CastItem(string text, string mode)
        {
            var it = new ToolStripMenuItem(text);
            it.ForeColor = Program.C_TEXT;
            it.Click += delegate { StartCast(mode); };
            return it;
        }

        void StartCast(string mode)
        {
            string ip = tbIp != null ? tbIp.Text.Trim() : "";
            string port = tbPort != null ? tbPort.Text.Trim() : "";
            bool off = screenOff && mode != Cast.ModeAudio;      // 熄屏选项只对带画面的两种投法有效
            string err = Cast.Start(mode, ip, port, off);
            SaveConfig();                     // 填过的 IP / 端口记下来，下次不用再敲
            if (err != null)
            {
                castNote = "✕ 启动失败：" + err.Replace("\r", " ").Replace("\n", " ");
                UpdateCastVisual();
                lblTip.Text = "✕ 投屏启动失败";
                lblTip.ForeColor = Program.C_ERR;
                if (!castPage)
                    MessageBox.Show(this, err, "手机投屏", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string via = Cast.Serial.IndexOf(':') >= 0 ? "无线 " : "有线 ";
            castNote = "● 已启动：" + Cast.ModeLabel(mode) + "（" + via + Cast.Serial + "）" + (off ? " · 手机熄屏" : "");
            lblTip.Text = "● 投屏：" + Cast.ModeLabel(mode);
            lblTip.ForeColor = Program.C_ACCENT;
            UpdateCastVisual();
        }

        // 「手机熄屏」开关：只投画面 / 音画同投时给 scrcpy 加 --turn-screen-off（画面照投，手机屏幕不亮）
        void ToggleScreenOff()
        {
            screenOff = !screenOff;
            SaveConfig();
            UpdateScreenOffVisual();
            if (Cast.Running && (Cast.RunningMode == Cast.ModeVideo || Cast.RunningMode == Cast.ModeBoth))
            {
                // 正在投画面：用新参数重启一次，马上生效
                string mode = Cast.RunningMode;
                Cast.Stop();
                Thread.Sleep(200);
                StartCast(mode);
            }
            else
            {
                castNote = "● 手机熄屏：" + (screenOff ? "开" : "关") + "（只投画面 / 音画同投时生效）";
                if (castBg != null) castBg.Invalidate();
            }
        }

        void UpdateScreenOffVisual()
        {
            if (cScreenOff == null) return;
            cScreenOff.Text = "手机熄屏：" + (screenOff ? "开" : "关");
            cScreenOff.FillColor = screenOff ? Program.C_ACCENT : Program.C_PANEL;
            cScreenOff.Invalidate();
        }

        void StopCast(bool quiet)
        {
            bool was = Cast.Running;
            Cast.Stop();
            if (was) castNote = "○ 已停止投屏";
            UpdateCastVisual();
            if (quiet)
            {
                lblTip.Text = "○ 已停止投屏";
                lblTip.ForeColor = Program.C_DIM;
            }
        }

        void UpdateCastVisual()
        {
            if (castBg != null)
            {
                bool run = Cast.Running;
                // 正在投的那种模式亮起来，一眼看出现在投的是哪路
                cVid.FillColor = (run && Cast.RunningMode == Cast.ModeVideo) ? Program.C_ACCENT : Program.C_PANEL;
                cAud.FillColor = (run && Cast.RunningMode == Cast.ModeAudio) ? Program.C_ACCENT : Program.C_PANEL;
                cBoth.FillColor = (run && Cast.RunningMode == Cast.ModeBoth) ? Program.C_ACCENT : Program.C_PANEL;
                cStop.FillColor = run ? Program.C_ERR : Program.C_PANEL;
                foreach (var b in new FlatBtn[] { cVid, cAud, cBoth, cStop }) b.Invalidate();
                castBg.Invalidate();
            }
            UpdateScreenOffVisual();
        }

        void OpenCastLog()
        {
            try
            {
                if (!File.Exists(Cast.LogPath))
                {
                    MessageBox.Show(this, "还没有投屏日志，先投一次再看。", "手机投屏",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Process.Start("notepad.exe", "\"" + Cast.LogPath + "\"");
            }
            catch { }
        }

        // ---------------- 配置 ----------------

        void LoadConfig()
        {
            string voice = "zh-CN-YunxiNeural";
            string rate = "+0%";
            double sc = 1.0;
            bool pin = false;
            int bgA = 55;
            bool vert = false;
            string castIpCfg = "";
            string castPortCfg = "";
            bool screenOffCfg = false;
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
                        if (d.ContainsKey("bgAlpha") && d["bgAlpha"] != null)
                        {
                            try
                            {
                                int o = Convert.ToInt32(d["bgAlpha"], CultureInfo.InvariantCulture);
                                if (o >= 0 && o <= 100) bgA = o;
                            }
                            catch { }
                        }
                        else if (d.ContainsKey("opacity") && d["opacity"] != null)
                        {
                            // 老配置只有一个整体透明度，迁移成背景浓度
                            try
                            {
                                int o = Convert.ToInt32(d["opacity"], CultureInfo.InvariantCulture);
                                if (o >= 0 && o <= 100) bgA = Math.Min(90, o);
                            }
                            catch { }
                        }
                        if (d.ContainsKey("vertical") && d["vertical"] != null)
                        {
                            try { vert = Convert.ToBoolean(d["vertical"]); } catch { }
                        }
                        if (d.ContainsKey("castIp") && d["castIp"] != null)
                            castIpCfg = Convert.ToString(d["castIp"]);
                        if (d.ContainsKey("castPort") && d["castPort"] != null)
                            castPortCfg = Convert.ToString(d["castPort"]);
                        if (d.ContainsKey("castScreenOff") && d["castScreenOff"] != null)
                        {
                            try { screenOffCfg = Convert.ToBoolean(d["castScreenOff"]); } catch { }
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

            // 置顶与方向：先把外观还原好，TopMost 等窗口显示后再应用
            pinned = pin;
            vertical = vert;
            bgAlpha = Math.Max(0, Math.Min(100, bgA));
            if (btnPin != null) btnPin.FillColor = pinned ? Program.C_ACCENT : Program.C_PANEL;
            if (bgSlider != null) bgSlider.SetValueSilent(bgAlpha);

            // 投屏页的两个输入框：IP / 端口（留空就走 USB 有线），以及手机熄屏选项
            screenOff = screenOffCfg;
            UpdateScreenOffVisual();
            loadingConfig = true;          // 回填时别触发 TextChanged 又写一遍配置
            try
            {
                if (tbIp != null) tbIp.Text = castIpCfg;
                if (tbPort != null) tbPort.Text = castPortCfg;
            }
            finally { loadingConfig = false; }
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
            d["vertical"] = vertical;
            d["bgAlpha"] = bgAlpha;
            d["castIp"] = tbIp != null ? tbIp.Text.Trim() : "";
            d["castPort"] = tbPort != null ? tbPort.Text.Trim() : "";
            d["castScreenOff"] = screenOff;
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
            if (vertical) return new Point(wa.Right - S(VW) - 6, wa.Top + 80);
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

        // 退出程序时把后端一起收掉：先让播放器停下，再按命令行里的安装目录清掉本工具的
        // python 进程（服务和合成进程都算），免得关掉控制条之后声音还在后台响
        void ShutdownBackend()
        {
            try { Program.Http("/stop", "POST", "{}"); } catch { }
            try
            {
                var q = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='python.exe' OR Name='pythonw.exe'");
                foreach (ManagementBaseObject mo in q.Get())
                {
                    string cmd = Convert.ToString(mo["CommandLine"]);
                    if (string.IsNullOrEmpty(cmd)) continue;
                    if (cmd.IndexOf(Program.Root, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    try
                    {
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        Process.GetProcessById(pid).Kill();
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ---------------- 播放入口 ----------------

        void DoToggle()
        {
            if (DateTime.Now - lastPlayClick < TimeSpan.FromMilliseconds(500)) return;
            lastPlayClick = DateTime.Now;
            Program.Http("/toggle", "POST", "{}");
            Thread.Sleep(80);
            Poll();
            // 一开始播放就把列表收起来，免得占着地方挡内容
            if (expanded && lastState == "playing") ToggleList();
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
            if (expanded) ToggleList();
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
            if (expanded) ToggleList();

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
