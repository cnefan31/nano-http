#!/usr/bin/env python3
"""NanoHttp.OpcUa 长时间稳定性压测（soak）。

对 samples/NanoHttp.OpcUa.Sample 持续做读写 + 订阅，同时每秒采样服务端进程内存，
找「跑久了会不会涨」的泄漏；结束打印吞吐 / 错误 / 内存斜率。

用法：
    python3 tools/opcua-soak.py [seconds] [clients] [outfile]
    python3 tools/opcua-soak.py 120 8 /tmp/soak/opcua.jsonl

默认：120 秒、8 个客户端、输出 /tmp/soak/opcua.jsonl。
前置：示例服务在 4840 端口运行（dotnet run --project samples/NanoHttp.OpcUa.Sample）。
依赖：asyncua（pip install asyncua==2.2.0）；可用 OPCUA_PYTHON 指定解释器。
"""
import asyncio
import json
import os
import re
import subprocess
import sys
import time

PORT = int(os.environ.get("OPCUA_PORT", "4840"))
URL = f"opc.tcp://127.0.0.1:{PORT}"
DURATION = int(sys.argv[1]) if len(sys.argv) > 1 else 120
CLIENTS = int(sys.argv[2]) if len(sys.argv) > 2 else 8
OUT = sys.argv[3] if len(sys.argv) > 3 else "/tmp/soak/opcua.jsonl"

try:
    from asyncua import Client, ua
except ImportError:
    print("缺少 asyncua（pip install asyncua==2.2.0）", file=sys.stderr)
    sys.exit(2)

stats = {"ops": 0, "errors": 0, "notifications": 0, "writes": 0}
errors_seen: dict[str, int] = {}


def note_error(e: Exception) -> None:
    stats["errors"] += 1
    key = type(e).__name__
    errors_seen[key] = errors_seen.get(key, 0) + 1


def server_rss_kb() -> int:
    """找 nanohttp-opcua-sample 进程的 RSS（KB）。找不到返回 0。"""
    try:
        out = subprocess.run(
            ["ps", "-axo", "pid=,rss=,comm="], capture_output=True, text=True, timeout=10).stdout
    except Exception:
        return 0
    for line in out.splitlines():
        parts = line.split(None, 2)
        if len(parts) < 3:
            continue
        if "nanohttp-opcua-sample" in parts[2] or "nanohttp-opcua-sample" in line:
            try:
                return int(parts[1])
            except ValueError:
                return 0
    return 0


async def worker(index: int, stop: asyncio.Event, samples: list) -> None:
    """一个客户端：连上 → 反复读 / 写 → 断 → 重连（验证重连也不漏资源）。"""
    while not stop.is_set():
        try:
            async with Client(url=URL) as c:
                proc = await c.nodes.objects.get_child(["1:Process"])
                temp = await proc.get_child(["1:Temperature"])
                pressure = await proc.get_child(["1:Pressure"])
                for i in range(200):
                    if stop.is_set():
                        break
                    v = await temp.read_value()
                    stats["ops"] += 1
                    if not isinstance(v, float):
                        note_error(TypeError(f"temperature 不是 double: {v!r}"))
                    if i % 3 == 0:
                        await pressure.write_value(ua.Variant(100.0 + (i % 10), ua.VariantType.Double))
                        stats["ops"] += 1
                        stats["writes"] += 1
                await c.disconnect()
        except Exception as e:
            note_error(e)
            await asyncio.sleep(0.5)


async def subscriber(index: int, stop: asyncio.Event, samples: list) -> None:
    """一个订阅客户端：订阅 Temperature，统计收到的通知数。"""
    class Handler:
        def datachange_notification(self, node, val, data):
            stats["notifications"] += 1

    while not stop.is_set():
        try:
            async with Client(url=URL) as c:
                proc = await c.nodes.objects.get_child(["1:Process"])
                temp = await proc.get_child(["1:Temperature"])
                sub = await c.create_subscription(200, Handler())
                await sub.subscribe_data_change(temp)
                while not stop.is_set():
                    await asyncio.sleep(1)
                await sub.delete()
        except Exception as e:
            note_error(e)
            await asyncio.sleep(0.5)


async def main() -> None:
    os.makedirs(os.path.dirname(OUT) or ".", exist_ok=True)
    stop = asyncio.Event()
    samples: list[dict] = []

    base_rss = server_rss_kb()
    t0 = time.time()
    tasks = [asyncio.create_task(worker(i, stop, samples)) for i in range(CLIENTS)]
    subs = [asyncio.create_task(subscriber(i, stop, samples)) for i in range(max(1, CLIENTS // 4))]

    with open(OUT, "w", encoding="utf-8") as f:
        while time.time() - t0 < DURATION:
            await asyncio.sleep(1)
            rss = server_rss_kb()
            row = {
                "t": round(time.time() - t0, 1),
                "rssKb": rss,
                "ops": stats["ops"],
                "writes": stats["writes"],
                "notifications": stats["notifications"],
                "errors": stats["errors"],
            }
            samples.append(row)
            f.write(json.dumps(row) + "\n")
            f.flush()

    stop.set()
    for t in tasks + subs:
        t.cancel()
    await asyncio.gather(*tasks, *subs, return_exceptions=True)

    elapsed = time.time() - t0
    last = samples[-1] if samples else {}
    first_rss = next((s["rssKb"] for s in samples if s["rssKb"] > 0), base_rss)
    last_rss = last.get("rssKb", 0)
    print(f"时长 {elapsed:.0f}s  客户端 {CLIENTS}  订阅客户端 {max(1, CLIENTS // 4)}")
    print(f"总操作 {stats['ops']}（写 {stats['writes']}）· {stats['ops'] / elapsed:.0f} ops/s"
          f" · 订阅通知 {stats['notifications']} · 错误 {stats['errors']}")
    if errors_seen:
        print("错误分布：", json.dumps(errors_seen, ensure_ascii=False))
    if first_rss and last_rss:
        print(f"服务端 RSS：起 {first_rss / 1024:.1f} MB → 终 {last_rss / 1024:.1f} MB"
              f"（+{(last_rss - first_rss) / 1024:.1f} MB）")
    else:
        print("服务端 RSS：未采到（ps 不可用；jsonl 里 rssKb 为 0）")
    print("采样：" + OUT)


if __name__ == "__main__":
    asyncio.run(main())
