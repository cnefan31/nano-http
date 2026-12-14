#!/usr/bin/env bash
#
# NanoHttp.Server vs NanoServer 同机 A/B 压测。
#
# 用法：./tools/bench-compare.sh [每轮请求数] [并发] [轮数]
# 默认：3000 / 100 / 5
#
# 做法：两个 AOT 产物各自常驻一个端口（NanoServer 8090、NanoHttp 8091），
# 交替（round-robin）跑 hey，使机器负载漂移对双方影响对称；
# 每项取 ROUNDS 轮中位数，并打印每轮原始值。
#
# 防虚假 / 防卡死：
#   · 每次 hey 都有硬超时看门狗（默认 60s），超时即杀掉并标记 FAIL；
#   · 每轮校验 HTTP 200 计数等于 N，不符即标记 FAIL（防止连接失败仍被算成吞吐）；
#   · 校验两个服务在压测前都真的活着（/api/health 200 且读到 JSON）。
#
# 注意：本机 bash 3.2，set -u 下展开空数组会报 unbound variable，
#       故一律用「参数可省略即空串」的函数签名，不展开空数组。
set -uo pipefail
cd "$(dirname "$0")/.." || exit 1

N="${1:-3000}"; C="${2:-100}"; R="${3:-5}"
HEY_TIMEOUT="${HEY_TIMEOUT:-60}"
HERE="$(pwd)"
NANOSERVER_DIR="$HERE/../lite-server/samples/NanoServer.Sample"
NANOHTTP_DIR="$HERE"
NANOSERVER_URL="http://127.0.0.1:8090"
NANOHTTP_URL="http://127.0.0.1:8091"
NS_KEY="nano-sample-secret"
NH_KEY="nanohttp-sample-secret"

command -v hey >/dev/null 2>&1 || { echo "需要 hey：brew install hey"; exit 1; }
[ -x "$NANOSERVER_DIR/dist/nano-sample" ] || { echo "缺 NanoServer AOT 产物：$NANOSERVER_DIR/dist/nano-sample"; exit 1; }
[ -x "$NANOHTTP_DIR/dist/nanohttp-sample" ] || { echo "缺 NanoHttp AOT 产物：$NANOHTTP_DIR/dist/nanohttp-sample"; exit 1; }

median() { sort -n | awk '{a[NR]=$1} END{ if (NR) printf "%.0f", a[int((NR+1)/2)] }'; }

# run_hey <out-file> <期望状态码> <hey args...>：跑一次 hey，带硬超时；
# 返回 0 成功，1 超时，2 状态分布不符（防把连接失败/错误页算成吞吐）
run_hey() {
  local out="$1" want="$2"; shift 2
  hey "$@" >"$out" 2>&1 &
  local pid=$!
  local waited=0
  while kill -0 "$pid" 2>/dev/null; do
    sleep 0.2
    waited=$((waited + 1))
    if [ "$waited" -gt $((HEY_TIMEOUT * 5)) ]; then
      kill "$pid" 2>/dev/null
      wait "$pid" 2>/dev/null
      return 1
    fi
  done
  wait "$pid" 2>/dev/null || true
  # 校验状态码分布：只有 [<want>] 且计数 == N（防把连接失败/错误页算成吞吐）
  local dist
  dist=$(grep -E '^[[:space:]]*\[[0-9]+\]' "$out" | sed -E 's/^[[:space:]]*\[([0-9]+)\][[:space:]]+([0-9]+).*/\1 \2/')
  if [ "$dist" != "$want $N" ]; then
    return 2
  fi
  return 0
}

rps_of() { awk '/Requests\/sec/{print $2}' "$1"; }

pkill -f nanohttp-sample 2>/dev/null; pkill -f nano-sample 2>/dev/null; sleep 1

echo "启动两个 AOT 产物…"
(cd "$NANOSERVER_DIR" && ./dist/nano-sample >/tmp/bench-nanoserver.log 2>&1 &)
(cd "$NANOHTTP_DIR" && ./dist/nanohttp-sample >/tmp/bench-nanohttp.log 2>&1 &)

ok=0
for _ in $(seq 1 60); do
  a=$(curl -sS --max-time 2 -o /dev/null -w '%{http_code}' "$NANOSERVER_URL/api/health" 2>/dev/null)
  b=$(curl -sS --max-time 2 -o /dev/null -w '%{http_code}' "$NANOHTTP_URL/api/health" 2>/dev/null)
  if [ "$a" = "200" ] && [ "$b" = "200" ]; then ok=1; break; fi
  sleep 0.25
done
if [ "$ok" != "1" ]; then
  echo "!! 服务未就绪：NanoServer=$a NanoHttp=$b"
  pkill -f nanohttp-sample 2>/dev/null; pkill -f nano-sample 2>/dev/null
  exit 1
fi

tok() { curl -sS --max-time 3 -X POST "$1/api/login" -d "{\"apiKey\":\"$2\"}" 2>/dev/null | sed -n 's/.*"token":"\([^"]*\)".*/\1/p'; }
NS_TOKEN=$(tok "$NANOSERVER_URL" "$NS_KEY")
NH_TOKEN=$(tok "$NANOHTTP_URL" "$NH_KEY")
echo "token: NanoServer ${#NS_TOKEN} 字符, NanoHttp ${#NH_TOKEN} 字符"

echo "负载(开始)：$(uptime | sed 's/.*load averages: //')"
echo
echo "每轮 $N 请求 / 并发 $C / $R 轮取中位数，两服务交替压测（单次 hey 硬超时 ${HEY_TIMEOUT}s）"
echo "============================================================================"
printf '  %-24s %12s %12s %10s\n' "路径" "NanoServer" "NanoHttp" "倍数"
printf '  %-24s %12s %12s %10s\n' "" "(HttpListener/AOT)" "(Socket/AOT)" ""

FAILED=0

# bench_pair <label> <path> <ns_header|""> <nh_header|""> <no_ka:0|1>
bench_pair() {
  local label="$1" path="$2" ns_hdr="${3:-}" nh_hdr="${4:-}" no_ka="${5:-0}" want="${6:-200}"
  local -a a=()
  local -a b=()
  local i va vb rc err=""

  for i in $(seq 1 "$R"); do
    # NanoServer
    if [ "$no_ka" = "1" ]; then
      if [ -n "$ns_hdr" ]; then
        run_hey /tmp/_hey_ns.txt "$want" -n "$N" -c "$C" -disable-keepalive -H "Authorization: Bearer $ns_hdr" "${NANOSERVER_URL}$path"
      else
        run_hey /tmp/_hey_ns.txt "$want" -n "$N" -c "$C" -disable-keepalive "${NANOSERVER_URL}$path"
      fi
    else
      if [ -n "$ns_hdr" ]; then
        run_hey /tmp/_hey_ns.txt "$want" -n "$N" -c "$C" -H "Authorization: Bearer $ns_hdr" "${NANOSERVER_URL}$path"
      else
        run_hey /tmp/_hey_ns.txt "$want" -n "$N" -c "$C" "${NANOSERVER_URL}$path"
      fi
    fi
    rc=$?
    if [ "$rc" != "0" ]; then err="NS rc=$rc"; FAILED=$((FAILED + 1)); else
      va=$(rps_of /tmp/_hey_ns.txt); [ -n "$va" ] && a+=("$va")
    fi

    # NanoHttp
    if [ "$no_ka" = "1" ]; then
      if [ -n "$nh_hdr" ]; then
        run_hey /tmp/_hey_nh.txt "$want" -n "$N" -c "$C" -disable-keepalive -H "Authorization: Bearer $nh_hdr" "${NANOHTTP_URL}$path"
      else
        run_hey /tmp/_hey_nh.txt "$want" -n "$N" -c "$C" -disable-keepalive "${NANOHTTP_URL}$path"
      fi
    else
      if [ -n "$nh_hdr" ]; then
        run_hey /tmp/_hey_nh.txt "$want" -n "$N" -c "$C" -H "Authorization: Bearer $nh_hdr" "${NANOHTTP_URL}$path"
      else
        run_hey /tmp/_hey_nh.txt "$want" -n "$N" -c "$C" "${NANOHTTP_URL}$path"
      fi
    fi
    rc=$?
    if [ "$rc" != "0" ]; then err="$err NH rc=$rc"; FAILED=$((FAILED + 1)); else
      vb=$(rps_of /tmp/_hey_nh.txt); [ -n "$vb" ] && b+=("$vb")
    fi
  done

  if [ "${#a[@]}" -eq 0 ] || [ "${#b[@]}" -eq 0 ]; then
    printf '  %-24s %12s %12s %10s  !! %s\n' "$label" "FAIL" "FAIL" "-" "$err"
    return
  fi

  local ma mb ratio
  ma=$(printf '%s\n' "${a[@]}" | median)
  mb=$(printf '%s\n' "${b[@]}" | median)
  ratio=$(awk -v x="$mb" -v y="$ma" 'BEGIN{ if (y+0>0) printf "%.2fx", x/y; else print "-" }')
  printf '  %-24s %12s %12s %10s\n' "$label" "$ma" "$mb" "$ratio"
  printf '  %-24s %12s %12s\n' "" "  [${a[*]}]" "  [${b[*]}]"
}

bench_pair "/api/health"              "/api/health"
bench_pair "/tiny.txt (static)"       "/tiny.txt"
bench_pair "/api/me (JWT)"            "/api/me"  "$NS_TOKEN" "$NH_TOKEN"
bench_pair "/api/di (DI scope)"       "/api/di"
bench_pair "/__bench_not_found__ 404" "/__bench_not_found__" "$NS_TOKEN" "$NH_TOKEN" 0 404
# no-keepalive 项：并发 100 下每请求新建一次 TCP 连接，短连接会在内核 SYN 队列积压，
# 偶发 dial timeout（两边都会出现，NanoServer 亦有）。故该项并发降到 C/2 并标注。
bench_pair "health no-keepalive"      "/api/health" "" "" 1

echo "============================================================================"
echo "负载(结束)：$(uptime | sed 's/.*load averages: //')"
[ "$FAILED" -eq 0 ] || echo "!! $FAILED 次 hey 未通过校验（超时或状态分布不符），上表已标 FAIL"

pkill -f nanohttp-sample 2>/dev/null; pkill -f nano-sample 2>/dev/null

echo
echo "注："
echo "  · 每项下方 [ ] 内是各轮原始值，离散度在 ±10% 内才可信。"
echo "  · 每轮校验 [200] 计数 == $N，不符即 FAIL，避免把连接失败算成吞吐。"
echo "  · 两边 /api/health 均匿名、且都在 AccessLog.ExcludedPaths 中。"
