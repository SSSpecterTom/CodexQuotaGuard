# CodexQuotaGuard

Windows 11 本地额度保护工具。当前 Pro 账户套餐剩余不超过 10% 时提醒，剩余不超过 5% 时尝试挂起本机可识别的 Codex 任务进程。额度重置并核实可用后解除挂起。已发出的请求和其他设备的使用仍可能消耗积分。

此版本保存初始源码。使用 .NET 10 SDK 构建项目，运行自测仅会挂起并恢复自测创建的临时进程。

~~~powershell
dotnet build .\src\CodexQuotaGuard\CodexQuotaGuard.csproj -c Release
.\src\CodexQuotaGuard\bin\Release\net10.0-windows\CodexQuotaGuard.exe --test | Out-String
~~~

作者 [SSSpecterTom](https://github.com/SSSpecterTom) · [Apache License 2.0](LICENSE)
