# alloc-probe

测「服务端每请求分配多少字节」的小工具。分配量是 GC 压力的直接来源，
比吞吐更稳定（吞吐受机器负载影响大），适合做逐次改动的回归指标。

## 用法

```bash
export DOTNET_CLI_HOME=<repo root>/.dotnet-home    # 本沙盒需要；本机一般不需要
dotnet build tools/alloc-probe/alloc-probe.csproj -c Release -o /tmp/alloc-probe
(/tmp/alloc-probe/alloc-probe 18000 2000 empty > /tmp/probe.log 2>&1 &)
# 等它打印 ready，再用 hey 从外部发压（必须外部发压：测的是服务端自己的分配）
hey -n 20000 -c 1 -q 5000 http://127.0.0.1:8099/x
```

`scenario`：

| 值 | 处理器行为 |
|---|---|
| `empty` | 204 无正文 |
| `body` | `Content-Length` + `res.Body.WriteAsync(byte[])` |
| `string` | `res.WriteJsonAsync(string)`（走零 byte[] 分配路径） |

带 20 个自定义头：给 hey 加 `-H "X-H0: value0" ... -H "X-H16: value16"`。

## 实测（Apple M1 Pro / macOS / NativeAOT / .NET 10）

| 场景 | 优化前 | 优化后 |
|---|---:|---:|
| `empty`（空处理器） | 2,854 B/req | **664** |
| `body`（1 头 + 固定 JSON） | 3,278 B/req | **664** |
| `string`（`WriteJsonAsync`） | — | **664** |
| 20 个自定义头 | 8,813 B/req | **1,888** |

20 头那行的剩余分配基本就是头名/头值字符串本身（协议解析必须产出字符串）。
