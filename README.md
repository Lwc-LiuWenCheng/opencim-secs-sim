# OpenCIM.SECS.Simulator / SECS-SIM

SECS/HSMS 会话模拟器，独立于 EAP 业务。它既是一个可嵌入的 .NET 库，也是一个可执行程序 `secssim`，提供：

- 多 profile 的主动/被动 HSMS 会话（S1F1、S1F2、S1F13、S1F14 等请求/应答与自定义 SxFy 发送）
- 本地 HTTP API、SSE 实时事件与内嵌 Web UI
- CLI 与 MCP stdio 入口（`secssim mcp`），便于 Agent 和自动化脚本驱动

本仓库只依赖 NuGet 上的 `OpenCIM.SECS.*` 基础包，不引用 EAP 私有代码，也不包含设备模型、GEM 状态机或设备模拟器。设备模拟器属于私有的 `opencim-eap` 仓库。

## CI/CD 与发布

- `.github/workflows/ci.yml`：push / PR / 手动触发。检出同一 owner 下的公开 `opencim-secs` 仓库（PR 取目标仓库 owner），把基础库以 `0.0.0-ci` 版本打成临时本地 NuGet 源，通过 `NuGet.ci.config` 还原，然后分别在 Ubuntu/Windows 上构建、测试并做 Native AOT 发布；两个平台都运行 `secssim version` 冒烟并上传可执行文件 artifact。
- `.github/workflows/release.yml`：`vX.Y.Z` 标签触发。检出 `opencim-secs` 的同名标签，以该标签版本打包并在本地还原；构建时同时覆盖依赖版本和 `secssim` 版本，生成 Linux/Windows AOT 可执行文件，生成 `secssim-linux-x64.tar.gz` / `secssim-win-x64.zip` 并附加到 GitHub Release。
- 发布列车：先给 `opencim-secs` 打标签并发布 NuGet，再给本仓库打同名标签。Release 会用标签版本覆盖 `OpenCIM.SECS.*` 依赖版本和 `secssim` 自身版本，`secssim version` 会显示该标签版本；本地开发默认使用 `0.1.0`。本仓库自身不发布 NuGet 包，只发布可执行文件。

## 仓库内容

| 项目 | 说明 |
|---|---|
| `src/OpenCIM.SECS.Simulator` | 会话/配置/日志核心库 |
| `src/OpenCIM.SECS.Simulator.Cli` | `secssim` 可执行程序：CLI、本地宿主、Web UI、MCP |
| `tests/OpenCIM.SECS.Simulator.Tests` | 核心库与真实 HSMS 对连测试 |
| `tests/OpenCIM.SECS.Simulator.Cli.Tests` | CLI、HTTP/SSE、MCP、静态 UI 测试 |
| `examples/s1f1.json` | 主/从两个 profile 的最小示例 |

## 依赖与构建

需要 .NET SDK 10.0.403（见 `global.json`）。默认的 `NuGet.config` 只使用 nuget.org，核心包发布后直接还原即可：

```bash
dotnet restore
dotnet build OpenCIM.SECS.Simulator.slnx -c Release -p:NuGetAudit=false -warnaserror
dotnet test OpenCIM.SECS.Simulator.slnx -c Release --no-build
```

本地联调或 CI 验证尚未发布的核心库时，使用 `NuGet.ci.config`。它把 `OpenCIM.*` 映射到同级目录的 `../.local-feed`：

```bash
# 在 opencim-secs 仓库（与本仓库同级）
dotnet pack OpenCIM.SECS.slnx -c Release -o ../.local-feed

# 在 opencim-secs-sim 仓库
dotnet restore OpenCIM.SECS.Simulator.slnx --configfile NuGet.ci.config
dotnet build OpenCIM.SECS.Simulator.slnx -c Release --no-restore -p:NuGetAudit=false -warnaserror
dotnet test OpenCIM.SECS.Simulator.slnx -c Release --no-build --no-restore
```

## Native AOT 发布

`OpenCIM.SECS.Simulator.Cli` 已启用 `PublishAot` 并实现 AOT 安全的 JSON 源生成。发布 Linux/Windows 单文件：

```bash
dotnet publish src/OpenCIM.SECS.Simulator.Cli/OpenCIM.SECS.Simulator.Cli.csproj \
  -c Release -r linux-x64 -o artifacts/publish/linux-x64 -p:NuGetAudit=false

dotnet publish src/OpenCIM.SECS.Simulator.Cli/OpenCIM.SECS.Simulator.Cli.csproj \
  -c Release -r win-x64 -o artifacts/publish/win-x64 -p:NuGetAudit=false
```

Linux 的本机链接需要 `clang` 与 `zlib1g-dev`；Windows 需要 Visual Studio 的 C++ 生成工具。CI 在 Ubuntu/Windows 运行测试和 AOT 发布；`v*` 标签会生成 Linux/Windows 可执行程序并附加到 GitHub Release。

## 快速开始

```bash
# 打包后的可执行文件在 artifacts/publish/linux-x64/secssim
./secssim validate examples/s1f1.json
./secssim start --config examples/s1f1.json
./secssim status
./secssim open eqp
./secssim state
./secssim logs --limit 50
./secssim stop
```

`start` 会输出 `uiUrl`（含访问 token）、实例名和 HTTP 端口。运行目录默认在 `SECSSIM_HOME`、`$XDG_RUNTIME_DIR/secssim` 或临时目录；可通过 `--instance` 或多实例隔离。`start` 在 Linux 使用 `/bin/sh` 后台启动，Windows 直接创建后台进程。

## CLI 与 MCP

完整命令：

```text
secssim start --config <文件> [--log <路径>] [--instance <名>] [--port <端口>]
secssim serve --config <文件> [--log <路径>] [--instance <名>] [--port <端口>]
secssim stop|shutdown [--instance <名>]
secssim status [--instance <名>]
secssim ui [--instance <名>]
secssim validate <文件>
secssim open [profile] [--instance <名>]
secssim state [sessionId] [--instance <名>]
secssim send <sessionId> <name> [--instance <名>]
secssim close <sessionId> [--instance <名>]
secssim flush [--instance <名>]
secssim logs [--kind K] [--session-id ID] [--stream N] [--function N] [--event E] [--limit N] [--offset N] [--instance <名>]
secssim mcp [--instance <名>]
secssim version | help
```

`secssim mcp` 在 stdio 上提供 MCP 工具（宿主管理、会话打开/关闭、状态、发送、日志读取）；诊断输出只写 stderr。交互式 AI 客户端可直接启动它，无须先运行 `secssim start`。

## 配置格式

示例见 `examples/s1f1.json`。顶层字段为 `format: "secs-sim"`、`version: 1` 和 `profiles[]`；profile 可配置 `role`（`active` / `passive`）、`listenHost`/`listenPort` 或 `remoteHost`/`remotePort`、`deviceId`、`replies[]` 与 `sends[]`。`sends` 中的事件可命名为别名，供 `secssim send` 或 MCP 使用。配置在启动时严格校验，未知字段会报错。

## 许可

采用 **MIT + No Capture License (MITNC-1.1)**，这是 **source-available** 许可，不是 OSI 开源许可。完整条款见 [LICENSE](LICENSE)。分发二进制或源码时不得移除或改写许可条款与版权标识。
