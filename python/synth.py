#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
分段并发合成 + 拼接
------------------------------------------------------------------
把长文本按句子切成若干段，同时向微软语音服务请求，各自生成 mp3，
去掉每段自带的 ID3 标签后按字节拼接成一个完整 mp3。

同音色同参数下各段编码一致，帧直接拼接可以被播放器正确识别。
并发把总耗时从「段数 × 单段耗时」压到「最慢那一段 + 拼接」。

要点：
- 每次运行使用独立的临时目录，多个合成任务同时跑不会互相踩文件
- 每完成一段就把进度写进 --state 指定的 json，界面可以显示「合成中 12/66」
"""
import argparse
import asyncio
import json
import os
import re
import shutil
import sys
import tempfile
import time

try:
    import edge_tts
except ImportError:
    print(json.dumps({"ok": False, "error": "edge_tts 未安装"}, ensure_ascii=False))
    sys.exit(1)


def write_state(path, obj):
    """原子写状态文件，界面轮询这个文件拿进度"""
    if not path:
        return
    try:
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(obj, f, ensure_ascii=False)
        os.replace(tmp, path)
    except Exception:
        pass


def split_text(text, max_len=600, min_len=60):
    """按句末标点切分，控制每段长度"""
    text = (text or "").strip()
    if not text:
        return []

    pieces = re.split(r'(?<=[。！？!?；;…\n])', text)
    chunks = []
    cur = ""

    for p in pieces:
        if not p:
            continue
        # 单句本身超长，硬切
        while len(p) > max_len:
            chunks.append(p[:max_len])
            p = p[max_len:]
        if len(cur) + len(p) <= max_len:
            cur += p
        else:
            if cur:
                chunks.append(cur)
            cur = p
    if cur:
        chunks.append(cur)

    # 太短的片段并到前一段，避免请求碎成很多小包
    merged = []
    for c in chunks:
        if merged and len(merged[-1]) < min_len:
            merged[-1] += c
        else:
            merged.append(c)

    return [c for c in merged if c.strip()]


def split_first(chunk, target=70):
    """把第一段再拆细一点：只要第一句合成完就能开口，
    后面的大段再慢慢补，首播延迟能压到一秒级别。"""
    chunk = (chunk or "").strip()
    if len(chunk) <= target:
        return [chunk]
    pieces = re.split(r"(?<=[。！？!?；;…])", chunk)
    head = ""
    for p in pieces:
        if not p:
            continue
        if len(head) + len(p) > target * 2 and head:
            break
        head += p
        if len(head) >= target // 2:
            break
    if not head:
        head = chunk[:target]
    if len(head) >= len(chunk):
        return [chunk]
    rest = chunk[len(head):].strip()
    return [head.strip(), rest] if rest else [head.strip()]


def strip_id3(data):
    """去掉 ID3v2 头与 ID3v1 尾，只留纯音频帧"""
    if len(data) > 10 and data[:3] == b"ID3":
        size = (
            ((data[6] & 0x7F) << 21)
            | ((data[7] & 0x7F) << 14)
            | ((data[8] & 0x7F) << 7)
            | (data[9] & 0x7F)
        )
        data = data[10 + size:]
    if len(data) > 128 and data[-128:-125] == b"TAG":
        data = data[:-128]
    return data


async def synth_one(text, voice, rate, volume, pitch, out_path, sem, proxy, retries=3,
                    timeout=25.0):
    """合成一段。返回 True 表示成功；彻底失败返回 False（由调用方决定怎么兜底）。
    每条请求都带超时：微软接口偶尔会建立连接后长时间无响应，
    没有超时的话整篇会卡死在那一句上，边播边合成也会跟着断掉。"""
    async with sem:
        last_err = None
        for attempt in range(retries):
            try:
                kwargs = {"proxy": proxy} if proxy else {}
                comm = edge_tts.Communicate(
                    text,
                    voice,
                    rate=rate,
                    volume=volume,
                    pitch=pitch,
                    **kwargs
                )
                await asyncio.wait_for(comm.save(out_path), timeout=timeout)
                if os.path.exists(out_path) and os.path.getsize(out_path) > 2000:
                    return True
                last_err = "返回内容过短"
            except asyncio.TimeoutError:
                last_err = "请求超时"
            except Exception as e:
                last_err = str(e)
            if attempt < retries - 1:
                await asyncio.sleep(0.8 * (attempt + 1))
        return False


async def run(args):
    with open(args.input, "r", encoding="utf-8") as f:
        text = f.read()

    chunks = split_text(text, args.max_len, args.min_len)
    if not chunks:
        return {"ok": False, "error": "没有可合成的文字"}

    # 独立临时目录：多个任务同时跑也不会互相删文件
    base = args.tmp or tempfile.gettempdir()
    os.makedirs(base, exist_ok=True)
    tmpdir = tempfile.mkdtemp(prefix="ttsparts_", dir=base)

    # 流式模式：每段合成完就留在磁盘上不删，外面可以边播边等后面的段
    keep_parts = bool(getattr(args, "stream", False))
    if keep_parts and getattr(args, "outdir", ""):
        tmpdir = os.path.abspath(args.outdir)
        os.makedirs(tmpdir, exist_ok=True)

    # 流式模式：把第一段切细，先让第一句出声，别等一大段
    if keep_parts and chunks and len(chunks[0]) > 70:
        chunks = split_first(chunks[0]) + chunks[1:]

    total = len(chunks)
    t0 = time.time()
    write_state(args.state, {"state": "synth", "done": 0, "total": total,
                             "elapsed": 0.0, "file": args.output})
    ready_path = getattr(args, "ready", "") or ""
    abort_path = getattr(args, "abort", "") or ""
    if keep_parts and ready_path:
        write_state(ready_path, {"state": "synth", "total": total, "done": 0,
                                 "ready": [], "elapsed": 0.0, "outdir": tmpdir})

    sem = asyncio.Semaphore(max(1, args.concurrency))
    paths = [os.path.join(tmpdir, "part%03d.mp3" % i) for i in range(total)]
    done_count = 0
    failed = 0
    ready_set = set()
    aborted = {"v": False}
    counter_lock = asyncio.Lock()

    def check_abort():
        if abort_path and os.path.exists(abort_path):
            aborted["v"] = True

    async def worker(idx, chunk):
        nonlocal done_count, failed
        if aborted["v"]:
            return
        ok = await synth_one(chunk, args.voice, args.rate, args.volume, args.pitch,
                             paths[idx], sem, args.proxy)
        if aborted["v"]:
            return
        if not ok:
            failed += 1
            # 留个标记：这一段合成不出来，播放时跳过它继续往下走，别把整篇堵死
            try:
                with open(paths[idx] + ".fail", "w") as f:
                    f.write("failed")
            except Exception:
                pass
        async with counter_lock:
            done_count += 1
            ready_set.add(idx)
            el = round(time.time() - t0, 1)
            write_state(args.state, {"state": "synth", "done": done_count, "total": total,
                                     "elapsed": el, "file": args.output})
            # 流式模式额外写一份「哪些段已经就绪」，外面按顺序取着播放
            if keep_parts and ready_path:
                write_state(ready_path, {"state": "synth", "total": total,
                                         "done": done_count,
                                         "ready": sorted(ready_set),
                                         "elapsed": el, "outdir": tmpdir})
        check_abort()

    try:
        if keep_parts and total > 1:
            # 第一段单独先做，独占带宽，出得最快
            await worker(0, chunks[0])
            await asyncio.gather(*[worker(i, chunks[i]) for i in range(1, total)])
        else:
            await asyncio.gather(*[worker(i, c) for i, c in enumerate(chunks)])
        if aborted["v"]:
            return {"ok": False, "error": "已中止", "aborted": True}
        synth_elapsed = time.time() - t0

        with open(args.output, "wb") as out:
            for p in paths:
                if not os.path.isfile(p):
                    continue          # 这一段彻底失败，跳过，别让整篇打不开
                with open(p, "rb") as f:
                    out.write(strip_id3(f.read()))
        if keep_parts and ready_path:
            write_state(ready_path, {"state": "done", "total": total,
                                     "done": done_count,
                                     "ready": sorted(ready_set),
                                     "elapsed": round(time.time() - t0, 1),
                                     "outdir": tmpdir})
    finally:
        # 流式模式下分段文件还要给播放器用，不能删
        if not keep_parts:
            shutil.rmtree(tmpdir, ignore_errors=True)

    size = os.path.getsize(args.output)
    duration = 0.0
    try:
        from mutagen.mp3 import MP3
        duration = float(MP3(args.output).info.length)
    except Exception:
        duration = size / 6000.0

    return {
        "ok": True,
        "parts": total,
        "failed": failed,
        "bytes": size,
        "duration": round(duration, 2),
        "elapsed": round(synth_elapsed, 2),
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("input")
    ap.add_argument("output")
    ap.add_argument("--voice", default="zh-CN-YunxiNeural")
    ap.add_argument("--rate", default="+0%")
    ap.add_argument("--volume", default="+0%")
    ap.add_argument("--pitch", default="+0Hz")
    ap.add_argument("--max-len", type=int, default=600)
    ap.add_argument("--min-len", type=int, default=60)
    ap.add_argument("--concurrency", type=int, default=8)
    ap.add_argument("--proxy", default="")
    ap.add_argument("--tmp", default="")
    ap.add_argument("--state", default="")
    ap.add_argument("--stream", action="store_true",
                    help="边合成边保留分段文件，供播放器按顺序取用")
    ap.add_argument("--outdir", default="", help="流式模式下的分段输出目录")
    ap.add_argument("--ready", default="", help="流式模式下记录哪些段已就绪的 json")
    ap.add_argument("--abort", default="", help="出现这个文件就中止合成")
    args = ap.parse_args()

    try:
        res = asyncio.run(run(args))
    except Exception as e:
        res = {"ok": False, "error": str(e)}

    print(json.dumps(res, ensure_ascii=False))
    return 0 if res.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main())
