# 变更记录

## 1.1.0（2026-12-15）

### 性能：每请求分配 2,854 B → 1 B（-99.9%）

四轮优化全部为内部实现改动，公开 API 语义不变（新增 3 个选项，见下）。

| 轮次 | 主要改动 | 每请求分配（1 头 + JSON） |
|---|---|---:|
| 1.0.0 | — | 3,278 B |
| 第二轮 | 头集合单值主存储、请求头共享不复制、读超时复用 CTS/Timer、请求/响应对象复用、响应头与首段正文合并一次写出、结构体枚举器、Date 头字节缓存 | 664 B |
| 第三轮 | 池化 async 状态机（`PoolingAsyncValueTaskMethodBuilder`，对齐 Kestrel）、已知头名驻留、`ArrayPool` 缓冲 | 288 B |
| 第四轮 | 同连接内同值头复用、同 target 复用（对齐 Kestrel 的 `ReuseHeaderValues` / `_parsedRawTarget`） | 1 B |

同机对照（Apple M1 Pro，NativeAOT，`bench-compare.sh 20000 100`，7 轮中位数，双方关访问日志）：

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 50.7k | 96.6k | 1.90x |
| `GET /tiny.txt` | 23.4k | 45.3k | 1.93x |
| `GET /api/me` | 42.8k | 90.5k | 2.11x |
| `GET /api/di` | 43.6k | 91.6k | 2.10x |

### 修复

- **响应头 `Connection` 与请求不一致**：客户端发 `Connection: close`（或无 keep-alive 的
  HTTP/1.0）时，响应仍回 `Connection: keep-alive`，对端把连接放回复用池后被关闭，
  下次复用失败（`-disable-keepalive` 压测下 10 轮出现 5 次 `dial tcp: operation timed out`）。
  现按请求的 keep-alive 决定写响应头。

### 新增

- `NanoHttpOptions.Backlog`（默认 512，对齐 Kestrel `SocketTransportOptions.Backlog`）。
- `NanoHttpOptions.CreateBoundListenSocket`：自定义监听 socket 工厂（对齐 Kestrel 同名钩子，
  返回 `null` 回退默认）。用于在监听 socket 上设置 `SO_REUSEPORT` 等选项。
- 示例测试台扩充：48 项浏览器自测（30 HTTP 端点 + 1 WebSocket + 14 协议级裸 socket 自测）。
- `tools/bench.sh` / `bench-ab.sh` / `bench-compare.sh` / `alloc-probe` 压测与分配测量脚本。
- `docs/PERFORMANCE.md`：四轮优化依据、实测数据与否决项。

### 上游对齐

- 解析器仍为 Kestrel v10.0.0 的 HTTP/1.1 解析器移植（MIT，见 `NOTICE`）。
- 池化 async 状态机、已知头名驻留、同值头/target 复用、监听 socket 钩子四处均按
  .NET 10 Kestrel 的实现方式对齐（依据源码位置记在 `docs/PERFORMANCE.md`）。

## 1.0.0（2026-12-14）

首个版本：`NanoHttp`（Socket + Pipe 传输、Kestrel 移植解析器）与 `NanoHttp.Server`
（路由、中间件、静态文件、JWT/Token 鉴权、CORS、限流、SSRF 防护、WebSocket Hub、
每请求 DI 作用域、结构化日志、通用主机集成），全部 NativeAOT 兼容。
