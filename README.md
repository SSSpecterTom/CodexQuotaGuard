# CodexQuotaGuard

[![Windows CI](https://github.com/SSSpecterTom/CodexQuotaGuard/actions/workflows/ci.yml/badge.svg)](https://github.com/SSSpecterTom/CodexQuotaGuard/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/SSSpecterTom/CodexQuotaGuard)](https://github.com/SSSpecterTom/CodexQuotaGuard/releases/latest)
[![Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-2f6379)](LICENSE)

Windows 11 上的 Codex 额度保护工具。在系统托盘查看 Pro 套餐剩余量，低额度时自动暂停可识别的本机任务，在同一账户额度重置并通过复核后恢复。

[下载 Windows x64 版](https://github.com/SSSpecterTom/CodexQuotaGuard/releases/latest) · [版本记录](CHANGELOG.md) · [工作原理](docs/architecture.md) · [故障排查](docs/troubleshooting.md)

| 套餐状态 | 本机行为 |
| --- | --- |
| 剩余量降至 10% 或以下 | 每个额度窗口弹窗提醒一次。 |
| 剩余量降至 5% 或以下 | 挂起已识别的任务进程，约每秒扫描一次新进程。若服务端明确禁止使用套餐，也会暂停。 |
| 额度重置 | 确认原账户套餐可用、剩余量超过 5% 后，恢复由本程序挂起且仍存活的进程。 |
| 连续查询失败或记录过旧 | 可能临时暂停，直到重新核实额度。 |

> [!IMPORTANT]
> 本工具无法修改服务端计费规则，**不能保证充值积分零消耗**。扫描有延迟，已发出的请求、其他设备、云端任务和已启动的外部命令可能继续执行。多个窗口共享同一后端时会一起暂停。程序无法区分每个任务的计费账户，混用多账户或 API 密钥时请谨慎使用。

## 安装

### 环境要求

- Windows 11 x64、[.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0) 和 PowerShell。推荐 PowerShell 7，安装和卸载脚本兼容 Windows PowerShell 5.1 语法。
- 已安装 Codex 桌面端和官方 CLI，二者使用同一 Pro 账户。在安装期间保持桌面端打开，允许 CLI 联网查询用量。
- 当前版本按固定路径查找 CLI。用普通用户打开 PowerShell，确认以下命令分别返回 `True` 和 `Microsoft.WindowsDesktop.App 10.x` 对应的运行时信息。

~~~powershell
Test-Path "$env:LOCALAPPDATA\Programs\OpenAI\Codex\bin\codex.exe"
dotnet --list-runtimes | Select-String 'Microsoft.WindowsDesktop.App 10\.'
~~~

### 下载和运行

1. 从 [Releases](https://github.com/SSSpecterTom/CodexQuotaGuard/releases/latest) 下载 `CodexQuotaGuard-v1.0.1-win-x64.zip` 和同名 `.sha256` 文件。GitHub 自动生成的 Source code 压缩包只包含源码。
2. 在下载目录运行下面的校验命令。校验失败时请停止安装。发布包未经代码签名，请在确认来源、检查脚本后按本机策略运行。
3. 完整解压 ZIP，在包含 `Install.ps1` 和 `app` 目录的文件夹中打开 PowerShell，运行安装命令。无需管理员权限。

~~~powershell
$zip = '.\CodexQuotaGuard-v1.0.1-win-x64.zip'
$expected = ((Get-Content -LiteralPath "$zip.sha256" -Raw).Trim() -split '\s+')[0]
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected) {
    throw 'SHA-256 校验失败，请停止安装。'
}
~~~

~~~powershell
.\Install.ps1
~~~

安装脚本检查账户和进程权限，将程序放到 `%LOCALAPPDATA%\CodexQuotaGuard`，创建开始菜单入口和登录启动项，然后启动托盘程序。安装前可运行 `.\Install.ps1 -WhatIf` 预览操作。建议保留解压目录，以便更新或卸载。

## 日常使用

1. 双击托盘盾牌，或从开始菜单打开「Codex 额度保护」。确认「上次核实」时间较新，且能检测到正在运行的任务进程。
2. 收到 10% 提醒时，先保存工作，减少并发。右键托盘选择「立即检查额度」可主动刷新。
3. 暂停期间 Codex 窗口可能停止响应。保持 Windows 登录、Codex 和保护程序运行，等待重置后自动复核。长时间挂起可能导致网络连接或工具超时，恢复后先检查会话进度。程序不会重发任务。

保护程序只通过本机 CLI 读取额度，不创建对话、不购买积分、不使用重置券。账户校验使用本地哈希标识，日志不记录聊天内容。更多细节见[保护范围与隐私](docs/architecture.md)。

## 升级

先确认解除暂停不会产生意外用量，再从托盘选择「退出并解除本次保护」。在解压好的新版目录中运行以下命令，保留账户绑定、额度状态、日志及原有自启偏好。

~~~powershell
.\Install.ps1 -Update
~~~

## 卸载

**退出会立即解除本程序施加的暂停。** 先检查正在运行的任务，再从托盘选择「取消登录自启并退出」。在发布包目录中根据需要选择一条卸载命令。

| 命令 | 效果 |
| --- | --- |
| `.\Uninstall.ps1 -WhatIf` | 预览操作，不写入或删除文件。 |
| `.\Uninstall.ps1` | 移除程序和快捷方式，保留本地绑定、状态与日志，供重新安装使用。 |
| `.\Uninstall.ps1 -Purge` | 额外删除已知的本地绑定、状态与日志。其他文件会保留。 |

## 从源码构建

在 Windows 11 x64 安装 .NET 10 SDK 和 PowerShell 7.2 或更高版本，克隆仓库后执行以下命令。

~~~powershell
git clone https://github.com/SSSpecterTom/CodexQuotaGuard.git
Set-Location CodexQuotaGuard
.\scripts\Build.ps1
~~~

构建脚本运行离线回归测试、临时进程挂起与恢复自测、安装卸载预演，将 ZIP 和 SHA-256 校验文件写入 `artifacts`。自测不会使用真实账户，也不会挂起正在工作的 Codex 进程。实际账户预检方法见[故障排查](docs/troubleshooting.md)。

## 维护与许可

作者 [SSSpecterTom](https://github.com/SSSpecterTom) · [Apache License 2.0](LICENSE) · [版权声明](NOTICE)

欢迎通过 [Issues](https://github.com/SSSpecterTom/CodexQuotaGuard/issues) 提交可复现的问题。请先移除日志中的本地路径、账户信息和任务内容。
