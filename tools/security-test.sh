#!/usr/bin/env bash
#
# NanoHttp.Server 安全回归测试。
#
# 用法：./tools/security-test.sh [host] [port] [api-key]
# 默认：127.0.0.1 8091 nanohttp-sample-secret
#
# 覆盖：畸形请求拒绝（请求行/头/版本/传输编码）、请求走私、路径穿越、
# 隐藏文件、JWT 攻击、CORS 配置、WebSocket 鉴权。
set -uo pipefail

HOST="${1:-127.0.0.1}"
PORT="${2:-8091}"
KEY="${3:-nanohttp-sample-secret}"
BASE="http://$HOST:$PORT"

PASS=0; FAIL=0; FAILED=""

ok()   { PASS=$((PASS+1)); printf '  \033[32m✓\033[0m %-46s %s\n' "$1" "$2"; }
bad()  { FAIL=$((FAIL+1)); FAILED="$FAILED\n  ✗ $1 期望 $2 实得 $3"; printf '  \033[31m✗\033[0m %-46s %s (期望 %s)\n' "$1" "$3" "$2"; }

expect() {
  local name="$1" want="$2"; shift 2
  local got
  got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 10 "$@" 2>/dev/null)
  if [ "$got" = "$want" ]; then ok "$name" "$got"; else bad "$name" "$want" "$got"; fi
}

expect_absent() {
  local name="$1" needle="$2"; shift 2
  if curl -sS --max-time 10 "$@" 2>/dev/null | grep -q "$needle"; then
    bad "$name" "无 $needle" "出现 $needle"
  else
    ok "$name" "未泄露"
  fi
}

# raw <名称> <期望状态> <原始请求字面量>  —— 用 python 走裸 socket 发畸形请求
raw() {
  local name="$1" want="$2" req="$3"
  local got
  got=$(python3 - "$HOST" "$PORT" "$req" <<'PY'
import socket, sys
host, port, req = sys.argv[1], int(sys.argv[2]), sys.argv[3].encode().decode("unicode_escape").encode("latin1")
s = socket.create_connection((host, port), timeout=5)
try:
    s.sendall(req)
    data = s.recv(4096).decode("latin1", "replace")
except Exception:
    data = ""
line = data.split("\r\n", 1)[0]
parts = line.split(" ")
print(parts[1] if len(parts) > 1 else "000")
PY
)
  if [ "$got" = "$want" ]; then ok "$name" "$got"; else bad "$name" "$want" "$got"; fi
}

hr() { printf '%s\n' "------------------------------------------------------------"; }

echo "NanoHttp.Server 安全回归测试   目标 $BASE"
hr

echo "[1] 畸形请求拒绝"
raw "缺少 Host -> 400"           400 'GET /api/health HTTP/1.1\r\n\r\n'
raw "重复 Host -> 400"           400 'GET /api/health HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n'
raw "非法 Host -> 400"           400 'GET /api/health HTTP/1.1\r\nHost: a b\r\n\r\n'
raw "HTTP/2.0 版本 -> 505"       505 'GET /api/health HTTP/2.0\r\nHost: a\r\n\r\n'
raw "非法 Content-Length -> 400" 400 'POST /api/echo HTTP/1.1\r\nHost: a\r\nContent-Length: abc\r\n\r\n'
raw "两个 Content-Length -> 400" 400 'POST /api/echo HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello'
raw "TE 非 chunked -> 400"       400 'POST /api/echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: gzip\r\n\r\n'
raw "obs-fold -> 400"            400 'GET /api/health HTTP/1.1\r\nHost: a\r\nX-T: 1\r\n 2\r\n\r\n'
raw "TLS 握手打到明文 -> 400"     400 '\x16\x03\x01\x02\x00\x01\x00\x01\xfc\x03\x03'
raw "超长请求行 -> 414"          414 "GET /$(python3 -c 'print("a"*9000)') HTTP/1.1\r\nHost: a\r\n\r\n"
raw "超大头总量 -> 431"          431 "GET /api/health HTTP/1.1\r\nHost: a\r\nX-Fill: $(python3 -c 'print("a"*40000)')\r\n\r\n"

echo "[2] 请求走私（CL+TE 冲突 / target 片段）"
raw "TE 末尾非 chunked（走私）-> 400" 400 'POST /api/echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked, gzip\r\n\r\n0\r\n\r\n'
raw "字面量 # 请求 target -> 400（上游 PR #70578）" 400 'GET /api/health#frag HTTP/1.1\r\nHost: a\r\n\r\n'
# CL+TE：原 CL 移到 X-Content-Length，响应带 Connection: close 且不处理管道里的第二个请求（上游 PR #66671）
out=$(python3 - "$HOST" "$PORT" <<'PYEOF'
import socket, sys
s = socket.create_connection((sys.argv[1], int(sys.argv[2])), timeout=5)
s.sendall(b"POST /api/echo HTTP/1.1\r\nHost: a\r\nContent-Length: 999\r\nTransfer-Encoding: chunked\r\nConnection: keep-alive\r\n\r\n2\r\nhi\r\n0\r\n\r\nGET / HTTP/1.1\r\nHost: a\r\n\r\n")
out = b""
s.settimeout(3)
try:
    while True:
        d = s.recv(4096)
        if not d: break
        out += d
except Exception:
    pass
s.close()
txt = out.decode("latin1", "replace")
print("ok" if ("connection: close" in txt.lower() and txt.count("HTTP/1.1 ") == 1) else "bad:" + txt[:80].replace("\r", " "))
PYEOF
)
if [ "$out" = "ok" ]; then ok "CL+TE 后强制 Connection: close（PR #66671）" "close + 无复用"; else bad "CL+TE 后强制 Connection: close" "Connection: close + 1 响应" "$out"; fi

echo "[3] 路径穿越与隐藏文件"
expect "..%2F..%2Fetc%2Fpasswd -> 403/404" 403 --path-as-is "$BASE/..%2F..%2Fetc%2Fpasswd"
expect "%2e%2e%2f 编码点 -> 403/404"        403 --path-as-is "$BASE/%2e%2e%2f%2e%2e%2fetc%2fpasswd"
expect "静态根外文件不可读 -> 401/404"      401 "$BASE/nlog.config"
expect_absent "外部文件不可读" "root:" --path-as-is "$BASE/..%2F..%2F..%2F..%2Fetc%2Fpasswd"

echo "[4] JWT 攻击"
TOKEN=$(curl -sS --max-time 10 -X POST "$BASE/api/login" -d "{\"apiKey\":\"$KEY\"}" 2>/dev/null \
        | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
if [ -n "$TOKEN" ]; then ok "登录取 token" "${TOKEN:0:16}..."; else bad "登录取 token" "非空" "空"; fi
expect "有效 token -> 200"      200 -H "Authorization: Bearer $TOKEN" "$BASE/api/info"
expect "篡改签名 -> 401"         401 -H "Authorization: Bearer ${TOKEN%?}X" "$BASE/api/info"
expect "alg=none -> 401"        401 -H "Authorization: Bearer eyJhbGciOiJub25lIiwidHlwIjoiSldUIn0.eyJzdWIiOiJ4In0." "$BASE/api/info"
expect "伪造签名 -> 401"         401 -H "Authorization: Bearer aaa.bbb.ccc" "$BASE/api/info"
expect "空 token -> 401"         401 "$BASE/api/info"

echo "[5] CORS 配置"
hdr=$(curl -sS --max-time 10 -o /dev/null -D - -H "Origin: https://evil.example" "$BASE/api/health" 2>/dev/null | tr -d '\r')
if echo "$hdr" | grep -qi "access-control-allow-origin"; then
  bad "未授权 Origin 不放行" "无 ACAO 头" "存在 ACAO"
else
  ok "未授权 Origin 不放行" "无 ACAO 头"
fi
hdr=$(curl -sS --max-time 10 -o /dev/null -D - -H "Origin: null" "$BASE/api/health" 2>/dev/null | tr -d '\r')
if echo "$hdr" | grep -qi "access-control-allow-origin"; then
  bad "null Origin 不放行" "无 ACAO 头" "存在 ACAO"
else
  ok "null Origin 不放行" "无 ACAO 头"
fi

echo "[6] WebSocket 鉴权"
got=$(python3 - "$HOST" "$PORT" <<'PY'
import socket, sys
host, port = sys.argv[1], int(sys.argv[2])
s = socket.create_connection((host, port), timeout=5)
s.sendall(b"GET /ws HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n")
data = s.recv(4096).decode("latin1", "replace")
print(data.split(" ", 2)[1] if " " in data else "000")
PY
)
if [ "$got" = "401" ]; then ok "无 token 升级 WebSocket -> 401" "$got"; else bad "无 token 升级 WebSocket" "401" "$got"; fi

hr
echo "通过 $PASS，失败 $FAIL"
if [ "$FAIL" -gt 0 ]; then printf '%b\n' "$FAILED"; exit 1; fi
