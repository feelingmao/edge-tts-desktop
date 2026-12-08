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
"""
import argparse
import html
import json
import os
import re
import subprocess
import sys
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
API = "http://127.0.0.1:8765"

CREATE_NO_WINDOW = 0x08000000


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


# ---------------- 配置 / 服务 ----------------

def load_config():
    cfg = {"voice": "zh-CN-YunxiNeural", "rate": "+0%", "volume": "+0%", "pitch": "+0Hz"}
    try:
        with open(CONFIG, "r", encoding="utf-8") as f:
            cfg.update(json.load(f) or {})
    except Exception:
        pass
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

def synthesize(text, cfg, out_path):
    os.makedirs(READ, exist_ok=True)
    txt_path = os.path.join(READ, "input_speak.txt")
    with open(txt_path, "w", encoding="utf-8") as f:
        f.write(text)

    cmd = [
        sys.executable, SYNTH, txt_path, out_path,
        "--voice", cfg["voice"],
        "--rate", cfg["rate"],
        "--volume", cfg.get("volume", "+0%"),
        "--pitch", cfg.get("pitch", "+0Hz"),
        "--max-len", "200",
        "--concurrency", "4",
        "--tmp", os.path.join(READ, "_parts"),
    ]
    proxy = os.environ.get("EDGE_TTS_PROXY")
    if proxy:
        cmd += ["--proxy", proxy]

    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=900,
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


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--text")
    ap.add_argument("--input")
    ap.add_argument("--file")
    ap.add_argument("--clip", action="store_true")
    ap.add_argument("--title", default="")
    ap.add_argument("--voice")
    ap.add_argument("--rate")
    ap.add_argument("--out")
    ap.add_argument("--max-len", type=int, default=200000)
    args = ap.parse_args()

    cfg = load_config()
    if args.voice:
        cfg["voice"] = args.voice
    if args.rate:
        cfg["rate"] = args.rate

    title = args.title
    if args.file:
        if not os.path.isfile(args.file):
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
        print(json.dumps({"ok": False, "error": "没有可读的内容"}, ensure_ascii=False))
        return 1

    if args.max_len and len(text) > args.max_len:
        text = text[:args.max_len]

    stamp = time.strftime("%Y%m%d-%H%M%S")
    out_mp3 = args.out or os.path.join(READ, "tts-%s.mp3" % stamp)

    res = synthesize(text, cfg, out_mp3)
    if not res.get("ok"):
        print(json.dumps({"ok": False, "error": res.get("error", "合成失败")}, ensure_ascii=False))
        return 1

    if args.out:
        print(json.dumps({"ok": True, "file": out_mp3, "duration": res.get("duration", 0),
                          "parts": res.get("parts", 0)}, ensure_ascii=False))
        return 0

    if not ensure_service():
        print(json.dumps({"ok": False, "error": "播放服务启动失败"}, ensure_ascii=False))
        return 1

    played = http_json(API + "/play", {"file": out_mp3, "title": title})
    if not played or not played.get("ok"):
        print(json.dumps({"ok": False, "error": "播放失败"}, ensure_ascii=False))
        return 1

    print(json.dumps({"ok": True, "file": out_mp3, "title": title, "chars": len(text),
                      "duration": res.get("duration", 0), "parts": res.get("parts", 0)},
                     ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
