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

## 7. 复现脚本

| 脚本 | 用途 |
|---|---|
| `tools/bench.sh` | 本库分路径压测，多轮取中位数并打印 min~max |
| `tools/bench-ab.sh` | 本库 JIT vs AOT 对照 |
| `tools/bench-compare.sh` | 本库 vs NanoServer 同机交替 A/B（需两个 AOT 产物） |
