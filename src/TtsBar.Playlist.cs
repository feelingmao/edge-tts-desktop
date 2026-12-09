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
    // 播放列表 + 状态轮询（MainForm 的另一半，与 TtsBar.cs 一起编译）
    partial class MainForm
    {
        // ---------------- 播放列表 ----------------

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

            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(it.kind)) it.kind = "text";
                if (string.IsNullOrEmpty(it.title))
                {
                    string t = (it.text ?? "").Trim();
                    it.title = it.kind == "file" && !string.IsNullOrEmpty(it.file)
                        ? Path.GetFileNameWithoutExtension(it.file)
                        : (t.Length > 18 ? t.Substring(0, 18) : t);
                }
            }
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
            if (box == null) return;
            box.BeginUpdate();
            box.Items.Clear();
            foreach (var it in items) box.Items.Add(it.title ?? "");
            box.EndUpdate();
            if (lblCount != null)
                lblCount.Text = items.Count > 0 ? ("共 " + items.Count + " 条") : "列表是空的";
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
                catch { Thread.Sleep(60); }
            }
            return "";
        }

        void AddClipboard(bool manual)
        {
            string text = ClipText();
            if (string.IsNullOrEmpty(text) || text.Trim().Length < 2)
            {
                if (manual && lblCount != null) lblCount.Text = "剪贴板里没有文字";
                return;
            }
            text = text.Trim();

            foreach (var it in items)
                if (it.kind != "file" && it.text == text)
                {
                    if (manual && lblCount != null) lblCount.Text = "这条已经在列表里了";
                    return;
                }

            var ni = new PlayItem();
            ni.id = DateTime.Now.ToString("yyyyMMddHHmmssfff");
            ni.time = DateTime.Now.ToString("MM-dd HH:mm");
            ni.kind = "text";
            ni.text = text;
            ni.len = text.Length;
            ni.title = text.Length > 18 ? text.Substring(0, 18) : text;
            items.Insert(0, ni);
            if (items.Count > 300) items.RemoveRange(300, items.Count - 300);
            SaveStore();
            Refresh2();
            if (box.Items.Count > 0) box.SelectedIndex = 0;
            if (manual && lblCount != null) lblCount.Text = "已添加 " + text.Length + " 字";
        }

        void AddFileItem(string path)
        {
            try
            {
                // 已经在列表里就保持原位，不来回跳
                foreach (var it in items)
                    if (it.kind == "file" && string.Equals(it.file, path, StringComparison.OrdinalIgnoreCase))
                        return;

                var ni = new PlayItem();
                ni.id = DateTime.Now.ToString("yyyyMMddHHmmssfff");
                ni.time = DateTime.Now.ToString("MM-dd HH:mm");
                ni.kind = "file";
                ni.file = path;
                ni.title = Path.GetFileNameWithoutExtension(path);
                ni.text = "";
                ni.len = 0;
                items.Insert(0, ni);
                if (items.Count > 300) items.RemoveRange(300, items.Count - 300);
                SaveStore();
                Refresh2();
                if (box.Items.Count > 0) box.SelectedIndex = 0;
            }
            catch { }
        }

        void PlaySelected()
        {
            if (box.SelectedIndex < 0 || box.SelectedIndex >= items.Count)
            {
                if (lblCount != null) lblCount.Text = "先选一条";
                return;
            }
            var it = items[box.SelectedIndex];
            if (it.kind == "file")
            {
                if (string.IsNullOrEmpty(it.file) || !File.Exists(it.file))
                {
                    lblTip.Text = "✕ 文件已不存在";
                    lblTip.ForeColor = Program.C_ERR;
                    return;
                }
                PlayFile(it.file);
            }
            else
            {
                string t = (it.text ?? "").Trim();
                if (t.Length == 0) return;
                PlayTextItem(t, it.title ?? t.Substring(0, Math.Min(18, t.Length)));
            }
        }

        // ---------------- 缓存 ---------------- 

        // 缓存的 key 必须和播放时传给 speak.py --cache 的完全一致，
        // 否则删列表时对不上文件：文本按正文 MD5，文件按「路径 + 大小 + 修改时间」。
        string CacheKey(PlayItem it)
        {
            try
            {
                if (it.kind == "file")
                {
                    if (string.IsNullOrEmpty(it.file) || !File.Exists(it.file)) return "";
                    var fi = new FileInfo(it.file);
                    return Program.Md5(it.file + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks);
                }
                string t = (it.text ?? "").Trim();
                return t.Length > 0 ? Program.Md5(t) : "";
            }
            catch { return ""; }
        }

        // 删掉这一条对应的全部缓存（不同音色、不同语速各存一个文件）
        int PurgeCacheFor(PlayItem it)
        {
            int n = 0;
            try
            {
                string key = CacheKey(it);
                if (key.Length == 0) return 0;
                string dir = Path.Combine(Program.Root, "cache");
                if (!Directory.Exists(dir)) return 0;
                foreach (var f in Directory.GetFiles(dir, key + "_*.mp3"))
                {
                    try { File.Delete(f); n++; }
                    catch { }
                }
            }
            catch { }
            return n;
        }

        void DeleteSelected()
        {
            if (box.SelectedIndex < 0 || box.SelectedIndex >= items.Count) return;
            int n = PurgeCacheFor(items[box.SelectedIndex]);
            items.RemoveAt(box.SelectedIndex);
            SaveStore();
            Refresh2();
            if (lblCount != null)
                lblCount.Text = n > 0 ? ("已删除，清掉 " + n + " 个缓存") : "已删除";
        }

        void ClearAll()
        {
            if (items.Count == 0) return;
            if (MessageBox.Show("清空整个播放列表？\n对应的合成缓存也会一起删掉，下次要重新合成。",
                    "确认", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            int n = 0;
            foreach (var it in items) n += PurgeCacheFor(it);
            items.Clear();
            SaveStore();
            Refresh2();
            if (lblCount != null)
                lblCount.Text = n > 0 ? ("已清空，删掉 " + n + " 个缓存") : "已清空";
        }

        void DrawRow(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= items.Count) return;
            var it = items[e.Index];
            var g = e.Graphics;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            var bg = sel ? ColorTranslator.FromHtml("#2B3A4F")
                         : (e.Index % 2 == 0 ? Program.C_BG2 : ColorTranslator.FromHtml("#24262B"));
            using (var b = new SolidBrush(bg))
                g.FillRectangle(b, e.Bounds);

            int pad = S(14);
            int top = e.Bounds.Y + S(6);

            using (var f = Program.UiFont(Sf(8f), false))
            {
                TextRenderer.DrawText(g, it.time, f,
                    new Rectangle(e.Bounds.X + pad, top, S(110), S(18)), Program.C_DIM,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                string right = it.kind == "file" ? "文档" : (it.len + " 字");
                TextRenderer.DrawText(g, right, f,
                    new Rectangle(e.Bounds.Right - S(86), top, S(72), S(18)),
                    it.kind == "file" ? Program.C_ACCENT : Program.C_DIM,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            string preview;
            if (it.kind == "file")
            {
                preview = "(文件) " + Path.GetFileName(it.file ?? "");
            }
            else
            {
                preview = (it.text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                if (preview.Length > 68) preview = preview.Substring(0, 68) + "…";
            }

            using (var f = Program.UiFont(Sf(9f), false))
                TextRenderer.DrawText(g, preview, f,
                    new Rectangle(e.Bounds.X + pad, e.Bounds.Y + S(26),
                                  e.Bounds.Width - pad * 2, S(20)),
                    sel ? Color.White : Program.C_TEXT,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        // ---------------- 状态轮询 ----------------

        Dictionary<string, object> ReadSynthState(out DateTime mtime)
        {
            mtime = DateTime.MinValue;
            try
            {
                var fi = new FileInfo(synthStatePath);
                if (!fi.Exists) return null;
                mtime = fi.LastWriteTime;
                var ser = new JavaScriptSerializer();
                return ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(synthStatePath, Encoding.UTF8));
            }
            catch { return null; }
        }

        void Poll()
        {
            if (polling || layingOut) return;
            polling = true;
            try
            {
                Dictionary<string, object> syn;
                DateTime synTime;
                syn = ReadSynthState(out synTime);
                string ss = syn != null ? Program.S(syn, "state") : "";

                var st = Program.GetStatus();
                if (st == null)
                {
                    lastState = "";
                    lblTip.Text = "服务未启动";
                    lblTip.ForeColor = Program.C_ERR;
                    if (!serviceStarted)
                    {
                        serviceStarted = true;
                        ThreadPool.QueueUserWorkItem(delegate { EnsureService(); });
                    }
                    return;
                }
                serviceStarted = true;

                // 音量记忆：服务默认 50 起步，这里把上次保存的音量推给它，等下一轮再同步显示
                if (!volPushed)
                {
                    volPushed = true;
                    int vv = volSlider != null ? volSlider.Value : savedVolume;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try { Program.Http("/volume", "POST", "{\"value\":" + vv + "}"); }
                        catch { }
                    });
                    return;
                }

                // 合成阶段优先显示，点完立刻有反馈
                if (ss == "prep" || ss == "synth")
                {
                    string title = Program.S(syn, "title");
                    if (!string.IsNullOrEmpty(title)) lblTitle.Text = title;

                    int done = (int)Program.D(syn, "done");
                    int total = (int)Program.D(syn, "total");
                    double el = Program.D(syn, "elapsed");

                    // 边播边合成：这时合成还在跑，但音频已经出来了，
                    // 进度条要走播放进度，不然一直是「合成中」看不到在放哪
                    string pstate = Program.S(st, "state");
                    lastState = pstate;
                    bool nowPlaying = pstate == "playing" || pstate == "paused";
                    if (nowPlaying && total > 0)
                    {
                        double ppos = Program.D(st, "pos");
                        double pdur = Program.D(st, "dur");
                        int pvol = (int)Program.D(st, "volume");
                        lastPos = ppos;
                        lastDur = pdur;
                        lblTime.Text = Fmt(ppos) + " / " + Fmt(pdur);
                        if (pdur > 0 && !prog.Dragging)
                        {
                            double r2 = ppos / pdur;
                            if (r2 < 0) r2 = 0;
                            if (r2 > 1) r2 = 1;
                            prog.Ratio = r2;
                        }
                        lblTip.Text = "● 边播边合成 " + done + "/" + total;
                        lblTip.ForeColor = Program.C_ACCENT;
                        if (pstate == "playing")
                        {
                            btnPlay.Text = "暂停";
                            btnPlay.FillColor = Program.C_ACCENT;
                        }
                        else
                        {
                            btnPlay.Text = "继续";
                            btnPlay.FillColor = Program.C_GREEN;
                        }
                        btnPlay.Invalidate();
                        if (!volSlider.Dragging && volSlider.Value != pvol)
                        {
                            if (pvol < volSlider.Minimum) pvol = volSlider.Minimum;
                            if (pvol > volSlider.Maximum) pvol = volSlider.Maximum;
                            volSlider.SetValueSilent(pvol);
                        }
                        return;
                    }

                    if (total > 0)
                    {
                        lblTip.Text = "● 合成中 " + done + "/" + total;
                        prog.Ratio = (double)done / total;
                        lblTime.Text = "已用 " + el.ToString("F1", CultureInfo.InvariantCulture) + "s";
                    }
                    else
                    {
                        lblTip.Text = "● 准备中…";
                        lblTime.Text = "";
                        prog.Ratio = 0;
                    }
                    lblTip.ForeColor = Program.C_ACCENT;
                    btnPlay.Text = "播放";
                    btnPlay.FillColor = Program.C_PANEL;
                    btnPlay.Invalidate();
                    return;
                }

                if (ss == "error" && (DateTime.Now - synTime).TotalSeconds < 8)
                {
                    string msg = Program.S(syn, "msg");
                    lblTip.Text = "✕ " + (msg.Length > 26 ? msg.Substring(0, 26) : msg);
                    lblTip.ForeColor = Program.C_ERR;
                    return;
                }

                if (ss == "busy" && (DateTime.Now - synTime).TotalSeconds < 8)
                {
                    lblTip.Text = "● 上一条还在合成";
                    lblTip.ForeColor = Program.C_WARN;
                    return;
                }

                // 正常播放状态
                string state = Program.S(st, "state");
                lastState = state;
                string title2 = Program.S(st, "title");
                double pos = Program.D(st, "pos");
                double dur = Program.D(st, "dur");
                int vol = (int)Program.D(st, "volume");

                lastPos = pos;
                lastDur = dur;

                if (!string.IsNullOrEmpty(title2)) lblTitle.Text = title2;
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
                    btnPlay.FillColor = Program.C_ACCENT;
                    lblTip.Text = "● 正在朗读";
                    lblTip.ForeColor = Program.C_ACCENT;
                }
                else if (state == "paused")
                {
                    btnPlay.Text = "继续";
                    btnPlay.FillColor = Program.C_GREEN;
                    lblTip.Text = "● 已暂停";
                    lblTip.ForeColor = Program.C_GREEN;
                }
                else
                {
                    btnPlay.Text = "播放";
                    btnPlay.FillColor = Program.C_PANEL;
                    lblTip.Text = state == "ended" ? "○ 播放结束" : "○ 空闲";
                    lblTip.ForeColor = Program.C_DIM;
                }
                btnPlay.Invalidate();

                if (!volSlider.Dragging && volSlider.Value != vol)
                {
                    if (vol < volSlider.Minimum) vol = volSlider.Minimum;
                    if (vol > volSlider.Maximum) vol = volSlider.Maximum;
                    volSlider.SetValueSilent(vol);
                }
            }
            catch { }
            finally { polling = false; }
        }

        static string Fmt(double sec)
        {
            if (sec < 0) sec = 0;
            int m = (int)(sec / 60);
            int s = (int)(sec % 60);
            return string.Format("{0:00}:{1:00}", m, s);
        }
    }
}
