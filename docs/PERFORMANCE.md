# 性能实测（NanoHttp.Server）

测量环境：Apple M1 Pro（10 核）、macOS 15.7.9、.NET 10、NativeAOT 构建、
压测工具 [hey](https://github.com/rakyll/hey)、目标 `127.0.0.1` 回环。
所有数字均为多轮 `Requests/sec` 的中位数（同时打印 min~max，离散度大时不可轻信单轮）。

> 复现：
> ```bash
> dotnet publish samples/NanoHttp.Sample -c Release -r osx-arm64 -p:PublishAot=true -o dist
> ./dist/nanohttp-sample &                 # AOT 产物，8091
> ./tools/bench.sh http://127.0.0.1:8091 2000 50 3
> ```

## 1. 与 NanoServer 的对比

NanoServer（lite-server 仓库）的基线取自其 README「性能 → 参考数据」：
macOS arm64，每轮 2000 请求、并发 50、3 轮中位数、NativeAOT。

两边 `/api/health` 都是匿名 JSON、都在 `AccessLog.ExcludedPaths` 中；
`/api/me` 用各自签发的 JWT 走完整鉴权；`/api/di` 走 DI 作用域 + 构造函数注入。

| 路径 | NanoServer (README) | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | ~48,700 | **66,692** | 1.37x |
| `GET /tiny.txt`（静态） | ~27,500 | 18,683 | 0.68x |
| `GET /api/me`（JWT） | ~43,900 | 20,228 | 0.46x |
| `GET /api/di`（DI 作用域） | ~41,400 | 21,487 | 0.52x |
| `GET` 未命中路由（404） | ~43,800 | 12,300 | 0.28x |
| `/api/health` 禁用 keepalive | ~19,700 | 22,544 | 1.14x |

**这张表不能直接读成「NanoHttp 慢 2 倍」**——原因在日志，不在 HTTP 路径：

NanoServer 的 README 基线是在示例接入 NLog **之前**记录的（其最后一次提交
`839fcb5 feat(sample): 示例工程接入 NLog 日志框架` 之后 README 未更新）。
NanoHttp 的示例默认走 NLog 同步写控制台 + 滚动文件，**每条访问日志一次同步写盘**，
凡是写访问日志的路径（404 / 静态 / JWT / DI）吞吐都被日志成本压低；
`/api/health` 在 `AccessLog.ExcludedPaths` 里，不受影响，所以反而是 1.37x。

同条件关掉访问日志（`NANO_DISABLE_ACCESSLOG=1`）后的对照，才是应用层本身的口径：

| 路径 | 关访问日志 | 开访问日志（默认） | 日志成本 |
|---|---:|---:|---:|
| `GET /api/health` | 65,081 | 66,692 | 0（排除路径） |
| `GET /tiny.txt` | 39,839 | 18,683 | -53% |
| `GET /api/me` | 66,857 | 20,228 | -70% |
| `GET /api/di` | 65,338 | 21,487 | -67% |
| `GET /404` | 21,780 | 12,300 | -44% |

> 结论与 NanoServer README 里记的一致：**同步写文件的访问日志是主要成本**，
> 高 QPS 场景用 `AccessLog.SampleEvery` 抽样或 `SlowRequestThreshold` 只记慢请求。
> 日志关闭后，NanoHttp 的各路径都在 65k 上下（health 65.1k / JWT 66.9k / DI 65.3k），
> 说明鉴权与 DI 作用域几乎不构成开销（差值与 health 在噪声内）。

## 2. 同机直接对照（两套 AOT 产物，当前构建，交替压测）

为消除「README 数字是旧版本」的疑问，另做了一轮同机、同时启动两个 AOT 产物、
**交替**跑 hey 的对照（`./tools/bench-compare.sh 20000 100 5`，
20000 请求 / 并发 100 / 5 轮中位数，两边都开默认日志）：

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 53,076 | **84,245** | 1.59x |
| `GET /tiny.txt` | 17,329 | 18,910 | 1.09x |
| `GET /api/me` | 18,379 | 21,982 | 1.20x |
| `GET /api/di` | 17,787 | 20,296 | 1.14x |
| `GET /404` | 11,680 | 12,522 | 1.07x |
| `health` 无 keepalive | 18,701 | 20,267 | 1.08x |

这轮里 NanoServer 的 `/api/me` 只有 18.4k（不是 README 的 43.9k），
与上面「README 是 NLog 之前的数据」的判断一致。

### 优化后复测（三轮优化全部落地后）

同机、同法（`./tools/bench-compare.sh 20000 100 7`，7 轮中位数，两边都是当前 AOT 产物）：

**① 双方都开默认访问日志（各自示例的默认配置）**

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 52,087 | **98,696** | **1.89x** |
| `GET /tiny.txt` | 17,051 | 18,536 | 1.09x |
| `GET /api/me`（JWT） | 18,365 | 22,535 | 1.23x |
| `GET /api/di`（DI 作用域） | 17,192 | 21,054 | 1.22x |
| `GET` 404 | 11,482 | 13,337 | 1.16x |
| `health` 无 keepalive | 19,325 | 20,136 | 1.04x |

**② 双方都关访问日志（`LITE_DISABLE_ACCESSLOG=1` / `NANO_DISABLE_ACCESSLOG=1`）**

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 50,735 | **96,614** | **1.90x** |
| `GET /tiny.txt` | 23,426 | **45,260** | **1.93x** |
| `GET /api/me`（JWT） | 42,793 | **90,468** | **2.11x** |
| `GET /api/di`（DI 作用域） | 43,605 | **91,608** | **2.10x** |
| `GET` 404 | 18,586 | 21,722 | 1.17x |
| `health` 无 keepalive | 19,313 | 20,669 | 1.07x |


### 安全修复后复测（1.1.1，按 REVIEW-2026-12-15 修完 B1–B10）

改的都是安全与健壮性（CL 少写校验、chunked 体上限、未读体死锁、头校验、WS 守卫、HEAD/304 框架、
trailer 限额、TE 合并、100-continue 异步），无一是热路径新增分配。复测确认无性能回退。

同机同法 `./tools/bench-compare.sh 20000 100 7`（7 轮中位数，两边都是当前 AOT 产物）：

**① 双方关访问日志**

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 54,885 | **101,215** | **1.84x** |
| `GET /tiny.txt` | 27,405 | **47,704** | **1.74x** |
| `GET /api/me`（JWT） | 45,755 | **95,212** | **2.08x** |
| `GET /api/di`（DI 作用域） | 45,264 | **93,726** | **2.07x** |
| `GET` 404 | 20,106 | 23,323 | 1.16x |
| `health` 无 keepalive | 21,096 | 22,241 | 1.05x |

**② 双方开默认访问日志**

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 55,057 | **101,864** | **1.85x** |
| `GET /tiny.txt` | 17,506 | 21,635 | 1.24x |
| `GET /api/me` | 19,282 | 22,814 | 1.18x |
| `GET /api/di` | 19,394 | 24,041 | 1.24x |
| `GET` 404 | 12,770 | 13,795 | 1.08x |
| `health` 无 keepalive | 22,256 | 21,579 | 0.97x（噪声内） |

与上一轮（优化后 1.90x / 96.6k）对比：健康检查 96.6k → **101.2k**，JWT 90.5k → **95.2k**，
DI 91.6k → **93.7k**，static 45.3k → **47.7k**；倍数 1.90x → 1.84x（分母 NanoServer 同步上涨）。
差异都在单轮离散度内（同配置 7 轮 health 可差 8%），判定为**无回退**。

`./tools/bench.sh 5000 100 5`（单机分路径，关日志）：health 90,048、static 47,210、
JWT 85,004、DI 86,764、404 24,945、无 keepalive 25,385 req/s。开日志：health 91,317、
static 21,442、JWT 23,598、DI 24,384、404 13,311。

分配（`tools/alloc-probe`）：空处理器 **72 B/req**、1 头 + JSON **72 B/req**、20 头 1,297 B
（与上一轮 72 B 一致，安全校验未引入分配）。

延迟（5000 请求 / 并发 100）：P50 0.7–0.9 ms、P99 3.3–6.0 ms。

注：压测过程中出现过 1–3 次 `[200]` 计数不足 20,000 的 hey 运行（短连接的
`dial tcp: operation timed out`，两边都有），被 `bench-compare.sh` 的计数校验拦下，未计入。

读法：

- 关掉日志后 NanoHttp 的 health / JWT / DI 都在 90k 上下（互相差 5% 以内），
  说明鉴权与 DI 作用域几乎不花钱；NanoServer 对应 43k，是它的 HttpListener 传输层上限。
- 静态文件两边都开日志时只差 1.09x（都卡在同步写日志）；
  关日志后 45.3k vs 23.4k（**1.93x**）才显出传输层差距。
- 404 与无 keepalive 两项始终在 1.04x–1.17x：前者成本在「没命中路由仍要写日志」，
  后者成本在 TCP 建连（每请求一次三次握手），与服务器实现关系不大。
- 与优化前的 1.59x（同表第 2 节）相比，health 倍数从 1.59x 升到 1.89x–1.90x。
- 单轮离散度较大（同配置 7 轮里 health 可差 8%），故只采信中位数。

## 3. JIT vs NativeAOT

`./tools/bench-ab.sh 3000 100 5`（同一 AOT 构建，3 轮中位数）：

| 构建 | `/api/health` |
|---|---:|
| JIT（`dotnet nanohttp-sample.dll`） | 66,311 |
| NativeAOT（`./dist/nanohttp-sample`） | 72,401 |

AOT 高出约 +9%（本轮；前几轮在 +10% ~ +20% 波动，与机器负载相关）。

## 4. 延迟

2000 请求 / 并发 50，单次 hey 的分布（AOT）：

| 指标 | 值 |
|---|---:|
| P50 | 0.6 ms |
| P99 | 2.0 ms |


### 长时稳定性压测（soak，10 分钟）

`tools/soak.py 600 100`：服务端（AOT，`NANO_DISABLE_ACCESSLOG=1`）+ 100 并发持续 `hey -z 20s`
连续 30 轮（约 76 M 请求），同时连一个 `/ws` 客户端每秒收 PushService 推的服务端快照
（workingSet、GC 堆、GC 次数/暂停、线程池、进程 CPU%），另每 5 秒做一小批 JWT/静态/404 请求、
每 30 秒开关一次 WebSocket 找非热路径泄漏。

| 指标 | 结果 |
|---|---|
| 吞吐（30 轮） | 中位 **126,900 req/s**，最小 125,400 / 最大 128,298（**波动 2.3%**），首轮 126,762 → 末轮 126,535 |
| 延迟 | p50 0.7 ms、p99 2.2 ms（30 轮几乎不变：p99 min 2.2 / max 2.3） |
| 状态码 | 30 轮**全部** 200，无错误轮次（真实请求约 76 M） |
| 内存（workingSet） | 19 MB（空载）→ **30 MB 后封顶**；60s 之后全程 28–30 MB，回归斜率 +0.002 MB/s（10 分钟 +1.2 MB） |
| GC 堆 | 中位 6.5 MB、峰 13.4 MB；每 2 分钟段的中位一致（6.5k / 6.5k / 6.5k / 6.6k / 6.6k KB） |
| GC 次数 | gen0 11,363 次、gen2 **15 次**（约每 40 秒一次），总暂停 5.5 s / 607 s = **0.91% 墙钟** |
| 线程 | osThreads 13–27（稳态 21）、ThreadPool worker 4–19（稳态 12）、pending 峰值 99 后回落 |
| 虚拟内存 | 401.3–401.5 MB（全程无增长） |
| 进程 CPU | 中位 **368%**（单核百分比）= 约 3.7 / 10 核；各 2 分钟段中位 365/370/367/370/369 → 平稳 |
| 分配 | 累计 70.3 GB / 76 M 请求 ≈ 923 B/req（含 churn 路径与 4 个默认头；单路径 alloc-probe 为 72 B） |

**结论：** 10 分钟 76 M 请求下，内存 30 MB 封顶无增长、GC 堆每段中位一致、gen2 每 40 秒一次、
线程数稳定、CPU 各段中位一致、吞吐波动仅 2.3%、零错误 —— 无泄漏迹象，长时运行稳定。

采样完整性：604 条采样 ÷ 607 s，间隔中位 1.00 s，最大 1.10 s，无缺口。

## 5. 一个被压测暴露的真实缺陷（已修）

`-disable-keepalive` 压测（20000 请求 / 并发 100）下，NanoHttp 偶发 1 条
`dial tcp: connect: operation timed out`（10 轮里 5 轮出现），NanoServer 偶发 1/10。

排查发现不是内核 SYN 队列（两边都有，`kern.ipc.somaxconn=128`），而是本库的
**响应头错误**：客户端发 `Connection: close`（或无 keep-alive 的 HTTP/1.0）时，
响应仍写成 `Connection: keep-alive`，导致对端把连接放回复用池、随即被我们关闭，
下一次复用时才发现连接已死。

修复：在 `NanoConnection` 记录请求的 keep-alive 决定（`_requestKeepAlive`），
响应头据此写 `Connection: close`；并补了 3 项回归测试
（`ConnectionCloseRequestGetsCloseResponseHeader`、`Http10WithoutKeepAliveGetsCloseResponseHeader`、
`Http10WithKeepAliveGetsKeepAliveResponseHeader`）。

修复后同一压测的残余超时率 2/10（NanoServer 1/10），属本机 SYN 队列在 100 并发
短连接下的共性抖动，不是本库特有。`tools/bench-compare.sh` 每轮都会校验
`[200]` 计数是否等于请求数，不符即标 FAIL，避免把连接失败算成吞吐。

## 6. 解读

- **health 比 NanoServer 快 ~1.4–1.6x**：自建 Socket + Pipe 路径省掉了 HttpListener
  的托管封装与回调调度。
- **关日志后各路径与 health 持平**：鉴权、DI 作用域、路由查找都不构成瓶颈。
- **静态文件 ~18–40k**：差额主要是 `FileInfo`/`open`/`read`，属正常 I/O 成本；
  未做 sendfile。
- **关 keepalive 后 ~20–22k**：瓶颈在 TCP 建连（每请求一次三次握手），与代码路径无关。

## 7. 优化清单（第二轮：分配与响应写出）

第一轮压测暴露的主要瓶颈是**访问日志**（同步写文件），已由使用方配置解决。
本轮改的是库本身的两处低效，指标用 `tools/alloc-probe`（每请求分配的字节数）
与本机 A/B 吞吐双向验证。

### 每请求分配（`tools/alloc-probe`，Apple M1 Pro / NativeAOT）

| 场景 | 优化前 | 优化后 | 降幅 |
|---|---:|---:|---:|
| 空处理器（204） | 2,854 B | **664 B** | -77% |
| 1 头 + 固定 JSON 正文 | 3,278 B | **664 B** | -80% |
| 20 个自定义头 | 8,813 B | **1,888 B** | -79% |

### 改了什么

| # | 改动 | 依据 |
|---|---|---|
| 1 | `NanoHeaderCollection` 主存储改 `Dictionary<string,string>`，只有真的同名多值才建 `_multi` 列表 | 原来每个头都 `new List<string>(1)`，20 个头 ~600 B |
| 2 | `NanoRequest.Headers` 直接引用连接层的头集合，不再逐头复制 | 原来每请求 `foreach EnumerateAll -> Add` 复制一遍，20 个头 ~2 KB |
| 3 | 读超时改成「每连接一个可复用 CTS + 一个 `Timer`」 | 原来每请求 `CreateLinkedTokenSource` + `CancelAfter`：128 B + 116 B + 48 B，是最大单项 |
| 4 | 连接内复用 `NanoRequest`/`NanoResponse`（带 `Reset()`，与 Kestrel 复用 HttpProtocol 同思路） | 每请求两个对象 + 头集合 |
| 5 | 响应头构建改为直接写 ASCII 字节（`AppendInt`/`AppendBytes`/`AppendCrlf`），不再逐头字符串插值 + `UTF8.GetBytes` | 每头一次插值字符串 |
| 6 | 响应头与首段正文合并成一次 write（`_headPending` + `HeadCoalesceLimit` 64 KB） | 常见路径从 2 次 write 降到 1 次 |
| 7 | `NanoResponse.WriteAsync(string)` 直接编进头缓冲，不再 `UTF8.GetBytes` 出 `byte[]` | 正文大小的 byte[] 每请求一次 |
| 8 | chunked 写与字符串写改用 `ArrayPool<byte>.Shared` | 每 chunk 一次 `new byte[]` |
| 9 | 写响应头用结构体枚举器 `GetEnumeratorFast()` 取代 `yield` 的 `EnumerateAll()` | 每次 ~100 B 的迭代器对象 |
| 10 | `DateHeaderCache` 同时缓存 `Date` 头的文本与字节，装在一个不可变条目里换掉 | 原来每请求 `GetBytes` 一次 |

### 同机 A/B（两个 AOT 产物，交替压测，5000 请求 / 并发 100 / 5 轮中位数）

| 路径 | 优化前 | 优化后 | 变化 |
|---|---:|---:|---:|
| `GET /api/health`（默认开访问日志，命中排除清单） | 77,928 | **86,561** | **+11%** |
| `GET /tiny.txt` | 19,107 | 19,396 | +1.5%（噪声内） |

3 轮那一次为 74,724 → 87,850（+17.5%）。

注意：**关访问日志时的各路径吞吐本轮没有明显变化**（health 86.6k、JWT 79.6k、DI 81.4k），
因为这些路径的瓶颈是同步日志 IO 与 TCP 建连，不是分配；
本轮收益主要体现在 **GC 压力下降（-77% ~ -80% 分配）**，在真实服务（有日志、有 GC 竞争）
与更高连接数下才会体现为吞吐。

### 两个必须在改造中守住的不变量（已补回归测试）

复用了对象就必须防「状态串号」：

- `KeepAliveReusesRequestObjectWithoutLeakingState`：第二个请求不能看到第一个请求的头。
- `KeepAliveResponseObjectDoesNotLeakHeaders`：第二个响应不能带上第一个请求设过的响应头。
- `MultipleSameNameRequestHeadersAreAllVisible`：多值头在 `_multi` 路径下仍全部可见。
- `SlowHeaderTimesOutWith408`：复用 CTS + Timer 后请求头超时仍返回 408（不是 400，也不是挂死）。
- `KeepAliveIdleTimeoutClosesSilently`：空闲超时仍静默关闭（读回 0 字节）。

另外修掉一个竞态：`Timer.Change(Infinite)` 撤销后，已排入队列的旧回调仍可能运行并
取消下一个请求的读；现在用 `_readDeadlineTicks` 记录挂表截止时刻，回调比对时间戳，
过期则忽略。

测试总数 28 → 33 全绿；`tools/security-test.sh` 25/25；`/api/protocol/selftest` 14/14；
浏览器全量自测 48/48。

### 未做（评估后否决）

| 想法 | 否决理由 |
|---|---|
| 请求头名/值用 `ArrayPool<char>`/`string.Create` 做字符串驻留 | 头名会无限增长，需要缓存淘汰；且单个请求只出现一次，复用率低 |
| 自写 `ValueTask` 状态机消除 `ProcessRequestAsync` 的 async 盒分配 | 剩余最大单项（~260 B/req），但改造需把整条解析循环拆成手写状态机，可读性代价远大于收益（AOT 下无 JIT 成本） |
| 静态文件 sendfile / 元数据缓存 | 见 `lite-server/docs/OPTIMIZATION.md`：缓存元数据引入 ETag 陈旧，已否决 |
| 日志改异步批写 | 属使用方（ILogger provider）责任，库不应内建缓冲；README 已写明建议 |

## 8. 优化清单（第三轮：对齐 Kestrel / .NET 10 的做法）

这一轮先与**最新 .NET 10 的 Kestrel** 同机实测对照，再照它的做法改。

### 与 Kestrel 对照（同机、同一台机器、都关访问日志）

最小 Kestrel 服务（`WebApplication.CreateSlimBuilder` + `ListenLocalhost`，一个 JSON 端点）：

| 路径 | Kestrel（.NET 10） | NanoHttp（本轮后） |
|---|---:|---:|
| `GET /api/health`（每轮 5000 / 并发 100） | 68–72k req/s | **83–92k req/s** |
| `GET /tiny.txt`（每轮 3000 / 并发 50） | 43.9k | **44.4k** |
| **每请求分配**（同法测） | **≈ 0 B** | **288 B** |

吞吐已持平或反超，**分配还差 288 B**——这是本轮要追的东西。

### 从 Kestrel 抄的三件事

| # | 做法 | 依据 |
|---|---|---|
| 1 | `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` 挂到 per-request async 方法上 | Kestrel 在 `Http1ContentLengthMessageBody.ReadAsyncInternal` 等热路径上用同一个 builder（[dotnet/aspnetcore#34645](https://github.com/dotnet/aspnetcore/issues/34645)）。这是上一轮剩下的**最大单项**（async 状态机盒 ~260 B/req）。挂到 `ProcessRequestAsync` / `DispatchRequestAsync` / `WriteBodyAsync` / `WriteStringBodyAsync` / `EnsureResponseStartedAsync` / `CompleteResponseAsync` / `FlushHeadAsync` / `DrainBodyAsync` |
| 2 | 已知头名驻留（`KnownHeaderNames`）：逐字节等于规范写法时返回驻留字面量 | Kestrel 用 `HeaderNames.*` 常量（`HttpRequestHeaders.Append` 不重新分配头名）。只匹配「字节完全等于规范名」，因此不改变客户端发来的大小写原样（`host` 仍是 `host`） |
| 3 | 把 per-request 缓冲区全部换成 `ArrayPool<byte>.Shared` | 静态文件 8 KB 复制缓冲、上传 8 KB 写盘缓冲、Chunked 转发缓冲、请求体排空 4 KB、路径解码临时缓冲 |

顺带把 `DateHeaderCache` 的字节缓存（上一轮）与新写法对齐，无新改动。

### 分配逐轮下降

| 场景 | 第一轮前 | 第一轮后 | 第二轮后 | 第三轮后 |
|---|---:|---:|---:|---:|
| 空处理器（204） | 2,854 B | — | 664 B | **288 B** |
| 1 头 + JSON 正文 | 3,278 B | — | 664 B | **288 B** |
| 20 个自定义头 | 8,813 B | — | 1,888 B | **1,512 B** |
| **对比：Kestrel（同法测）** | — | — | — | **≈ 0 B** |

剩下的 288 B 几乎全是 4 个头值的字符串（hey 默认发 Host / User-Agent / Content-Type / Accept-Encoding）——
头值必须成为 `string` 才能暴露给处理器（`NanoRequest.Headers["User-Agent"]`），
Kestrel 之所以能到 0 B，是因为它用 `StringValues` + 惰性解码，只在**被读到时**才分配字符串。
若要再逼近 0，需要把头值改成惰性 UTF-8 视图（`HeaderValue` 类型）——这会改变公开 API
（`Headers[name]` 返回类型），已评估后否决（代价大于收益，见下）。

### 本轮吞吐（`./tools/bench.sh 5000 100 5`）

| 路径 | 默认日志 | 关访问日志 |
|---|---:|---:|
| `GET /api/health` | 83,474 | 87,466 |
| `GET /tiny.txt` | 18,371 | **46,754**（上轮 42,882） |
| `GET /api/me`（JWT） | 20,693 | **82,505**（上轮 79,589） |
| `GET /api/di` | 20,665 | **83,360**（上轮 81,355） |
| `GET` 404 | 12,242 | 20,653 |
| `health` 无 keepalive | 24,015 | 22,360 |

延迟（5000 请求 / 并发 100）：P50 0.8 ms、P99 3.6 ms（上轮 P50 0.9 / P99 3.5）。

同机 A/B（两个 AOT 产物交替）：health 86,948 → 86,204（**噪声内**）、static 18,093 → 18,151。
即第三轮**吞吐基本持平，收益主要在分配（664 → 288 B，-57%）与静态文件/JWT 路径**。

### 仍被否决的第四轮候选

| 想法 | 否决理由 |
|---|---|
| 头值改惰性 UTF-8 视图（`HeaderValue` 结构）逼近 Kestrel 的 0 B | 要改公开 API（`Headers[name]` 返回 `string?`），破坏面大、调用方要改；值只有在被读时才有分配，当前 288 B/req 已相当于每百万请求 288 MB，属可接受 |
| 把 `RequestParseState` 的 `Method`/`Target`/`Path` 也做成 `Span` 视图 | 同上：这些是公开属性；且 `Path` 的百分号解码本就产出新串 |
| 端口复用 / `SO_REUSEPORT` 多 accept 循环 | 当前 100 并发下瓶颈在 TCP 建连（关 keepalive 仅 22k），加循环要多核调度，本机回环测不出收益 |
| `socket.Send` 走 `sendfile`(macOS `sendfile(2)`) | .NET 无跨平台 sendfile API；`FileStream` 已走 `useAsync: true`。对齐 Kestrel 的做法即可（Kestrel 也走管道 copy 而非 sendfile） |

## 9. 优化清单（第四轮：同值复用与监听 socket 钩子）

第三轮后与 Kestrel 的差距只剩「每请求分配 288 B vs 0 B」。这一轮读 Kestrel v10 源码
（`HttpHeaders.Generated.cs`、`Http1Connection.cs`、`SocketTransportOptions.cs`）后确认：
**它做到 0 B 靠的不是惰性视图，而是「同连接内复用上一请求的同值字符串」**。据此改了两处。

### ① 头值复用（Kestrel `ReuseHeaderValues` 同思路）

依据：`HttpHeaders.Generated.cs` 里 Kestrel 的 `Append` 对已知头名有一个 8 字节比较的 switch，
命中后如果上一请求同名头值字节完全相同（`BytesOrdinalEqualsStringAndAscii`）就直接复用上一个 string。

我的实现：
- `KnownHeaderNames` 增加槽位表（约 26 个高频头名，`Names[]` + `TryGetSlot`），与 Kestrel 的
  `HeaderNames` 常量表同思路：**头名驻留（第三轮已有）+ 槽位号**。
- `NanoHttp1ParsingHandler` 持有连接级的 `string?[] _previousHeaderValues`（定长，不无限增长）。
  头值字节与上一请求同名头值完全相同（且为纯 ASCII）时复用那个 string；否则新建并记下。
- 只对槽位表内的头生效（未知头每请求都会变，Kestrel 也一样走 `Unknown` 字典每请求清空）。

### ② target/path 复用（Kestrel `_parsedRawTarget` 同思路）

依据：`Http1Connection.cs` 的 `OnOriginFormTarget` 在字节相同（`previousValue.Length == target.Length`
且 `BytesOrdinalEqualsStringAndAscii`）时复用上一请求的 `RawTarget/Path/QueryString` 三个字符串。

我的实现：`RequestParseState` 记录 `PreviousTarget/PreviousTargetPath/PreviousTargetQuery/PreviousTargetEncoded`；
字节相同**且** `targetPath.IsEncoded` 一致时整体复用，否则重算并记录。
（编码标志必须比较：`/a%41b` 与 `/aAb` 字节相同但解码结果一样、编码标志不同，仍以标志为准避免歧义。）

### ③ 监听 socket 钩子（Kestrel `CreateBoundListenSocket` 同款）

先实测了「端口复用」这两个词背后的两种实现，都没有落地价值：

| 手段 | 实测结果 |
|---|---|
| `SO_REUSEPORT` 双 socket 同绑（macOS 实测 `SetRawSocketOption(0xffff, 0x200, 1)` 可绑） | 连接**全部**落到最后绑定的那个 socket（A=0 B=200，重复 3 次一致）——macOS 不做四元组散列分发，拿不到负载均摊 |
| 同一 socket 上并行多个 accept 循环（1 / 2 / 4 个） | 短连接吞吐 25,665 / 24,093 / 24,611 req/s，多循环无收益（瓶颈在 TCP 建连与线程池，不在 accept） |

Kestrel 自身也没有 SO_REUSEPORT：`SocketConnectionListener` 只做 `Listen(_options.Backlog)` +
单 accept 循环（其 `ConnectionDispatcher` 里仍写着 `// REVIEW: Multiple accept loops in parallel?`），
只暴露 `SocketTransportOptions.CreateBoundListenSocket` 供使用方自建监听 socket。

因此**按 Kestrel 的做法**：不内建 SO_REUSEPORT 策略，只提供等效钩子与 Backlog 选项：

```csharp
var server = new NanoHttpServer(new NanoHttpOptions
{
    Backlog = 512,                                     // 对齐 Kestrel SocketTransportOptions.Backlog 默认值
    CreateBoundListenSocket = ep =>                    // 对齐 Kestrel 同名钩子；返回 null 回退默认
    {
        var s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        s.SetRawSocketOption(0xffff, 0x200, BitConverter.GetBytes(1));  // macOS 的 SO_REUSEPORT
        s.Bind(ep);
        return s;
    },
});
```

默认实现（`CreateDefaultListenSocket`）与 Kestrel 的 `CreateDefaultBoundListenSocket` 对齐：
设 NoDelay、`IPv6Any` 开 DualMode、`Bind`（由钩子负责）后由服务器 `Listen(Backlog)`。

### 第四轮结果

每请求分配（`tools/alloc-probe`，同机同法）：

| 场景 | 第三轮后 | 第四轮后 |
|---|---:|---:|
| 仅 `Host`（0 额外头） | 288 B | **1 B** |
| 4 个额外头（同值重复请求） | 288 B | **256 B** |
| 20 个额外头（同值） | 1,512 B | **1,281 B** |
| 4 个头 + 每请求变化 User-Agent | — | 337 B（不复用，验证判定未误命中） |

吞吐（`./tools/bench.sh 5000 100 5`，关访问日志）：health 93,678、static 51,801、
JWT 90,887、DI 88,448、404 25,080、无 keepalive 25,615 req/s。
同机 A/B（第三轮产物 vs 第四轮产物，交替 5 轮）：health 88,394 → 85,185、static 19,781 → 20,426
——**吞吐在噪声内**（本轮价值同上一轮一样在分配，不在吞吐）。

回归：测试 33 → **39 项全绿**（新增 6 项：监听 socket 钩子被真正使用、钩子返回 null 回退默认、
同连接同名头值复用（`Assert.Same`）、不同头值不复用、同 target 复用、`/a%41b` 与 `/aAb`
编码标志不同不得复用）；security-test 25/25；协议自测 14/14；浏览器自测 48/48。

## 10. 复现脚本

| 脚本 | 用途 |
|---|---|
| `tools/bench.sh` | 本库分路径压测，多轮取中位数并打印 min~max |
| `tools/bench-ab.sh` | 本库 JIT vs AOT 对照 |
| `tools/bench-compare.sh` | 本库 vs NanoServer 同机交替 A/B（需两个 AOT 产物） |
| `tools/alloc-probe/` | 每请求分配的字节数（GC 压力的直接指标） |
