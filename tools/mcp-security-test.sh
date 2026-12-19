#!/usr/bin/env bash
#
# NanoHttp.Mcp 安全回归测试。
#
# 用法：./tools/mcp-security-test.sh [host] [port] [path]
# 默认：127.0.0.1 8092 /mcp
#
# 目标服务：以默认配置运行的 MCP 端点（无鉴权中间件、AllowedOrigins=null、
# EnableSessions=false、EnableSubscriptions=true），即 samples/NanoHttp.Mcp.Sample --http 8092。
#
# 覆盖：Origin 校验（DNS 重绑定）、Accept 协商、畸形 JSON-RPC、请求体上限、
# 会话伪造、JSON-RPC 越权（未知方法）、批量请求拒收、SSE 长连接（未启用时 405/406）、
# 头部校验（2026-07-28 信封时代）、路径穿越与隐藏端点。
set -uo pipefail

HOST="${1:-127.0.0.1}"
PORT="${2:-8092}"
MCP_PATH="${3:-/mcp}"
BASE="http://$HOST:$PORT"
URL="$BASE$MCP_PATH"

PASS=0; FAIL=0; FAILED=""

ok()   { PASS=$((PASS+1)); printf '  \033[32m✓\033[0m %-52s %s\n' "$1" "$2"; }
bad()  { FAIL=$((FAIL+1)); FAILED="$FAILED\n  ✗ $1 期望 $2 实得 $3"; printf '  \033[31m✗\033[0m %-52s %s (期望 %s)\n' "$1" "$3" "$2"; }

# post <名称> <期望状态> <body> [额外 curl 参数...]
post() {
  local name="$1" want="$2" body="$3"; shift 3
  local got
  got=$(curl -sS -o /tmp/mcp-sec-body.txt -w '%{http_code}' --max-time 10 \
        -X POST "$URL" -H 'Content-Type: application/json' \
        -H 'Accept: application/json, text/event-stream' \
        --data-binary "$body" "$@" 2>/dev/null)
  if [ "$got" = "$want" ]; then ok "$name" "$got"; else bad "$name" "$want" "$got"; fi
}

# post_body <名称> <期望状态> <期望子串> <body> [额外 curl 参数...]
post_body() {
  local name="$1" want="$2" needle="$3" body="$4"; shift 4
  local got
  got=$(curl -sS -o /tmp/mcp-sec-body.txt -w '%{http_code}' --max-time 10 \
        -X POST "$URL" -H 'Content-Type: application/json' \
        -H 'Accept: application/json, text/event-stream' \
        --data-binary "$body" "$@" 2>/dev/null)
  if [ "$got" = "$want" ] && grep -qF -- "$needle" /tmp/mcp-sec-body.txt 2>/dev/null; then
    ok "$name" "$got"
  else
    bad "$name" "$want + $needle" "$got $(head -c 120 /tmp/mcp-sec-body.txt 2>/dev/null)"
  fi
}

hr() { printf '%s\n' "------------------------------------------------------------"; }

echo "NanoHttp.Mcp 安全回归测试   目标 $URL"
hr

PING='{"jsonrpc":"2.0","id":1,"method":"ping","params":{}}'
TOOLS='{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'

echo "[1] Origin 校验（DNS 重绑定）"
post "无 Origin -> 200"        200 "$PING"
post "本机 Origin -> 200"      200 "$PING" -H 'Origin: http://localhost:3000'
post "127.0.0.1 Origin -> 200" 200 "$PING" -H 'Origin: http://127.0.0.1:9999'
post "外部 Origin -> 403"      403 "$PING" -H 'Origin: https://evil.example'
post "null Origin -> 403"      403 "$PING" -H 'Origin: null'
post "子域伪造 Origin -> 403"   403 "$PING" -H 'Origin: http://localhost.evil.example'

echo "[2] Accept 协商与 Content-Type"
got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 10 -X POST "$URL" \
      -H 'Content-Type: application/json' -H 'Accept: text/plain' \
      --data-binary "$PING" 2>/dev/null)
if [ "$got" = "406" ]; then ok "Accept 只写 text/plain -> 406" "$got"; else bad "Accept 只写 text/plain" "406" "$got"; fi
got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 10 -X POST "$URL" \
      -H 'Content-Type: application/json' -H 'Accept: */*' \
      --data-binary "$PING" 2>/dev/null)
if [ "$got" = "200" ]; then ok "Accept */* -> 200" "$got"; else bad "Accept */*" "200" "$got"; fi

echo "[3] 畸形 JSON-RPC"
post_body "空请求体 -> 400 + -32600"     400 '-32600' ''
post_body "非法 JSON -> 400 + -32700"  400 '-32700' '{bad'
post_body "批量数组 -> 400"             400 '-32600' '[{"jsonrpc":"2.0","id":1,"method":"ping","params":{}}]'
post_body "未知方法 -> -32601"          200 '-32601' '{"jsonrpc":"2.0","id":1,"method":"no/such","params":{}}'
post_body "无 jsonrpc 字段 -> 400"      400 '-32600' '{"id":1,"method":"ping","params":{}}'
post_body "200 层嵌套 -> 400"          400 '-32700' "$(python3 -c 'print("{\"a\":"*200 + "1" + "}"*200)')"

echo "[4] 请求体上限（默认 4 MB）"
python3 -c 'print("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"x\":\"" + "a"*4300000 + "\"}}")' > /tmp/mcp-sec-big.json
got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 20 -X POST "$URL" \
      -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
      --data-binary @/tmp/mcp-sec-big.json 2>/dev/null)
rm -f /tmp/mcp-sec-big.json
if [ "$got" = "413" ]; then ok "4.3 MB 请求体 -> 413" "$got"; else bad "4.3 MB 请求体" "413" "$got"; fi

echo "[5] 会话伪造（无状态模式下不该有会话）"
post "带伪造 Mcp-Session-Id -> 404" 404 "$PING" -H 'Mcp-Session-Id: deadbeefdeadbeefdeadbeefdeadbeef'
post "带空 Mcp-Session-Id -> 200"   200 "$PING" -H 'Mcp-Session-Id: '

echo "[6] 2026-07-28 信封时代头校验"
post_body "协议版本头 + 缺 _meta -> 400" 400 '-32602' "$TOOLS" \
    -H 'MCP-Protocol-Version: 2026-07-28' -H 'Mcp-Method: tools/list' -H 'Mcp-Name: tools/list'
post "无协议版本头 -> 200（走握手时代）" 200 "$TOOLS"

echo "[7] 长连接（EnableSubscriptions=true 时）"
got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 5 -X GET "$URL" \
      -H 'Accept: application/json' 2>/dev/null)
if [ "$got" = "406" ]; then ok "GET 缺 text/event-stream -> 406" "$got"; else bad "GET 缺 text/event-stream" "406" "$got"; fi

echo "[8] 路径与探测"
got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 10 "$BASE/../etc/passwd" --path-as-is 2>/dev/null)
case "$got" in 404|400) ok "路径穿越 -> 404" "$got";; *) bad "路径穿越" "404" "$got";; esac
got=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 10 -X PUT "$URL" \
      -H 'Content-Type: application/json' --data-binary "$PING" 2>/dev/null)
if [ "$got" = "405" ]; then ok "PUT 未注册方法 -> 405" "$got"; else bad "PUT 未注册方法" "405" "$got"; fi

hr
echo "通过 $PASS，失败 $FAIL"
if [ "$FAIL" -gt 0 ]; then printf '%b\n' "$FAILED"; exit 1; fi
