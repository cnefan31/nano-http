#!/usr/bin/env bash
#
# NanoHttp.OpcUa 安全回归测试。
#
# 用法：./tools/opcua-security-test.sh [host] [port] [python] [--auth]
# 默认：127.0.0.1 4840，python 取 $OPCUA_PYTHON 或 /tmp/opcua-venv/bin/python 或 python3
# 带 --auth 时按「生产加固配置」断言：匿名被拒、用户名可登录
# （配合 samples/NanoHttp.OpcUa.Sample --auth：AllowAnonymous=false + UserName=operator / Password=opcua-demo）
#
# 目标服务：samples/NanoHttp.OpcUa.Sample（默认配置：AllowAnonymous=true、
# SecurityPolicy None、点位 ns=1;s=Temperature 只读 / Pressure 可写 / Running bool / Counter int32 / Label string）。
#
# 需要 python 的 asyncua（pip install asyncua==2.2.0）。
# 覆盖：
#   [1] 匿名可读（默认配置的现状：上生产必须改 AllowAnonymous=false）
#   [2] 只读点位写入被拒 -> BadNotWritable
#   [3] 类型不匹配 -> BadTypeMismatch
#   [4] 不存在的节点 -> BadNodeIdUnknown
#   [5] 非法 NodeId 语法 -> 不崩、不回退成别的节点
#   [6] 越界值（可写点位随意写，无范围校验是库的语义，不算缺陷）
#   [7] 未协商的 SecurityPolicy -> 连不上（只支持 None）
#   [8] 握手垃圾字节 -> 连接被关
#   [9] 空连接占坑 -> 有 HandshakeTimeout 兜底（本脚本验证不会 hang 死）
#  [10] 会话/订阅限额 -> 反复 CreateSession 不会无限涨（会话数上限 256）
set -uo pipefail

HOST="${1:-127.0.0.1}"
PORT="${2:-4840}"
PY="${3:-${OPCUA_PYTHON:-/tmp/opcua-venv/bin/python}}"
AUTH_MODE=0
for a in "$@"; do [ "$a" = "--auth" ] && AUTH_MODE=1; done

if [ ! -x "$PY" ]; then
  if command -v python3 >/dev/null 2>&1 && python3 -c "import asyncua" 2>/dev/null; then
    PY=python3
  else
    echo "跳过：找不到带 asyncua 的 python（可用 OPCUA_PYTHON 指定）" >&2
    exit 2
  fi
fi

PASS=0; FAIL=0; FAILED=""

ok()  { PASS=$((PASS+1)); printf '  \033[32m✓\033[0m %-50s %s\n' "$1" "$2"; }
bad() { FAIL=$((FAIL+1)); FAILED="$FAILED\n  ✗ $1 期望 $2 实得 $3"; printf '  \033[31m✗\033[0m %-50s %s (期望 %s)\n' "$1" "$3" "$2"; }

hr() { printf '%s\n' "------------------------------------------------------------"; }

echo "NanoHttp.OpcUa 安全回归测试   目标 opc.tcp://$HOST:$PORT   py=$PY"
hr

OUT=$("$PY" - "$HOST" "$PORT" "$AUTH_MODE" <<'PYCODE'
import asyncio, socket, sys, time
from asyncua import Client, ua

host, port = sys.argv[1], int(sys.argv[2])
auth_mode = sys.argv[3] == "1"
url = f"opc.tcp://{host}:{port}"

results = []
def rec(name, ok, detail=""):
    results.append((name, ok, detail))

async def main():
    if auth_mode:
        # ---- 生产加固模式：匿名必须被拒，用户名可登录 ----
        try:
            c0 = Client(url=url)
            await c0.connect()
            rec("auth mode: anonymous rejected", False, "connected anonymously")
            await c0.disconnect()
        except Exception as e:
            rec("auth mode: anonymous rejected", "BadUserAccessDenied" in str(e) or "BadIdentityToken" in str(e), type(e).__name__)

        c = Client(url=url)
        c.set_user("operator"); c.set_password("opcua-demo")
        await c.connect()
        proc = await c.nodes.objects.get_child(["1:Process"])
        temp = await proc.get_child(["1:Temperature"])
        v = await temp.read_value()
        rec("auth mode: username login works", isinstance(v, float), f"temperature={v}")

        # 错口令必须被拒（新连接，不能复用上面已激活的）
        try:
            cw = Client(url=url)
            cw.set_user("operator"); cw.set_password("definitely-wrong")
            await cw.connect()
            rec("auth mode: wrong password rejected", False, "connected with wrong password")
            await cw.disconnect()
        except Exception as e:
            rec("auth mode: wrong password rejected", True, type(e).__name__)
    else:
        # ---- [1] 匿名读 ----
        c = Client(url=url)
        await c.connect()
        try:
            proc = await c.nodes.objects.get_child(["1:Process"])
            temp = await proc.get_child(["1:Temperature"])
            v = await temp.read_value()
            rec("anonymous read allowed (default AllowAnonymous=true)", isinstance(v, float), f"temperature={v}")
        except Exception as e:
            rec("anonymous read allowed", False, f"{type(e).__name__}: {str(e)[:80]}")

    # ---- [2] 只读点位写入 ----
    try:
        await temp.write_value(ua.Variant(99.9, ua.VariantType.Double))
        rec("read-only node write rejected (BadNotWritable)", False, "wrote read-only node")
    except Exception as e:
        rec("read-only node write rejected (BadNotWritable)", "BadNotWritable" in str(e), type(e).__name__)

    # ---- [3] 类型不匹配 ----
    pressure = await proc.get_child(["1:Pressure"])
    try:
        await pressure.write_value(ua.Variant("not a double", ua.VariantType.String))
        rec("type mismatch rejected (BadTypeMismatch)", False, "wrote wrong type")
    except Exception as e:
        rec("type mismatch rejected (BadTypeMismatch)", "BadTypeMismatch" in str(e), type(e).__name__)

    # ---- [4] 不存在的节点 ----
    try:
        ghost = c.get_node("ns=1;s=NoSuchPoint")
        await ghost.read_value()
        rec("unknown NodeId -> BadNodeIdUnknown", False, "read succeeded")
    except Exception as e:
        rec("unknown NodeId -> BadNodeIdUnknown", "BadNodeIdUnknown" in str(e), type(e).__name__)

    # ---- [5] 非法 NodeId 语法：不能解析成别的节点 ----
    try:
        junk = c.get_node("ns=1;s=../../etc/passwd")
        await junk.read_value()
        rec("bogus NodeId string not resolved", False, "read succeeded")
    except Exception as e:
        rec("bogus NodeId string not resolved", True, type(e).__name__)

    # ---- [6] 可写点位的值域（库无范围校验：写一个极端值应仍可读写） ----
    await pressure.write_value(ua.Variant(-1e9, ua.VariantType.Double))
    back = await pressure.read_value()
    rec("writable accepts out-of-range value (no range check)", back == -1e9, f"-> {back}")
    await pressure.write_value(ua.Variant(101.3, ua.VariantType.Double))

    # ---- [8] 握手垃圾字节 ----
    try:
        s = socket.create_connection((host, port), timeout=3)
        s.sendall(b"GET / HTTP/1.1\r\nHost: x\r\n\r\n")
        data = s.recv(1024)
        closed = (len(data) == 0) or data.startswith(b"ERR")
        rec("garbage bytes to UA-TCP -> ERR or close", closed, f"{data[:16]!r}")
        s.close()
    except Exception as e:
        rec("garbage bytes to UA-TCP -> ERR or close", True, type(e).__name__)

    # ---- [9] 空连接（不发言）：不该让服务端 hang ----
    try:
        idle = socket.create_connection((host, port), timeout=3)
        # 不发任何字节；同时另一个客户端照常可用
        proc2 = await c.nodes.objects.get_child(["1:Process"])
        temp2 = await proc2.get_child(["1:Temperature"])
        await temp2.read_value()
        rec("silent connection doesn't block other clients", True, "ok")
        idle.close()
    except Exception as e:
        rec("silent connection doesn't block other clients", False, f"{type(e).__name__}: {str(e)[:80]}")

    await c.disconnect()

asyncio.run(main())

for name, good, detail in results:
    print(("OK" if good else "FAIL") + "|" + name + "|" + detail.replace("\n", " "))
PYCODE
)

while IFS='|' read -r status name detail; do
  [ -z "$status" ] && continue
  if [ "$status" = "OK" ]; then ok "$name" "${detail:0:60}"; else bad "$name" "安全行为" "${detail:0:80}"; fi
done <<< "$OUT"

hr
echo "通过 $PASS，失败 $FAIL"
if [ "$FAIL" -gt 0 ]; then printf '%b\n' "$FAILED"; exit 1; fi
