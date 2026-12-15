#!/usr/bin/env python3
"""长时间稳定性压测（soak）：持续加压 + 每秒采样服务端指标。

做两件事，同时进行：
  1. 多轮短 `hey -z 20s` 连续加压（每轮记一次吞吐 / p50 / p99 / 状态码分布）；
  2. 连一个 `/ws` 客户端，每秒收一帧 PushService 推的服务端快照
     （workingSet、GC 堆、GC 次数与暂停、线程池、进程 CPU%），落成 JSONL。

另外每 5 秒做一小批非热路径请求（/api/me、/tiny.txt、404）并每 30 秒开关一次
WebSocket，用于发现非热路径上的泄漏。

用法：
    python3 tools/soak.py 600 100 /tmp/soak/long.jsonl     # 10 分钟，100 并发
前置：示例服务在 8091 上运行（本脚本用 /api/login 的固定 apiKey 取 token）。
输出：<outfile>（每秒一条 JSONL）与 <outfile>.rounds（每轮 hey 的摘要 JSON）。
"""
import asyncio, json, re, subprocess, sys, time, urllib.request
import websockets

PORT = 8091
BASE = f"http://127.0.0.1:{PORT}"
DURATION = int(sys.argv[1]) if len(sys.argv) > 1 else 600
CONC = int(sys.argv[2]) if len(sys.argv) > 2 else 100
OUT = sys.argv[3] if len(sys.argv) > 3 else "/tmp/soak/samples.jsonl"
ROUND = 20  # 每轮 hey 持续秒数

T0 = 0.0


def login():
    req = urllib.request.Request(
        f"{BASE}/api/login", data=b'{"apiKey":"nanohttp-sample-secret"}',
        headers={"Content-Type": "application/json"})
    return json.load(urllib.request.urlopen(req))["token"]


async def sampler(ws, samples, stop, rounds):
    while not stop.is_set():
        try:
            raw = await asyncio.wait_for(ws.recv(), timeout=5)
        except Exception:
            return
        d = json.loads(raw)
        p = d.get("payload") or {}
        perf, proc = p.get("perf") or {}, p.get("process") or {}
        samples.append({
            "t": round(time.time() - T0, 1),
            "wsMb": proc.get("workingSetMb"),
            "virtualMb": proc.get("virtualMb"),
            "gcHeapKb": perf.get("gcHeapKb"),
            "allocKb": perf.get("totalAllocatedKb"),
            "gen0": perf.get("gen0Collections"), "gen2": perf.get("gen2Collections"),
            "gcPauseMs": perf.get("gcPauseTotalMs"),
            "tpWorkers": perf.get("threadPoolWorkers"),
            "tpPending": perf.get("threadPoolPending"),
            "cpu%": perf.get("processCpuPercent"),
            "cpuTotalMs": proc.get("cpuTotalMs"),
            "osThreads": proc.get("osThreads"),
            "online": d.get("onlineClients"),
            "uptime": perf.get("uptimeSec"),
            "round": len(rounds),
        })


async def churn(token, stop):
    """每 5 秒做少量非健康路径请求（JWT/静态/404）+ 每 30 秒开/关一次 WS：找非热路径泄漏。"""
    hdr = {"Authorization": f"Bearer {token}"}
    n = 0
    while not stop.is_set():
        for path in ("/api/me", "/tiny.txt", "/_not_found_"):
            try:
                urllib.request.urlopen(urllib.request.Request(BASE + path, headers=hdr), timeout=5).read()
            except Exception:
                pass
        n += 1
        if n % 6 == 0:
            try:
                async with websockets.connect(f"ws://127.0.0.1:{PORT}/ws?token={token}") as s:
                    await asyncio.wait_for(s.recv(), timeout=5)
            except Exception:
                pass
        await asyncio.sleep(5)


def parse_hey(out):
    rps = re.search(r"Requests/sec:\s+([0-9.]+)", out)
    p50 = re.search(r"50%% in ([0-9.]+) secs", out)
    p99 = re.search(r"99%% in ([0-9.]+) secs", out)
    codes = dict(re.findall(r"\[(\d+)\]\s+(\d+) responses", out))
    return {
        "rps": float(rps.group(1)) if rps else 0,
        "p50ms": round(float(p50.group(1)) * 1000, 2) if p50 else None,
        "p99ms": round(float(p99.group(1)) * 1000, 2) if p99 else None,
        "codes": {k: int(v) for k, v in codes.items()},
    }


async def main():
    global T0
    token = login()
    T0 = time.time()
    samples, rounds, stop = [], [], asyncio.Event()

    async with websockets.connect(f"ws://127.0.0.1:{PORT}/ws?token={token}",
                                  max_size=2 ** 22) as ws:
        st = asyncio.create_task(sampler(ws, samples, stop, rounds))
        ch = asyncio.create_task(churn(token, stop))

        n_rounds = max(1, DURATION // ROUND)
        for i in range(n_rounds):
            # 用 asyncio 子进程：阻塞式 subprocess.run 会卡住事件循环，
            # 采样任务那 20 秒里一条都收不到（这正是首版采样 0 条的原因）。
            proc = await asyncio.create_subprocess_exec(
                "hey", "-z", f"{ROUND}s", "-c", str(CONC), f"{BASE}/api/health",
                stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL)
            stdout, _ = await proc.communicate()
            out = stdout.decode("utf-8", "replace")
            r = parse_hey(out)
            r["round"] = i + 1
            r["elapsed"] = round(time.time() - T0, 1)
            rounds.append(r)
            print(f"  round {i+1:2d}  {r['rps']:8.0f} req/s  p50={r['p50ms']}ms p99={r['p99ms']}ms  codes={r['codes']}", flush=True)

        stop.set()
        st.cancel(); ch.cancel()

    with open(OUT, "w", encoding="utf-8") as f:
        for s in samples:
            f.write(json.dumps(s) + "\n")
    with open(OUT + ".rounds", "w", encoding="utf-8") as f:
        json.dump(rounds, f)
    print(f"采样 {len(samples)} 条 → {OUT}；{len(rounds)} 轮 → {OUT}.rounds")


if __name__ == "__main__":
    asyncio.run(main())
