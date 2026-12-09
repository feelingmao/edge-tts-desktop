#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
朗读入口（供控制条调用，也可命令行直接用）
------------------------------------------------------------------
把「一段文字 / 一个文本文件 / 一个 docx / 剪贴板」变成朗读：
清洗 → 分段并发合成 → 交给播放服务播放。

用法：
  speak.py --text "要读的文字"
  speak.py --input 已清洗好的文本文件
  speak.py --file D:\\书\\某篇.docx
  speak.py --clip
  speak.py --file a.txt --out D:\\a.mp3     只导出不播放
  speak.py --input a.txt --cache <指纹>    带缓存：听过的不再重复合成

播放时走「边播边合成」：第一段一好就开播，后面的段落源源不断接上去。
进度写进 bin\\synth_state.json，控制条读它显示「边播边合成 N/M」。
"""
import argparse
import html
import json
import os
import re
import subprocess
import sys
import threading
import time
import urllib.request
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "bin")
READ = os.path.join(ROOT, "read")
SP = os.path.join(ROOT, "python", "Lib", "site-packages")

SYNTH = os.path.join(BIN, "synth.py")
SERVICE = os.path.join(BIN, "player_service.py")
CONFIG = os.path.join(BIN, "config.json")
STATE = os.path.join(BIN, "synth_state.json")
LOCK = os.path.join(BIN, "synth.lock")
CACHE = os.path.join(ROOT, "cache")
API = "http://127.0.0.1:8765"

CREATE_NO_WINDOW = 0x08000000
CONCURRENCY = 24
STREAM_CONCURRENCY = 12   # 边播边合成时够用就行：一段约 35 秒音频，12 路供给绰绰有余，
                          # 盲目堆并发反而容易被微软限流，出现返回残缺甚至 0 字节
CHUNK_LEN = 200
LOCK_TIMEOUT = 900.0   # 超过这个时间的锁视为残留


# ---------------- 状态回写 ----------------

def write_state(**kw):
    try:
        tmp = STATE + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(kw, f, ensure_ascii=False)
        os.replace(tmp, STATE)
    except Exception:
        pass


# ---------------- 串行锁 ----------------

def acquire_lock():
    """同一时间只允许一个合成任务，避免两个任务抢带宽还互相干扰"""
    try:
        if os.path.exists(LOCK):
            age = time.time() - os.path.getmtime(LOCK)
            if age > LOCK_TIMEOUT:
                try:
                    os.remove(LOCK)
                except Exception:
                    pass
            else:
                return False
        fd = os.open(LOCK, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        try:
            os.write(fd, str(os.getpid()).encode())
        finally:
            os.close(fd)
        return True
    except FileExistsError:
        return False
    except Exception:
        return True


def release_lock():
    try:
        os.remove(LOCK)
    except Exception:
        pass


# ---------------- 文本清洗 ----------------

def clean(text):
    if not text:
        return ""
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    text = re.sub(r"```.*?```", "", text, flags=re.S)          # 代码块
    text = re.sub(r"~~~.*?~~~", "", text, flags=re.S)
    text = re.sub(r"<!--.*?-->", "", text, flags=re.S)
    text = re.sub(r"<[^>]+>", "", text)                        # HTML 标签
    text = re.sub(r"!\[[^\]]*\]\([^)]*\)", "", text)           # 图片
    text = re.sub(r"\[([^\]]*)\]\([^)]*\)", r"\1", text)       # 链接留文字
    text = re.sub(r"^\s{0,3}#{1,6}\s*", "", text, flags=re.M)  # 标题井号
    text = re.sub(r"^\s*[-*+]\s+", "", text, flags=re.M)       # 列表符号
    text = re.sub(r"^\s*\d+\.\s+", "", text, flags=re.M)       # 有序列表
    text = re.sub(r"[*_`]+", "", text)                         # 强调符号
    text = re.sub(r"^\s*>\s?", "", text, flags=re.M)           # 引用
    text = re.sub(r"https?://\S+", "", text)                   # 裸链接
    text = re.sub(r"[ \t]+", " ", text)
    text = re.sub(r"\n{3,}", "\n\n", text)
    return text.strip()


# ---------------- 文件读取 ----------------

def read_text_file(path):
    with open(path, "rb") as f:
        raw = f.read()
    for enc in ("utf-8-sig", "utf-8", "gb18030", "utf-16", "big5"):
        try:
            return raw.decode(enc)
        except Exception:
            continue
    return raw.decode("utf-8", "ignore")


def read_docx(path):
    """不依赖第三方库，直接解 zip 读 document.xml"""
    with zipfile.ZipFile(path) as z:
        names = z.namelist()
        target = "word/document.xml"
        if target not in names:
            raise RuntimeError("这不是标准的 docx 文件")
        xml = z.read(target).decode("utf-8", "ignore")

    xml = re.sub(r"<w:tab[^>]*/>", " ", xml)
    xml = re.sub(r"<w:br[^>]*/>", "\n", xml)
    xml = xml.replace("</w:p>", "\n")
    xml = re.sub(r"<[^>]+>", "", xml)
    return html.unescape(xml)


def read_doc_legacy(path):
    """老 .doc 只能尽量提取可见字符"""
    raw = open(path, "rb").read()
    try:
        text = raw.decode("utf-16-le", "ignore")
    except Exception:
        text = raw.decode("utf-8", "ignore")
    text = "".join(ch for ch in text if ch == "\n" or (ch.isprintable() and ch not in "\x00"))
    return text


def read_any(path):
    ext = os.path.splitext(path)[1].lower()
    if ext == ".docx":
        return read_docx(path)
    if ext == ".doc":
        return read_doc_legacy(path)
    return read_text_file(path)


def read_clipboard():
    for p in (os.path.join(SP, "win32"), os.path.join(SP, "win32", "lib"),
              os.path.join(SP, "pywin32_system32")):
        if os.path.isdir(p) and p not in sys.path:
            sys.path.insert(0, p)
    try:
        import win32clipboard
        win32clipboard.OpenClipboard()
        try:
            if win32clipboard.IsClipboardFormatAvailable(13):   # CF_UNICODETEXT
                return win32clipboard.GetClipboardData(13)
        finally:
            win32clipboard.CloseClipboard()
    except Exception:
        pass
    return ""


# ---------------- 父进程看护 ----------------

def _watch_parent():
    """控制条一关（哪怕是任务管理器强杀）就带着自己一起退，别让声音在后台继续响"""
    try:
        import ctypes
        k32 = ctypes.windll.kernel32
        ppid = os.getppid()
        if ppid <= 0:
            return
        while True:
            time.sleep(1.5)
            h = k32.OpenProcess(0x00100000, False, ppid)   # SYNCHRONIZE
            if not h:
                break
            code = k32.WaitForSingleObject(h, 0)
            k32.CloseHandle(h)
            if code != 0x102:                              # 0x102 = WAIT_TIMEOUT，还活着
                break
        subprocess.Popen(["taskkill", "/F", "/T", "/PID", str(os.getpid())],
                         creationflags=0x08000000,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        time.sleep(1.0)
    except Exception:
        pass
    os._exit(0)


# ---------------- 配置 / 服务 ----------------

def load_config():
    cfg = {"voice": "zh-CN-YunxiNeural", "rate": "+0%", "volume": "+0%", "pitch": "+0Hz"}
    try:
        with open(CONFIG, "r", encoding="utf-8") as f:
            cfg.update(json.load(f) or {})
    except Exception:
        pass
    # config.json 里的 volume 是控制条的播放器音量（0-100 整数），
    # 而合成增益要的是 "+0%" 这种字符串。同名字段打架时按字符串校验一遍，
    # 类型不对就退回默认值，否则会把 int 直接塞进子进程参数里。
    for key, default in (("voice", "zh-CN-YunxiNeural"), ("rate", "+0%"),
                         ("volume", "+0%"), ("pitch", "+0Hz")):
        val = cfg.get(key)
        if not isinstance(val, str) or not val.strip():
            cfg[key] = default
    return cfg


def http_json(url, payload=None, timeout=6):
    try:
        if payload is None:
            return json.loads(urllib.request.urlopen(url, timeout=timeout).read().decode("utf-8"))
        data = json.dumps(payload).encode("utf-8")
        req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"})
        return json.loads(urllib.request.urlopen(req, timeout=timeout).read().decode("utf-8"))
    except Exception:
        return None


def ensure_service():
    if http_json(API + "/status", timeout=1.5):
        return True
    pyw = os.path.join(ROOT, "python", "pythonw.exe")
    if not os.path.isfile(pyw):
        return False
    try:
        subprocess.Popen([pyw, SERVICE], creationflags=CREATE_NO_WINDOW,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    except Exception:
        return False
    for _ in range(24):
        time.sleep(0.25)
        if http_json(API + "/status", timeout=1):
            return True
    return False


# ---------------- 主流程 ----------------

def python_exe():
    """优先用 python.exe（有控制台管道，子进程输出更稳），退回 sys.executable"""
    exe = os.path.join(ROOT, "python", "python.exe")
    return exe if os.path.isfile(exe) else sys.executable


def synthesize(text, cfg, out_path):
    os.makedirs(READ, exist_ok=True)
    txt_path = os.path.join(READ, "input_speak.txt")
    with open(txt_path, "w", encoding="utf-8") as f:
        f.write(text)

    cmd = [
        python_exe(), SYNTH, txt_path, out_path,
        "--voice", cfg["voice"],
        "--rate", cfg["rate"],
        "--volume", cfg.get("volume", "+0%"),
        "--pitch", cfg.get("pitch", "+0Hz"),
        "--max-len", str(CHUNK_LEN),
        "--concurrency", str(CONCURRENCY),
        "--tmp", os.path.join(READ, "_parts"),
        "--state", STATE,
    ]
    proxy = os.environ.get("EDGE_TTS_PROXY")
    if proxy:
        cmd += ["--proxy", proxy]

    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=1800,
                              creationflags=CREATE_NO_WINDOW)
    except subprocess.TimeoutExpired:
        return {"ok": False, "error": "合成超时"}

    out = (proc.stdout or "").strip().splitlines()
    if out:
        try:
            return json.loads(out[-1])
        except Exception:
            pass
    return {"ok": False, "error": (proc.stderr or "合成失败")[-300:]}


def stream_play(text, cfg, title, final_out, out_mp3):
    """边合成边播放：第 1 段一合成好就开播，后面的段落源源不断接上去。
    长文不用再干等全部合成完，理论上任意长度都是「一秒出第一句」。"""
    os.makedirs(READ, exist_ok=True)
    stamp = time.strftime("%Y%m%d-%H%M%S")
    outdir = os.path.join(READ, "stream-%s" % stamp)
    os.makedirs(outdir, exist_ok=True)
    ready_path = os.path.join(outdir, "_ready.json")
    abort_path = os.path.join(BIN, "stream.abort")
    out_log = os.path.join(outdir, "_out.log")
    err_log = os.path.join(outdir, "_err.log")
    try:
        os.remove(abort_path)
    except Exception:
        pass

    txt_path = os.path.join(READ, "input_speak.txt")
    with open(txt_path, "w", encoding="utf-8") as f:
        f.write(text)

    cmd = [
        python_exe(), SYNTH, txt_path, out_mp3,
        "--voice", cfg["voice"],
        "--rate", cfg["rate"],
        "--volume", cfg.get("volume", "+0%"),
        "--pitch", cfg.get("pitch", "+0Hz"),
        "--max-len", str(CHUNK_LEN),
        "--concurrency", str(STREAM_CONCURRENCY),
        "--tmp", os.path.join(READ, "_parts"),
        "--state", STATE,
        "--stream",
        "--outdir", outdir,
        "--ready", ready_path,
        "--abort", abort_path,
    ]
    proxy = os.environ.get("EDGE_TTS_PROXY")
    if proxy:
        cmd += ["--proxy", proxy]

    if not ensure_service():
        write_state(state="error", msg="播放服务启动失败")
        return {"ok": False, "error": "播放服务启动失败"}

    # 输出重定向到文件，避免长时间运行时管道被写满卡住
    try:
        fo = open(out_log, "w", encoding="utf-8")
        fe = open(err_log, "w", encoding="utf-8")
        proc = subprocess.Popen(cmd, stdout=fo, stderr=fe, text=True,
                                creationflags=CREATE_NO_WINDOW)
    except Exception as e:
        write_state(state="error", msg="启动合成失败")
        return {"ok": False, "error": "启动合成失败: %s" % e}

    next_idx = 0
    started = False
    started_at = 0.0
    total = 0
    t0 = time.time()

    def collect(info):
        """把已就绪且顺序连续的段落取出来；合成失败的段落直接跳过，不堵住后面"""
        nonlocal next_idx
        files = []
        if not info:
            return files
        ready = set(info.get("ready") or [])
        while next_idx in ready:
            p = os.path.join(outdir, "part%03d.mp3" % next_idx)
            if os.path.isfile(p + ".fail"):
                next_idx += 1      # 这段彻底失败了，跳过继续
                continue
            try:
                if not (os.path.isfile(p) and os.path.getsize(p) > 2000):
                    break
            except Exception:
                break
            files.append(p)
            next_idx += 1
        return files

    def feed(files):
        nonlocal started, started_at
        if not files:
            return
        if not started:
            r = http_json(API + "/queue", {"files": files, "title": title})
            started = bool(r and r.get("ok"))
            if started:
                started_at = time.time()
        else:
            http_json(API + "/append", {"files": files, "title": title})

    while proc.poll() is None:
        info = None
        try:
            with open(ready_path, "r", encoding="utf-8") as f:
                info = json.load(f)
            total = int(info.get("total") or total)
        except Exception:
            info = None
        feed(collect(info))

        # 用户点了「停止」：播放服务的队列会被清空，这时把合成也一并停掉，别白跑请求
        # 刚开播的前 2 秒不做这个判断，否则队列命令还没被服务处理完，会误以为被清空
        if started and time.time() - started_at > 2.0:
            st = http_json(API + "/status", timeout=1.2)
            if st is not None and int(st.get("qtotal") or 0) == 0:
                try:
                    with open(abort_path, "w") as f:
                        f.write("stop")
                except Exception:
                    pass
                try:
                    proc.kill()
                except Exception:
                    pass
                try:
                    fo.close(); fe.close()
                except Exception:
                    pass
                return {"ok": True, "aborted": True, "title": title}
        time.sleep(0.15)

    try:
        proc.wait(timeout=30)
    except Exception:
        pass
    try:
        fo.close(); fe.close()
    except Exception:
        pass

    # 收尾：最后几段可能刚好在退出前就绪
    try:
        with open(ready_path, "r", encoding="utf-8") as f:
            feed(collect(json.load(f)))
    except Exception:
        pass

    res = {}
    try:
        with open(out_log, "r", encoding="utf-8") as f:
            for line in reversed(f.read().strip().splitlines()):
                try:
                    res = json.loads(line)
                    break
                except Exception:
                    continue
    except Exception:
        pass

    if not res.get("ok"):
        msg = str(res.get("error") or "")
        if not msg:
            try:
                msg = open(err_log, "r", encoding="utf-8").read()[-200:]
            except Exception:
                msg = "合成失败"
        write_state(state="error", msg=msg[:120])
        return {"ok": False, "error": msg or "合成失败"}

    if out_mp3 != final_out:
        try:
            os.replace(out_mp3, final_out)
        except Exception as e:
            write_state(state="error", msg="写入缓存失败")
            return {"ok": False, "error": "写入缓存失败: %s" % e}

    write_state(state="done", done=total, total=total, file=final_out,
                elapsed=round(time.time() - t0, 1))

    return {"ok": True, "file": final_out, "title": title, "stream": True,
            "parts": total, "duration": res.get("duration", 0),
            "elapsed": round(time.time() - t0, 1)}


def cleanup_old(days=1):
    try:
        now = time.time()
        for name in os.listdir(READ):
            if not name.lower().endswith(".mp3"):
                continue
            p = os.path.join(READ, name)
            try:
                if now - os.path.getmtime(p) > days * 86400:
                    os.remove(p)
            except Exception:
                pass
        # 流式播放的分段目录：播完就没用了，隔天清掉
        for name in os.listdir(READ):
            if not name.startswith("stream-"):
                continue
            p = os.path.join(READ, name)
            try:
                if os.path.isdir(p) and now - os.path.getmtime(p) > days * 86400:
                    import shutil
                    shutil.rmtree(p, ignore_errors=True)
            except Exception:
                pass
        parts = os.path.join(READ, "_parts")
        if os.path.isdir(parts):
            for name in os.listdir(parts):
                p = os.path.join(parts, name)
                try:
                    if os.path.isdir(p) and now - os.path.getmtime(p) > days * 86400:
                        import shutil
                        shutil.rmtree(p, ignore_errors=True)
                except Exception:
                    pass
        # 缓存留 7 天，够反复听同一篇
        if os.path.isdir(CACHE):
            for name in os.listdir(CACHE):
                p = os.path.join(CACHE, name)
                try:
                    if os.path.isfile(p) and now - os.path.getmtime(p) > 7 * 86400:
                        os.remove(p)
                except Exception:
                    pass
    except Exception:
        pass


def main():
    threading.Thread(target=_watch_parent, daemon=True).start()
    ap = argparse.ArgumentParser()
    ap.add_argument("--text")
    ap.add_argument("--input")
    ap.add_argument("--file")
    ap.add_argument("--clip", action="store_true")
    ap.add_argument("--title", default="")
    ap.add_argument("--voice")
    ap.add_argument("--rate")
    ap.add_argument("--out")
    ap.add_argument("--max-len", type=int, default=500000)
    ap.add_argument("--cache", default="")
    args = ap.parse_args()

    cfg = load_config()
    if args.voice:
        cfg["voice"] = args.voice
    if args.rate:
        cfg["rate"] = args.rate

    title = args.title
    if args.file:
        if not os.path.isfile(args.file):
            write_state(state="error", msg="文件不存在")
            print(json.dumps({"ok": False, "error": "文件不存在"}, ensure_ascii=False))
            return 1
        raw = read_any(args.file)
        if not title:
            title = os.path.splitext(os.path.basename(args.file))[0]
    elif args.input:
        raw = read_text_file(args.input)
    elif args.clip:
        raw = read_clipboard()
        if not title:
            title = "剪贴板"
    else:
        raw = args.text or ""

    text = clean(raw)
    if not text:
        write_state(state="error", msg="没有可读的内容")
        print(json.dumps({"ok": False, "error": "没有可读的内容"}, ensure_ascii=False))
        return 1

    if args.max_len and len(text) > args.max_len:
        text = text[:args.max_len]

    # ---------------- 缓存命中：同一条内容 + 同音色语速，直接播，不再合成 ----------------
    cache_path = ""
    if args.cache and not args.out:
        try:
            os.makedirs(CACHE, exist_ok=True)
            vtag = re.sub(r"[^0-9A-Za-z]", "", cfg.get("voice", ""))
            rtag = str(cfg.get("rate", "")).replace("+", "p").replace("-", "m").replace("%", "")
            cache_path = os.path.join(CACHE, args.cache + "_" + vtag + "_" + rtag + ".mp3")
            if os.path.isfile(cache_path) and os.path.getsize(cache_path) > 4096:
                t2 = title or "缓存"
                if ensure_service():
                    write_state(state="play", file=cache_path, title=t2)
                    played = http_json(API + "/play", {"file": cache_path, "title": t2})
                    if played and played.get("ok"):
                        print(json.dumps({"ok": True, "file": cache_path, "title": t2,
                                          "cached": True, "chars": len(text)}, ensure_ascii=False))
                        return 0
                cache_path = ""   # 缓存文件用不了，退回重新合成
        except Exception:
            cache_path = ""

    # 已经有任务在合成时，直接告诉界面，不要两个任务抢带宽
    if not acquire_lock():
        write_state(state="busy", msg="上一条还在合成中")
        print(json.dumps({"ok": False, "error": "上一条还在合成中"}, ensure_ascii=False))
        return 1

    try:
        cleanup_old()

        stamp = time.strftime("%Y%m%d-%H%M%S")
        if args.out:
            final_out = args.out
            out_mp3 = args.out
        elif cache_path:
            final_out = cache_path
            out_mp3 = cache_path + ".part"      # 先写临时名，成功了再改名
        else:
            final_out = os.path.join(READ, "tts-%s.mp3" % stamp)
            out_mp3 = final_out

        write_state(state="prep", done=0, total=0, title=title, chars=len(text), elapsed=0.0)

        t0 = time.time()

        # 导出 mp3：一次性合成完再写文件，没必要边导边播
        if args.out:
            res = synthesize(text, cfg, out_mp3)
            if not res.get("ok"):
                write_state(state="error", msg=res.get("error", "合成失败")[:120])
                print(json.dumps({"ok": False, "error": res.get("error", "合成失败")},
                                 ensure_ascii=False))
                return 1
            write_state(state="done", done=res.get("parts", 0), total=res.get("parts", 0),
                        file=out_mp3, elapsed=round(time.time() - t0, 1))
            print(json.dumps({"ok": True, "file": out_mp3, "duration": res.get("duration", 0),
                              "parts": res.get("parts", 0)}, ensure_ascii=False))
            return 0

        # 播放：走流式，第一段合成完就开口，后面的边播边合成
        try:
            res = stream_play(text, cfg, title, final_out, out_mp3)
        except Exception:
            import traceback
            tb = traceback.format_exc()
            write_state(state="error", msg=("流式播放异常: " + tb.strip().splitlines()[-1])[:120])
            print(json.dumps({"ok": False, "error": "流式播放异常", "detail": tb[-600:]},
                             ensure_ascii=False))
            return 1
        if not res.get("ok"):
            print(json.dumps(res, ensure_ascii=False))
            return 1

        print(json.dumps({"ok": True, "file": res.get("file"), "title": title,
                          "chars": len(text), "stream": True,
                          "duration": res.get("duration", 0),
                          "parts": res.get("parts", 0),
                          "elapsed": res.get("elapsed", round(time.time() - t0, 1))},
                         ensure_ascii=False))
        return 0
    finally:
        release_lock()


if __name__ == "__main__":
    sys.exit(main())
