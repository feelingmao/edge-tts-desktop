#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
Edge-TTS 播放服务
------------------------------------------------------------------
常驻后台进程，用 Windows Media Player 内核播放 mp3，
通过本地 HTTP 接口提供 播放 / 暂停 / 继续 / 停止 / 跳转 / 音量 控制。

接口（全部 127.0.0.1:8765）：
  GET  /status                    读取当前状态
  POST /play    {"file":"...","title":"..."}
  POST /queue   {"files":[...],"title":"...","start":0}   设为播放队列
  POST /append  {"files":[...]}                            向队尾追加（边合成边喂）
  POST /pause   POST /resume   POST /toggle   POST /stop
  POST /seek    {"pos":12.5}
  POST /volume  {"value":60}
  POST /rate    {"value":1.2}
  POST /quit
"""
import os
import sys
import json
import time
import socket
import threading
import queue
import subprocess
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# ---------- 定位便携 Python 的 pywin32 ----------
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SP = os.path.join(ROOT, "python", "Lib", "site-packages")
for _p in (
    os.path.join(SP, "win32"),
    os.path.join(SP, "win32", "lib"),
    os.path.join(SP, "pywin32_system32"),
):
    if os.path.isdir(_p) and _p not in sys.path:
        sys.path.insert(0, _p)
_env_path = os.environ.get("PATH", "")
_p32 = os.path.join(SP, "pywin32_system32")
if _p32 not in _env_path:
    os.environ["PATH"] = _p32 + ";" + _env_path

import pythoncom
import win32com.client

HOST = "127.0.0.1"
PORT = 8765

# 全局状态，由主线程刷新，HTTP 线程只读
STATUS = {
    "ok": True,
    "running": True,
    "state": "stopped",   # playing / paused / stopped / ended
    "file": None,
    "title": "",
    "pos": 0.0,
    "dur": 0.0,
    "volume": 50,
    "rate": 1.0,
    "qindex": 0,          # 队列模式：当前第几段（从 1 开始，0 表示不在队列模式）
    "qtotal": 0,          # 队列里目前有多少段（合成中会不断变多）
}

CMDS = queue.Queue()


class Cmd:
    """把命令派发给主线程执行，COM 只在主线程碰"""

    def __init__(self, name, payload=None):
        self.name = name
        self.payload = payload or {}
        self.done = threading.Event()
        self.result = None
        self.error = None

    def wait(self, timeout=4.0):
        self.done.wait(timeout)
        if self.error:
            return {"ok": False, "error": self.error}
        return {"ok": True, "result": self.result}


class Player:
    @staticmethod
    def load_saved_volume():
        """启动时沿用上次关闭前的音量（存在 config.json 的 volume 字段）"""
        try:
            cfg = os.path.join(os.path.dirname(os.path.abspath(__file__)), "config.json")
            with open(cfg, "r", encoding="utf-8") as f:
                d = json.load(f)
            v = int(round(float(d.get("volume", 50))))
            return max(0, min(100, v))
        except Exception:
            return 50

    def __init__(self):
        self.wmp = win32com.client.Dispatch("WMPlayer.OCX")
        self.wmp.settings.autoStart = False
        self.volume = self.load_saved_volume()
        self.wmp.settings.volume = self.volume
        self.rate = 1.0
        self.file = None
        self.title = ""
        self.duration = 0.0
        self.probe_until = 0.0
        self._pos = 0.0
        self.state = "stopped"

        # ---- 队列模式：边合成边播放用 ----
        # queue 里是按顺序排好的分段 mp3，播完一段自动接下一段；
        # 后续段落合成好了随时 append 进来，音频不中断。
        self.queue = []
        self.q_durations = []
        self.q_index = -1
        self.q_offset = 0.0
        self.queue_mode = False
        self.q_title = ""

    # ---- 队列 ----
    def set_queue(self, files, title="", start=0):
        files = [os.path.abspath(f) for f in (files or []) if f and os.path.isfile(f)]
        if not files:
            raise RuntimeError("队列为空")
        self.queue = files
        self.q_durations = [0.0] * len(files)
        self.q_index = -1
        self.q_offset = 0.0
        self.queue_mode = True
        self.q_title = title or "朗读"
        start = max(0, min(int(start or 0), len(files) - 1))
        self.q_index = start - 1
        self._advance()
        return {"file": self.file, "index": self.q_index + 1, "total": len(self.queue)}

    def append_queue(self, files, title=""):
        files = [os.path.abspath(f) for f in (files or []) if f and os.path.isfile(f)]
        if not files:
            return {"appended": 0, "total": len(self.queue)}
        if not self.queue_mode:
            return self.set_queue(files, title)
        self.queue.extend(files)
        self.q_durations.extend([0.0] * len(files))
        # 上一段已经播完在等着，新段一到立刻接上
        if self.state == "ended" and self.q_index + 1 < len(self.queue):
            self._advance()
        return {"appended": len(files), "index": self.q_index + 1, "total": len(self.queue)}

    def _advance(self):
        nxt = self.q_index + 1
        if nxt >= len(self.queue):
            self.state = "ended"
            return False
        # 离开这一段之前把它的真实时长记下来，用于整体时间轴
        if 0 <= self.q_index < len(self.q_durations) and self.duration > 0:
            self.q_durations[self.q_index] = self.duration
        self.q_offset = sum(self.q_durations[:nxt])
        self.q_index = nxt
        self.load_and_play(self.queue[nxt], self.q_title)
        return True

    def q_status(self):
        if not self.queue_mode:
            return 0, 0
        return self.q_index + 1, len(self.queue)

    # ---- 控制 ----
    def load_and_play(self, path, title=""):
        if not path or not os.path.isfile(path):
            raise RuntimeError("文件不存在: %s" % path)
        self.wmp.controls.stop()
        self.wmp.URL = os.path.abspath(path)
        self.file = os.path.abspath(path)
        self.title = title or os.path.splitext(os.path.basename(path))[0]
        self.duration = 0.0
        self._pos = 0.0
        self.probe_until = time.time() + 6
        self.wmp.controls.play()
        self.state = "playing"
        return {"file": self.file, "title": self.title}

    def pause(self):
        self.wmp.controls.pause()
        self.state = "paused"
        return True

    def resume(self):
        if not self.file:
            raise RuntimeError("没有可继续的内容")
        self.wmp.controls.play()
        self.state = "playing"
        return True

    def toggle(self):
        if self.state == "playing":
            return self.pause()
        return self.resume()

    def stop(self):
        self.wmp.controls.stop()
        self.state = "stopped"
        self._pos = 0.0
        # 停止要连队列一起清掉，否则播完一段会自动接下去
        self.queue_mode = False
        self.queue = []
        self.q_durations = []
        self.q_index = -1
        self.q_offset = 0.0
        return True

    def seek(self, pos):
        if not self.file:
            raise RuntimeError("没有可跳转的内容")
        pos = max(0.0, float(pos))

        if self.queue_mode:
            # 队列模式下先按各段时长换算出落在哪一段，再段内跳转
            if 0 <= self.q_index < len(self.q_durations) and self.duration > 0:
                self.q_durations[self.q_index] = self.duration
            acc = 0.0
            for i in range(len(self.queue)):
                d = self.q_durations[i]
                if d <= 0:
                    break          # 后面的段还没播过，时长未知，只能到这
                if pos < acc + d:
                    if i != self.q_index:
                        self.q_index = i - 1
                        self._advance()
                    self.wmp.controls.currentPosition = max(0.0, pos - acc)
                    self.q_offset = acc
                    self._pos = pos
                    return True
                acc += d
            # 超出已知范围就停在已播范围的末尾
            return True

        if self.duration > 0:
            pos = min(pos, self.duration - 0.2)
        self.wmp.controls.currentPosition = pos
        self._pos = pos
        return True

    def set_volume(self, value):
        v = max(0, min(100, int(value)))
        self.wmp.settings.volume = v
        self.volume = v
        return True

    def set_rate(self, value):
        r = max(0.5, min(2.0, float(value)))
        try:
            self.wmp.settings.rate = r
            self.rate = r
        except Exception:
            pass
        return True

    # ---- 状态刷新 ----
    def refresh(self):
        try:
            if self.duration <= 0 and self.file and time.time() < self.probe_until:
                d = 0.0
                try:
                    if self.wmp.currentMedia:
                        d = self.wmp.currentMedia.duration
                except Exception:
                    d = 0.0
                if d and d > 0:
                    self.duration = float(d)

            ps = self.wmp.playState
            prev = self.state

            pos = 0.0
            try:
                pos = float(self.wmp.controls.currentPosition)
            except Exception:
                pos = 0.0

            if ps == 3:
                self.state = "playing"
            elif ps == 2:
                self.state = "paused"
            elif ps in (1, 8):
                # 播完时 playState 会回到 1，用前一个状态区分「播完」和「手动停止」
                if ps == 8 or prev == "playing":
                    self.state = "ended"
                else:
                    self.state = "stopped"

            # 播完后 WMP 把位置归零，让进度条停在满格更直观
            if self.state == "ended" and self.duration > 0 and pos < 0.5:
                pos = self.duration
            self._pos = pos

            # 队列模式：这一段播完了就自动接下一段（下一段可能还在合成，等 append 时再接）
            if self.queue_mode and self.state == "ended" and self.q_index + 1 < len(self.queue):
                if 0 <= self.q_index < len(self.q_durations) and self.duration > 0:
                    self.q_durations[self.q_index] = self.duration
                self._advance()
        except Exception:
            pass

        # 队列模式下对外报的是整篇的累计时间轴，进度条才连贯
        if self.queue_mode:
            disp_pos = self.q_offset + self._pos
            disp_dur = self.q_offset + self.duration
        else:
            disp_pos = self._pos
            disp_dur = self.duration

        qi, qt = self.q_status()
        STATUS.update({
            "ok": True,
            "state": self.state,
            "file": self.file,
            "title": self.title,
            "pos": round(disp_pos, 2),
            "dur": round(disp_dur, 2),
            "volume": self.volume,
            "rate": self.rate,
            "qindex": qi,
            "qtotal": qt,
        })


def handle(player, cmd):
    n = cmd.name
    p = cmd.payload
    if n == "play":
        return player.load_and_play(p.get("file"), p.get("title", ""))
    if n == "queue":
        return player.set_queue(p.get("files"), p.get("title", ""), p.get("start", 0))
    if n == "append":
        return player.append_queue(p.get("files"), p.get("title", ""))
    if n == "pause":
        return player.pause()
    if n == "resume":
        return player.resume()
    if n == "toggle":
        return player.toggle()
    if n == "stop":
        return player.stop()
    if n == "seek":
        return player.seek(p.get("pos", 0))
    if n == "volume":
        return player.set_volume(p.get("value", 50))
    if n == "rate":
        return player.set_rate(p.get("value", 1.0))
    if n == "quit":
        return "bye"
    raise RuntimeError("未知命令: %s" % n)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def _json(self, obj, code=200):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Headers", "*")
        self.end_headers()
        self.wfile.write(body)

    def do_OPTIONS(self):
        self.send_response(204)
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Headers", "*")
        self.send_header("Access-Control-Allow-Methods", "POST, GET, OPTIONS")
        self.end_headers()

    def do_GET(self):
        if self.path.split("?")[0] in ("/status", "/"):
            self._json(STATUS)
        else:
            self._json({"ok": False, "error": "not found"}, 404)

    def do_POST(self):
        route = self.path.split("?")[0].strip("/")
        length = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(length) if length else b""
        try:
            payload = json.loads(raw.decode("utf-8")) if raw else {}
        except Exception:
            payload = {}

        if route not in ("play", "queue", "append", "pause", "resume", "toggle", "stop", "seek",
                         "volume", "rate", "quit"):
            self._json({"ok": False, "error": "unknown endpoint"}, 404)
            return

        cmd = Cmd(route, payload)
        CMDS.put(cmd)
        self._json(cmd.wait())


def port_busy():
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.settimeout(0.5)
    try:
        return s.connect_ex((HOST, PORT)) == 0
    finally:
        s.close()


def _watch_parent():
    """控制条一关（哪怕是任务管理器强杀）就自己退，别留个后台服务继续出声"""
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


def main():
    threading.Thread(target=_watch_parent, daemon=True).start()
    if port_busy():
        print("player_service already running on %s:%d" % (HOST, PORT))
        return 0

    pythoncom.CoInitialize()
    player = Player()

    server = ThreadingHTTPServer((HOST, PORT), Handler)
    server.daemon_threads = True
    t = threading.Thread(target=server.serve_forever, daemon=True)
    t.start()

    running = True
    last_refresh = 0.0
    try:
        while running:
            pythoncom.PumpWaitingMessages()
            try:
                cmd = CMDS.get(timeout=0.05)
                try:
                    res = handle(player, cmd)
                    if cmd.name == "quit":
                        running = False
                    cmd.result = res
                except Exception as e:
                    cmd.error = str(e)
                finally:
                    cmd.done.set()
            except queue.Empty:
                pass

            now = time.time()
            if now - last_refresh >= 0.12:
                player.refresh()
                last_refresh = now
    except KeyboardInterrupt:
        pass
    finally:
        try:
            server.shutdown()
        except Exception:
            pass
        pythoncom.CoUninitialize()
    return 0


if __name__ == "__main__":
    sys.exit(main())
