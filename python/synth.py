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


async def synth_one(text, voice, rate, volume, pitch, out_path, sem, proxy, retries=4):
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
                await comm.save(out_path)
                if os.path.exists(out_path) and os.path.getsize(out_path) > 512:
                    return True
                last_err = "返回内容为空"
            except Exception as e:
                last_err = str(e)
            if attempt < retries - 1:
                await asyncio.sleep(1.0 * (attempt + 1))
        raise RuntimeError("合成失败: %s" % last_err)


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

    total = len(chunks)
    t0 = time.time()
    write_state(args.state, {"state": "synth", "done": 0, "total": total,
                             "elapsed": 0.0, "file": args.output})

    sem = asyncio.Semaphore(max(1, args.concurrency))
    paths = [os.path.join(tmpdir, "part%03d.mp3" % i) for i in range(total)]
    done_count = 0
    counter_lock = asyncio.Lock()

    async def worker(idx, chunk):
        nonlocal done_count
        await synth_one(chunk, args.voice, args.rate, args.volume, args.pitch,
                        paths[idx], sem, args.proxy)
        async with counter_lock:
            done_count += 1
            write_state(args.state, {"state": "synth", "done": done_count, "total": total,
                                     "elapsed": round(time.time() - t0, 1),
                                     "file": args.output})

    try:
        await asyncio.gather(*[worker(i, c) for i, c in enumerate(chunks)])
        synth_elapsed = time.time() - t0

        with open(args.output, "wb") as out:
            for p in paths:
                with open(p, "rb") as f:
                    out.write(strip_id3(f.read()))
    finally:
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
    args = ap.parse_args()

    try:
        res = asyncio.run(run(args))
    except Exception as e:
        res = {"ok": False, "error": str(e)}

    print(json.dumps(res, ensure_ascii=False))
    return 0 if res.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main())
