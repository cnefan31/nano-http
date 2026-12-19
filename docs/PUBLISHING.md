# 发布指南

本项目通过 GitHub Actions 自动发布到 NuGet.org。本文说明一次性配置与发布流程。

---

## 一、一次性配置（必须）

本项目使用 **NuGet 受信任发布（Trusted Publishing）**：不保存任何长期 API Key，
由 GitHub Actions 的 OIDC 令牌临时换取一次性密钥。官方文档：
https://learn.microsoft.com/zh-cn/nuget/nuget-org/trusted-publishing

### 1. nuget.org 受信任发布策略

登录 https://www.nuget.org/ → 点用户名 → **受信任的发布** → 添加新策略。

本仓库对应填法（**已配置完成**，此处记录以便核对）：

| 字段 | 值 |
|---|---|
| 策略名称 | `NanoHttp` |
| Package owner | `cnefan31` |
| Scopes | Push new packages and package versions |
| Glob Patterns | `Nano*` |
| Publisher | GitHub Actions |
| Repository Owner | `cnefan31`（ID 71433755） |
| Repository | `nano-http`（ID 1496565963） |
| Workflow | `release.yml` |
| Environment | `release` |

> **三处必须与 workflow 严格对应**，任一不符 OIDC 验证就会失败：
> 1. `Workflow` 只写**文件名** `release.yml`，不含 `.github/workflows/` 路径
> 2. `Repository` 是 `nano-http`（仓库名），不是包名
> 3. `Environment` 为 `release` → workflow 的 job 必须声明 `environment: release`

### 2. GitHub 仓库 secret `NUGET_USER`

临时密钥换取需要提供 nuget.org 的**用户名（profile name）**，**不是邮箱**。

1. 打开 https://github.com/cnefan31/nano-http/settings/secrets/actions
2. **New repository secret**
3. Name 填 `NUGET_USER`，Secret 填 `cnefan31`

或命令行：

```bash
gh secret set NUGET_USER -R cnefan31/nano-http --body cnefan31
```

### 3. GitHub Environment `release`

```bash
gh api -X PUT repos/cnefan31/nano-http/environments/release
gh api repos/cnefan31/nano-http/environments --jq '.environments[].name'
```

### 4. 包名可用性（已核验）

```bash
curl -sS -o /dev/null -w "%{http_code}\n" https://api.nuget.org/v3-flatcontainer/nanohttp/index.json        # 404
curl -sS -o /dev/null -w "%{http_code}\n" https://api.nuget.org/v3-flatcontainer/nanohttp.server/index.json # 404
curl -sS -o /dev/null -w "%{http_code}\n" https://api.nuget.org/v3-flatcontainer/nanohttp.opcua/index.json # 404
```

四个包名均未被占用；该 Glob `Nano*` 覆盖 `NanoHttp`、`NanoHttp.Server`、`NanoHttp.Mcp` 与 `NanoHttp.OpcUa`。

## 二、发布流程

### 打 tag 自动发布

```bash
git checkout main && git pull
git tag v1.0.0
git push origin v1.0.0
```

tag 触发 `.github/workflows/release.yml`：还原 → 构建 → 测试 → 安全回归 → 打包四个包 →
OIDC 换取临时 API Key → `dotnet nuget push` → 建 GitHub Release。

### 版本号

`release.yml` 从 tag 推导版本号（`v1.0.0` → `1.0.0`），构建与打包均传
`/p:Version=${{ steps.ver.outputs.version }}`，无需手改 csproj。

### 包清单

| 包 | 内容 |
|---|---|
| `NanoHttp` | 核心传输与解析（Kestrel 移植） |
| `NanoHttp.Server` | 服务端上层：路由/中间件/静态文件/JWT/WS/DI/日志/宿主 |
| `NanoHttp.Mcp` | MCP 服务端：JSON-RPC 分发、tools/resources/prompts、stdio 与 Streamable HTTP 传输 |
| `NanoHttp.OpcUa` | OPC UA 服务端：UA-TCP 二进制协议、点位注册/更新、外部读写与浏览 |

每个包自带**自己的** `README.md`（源文件 `src/<包>/README.md`，`PackageReadmeFile` 指向它，不再共用仓库根 README）：

| 包 | 包内 README 源 | 同时附带的 docs |
|---|---|---|
| `NanoHttp` | `src/NanoHttp/README.md` | `docs/API.md`、`docs/PERFORMANCE.md` |
| `NanoHttp.Server` | `src/NanoHttp.Server/README.md` | `docs/API.md`、`docs/PERFORMANCE.md` |
| `NanoHttp.Mcp` | `src/NanoHttp.Mcp/README.md` | `docs/API.md`、`docs/MCP.md`、`docs/PERFORMANCE.md` |
| `NanoHttp.OpcUa` | `src/NanoHttp.OpcUa/README.md` | `docs/OpcUa.md` |

四包均附 `LICENSE`、`NOTICE`、`SECURITY.md`、`CHANGELOG.md`。
每个包内 README 必须包含：本库描述、详细用法、各 API 入参与返回、依赖项、性能数据、边界说明。

### 发布后核对

```bash
# 索引有延迟，通常 5–6 分钟
curl -sS https://api.nuget.org/v3-flatcontainer/nanohttp/index.json
curl -sS https://api.nuget.org/v3-flatcontainer/nanohttp.server/index.json
curl -sS https://api.nuget.org/v3-flatcontainer/nanohttp.mcp/index.json
curl -sS https://api.nuget.org/v3-flatcontainer/nanohttp.opcua/index.json
```
